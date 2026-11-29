import assert from "node:assert/strict";
import test from "node:test";
import { readFile, rm, writeFile } from "node:fs/promises";
import { once } from "node:events";
import path from "node:path";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { DirectTransferClient } from "../src/direct-transfer-client.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const silentLogger = { info() {}, warn() {}, error() {} };

function connection(serverAddress, realtimePath, projectId, suffix) {
  return {
    serverAddress,
    realtimePath,
    userId: `sidecar-${suffix}`,
    userName: `Project Peer ${suffix}`,
    projectId,
    sessionId: "editors",
  };
}

for (const duringTransfer of [false, true]) {
  const timing = duringTransfer ? "after the first verified chunk" : "before downloading";
  test(`Guest uses a replacement Seed announced on its existing connection ${timing} (#668)`, { timeout: 15_000 }, async (t) => {
    const root = await temporaryRoot();
    const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
    const runningSeeds = [];
    let observer;
    let received;
    let switching;
    try {
      const endpoint = await server.start();
      const projectId = "replacement-seed";
      const peerOptions = (suffix) => connection(`http://127.0.0.1:${endpoint.port}`, endpoint.wsPath, projectId, suffix);
      const sourceRoot = path.join(root, "source");
      await createUnityProject(sourceRoot, { assetFiles: { "Assets/Replacement.txt": "shared project\n" } });
      const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
      const publication = await host.preparePublication({
        projectRoot: sourceRoot, projectId, baselineRevision: 1,
      });
      const first = await host.startSeed({
        publication, sessionId: "editors", coordinatorOptions: peerOptions("initial"), publish: true,
      });
      runningSeeds.push(first);
      observer = new CoordinatorClient(peerOptions("guest"));
      const initial = await observer.connect();
      assert.deepEqual(initial.peers.map((peer) => peer.connectionId), [first.coordinator.connectionId]);
      const connectionId = observer.connectionId;
      const replaceSeed = async () => {
        const joined = once(observer, "project_peer_joined");
        const replacement = await host.startSeed({
          publication, sessionId: "editors", coordinatorOptions: peerOptions("replacement"),
        });
        runningSeeds.push(replacement);
        await joined;
        const left = once(observer, "project_peer_left");
        await first.stop();
        await left;
        return replacement;
      };

      if (duringTransfer) {
        const chunk = DirectTransferClient.prototype.chunk;
        t.mock.method(DirectTransferClient.prototype, "chunk", async function (...arguments_) {
          if (switching && this.transferToken === first.transferToken) await switching;
          return chunk.apply(this, arguments_);
        });
      } else {
        switching = replaceSeed();
        const replacement = await switching;
        const live = await observer.connect();
        assert.equal(observer.connectionId, connectionId);
        assert.deepEqual(live.peers.map((peer) => peer.connectionId), [replacement.coordinator.connectionId]);
        assert.equal(initial.peers.length, 1, "a previously returned registry stays stable");
      }

      const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
      received = await guest.syncFromSnapshot({
        projectId, snapshot: initial, coordinator: observer, maxConcurrency: 1, retryRounds: 0,
        trustApproval: async () => true,
        onProgress: (progress) => {
          if (duringTransfer && progress.transferredChunks === 1) switching ??= replaceSeed();
        },
      });
      assert.equal(observer.connectionId, connectionId);
      assert.equal(received.activation.state, "Complete");
      assert.equal(await readFile(path.join(received.activation.activePath, "Assets/Replacement.txt"), "utf8"), "shared project\n");
      if (duringTransfer) {
        assert.ok(switching, "the initial Seed transferred data before replacement");
        assert.equal(received.download.resumedChunks, 1);
        assert.ok(received.download.transferredChunks > 0, "the replacement supplied remaining bytes");
      }
    } finally {
      await switching?.catch(() => {});
      observer?.close();
      await received?.partialServer.stop();
      for (const seed of runningSeeds.reverse()) await seed.stop();
      await server.stop();
      await cleanup(root);
    }
  });
}

test("real TeamForge Server accepts publish+announce fields, excludes Sidecar Presence, and advances approved revisions", async () => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const runningSeeds = [];
  let observer;
  try {
    const endpoint = await server.start();
    const serverAddress = `http://127.0.0.1:${endpoint.port}`;
    const projectId = "real-server-project";
    const sourceRoot = path.join(root, "source");
    await createUnityProject(sourceRoot, {
      assetFiles: { "Assets/Shared.txt": "revision one\n" },
    });
    const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "managed") });
    const source = await engine.resolveSourceProject({ projectRoot: sourceRoot, projectId });
    await engine.validatePublishBase({ projectId, source, coordinatorBaseline: null });
    const first = await engine.preparePublication({
      projectRoot: sourceRoot,
      projectId,
      projectUuid: source.project.projectUuid,
      baselineRevision: 1,
    });
    const firstSeed = await engine.startSeed({
      publication: first,
      sessionId: "editors",
      coordinatorOptions: connection(serverAddress, endpoint.wsPath, projectId, "one"),
      publish: true,
    });
    runningSeeds.push(firstSeed);
    assert.equal(server.projectRegistryCount, 1);
    assert.equal(server.projectPeerCount, 1);
    assert.equal(server.presenceMemberCount, 0, "File Sidecar must not appear in Team Members Presence.");
    assert.equal((await engine.publishedBaseline(first.project.projectUuid)).baselineRevision, 1);
    assert.equal((await engine.loadPublication({ projectId, requireApproved: true })).descriptor.baselineRevision, 1);

    observer = new CoordinatorClient(connection(serverAddress, endpoint.wsPath, projectId, "observer"));
    const snapshot = await observer.connect();
    assert.equal(snapshot.baseline.baselineRevision, 1);
    const refreshedSource = await engine.resolveSourceProject({ projectRoot: sourceRoot, projectId });
    const base = await engine.validatePublishBase({
      projectId,
      source: refreshedSource,
      coordinatorBaseline: snapshot.baseline,
    });
    assert.equal(base.previousPublication.descriptor.baselineRevision, 1);
    observer.close();
    observer = null;

    await writeFile(path.join(sourceRoot, "Assets", "Shared.txt"), "revision two\n");
    const second = await engine.preparePublication({
      projectRoot: sourceRoot,
      projectId,
      projectUuid: first.project.projectUuid,
      baselineRevision: 2,
      expectedOwnerKeyId: snapshot.baseline.ownerKeyId,
    });
    const review = engine.summarizePublicationChanges(second.manifest, base.previousPublication.manifest);
    assert.equal(review.changed.includes("Assets/Shared.txt"), true);
    const secondSeed = await engine.startSeed({
      publication: second,
      sessionId: "editors",
      coordinatorOptions: connection(serverAddress, endpoint.wsPath, projectId, "two"),
      publish: true,
    });
    runningSeeds.push(secondSeed);
    const published = await engine.publishedBaseline(first.project.projectUuid);
    assert.equal(published.baselineRevision, 2);
    assert.equal((await engine.loadPublication({ projectId, requireApproved: true })).descriptor.baselineRevision, 2);
    const unityDescriptor = JSON.parse(await readFile(
      path.join(sourceRoot, "ProjectSettings", "TeamForgeProject.json"), "utf8",
    ));
    assert.equal(unityDescriptor.baselineRevision, 2);
    assert.equal(server.presenceMemberCount, 0);
  } finally {
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await server.stop();
    await cleanup(root);
  }
});

test("Seed re-verifies after restart and replaces an unacknowledged registration (#666)", { timeout: 15_000 }, async (t) => {
  const root = await temporaryRoot();
  let firstServer = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  let secondServer;
  let seed;
  let observer;
  try {
    const firstEndpoint = await firstServer.start();
    const serverAddress = `http://127.0.0.1:${firstEndpoint.port}`;
    const projectId = "restart-recovery";
    const sourceRoot = path.join(root, "source");
    await createUnityProject(sourceRoot);
    const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "managed") });
    const source = await engine.resolveSourceProject({ projectRoot: sourceRoot, projectId });
    const publication = await engine.preparePublication({
      projectRoot: sourceRoot,
      projectId,
      projectUuid: source.project.projectUuid,
      baselineRevision: 1,
    });
    seed = await engine.startSeed({
      publication,
      sessionId: "editors",
      coordinatorOptions: connection(serverAddress, firstEndpoint.wsPath, projectId, "restart"),
      publish: true,
    });
    assert.equal(firstServer.projectPeerCount, 1);
    await firstServer.stop();
    firstServer = null;
    const { hash, size } = publication.manifest.files.find((file) => file.chunks.length > 0).chunks[0];
    const original = await publication.store.read(hash, size);
    await rm(publication.store.pathForHash(hash));

    secondServer = createTeamForgeServer({
      host: "127.0.0.1", port: firstEndpoint.port, logger: silentLogger,
    });
    await secondServer.start();
    const deadline = Date.now() + 6_000;
    while ((secondServer.projectPeerCount !== 1 || seed.reconnectState.attempts !== 0 ||
        seed.reconnectState.lastError !== "") && Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
    assert.equal(secondServer.projectRegistryCount, 1);
    assert.equal(secondServer.projectPeerCount, 1);
    assert.equal(secondServer.presenceMemberCount, 0);
    assert.equal(seed.reconnectState.attempts, 0);
    assert.equal(seed.reconnectState.lastError, "");
    observer = new CoordinatorClient(connection(serverAddress, firstEndpoint.wsPath, projectId, "observer"));
    const recovered = await observer.connect();
    assert.equal(recovered.baseline.descriptorHash, publication.descriptor.descriptorHash);
    const [peer] = recovered.peers;
    assert.equal(peer.completeBaseline, false);
    assert.equal(peer.availableChunkCount, peer.totalChunkCount - 1);
    const [events] = await Promise.all([
      once(observer, "project_peer_updated", { signal: AbortSignal.timeout(5_000) }),
      publication.store.put(original, hash),
    ]);
    assert.equal(events[0].peer.completeBaseline, true);
    assert.equal(events[0].peer.connectionId, peer.connectionId);

    // Simulate an update that never reached the Coordinator. The stale complete
    // peer must leave and the reconnect must register verified partial inventory.
    t.mock.method(seed.coordinator, "announce", async () => {
      throw new Error("Injected loss of the Seed availability update");
    });
    const [departed, rejoined] = await Promise.all([
      once(observer, "project_peer_left", { signal: AbortSignal.timeout(8_000) }),
      once(observer, "project_peer_joined", { signal: AbortSignal.timeout(8_000) }),
      rm(publication.store.pathForHash(hash)),
    ]);
    assert.equal(departed[0].peer.connectionId, peer.connectionId);
    assert.notEqual(rejoined[0].peer.connectionId, peer.connectionId);
    assert.equal(rejoined[0].peer.completeBaseline, false);
    assert.equal(rejoined[0].peer.availableChunkCount, peer.totalChunkCount - 1);
  } finally {
    observer?.close();
    await seed?.stop();
    await firstServer?.stop();
    await secondServer?.stop();
    await cleanup(root);
  }
});
