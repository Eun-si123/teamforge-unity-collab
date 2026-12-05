import assert from "node:assert/strict";
import { on } from "node:events";
import { readFile, rm } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { DirectTransferClient } from "../src/direct-transfer-client.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

test("repeated equivalent live Seed announcements do not create replicas or trigger redundant inventory loads (#668)", {
  timeout: 10_000,
}, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  let hostSeed, partialSeed, observer;
  try {
    const {port, wsPath} = await server.start();
    const projectId = "equivalent-announcement", sessionId = "editors";
    const options = userId => ({
      userId, userName: userId, projectId, sessionId, serverAddress: "http://127.0.0.1:" + port, realtimePath: wsPath,
    });
    const source = path.join(root, "source");
    await createUnityProject(source, {assetFiles: {"Assets/Unavailable.txt": "disposable fixture temporarily not cached\n"}});
    const host = new ProjectPeerEngine({managedRoot: path.join(root, "host")});
    const publication = await host.preparePublication({projectRoot: source, projectId, baselineRevision: 1, chunkSize: 65536});
    hostSeed = await host.startSeed({publication, sessionId, coordinatorOptions: options("Host"), publish: true});
    await hostSeed.stop();
    const [needed] = publication.manifest.files.find(file => file.path === "Assets/Unavailable.txt").chunks;
    await rm(publication.store.pathForHash(needed.hash));
    partialSeed = await host.startSeed({publication, sessionId, coordinatorOptions: options("Partial")});
    observer = new CoordinatorClient(options("Guest"));
    const snapshot = await observer.connect();
    const [initial] = snapshot.peers;
    assert.equal(snapshot.peers.length, 1);
    assert.equal(initial.availableChunkCount, initial.totalChunkCount - 1);
    assert.equal(initial.completeBaseline, false);
    const before = observer.connectionId;
    const actualInventory = DirectTransferClient.prototype.inventory;
    let inventories = 0, legitimateUpdates = 0, repeatAnnouncement = false;
    async function nextSeedUpdate() {
      const signal = AbortSignal.timeout(2500);
      for await (const [event] of on(observer, "project_peer_updated", {signal})) {
        if (event.peer.connectionId === initial.connectionId) return event;
      }
    }
    t.mock.method(DirectTransferClient.prototype, "inventory", async function (...args) {
      const inventory = await actualInventory.apply(this, args);
      if (this.transferToken !== partialSeed.transferToken) return inventory;
      assert.equal(inventory.chunks.includes(needed.hash), false);
      if (++inventories !== 1 || !repeatAnnouncement) return inventory;
      for (let repeat = 0; repeat < 2; repeat++) {
        const update = nextSeedUpdate();
        void update.catch(() => {});
        await partialSeed.coordinator.announce({
          descriptor: publication.descriptor, completeBaseline: false, endpoint: initial.endpoint,
          transferToken: partialSeed.transferToken, availableChunkCount: initial.availableChunkCount,
          totalChunkCount: initial.totalChunkCount,
        });
        const message = await update;
        assert.equal(message.peer.connectionId, initial.connectionId);
        assert.equal(message.peer.manifestHash, initial.manifestHash);
        assert.equal(message.peer.availableChunkCount, initial.availableChunkCount);
        assert.equal(observer.snapshot.peers.filter(peer => peer.connectionId === initial.connectionId).length, 1);
        legitimateUpdates++;
      }
      return inventory;
    });
    async function receive(mode) {
      const guest = new ProjectPeerEngine({managedRoot: path.join(root, mode)});
      await assert.rejects(guest.syncFromSnapshot({
        projectId, sessionId, snapshot, coordinator: observer, maxConcurrency: 1, retryRounds: 0,
        trustApproval: async () => true, signal: t.signal,
      }), {code: "direct_transfer_unavailable"});
      await assert.rejects(readFile(path.join(guest.metadataRoot(publication.project.projectUuid), "current.json")), {code:"ENOENT"});
    }
    await receive("control");
    const controlInventories = inventories;
    assert.equal(controlInventories, 2, "Normal partial Seed receives one bounded inventory refresh");
    repeatAnnouncement = true;
    inventories = 0;
    await receive("repeated");
    assert.equal(inventories, controlInventories);
    assert.equal(legitimateUpdates, 2);
    assert.equal(observer.connectionId, before);
    assert.equal(observer.snapshot.baseline.descriptorHash, snapshot.baseline.descriptorHash);
  } finally {
    observer?.close();
    await partialSeed?.stop();
    await hostSeed?.stop();
    await server.stop();
    await cleanup(root);
  }
});
