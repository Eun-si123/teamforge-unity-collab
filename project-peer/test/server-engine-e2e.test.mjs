import assert from "node:assert/strict";
import test from "node:test";
import { readFile, rm, writeFile } from "node:fs/promises";
import { on, once } from "node:events";
import path from "node:path";
import { mkdirSync, writeFileSync } from "node:fs";
import { connect as tcpConnect } from "node:net";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { TeamForgeGuestOrchestrator } from "../src/guest-orchestrator.mjs";
import { createInvite } from "../src/invite.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { DirectTransferClient } from "../src/direct-transfer-client.mjs";
import { uniqueManifestChunks } from "../src/manifest.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { SeedAvailability } from "../src/seed-availability.mjs";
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

function tcpEndpoint(endpoint) {
  const { hostname, port } = new URL(endpoint);
  return new Promise((resolve, reject) => {
    const connection = tcpConnect({ host: hostname, port: Number(port) });
    connection.once("connect", () => { connection.destroy(); resolve(); });
    connection.once("error", reject);
    connection.setTimeout(2_000, () => { connection.destroy(); reject(new Error("Endpoint probe timed out")); });
  });
}

async function matchingEvent(emitter, name, predicate, signal) {
  for await (const [event] of on(emitter, name, { signal })) {
    if (predicate(event)) return event;
  }
}

test("Guest activation refusal withdraws its relay from a live Coordinator", { timeout: 20_000 }, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  let seed;
  let observer;
  let guest;
  const events = new AbortController();
  try {
    const { port, wsPath } = await server.start();
    const projectId = "activation-refusal";
    const peer = (suffix) => connection(`http://127.0.0.1:${port}`, wsPath, projectId, suffix);
    const sourceRoot = path.join(root, "source");
    await createUnityProject(sourceRoot, { dependencies: { "com.eunsung.teamforge": "0.5.1" } });
    const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
    const publication = await host.preparePublication({ projectRoot: sourceRoot, projectId, baselineRevision: 1 });
    seed = await host.startSeed({
      publication, sessionId: "editors", coordinatorOptions: peer("host"), publish: true,
    });
    observer = new CoordinatorClient(peer("observer"));
    const initial = await observer.connect();
    assert.deepEqual(initial.peers.map(row => row.connectionId), [seed.coordinator.connectionId]);

    const invite = createInvite({
      ...peer("guest"), projectUuid: publication.descriptor.projectUuid, ownerIdentity: publication.ownerIdentity,
    });
    const managedRoot = path.join(root, "guest");
    const projectRoot = path.join(managedRoot, publication.descriptor.projectUuid);
    const candidate = path.join(projectRoot, "active", `1-${publication.manifest.manifestHash.slice(0, 12)}`);
    const marker = path.join(candidate, "existing-local-file.txt");
    guest = new TeamForgeGuestOrchestrator();
    const signal = AbortSignal.any([t.signal, events.signal, AbortSignal.timeout(12_000)]);
    const complete = (message) => message.peer.completeBaseline &&
      message.peer.connectionId !== seed.coordinator.connectionId;
    const visible = Promise.race(["project_peer_joined", "project_peer_updated"].map(
      name => matchingEvent(observer, name, complete, signal),
    )).then(message => message.peer);
    guest.on("guestEvent", (event) => {
      if (event.event === "progress" && event.state === "Activating") {
        mkdirSync(candidate);
        writeFileSync(marker, "existing local file");
      }
    });
    const trust = matchingEvent(guest, "guestEvent", event => event.event === "trust", signal)
      .then(event => event.challengeId);
    const receive = guest.start({ invite: JSON.stringify(invite), managedRoot, stateRoot: path.join(root, "state") });
    const rejected = assert.rejects(receive, { code: "active_revision_exists" });
    const [relay, challengeId] = await Promise.race([
      Promise.all([visible, trust]),
      rejected.then(() => assert.fail("receive rejected before the relay was observed")),
    ]);
    await tcpEndpoint(relay.endpoint);
    const departed = matchingEvent(observer, "project_peer_left",
      message => message.peer.connectionId === relay.connectionId, signal);
    guest.trust({ challengeId, approved: true });
    const [event] = await Promise.all([departed, rejected]);
    assert.equal(event.peer.connectionId, relay.connectionId);
    assert(!observer.snapshot.peers.some(row => row.connectionId === relay.connectionId));
    await assert.rejects(tcpEndpoint(relay.endpoint), { code: "ECONNREFUSED" });
    assert(observer.snapshot.peers.some(row => row.connectionId === seed.coordinator.connectionId));
    await tcpEndpoint(seed.endpoint);
    assert.equal(await readFile(marker, "utf8"), "existing local file");
    await assert.rejects(readFile(path.join(projectRoot, "metadata", "current.json")), { code: "ENOENT" });
  } finally {
    events.abort();
    guest?.cancel();
    observer?.close();
    await seed?.stop();
    await server.stop();
    await cleanup(root);
  }
});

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
test("Guest refreshes a growing inventory on the same Seed and baseline (#668)", { timeout: 15_000 }, async t => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  let publisher, seed, observer, received;
  try {
    const endpoint = await server.start();
    const projectId = "growing-inventory";
    const options = suffix => connection(`http://127.0.0.1:${endpoint.port}`, endpoint.wsPath, projectId, suffix);
    const sourceRoot = path.join(root, "source");
    const original = "temporarily unavailable signed asset\n";
    await createUnityProject(sourceRoot, { assetFiles: { "Assets/Growing.txt": original } });
    const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
    const publication = await host.preparePublication({ projectRoot: sourceRoot, projectId, baselineRevision: 1 });
    publisher = await host.startSeed({ publication, coordinatorOptions: options("publisher"), publish: true });
    await publisher.stop();
    const [{ hash, size }] = publication.manifest.files.find(file => file.path === "Assets/Growing.txt").chunks;
    const content = await publication.store.read(hash, size);
    await rm(publication.store.pathForHash(hash));
    seed = await host.startSeed({ publication, coordinatorOptions: options("partial") });
    observer = new CoordinatorClient(options("guest"));
    const initial = await observer.connect();
    const [partial] = initial.peers;
    assert.equal(initial.peers.length, 1);
    assert.equal(partial.completeBaseline, false);
    assert.equal(partial.availableChunkCount, partial.totalChunkCount - 1);

    const inventories = [];
    const inventory = DirectTransferClient.prototype.inventory;
    t.mock.method(DirectTransferClient.prototype, "inventory", async function (...args) {
      const response = await inventory.apply(this, args);
      if (this.transferToken !== seed.transferToken) return response;
      inventories.push(response.chunks.includes(hash));
      if (inventories.length === 1) {
        const updated = once(observer, "project_peer_updated", { signal: AbortSignal.timeout(5_000) });
        void updated.catch(() => {});
        await publication.store.put(content, hash);
        const [event] = await updated;
        assert.equal(event.peer.connectionId, partial.connectionId);
        const [current] = observer.snapshot.peers.filter(peer => peer.connectionId === partial.connectionId);
        assert.equal(current.availableChunkCount, partial.totalChunkCount);
        assert.equal(current.transferToken === partial.transferToken, true, "The same Seed must retain its transfer identity");
        assert.equal(observer.snapshot.baseline.descriptorHash, initial.baseline.descriptorHash);
      }
      return response; // First round still sees the real earlier inventory.
    });
    const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
    received = await guest.syncFromSnapshot({
      projectId, snapshot: initial, coordinator: observer, maxConcurrency: 1, retryRounds: 0,
      trustApproval: async () => true, signal: t.signal,
    });
    assert.deepEqual(inventories, [false, true], "One bounded refresh must discover the newly available chunk");
    assert.equal(received.descriptor.descriptorHash, initial.baseline.descriptorHash);
    assert.equal(received.activation.state, "Complete");
    assert.equal(await readFile(path.join(received.activation.activePath, "Assets/Growing.txt"), "utf8"), original);
  } finally {
    observer?.close();
    await received?.partialServer.stop();
    await seed?.stop();
    await publisher?.stop();
    await server.stop();
    await cleanup(root);
  }
});

test("a verified write wins an older Seed audit and later corruption lowers availability (#675)", async () => {
  const chunks = [{ hash: "a", size: 1 }, { hash: "b", size: 1 }];
  const outstanding = Promise.withResolvers();
  let checked = 0;
  const tracker = new SeedAvailability(chunks, {
    has() { return checked++ === 0 ? outstanding.promise : false; },
  });
  assert.equal(tracker.snapshot().availableChunkCount, 0);
  const audit = tracker.refresh(() => true);
  tracker.recordVerifiedWrite("a");
  outstanding.resolve(false);
  await audit;
  assert.equal(tracker.snapshot().availableChunkCount, 1);
  await tracker.refresh(() => true);
  assert.equal(tracker.snapshot().availableChunkCount, 0);
});

test("partial Seed audit rotates within its byte budget and records writes without rereads (#675)", async () => {
  const chunks = Array.from({ length: 96 }, (_, index) => ({ hash: String(index), size: 1_048_576 }));
  const reads = [];
  const tracker = new SeedAvailability(chunks, {
    has(hash, size, verify) {
      assert.equal(size, 1_048_576);
      assert.equal(verify, true);
      reads.push(hash);
      return true;
    },
  });
  tracker.recordVerifiedWrite(chunks.at(-1).hash);
  assert.equal(reads.length, 0);
  await tracker.refresh(() => true);
  assert.equal(tracker.snapshot().availableChunkCount, 33);
  await tracker.refresh(() => true);
  assert.deepEqual(reads, chunks.slice(0, 64).map(chunk => chunk.hash));
});

test("Guest downloads across a slow partial announcement and retracts an unconfirmed corrupt chunk (#675 #668)", {
  timeout: 15_000,
}, async () => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const controller = new AbortController();
  const firstAdvertisement = Promise.withResolvers();
  const lostAcknowledgement = Promise.withResolvers();
  const retracted = Promise.withResolvers();
  const nextChunkStarted = Promise.withResolvers();
  const allowNextChunk = Promise.withResolvers();
  let sourceSeed;
  let coordinator;
  let sync;
  try {
    const { port, wsPath } = await server.start();
    const address = "http://127.0.0.1:" + port;
    const projectId = "incremental-seed";
    const assetBytes = Buffer.from("second verified file");
    const sourceRoot = path.join(root, "source");
    await createUnityProject(sourceRoot, {
      assetFiles: { "Assets/A.bin": "first verified file", "Assets/Z.bin": assetBytes },
    });
    const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
    const publication = await host.preparePublication({ projectId, projectRoot: sourceRoot, baselineRevision: 1 });
    const sourceCache = publication.store;
    const [first, second] = uniqueManifestChunks(publication.manifest);
    const firstBytes = await sourceCache.read(first.hash, first.size);
    publication.store = {
      has: (...args) => sourceCache.has(...args),
      inventory: (...args) => sourceCache.inventory(...args),
      async read(hash, size) {
        if (hash === second.hash) {
          nextChunkStarted.resolve();
          await allowNextChunk.promise;
        }
        return sourceCache.read(hash, size);
      },
    };
    sourceSeed = await host.startSeed({
      publication, sessionId: "editors", publish: true,
      coordinatorOptions: connection(address, wsPath, projectId, "host"),
    });
    coordinator = new CoordinatorClient(connection(address, wsPath, projectId, "guest"));
    const snapshot = await coordinator.connect();
    const announce = coordinator.announce.bind(coordinator);
    let held = false;
    coordinator.announce = async (advertisement) => {
      const reply = await announce(advertisement);
      if (!advertisement.completeBaseline && !held) {
        held = true;
        firstAdvertisement.resolve(advertisement);
        await lostAcknowledgement.promise;
        throw new Error("The Coordinator processed the update but its acknowledgement was lost.");
      }
      if (!advertisement.completeBaseline && advertisement.availableChunkCount === 0) retracted.resolve();
      return reply;
    };
    const managedRoot = path.join(root, "guest");
    const guest = new ProjectPeerEngine({ managedRoot });
    const projectUuid = publication.project.projectUuid;
    const guestCache = new ChunkStore(path.join(guest.metadataRoot(projectUuid), "chunks"));
    sync = guest.syncFromSnapshot({
      projectId, snapshot, coordinator, maxConcurrency: 1, trustApproval: async () => true,
      signal: controller.signal,
    });
    void sync.catch(() => {});
    const [advertised] = await Promise.all([firstAdvertisement.promise, nextChunkStarted.promise]);
    assert.equal(advertised.availableChunkCount, 1);
    await writeFile(guestCache.pathForHash(first.hash), Buffer.alloc(firstBytes.length, 1));
    const partial = new DirectTransferClient({
      endpoint: advertised.endpoint, transferToken: advertised.transferToken, projectUuid, sessionId: "editors",
      manifestHash: publication.manifest.manifestHash,
    });
    // It is not sent, and the next look at it takes it from the list.
    await assert.rejects(partial.chunk(first.hash, first.size));
    lostAcknowledgement.resolve();
    await retracted.promise;
    assert.equal((await partial.inventory()).chunks.includes(first.hash), false);
    await guestCache.put(firstBytes, first.hash);
    allowNextChunk.resolve();
    const { activation } = await sync;
    assert.equal(await readFile(path.join(activation.activePath, "Assets", "Z.bin"), "utf8"), assetBytes.toString());
  } finally {
    lostAcknowledgement.resolve();
    allowNextChunk.resolve();
    controller.abort();
    coordinator?.close();
    await (await sync?.catch(() => null))?.partialServer.stop();
    await sourceSeed?.stop();
    await server.stop();
    await cleanup(root);
  }
});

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

test("explicit Guest retry after a no-Seed interval uses the late Seed and verified cache (#668)", { timeout: 20_000 }, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  let observer;
  let first;
  let second;
  let result;
  let firstDeparture;
  try {
    const endpoint = await server.start();
    const projectId = "ordinary-empty-seed-window";
    const options = (suffix) => connection("http://127.0.0.1:" + endpoint.port, endpoint.wsPath, projectId, suffix);
    const source = path.join(root, "source");
    const asset = Buffer.alloc(140_100, 5);
    asset.fill(30, 66_000, 131_400);
    await createUnityProject(source, { assetFiles: { "Assets/Fixture.bin": asset } });
    const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
    const publication = await host.preparePublication({ projectRoot: source, projectId, baselineRevision: 1, chunkSize: 65_536 });
    first = await host.startSeed({ publication, sessionId: "editors", coordinatorOptions: options("initial"), publish: true });
    const firstConnection = first.coordinator.connectionId;
    observer = new CoordinatorClient(options("guest"));
    const initial = await observer.connect();
    const guestConnection = observer.connectionId;
    const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
    let firstHash;
    const fetchChunk = DirectTransferClient.prototype.chunk;
    const requests = [];
    t.mock.method(DirectTransferClient.prototype, "chunk", async function (hash, ...args) {
      const owner = this.transferToken === first.transferToken ? "first"
        : this.transferToken === second?.transferToken ? "second" : "other";
      // Hold any subsequent first-Seed request until the normal departure has
      // been observed; the original fetch still performs real authenticated I/O.
      if (firstDeparture && owner === "first") await firstDeparture;
      const bytes = await fetchChunk.call(this, hash, ...args);
      if (!firstHash && owner === "first") firstHash = hash;
      requests.push({ owner, hash });
      return bytes;
    });
    const sync = (onProgress) => guest.syncFromSnapshot({
      projectId, snapshot: initial, coordinator: observer, maxConcurrency: 1, retryRounds: 0,
      trustApproval: async () => true, onProgress, signal: t.signal,
    });
    await assert.rejects(sync((progress) => {
      if (!firstDeparture && progress.transferredChunks === 1) {
        const leave = once(observer, "project_peer_left", { signal: AbortSignal.timeout(5_000) });
        firstDeparture = Promise.all([leave, first.stop()]).then(([[event]]) => {
          assert.equal(event.peer.connectionId, firstConnection);
        });
        void firstDeparture.catch(() => {});
      }
    }), { code: "direct_transfer_unavailable" });
    assert.ok(firstDeparture, "The first verified chunk must precede loss of the only Seed.");
    await firstDeparture;
    assert.ok(firstHash);
    assert.deepEqual(requests, [{ owner: "first", hash: firstHash }]);
    assert.equal(observer.connectionId, guestConnection);
    assert.equal(observer.snapshot.peers.filter((peer) => peer.connectionId !== guestConnection).length, 0);
    const pointer = path.join(guest.metadataRoot(publication.project.projectUuid), "current.json");
    await assert.rejects(readFile(pointer), { code: "ENOENT" });

    const joined = once(observer, "project_peer_joined", { signal: AbortSignal.timeout(5_000) });
    void joined.catch(() => {});
    second = await host.startSeed({ publication, sessionId: "editors", coordinatorOptions: options("late") });
    const [record] = await joined;
    assert.equal(record.peer.connectionId, second.coordinator.connectionId);
    result = await sync();
    assert.equal(observer.connectionId, guestConnection);
    assert.equal(result.download.resumedChunks, 1);
    const downloaded = requests.slice(1);
    const expected = uniqueManifestChunks(publication.manifest).map(({ hash }) => hash).filter((hash) => hash !== firstHash);
    assert.ok(expected.length >= 2);
    assert.ok(downloaded.every(({ owner }) => owner === "second"));
    assert.deepEqual(downloaded.map(({ hash }) => hash).sort(), expected.sort(),
      "Retry must fetch each missing signed chunk exactly once from the late Seed.");
    assert.equal(result.activation.state, "Complete");
    assert.equal(JSON.parse(await readFile(pointer, "utf8")).descriptorHash, publication.descriptor.descriptorHash);
    assert.deepEqual(await readFile(path.join(result.activation.activePath, "Assets", "Fixture.bin")), asset);
  } finally {
    await firstDeparture?.catch(() => {});
    observer?.close();
    await result?.partialServer.stop();
    await second?.stop();
    await first?.stop();
    await server.stop();
    await cleanup(root);
  }
});
