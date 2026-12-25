import assert from "node:assert/strict";
import test from "node:test";
import { createHash, randomUUID } from "node:crypto";
import { access, mkdir, readFile, readdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { createBootstrapInvite } from "../src/bootstrap-invite.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { descriptorCoordinatorFields } from "../src/coordinator-client.mjs";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { prepareGuestDestination } from "../src/guest-destination.mjs";
import { prepareGuestStateRoot } from "../src/guest-state.mjs";
import { TeamForgeGuestOrchestrator, guestErrorInfo } from "../src/guest-orchestrator.mjs";
import { readGuestTrustPin } from "../src/guest-trust.mjs";
import { createInvite } from "../src/invite.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

function sessionCode({ projectId, projectUuid, sessionId, serverAddress, realtimePath }) {
  return `TF1.${Buffer.from(JSON.stringify({
    format: "teamforge-join-v1",
    productVersion: "0.5.1",
    serverAddress,
    realtimePath,
    projectId,
    projectUuid,
    sessionId,
    hostDisplayName: "Host",
    createdUtc: "2026-08-14T08:00:00.000Z",
    sceneBaseline: {
      scenePath: "Assets/Scenes/Main.unity",
      sceneGuid: "1".repeat(32),
      sha256: "2".repeat(64),
    },
  }), "utf8").toString("base64url")}`;
}

async function transferFixture(root, { large = false, maxBytesPerSecond = 0 } = {}) {
  const sourceRoot = path.join(root, "source");
  const assets = large
    ? Object.fromEntries(Array.from({ length: 6 }, (_, index) => [
        `Assets/Payload-${index}.bin`, Buffer.alloc(65_536, index + 1),
      ]))
    : { "Assets/Guest.txt": "safe guest project\n" };
  await createUnityProject(sourceRoot, {
    assetFiles: assets,
    dependencies: { "com.eunsung.teamforge": "file:com.eunsung.teamforge" },
  });
  const packageRoot = path.join(sourceRoot, "Packages", "com.eunsung.teamforge");
  await mkdir(packageRoot, { recursive: true });
  await writeFile(path.join(packageRoot, "package.json"), `${JSON.stringify({
    name: "com.eunsung.teamforge", version: "0.5.1",
  })}\n`);
  const ownerEngine = new ProjectPeerEngine({ managedRoot: path.join(root, "owner-managed") });
  const publication = await ownerEngine.preparePublication({
    projectRoot: sourceRoot,
    projectId: "guest-bootstrap-project",
    baselineRevision: 1,
    chunkSize: 65_536,
  });
  const sessionId = "editors";
  const serverAddress = "http://127.0.0.1:5080";
  const realtimePath = "ws";
  const projectInvite = createInvite({
    serverAddress,
    realtimePath,
    projectId: publication.project.projectId,
    projectUuid: publication.project.projectUuid,
    sessionId,
    ownerIdentity: publication.ownerIdentity,
  });
  const bootstrapInvite = createBootstrapInvite({
    projectInvite,
    sessionJoinCode: sessionCode({
      projectId: publication.project.projectId,
      projectUuid: publication.project.projectUuid,
      sessionId,
      serverAddress,
      realtimePath,
    }),
    ownerIdentity: publication.ownerIdentity,
  });
  const transferToken = createTransferToken();
  const seed = new DirectTransferServer({
    projectUuid: publication.project.projectUuid,
    sessionId,
    manifest: publication.manifest,
    descriptor: publication.descriptor,
    store: publication.store,
    transferToken,
    maxBytesPerSecond,
  });
  const bound = await seed.start();
  const snapshot = {
    type: "project_registry_snapshot",
    protocolVersion: 1,
    projectId: publication.project.projectId,
    projectUuid: publication.project.projectUuid,
    baseline: {
      ...descriptorCoordinatorFields(publication.descriptor),
      projectId: publication.project.projectId,
      publishedConnectionId: "owner",
      publishedUserId: "owner-user",
      publishedAtUnixMs: Date.now(),
    },
    peers: [{
      connectionId: "owner-seed",
      projectUuid: publication.project.projectUuid,
      baselineRevision: 1,
      manifestHash: publication.manifest.manifestHash,
      seedRank: 0,
      endpoint: bound.endpoint,
      transferToken,
    }],
    serverTimestampUnixMs: Date.now(),
  };
  const coordinatorFactory = () => ({
    sessionId,
    snapshot,
    async connect() { return snapshot; },
    async announce() { return {}; },
    close() {},
  });
  return { publication, projectInvite, bootstrapInvite, seed, snapshot, coordinatorFactory };
}

function approveTrust(orchestrator, events) {
  orchestrator.on("guestEvent", (event) => {
    events.push(event);
    if (event.event === "trust") {
      orchestrator.trust({ challengeId: event.challengeId, approved: true });
    }
  });
}

test("Guest inspect during a receive does not replace the active transfer diagnostics", async () => {
  const root = await temporaryRoot();
  let rejectConnect;
  const orchestrator = new TeamForgeGuestOrchestrator({
    engineFactory: () => ({
      importInviteValue: async () => ({ project: {} }),
      metadataRoot: () => path.join(root, "metadata"),
    }),
    managedStoreFactory: () => ({ validatedCurrent: async () => null }),
    coordinatorFactory: () => ({
      connect: () => new Promise((_resolve, reject) => { rejectConnect = reject; }),
      close() {},
    }),
  });
  const invite = JSON.stringify(createInvite({
    serverAddress: "http://127.0.0.1:5080",
    realtimePath: "ws",
    projectId: "inspect-race-fixture",
    projectUuid: randomUUID(),
    sessionId: "editors",
    ownerIdentity: generateIdentity("Fixture Owner"),
  }));
  const managedRoot = path.join(root, "managed");
  const stateRoot = path.join(root, "state");
  await orchestrator.inspect({ invite, managedRoot, stateRoot });
  assert.equal(orchestrator.diagnostics().transferState, "inspected",
    "An idle inspection must still update diagnostic state");
  let signalConnecting;
  const connecting = new Promise((resolve) => { signalConnecting = resolve; });
  orchestrator.on("guestEvent", (event) => {
    if (event.state === "Connecting") signalConnecting();
  });
  const receiving = orchestrator.start({ invite, managedRoot, stateRoot });
  try {
    await Promise.race([
      connecting,
      new Promise((_resolve, reject) => {
        setTimeout(() => reject(new Error("fixture_connect_timeout")), 5000).unref();
      }),
    ]);
    assert.equal(orchestrator.diagnostics().transferState, "Connecting");
    const inspected = await orchestrator.inspect({ invite, managedRoot, stateRoot });
    assert.equal(inspected.destinationState, "managed");
    assert.equal(orchestrator.diagnostics().transferState, "Connecting",
      "A read-only inspect must not replace the active receive diagnostic state");
  } finally {
    orchestrator.cancel();
    rejectConnect?.(new Error("fixture_connection_closed"));
    await assert.rejects(receiving, { code: "guest_cancelled" });
    await cleanup(root);
  }
});

test("Guest rejects an individual managed Project UUID directory as the Projects root", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const managedRoot = path.join(root, "TeamForge Projects");
    await prepareGuestDestination({ destinationRoot: managedRoot });
    const projectRoot = path.join(managedRoot, fixture.projectInvite.projectUuid);
    await mkdir(path.join(projectRoot, "metadata"), { recursive: true });
    await writeFile(path.join(projectRoot, "metadata", "project.json"), JSON.stringify({
      schemaVersion: 1,
      productVersion: "0.5.1",
      projectId: fixture.projectInvite.projectId,
      projectUuid: fixture.projectInvite.projectUuid,
      createdAtUnixMs: Date.now(),
    }));
    const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    await assert.rejects(
      () => orchestrator.inspect({
        invite: JSON.stringify(fixture.bootstrapInvite),
        managedRoot: projectRoot,
        stateRoot: path.join(root, "state"),
      }),
      (error) => error?.code === "destination_is_project_directory",
    );

    await writeFile(path.join(managedRoot, ".teamforge-managed-root.json"), "{damaged");
    await assert.rejects(
      () => orchestrator.inspect({
        invite: JSON.stringify(fixture.bootstrapInvite),
        managedRoot: projectRoot,
        stateRoot: path.join(root, "state"),
      }),
      (error) => error?.code === "invalid_guest_destination_marker",
    );
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest bootstrap pins signed invite first, explicitly trusts, atomically activates, and writes state-only handoff", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const managedRoot = path.join(root, "TeamForge Projects");
    const stateRoot = path.join(root, "LocalAppData", "TeamForge", "Launcher");
    const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    const inspected = await orchestrator.inspect({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(inspected.destinationState, "available");
    assert.equal(inspected.includesRealtimeSession, true);
    await assert.rejects(() => access(managedRoot));
    await assert.rejects(() => access(stateRoot));

    const events = [];
    approveTrust(orchestrator, events);
    const result = await orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot,
      stateRoot,
      authenticationToken: "stdin-only-secret",
    });
    assert.equal(result.unityVersion, "6000.3.21f1");
    assert.equal(result.activePath.startsWith(`${managedRoot}${path.sep}`), true);
    assert.equal(result.handoffPath.startsWith(`${stateRoot}${path.sep}`), true);
    assert.equal(result.handoffPath.startsWith(`${result.activePath}${path.sep}`), false);
    const handoffBytes = await readFile(result.handoffPath);
    assert.equal(createHash("sha256").update(handoffBytes).digest("hex"), result.handoffSha256);
    const handoff = JSON.parse(handoffBytes.toString("utf8"));
    assert.deepEqual(Object.keys(handoff).sort(), [
      "activeProjectPath", "baselineRevision", "createdAtUnixMs", "descriptorHash", "manifestHash",
      "ownerKeyId", "projectUuid", "publisherKeyId", "schemaVersion", "sessionJoinCode",
    ]);
    assert.equal(handoff.activeProjectPath, result.activePath);
    assert.equal(handoff.ownerKeyId, fixture.projectInvite.ownerKeyId);
    assert.equal(JSON.stringify(handoff).includes("stdin-only-secret"), false);
    const storedInvite = JSON.parse(await readFile(path.join(
      managedRoot, fixture.projectInvite.projectUuid, "metadata", "invite.json",
    ), "utf8"));
    assert.deepEqual(storedInvite, fixture.projectInvite);
    const guestStateRoot = path.join(stateRoot, "guest-core");
    const trust = await readGuestTrustPin(guestStateRoot, fixture.projectInvite.projectUuid);
    assert.equal(trust.state, "valid");
    assert.equal(trust.pin.ownerKeyId, fixture.projectInvite.ownerKeyId);
    assert.equal(trust.pin.publisherKeyId, fixture.publication.descriptor.publisherKeyId);
    assert.equal(events.filter((event) => event.event === "trust").length, 1);

    const inspectedExisting = await orchestrator.inspect({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(inspectedExisting.previousVerifiedActiveAvailable, true);
    assert.equal(inspectedExisting.activeRevision, fixture.publication.descriptor.baselineRevision);
    assert.equal(inspectedExisting.activeManifestHash, fixture.publication.manifest.manifestHash);

    const trustedRepeat = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    const repeatEvents = [];
    trustedRepeat.on("guestEvent", (event) => repeatEvents.push(event));
    await trustedRepeat.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(repeatEvents.some((event) => event.event === "trust"), false);

    await writeFile(trust.destination, "{damaged", "utf8");
    const corruptRepeat = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    const corruptEvents = [];
    approveTrust(corruptRepeat, corruptEvents);
    await corruptRepeat.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(corruptEvents.some((event) => event.event === "trust" && event.reason === "invalid"), true);
    assert.equal((await readGuestTrustPin(guestStateRoot, fixture.projectInvite.projectUuid)).state, "valid");

    const legacyRoot = path.join(root, "legacy-projects");
    const legacyState = path.join(root, "legacy-state");
    const legacy = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    approveTrust(legacy, []);
    const legacyResult = await legacy.start({
      invite: JSON.stringify(fixture.projectInvite), managedRoot: legacyRoot, stateRoot: legacyState,
    });
    assert.equal(legacyResult.handoffPath, "");
    assert.equal(legacyResult.handoffSha256, "");
    await assert.rejects(() => access(path.join(legacyState, "guest-core", "handoff")));
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

test("Guest failed trust-pin persistence never commits a new Active pointer", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    const state = await prepareGuestStateRoot({ stateRoot, destinationRoot: managedRoot });
    // A directory where the pin file belongs passes the state-root directory
    // checks, but the atomic trust-pin rename must fail with EISDIR.
    await mkdir(path.join(state.guestRoot, "trust", `${fixture.projectInvite.projectUuid}.json`),
      { recursive: true });
    const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    const events = [];
    approveTrust(orchestrator, events);
    let failure;
    await assert.rejects(() => orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    }), (error) => {
      failure = error;
      return true;
    });
    assert.equal(events.filter((event) => event.event === "trust").length, 1);
    const pointer = path.join(managedRoot, fixture.projectInvite.projectUuid, "metadata", "current.json");
    await assert.rejects(() => access(pointer), { code: "ENOENT" },
      "A failed trust-pin commit must not select a new Active Project");
    assert.equal(failure.code, "guest_trust_persist_failed");
    assert.equal(guestErrorInfo(failure).technicalDetail.includes(stateRoot), false,
      "Trust persistence errors must not expose a local absolute path");
    await assert.rejects(() => access(path.join(state.guestRoot, "handoff")), { code: "ENOENT" });
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest Publisher trust challenge accepts only the first decision", { timeout: 10_000 }, async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    const decisions = [];
    orchestrator.on("guestEvent", (event) => {
      if (event.event !== "trust") return;
      decisions.push(orchestrator.trust({ challengeId: event.challengeId, approved: false }));
      try {
        decisions.push(orchestrator.trust({ challengeId: event.challengeId, approved: true }));
      } catch (error) {
        decisions.push({ errorCode: error.code });
      }
    });
    await assert.rejects(orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    }), { code: "publisher_not_trusted" });
    assert.deepEqual(decisions, [
      { accepted: true, approved: false },
      { errorCode: "invalid_trust_decision" },
    ], "A second decision must not acknowledge an already-settled challenge");
    assert.equal((await readGuestTrustPin(path.join(root, "state", "guest-core"),
      fixture.projectInvite.projectUuid)).state, "missing");
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

for (const interruption of ["pause", "cancel"]) {
  test(`Guest rejects trust decisions after interruption (${interruption})`, { timeout: 10_000 }, async () => {
    const root = await temporaryRoot();
    let fixture;
    let orchestrator;
    try {
      fixture = await transferFixture(root);
      orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
      let trustDecision;
      let sawChallenge = false;
      orchestrator.on("guestEvent", (event) => {
        if (event.event !== "trust") return;
        sawChallenge = true;
        orchestrator[interruption]();
        try {
          trustDecision = orchestrator.trust({ challengeId: event.challengeId, approved: true });
        } catch (error) {
          trustDecision = { errorCode: error.code };
        }
        if (interruption === "pause") orchestrator.cancel();
      });
      const operation = orchestrator.start({
        invite: JSON.stringify(fixture.bootstrapInvite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      });
      await assert.rejects(operation, { code: "guest_cancelled" });
      assert.equal(sawChallenge, true, "The interruption must occur during a real trust challenge");
      assert.deepEqual(trustDecision, { errorCode: "invalid_trust_decision" },
        "A trust decision submitted after accepted pause/cancel must not be acknowledged");
      assert.equal((await readGuestTrustPin(path.join(root, "state", "guest-core"),
        fixture.projectInvite.projectUuid)).state, "missing");
    } finally {
      orchestrator?.cancel();
      await fixture?.seed.stop().catch(() => {});
      await cleanup(root);
    }
  });
}

test("Guest pause reconnects and resumes verified chunks without activating a partial Project", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root, { large: true, maxBytesPerSecond: 131_072 });
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      syncOptions: { maxConcurrency: 1 },
    });
    const events = [];
    let pauseSent = false;
    orchestrator.on("guestEvent", (event) => {
      events.push(event);
      if (!pauseSent && event.event === "progress" && event.completedChunks >= 1 && event.remainingBytes > 0) {
        pauseSent = true;
        orchestrator.pause();
      } else if (event.event === "paused") {
        orchestrator.resume();
      } else if (event.event === "trust") {
        orchestrator.trust({ challengeId: event.challengeId, approved: true });
      }
    });
    const result = await orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(pauseSent, true);
    assert(events.some((event) => event.event === "paused"), true);
    assert(events.some((event) => event.event === "resumed"), true);
    assert(events.some((event) => event.event === "progress" && event.resumedChunks >= 1), true);
    assert.equal(await readFile(path.join(result.activePath, "Assets", "Payload-5.bin")).then((value) => value.length), 65_536);
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

test("Guest cancel leaves verified chunks resumable and never creates an Active pointer", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root, { large: true, maxBytesPerSecond: 131_072 });
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    const first = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      syncOptions: { maxConcurrency: 1 },
    });
    let cancelled = false;
    first.on("guestEvent", (event) => {
      if (!cancelled && event.event === "progress" && event.completedChunks >= 1 && event.remainingBytes > 0) {
        cancelled = true;
        first.cancel();
      }
    });
    await assert.rejects(() => first.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    }), { code: "guest_cancelled" });
    assert.equal(cancelled, true);
    const metadataRoot = path.join(managedRoot, fixture.projectInvite.projectUuid, "metadata");
    await assert.rejects(() => access(path.join(metadataRoot, "current.json")));
    const chunksRoot = path.join(metadataRoot, "chunks");
    const storedChunkDirectories = await readdir(chunksRoot);
    assert(storedChunkDirectories.length > 0);

    const resumed = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      syncOptions: { maxConcurrency: 1 },
    });
    const events = [];
    approveTrust(resumed, events);
    const result = await resumed.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });
    assert(events.some((event) => event.event === "progress" && event.resumedChunks >= 1));
    assert.equal(await access(result.activePath).then(() => true), true);
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

test("Guest cancels within a paced Chunk body and the same invite resumes verified data (#675)", {
  timeout: 20_000,
}, async (t) => {
  const root = await temporaryRoot();
  let fixture;
  let first;
  let resumed;
  try {
    fixture = await transferFixture(root, { large: true, maxBytesPerSecond: 65_536 });
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    const metadataRoot = path.join(managedRoot, fixture.projectInvite.projectUuid, "metadata");
    const cache = new ChunkStore(path.join(metadataRoot, "chunks"));
    const assets = fixture.publication.manifest.files.filter(file => file.path.startsWith("Assets/Payload-"));
    const [prior, interrupted] = assets.map(file => file.chunks[0]);
    assert.equal(assets.length, 6);
    assert.notEqual(prior.hash, interrupted.hash);
    const request = { invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot };
    const options = { coordinatorFactory: fixture.coordinatorFactory, syncOptions: { maxConcurrency: 1 } };
    first = new TeamForgeGuestOrchestrator(options);
    resumed = new TeamForgeGuestOrchestrator(options);

    const fetch = globalThis.fetch;
    const seed = new URL(fixture.snapshot.peers[0].endpoint);
    const reads = new Map();
    let interruptNext = true;
    let firstBodySlice;
    t.mock.method(globalThis, "fetch", async (input, init) => {
      const url = new URL(input);
      const prefix = seed.pathname + "/chunks/";
      if (url.origin !== seed.origin || !url.pathname.startsWith(prefix)) return fetch(input, init);
      const hash = url.pathname.slice(prefix.length);
      reads.set(hash, (reads.get(hash) ?? 0) + 1);
      const response = await fetch(input, init);
      if (!interruptNext || hash !== interrupted.hash || !response.ok || !response.body) return response;
      interruptNext = false;
      // Signal on a streaming read of real localhost response bytes, not on a timer,
      // response headers, or a Chunk that has already been fully stored.
      const observed = response.body.pipeThrough(new TransformStream({
        transform(bytes, stream) {
          if (!firstBodySlice && bytes.length > 0) {
            firstBodySlice = Buffer.from(bytes);
            first.cancel();
          }
          stream.enqueue(bytes);
        },
      }));
      return new Response(observed, { status: response.status, headers: response.headers });
    });

    await assert.rejects(first.start(request), { code: "guest_cancelled" });
    assert.ok(firstBodySlice && firstBodySlice.length > 0 && firstBodySlice.length < interrupted.size);
    const expected = await fixture.publication.store.read(interrupted.hash, interrupted.size);
    assert.deepEqual(firstBodySlice, expected.subarray(0, firstBodySlice.length));
    assert.equal(await cache.has(prior.hash, prior.size, true), true);
    assert.equal(await cache.has(interrupted.hash, interrupted.size, true), false);
    await assert.rejects(access(path.join(metadataRoot, "current.json")), { code: "ENOENT" });
    assert.deepEqual(await readdir(path.join(managedRoot, fixture.projectInvite.projectUuid, "active")).catch(error => {
      if (error.code === "ENOENT") return [];
      throw error;
    }), []);
    assert.equal(reads.get(prior.hash), 1);
    assert.equal(reads.get(interrupted.hash), 1);

    const sizes = new Map(fixture.publication.manifest.files.flatMap(file => file.chunks.map(chunk => [chunk.hash, chunk.size])));
    const totalUniqueBytes = [...sizes.values()].reduce((sum, size) => sum + size, 0);
    let reusedBytes = 0;
    for (const [hash, size] of sizes) {
      if (await cache.has(hash, size, true)) reusedBytes += size;
    }
    assert.ok(reusedBytes > 0 && reusedBytes < totalUniqueBytes);

    const events = [];
    approveTrust(resumed, events);
    const result = await resumed.start(request);
    assert.ok(events.some(event => event.event === "progress" && event.resumedChunks >= 1));
    const verified = events.findLast(event => event.event === "progress" &&
      event.state === "Verifying" && Number.isInteger(event.completedChunks));
    assert.ok(verified, "must report the real completed chunk verification");
    assert.equal(verified.totalBytes, totalUniqueBytes);
    assert.equal(verified.completedBytes, totalUniqueBytes);
    assert.equal(verified.resumedBytes, reusedBytes);
    assert.equal(verified.transferredBytes, totalUniqueBytes - reusedBytes);
    assert.equal(verified.remainingBytes, 0);
    assert.equal(reads.get(prior.hash), 1, "retry must reuse the previously verified Chunk");
    assert.equal(reads.get(interrupted.hash), 2, "retry must fetch the incomplete Chunk again");
    for (const file of assets) {
      const bytes = await readFile(path.join(result.activePath, file.path));
      assert.deepEqual(bytes, await fixture.publication.store.read(file.chunks[0].hash, file.size));
    }
  } finally {
    first?.cancel();
    resumed?.cancel();
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

test("Guest cancel during local preparation prevents any Coordinator connection", async () => {
  const root = await temporaryRoot();
  try {
    const owner = generateIdentity("Owner");
    const invite = createInvite({
      serverAddress: "https://coordinator.invalid",
      realtimePath: "ws",
      projectId: "cancel-before-connect",
      projectUuid: randomUUID().toLowerCase(),
      sessionId: "editors",
      ownerIdentity: owner,
    });
    let releaseImport;
    let importStarted;
    const started = new Promise((resolve) => { importStarted = resolve; });
    const gate = new Promise((resolve) => { releaseImport = resolve; });
    let coordinatorConnections = 0;
    const orchestrator = new TeamForgeGuestOrchestrator({
      engineFactory: () => ({
        async importInviteValue() {
          importStarted();
          await gate;
          return { project: { projectId: invite.projectId, projectUuid: invite.projectUuid } };
        },
      }),
      coordinatorFactory: () => {
        coordinatorConnections += 1;
        throw new Error("must not connect");
      },
    });
    const operation = orchestrator.start({
      invite: JSON.stringify(invite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    });
    await started;
    orchestrator.cancel();
    releaseImport();
    await assert.rejects(() => operation, { code: "guest_cancelled" });
    assert.equal(coordinatorConnections, 0);
  } finally {
    await cleanup(root);
  }
});

test("Guest interruption from ImportingInvite event cannot start a persistent import", { timeout: 10000 }, async () => {
  for (const interruption of ["cancel", "pause"]) {
    const root = await temporaryRoot();
    let orchestrator;
    let operation;
    try {
      const invite = createInvite({
        serverAddress: "https://coordinator.invalid",
        realtimePath: "ws",
        projectId: `interrupt-import-event-${interruption}`,
        projectUuid: randomUUID().toLowerCase(),
        sessionId: "editors",
        ownerIdentity: generateIdentity("Owner"),
      });
      let imports = 0;
      orchestrator = new TeamForgeGuestOrchestrator({
        engineFactory: () => ({
          async importInviteValue() {
            imports += 1;
            return { project: { projectId: invite.projectId, projectUuid: invite.projectUuid } };
          },
        }),
        managedStoreFactory: () => ({ validatedCurrent: async () => null }),
        coordinatorFactory: () => { throw new Error("must not connect"); },
      });
      let interrupted = false;
      const observed = Promise.withResolvers();
      orchestrator.on("guestEvent", (event) => {
        if (event.state !== "ImportingInvite") return;
        interrupted = true;
        if (interruption === "cancel") orchestrator.cancel();
        else orchestrator.pause();
        observed.resolve();
      });
      operation = orchestrator.start({
        invite: JSON.stringify(invite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      });
      operation.catch(() => {});
      if (interruption === "cancel") {
        await assert.rejects(operation, { code: "guest_cancelled" });
      } else {
        // The state event is synchronous; a paused import must await resume.
        await Promise.race([observed.promise, operation]);
        assert.equal(interrupted, true, "ImportingInvite event should be observed");
        await new Promise((resolve) => setImmediate(resolve));
        assert.equal(imports, 0, "Accepted pause must prevent work before cancellation");
        orchestrator.cancel();
        await assert.rejects(operation, { code: "guest_cancelled" });
      }
      assert.equal(interrupted, true);
      assert.equal(imports, 0, `${interruption} accepted synchronously must prevent import`);
    } finally {
      orchestrator?.cancel();
      await operation?.catch(() => {});
      await cleanup(root);
    }
  }
});

test("Guest interruption from Connecting event prevents Coordinator creation", { timeout: 10000 }, async () => {
  for (const interruption of ["cancel", "pause"]) {
    const root = await temporaryRoot();
    let orchestrator;
    let operation;
    try {
      const invite = createInvite({
        serverAddress: "https://coordinator.invalid",
        realtimePath: "ws",
        projectId: `interrupt-connect-event-${interruption}`,
        projectUuid: randomUUID().toLowerCase(),
        sessionId: "editors",
        ownerIdentity: generateIdentity("Owner"),
      });
      let connections = 0;
      orchestrator = new TeamForgeGuestOrchestrator({
        engineFactory: () => ({
          importInviteValue: async () => ({ project: {} }),
          metadataRoot: () => path.join(root, "metadata"),
        }),
        managedStoreFactory: () => ({ validatedCurrent: async () => null }),
        coordinatorFactory: () => {
          connections += 1;
          throw new Error("Coordinator must not be created after interruption");
        },
      });
      let interrupted = false;
      const observed = Promise.withResolvers();
      orchestrator.on("guestEvent", (event) => {
        if (event.state !== "Connecting") return;
        interrupted = true;
        if (interruption === "cancel") orchestrator.cancel();
        else orchestrator.pause();
        observed.resolve();
      });
      operation = orchestrator.start({
        invite: JSON.stringify(invite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      });
      operation.catch(() => {});
      if (interruption === "pause") {
        await Promise.race([observed.promise, operation]);
        assert.equal(interrupted, true, "Connecting event should be observed");
        await new Promise((resolve) => setImmediate(resolve));
        assert.equal(connections, 0, "Accepted pause must prevent work before cancellation");
        orchestrator.cancel();
      }
      await assert.rejects(operation, { code: "guest_cancelled" });
      assert.equal(interrupted, true);
      assert.equal(connections, 0, `${interruption} accepted synchronously must prevent connection`);
    } finally {
      orchestrator?.cancel();
      await operation?.catch(() => {});
      await cleanup(root);
    }
  }
});

test("Guest interruption from Receiving event cannot start transfer I/O", { timeout: 10000 }, async () => {
  for (const interruption of ["cancel", "pause"]) {
    const root = await temporaryRoot();
    let fixture;
    let orchestrator;
    let operation;
    try {
      fixture = await transferFixture(root);
      let syncCalls = 0;
      orchestrator = new TeamForgeGuestOrchestrator({
        coordinatorFactory: fixture.coordinatorFactory,
        engineFactory: (managedRoot) => {
          const engine = new ProjectPeerEngine({ managedRoot });
          engine.syncFromSnapshot = async () => {
            syncCalls += 1;
            throw new Error("Transfer must not begin after accepted interruption");
          };
          return engine;
        },
      });
      let sawReceiving;
      const receiving = new Promise((resolve) => { sawReceiving = resolve; });
      orchestrator.on("guestEvent", (event) => {
        if (event.state !== "Receiving") return;
        orchestrator[interruption]();
        sawReceiving();
      });
      operation = orchestrator.start({
        invite: JSON.stringify(fixture.bootstrapInvite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      });
      operation.catch(() => {});
      await receiving;
      if (interruption === "pause") {
        // Allow the interrupted attempt to settle into its pause gate.
        await new Promise((resolve) => setImmediate(resolve));
        orchestrator.cancel();
      }
      await assert.rejects(operation, { code: "guest_cancelled" });
      assert.equal(syncCalls, 0,
        `${interruption} accepted in Receiving event must prevent transfer I/O`);
    } finally {
      orchestrator?.cancel();
      await operation?.catch(() => {});
      await fixture?.seed.stop().catch(() => {});
      await cleanup(root);
    }
  }
});

test("Guest cancellation during pending local metadata read stops subsequent import", async () => {
  const root = await temporaryRoot();
  try {
    const invite = createInvite({
      serverAddress: "https://coordinator.invalid",
      realtimePath: "ws",
      projectId: "cancel-pending-metadata",
      projectUuid: randomUUID().toLowerCase(),
      sessionId: "editors",
      ownerIdentity: generateIdentity("Owner"),
    });
    let signalRead;
    const reading = new Promise((resolve) => { signalRead = resolve; });
    let releaseRead;
    const gate = new Promise((resolve) => { releaseRead = resolve; });
    let imports = 0;
    const orchestrator = new TeamForgeGuestOrchestrator({
      engineFactory: () => ({
        async importInviteValue() {
          imports += 1;
          return { project: { projectId: invite.projectId, projectUuid: invite.projectUuid } };
        },
      }),
      managedStoreFactory: () => ({
        async validatedCurrent() {
          signalRead();
          await gate;
          return null;
        },
      }),
      coordinatorFactory: () => { throw new Error("must not connect"); },
    });
    const operation = orchestrator.start({
      invite: JSON.stringify(invite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    });
    await reading;
    const before = orchestrator.diagnostics();
    assert.deepEqual(orchestrator.cancel(), { accepted: true, state: "Cancelling" });
    assert.throws(() => orchestrator.pause(), { code: "guest_not_receiving" },
      "A cancelled receive must not accept a new pause");
    releaseRead();
    await assert.rejects(operation, { code: "guest_cancelled" });
    assert.equal(imports, 0, "Cancellation must prevent a new persistent invite import");
    assert.deepEqual(orchestrator.diagnostics(), before,
      "Cancelled local preparation must not publish stale metadata diagnostics");
  } finally {
    await cleanup(root);
  }
});

test("Guest pause during pending metadata read defers invite import until resume", { timeout: 10000 }, async () => {
  const root = await temporaryRoot();
  let releaseRead = () => {};
  let releaseImport = () => {};
  let orchestrator;
  let operation;
  try {
    const invite = createInvite({
      serverAddress: "https://coordinator.invalid",
      realtimePath: "ws",
      projectId: "pause-pending-metadata",
      projectUuid: randomUUID().toLowerCase(),
      sessionId: "editors",
      ownerIdentity: generateIdentity("Owner"),
    });
    let signalRead;
    const reading = new Promise((resolve) => { signalRead = resolve; });
    const readGate = new Promise((resolve) => { releaseRead = resolve; });
    let signalImport;
    const importStarted = new Promise((resolve) => { signalImport = resolve; });
    const importGate = new Promise((resolve) => { releaseImport = resolve; });
    let imports = 0;
    const events = [];
    orchestrator = new TeamForgeGuestOrchestrator({
      engineFactory: () => ({
        async importInviteValue() {
          imports += 1;
          signalImport();
          await importGate;
          return { project: { projectId: invite.projectId, projectUuid: invite.projectUuid } };
        },
      }),
      managedStoreFactory: () => ({
        async validatedCurrent() {
          signalRead();
          await readGate;
          return null;
        },
      }),
      coordinatorFactory: () => { throw new Error("must not connect"); },
    });
    orchestrator.on("guestEvent", (event) => { events.push(event); });
    operation = orchestrator.start({
      invite: JSON.stringify(invite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    });
    operation.catch(() => {});
    await reading;
    assert.deepEqual(orchestrator.pause(), { accepted: true, state: "Pausing" });
    releaseRead();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(imports, 0, "Paused local preparation must not start a persistent invite import");
    assert.ok(events.some((event) => event.event === "paused"), "Pause should be observable");
    assert.ok(!events.some((event) => event.state === "ImportingInvite"),
      "No import state may be published before resume");
    assert.deepEqual(orchestrator.resume(), { accepted: true, state: "Resuming" });
    await importStarted;
    assert.equal(imports, 1, "Resume should allow the deferred import");
    orchestrator.cancel();
    releaseImport();
    await assert.rejects(operation, { code: "guest_cancelled" });
  } finally {
    orchestrator?.cancel();
    releaseRead();
    releaseImport();
    await operation?.catch(() => {});
    await cleanup(root);
  }
});

for (const interruption of ["cancel", "pause"]) {
  test(`Guest ${interruption} during pending trust-pin read prevents Coordinator connection`, { timeout: 10000 }, async () => {
    const root = await temporaryRoot();
    let orchestrator;
    let operation;
    try {
      const invite = createInvite({
        serverAddress: "https://coordinator.invalid",
        realtimePath: "ws",
        projectId: `interrupt-trust-read-${interruption}`,
        projectUuid: randomUUID().toLowerCase(),
        sessionId: "editors",
        ownerIdentity: generateIdentity("Owner"),
      });
      let signalInterrupted;
      const interrupted = new Promise((resolve) => { signalInterrupted = resolve; });
      let signalPaused;
      const paused = new Promise((resolve) => { signalPaused = resolve; });
      let coordinatorConnections = 0;
      orchestrator = new TeamForgeGuestOrchestrator({
        engineFactory: () => ({
          async importInviteValue() {
            return { project: { projectId: invite.projectId, projectUuid: invite.projectUuid } };
          },
          metadataRoot() {
            // Runs immediately before the awaited trust-pin filesystem read.
            // The microtask interrupts the pending read, not a later connect.
            queueMicrotask(() => {
              orchestrator[interruption]();
              signalInterrupted();
            });
            return path.join(root, "metadata");
          },
        }),
        coordinatorFactory: () => {
          coordinatorConnections += 1;
          return { async connect() { throw new Error("unexpected connect"); }, close() {} };
        },
      });
      orchestrator.on("guestEvent", (event) => {
        if (event.event === "paused") signalPaused();
      });
      operation = orchestrator.start({
        invite: JSON.stringify(invite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      });
      operation.catch(() => {});
      await interrupted;
      if (interruption === "pause") {
        await paused;
        orchestrator.cancel();
        assert.throws(() => orchestrator.resume(), { code: "guest_not_paused" },
          "A cancelled paused receive must not accept resume");
      }
      await assert.rejects(operation, { code: "guest_cancelled" });
      assert.equal(coordinatorConnections, 0,
        "An accepted interruption during trust-pin I/O must prevent Coordinator connection");
    } finally {
      orchestrator?.cancel();
      await operation?.catch(() => {});
      await cleanup(root);
    }
  });
}

test("Guest cancel after Active commit is refused during verified final handoff", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    let handoffStarted;
    let releaseHandoff;
    const started = new Promise((resolve) => { handoffStarted = resolve; });
    const gate = new Promise((resolve) => { releaseHandoff = resolve; });
    let createdHandoffPath = "";
    const handoffWriter = async (guestStateRoot, value) => {
      const handoffRoot = path.join(guestStateRoot, "handoff");
      await mkdir(handoffRoot, { recursive: true });
      createdHandoffPath = path.join(handoffRoot, `${randomUUID().toLowerCase()}.json`);
      const bytes = Buffer.from(`${JSON.stringify(value, null, 2)}\n`, "utf8");
      await writeFile(createdHandoffPath, bytes, { flag: "wx", mode: 0o600 });
      handoffStarted();
      await gate;
      return {
        handoffPath: createdHandoffPath,
        handoffSha256: createHash("sha256").update(bytes).digest("hex"),
      };
    };
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      handoffWriter,
    });
    const events = [];
    approveTrust(orchestrator, events);
    const operation = orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });

    await started;
    assert.deepEqual(orchestrator.cancel(), { accepted: false, state: "Committing" },
      "Once Active commit begins, a cancel cannot claim the receive was undone.");
    releaseHandoff();
    const received = await operation;
    assert.equal(events.some((event) => event.event === "state" && event.state === "Complete"), true);
    assert.equal(received.handoffPath, createdHandoffPath);
    await access(createdHandoffPath);
    assert.deepEqual(await readdir(path.dirname(createdHandoffPath)), [path.basename(createdHandoffPath)]);
    await access(path.join(managedRoot, fixture.projectInvite.projectUuid, "metadata", "current.json"));
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

for (const { interruption, legacy = false, damagedHandoff = false } of [
  { interruption: "cancel" },
  { interruption: "pause" },
  { interruption: "cancel", legacy: true },
  { interruption: "cancel", damagedHandoff: true },
]) {
  test(`Guest ${interruption} during final Seed shutdown cannot undo committed Active (${legacy ? "no handoff" : damagedHandoff ? "changed handoff fails closed" : "owned handoff cleanup"})`, { timeout: 10_000 }, async () => {
    const root = await temporaryRoot();
    let fixture;
    let orchestrator;
    let operation;
    let releaseShutdown;
    const shutdownGate = new Promise((resolve) => { releaseShutdown = resolve; });
    let shutdownStarted;
    const started = new Promise((resolve) => { shutdownStarted = resolve; });
    try {
      fixture = await transferFixture(root);
      const managedRoot = path.join(root, "projects");
      const stateRoot = path.join(root, "state");
      orchestrator = new TeamForgeGuestOrchestrator({
        coordinatorFactory: fixture.coordinatorFactory,
        engineFactory: (destination) => {
          const engine = new ProjectPeerEngine({ managedRoot: destination });
          const syncFromSnapshot = engine.syncFromSnapshot.bind(engine);
          engine.syncFromSnapshot = async (options) => {
            const result = await syncFromSnapshot(options);
            const stop = result.partialServer.stop.bind(result.partialServer);
            result.partialServer.stop = async () => {
              shutdownStarted();
              await shutdownGate;
              return stop();
            };
            return result;
          };
          return engine;
        },
      });
      const events = [];
      approveTrust(orchestrator, events);

      operation = orchestrator.start({
        invite: JSON.stringify(legacy ? fixture.projectInvite : fixture.bootstrapInvite), managedRoot, stateRoot,
      });
      await Promise.race([started, operation.then(() => assert.fail("Seed shutdown gate was not reached."))]);
      const pointerPath = path.join(managedRoot, fixture.projectInvite.projectUuid, "metadata", "current.json");
      const pointerBytes = await readFile(pointerPath);
      const pointer = JSON.parse(pointerBytes);
      const activePath = path.join(managedRoot, fixture.projectInvite.projectUuid, ...pointer.activeRelativePath.split("/"));
      const handoffRoot = path.join(stateRoot, "guest-core", "handoff");
      await mkdir(handoffRoot, { recursive: true });
      const [newHandoff] = await readdir(handoffRoot);
      assert.equal(Boolean(newHandoff), !legacy, "Only a Collaboration Invite should publish a handoff before shutdown.");
      const priorHandoffPath = path.join(handoffRoot, `${randomUUID()}.json`);
      const priorHandoffBytes = legacy ? Buffer.from("unrelated prior handoff\n")
        : await readFile(path.join(handoffRoot, newHandoff));
      await writeFile(priorHandoffPath, priorHandoffBytes, { flag: "wx", mode: 0o600 });
      const changedBytes = Buffer.from("handoff changed after publication\n");
      if (damagedHandoff) await writeFile(path.join(handoffRoot, newHandoff), changedBytes);

      if (interruption === "cancel") {
        assert.deepEqual(orchestrator.cancel(), { accepted: false, state: "Committing" },
          "Cancellation must not appear successful after irreversible activation begins.");
      } else {
        assert.throws(() => orchestrator.pause(), { code: "guest_not_receiving" },
          "Pausing after activation commits would misrepresent the Active state.");
        assert.throws(() => orchestrator.resume(), { code: "guest_not_paused" });
      }
      releaseShutdown();
      if (damagedHandoff) {
        await assert.rejects(operation, { code: "guest_handoff_integrity_failed" });
        assert.equal(events.some((event) => event.event === "state" && event.state === "Complete"), false);
        assert.deepEqual(await readFile(path.join(handoffRoot, newHandoff)), changedBytes,
          "A tampered handoff must not be served, overwritten, or removed by another actor.");
      } else {
        const result = await operation;
        assert.equal(result.activePath, activePath);
        assert.equal(events.some((event) => event.event === "state" && event.state === "Complete"), true);
        assert.equal(orchestrator.diagnostics().transferState, "Complete");
        if (newHandoff) {
          assert.equal(result.handoffPath, path.join(handoffRoot, newHandoff));
          assert.deepEqual(await readFile(result.handoffPath), priorHandoffBytes,
            "The exact verified handoff must remain available after final Seed shutdown.");
        } else {
          assert.equal(result.handoffPath, "");
          assert.deepEqual(await readdir(handoffRoot), [path.basename(priorHandoffPath)]);
        }
      }
      assert.deepEqual(await readFile(priorHandoffPath), priorHandoffBytes,
        "An unrelated older handoff must be preserved.");
      assert.deepEqual(await readFile(pointerPath), pointerBytes,
        "Refused cancellation cannot rewrite or roll back an already committed Active pointer.");
      assert.equal(await readFile(path.join(activePath, "Assets", "Guest.txt"), "utf8"), "safe guest project\n");
    } finally {
      releaseShutdown();
      orchestrator?.cancel();
      await operation?.catch(() => {});
      await fixture?.seed.stop().catch(() => {});
      await cleanup(root);
    }
  });
}

test("Guest pause during final handoff is refused without duplicating a verified handoff", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const managedRoot = path.join(root, "projects");
    const stateRoot = path.join(root, "state");
    let firstHandoffStarted;
    let releaseFirstHandoff;
    const firstStarted = new Promise((resolve) => { firstHandoffStarted = resolve; });
    const firstGate = new Promise((resolve) => { releaseFirstHandoff = resolve; });
    const createdHandoffPaths = [];
    const handoffWriter = async (guestStateRoot, value) => {
      const handoffRoot = path.join(guestStateRoot, "handoff");
      await mkdir(handoffRoot, { recursive: true });
      const destination = path.join(handoffRoot, `${randomUUID().toLowerCase()}.json`);
      const bytes = Buffer.from(`${JSON.stringify(value, null, 2)}\n`, "utf8");
      await writeFile(destination, bytes, { flag: "wx", mode: 0o600 });
      createdHandoffPaths.push(destination);
      if (createdHandoffPaths.length === 1) {
        firstHandoffStarted();
        await firstGate;
      }
      return {
        handoffPath: destination,
        handoffSha256: createHash("sha256").update(bytes).digest("hex"),
      };
    };
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      handoffWriter,
    });
    const events = [];
    approveTrust(orchestrator, events);

    const operation = orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite), managedRoot, stateRoot,
    });

    await firstStarted;
    assert.throws(() => orchestrator.pause(), { code: "guest_not_receiving" },
      "Do not pause after the Active pointer has already committed.");
    releaseFirstHandoff();
    assert.throws(() => orchestrator.resume(), { code: "guest_not_paused" });
    const result = await operation;
    assert.equal(createdHandoffPaths.length, 1,
      "Finalization must never duplicate a verified handoff.");
    assert.equal(result.handoffPath, createdHandoffPaths[0]);
    await access(result.handoffPath);
    assert.equal(events.some((event) => event.event === "state" && event.state === "Complete"), true);
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

test("Guest cancel at the Complete event does not acknowledge a cancelled receive", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
    });
    approveTrust(orchestrator, []);
    let cancellation;
    orchestrator.on("guestEvent", (event) => {
      if (event.event === "state" && event.state === "Complete") {
        cancellation = orchestrator.cancel();
      }
    });
    const result = await orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "TeamForge Projects"),
      stateRoot: path.join(root, "LauncherState"),
    });
    assert.ok(result.activePath, "The verified receive has already completed");
    assert.deepEqual(cancellation, { accepted: true, state: "Idle" },
      "A terminal Complete event must not acknowledge cancellation of completed work");
    assert.equal(orchestrator.diagnostics().transferState, "Complete");
    assert.equal(orchestrator.active, null);
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest emits each unchanged download display once without hiding progress across a diagnostic boundary", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root, { large: true });
    const events = [];
    let barrierInjected = false;
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      engineFactory: (managedRoot) => {
        const engine = new ProjectPeerEngine({ managedRoot });
        const sync = engine.syncFromSnapshot.bind(engine);
        engine.syncFromSnapshot = (options) => sync({
          ...options,
          onProgress(progress) {
            options.onProgress(progress);
            if (progress.state === "Downloading" && !barrierInjected) {
              barrierInjected = true;
              options.onProgress({ ...progress });
              options.onDiagnostic({ operation: "fixture_display_barrier", errorKind: "fixture_display_barrier" });
              options.onProgress({ ...progress });
            }
          },
        });
        return engine;
      },
    });
    approveTrust(orchestrator, events);
    const result = await orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "TeamForge Projects"),
      stateRoot: path.join(root, "LauncherState"),
    });
    assert.ok(result.activePath);
    assert.equal(await readFile(path.join(result.activePath, "Assets/Payload-0.bin")).then(bytes => bytes.length), 65_536);
    assert.ok(barrierInjected);
    const barrier = events.findIndex(event => event.code === "fixture_display_barrier");
    assert.ok(barrier > 0 && barrier + 1 < events.length);
    const before = events[barrier - 1];
    const after = events[barrier + 1];
    assert.equal(before.state, "Downloading");
    assert.deepEqual(after, before, "a diagnostic must be delivered between two observations, even at identical counters");
    const downloads = events.filter(event => event.event === "progress" && event.state === "Downloading");
    assert.equal(downloads[0].completedChunks, 0);
    assert.equal(downloads.at(-1).completedChunks, downloads.at(-1).totalChunks);
    assert.equal(downloads.at(-1).completedBytes, downloads.at(-1).totalBytes);
    assert.deepEqual([...new Set(downloads.map(event => event.completedChunks))],
      Array.from({ length: downloads.at(-1).totalChunks + 1 }, (_, count) => count));
    assert.ok(events.some(event => event.event === "progress" && event.state === "Verifying"));
    assert.ok(events.some(event => event.event === "progress" && event.state === "Materializing" &&
      event.completedFiles === event.totalFiles));
    const estimates = events.filter(event => event.stagingSpace);
    assert.ok(estimates.length > 1);
    assert.equal(estimates[0].state, "Materializing");
    assert.equal(estimates[0].completedFiles, 0);
    assert.ok(estimates[0].stagingSpace.logicalFileBytes >= 65_536);
    for (const estimate of estimates) assert.deepEqual(estimate.stagingSpace, estimates[0].stagingSpace);
    assert.ok(["at_or_above_payload", "below_payload", "unknown"].includes(estimates[0].stagingSpace.comparison));
    assert.equal(events.at(-1).state, "Complete");
    for (let i = 1; i < events.length; i++) {
      const previous = events[i - 1], current = events[i];
      if (previous.state === "Downloading" && current.state === "Downloading") {
        assert.notDeepEqual(previous, current, "the same display does not need a second queued Launcher callback");
      }
    }
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest ignores late progress callbacks after a completed receive", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    let delayedProgress;
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      engineFactory: (managedRoot) => {
        const engine = new ProjectPeerEngine({ managedRoot });
        const original = engine.syncFromSnapshot.bind(engine);
        engine.syncFromSnapshot = async (options) => {
          delayedProgress = () => options.onProgress({
            state: "StaleInjected", completedBytes: 0, remainingBytes: 0,
            totalBytes: 0, completedChunks: 0, totalChunks: 0, resumedChunks: 0,
          });
          return original(options);
        };
        return engine;
      },
    });
    approveTrust(orchestrator, []);
    await orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "TeamForge Projects"),
      stateRoot: path.join(root, "LauncherState"),
    });
    assert.equal(orchestrator.active, null);
    assert.equal(typeof delayedProgress, "function");
    const before = orchestrator.diagnostics();
    const received = [];
    orchestrator.on("guestEvent", (event) => received.push(event));
    delayedProgress();
    const after = orchestrator.diagnostics();
    assert.deepEqual(after, before,
      "A callback from a completed run must not alter diagnostics or history");
    assert.deepEqual(received, [], "A completed run must not emit stale progress");
  } finally {
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest ignores delayed progress between cancel request and receive settlement", { timeout: 10000 }, async () => {
  const root = await temporaryRoot();
  let fixture;
  let unblock;
  let pending;
  try {
    fixture = await transferFixture(root);
    let entered;
    const inSync = new Promise((resolve) => { entered = resolve; });
    const gate = new Promise((resolve) => { unblock = resolve; });
    let delayedProgress;
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      engineFactory: (managedRoot) => {
        const engine = new ProjectPeerEngine({ managedRoot });
        engine.syncFromSnapshot = async (options) => {
          delayedProgress = options.onProgress;
          entered();
          await gate;
          throw new Error("synthetic delayed cancellation settlement");
        };
        return engine;
      },
    });
    const received = [];
    orchestrator.on("guestEvent", (event) => received.push(event));
    pending = orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "TeamForge Projects"),
      stateRoot: path.join(root, "LauncherState"),
    });
    await inSync;
    const before = orchestrator.diagnostics();
    const countBefore = received.length;
    assert.deepEqual(orchestrator.cancel(), { accepted: true, state: "Cancelling" });
    delayedProgress({
      state: "InjectedAfterCancel", completedBytes: 0, remainingBytes: 0,
      totalBytes: 0, completedChunks: 0, totalChunks: 0, resumedChunks: 0,
    });
    assert.deepEqual(orchestrator.diagnostics(), before,
      "Cancelled receive must not have diagnostics overwritten by delayed progress");
    assert.equal(received.length, countBefore,
      "Cancelled receive must not emit delayed progress after cancel was accepted");
    unblock();
    await assert.rejects(pending, { code: "guest_cancelled" });
  } finally {
    unblock?.();
    await pending?.catch(() => {});
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Guest ignores delayed transfer callbacks after pause is accepted", { timeout: 15000 }, async () => {
  const root = await temporaryRoot();
  let fixture;
  let unblock;
  let unblockSecond;
  let pending;
  let orchestrator;
  try {
    fixture = await transferFixture(root);
    let entered;
    const inSync = new Promise((resolve) => { entered = resolve; });
    const gate = new Promise((resolve) => { unblock = resolve; });
    let secondEntered;
    const secondInSync = new Promise((resolve) => { secondEntered = resolve; });
    const secondGate = new Promise((resolve) => { unblockSecond = resolve; });
    let delayedProgress;
    let delayedDiagnostic;
    let delayedTrust;
    let attempts = 0;
    orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      engineFactory: (managedRoot) => {
        const engine = new ProjectPeerEngine({ managedRoot });
        const original = engine.syncFromSnapshot.bind(engine);
        engine.syncFromSnapshot = async (options) => {
          if (++attempts !== 1) {
            secondEntered();
            await secondGate;
            return original(options);
          }
          delayedProgress = options.onProgress;
          delayedDiagnostic = options.onDiagnostic;
          delayedTrust = options.trustApproval;
          entered();
          await gate;
          throw new Error("synthetic interrupted transfer after pause");
        };
        return engine;
      },
    });
    const received = [];
    orchestrator.on("guestEvent", (event) => received.push(event));
    approveTrust(orchestrator, received);
    pending = orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "TeamForge Projects"),
      stateRoot: path.join(root, "LauncherState"),
    });
    await inSync;
    const before = orchestrator.diagnostics();
    const countBefore = received.length;
    assert.deepEqual(orchestrator.pause(), { accepted: true, state: "Pausing" });
    delayedProgress({
      state: "InjectedAfterPause", completedBytes: 0, remainingBytes: 0,
      totalBytes: 0, completedChunks: 0, totalChunks: 0, resumedChunks: 0,
    });
    delayedDiagnostic({ errorKind: "synthetic_delayed_diagnostic", operation: "InjectedAfterPause" });
    assert.deepEqual(orchestrator.diagnostics(), before,
      "Accepted pause must not have diagnostics overwritten by delayed transfer callbacks");
    assert.equal(received.length, countBefore,
      "Accepted pause must not forward delayed transfer callbacks");
    unblock();
    // A paused event confirms the aborted attempt settled before resuming.
    if (!received.some((event) => event.event === "paused")) {
      await new Promise((resolve) => {
        const onEvent = (event) => {
          if (event.event === "paused") { orchestrator.off("guestEvent", onEvent); resolve(); }
        };
        orchestrator.on("guestEvent", onEvent);
      });
    }
    assert.deepEqual(orchestrator.resume(), { accepted: true, state: "Resuming" });
    await secondInSync;
    const afterResume = orchestrator.diagnostics();
    const resumedEventCount = received.length;
    delayedProgress({
      state: "InjectedAfterResume", completedBytes: 0, remainingBytes: 0,
      totalBytes: 0, completedChunks: 0, totalChunks: 0, resumedChunks: 0,
    });
    delayedDiagnostic({ errorKind: "synthetic_stale_retry", operation: "InjectedAfterResume" });
    await assert.rejects(delayedTrust({
      projectId: fixture.projectInvite.projectId,
      projectUuid: fixture.projectInvite.projectUuid,
      ownerKeyId: fixture.projectInvite.ownerKeyId,
      publisherKeyId: fixture.publication.descriptor.publisherKeyId,
    }), { code: "download_cancelled" },
    "An aborted attempt must not create a new Publisher trust challenge after resume");
    assert.deepEqual(orchestrator.diagnostics(), afterResume,
      "Callbacks from an aborted attempt must not affect the resumed receive");
    assert.equal(received.length, resumedEventCount,
      "Callbacks from an aborted attempt must not reach Launcher after resume");
    unblockSecond();
    const result = await pending;
    assert.ok(result.activePath, "The verified receive must still finish after resume");
  } finally {
    orchestrator?.cancel();
    unblock?.();
    unblockSecond?.();
    await pending?.catch(() => {});
    await fixture?.seed.stop().catch(() => {});
    await cleanup(root);
  }
});
test("Guest handoff write failure retains verified Active for a same-invite retry", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    let committed;
    const options = {
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    };
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      handoffWriter: async (_root, value) => {
        committed = value;
        throw Object.assign(new Error("Injected handoff write failure with private details"), { code: "ENOSPC" });
      },
    });
    const events = [];
    approveTrust(orchestrator, events);
    let report;
    await assert.rejects(orchestrator.start(options), (error) => {
      report = guestErrorInfo(error, { diagnostics: orchestrator.diagnostics(),
        secrets: [options.managedRoot, options.invite] });
      assert.equal(error.code, "guest_handoff_write_failed");
      return true;
    });
    const duringFailure = orchestrator.diagnostics();
    assert.deepEqual(await readFile(path.join(committed.activeProjectPath, "Assets/Guest.txt"), "utf8"),
      "safe guest project\n");
    assert.equal(duringFailure.activeRevision, committed.baselineRevision);
    assert.equal(duringFailure.activePath, committed.activeProjectPath);
    assert.equal(duringFailure.previousVerifiedActiveAvailable, false);
    assert.equal(duringFailure.transferState, "Failed");
    assert.equal(events.some((event) => event.state === "Complete"), false);
    assert.match(report.recoveryAction, /same invite/u);
    assert.equal(JSON.stringify(report).includes(options.managedRoot), false);
    assert.equal(JSON.stringify(report).includes("private details"), false);
    let freshChunks = 0;
    const readChunk = fixture.seed.store.read.bind(fixture.seed.store);
    fixture.seed.store.read = async (...args) => {
      freshChunks++;
      return readChunk(...args);
    };
    // Retain the normal signed discovery but no file chunks are needed again.
    await assert.rejects(orchestrator.start(options), { code: "guest_handoff_write_failed" });
    assert.equal(orchestrator.diagnostics().previousVerifiedActiveAvailable, true);
    assert.equal(orchestrator.diagnostics().activePath, committed.activeProjectPath);
    const retry = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
    approveTrust(retry, []);
    const next = await retry.start(options);
    await access(next.handoffPath);
    assert.equal(next.activePath, committed.activeProjectPath);
    assert.equal(next.baselineRevision, committed.baselineRevision);
    assert.equal(freshChunks, 0);
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});


test("Guest transfer failure does not report a verified Active or a handoff write error", async () => {
  const root = await temporaryRoot();
  let fixture;
  try {
    fixture = await transferFixture(root);
    await fixture.seed.stop();
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: fixture.coordinatorFactory,
      handoffWriter: () => assert.fail("No handoff may run without a verified transfer"),
    });
    approveTrust(orchestrator, []);
    await assert.rejects(orchestrator.start({
      invite: JSON.stringify(fixture.bootstrapInvite),
      managedRoot: path.join(root, "projects"),
      stateRoot: path.join(root, "state"),
    }), { code: "direct_transfer_unavailable" });
    assert.equal(orchestrator.diagnostics().previousVerifiedActiveAvailable, false);
    assert.equal(orchestrator.diagnostics().activeRevision, 0);
    assert.equal(orchestrator.diagnostics().activePath, "");
    await assert.rejects(access(path.join(root, "projects", fixture.publication.project.projectUuid,
      "metadata", "current.json")), { code: "ENOENT" });
  } finally {
    await fixture?.seed.stop();
    await cleanup(root);
  }
});

for (const control of ["cancel", "pause"]) {
  test(`Guest ${control} wins over a later handoff write rejection on already Active reuse`, { timeout: 25_000 }, async () => {
    const root = await temporaryRoot();
    let fixture;
    let interruptWrite, repeat, pending;
    try {
      fixture = await transferFixture(root);
      const options = {
        invite: JSON.stringify(fixture.bootstrapInvite),
        managedRoot: path.join(root, "projects"),
        stateRoot: path.join(root, "state"),
      };
      const original = new TeamForgeGuestOrchestrator({ coordinatorFactory: fixture.coordinatorFactory });
      approveTrust(original, []);
      const active = await original.start(options);
      const handoffRoot = path.dirname(active.handoffPath);
      const previousHandoff = await readFile(active.handoffPath);
      const previousAsset = await readFile(path.join(active.activePath, "Assets/Guest.txt"));
      const pointerPath = path.join(options.managedRoot, fixture.publication.project.projectUuid,
        "metadata", "current.json");
      const previousPointer = await readFile(pointerPath);
      let enterWriter, enterPaused;
      const writerEntered = new Promise(resolve => { enterWriter = resolve; });
      const paused = new Promise(resolve => { enterPaused = resolve; });
      const events = [];
      repeat = new TeamForgeGuestOrchestrator({
        coordinatorFactory: fixture.coordinatorFactory,
        handoffWriter: (_root, value) => new Promise((_resolve, reject) => {
          interruptWrite = reject;
          enterWriter(value);
        }),
      });
      approveTrust(repeat, events);
      repeat.on("guestEvent", event => { if (event.event === "paused") enterPaused(event); });
      pending = repeat.start(options);
      const rejects = assert.rejects(pending, error => {
        assert.equal(error.code, "guest_cancelled");
        const report = guestErrorInfo(error, { diagnostics: repeat.diagnostics(),
          secrets: [options.managedRoot, options.invite] });
        assert.equal(JSON.stringify(report).includes("private write details"), false);
        assert.equal(JSON.stringify(report).includes(options.managedRoot), false);
        return true;
      });
      rejects.catch(() => {}); // Keep teardown from producing an unhandled rejection on fixture failure.
      const prepared = await Promise.race([writerEntered, pending.then(() => assert.fail("Handoff writer was never reached"))]);
      assert.equal(prepared.activeProjectPath, active.activePath);
      assert.equal(prepared.baselineRevision, active.baselineRevision);
      if (control === "pause") {
        assert.deepEqual(repeat.pause(), { accepted: true, state: "Pausing" });
      } else {
        assert.deepEqual(repeat.cancel(), { accepted: true, state: "Cancelling" });
      }
      interruptWrite(Object.assign(new Error("private write details"), { code: "ENOSPC" }));
      if (control === "pause") {
        const notice = await Promise.race([paused, pending.then(() => assert.fail("Pause was bypassed"))]);
        assert.equal(notice.state, "Paused");
        assert.equal(repeat.diagnostics().transferState, "Paused");
        assert.deepEqual(repeat.cancel(), { accepted: true, state: "Cancelling" });
      }
      await rejects;
      assert.equal(repeat.diagnostics().activeRevision, active.baselineRevision);
      assert.equal(repeat.diagnostics().activePath, active.activePath);
      assert.equal(repeat.diagnostics().previousVerifiedActiveAvailable, true);
      assert.equal(repeat.diagnostics().transferState, "Cancelled");
      assert.equal(events.some(event => event.state === "Complete"), false);
      assert.deepEqual(await readdir(handoffRoot), [path.basename(active.handoffPath)]);
      assert.deepEqual(await readFile(active.handoffPath), previousHandoff);
      assert.deepEqual(await readFile(pointerPath), previousPointer);
      assert.deepEqual(await readFile(path.join(active.activePath, "Assets/Guest.txt")), previousAsset);
    } finally {
      repeat?.cancel();
      interruptWrite?.(new Error("Fixture cleanup"));
      await pending?.catch(() => {});
      await fixture?.seed.stop();
      await cleanup(root);
    }
  });
}
