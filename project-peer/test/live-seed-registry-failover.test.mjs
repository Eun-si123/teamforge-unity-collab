import assert from "node:assert/strict";
import test from "node:test";
import { readFile } from "node:fs/promises";
import path from "node:path";
import { once } from "node:events";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { uniqueManifestChunks } from "../src/manifest.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

// A Seed can leave or fail a moment before its replacement is announced on the
// Guest's existing Coordinator connection. These cases cover the bounded live
// registry wait that bridges that race without unbounded polling (#668).

const silentLogger = { info() {}, warn() {}, error() {} };

function peerOptions(port, wsPath, projectId, suffix) {
  return {
    serverAddress: `http://127.0.0.1:${port}`,
    realtimePath: wsPath,
    userId: `sidecar-${suffix}`,
    userName: `Project Peer ${suffix}`,
    projectId,
    sessionId: "editors",
  };
}

async function fixture({ assetFiles }) {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const { port, wsPath } = await server.start();
  const projectId = "late-seed-registry";
  const sourceRoot = path.join(root, "source");
  await createUnityProject(sourceRoot, { assetFiles });
  const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
  const publication = await host.preparePublication({ projectRoot: sourceRoot, projectId, baselineRevision: 1 });
  return {
    root, server, host, publication, projectId,
    options: (suffix) => peerOptions(port, wsPath, projectId, suffix),
    async close() {
      await server.stop();
      await cleanup(root);
    },
  };
}

test("Guest waits for a replacement Seed announced after the selected Seed left (#668)", {
  timeout: 20_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Late.txt": "late replacement\n" } });
  const runningSeeds = [];
  let observer;
  let received;
  try {
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    observer = new CoordinatorClient(context.options("guest"));
    // The Guest pins the registry snapshot it selected, exactly as the
    // reported reproduction did while only the first Seed was registered.
    const selected = await observer.connect();
    assert.deepEqual(selected.peers.map((peer) => peer.connectionId), [initial.coordinator.connectionId]);
    const initialConnectionId = initial.coordinator.connectionId;

    await initial.stop();
    await once(observer, "project_peer_left");
    assert.equal(observer.snapshot.peers.length, 0, "the Guest had no Seed when it started receiving");

    const start = Date.now();
    received = await (async () => {
      const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
      const sync = guest.syncFromSnapshot({
        projectId: context.projectId,
        snapshot: selected,
        coordinator: observer,
        maxConcurrency: 1,
        retryRounds: 0,
        seedRegistryWaitMilliseconds: 5_000,
        trustApproval: async () => true,
      });
      // The replacement joins on the same live connection shortly after the
      // Guest already found no eligible Seed.
      setTimeout(() => {
        context.host.startSeed({
          publication: context.publication, sessionId: "editors",
          coordinatorOptions: context.options("replacement"),
        }).then((seed) => runningSeeds.push(seed), () => {});
      }, 250);
      return sync;
    })();
    assert.equal(received.activation.state, "Complete");
    assert(Date.now() - start >= 250, "the Guest waited for the live registry instead of failing at once");
    assert.equal(await readFile(path.join(received.activation.activePath, "Assets", "Late.txt"), "utf8"),
      "late replacement\n");
    assert.deepEqual(selected.peers.map((peer) => peer.connectionId), [initialConnectionId],
      "the originally selected registry snapshot stays unchanged");
  } finally {
    await received?.partialServer.stop();
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});

test("Guest fails over to a replacement Seed announced after a mid-transfer source loss (#668)", {
  timeout: 20_000,
}, async () => {
  const context = await fixture({
    assetFiles: { "Assets/First.txt": "first chunk\n", "Assets/Second.txt": "second chunk\n" },
  });
  const runningSeeds = [];
  let observer;
  let received;
  try {
    // The first Seed keeps advertising the signed Baseline but stops serving
    // the second chunk, so its failure is a source failure, not a registry
    // change. The replacement appears only after that failure.
    const servingStore = context.publication.store;
    const secondChunk = uniqueManifestChunks(context.publication.manifest)[1];
    context.publication.store = {
      has: (...arguments_) => servingStore.has(...arguments_),
      inventory: (...arguments_) => servingStore.inventory(...arguments_),
      async read(hash, size) {
        if (hash === secondChunk.hash) throw new Error("simulated lost Seed content");
        return servingStore.read(hash, size);
      },
    };
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    context.publication.store = servingStore;
    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });

    let lost = false;
    const diagnostics = [];
    const sync = guest.syncFromSnapshot({
      projectId: context.projectId,
      snapshot: selected,
      coordinator: observer,
      maxConcurrency: 1,
      retryRounds: 0,
      seedRegistryWaitMilliseconds: 5_000,
      trustApproval: async () => true,
      onDiagnostic: (diagnostic) => diagnostics.push(diagnostic),
      onProgress: (progress) => {
        if (lost || progress.transferredChunks < 1) return;
        lost = true;
        setTimeout(() => {
          context.host.startSeed({
            publication: context.publication, sessionId: "editors",
            coordinatorOptions: context.options("replacement"),
          }).then((seed) => runningSeeds.push(seed), () => {});
        }, 250);
      },
    });
    received = await sync;
    assert.ok(lost, "the first Seed transferred a chunk before its content was lost");
    assert.equal(received.activation.state, "Complete");
    assert.equal(received.download.resumedChunks, 1, "verified chunks are reused by the bounded second round");
    assert.ok(diagnostics.some((diagnostic) => diagnostic.operation === "chunk" && diagnostic.errorKind),
      "the first Seed's chunk failure is retained as evidence");
    assert.equal(await readFile(path.join(received.activation.activePath, "Assets", "First.txt"), "utf8"),
      "first chunk\n");
    assert.equal(await readFile(path.join(received.activation.activePath, "Assets", "Second.txt"), "utf8"),
      "second chunk\n");
  } finally {
    await received?.partialServer.stop();
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});

for (const [change, testName] of [
  ["replacement", "Guest retries a replacement already observed while the selected Seed was still failing (#668)"],
  ["replacement-without-events",
    "Guest retries an already registered replacement through a Coordinator view without events (#668)"],
  ["disconnect", "Guest preserves the transfer failure when the Coordinator closes before the selected Seed fails (#668)"],
  ["revision", "Guest rejects a new Baseline observed before the selected Seed fails (#668)"],
]) test(testName, {
  timeout: 20_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Replacement.txt": "replacement bytes\n" } });
  const seeds = [];
  const { promise: failedChunkRequested, resolve: entered } = Promise.withResolvers();
  const { promise: allowFailure, resolve: release } = Promise.withResolvers();
  let observer;
  let transfer;
  let received;
  try {
    const servingStore = context.publication.store;
    const asset = context.publication.manifest.files.find(file => file.path === "Assets/Replacement.txt");
    const missingHash = asset.chunks[0].hash;
    context.publication.store = {
      has: (...args) => servingStore.has(...args),
      inventory: (...args) => servingStore.inventory(...args),
      async read(hash, size) {
        if (hash === missingHash) {
          entered();
          await allowFailure;
          throw new Error("selected Seed lost a chunk after accepting the request");
        }
        return servingStore.read(hash, size);
      },
    };
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    seeds.push(initial);
    context.publication.store = servingStore;

    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    assert.deepEqual(selected.peers.map(peer => peer.connectionId), [initial.coordinator.connectionId]);
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
    const diagnostics = [];
    // A caller may pass a view of the live registry without on/off. It has
    // nothing to wait for, but must still retry a source already registered
    // when the selected Seed fails, as before the bounded wait existed.
    const coordinator = change === "replacement-without-events" ? {
      get snapshot() { return observer.snapshot; },
      get sessionId() { return observer.sessionId; },
      get connectionId() { return observer.connectionId; },
      connect: () => observer.connect(),
      announce: update => observer.announce(update),
      close: () => observer.close(),
    } : observer;
    transfer = guest.syncFromSnapshot({
      projectId: context.projectId, snapshot: selected, coordinator,
      maxConcurrency: 1, retryRounds: 0, seedRegistryWaitMilliseconds: 250,
      trustApproval: async () => true, onDiagnostic: diagnostic => diagnostics.push(diagnostic),
    });
    await Promise.race([failedChunkRequested, transfer.then(() => assert.fail("receive finished before the Seed request"))]);

    if (!change.startsWith("replacement")) {
      if (change === "disconnect") {
        const closed = once(observer, "close", { signal: AbortSignal.timeout(5_000) });
        observer.close();
        await closed;
        assert.equal(observer.snapshot, null);
      } else {
        const changed = once(observer, "project_baseline_changed", { signal: AbortSignal.timeout(5_000) });
        void changed.catch(() => {}); // startSeed can fail before the event.
        const next = await context.host.preparePublication({
          projectRoot: path.join(context.root, "source"), projectId: context.projectId, baselineRevision: 2,
        });
        seeds.push(await context.host.startSeed({
          publication: next, sessionId: "editors", coordinatorOptions: context.options("revision-2"), publish: true,
        }));
        await changed;
        assert.equal(observer.snapshot.baseline.baselineRevision, 2);
      }
      assert.equal(diagnostics.some(row => row.operation === "chunk"), false);
      release();
      await assert.rejects(transfer, { code: change === "disconnect" ? "direct_transfer_unavailable" : "project_update_stale" });
      assert.equal(diagnostics.some(row => row.operation === "seed_registry_wait"), false);
      return;
    }

    const joined = once(observer, "project_peer_joined", { signal: AbortSignal.timeout(5_000) });
    void joined.catch(() => {}); // startSeed can fail before the event.
    const replacement = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("replacement"),
    });
    seeds.push(replacement);
    const [event] = await joined;
    assert.equal(event.peer.connectionId, replacement.coordinator.connectionId);
    assert.ok(observer.snapshot.peers.some(peer => peer.connectionId === replacement.coordinator.connectionId));
    assert.equal(diagnostics.some(diagnostic => diagnostic.operation === "chunk"), false,
      "the real registry event arrived before the original attempt ended");
    release();

    received = await transfer;
    assert.equal(received.activation.state, "Complete");
    assert.ok(diagnostics.some(diagnostic => diagnostic.operation === "chunk" && diagnostic.errorKind));
    assert.equal(await readFile(path.join(received.activation.activePath, "Assets", "Replacement.txt"), "utf8"),
      "replacement bytes\n");
    assert.equal(diagnostics.some(diagnostic => diagnostic.operation === "seed_registry_wait"), false,
      "a Seed already present in the registry does not require waiting for a second event");
  } finally {
    release();
    await transfer?.catch(() => {});
    await received?.partialServer.stop();
    observer?.close();
    for (const seed of seeds.reverse()) await seed.stop();
    await context.close();
  }
});

test("Guest stops waiting at the bounded limit when no replacement Seed appears (#668)", {
  timeout: 20_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Only.txt": "no replacement\n" } });
  const runningSeeds = [];
  let observer;
  try {
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    await initial.stop();
    await once(observer, "project_peer_left");
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
    const start = Date.now();
    await assert.rejects(guest.syncFromSnapshot({
      projectId: context.projectId,
      snapshot: selected,
      coordinator: observer,
      maxConcurrency: 1,
      retryRounds: 0,
      seedRegistryWaitMilliseconds: 600,
      trustApproval: async () => true,
    }), { code: "baseline_unavailable" });
    const elapsed = Date.now() - start;
    assert(elapsed >= 600, `the Guest waited the bounded window before failing (${elapsed} ms)`);
    assert(elapsed < 5_000, `the bounded wait must not become an unbounded retry (${elapsed} ms)`);
  } finally {
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});

test("Guest never moves to a Baseline published while it waits for a Seed (#668)", {
  timeout: 25_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Pinned.txt": "pinned revision\n" } });
  const runningSeeds = [];
  let observer;
  let publishing;
  try {
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    await initial.stop();
    await once(observer, "project_peer_left");
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
    const sync = guest.syncFromSnapshot({
      projectId: context.projectId,
      snapshot: selected,
      coordinator: observer,
      maxConcurrency: 1,
      retryRounds: 0,
      seedRegistryWaitMilliseconds: 5_000,
      trustApproval: async () => true,
    });
    sync.catch(() => {});
    setTimeout(() => {
      publishing = (async () => {
        const revision2 = await context.host.preparePublication({
          projectRoot: path.join(context.root, "source"), projectId: context.projectId, baselineRevision: 2,
        });
        runningSeeds.push(await context.host.startSeed({
          publication: revision2, sessionId: "editors",
          coordinatorOptions: context.options("revision-2"), publish: true,
        }));
      })().catch(() => {});
    }, 250);
    await assert.rejects(sync, { code: "project_update_stale" });
  } finally {
    await publishing;
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});

test("Coordinator loss during the live Seed wait reports the attempt failure, not a changed Baseline (#668)", {
  timeout: 20_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Closed.txt": "coordinator lost\n" } });
  const runningSeeds = [];
  let observer;
  try {
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    await initial.stop();
    await once(observer, "project_peer_left");
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
    const start = Date.now();
    const sync = guest.syncFromSnapshot({
      projectId: context.projectId,
      snapshot: selected,
      coordinator: observer,
      maxConcurrency: 1,
      retryRounds: 0,
      seedRegistryWaitMilliseconds: 5_000,
      trustApproval: async () => true,
    });
    sync.catch(() => {});
    setTimeout(() => observer.close(), 150);
    await assert.rejects(sync, { code: "baseline_unavailable" });
    assert(Date.now() - start < 2_000, "Coordinator loss ends the wait instead of holding it open");
  } finally {
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});

test("Guest cancellation interrupts the live Seed wait (#668)", {
  timeout: 20_000,
}, async () => {
  const context = await fixture({ assetFiles: { "Assets/Cancel.txt": "cancelled\n" } });
  const runningSeeds = [];
  let observer;
  try {
    const initial = await context.host.startSeed({
      publication: context.publication, sessionId: "editors",
      coordinatorOptions: context.options("initial"), publish: true,
    });
    runningSeeds.push(initial);
    observer = new CoordinatorClient(context.options("guest"));
    const selected = await observer.connect();
    await initial.stop();
    await once(observer, "project_peer_left");
    const guest = new ProjectPeerEngine({ managedRoot: path.join(context.root, "guest") });
    const controller = new AbortController();
    const start = Date.now();
    setTimeout(() => controller.abort(), 150);
    await assert.rejects(guest.syncFromSnapshot({
      projectId: context.projectId,
      snapshot: selected,
      coordinator: observer,
      maxConcurrency: 1,
      retryRounds: 0,
      seedRegistryWaitMilliseconds: 5_000,
      trustApproval: async () => true,
      signal: controller.signal,
    }), { code: "download_cancelled" });
    assert(Date.now() - start < 2_000, "cancellation must not wait for the registry window");
  } finally {
    observer?.close();
    for (const seed of runningSeeds.reverse()) await seed.stop();
    await context.close();
  }
});
