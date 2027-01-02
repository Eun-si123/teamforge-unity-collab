import assert from "node:assert/strict";
import { execFile, spawn } from "node:child_process";
import { promisify } from "node:util";
import { createHash, randomInt, randomUUID } from "node:crypto";
import { once } from "node:events";
import fs, { mkdir, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import net from "node:net";
import path from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { createServer as createHttpServer } from "node:http";
import test from "node:test";
import { WebSocket } from "ws";
import {
  TeamForgeHostOrchestrator,
  archiveHostDurableSessions,
  hostCoordinatorEnvironment,
  hostDurableSessionDatabase,
  ownedCoordinatorControlAddress,
  resolveCoordinatorEndpoint,
} from "../src/host-orchestrator.mjs";
import { previewHostCheckpoint } from "../src/host-checkpoint-preview.mjs";
import { TeamForgeProcessLifecycleManager } from "../src/process-lifecycle.mjs";
import { TeamForgePeerError } from "../src/errors.mjs";
import { validateLaunchSettings } from "../src/launch-settings.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { buildManifest } from "../src/manifest.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { endpointWithAdvertisedHost, ProjectPeerEngine } from "../src/project-peer.mjs";
import { parseSessionJoinCode, validateBootstrapInvite } from "../src/bootstrap-invite.mjs";
import { validateInvite } from "../src/invite.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const workspaceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");

// A Host that is stopped and started again needs its port a second time.
// Keep the ports selected by this fixture process distinct even before the
// Hosts start. Probing a free port cannot reserve it against other processes.
const assignedHostFixturePorts = new Set();
async function unusedPort() {
  for (;;) {
    const port = randomInt(20_000, 32_000);
    if (assignedHostFixturePorts.has(port)) continue;
    assignedHostFixturePorts.add(port);
    const server = net.createServer();
    const isFree = await new Promise((resolve) => {
      server.once("error", () => resolve(false));
      server.listen(port, "127.0.0.1", () => resolve(true));
    });
    if (!isFree) { assignedHostFixturePorts.delete(port); continue; }
    await new Promise((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
    return port;
  }
}

const FIXTURE_SCENE_GUID = "0123456789abcdef0123456789abcdef";
const fixtureSceneMeta = (guid) => `fileFormatVersion: 2\nguid: ${guid}\nDefaultImporter:\n  externalObjects: {}\n`;

async function hostFixture(root, { sceneMeta = fixtureSceneMeta(FIXTURE_SCENE_GUID) } = {}) {
  const projectRoot = path.join(root, "UnityHost");
  const projectUuid = randomUUID();
  const projectId = "wp3-host";
  const sessionId = "host-session";
  const serverPort = await unusedPort();
  await createUnityProject(projectRoot, {
    assetFiles: {
      "Assets/Host.txt": "host baseline\n",
      "Assets/Scene.unity": "saved scene\n",
      ...(sceneMeta === null ? {} : { "Assets/Scene.unity.meta": sceneMeta }),
    },
  });
  await writeFile(
    path.join(projectRoot, "ProjectSettings", "TeamForgeProject.json"),
    `${JSON.stringify({
      schemaVersion: 1,
      projectUuid,
      baselineRevision: 0,
      manifestHash: "",
      descriptorHash: "",
      unityVersion: "6000.3.21f1",
      teamForgePackageVersion: "0.5.1",
      realtimeProtocolVersion: 1,
      transferProtocolVersion: 1,
      manifestSchemaVersion: 1,
    }, null, 2)}\n`,
  );
  const launchPath = path.join(projectRoot, "teamforge-project-peer.launch.json");
  await writeFile(launchPath, `${JSON.stringify({
    schemaVersion: 1,
    serverAddress: `http://127.0.0.1:${serverPort}`,
    coordinatorListenHost: "127.0.0.1",
    realtimePath: "ws",
    projectId,
    sessionId,
    projectUuid,
    sourceProjectRelativePath: ".",
    projectDescriptorRelativePath: "ProjectSettings/TeamForgeProject.json",
    managedProjectsRelativePath: "TeamForgeProjects",
    realtimeProtocolVersion: 1,
    transferProtocolVersion: 1,
    manifestSchemaVersion: 1,
    authenticationTokenEnvironmentVariable: "TEAMFORGE_AUTH_TOKEN",
    ownerKeyEnvironmentVariable: "TEAMFORGE_OWNER_PRIVATE_KEY",
    allowCurrentProjectAsSeedSource: true,
  }, null, 2)}\n`);
  return { projectRoot, projectUuid, projectId, sessionId, serverPort, launchPath };
}

function sessionJoinCode(fixture, {
  scenePath = "Assets/Scene.unity",
  sceneSha256 = createHash("sha256").update("saved scene\n", "utf8").digest("hex"),
  sceneGuid = FIXTURE_SCENE_GUID,
} = {}) {
  const payload = {
    format: "teamforge-join-v1",
    serverAddress: `http://127.0.0.1:${fixture.serverPort}`,
    realtimePath: "ws",
    projectId: fixture.projectId,
    sessionId: fixture.sessionId,
    projectUuid: fixture.projectUuid,
    productVersion: "0.5.1",
    hostDisplayName: "WP4 Host Test",
    createdUtc: "2026-08-14T00:00:00.0000000Z",
    sceneBaseline: {
      scenePath,
      sceneGuid,
      sha256: sceneSha256,
    },
  };
  return `TF1.${Buffer.from(JSON.stringify(payload), "utf8").toString("base64url")}`;
}

test("LFS review stops only a new incomplete publication and preserves the last approved Host Session", async t => {
  try { await promisify(execFile)("git", ["--version"]); }
  catch { t.skip("Git is optional and unavailable"); return; }
  const root = await temporaryRoot("teamforge-lfs-host-review-");
  const host = new TeamForgeHostOrchestrator({workspaceRoot});
  const editors = [];
  t.after(async () => {
    for(const editor of editors) editor.socket.close();
    await host.stop();
    await cleanup(root);
  });
  const fixture = await hostFixture(root);
  const git = (...args)=>promisify(execFile)("git",args,{cwd:fixture.projectRoot});
  await git("init","--quiet");
  const asset = path.join(fixture.projectRoot,"Assets","Terrain.wav");
  const pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:"+"a".repeat(64)+"\nsize 12345\n";
  await writeFile(path.join(fixture.projectRoot,".gitattributes"),"*.wav filter=lfs diff=lfs merge=lfs -text\n");
  await writeFile(asset,pointer);
  let previousName="";
  const plan = ()=>host.planHost({launchSettingsPath:fixture.launchPath,previousHostedSessionId:previousName});
  const commit = (review,extra={})=>host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,
    confirmation:"PUBLISH",onlyThisSession:true,...extra});
  const firstMissing = await plan();
  assert.equal(firstMissing.state,"needs_action");
  assert.equal(firstMissing.failure.rawCode,"git_lfs_source_unhydrated");
  await writeFile(asset,"first actual asset bytes");
  const A=await commit(await plan());
  assert.equal(A.state,"host_ready",JSON.stringify(A.failure));
  const editor=await durableEditor(fixture);
  editors.push(editor);
  const edit=await confirmUnsavedHostMove(editor);
  await host.stop();
  previousName=fixture.sessionId;
  const launch=JSON.parse(await readFile(fixture.launchPath,"utf8"));
  await writeFile(fixture.launchPath,JSON.stringify({...launch,sessionId:"next-day"}));
  await writeFile(asset,pointer);
  const review=await plan();
  assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
  assert.equal(review.review.lfsMissing,1);
  assert.equal(review.verifiedPreviousSessionId,fixture.sessionId);
  assert.deepEqual(review.review.lfsMissingPreview,["Assets/Terrain.wav"]);
  const failed=await commit(review);
  assert.equal(failed.state,"needs_action");
  assert.equal(failed.failure.rawCode,"git_lfs_source_unhydrated");
  assert.equal(host.lifecycle.records.size,0,"Incomplete content must be refused before any new Host process starts.");
  await host.stop();
  const again=await plan();
  assert.equal(again.review.lfsMissing,1);
  assert.equal(again.verifiedPreviousSessionId,fixture.sessionId);
  const restored=await commit(again,{continueSessionId:fixture.sessionId});
  assert.equal(restored.state,"host_ready",JSON.stringify(restored.failure));
  assert.equal(restored.baseline.descriptorHash,A.baseline.descriptorHash);
  const observer=await durableEditor(fixture,"after-lfs-refusal");
  editors.push(observer);
  const shared=await observer.snapshot("hierarchy_snapshot");
  assert.equal(observer.ack.durableSessionId,editor.ack.durableSessionId);
  assert.equal(shared.serverRevision,edit.serverRevision);
  assert.deepEqual(shared.objects[0]?.localPosition,{x:7,y:8,z:9});
  await host.stop();
  assert.equal(await readFile(asset,"utf8"),pointer);
  await writeFile(asset,"next hydrated asset bytes");
  const B=await commit(await plan());
  assert.equal(B.state,"host_ready",JSON.stringify(B.failure));
  assert.equal(B.baseline.revision,A.baseline.revision+1);
  assert.notEqual(B.baseline.descriptorHash,A.baseline.descriptorHash);
});

test("WP3 plans, explicitly commits through the WP2 manager, returns a signed invite, and stops owned processes", async () => {
  const root = await temporaryRoot("teamforge-wp3-host-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation");
    assert.match(plan.reviewFingerprint, /^[0-9a-f]{64}$/u);
    assert.equal(plan.review.firstPublish, true);
    assert(plan.review.added > 0);

    const missingConfirmation = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "",
    });
    assert.equal(missingConfirmation.failure.rawCode, "publish_cancelled");

    const missingRealtime = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      requireRealtimeBootstrap: true,
    });
    assert.equal(missingRealtime.state, "needs_action");
    assert.equal(missingRealtime.failure.kind, "realtime_session_missing");
    assert.equal(missingRealtime.failure.action, "restart_host_from_unity");
    assert.equal(missingRealtime.failure.rawCode, "realtime_session_missing");
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);

    const stale = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const launchBytes = await readFile(fixture.launchPath);
    await writeFile(fixture.launchPath, launchBytes.toString("utf8").trim());
    const changedLaunch = await orchestrator.commitHost({
      planId: stale.planId, reviewFingerprint: stale.reviewFingerprint, confirmation: "PUBLISH",
    });
    assert.equal(changedLaunch.failure.rawCode, "publish_review_stale");
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);
    await writeFile(fixture.launchPath, launchBytes);

    const replanned = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const ready = await orchestrator.commitHost({
      planId: replanned.planId,
      reviewFingerprint: replanned.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture),
      requireRealtimeBootstrap: true,
    });
    assert.equal(ready.state, "host_ready");
    assert.equal(ready.server.ready, true);
    assert.equal(ready.seed.ready, true);
    assert.equal(ready.baseline.revision, 1);
    const invite = validateInvite(JSON.parse(ready.invite));
    assert.equal(invite.projectUuid, fixture.projectUuid);
    assert.equal(invite.sessionId, fixture.sessionId);
    const bootstrap = validateBootstrapInvite(JSON.parse(ready.bootstrapInvite));
    assert.equal(bootstrap.projectInvite.projectUuid, fixture.projectUuid);
    assert.equal(bootstrap.projectInvite.ownerKeyId, invite.ownerKeyId);
    assert.equal(bootstrap.envelope.sessionJoinCode, sessionJoinCode(fixture));
    assert(!ready.invite.includes("TEAMFORGE_AUTH_TOKEN"));
    assert(!ready.bootstrapInvite.includes("TEAMFORGE_AUTH_TOKEN"));
    const approvedDescriptor = JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    ));
    assert.equal(approvedDescriptor.baselineRevision, 1);
    assert.deepEqual(ready.baseline, {
      projectUuid: fixture.projectUuid, revision: 1, manifestHash: approvedDescriptor.manifestHash,
      descriptorHash: approvedDescriptor.descriptorHash,
      launchSettingsDigest: createHash("sha256").update(launchBytes).digest("hex"),
    });

    await writeFile(path.join(fixture.projectRoot, "Assets", "Next.txt"), "saved while hosting\n");
    const preview = await previewHostCheckpoint({ launchSettingsPath: fixture.launchPath, ...ready.baseline });
    assert.equal(preview.state, "preview_ready");
    assert.deepEqual(preview.review.addedPreview, ["Assets/Next.txt"]);
    assert.equal((await orchestrator.health()).state, "host_ready");

    const stopped = await orchestrator.stop();
    assert.equal(stopped.state, "idle");
    assert.equal(stopped.stopped.length, 2);
    assert(stopped.stopped.every((item) => item.stopped && item.graceful));
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("#745 Ready Host refuses repeat publication without disturbing the owned Seed", {timeout: 60000}, async () => {
  const root = await temporaryRoot("teamforge-ready-republish-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const portOpen = port => new Promise(resolve => {
    const socket = net.createConnection({host:"127.0.0.1", port});
    socket.once("connect", () => { socket.destroy(); resolve(true); });
    socket.once("error", () => { socket.destroy(); resolve(false); });
    socket.setTimeout(1000, () => { socket.destroy(); resolve(false); });
  });
  try {
    const fixture = await hostFixture(root);
    const preferredSeedPort = await unusedPort();
    const plan = () => orchestrator.planHost({launchSettingsPath:fixture.launchPath});
    const commit = review => orchestrator.commitHost({planId:review.planId,
      reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH",preferredSeedPort});
    const pendingPlan = plan();
    assert.equal((await plan()).failure.rawCode,"host_transition_busy");
    assert.equal((await orchestrator.stop()).failure.rawCode,"host_transition_busy");
    const firstPlan = await pendingPlan;
    const pendingCommit = commit(firstPlan);
    assert.equal((await commit(firstPlan)).failure.rawCode,"host_transition_busy");
    assert.equal((await plan()).failure.rawCode,"host_transition_busy");
    const ready = await pendingCommit;
    assert.equal(ready.state,"host_ready",JSON.stringify(ready.failure));
    const seed = orchestrator.seedHandle;
    const records = [...orchestrator.lifecycle.records.keys()];
    assert.equal(records.length,2);
    assert.equal(await portOpen(seed.endpoint.port),true);
    for (const change of [false,true]) {
      if(change) await writeFile(path.join(fixture.projectRoot,"Assets","Host.txt"),"new saved revision\n");
      const denied = await plan();
      assert.equal(denied.failure?.rawCode,"host_stop_required");
      assert.equal((await commit(firstPlan)).failure?.rawCode,"host_stop_required");
      assert.strictEqual(orchestrator.ready,ready);
      assert.strictEqual(orchestrator.seedHandle,seed);
      assert.deepEqual([...orchestrator.lifecycle.records.keys()],records);
      assert.equal((await orchestrator.health()).baseline.revision,1);
      assert.equal(await portOpen(seed.endpoint.port),true);
    }
    const stopSeed = orchestrator.lifecycle.stopSeed.bind(orchestrator.lifecycle);
    const stopAll = orchestrator.lifecycle.stopAll.bind(orchestrator.lifecycle);
    try {
      orchestrator.lifecycle.stopSeed = async()=>{throw new Error("fixture stop failure");};
      orchestrator.lifecycle.stopAll = async()=>{throw new Error("fixture stop failure");};
      assert.equal((await orchestrator.stop()).failure.rawCode,"host_stop_incomplete");
      assert.equal((await plan()).failure.rawCode,"host_stop_required");
      assert.equal(await portOpen(seed.endpoint.port),true);
    } finally {
      orchestrator.lifecycle.stopSeed = stopSeed;
      orchestrator.lifecycle.stopAll = stopAll;
    }
    assert.equal((await orchestrator.stop()).state,"idle");
    assert.equal(await portOpen(seed.endpoint.port),false);
    assert.equal(orchestrator.lifecycle.records.size,0);
    const obsolete = await plan();
    assert.equal(obsolete.state,"awaiting_publish_confirmation");
    assert.equal((await orchestrator.stop()).state,"idle");
    assert.equal((await commit(obsolete)).failure.rawCode,"publish_cancelled");
    const next = await commit(await plan());
    assert.equal(next.state,"host_ready",JSON.stringify(next.failure));
    assert.equal(next.baseline.revision,2);
    assert.equal(orchestrator.lifecycle.records.size,2);
    assert.equal((await orchestrator.stop()).state,"idle");
    assert.equal(await portOpen(next.seed.port),false);
    assert.equal(orchestrator.lifecycle.records.size,0);
  } finally {
    await orchestrator.stop();
    await cleanup(root);
  }
});

test("Host health proves the exact Direct Seed and detects owned Seed loss", async () => {
  const root = await temporaryRoot("teamforge-host-health-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const ready = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture),
      requireRealtimeBootstrap: true,
    });
    assert.equal(ready.state, "host_ready");

    const healthy = await orchestrator.health();
    assert.equal(healthy.state, "host_ready");
    assert.equal(healthy.seed.ready, true);
    assert.equal(healthy.baseline.revision, 1);

    const stoppedSeed = await orchestrator.lifecycle.stopSeed(orchestrator.seedHandle);
    assert.equal(stoppedSeed.stopped, true);

    const unavailable = await orchestrator.health();
    assert.equal(unavailable.state, "needs_action");
    assert.equal(unavailable.failure.rawCode, "host_direct_peer_unavailable");
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host recovers from an abruptly exited owned Seed without retaining stale Ready", { timeout: 30_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-owned-seed-crash-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const joinCode = sessionJoinCode(fixture);
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation");
    const ready = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: joinCode,
      requireRealtimeBootstrap: true,
    });
    assert.equal(ready.state, "host_ready");
    assert.equal((await orchestrator.health()).state, "host_ready");

    // Crash only the exact child spawned by this isolated fixture, never a
    // system service, unrelated PID, network adapter, or firewall rule.
    const seedHandle = orchestrator.seedHandle;
    assert.equal(seedHandle.owned, true);
    const record = orchestrator.lifecycle.records.get(seedHandle.handleId);
    assert.equal(record?.kind, "seed");
    assert.equal(record.child.pid, seedHandle.pid);
    const exited = once(record.child, "exit", { signal: AbortSignal.timeout(8_000) });
    assert.equal(record.child.kill("SIGKILL"), true);
    await exited;

    const missing = await orchestrator.health();
    assert.equal(missing.state, "needs_action");
    assert.equal(missing.failure.rawCode, "host_direct_peer_unavailable");
    assert.notEqual(missing.seed?.ready, true, "a dead Seed must not retain the former Ready claim");

    const stopped = await orchestrator.stop();
    assert.equal(stopped.state, "idle");
    assert.equal(stopped.stopped.length, 2);
    assert.equal(stopped.stopped[0].method, "already_exited");
    assert.equal(stopped.stopped[0].graceful, false);
    assert.equal(stopped.stopped[1].stopped, true);
    assert.equal(orchestrator.lifecycle.records.size, 0);
    assert.equal(orchestrator.ready, null);

    // The approved baseline must survive and the Host may safely re-arm it.
    const resumedPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(resumedPlan.state, "awaiting_publish_confirmation");
    const resumed = await orchestrator.commitHost({
      planId: resumedPlan.planId,
      reviewFingerprint: resumedPlan.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: joinCode,
      requireRealtimeBootstrap: true,
    });
    assert.equal(resumed.state, "host_ready");
    assert.equal(resumed.baseline.revision, ready.baseline.revision);
    assert.equal((await orchestrator.health()).state, "host_ready");
  } finally {
    await orchestrator.lifecycle.stopAll({ timeoutMilliseconds: 1_000, forceOwnedAfterTimeout: true }).catch(() => {});
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host falls back once when the preferred Seed port cannot be bound", async () => {
  const root = await temporaryRoot("teamforge-seed-bind-fallback-");
  const realLifecycle = new TeamForgeProcessLifecycleManager({ workspaceRoot });
  const attemptedPorts = [];

  const lifecycle = {
    ensureCoordinator: (...args) => realLifecycle.ensureCoordinator(...args),
    ensureSeed: (...args) => realLifecycle.ensureSeed(...args),
    stopCoordinator: (...args) => realLifecycle.stopCoordinator(...args),
    stopSeed: (...args) => realLifecycle.stopSeed(...args),

    async ensurePublishingSeed(options) {
      attemptedPorts.push(options.port);

      if (options.port !== 0) {
        throw new TeamForgePeerError(
          "transfer_bind_unavailable",
          "Direct transfer server could not bind the preferred port.",
          { causeCode: "EACCES" },
        );
      }

      return realLifecycle.ensurePublishingSeed(options);
    },
  };

  const orchestrator = new TeamForgeHostOrchestrator({
    workspaceRoot,
    lifecycleManager: lifecycle,
  });

  try {
    const fixture = await hostFixture(root);
    const plan = await orchestrator.planHost({
      launchSettingsPath: fixture.launchPath,
    });

    const ready = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      preferredSeedPort: 5091,
    });

    assert.equal(ready.state, "host_ready");
    assert.deepEqual(attemptedPorts, [5091, 0]);
    assert(ready.seed.port > 0);
    assert.notEqual(ready.seed.port, 5091);
  } finally {
    await orchestrator.stop().catch(() => {});
    await realLifecycle.stopAll().catch(() => {});
    await cleanup(root);
  }
});

async function assertRememberedSeedPort(t, rememberedBindRefused) {
  const root = await temporaryRoot("teamforge-seed-port-fallback-");
  const occupied = net.createServer();
  await new Promise((resolve, reject) => {
    occupied.once("error", reject);
    occupied.listen(0, "127.0.0.1", resolve);
  });
  const preferredPort = occupied.address().port;
  let orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const first = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      preferredSeedPort: preferredPort,
    });
    assert.equal(first.state, "host_ready");
    assert(first.seed.port > 0 && first.seed.port <= 65_535);
    assert.notEqual(first.seed.port, preferredPort);
    assert.equal(occupied.listening, true, "an unrelated listener must never be killed or adopted");
    const rememberedPort = first.seed.port;

    const stopped = await orchestrator.stop();
    assert.equal(stopped.state, "idle");
    assert.equal(occupied.listening, true);

    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    const startSeed = orchestrator.lifecycle.ensureSeed.bind(orchestrator.lifecycle);
    const startAttempts = t.mock.method(orchestrator.lifecycle, "ensureSeed", async (options) => {
      if (rememberedBindRefused && options.port === rememberedPort) {
        throw new TeamForgePeerError("port_conflict", "Fixture refused the remembered port.", {
          causeCode: "EADDRINUSE",
        });
      }
      return startSeed(options);
    });
    const resumePlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(resumePlan.review.reuseExistingBaseline, true);
    const resumed = await orchestrator.commitHost({
      planId: resumePlan.planId,
      reviewFingerprint: resumePlan.reviewFingerprint,
      confirmation: "PUBLISH",
      preferredSeedPort: rememberedPort,
    });
    assert.equal(resumed.state, "host_ready");
    const attemptedPorts = startAttempts.mock.calls.map(({ arguments: [options] }) => options.port);
    assert(attemptedPorts.length === 1 || attemptedPorts.length === 2);
    assert.equal(attemptedPorts[0], rememberedPort);
    if (rememberedBindRefused) {
      assert.deepEqual(attemptedPorts, [rememberedPort, 0]);
    }
    // After Stop the OS may hand the previous ephemeral port to another socket.
    // Reuse is preferred, not guaranteed; a single automatic fallback stays valid.
    if (attemptedPorts.length === 1) {
      assert.equal(resumed.seed.port, rememberedPort);
    } else {
      assert.equal(attemptedPorts[1], 0);
      assert(resumed.seed.port > 0 && resumed.seed.port <= 65_535);
    }
    const readySeed = await startAttempts.mock.calls.at(-1).result;
    assert.equal(resumed.seed.port, readySeed.endpoint.port);
    assert.notEqual(resumed.seed.port, preferredPort);
    assert.equal(occupied.listening, true);
  } finally {
    await orchestrator.stop().catch(() => {});
    await new Promise((resolve) => occupied.close(() => resolve()));
    await cleanup(root);
  }
}

test("Host falls back from an occupied Seed port and prefers the remembered port on restart", (t) =>
  assertRememberedSeedPort(t, false));

test("Host uses automatic bind when the remembered Seed port cannot be rebound", (t) =>
  assertRememberedSeedPort(t, true));

test("owned LAN Host uses its bound Coordinator for control even when Guest address is not locally routable", async () => {
  const root = await temporaryRoot("teamforge-local-control-route-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousToken = process.env.TEAMFORGE_AUTH_TOKEN;
  try {
    const fixture = await hostFixture(root);
    const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
    // TEST-NET address cannot reach this local listener, e.g. a public Host
    // advertised through NAT without hairpin support. Do not treat this as
    // evidence that a real Guest can reach the published endpoint.
    settings.serverAddress = `http://192.0.2.77:${fixture.serverPort}`;
    settings.coordinatorListenHost = "0.0.0.0";
    await writeFile(fixture.launchPath, JSON.stringify(settings));
    process.env.TEAMFORGE_AUTH_TOKEN = "disposable-host-route-regression-code";

    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation", JSON.stringify(plan.failure));
    const ready = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
      preferredSeedPort: await unusedPort(),
    });
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    const invite = validateInvite(JSON.parse(ready.invite));
    assert.equal(invite.serverAddress, settings.serverAddress,
      "Signed Guest address must not be replaced by the internal Host control route");
    assert(!ready.invite.includes(process.env.TEAMFORGE_AUTH_TOKEN));
    assert.equal((await orchestrator.health()).state, "host_ready");
  } finally {
    await orchestrator.stop().catch(() => {});
    if (previousToken === undefined) delete process.env.TEAMFORGE_AUTH_TOKEN;
    else process.env.TEAMFORGE_AUTH_TOKEN = previousToken;
    await cleanup(root);
  }
});

test("owned Coordinator control route uses loopback only for wildcard listeners", () => {
  assert.equal(ownedCoordinatorControlAddress({ host: "0.0.0.0", port: 5080 }),
    "http://127.0.0.1:5080");
  assert.equal(ownedCoordinatorControlAddress({ host: "::", port: 5080 }),
    "http://[::1]:5080");
  assert.equal(ownedCoordinatorControlAddress({ host: "192.168.10.25", port: 5080 }),
    "http://192.168.10.25:5080");
  assert.equal(ownedCoordinatorControlAddress({ host: "2001:db8::2", port: 5080 }),
    "http://[2001:db8::2]:5080");
  assert.equal(ownedCoordinatorControlAddress({ host: "localhost", port: 5080 }),
    "http://localhost:5080");
});

test("WP4 exported launch settings rejects numeric listener typos without URL normalization", async () => {
  const root = await temporaryRoot("teamforge-invalid-listen-settings-");
  try {
    const fixture = await hostFixture(root);
    const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
    assert.equal(validateLaunchSettings(settings), settings);

    for (const invalidListenHost of ["192.168.219.", "192.168.219", "192.168..5", "192.168.219.999", "192.168.219.005", "127.1"]) {
      assert.throws(
        () => validateLaunchSettings({ ...settings, coordinatorListenHost: invalidListenHost }),
        { code: "invalid_launch_settings" },
      );
    }
    for (const goodListenHost of ["127.0.0.1", "0.0.0.0", "192.168.10.25", "localhost", "::1"]) {
      assert.equal(
        validateLaunchSettings({ ...settings, coordinatorListenHost: goodListenHost }).coordinatorListenHost,
        goodListenHost,
      );
    }
  } finally {
    await cleanup(root);
  }
});

test("WP4 separates listen and advertised LAN endpoints, requires auth, and preserves explicit local-only mode", () => {
  const lan = resolveCoordinatorEndpoint({
    serverAddress: "http://192.168.10.25:5080",
    coordinatorListenHost: "0.0.0.0",
    realtimePath: "ws",
  }, "separately-shared-access-code");
  assert.equal(lan.host, "0.0.0.0");
  assert.equal(lan.advertisedHost, "192.168.10.25");
  assert.equal(lan.port, 5080);

  // Listener input must be validated independently from the advertised endpoint.
  for (const invalidListenHost of ["192.168.219.", "192.168.219", "192.168..5", "192.168.219.999", "192.168.219.005", "127.1"]) {
    assert.throws(() => resolveCoordinatorEndpoint({
      serverAddress: "http://192.168.10.25:5080",
      coordinatorListenHost: invalidListenHost,
      realtimePath: "ws",
    }, "separately-shared-access-code"), { code: "invalid_launch_settings" });
  }

  // Fail before URL() can silently turn shorthand/trailing-dot numeric hosts into a different IP.
  for (const invalidHost of ["192.168.219.", "192.168.219", "192.168..5", "192.168.219.999", "192.168.219.005", "127.1"]) {
    assert.throws(() => resolveCoordinatorEndpoint({
      serverAddress: `http://${invalidHost}:5080`,
      coordinatorListenHost: "0.0.0.0",
      realtimePath: "ws",
    }, "separately-shared-access-code"), { code: "invalid_launch_settings" });
  }
  assert.equal(
    endpointWithAdvertisedHost("http://127.0.0.1:43123/teamforge-transfer/v1", lan.advertisedHost),
    "http://192.168.10.25:43123/teamforge-transfer/v1",
  );

  assert.throws(() => resolveCoordinatorEndpoint({
    serverAddress: "http://127.0.0.1:5080",
    coordinatorListenHost: "0.0.0.0",
    realtimePath: "ws",
  }, "separately-shared-access-code"), { code: "invalid_launch_settings" });
  assert.throws(() => resolveCoordinatorEndpoint({
    serverAddress: "http://192.168.10.25:5080",
    coordinatorListenHost: "0.0.0.0",
    realtimePath: "ws",
  }), { code: "invalid_launch_settings" });
  for (const serverAddress of ["http://0.0.0.0:5080", "http://[::]:5080"]) {
    assert.throws(() => resolveCoordinatorEndpoint({
      serverAddress,
      coordinatorListenHost: "0.0.0.0",
      realtimePath: "ws",
    }, "separately-shared-access-code"), { code: "invalid_launch_settings" });
  }
  assert.throws(
    () => endpointWithAdvertisedHost("http://127.0.0.1:43123/teamforge-transfer/v1", "0.0.0.0"),
    { code: "invalid_peer_endpoint" },
  );

  const localOnly = resolveCoordinatorEndpoint({
    serverAddress: "http://127.0.0.1:5080",
    coordinatorListenHost: "127.0.0.1",
    realtimePath: "ws",
  });
  assert.equal(localOnly.host, "127.0.0.1");
  assert.equal(localOnly.advertisedHost, "127.0.0.1");
});

test("managed Host needs a fixed port and a realtime route distinct from the health endpoint", () => {
  for (const url of ["http://127.0.0.1:0", "http://127.0.0.1:0000"]) {
    assert.throws(() => resolveCoordinatorEndpoint({ serverAddress: url, realtimePath: "ws" }),
      { code: "invalid_launch_settings" });
  }
  const serverAddress = "http://127.0.0.1";
  for (const realtimePath of ["health", "/health", "/health/"]) {
    assert.throws(() => resolveCoordinatorEndpoint({ serverAddress, realtimePath }),
      { code: "invalid_launch_settings" });
  }
  for (const [realtimePath, expected] of [["ws", "/ws"], ["/health/realtime/", "/health/realtime"]]) {
    const endpoint = resolveCoordinatorEndpoint({ serverAddress, realtimePath });
    assert.equal(endpoint.port, 80);
    assert.equal(endpoint.healthPath, "/health");
    assert.equal(endpoint.wsPath, expected);
  }
});

test("Host requests a fresh review when the saved source changes during capture (#659)", async (t) => {
  const root = await temporaryRoot("teamforge-host-capture-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const engine = new ProjectPeerEngine({ managedRoot: path.join(fixture.projectRoot, "TeamForgeProjects") });
    const metadata = engine.metadataRoot(fixture.projectUuid);
    const put = ChunkStore.prototype.put;
    let changed = false;
    t.mock.method(ChunkStore.prototype, "put", async function (bytes, hash) {
      if (!changed && this.root === path.join(metadata, "chunks") &&
          bytes.toString("utf8") === "m_EditorVersion: 6000.3.21f1\n") {
        changed = true;
        await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "new saved host contents\n");
      }
      return put.call(this, bytes, hash);
    });
    const result = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(changed, true);
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.kind, "source_changed");
    assert.equal(result.failure.action, "review_source_and_replan");
    assert.equal(await engine.publishedBaseline(fixture.projectUuid), null);
    const writtenManifests = await readdir(path.join(metadata, "manifests")).catch(error => {
      if (error.code === "ENOENT") return [];
      throw error;
    });
    assert.deepEqual(writtenManifests, []);

    const retry = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(retry.state, "awaiting_publish_confirmation");
    assert.match(retry.reviewFingerprint, /^[a-f0-9]{64}$/u);
    assert.equal(orchestrator.coordinatorHandle, null);
  } finally {
    await orchestrator.stop();
    await cleanup(root);
  }
});

test("a failed replacement Host review retires the previous approval", async () => {
  const root = await temporaryRoot("teamforge-host-replacement-review-");
  let starts = 0;
  const orchestrator = new TeamForgeHostOrchestrator({
    workspaceRoot,
    lifecycleManager: { async ensureCoordinator() { starts++; throw new Error("unexpected Coordinator start"); } },
  });
  try {
    const fixture = await hostFixture(root);
    const original = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(original.state, "awaiting_publish_confirmation");
    const replacement = await orchestrator.planHost({
      launchSettingsPath: path.join(fixture.projectRoot, "missing-replacement.launch.json"),
    });
    assert.equal(replacement.state, "needs_action");

    const retired = await orchestrator.commitHost({
      planId: original.planId,
      reviewFingerprint: original.reviewFingerprint,
      confirmation: "PUBLISH",
      // Stop before Coordinator even on the old implementation; this fixture
      // tests only whether the previous review gets past the approval check.
      preferredSeedPort: 0,
    });
    assert.equal(retired.state, "needs_action");
    assert.equal(retired.failure.rawCode, "publish_cancelled");
    assert.equal(starts, 0);
    const engine = new ProjectPeerEngine({ managedRoot: path.join(fixture.projectRoot, "TeamForgeProjects") });
    assert.equal(await engine.publishedBaseline(fixture.projectUuid), null);

    const retry = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(retry.state, "awaiting_publish_confirmation");
    assert.notEqual(retry.planId, original.planId);
    assert.equal(retry.reviewFingerprint, original.reviewFingerprint);
  } finally {
    await orchestrator.stop();
    await cleanup(root);
  }
});

test("Host only advances an unchanged Baseline after reviewing an explicit forced revision", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-wp3-force-revision-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const plan = (options = {}) => orchestrator.planHost({ launchSettingsPath: fixture.launchPath, ...options });
    const commit = (review, fingerprint = review.reviewFingerprint) => orchestrator.commitHost({
      planId: review.planId, reviewFingerprint: fingerprint, confirmation: "PUBLISH",
    });

    const first = await commit(await plan());
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    assert.equal(first.baseline.revision, 1);
    assert.equal((await orchestrator.stop()).state, "idle");

    const invalid = await plan({ forceNewRevision: "true" });
    assert.equal(invalid.failure.rawCode, "invalid_cli_option");
    const ordinary = await plan();
    assert.equal(ordinary.review.reuseExistingBaseline, true);
    const forced = await plan({ forceNewRevision: true });
    assert.equal(forced.review.reuseExistingBaseline, false);
    assert.deepEqual([forced.review.added, forced.review.changed, forced.review.deleted], [0, 0, 0]);
    assert.notEqual(forced.reviewFingerprint, ordinary.reviewFingerprint);
    assert.equal((await commit(forced, ordinary.reviewFingerprint)).failure.rawCode, "publish_cancelled");

    const advanced = await commit(forced);
    assert.equal(advanced.state, "host_ready", JSON.stringify(advanced.failure));
    assert.equal(advanced.baseline.revision, 2);
    assert.equal((await orchestrator.stop()).state, "idle");
    const unchanged = await commit(await plan());
    assert.equal(unchanged.state, "host_ready", JSON.stringify(unchanged.failure));
    assert.deepEqual(unchanged.baseline, advanced.baseline);
    assert.equal(unchanged.previousSessionArchived, undefined);
  } finally {
    await orchestrator.stop();
    await cleanup(root);
  }
});

test("WP3 rejects a source change after review and never reports Host Ready", async () => {
  const root = await temporaryRoot("teamforge-wp3-rereview-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation");
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "changed after review\n");
    const result = await orchestrator.commitHost({
      planId: plan.planId,
      reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH",
    });
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.kind, "source_changed");
    assert.equal(result.failure.action, "review_source_and_replan");
    assert.equal(JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    )).baselineRevision, 0);
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("WP4 Host rejects stale cached Scene hash, path or signed GUID before Coordinator start and Publish", async () => {
  for (const [label, joinOptions, fixtureOptions] of [
    ["hash", { sceneSha256: "a".repeat(64) }, {}],
    ["path", { scenePath: "Assets/MissingScene.unity" }, {}],
    // #662: same path and Scene bytes, different GUID than the signed .meta.
    ["guid", { sceneGuid: "a".repeat(32) }, {}],
    ["missing-meta", {}, { sceneMeta: null }],
    ["malformed-meta", {}, { sceneMeta: "fileFormatVersion: 2\nguid: not-a-guid\n" }],
    ["duplicate-guid", {}, {
      sceneMeta: `${fixtureSceneMeta(FIXTURE_SCENE_GUID)}guid: ${FIXTURE_SCENE_GUID}\n`,
    }],
  ]) {
    const root = await temporaryRoot(`teamforge-wp4-stale-scene-${label}-`);
    const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    try {
      const fixture = await hostFixture(root, fixtureOptions);
      const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(plan.state, "awaiting_publish_confirmation");
      const result = await orchestrator.commitHost({
        planId: plan.planId,
        reviewFingerprint: plan.reviewFingerprint,
        confirmation: "PUBLISH",
        realtimeJoinCode: sessionJoinCode(fixture, joinOptions),
      });
      assert.equal(result.state, "needs_action", label);
      assert.equal(result.failure.kind, "source_changed", label);
      assert.equal(result.failure.action, "review_source_and_replan");
      assert.equal(orchestrator.coordinatorHandle, null);
      assert.equal(orchestrator.seedHandle, null);
      assert.equal(JSON.parse(await readFile(
        path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
        "utf8",
      )).baselineRevision, 0);
    } finally {
      await orchestrator.stop().catch(() => {});
      await cleanup(root);
    }
  }
});

test("WP4 Host rejects a prior cached Scene fingerprint after a reviewed Scene source change", async () => {
  const root = await temporaryRoot("teamforge-wp4-scene-source-change-");
  let orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const staleJoinCode = sessionJoinCode(fixture);
    const firstPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const firstReady = await orchestrator.commitHost({
      planId: firstPlan.planId,
      reviewFingerprint: firstPlan.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: staleJoinCode,
    });
    assert.equal(firstReady.state, "host_ready", JSON.stringify({
      kind: firstReady.failure?.kind,
      rawCode: firstReady.failure?.rawCode,
    }));
    assert.equal(firstReady.baseline.revision, 1);
    await orchestrator.stop();

    await writeFile(path.join(fixture.projectRoot, "Assets", "Scene.unity"), "revision two saved scene\n");
    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    const changedPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(changedPlan.state, "awaiting_publish_confirmation");
    assert.equal(changedPlan.review.changed, 1);
    const rejected = await orchestrator.commitHost({
      planId: changedPlan.planId,
      reviewFingerprint: changedPlan.reviewFingerprint,
      confirmation: "PUBLISH",
      realtimeJoinCode: staleJoinCode,
    });
    assert.equal(rejected.state, "needs_action");
    assert.equal(rejected.failure.kind, "source_changed");
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);
    assert.equal(JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    )).baselineRevision, 1);

  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host keeps a pinned Project usable across restart and republish beside a damaged sibling (#678)", async () => {
  const root = await temporaryRoot("teamforge-host-pinned-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const engine = new ProjectPeerEngine({ managedRoot: path.join(fixture.projectRoot, "TeamForgeProjects") });
    const plan = () => orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    async function start(revision, reuse) {
      const planned = await plan();
      assert.equal(planned.state, "awaiting_publish_confirmation", JSON.stringify(planned.failure));
      assert.equal(planned.review.reuseExistingBaseline, reuse);
      const ready = await orchestrator.commitHost({
        planId: planned.planId, reviewFingerprint: planned.reviewFingerprint, confirmation: "PUBLISH",
        realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
      });
      assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
      assert.equal(ready.baseline.revision, revision);
      const signed = validateInvite(JSON.parse(ready.invite));
      assert.equal(signed.projectUuid, fixture.projectUuid);
      assert.deepEqual(validateBootstrapInvite(JSON.parse(ready.bootstrapInvite)).projectInvite, signed);
      assert.equal((await orchestrator.stop()).state, "idle");
      return signed.ownerKeyId;
    }
    const owner = await start(1, false);
    const sibling = await engine.ensureProject({ projectId: "another-project" });
    const record = path.join(engine.metadataRoot(sibling.projectUuid), "project.json");
    await writeFile(record, "{");
    assert.equal(await start(1, true), owner);
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "saved changes\n");
    assert.equal(await start(2, false), owner);
    assert.equal(await readFile(record, "utf8"), "{");
    // No fallback to ambiguous name-only lookup, a damaged target, or a new registration.
    await assert.rejects(engine.loadPublication({ projectId: fixture.projectId }), { code: "invalid_project_metadata" });
    await assert.rejects(engine.loadPublication({ projectId: fixture.projectId, projectUuid: sibling.projectUuid }),
      { code: "invalid_project_metadata" });
    await assert.rejects(engine.ensureProject({ projectId: "new", projectUuid: randomUUID() }),
      { code: "invalid_project_metadata" });
    await writeFile(record, JSON.stringify({ ...sibling, projectId: fixture.projectId }));
    const duplicate = await plan();
    assert.equal(duplicate.failure?.rawCode, "project_uuid_conflict");
    assert.equal((await engine.publishedBaseline(fixture.projectUuid)).baselineRevision, 2);
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("WP3 re-arms an empty Coordinator from revision 2, publishes only changed source, and resumes no-op Host without revision 3", async () => {
  const root = await temporaryRoot("teamforge-wp3-registry-rearm-");
  let orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);

    let firstReady;
    for (let attempt = 0; attempt < 3; attempt++) {
      if (attempt > 0) {
        fixture.serverPort = await unusedPort();
        const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
        settings.serverAddress = "http://127.0.0.1:" + fixture.serverPort;
        await writeFile(fixture.launchPath, JSON.stringify(settings));
      }
      const firstPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(firstPlan.state, "awaiting_publish_confirmation", firstPlan.failure?.rawCode);
      firstReady = await orchestrator.commitHost({
        planId: firstPlan.planId,
        reviewFingerprint: firstPlan.reviewFingerprint,
        confirmation: "PUBLISH",
      });
      // A different test file can claim our released port before the first bind.
      // Retry only this pre-publication bind conflict, never a published baseline.
      if (firstReady.state !== "needs_action" || firstReady.failure?.rawCode !== "port_conflict" ||
          firstReady.failure?.stage !== "start_coordinator") break;
    }
    assert.equal(firstReady.state, "host_ready", JSON.stringify(firstReady.failure));
    assert.equal(firstReady.baseline.revision, 1);
    assert.equal(firstReady.bootstrapInvite, undefined);
    await orchestrator.stop();

    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "revision two\n");
    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    const secondPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(secondPlan.state, "awaiting_publish_confirmation");
    assert.equal(secondPlan.review.reuseExistingBaseline, false);
    assert.equal(secondPlan.review.changed, 1);
    const secondReady = await orchestrator.commitHost({
      planId: secondPlan.planId,
      reviewFingerprint: secondPlan.reviewFingerprint,
      confirmation: "PUBLISH",
    });
    assert.equal(secondReady.state, "host_ready", JSON.stringify(secondReady.failure));
    assert.equal(secondReady.baseline.revision, 2);
    assert.equal(validateInvite(JSON.parse(secondReady.invite)).projectUuid, fixture.projectUuid);
    assert.equal(JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    )).baselineRevision, 2);
    await orchestrator.stop();

    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    const resumePlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(resumePlan.state, "awaiting_publish_confirmation");
    assert.equal(resumePlan.review.reuseExistingBaseline, true);
    assert.equal(resumePlan.review.added, 0);
    assert.equal(resumePlan.review.changed, 0);
    assert.equal(resumePlan.review.deleted, 0);
    const resumed = await orchestrator.commitHost({
      planId: resumePlan.planId,
      reviewFingerprint: resumePlan.reviewFingerprint,
      confirmation: "PUBLISH",
    });
    assert.equal(resumed.state, "host_ready", JSON.stringify(resumed.failure));
    assert.equal(resumed.baseline.revision, 2);
    assert.equal(validateInvite(JSON.parse(resumed.invite)).projectUuid, fixture.projectUuid);
    assert.equal(JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    )).baselineRevision, 2);
    const stopped = await orchestrator.stop();
    assert.equal(stopped.state, "idle");
    assert.equal(stopped.stopped.length, 2);
    assert(stopped.stopped.every((item) => item.stopped && item.graceful));
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("WP3 existing-Baseline resume rechecks saved source after review and never reports stale Host Ready", async () => {
  const root = await temporaryRoot("teamforge-wp3-resume-rereview-");
  let orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const fixture = await hostFixture(root);
    const firstPlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const firstReady = await orchestrator.commitHost({
      planId: firstPlan.planId,
      reviewFingerprint: firstPlan.reviewFingerprint,
      confirmation: "PUBLISH",
    });
    assert.equal(firstReady.state, "host_ready");
    assert.equal(firstReady.baseline.revision, 1);
    await orchestrator.stop();

    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
    const resumePlan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(resumePlan.review.reuseExistingBaseline, true);
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "changed after resume review\n");
    const result = await orchestrator.commitHost({
      planId: resumePlan.planId,
      reviewFingerprint: resumePlan.reviewFingerprint,
      confirmation: "PUBLISH",
    });
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.kind, "source_changed");
    assert.equal(JSON.parse(await readFile(
      path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json"),
      "utf8",
    )).baselineRevision, 1);

    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "host baseline\n");
    const secondResume = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(secondResume.review.reuseExistingBaseline, true);
    const ensureCoordinator = orchestrator.lifecycle.ensureCoordinator.bind(orchestrator.lifecycle);
    orchestrator.lifecycle.ensureCoordinator = async options => {
      const handle = await ensureCoordinator(options);
      const launch = await readFile(fixture.launchPath, "utf8");
      await writeFile(fixture.launchPath, `${launch}\n`);
      return handle;
    };
    const changedLaunch = await orchestrator.commitHost({
      planId: secondResume.planId, reviewFingerprint: secondResume.reviewFingerprint, confirmation: "PUBLISH",
    });
    assert.equal(changedLaunch.state, "needs_action");
    assert.equal(changedLaunch.failure.kind, "source_changed");
    assert.equal(changedLaunch.failure.stage, "verify_existing_baseline");
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);
  } finally {
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host commit reports current non-secret stage without changing underlying stable failure codes", async () => {
  const root = await temporaryRoot("teamforge-host-stages-");
  try {
    const fixture = await hostFixture(root);
    let attempt = 0;
    const manager = {
      async ensureCoordinator() {
        attempt += 1;
        if (attempt === 1) {
          throw new TeamForgePeerError("coordinator_start_timeout",
            "Injected Coordinator launch/health failure.");
        }
        // Second attempt has a fake non-owned listener; connecting to the
        // known unused test port must fail at the next, distinct stage.
        return { owned: false };
      },
    };
    const orchestrator = new TeamForgeHostOrchestrator({
      workspaceRoot, lifecycleManager: manager,
    });
    const commitPlan = async () => {
      const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(plan.state, "awaiting_publish_confirmation");
      return orchestrator.commitHost({
        planId: plan.planId, reviewFingerprint: plan.reviewFingerprint,
        confirmation: "PUBLISH",
      });
    };
    const first = await commitPlan();
    assert.equal(first.state, "needs_action");
    assert.equal(first.failure.rawCode, "coordinator_start_timeout");
    assert.equal(first.failure.stage, "start_coordinator");
    assert.equal(first.failure.action, "start_or_select_server");
    assert.match(first.failure.message, /Injected Coordinator launch/);
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);

    const second = await commitPlan();
    assert.equal(second.state, "needs_action");
    assert.equal(second.failure.stage, "read_coordinator_baseline");
    assert.notEqual(second.failure.rawCode, "coordinator_start_timeout");
    assert.equal(typeof second.failure.rawCode, "string");
    assert.notEqual(second.operationId, first.operationId);
    assert(!second.failure.message.includes("Injected Coordinator launch"));
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.ready, null);
    assert(!JSON.stringify(second).includes("TEAMFORGE_AUTH_TOKEN"));
  } finally {
    await cleanup(root);
  }
});

test("#223 Host reports the real port conflict and retries without stale failure or ownership", { timeout: 30_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-port-retry-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const foreign = createHttpServer((_request, response) => {
    response.writeHead(200, { "Content-Type": "text/plain" });
    response.end("Unrelated fixture listener");
  });
  try {
    const fixture = await hostFixture(root);
    const initial = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(initial.state, "awaiting_publish_confirmation");
    const missingRealtime = await orchestrator.commitHost({
      planId: initial.planId,
      reviewFingerprint: initial.reviewFingerprint,
      confirmation: "PUBLISH",
      requireRealtimeBootstrap: true,
    });
    assert.equal(missingRealtime.failure.rawCode, "realtime_session_missing");
    assert.equal(missingRealtime.failure.stage, "validate_approved_review");
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation");
    // The port becomes occupied after review; a plan is not a reservation.
    await new Promise((resolve, reject) => {
      foreign.once("error", reject);
      foreign.listen(fixture.serverPort, "127.0.0.1", resolve);
    });
    const preferredSeedPort = await unusedPort();
    const commit = (candidate) => orchestrator.commitHost({
      planId: candidate.planId,
      reviewFingerprint: candidate.reviewFingerprint,
      confirmation: "PUBLISH",
      preferredSeedPort,
    });
    const result = await commit(plan);
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.rawCode, "port_conflict");
    assert.equal(result.failure.stage, "start_coordinator");
    assert.notEqual(result.operationId, missingRealtime.operationId);
    assert.notEqual(result.failure.message, missingRealtime.failure.message);
    assert.equal(orchestrator.coordinatorHandle, null);
    assert.equal(orchestrator.seedHandle, null);
    assert.equal(orchestrator.ready, null);
    assert.equal(orchestrator.lifecycle.records.size, 0);
    const descriptor = path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json");
    assert.equal(JSON.parse(await readFile(descriptor, "utf8")).baselineRevision, 0);
    assert.equal((await commit(plan)).failure.rawCode, "publish_cancelled");
    assert.equal((await orchestrator.stop()).state, "idle");
    const response = await fetch(`http://127.0.0.1:${fixture.serverPort}/health`);
    assert.equal(await response.text(), "Unrelated fixture listener");
    await new Promise((resolve, reject) =>
      foreign.close((error) => error ? reject(error) : resolve()));

    const retry = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(retry.state, "awaiting_publish_confirmation");
    assert.notEqual(retry.planId, plan.planId);
    const ready = await commit(retry);
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    assert.notEqual(ready.operationId, result.operationId);
    assert.equal(ready.failure, undefined);
    assert.equal(ready.baseline.revision, 1);
    assert.equal((await orchestrator.health()).state, "host_ready");
    const stopped = await orchestrator.stop();
    assert.equal(stopped.state, "idle");
    assert.equal(stopped.stopped.filter((item) => item.stopped).length, 2);
  } finally {
    if (foreign.listening) await new Promise((resolve) => foreign.close(resolve));
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host preflight stage failure is distinct from Coordinator launch and never starts it", async () => {
  const root = await temporaryRoot("teamforge-host-preflight-stage-");
  try {
    const fixture = await hostFixture(root);
    let starts = 0;
    const orchestrator = new TeamForgeHostOrchestrator({
      workspaceRoot,
      lifecycleManager: { ensureCoordinator: async () => { starts++; throw new Error("must not start"); } },
    });
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation");
    const denied = await orchestrator.commitHost({
      planId: plan.planId, reviewFingerprint: plan.reviewFingerprint,
      confirmation: "PUBLISH", requireRealtimeBootstrap: true,
    });
    assert.equal(denied.failure.stage, "validate_approved_review");
    assert.equal(denied.failure.rawCode, "realtime_session_missing");
    assert.equal(denied.failure.previousSessionArchived, undefined);
    assert.equal(starts, 0);
    assert.equal(orchestrator.coordinatorHandle, null);
  } finally { await cleanup(root); }
});

const liveOwnedRecords = (lifecycle) => [...lifecycle.records.values()].filter((record) =>
  record.owned && record.child.exitCode === null && record.child.signalCode === null);

test("failed Host startup stops owned children it holds no handle for, and Stop never reports Idle over a live child (#667)", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-stop-ownership-");
  const lifecycle = new TeamForgeProcessLifecycleManager({ workspaceRoot });
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot, lifecycleManager: lifecycle });
  const realEnsurePublishingSeed = lifecycle.ensurePublishingSeed.bind(lifecycle);
  const realStopSeed = lifecycle.stopSeed.bind(lifecycle);
  const realStopAll = lifecycle.stopAll.bind(lifecycle);
  try {
    const fixture = await hostFixture(root);
    // Fault injection: the owned Seed really starts, then its post-start
    // verification fails, so commitHost never receives its handle.
    lifecycle.ensurePublishingSeed = async (options) => {
      await realEnsurePublishingSeed(options);
      throw new TeamForgePeerError("verify_seed_registration", "Injected post-start verification failure.");
    };
    let plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const failed = await orchestrator.commitHost({
      planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
    });
    assert.equal(failed.state, "needs_action");
    assert.deepEqual(liveOwnedRecords(lifecycle), [], "no owned child may outlive a failed startup");
    lifecycle.ensurePublishingSeed = realEnsurePublishingSeed;

    plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const ready = await orchestrator.commitHost({
      planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
    });
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    // A rejected stop must not be reported as Idle and must keep the handle.
    lifecycle.stopSeed = async () => { throw new Error("injected stop failure"); };
    lifecycle.stopAll = async () => { throw new Error("injected stopAll failure"); };
    const partial = await orchestrator.stop();
    assert.equal(partial.state, "needs_action");
    assert.equal(partial.failure.rawCode, "host_stop_incomplete");
    assert.notEqual(orchestrator.seedHandle, null);
    assert.equal(liveOwnedRecords(lifecycle).length > 0, true);
    lifecycle.stopSeed = realStopSeed;
    lifecycle.stopAll = realStopAll;
    const retried = await orchestrator.stop();
    assert.equal(retried.state, "idle", JSON.stringify(retried.failure));
    assert.deepEqual(liveOwnedRecords(lifecycle), []);
  } finally {
    lifecycle.ensurePublishingSeed = realEnsurePublishingSeed;
    lifecycle.stopSeed = realStopSeed;
    lifecycle.stopAll = realStopAll;
    await orchestrator.stop().catch(() => {});
    await lifecycle.stopAll({ forceOwnedAfterTimeout: true }).catch(() => {});
    await cleanup(root);
  }
});

test("Host and Coordinator reflect verified owned Seed loss, corruption, and repair (#666)", { timeout: 60_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-health-chunk-loss-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  let backup;
  let observer;
  try {
    const fixture = await hostFixture(root);
    let ready;
    for (let attempt = 0; attempt < 3; attempt++) {
      if (attempt > 0) {
        fixture.serverPort = await unusedPort();
        const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
        settings.serverAddress = "http://127.0.0.1:" + fixture.serverPort;
        await writeFile(fixture.launchPath, JSON.stringify(settings));
      }
      const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(plan.state, "awaiting_publish_confirmation", plan.failure?.rawCode);
      ready = await orchestrator.commitHost({
        planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
        realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
      });
      // The fixture releases an ephemeral port before the Coordinator binds it.
      // Retry only a pre-publication bind conflict, with a fresh reviewed plan.
      if (ready.state !== "needs_action" || ready.failure?.rawCode !== "port_conflict" ||
          ready.failure?.stage !== "start_coordinator") break;
    }
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    assert.equal(ready.baseline.revision, 1);
    assert.equal((await orchestrator.health()).state, "host_ready");

    const { chunkStore, requiredChunks } = orchestrator.healthContext;
    const managedRoot = path.join(fixture.projectRoot, "TeamForgeProjects");
    const engine = new ProjectPeerEngine({ managedRoot });
    const publication = await engine.loadPublication({ projectId: fixture.projectId, requireApproved: true });
    const backupStore = new ChunkStore(path.join(root, "backup-chunks"));
    for (const { hash, size } of requiredChunks) await backupStore.put(await chunkStore.read(hash, size), hash);
    const connection = {
      serverAddress: `http://127.0.0.1:${fixture.serverPort}`, projectId: fixture.projectId,
      sessionId: fixture.sessionId, authenticationToken: String(process.env.TEAMFORGE_AUTH_TOKEN ?? ""),
    };
    backup = await engine.startSeed({ publication: { ...publication, store: backupStore },
      coordinatorOptions: { ...connection, userId: "backup", userName: "Backup" } });
    observer = new CoordinatorClient({ ...connection, userId: "observer", userName: "Observer" });
    const initial = await observer.connect();
    const ownedPeer = initial.peers.find((peer) => peer.endpoint === orchestrator.seedHandle.identity.endpoint);
    assert.equal(ownedPeer.completeBaseline, true);
    assert.equal(initial.peers.find((peer) => peer.endpoint === backup.endpoint).completeBaseline, true);
    const { hash, size } = requiredChunks.find((chunk) => chunk.size > 0);
    const original = await chunkStore.read(hash, size);
    const corrupted = Buffer.from(original);
    corrupted[0] ^= 1;
    const chunkPath = chunkStore.pathForHash(hash);
    const observeUpdate = async (change) => {
      const [events] = await Promise.all([
        once(observer, "project_peer_updated", { signal: AbortSignal.timeout(8_000) }),
        change(),
      ]);
      return events[0].peer;
    };

    for (const damage of [() => writeFile(chunkPath, corrupted), () => rm(chunkPath)]) {
      const partial = await observeUpdate(damage);
      assert.equal(partial.endpoint, ownedPeer.endpoint);
      assert.equal(partial.connectionId, ownedPeer.connectionId);
      assert.equal(partial.ownerProofVerified, ownedPeer.ownerProofVerified);
      assert.equal(partial.manifestHash, ownedPeer.manifestHash);
      assert.equal(partial.completeBaseline, false);
      assert.equal(partial.availableChunkCount, requiredChunks.length - 1);
      const degraded = await orchestrator.health();
      assert.equal(degraded.state, "needs_action");
      assert.equal(degraded.failure.rawCode, "baseline_unavailable");

      // Repair with the original signed content, independent of the Unity source.
      const restored = await observeUpdate(() => chunkStore.put(original, hash));
      assert.equal(restored.connectionId, ownedPeer.connectionId);
      assert.equal(restored.availableChunkCount, requiredChunks.length);
      assert.equal(restored.completeBaseline, true);
      assert.equal((await orchestrator.health()).state, "host_ready");
    }
    observer.close();
    const final = await observer.connect();
    assert.equal(final.baseline.descriptorHash, initial.baseline.descriptorHash);
    assert.equal(final.peers.find((peer) => peer.endpoint === backup.endpoint).completeBaseline, true);
  } finally {
    observer?.close();
    await backup?.stop();
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
});

test("Host planning reports a path collision privately and invalidates the earlier approval", async t => {
  const root = await temporaryRoot("teamforge-case-host-");
  const runner = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const f = await hostFixture(root);
    const plan = () => runner.planHost({ launchSettingsPath: f.launchPath });
    const prior = await plan();
    assert.equal(prior.state, "awaiting_publish_confirmation");
    const names = ["PrivateName.txt", "privatename.txt"];
    const asset = name => path.join(f.projectRoot, "Assets", name);
    await writeFile(asset(names[0]), "first");
    try {
      await writeFile(asset(names[1]), "second", { flag: "wx" });
    } catch (error) {
      if (error.code === "EEXIST") return t.skip("This volume folds file casing.");
      throw error;
    }

    const refusal = await plan();
    assert.equal(refusal.state, "needs_action");
    assert.equal(refusal.failure.rawCode, "case_collision");
    assert.match(refusal.failure.message, /Windows/);
    assert.match(refusal.failure.message, /rename/i);
    assert.doesNotMatch(JSON.stringify(refusal), /PrivateName/i);
    assert.ok(!JSON.stringify(refusal).includes(root));
    const stale = await runner.commitHost({ planId: prior.planId,
      reviewFingerprint: prior.reviewFingerprint, confirmation: "PUBLISH" });
    assert.equal(stale.failure?.rawCode, "publish_cancelled");
    assert.equal(runner.coordinatorHandle, null);
    assert.equal(runner.seedHandle, null);

    await fs.rename(asset(names[1]), asset("Distinct.txt"));
    const corrected = await plan();
    assert.equal(corrected.state, "awaiting_publish_confirmation");
    assert.notEqual(corrected.reviewFingerprint, prior.reviewFingerprint);
  } finally {
    await runner.stop();
    await cleanup(root);
  }
});

test("Host refuses a TeamForge that would not go along to Guests, and names what they do not get", { timeout: 60_000 }, async t => {
  const root = await temporaryRoot("teamforge-travels-host-");
  t.after(() => cleanup(root));
  const f = await hostFixture(root);
  const runner = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const plan = () => runner.planHost({ launchSettingsPath: f.launchPath });
    const packages = path.join(f.projectRoot, "Packages", "manifest.json");
    const before = await readFile(packages, "utf8");
    await writeFile(packages, `${JSON.stringify({ dependencies: { ...JSON.parse(before).dependencies,
      "com.eunsung.teamforge": "https://example.invalid/teamforge.git" } })}\n`);
    assert.equal((await plan()).failure.rawCode, "teamforge_package_not_transferable");
    await writeFile(packages, before);
    const plain = await plan();
    assert.equal(plain.state, "awaiting_publish_confirmation", JSON.stringify(plain.failure));
    assert.equal(Object.hasOwn(plain.review, "omitted"), false);
    await mkdir(path.join(f.projectRoot, "Assets", "Secrets"));
    await writeFile(path.join(f.projectRoot, "Assets", "Secrets.meta"), "guid\n");
    const less = await plan();
    assert.equal(less.review.omitted, 1);
    assert.deepEqual(less.review.omittedPreview, ["Assets/Secrets"]);
  } finally { await runner.stop(); }
});

test("Host warns before approval only when this saved revision needs compact-capable Guests", { timeout: 60_000 }, async t => {
  const root = await temporaryRoot("teamforge-compact-host-");
  t.after(() => cleanup(root));
  const f = await hostFixture(root);
  const runner = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const plan = () => runner.planHost({ launchSettingsPath: f.launchPath });
    const small = await plan();
    assert.equal(small.state, "awaiting_publish_confirmation");
    assert.equal(Object.hasOwn(small.review, "requiresCompactGuest"), false);
    for (let offset = 0; offset < 5500; offset += 64)
      await Promise.all(Array.from({ length: Math.min(64, 5500 - offset) }, (_, i) =>
        writeFile(path.join(f.projectRoot, "Assets", "a".repeat(177) + (offset + i) + ".txt"), "")));
    const large = await plan();
    assert.equal(large.state, "awaiting_publish_confirmation", JSON.stringify(large.failure));
    assert.equal(large.review.requiresCompactGuest, true);
    assert.notEqual(large.reviewFingerprint, small.reviewFingerprint);
    assert.equal(runner.seedHandle, null);
    const refused = await runner.commitHost({ planId: large.planId, reviewFingerprint: large.reviewFingerprint, confirmation: "" });
    assert.equal(refused.failure.rawCode, "publish_cancelled");
    const ready = await runner.commitHost({ planId: large.planId, reviewFingerprint: large.reviewFingerprint, confirmation: "PUBLISH" });
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    await runner.stop();
    const reuse = await plan();
    assert.equal(reuse.state, "awaiting_publish_confirmation", JSON.stringify(reuse.failure));
    assert.equal(reuse.review.reuseExistingBaseline, true);
    assert.equal(reuse.review.requiresCompactGuest, true);
  } finally { await runner.stop(); }
});

test("a Host budget refusal retires an older approval before a corrected publication", async () => {
  const root = await temporaryRoot("teamforge-meta-host-");
  const originalLstat = fs.lstat, originalOpen = fs.open;
  const runner = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    const f = await hostFixture(root);
    const prior = await runner.planHost({ launchSettingsPath: f.launchPath });
    assert.equal(prior.state, "awaiting_publish_confirmation");
    const big = path.join(f.projectRoot, "Assets", "큰 파일.bin");
    await writeFile(big, "normal content");
    let opens = 0, vstat = 0;
    // Model a large source using metadata only, to keep this fixture small.
    fs.lstat = async (candidate, ...args) => {
      const info = await originalLstat(candidate, ...args);
      if (candidate === big && typeof info.size === "bigint") {
        info.size = 256n * 1024n * 1024n * 1024n;
        vstat++;
      }
      return info;
    };
    fs.open = async (candidate, ...args) => {
      if (candidate === big) {
        opens++;
        throw new Error("Host should not open content that cannot fit in a Manifest.");
      }
      return originalOpen(candidate, ...args);
    };
    syncBuiltinESMExports();
    const refusal = await runner.planHost({ launchSettingsPath: f.launchPath });
    assert.equal(refusal.failure?.rawCode, "metadata_too_large", JSON.stringify(refusal));
    assert.ok(vstat >= 1, "the budget saw the modeled source size");
    assert.equal(opens, 0);
    const stale = await runner.commitHost({ planId: prior.planId,
      reviewFingerprint: prior.reviewFingerprint, confirmation: "PUBLISH", preferredSeedPort: 0 });
    assert.equal(stale.failure?.rawCode, "publish_cancelled");
    assert.equal(runner.plans.size, 0);
    assert.equal(runner.coordinatorHandle, null);
    assert.equal(runner.seedHandle, null);
    fs.lstat = originalLstat;
    fs.open = originalOpen;
    syncBuiltinESMExports();
    const corrected = await runner.planHost({ launchSettingsPath: f.launchPath });
    assert.equal(corrected.state, "awaiting_publish_confirmation", JSON.stringify(corrected));
    assert.match(corrected.reviewFingerprint, /^[0-9a-f]{64}$/u);
    assert.equal(runner.plans.size, 1);
    assert.equal(runner.coordinatorHandle, null);
    assert.equal(runner.seedHandle, null);
    const descriptor = JSON.parse(await readFile(path.join(f.projectRoot, "ProjectSettings", "TeamForgeProject.json"), "utf8"));
    assert.equal(descriptor.baselineRevision, 0);
    assert.notEqual(corrected.planId, prior.planId);
    const ready = await runner.commitHost({ planId: corrected.planId,
      reviewFingerprint: corrected.reviewFingerprint, confirmation: "PUBLISH" });
    assert.equal(ready.state, "host_ready", JSON.stringify(ready));
    const engine = new ProjectPeerEngine({ managedRoot: path.join(f.projectRoot, "TeamForgeProjects") });
    assert.equal((await engine.publishedBaseline(f.projectUuid)).baselineRevision, 1);
  } finally {
    fs.lstat = originalLstat;
    fs.open = originalOpen;
    syncBuiltinESMExports();
    await runner.stop();
    await cleanup(root);
  }
});

test("packaged Host enables M1-M4 by default and follows the Host Editor's capabilities", async () => {
  const root = await temporaryRoot("teamforge-host-defaults-");
  try {
    const managedRoot = path.join(root, "UnityHost", "TeamForgeProjects");
    const database = await hostDurableSessionDatabase(managedRoot);
    assert(database.startsWith(await fs.realpath(managedRoot) + path.sep));
    assert.equal(path.basename(path.dirname(path.dirname(database))), ".teamforge-coordinator");

    const defaults = await hostCoordinatorEnvironment({ managedRoot }, {});
    assert.equal(defaults.hostOwnedDatabase, true);
    assert.deepEqual(defaults.variables, {
      TEAMFORGE_COMPONENT_PROJECT_ROOT: managedRoot,
      TEAMFORGE_COMPONENT_PROPERTY_SYNC: "1",
      TEAMFORGE_COMPONENT_STRUCTURE_SYNC: "1",
      TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC: "1",
      TEAMFORGE_DURABLE_SESSION_DB: database,
    });

    // A Project whose pipeline has no default 3D material offers no primitives, so
    // its own Coordinator must not require them.
    const noPrimitives = await hostCoordinatorEnvironment({ managedRoot, primitiveTemplateSync: false }, {});
    assert.equal(noPrimitives.variables.TEAMFORGE_COMPONENT_STRUCTURE_SYNC, "1");
    assert.equal(noPrimitives.variables.TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC, "0");
    // Each capability requires the one before it, as the Coordinator enforces.
    const off = await hostCoordinatorEnvironment({ managedRoot, componentPropertySync: false }, {});
    for (const name of ["PROPERTY", "STRUCTURE"]) assert.equal(off.variables[`TEAMFORGE_COMPONENT_${name}_SYNC`], "0");
    assert.equal(off.variables.TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC, "0");

    // An explicit operator database (empty turns M4 off) wins and is never archived.
    for (const value of ["", path.join(root, "operator.sqlite")]) {
      const operator = await hostCoordinatorEnvironment({ managedRoot }, { TEAMFORGE_DURABLE_SESSION_DB: value });
      assert.equal(operator.hostOwnedDatabase, false);
      assert.equal(operator.variables.TEAMFORGE_DURABLE_SESSION_DB, value);
    }
    await assert.rejects(
      hostCoordinatorEnvironment({ managedRoot, primitiveTemplateSync: "yes" }, {}),
      (error) => error.code === "invalid_lifecycle_config",
    );
  } finally {
    await cleanup(root);
  }
});

test("Host archives its Session store as one directory without deleting anything", async () => {
  const root = await temporaryRoot("teamforge-host-session-archive-");
  try {
    const managedRoot = path.join(root, "TeamForgeProjects");
    assert.equal(await archiveHostDurableSessions(managedRoot), null);

    const database = await hostDurableSessionDatabase(managedRoot);
    await mkdir(path.dirname(database), { recursive: true });
    for (const suffix of ["", "-wal", "-shm"]) await writeFile(database + suffix, `bytes${suffix}`);
    const archived = await archiveHostDurableSessions(managedRoot, new Date("2026-12-10T01:02:03.004Z"));
    assert.match(path.basename(archived), /^2026-12-10T01-02-03-004Z-[0-9a-f]{8}$/u);
    assert.equal(path.dirname(archived), path.join(path.dirname(path.dirname(database)), "archived-sessions"));
    // The database and its WAL/SHM sidecars move together; nothing is left behind.
    for (const suffix of ["", "-wal", "-shm"]) {
      assert.equal(await readFile(path.join(archived, path.basename(database) + suffix), "utf8"), `bytes${suffix}`);
    }
    await assert.rejects(fs.lstat(path.dirname(database)), { code: "ENOENT" });
    assert.equal(await archiveHostDurableSessions(managedRoot), null);

    if (process.platform !== "win32") {
      const elsewhere = path.join(root, "elsewhere");
      await mkdir(elsewhere);
      await fs.symlink(elsewhere, path.dirname(database));
      await assert.rejects(archiveHostDurableSessions(managedRoot), (error) => error.code === "invalid_managed_root");
      assert.deepEqual(await readdir(elsewhere), []);
    }
  } finally {
    await cleanup(root);
  }
});

async function durableEditor(fixture, userId = "host-editor", presenceOnly = false) {
  const socket = new WebSocket(`ws://127.0.0.1:${fixture.serverPort}/ws`);
  const frames = [];
  const waiters = [];
  socket.on("message", (data) => {
    const value = JSON.parse(data.toString("utf8"));
    const index = waiters.findIndex((waiter) => waiter.requestId === value.requestId);
    if (index < 0) frames.push(value);
    else waiters.splice(index, 1)[0].resolve(value);
  });
  await once(socket, "open");
  let sequence = 0;
  const request = (type, fields) => new Promise((resolve, reject) => {
    const requestId = `host-default-${++sequence}`;
    const timer = setTimeout(() => reject(new Error(`${type} timed out: ${JSON.stringify(frames)}`)), 10_000);
    waiters.push({ requestId, resolve: (value) => { clearTimeout(timer); resolve(value); } });
    socket.send(JSON.stringify({ type, protocolVersion: 1, requestId, ...fields }));
  });
  const ack = await request("hello", {
    projectId: fixture.projectId, sessionId: fixture.sessionId, userId, userName: userId,
    userColor: "#AABBCC", supportsPresence: true,
    ...(!presenceOnly ? {
      supportsTransformSync: true, supportsHierarchySync: true, supportsProjectTransfer: true,
      supportsDurableSessionRecovery: true, supportsComponentPropertySync: true,
      supportsComponentStructureSync: true, supportsPrimitiveTemplateSync: true,
    } : {}),
  });
  const snapshot = async (type) => {
    const signal = AbortSignal.timeout(10_000);
    while (true) {
      const found = frames.find((frame) => frame.type === type);
      if (found) return found;
      await once(socket, "message", { signal });
    }
  };
  return { socket, ack, request, snapshot };
}

test("real Host publication and realtime authority survive two bridge reattachments", { timeout: 45_000 }, async (t) => {
  const root = await temporaryRoot("teamforge-real-retained-host-");
  const fixture = await hostFixture(root);
  const seedPort = await unusedPort();
  const token = randomUUID().replaceAll("-", "") + randomUUID().replaceAll("-", "");
  const script = path.join(workspaceRoot, "project-peer", "src", "host-orchestrator-cli.mjs");
  const child = spawn(process.execPath, [script, "--workspace-root", workspaceRoot], {
    cwd: workspaceRoot, windowsHide: true, stdio: ["pipe", "pipe", "ignore"],
    env: { ...process.env, TEAMFORGE_DURABLE_SESSION_DB: path.join(root, "session.sqlite"),
      TEAMFORGE_AUTH_TOKEN: "", TEAMFORGE_OWNER_PRIVATE_KEY: "",
      TEAMFORGE_HOST_CONTROL_SECRET: token, TEAMFORGE_HOST_RETAIN_GRACE_MS: "60000" },
  });
  const exited = once(child, "exit");
  let controlSocket, editorSocket, anchorSocket;
  t.after(async () => {
    controlSocket?.destroy();
    editorSocket?.terminate();
    anchorSocket?.terminate();
    if (child.exitCode === null && child.signalCode === null) {
      child.kill("SIGTERM");
      try { await once(child, "exit", { signal: AbortSignal.timeout(8_000) }); }
      catch { if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL"); }
    }
    await cleanup(root);
  });

  const pipe = createInterface({ input: child.stdout, crlfDelay: Infinity })[Symbol.asyncIterator]();
  async function nextFrame(read) {
    const { done, value } = await read.next();
    assert.equal(done, false, "the real Host bridge closed before replying");
    return JSON.parse(value);
  }
  async function request(socket, read, operation, args = {}) {
    const requestId = randomUUID();
    socket.write(JSON.stringify({ requestId, operation, arguments: args }) + "\n");
    const reply = await nextFrame(read);
    assert.equal(reply.requestId, requestId);
    return reply;
  }

  let ready;
  for (let attempt = 0; attempt < 3; attempt++) {
    if (attempt > 0) {
      fixture.serverPort = await unusedPort();
      const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
      settings.serverAddress = "http://127.0.0.1:" + fixture.serverPort;
      await writeFile(fixture.launchPath, JSON.stringify(settings));
    }
    const plan = await request(child.stdin, pipe, "planHost", {
      launchSettingsPath: fixture.launchPath, preferredSeedPort: seedPort,
    });
    assert.equal(plan.state, "awaiting_publish_confirmation", plan.failure?.rawCode);
    ready = await request(child.stdin, pipe, "commitHost", {
      planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
    });
    // Other test files can claim our released ephemeral Coordinator port.
    // Retry only this pre-publication bind conflict, with a fresh plan.
    if (ready.state !== "needs_action" || ready.failure?.rawCode !== "port_conflict" ||
        ready.failure?.stage !== "start_coordinator") break;
  }
  assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
  assert.equal(ready.server.owned, true);
  assert.equal(ready.seed.owned, true);
  assert.equal(ready.baseline.revision, 1);
  assert.equal(validateBootstrapInvite(JSON.parse(ready.bootstrapInvite)).projectInvite.projectUuid, fixture.projectUuid);

  // Keep a teammate present throughout, as in an actual Host script reload.
  // An empty durable Session may deliberately start a new authority epoch.
  const anchor = await durableEditor(fixture, "continuously-connected-teammate");
  anchorSocket = anchor.socket;
  assert.equal(anchor.ack.type, "hello_ack", anchor.ack.code);
  const { authorityEpoch, durableSessionId } = anchor.ack;
  async function verifyEditor(userId) {
    const editor = await durableEditor(fixture, userId);
    editorSocket = editor.socket;
    assert.equal(editor.ack.type, "hello_ack", editor.ack.code);
    assert.match(editor.ack.authorityEpoch, /^[a-f0-9-]{36}$/u);
    assert.match(editor.ack.durableSessionId, /^[a-f0-9-]{36}$/u);
    assert.equal(editor.ack.authorityEpoch, authorityEpoch, "the realtime authority must not have restarted");
    assert.equal(editor.ack.durableSessionId, durableSessionId);
    const registry = await editor.snapshot("project_registry_snapshot");
    assert.equal(registry.baseline.descriptorHash, ready.baseline.descriptorHash);
    assert.equal(registry.baseline.manifestHash, ready.baseline.manifestHash);
    const closed = once(editorSocket, "close");
    editorSocket.close();
    await closed;
    editorSocket = null;
  }
  await verifyEditor("original-editor");

  const control = await request(child.stdin, pipe, "control");
  assert.equal(control.state, "control_ready");
  assert.equal(control.bridgePid, child.pid);
  const detached = await request(child.stdin, pipe, "detach");
  assert.equal(detached.state, "retained");
  child.stdin.end();

  for (const round of [1, 2]) {
    controlSocket = net.createConnection({ host: "127.0.0.1", port: control.controlPort });
    await once(controlSocket, "connect");
    const reader = createInterface({ input: controlSocket, crlfDelay: Infinity })[Symbol.asyncIterator]();
    controlSocket.write(JSON.stringify({ controlVersion: 1, token }) + "\n");
    const attach = await nextFrame(reader);
    assert.equal(attach.state, "control_attached");
    assert.equal(attach.bridgePid, control.bridgePid);
    assert.equal(attach.bridgeStartedAtUnixMs, control.bridgeStartedAtUnixMs);
    assert.equal(attach.workspaceRootHash, control.workspaceRootHash);
    const snapshot = await request(controlSocket, reader, "snapshot");
    assert.equal(snapshot.state, "host_ready", snapshot.failure?.rawCode);
    assert.deepEqual(snapshot.baseline, ready.baseline);
    assert.ok(snapshot.bootstrapInvite === ready.bootstrapInvite, "retention must not republish the approved Baseline");
    const health = await request(controlSocket, reader, "health");
    assert.equal(health.state, "host_ready", health.failure?.rawCode);
    assert.equal(health.seed.port, ready.seed.port);
    assert.equal(health.baseline.revision, ready.baseline.revision);
    assert.equal((await anchor.request("ping", { clientTimestampUnixMs: Date.now() })).type, "pong");
    await verifyEditor("original-editor");
    const closed = once(controlSocket, "close");
    if (round === 1) controlSocket.end();
    else {
      const stop = await request(controlSocket, reader, "stop");
      assert.equal(stop.state, "idle", stop.failure?.rawCode);
      assert.equal(stop.stopped.length, 2);
      assert.ok(stop.stopped.every((entry) => entry.stopped && entry.graceful));
    }
    await closed;
    controlSocket = null;
  }

  assert.deepEqual(await exited, [0, null]);
  for (const port of [fixture.serverPort, ready.seed.port, control.controlPort]) {
    const probe = net.createConnection({ host: "127.0.0.1", port });
    try { await assert.rejects(once(probe, "connect"), { code: "ECONNREFUSED" }); }
    finally { probe.destroy(); }
  }
});

async function verifyDurableRepublish(saveHostScene) {
  const root = await temporaryRoot("teamforge-host-durable-republish-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  const commit = async () => {
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    assert.equal(plan.state, "awaiting_publish_confirmation", JSON.stringify(plan.failure));
    return orchestrator.commitHost({ planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH" });
  };
  let fixture;
  let editor;
  let author;
  let fresh;
  let guest;
  try {
    fixture = await hostFixture(root);
    const packages = path.join(fixture.projectRoot, "Packages");
    await writeFile(path.join(packages, "manifest.json"), JSON.stringify({
      dependencies: { "com.eunsung.teamforge": "file:com.eunsung.teamforge" },
    }));
    const packageRoot = path.join(packages, "com.eunsung.teamforge");
    await mkdir(packageRoot, { recursive: true });
    await writeFile(path.join(packageRoot, "package.json"), JSON.stringify({
      name: "com.eunsung.teamforge", version: "0.5.1",
    }));
    // Build the historical on-disk layout explicitly before exercising migration.
    process.env.TEAMFORGE_DURABLE_SESSION_DB = await hostDurableSessionDatabase(
      path.join(fixture.projectRoot, "TeamForgeProjects"));
    const first = await commit();
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    assert.equal(first.previousSessionArchived, undefined);

    editor = await durableEditor(fixture);
    assert.equal(editor.ack.type, "hello_ack", JSON.stringify(editor.ack));
    assert.equal(editor.ack.componentPropertySyncEnabled, true);
    assert.equal(editor.ack.primitiveTemplateSyncEnabled, true);
    assert.equal(editor.ack.durableSessionRecoveryEnabled, true);
    assert.match(editor.ack.authorityEpoch, /^[a-f0-9-]{36}$/u);
    assert.match(editor.ack.durableSessionId, /^[a-f0-9-]{36}$/u);
    const objectId = `GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`;
    const authority = { userId: "host-editor", sceneId: FIXTURE_SCENE_GUID, authorityEpoch: editor.ack.authorityEpoch };
    const seeded = await editor.request("hierarchy_seed", {
      ...authority, baseRevision: 0,
      objects: [{
        objectId, name: "Confirmed", parentObjectId: "", siblingIndex: 0,
        localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
      }],
    });
    assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded));
    author = await durableEditor(fixture, "guest-author");
    assert.equal(author.ack.type, "hello_ack");
    const authorScope = { ...authority, userId: "guest-author" };
    const lock = await author.request("lock_request", { ...authorScope, objectId });
    assert.equal(lock.type, "lock_granted", JSON.stringify(lock));
    const localPosition = { x: 3, y: 2, z: 1 };
    const edit = await author.request("transform_update", {
      ...authorScope, objectId, operationId: "durable-host-edit", baseRevision: seeded.serverRevision,
      localPosition, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    });
    assert.equal(edit.type, "transform_applied", JSON.stringify(edit));
    assert.equal(edit.serverRevision, seeded.serverRevision + 1);
    const appliedOnHost = await editor.snapshot("transform_applied");
    assert.equal(appliedOnHost.serverRevision, edit.serverRevision);
    assert.equal(appliedOnHost.objectId, objectId);
    assert.deepEqual(appliedOnHost.localPosition, localPosition);
    // Stop owns the Coordinator shutdown while the old Editor still holds the lease.
    assert.equal((await orchestrator.stop()).state, "idle");

    // An unchanged Host restarts the confirmed Session instead of archiving it.
    const reused = await commit();
    assert.equal(reused.state, "host_ready", JSON.stringify(reused.failure));
    assert.equal(reused.previousSessionArchived, undefined);
    assert.deepEqual(reused.baseline, first.baseline);

    guest = await durableEditor(fixture, "guest-editor");
    assert.equal(guest.ack.type, "hello_ack", JSON.stringify(guest.ack));
    assert.equal(guest.ack.durableSessionRecoveryEnabled, true);
    assert.equal(guest.ack.durableSessionId, editor.ack.durableSessionId);
    assert.match(guest.ack.authorityEpoch, /^[a-f0-9-]{36}$/u);
    assert.notEqual(guest.ack.authorityEpoch, editor.ack.authorityEpoch);
    const registry = await guest.snapshot("project_registry_snapshot");
    assert.equal(registry.baseline.descriptorHash, first.baseline.descriptorHash);
    assert.equal(registry.baseline.manifestHash, first.baseline.manifestHash);
    const hierarchy = await guest.snapshot("hierarchy_snapshot");
    assert.equal(hierarchy.serverRevision, edit.serverRevision);
    const confirmed = hierarchy.objects.find((object) => object.objectId === objectId);
    assert.equal(confirmed?.name, "Confirmed");
    assert.deepEqual(confirmed.localPosition, localPosition);
    const transforms = await guest.snapshot("transform_snapshot");
    assert.equal(transforms.serverRevision, edit.serverRevision);
    assert.deepEqual(transforms.locks, []);
    assert.equal((await orchestrator.stop()).state, "idle");

    const scenePath = path.join(fixture.projectRoot, "Assets", "Scene.unity");
    const unrelatedSavedAsset = "host baseline saved after collaboration\n";
    const initialScene = await readFile(scenePath, "utf8");
    // The test's opaque Scene fixture models an Editor save, not an actual
    // Unity serialization/import. Only the deliberate save changes its bytes.
    const expectedScene = saveHostScene ? initialScene + "position: [3, 2, 1]\n" : initialScene;
    if (saveHostScene) await writeFile(scenePath, expectedScene);
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), unrelatedSavedAsset);
    // Control: the same retained store, owned by an operator, still blocks the
    // changed Baseline. This refusal is why the Host-owned publish needs a separate store.
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    process.env.TEAMFORGE_DURABLE_SESSION_DB = database;
    const blocked = await commit();
    assert.equal(blocked.state, "needs_action");
    assert.match(JSON.stringify(blocked), /durable_checkpoint_required/u);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    assert.equal((await orchestrator.stop()).state, "idle");

    // No operator DB override: test ordinary Host startup and resume.
    const previousFile = await readFile(database);
    const publishedEngine = new ProjectPeerEngine({ managedRoot: path.join(fixture.projectRoot, "TeamForgeProjects") });
    const beforePublish = await publishedEngine.publishedBaseline(fixture.projectUuid);
    const actualPublish = orchestrator.lifecycle.ensurePublishingSeed.bind(orchestrator.lifecycle);
    let publishReturned = false;
    orchestrator.lifecycle.ensurePublishingSeed = async options => {
      await actualPublish(options);
      publishReturned = true;
      throw new Error("test fixture: startup interrupted just after Publish child confirmed");
    };
    const interrupted = await commit();
    assert.equal(publishReturned, true);
    assert.equal(interrupted.state, "needs_action", JSON.stringify(interrupted));
    assert.equal(interrupted.failure.stage, "start_or_publish_seed");
    assert.deepEqual(await readFile(database), previousFile, "Old store bytes must survive failure");
    const afterPublish = await publishedEngine.publishedBaseline(fixture.projectUuid);
    assert.notEqual(beforePublish.descriptorHash, afterPublish.descriptorHash);
    assert.equal(afterPublish.baselineRevision, beforePublish.baselineRevision + 1);
    const generation = path.join(path.dirname(path.dirname(database)), "generations",
      afterPublish.descriptorHash);
    const displaced = generation + "-test-displaced";
    await fs.rename(generation, displaced);
    const missingHost = new TeamForgeHostOrchestrator({ workspaceRoot });
    try {
      const review = await missingHost.planHost({ launchSettingsPath: fixture.launchPath });
      const refused = await missingHost.commitHost({ planId: review.planId,
        reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH" });
      assert.equal(refused.state, "needs_action");
      assert.equal(refused.failure.stage, "prepare_session_store");
      assert.match(refused.failure.message, /generation directory is unavailable/u);
      assert.deepEqual(await readFile(database), previousFile);
      assert.equal((await publishedEngine.publishedBaseline(fixture.projectUuid)).descriptorHash,
        afterPublish.descriptorHash);
    } finally { await missingHost.stop(); await fs.rename(displaced, generation); }
    const generationDb = path.join(generation, path.basename(database));
    const route = path.join(path.dirname(path.dirname(database)), "generation-routes",
      fixture.projectUuid, afterPublish.descriptorHash);
    const bytesBefore = await readFile(generationDb);
    for (const fault of ["marker", "empty-db"]) {
      const removed = (fault === "marker" ? route : generationDb) + "-test-displaced";
      const target = fault === "marker" ? route : generationDb;
      await fs.rename(target, removed);
      if (fault !== "marker") await writeFile(target, Buffer.alloc(0));
      const guarded = new TeamForgeHostOrchestrator({ workspaceRoot });
      let starts = 0;
      guarded.lifecycle.ensureCoordinator = async () => { starts++; throw new Error("must not open a fallback store"); };
      try {
        const review = await guarded.planHost({launchSettingsPath:fixture.launchPath});
        assert.equal(review.review.reuseExistingBaseline,true);
        const refused = await guarded.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
        assert.equal(refused.state,"needs_action");
        assert.equal(refused.failure.stage,"prepare_session_store",JSON.stringify(refused));
        assert.equal(refused.failure.rawCode,"owner_metadata_mismatch");
        assert.equal(starts,0);
        assert.deepEqual(await readFile(database),previousFile);
        assert.equal((await publishedEngine.publishedBaseline(fixture.projectUuid)).descriptorHash,afterPublish.descriptorHash);
        if (fault === "marker") assert.deepEqual(await readFile(generationDb),bytesBefore);
        else assert.equal((await fs.stat(generationDb)).size,0);
      } finally {
        await guarded.stop();
        if (fault !== "marker") await rm(target);
        await fs.rename(removed,target);
      }
    }
    const racingHost = new TeamForgeHostOrchestrator({ workspaceRoot });
    const separatelyKept = generationDb + "-test-kept";
    const actualEnsure = racingHost.lifecycle.ensureCoordinator.bind(racingHost.lifecycle);
    let movedAfterPreflight = false;
    racingHost.lifecycle.ensureCoordinator = async options => {
      await fs.rename(generationDb, separatelyKept);
      movedAfterPreflight = true;
      return actualEnsure(options);
    };
    try {
      const review = await racingHost.planHost({ launchSettingsPath: fixture.launchPath });
      const refused = await racingHost.commitHost({ planId: review.planId,
        reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH" });
      assert.equal(movedAfterPreflight, true);
      assert.equal(refused.state, "needs_action", JSON.stringify(refused));
      assert.equal(refused.failure.stage, "start_coordinator");
      await assert.rejects(fs.lstat(generationDb), {code:"ENOENT"});
      assert.deepEqual(await readFile(separatelyKept), bytesBefore);
      assert.deepEqual(await readFile(database), previousFile);
      assert.equal((await publishedEngine.publishedBaseline(fixture.projectUuid)).descriptorHash, afterPublish.descriptorHash);
    } finally {
      await racingHost.stop();
      if (movedAfterPreflight) {
        await rm(generationDb, {force:true});
        await fs.rename(separatelyKept, generationDb);
      }
    }
    const replacedHost = new TeamForgeHostOrchestrator({ workspaceRoot });
    const originalGenerationDb = generationDb + "-test-original";
    await fs.rename(generationDb, originalGenerationDb);
    try {
      const { openDurableSessionStore } = await import("../../server/src/durable-session-store.mjs");
      openDurableSessionStore({ filePath:generationDb }).close();
      const replacement = await readFile(generationDb);
      const review = await replacedHost.planHost({ launchSettingsPath: fixture.launchPath });
      const refused = await replacedHost.commitHost({ planId: review.planId,
        reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH" });
      assert.equal(refused.state, "needs_action", JSON.stringify(refused));
      assert.equal(refused.failure.stage, "start_coordinator");
      assert.deepEqual(await readFile(generationDb), replacement);
      assert.deepEqual(await readFile(originalGenerationDb), bytesBefore);
      assert.deepEqual(await readFile(database), previousFile);
      assert.equal((await publishedEngine.publishedBaseline(fixture.projectUuid)).descriptorHash, afterPublish.descriptorHash);
    } finally {
      await replacedHost.stop();
      await rm(generationDb, {force:true});
      await fs.rename(originalGenerationDb, generationDb);
    }
    const resumedHost = new TeamForgeHostOrchestrator({ workspaceRoot });
    try {
      const review = await resumedHost.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      assert.equal(review.review.reuseExistingBaseline, true);
      const recovered = await resumedHost.commitHost({ planId: review.planId,
        reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH" });
      assert.equal(recovered.state, "host_ready", JSON.stringify(recovered.failure));
      assert.equal(recovered.baseline.descriptorHash, afterPublish.descriptorHash);
      assert.equal(recovered.baseline.revision, afterPublish.baselineRevision);
      assert.equal(recovered.previousSessionArchived, undefined);
      const generation = path.join(path.dirname(path.dirname(database)), "generations",
        recovered.baseline.descriptorHash, path.basename(database));
      assert.ok((await readFile(generation)).length > 0);
      assert.deepEqual(await readFile(database), previousFile);
      fresh = await durableEditor(fixture, "rejoined-new-baseline");
      assert.equal(fresh.ack.type, "hello_ack", JSON.stringify(fresh.ack));
      assert.notEqual(fresh.ack.durableSessionId, editor.ack.durableSessionId);
      assert.equal((await fresh.snapshot("project_registry_snapshot")).baseline.descriptorHash,
        afterPublish.descriptorHash);
      const nextHierarchy = await fresh.snapshot("hierarchy_snapshot");
      assert.equal(nextHierarchy.serverRevision, 0);
      assert.equal(nextHierarchy.objects.some(row => row.objectId === objectId), false);
    } finally { fresh?.socket.close(); await resumedHost.stop(); }
  } finally {
    fresh?.socket.close();
    author?.socket.close();
    editor?.socket.close();
    guest?.socket.close();
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await orchestrator.stop().catch(() => {});
    await cleanup(root);
  }
}

for (const saveHostScene of [false, true]) {
  const label = saveHostScene ? "saved Scene" : "unsaved Scene";
  test(`Host resumes the exact approved Session generation after interrupted readiness (${label})`,
    { timeout: 120_000 }, () => verifyDurableRepublish(saveHostScene));
}

async function confirmUnsavedHostMove(editor, localPosition = { x: 7, y: 8, z: 9 }) {
  const seeded = await editor.request("hierarchy_seed", {
    userId: "host-editor", sceneId: FIXTURE_SCENE_GUID, baseRevision: 0, authorityEpoch: editor.ack.authorityEpoch,
    objects: [{
      objectId: `GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`, name: "Unsaved", parentObjectId: "", siblingIndex: 0,
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    }],
  });
  assert.equal(seeded.type, "hierarchy_seed_accepted");
  const target = {
    userId: "host-editor", sceneId: FIXTURE_SCENE_GUID, authorityEpoch: editor.ack.authorityEpoch,
    objectId: `GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`,
  };
  assert.equal((await editor.request("lock_request", target)).type, "lock_granted");
  const edit = await editor.request("transform_update", {
    ...target, operationId: "kept-move", baseRevision: seeded.serverRevision, localPosition,
    localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  });
  assert.equal(edit.type, "transform_applied");
  assert.equal(edit.serverRevision, seeded.serverRevision + 1);
  return edit;
}

test("Host preserves the previous Session when the approved Baseline cannot be rearmed", { timeout: 120_000 }, async t => {
  const root = await temporaryRoot("teamforge-host-previous-chunks-");
  const host = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  let editor, guest;
  try {
    const fixture = await hostFixture(root);
    const plan = () => host.planHost({ launchSettingsPath: fixture.launchPath });
    const commit = review => host.commitHost({
      planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
    });
    const first = await commit(await plan());
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    editor = await durableEditor(fixture);
    const edit = await confirmUnsavedHostMove(editor);
    assert.equal((await host.stop()).state, "idle");
    const storeRoot = path.join(fixture.projectRoot, "TeamForgeProjects", ".teamforge-coordinator");
    const database = path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const routes = path.join(storeRoot,"generation-routes",fixture.projectUuid);
    const originalRoutes = await readdir(routes);
    assert.deepEqual(originalRoutes,[first.baseline.descriptorHash]);
    const before = await readFile(database);
    const archiveRoot = path.join(storeRoot, "archived-sessions");
    const asset = path.join(fixture.projectRoot, "Assets", "Host.txt");
    const original = await readFile(asset);
    const hash = createHash("sha256").update(original).digest("hex");
    await writeFile(asset, "candidate");
    const start = t.mock.method(host.lifecycle, "ensureCoordinator");
    for (const drift of ["missing", "same-size corruption"]) {
      const review = await plan();
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      assert.equal(review.review.reuseExistingBaseline, false);
      const { store } = host.plans.get(review.planId).previousPublication;
      const chunk = store.pathForHash(hash);
      assert.deepEqual(await readFile(chunk), original);
      if (drift === "missing") await rm(chunk);
      else await writeFile(chunk, Buffer.alloc(original.length, 1));
      const result = await commit(review);
      assert.equal(result.state, "needs_action", JSON.stringify(result.failure));
      assert.equal(result.failure.rawCode, "baseline_unavailable", JSON.stringify(result.failure));
      assert.equal(result.failure.stage, "restore_approved_baseline");
      assert.equal(start.mock.callCount(), 0, drift);
      assert.equal(result.failure.previousSessionArchived, undefined, JSON.stringify(result.failure));
      assert.deepEqual(await readFile(database), before);
      await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
      assert.deepEqual(await readdir(routes),originalRoutes);
      await writeFile(chunk, original);
    }
    await writeFile(asset, original);
    const retry = await commit(await plan());
    assert.equal(retry.state, "host_ready", JSON.stringify(retry.failure));
    assert.deepEqual(retry.baseline, first.baseline);
    guest = await durableEditor(fixture, "guest-editor");
    assert.equal(guest.ack.durableSessionId, editor.ack.durableSessionId);
    assert.notEqual(guest.ack.authorityEpoch, editor.ack.authorityEpoch);
    const restored = await guest.snapshot("hierarchy_snapshot");
    assert.equal(restored.serverRevision, edit.serverRevision);
    assert.deepEqual(restored.objects[0]?.localPosition, { x: 7, y: 8, z: 9 });
    assert.equal(restored.objects[0]?.name, "Unsaved");
  } finally {
    editor?.socket.close();
    guest?.socket.close();
    await host.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host keeps the confirmed Session active on disk if saved assets drift after Publish review", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-reviewed-assets-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  let editor, guest;
  try {
    const fixture = await hostFixture(root);
    const plan = () => orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const commit = review => orchestrator.commitHost({
      planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
    });
    const first = await commit(await plan());
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    editor = await durableEditor(fixture);
    const edit = await confirmUnsavedHostMove(editor);
    assert.equal((await orchestrator.stop()).state, "idle");
    const storeRoot = path.join(fixture.projectRoot, "TeamForgeProjects", ".teamforge-coordinator");
    const database = path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const routes = path.join(storeRoot,"generation-routes",fixture.projectUuid);
    const originalRoutes = await readdir(routes);
    assert.deepEqual(originalRoutes,[first.baseline.descriptorHash]);
    const before = await readFile(database);
    const archiveRoot = path.join(storeRoot, "archived-sessions");
    const asset = path.join(fixture.projectRoot, "Assets", "Host.txt");
    const original = await readFile(asset);
    const extra = path.join(fixture.projectRoot, "Assets", "Later.txt");
    for (const change of ["replace", "add", "remove"]) {
      await writeFile(asset, "Reviewed");
      const review = await plan();
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      assert.equal(review.review.reuseExistingBaseline, false);
      if (change === "replace") await writeFile(asset, "Replaced");
      if (change === "add") await writeFile(extra, "New");
      if (change === "remove") await rm(asset);
      const stale = await commit(review);
      assert.equal(stale.state, "needs_action", JSON.stringify(stale.failure));
      assert.equal(stale.failure.kind, "source_changed");
      assert.equal(stale.failure.action, "review_source_and_replan");
      assert.equal(stale.failure.previousSessionArchived, undefined, change);
      assert.deepEqual(await readFile(database), before);
      await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
      assert.deepEqual(await readdir(routes),originalRoutes);
      if (change === "add") await rm(extra);
    }
    await writeFile(asset, original);
    const retry = await commit(await plan());
    assert.equal(retry.state, "host_ready", JSON.stringify(retry.failure));
    assert.deepEqual(retry.baseline, first.baseline);
    guest = await durableEditor(fixture, "guest-editor");
    assert.equal(guest.ack.durableSessionId, editor.ack.durableSessionId);
    assert.notEqual(guest.ack.authorityEpoch, editor.ack.authorityEpoch);
    const restored = await guest.snapshot("hierarchy_snapshot");
    assert.equal(restored.serverRevision, edit.serverRevision);
    assert.deepEqual(restored.objects[0]?.localPosition, { x: 7, y: 8, z: 9 });
    assert.equal(restored.objects[0]?.name, "Unsaved");
  } finally {
    editor?.socket.close();
    guest?.socket.close();
    await orchestrator.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host rejects a changed reviewed Project descriptor without disturbing the prior Session", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-review-archive-");
  const orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  try {
    const fixture = await hostFixture(root);
    const plan = () => orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const commit = review => orchestrator.commitHost({
      planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
    });
    const first = await commit(await plan());
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    assert.equal((await orchestrator.stop()).state, "idle");
    const storeRoot = path.join(fixture.projectRoot, "TeamForgeProjects", ".teamforge-coordinator");
    const database = path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const routes = path.join(storeRoot,"generation-routes",fixture.projectUuid);
    const originalRoutes = await readdir(routes);
    assert.deepEqual(originalRoutes,[first.baseline.descriptorHash]);
    const originalDatabase = await readFile(database);
    const archiveRoot = path.join(storeRoot, "archived-sessions");
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "reviewed changed asset");
    const review = await plan();
    assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
    assert.equal(review.review.reuseExistingBaseline, false);
    const descriptor = path.join(fixture.projectRoot, "ProjectSettings", "TeamForgeProject.json");
    const before = await readFile(descriptor, "utf8");
    // The same parsed JSON but different reviewed bytes: decision must use the exact digest.
    const after = before + " ";
    await writeFile(descriptor, after);

    const stale = await commit(review);
    assert.equal(stale.state, "needs_action", JSON.stringify(stale.failure));
    assert.equal(stale.failure.previousSessionArchived, undefined, JSON.stringify(stale.failure));
    assert.equal(stale.failure.rawCode, "unity_descriptor_changed");
    assert.deepEqual(await readFile(database), originalDatabase);
    await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
      assert.deepEqual(await readdir(routes),originalRoutes);
    assert.equal(await readFile(descriptor, "utf8"), after);

    assert.equal((await orchestrator.stop()).state, "idle");
    const next = await commit(await plan());
    assert.equal(next.state, "host_ready", JSON.stringify(next.failure));
    assert.equal(next.previousSessionArchived, undefined);
    assert.deepEqual(await readFile(database),originalDatabase);
    assert.deepEqual((await readdir(routes)).sort(),[...originalRoutes,next.baseline.descriptorHash].sort());
    assert.equal(next.baseline.revision, first.baseline.revision + 1);
  } finally {
    await orchestrator.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host rejects unusable Coordinator settings without touching the current generation, then accepts a valid alternate route", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-invalid-endpoint-");
  const host = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  try {
    const fixture = await hostFixture(root);
    const settings = JSON.parse(await readFile(fixture.launchPath, "utf8"));
    const publish = async overrides => {
      await writeFile(fixture.launchPath, JSON.stringify({ ...settings, ...overrides }));
      const review = await host.planHost({ launchSettingsPath: fixture.launchPath });
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      assert.equal(review.review.reuseExistingBaseline, false);
      return host.commitHost({
        planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
      });
    };
    const first = await publish({});
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    assert.equal((await host.stop()).state, "idle");
    const storeRoot=path.join(fixture.projectRoot,"TeamForgeProjects",".teamforge-coordinator");
    const database=path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const routes=path.join(storeRoot,"generation-routes",fixture.projectUuid);
    const archive=path.join(storeRoot,"archived-sessions");
    const before = await readFile(database);
    const published=()=>new ProjectPeerEngine({managedRoot:path.dirname(storeRoot)}).publishedBaseline(fixture.projectUuid);
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "candidate");
    for (const overrides of [{ serverAddress: "http://127.0.0.1:0" }, { realtimePath: "/health/" }]) {
      const result = await publish(overrides);
      assert.equal(result.state, "needs_action");
      assert.equal(result.failure.previousSessionArchived, undefined, JSON.stringify(result.failure));
      assert.equal(result.failure.rawCode, "invalid_launch_settings");
      assert.equal(result.failure.kind, "launch_settings_invalid");
      assert.equal(result.failure.stage, "prepare_host_endpoint");
      assert.equal(result.failure.action, "regenerate_launch_settings");
      assert.deepEqual(await readFile(database), before);
      await assert.rejects(readdir(archive), { code: "ENOENT" });
      assert.equal(host.lifecycle.records.size, 0);
      assert.deepEqual(await readdir(routes),[first.baseline.descriptorHash]);
      assert.equal((await published()).descriptorHash,first.baseline.descriptorHash);
    }
    const retry = await publish({ realtimePath: "health/realtime" });
    assert.equal(retry.state, "host_ready", JSON.stringify(retry.failure));
    assert.equal(retry.previousSessionArchived, undefined);
    assert.equal(retry.baseline.revision, first.baseline.revision + 1);
    assert.equal((await published()).descriptorHash,retry.baseline.descriptorHash);
    assert.deepEqual((await readdir(routes)).sort(),[first.baseline.descriptorHash,retry.baseline.descriptorHash].sort());
    assert.deepEqual(await readFile(database),before);
    await assert.rejects(readdir(archive),{code:"ENOENT"});
  } finally {
    await host.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host keeps the prior Session when the Coordinator endpoint is occupied at republish", { timeout: 120_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-session-port-");
  const host = new TeamForgeHostOrchestrator({ workspaceRoot });
  const other = new TeamForgeHostOrchestrator({ workspaceRoot });
  const foreign = createHttpServer((_request, response) => response.end("fixture"));
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  let editor, guest;
  try {
    const fixture = await hostFixture(root);
    const plan = runner => runner.planHost({ launchSettingsPath: fixture.launchPath });
    const commit = (runner, review) => runner.commitHost({
      planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
    });
    const first = await commit(host, await plan(host));
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    editor = await durableEditor(fixture);
    const edit = await confirmUnsavedHostMove(editor);
    const storeRoot = path.join(fixture.projectRoot,"TeamForgeProjects",".teamforge-coordinator");
    const database = path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const archiveRoot = path.join(storeRoot,"archived-sessions");
    const asset = path.join(fixture.projectRoot, "Assets", "Host.txt");
    const original = await readFile(asset);
    await writeFile(asset, "candidate");
    const refuse = async review => {
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      assert.equal(review.review.reuseExistingBaseline, false);
      const failed = await commit(other, review);
      assert.equal(failed.state, "needs_action", JSON.stringify(failed.failure));
      assert.equal(failed.failure.previousSessionArchived, undefined, JSON.stringify(failed.failure));
      assert.equal(failed.failure.kind, "port_conflict");
      assert.equal(failed.failure.rawCode, "lifecycle_identity_mismatch");
      assert.equal(failed.failure.stage, "start_coordinator");
      assert.match(failed.failure.message, /previous Session was left in place/u);
      assert.equal(failed.failure.action, "inspect_port_owner");
      assert.equal(other.lifecycle.records.size, 0);
      assert.equal((await other.stop()).state, "idle");
      await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
    };

    // Even a compatible running Coordinator does not authorize moving its live store.
    await refuse(await plan(other));
    assert.equal((await editor.request("ping", { clientTimestampUnixMs: Date.now() })).type, "pong");
    assert.equal((await host.health()).state, "host_ready");
    assert.equal((await host.stop()).state, "idle");
    const before = await readFile(database);

    // The final source scan can be long. A listener acquired during it must
    // still prevent replacing the old Session, even after the endpoint was checked.
    const reviewed = await plan(other);
    const publication = other.plans.get(reviewed.planId).publication;
    const recheck = publication.assertSourceUnchanged;
    publication.assertSourceUnchanged = async () => {
      await recheck();
      await new Promise((resolve, reject) => {
        foreign.once("error", reject);
        foreign.listen(fixture.serverPort, "127.0.0.1", resolve);
      });
    };
    await refuse(reviewed);
    assert.deepEqual(await readFile(database), before);
    const response = await fetch(`http://127.0.0.1:${fixture.serverPort}/health`);
    assert.equal(await response.text(), "fixture");
    // With an operator-selected store, use the original lifecycle checks and
    // leave both the default and operator paths alone.
    const operator = path.join(root, "operator.sqlite");
    process.env.TEAMFORGE_DURABLE_SESSION_DB = operator;
    const explicit = await commit(other, await plan(other));
    assert.equal(explicit.failure.rawCode, "port_conflict");
    assert.equal(explicit.failure.previousSessionArchived, undefined);
    await assert.rejects(readFile(operator), { code: "ENOENT" });
    assert.deepEqual(await readFile(database), before);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    await new Promise(resolve => foreign.close(resolve));

    await writeFile(asset, original);
    const resumed = await commit(other, await plan(other));
    assert.equal(resumed.state, "host_ready", JSON.stringify(resumed.failure));
    assert.deepEqual(resumed.baseline, first.baseline);
    guest = await durableEditor(fixture, "guest-editor");
    assert.equal(guest.ack.durableSessionId, editor.ack.durableSessionId);
    assert.notEqual(guest.ack.authorityEpoch, editor.ack.authorityEpoch);
    const restored = await guest.snapshot("hierarchy_snapshot");
    assert.equal(restored.serverRevision, edit.serverRevision);
    assert.equal(restored.objects[0]?.name, "Unsaved");
    assert.deepEqual(restored.objects[0]?.localPosition, { x: 7, y: 8, z: 9 });
  } finally {
    editor?.socket.close();
    guest?.socket.close();
    if (foreign.listening) await new Promise(resolve => foreign.close(resolve));
    await other.stop().catch(() => {});
    await host.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("new generation ignores a legacy Session directory that appeared or was replaced during the final source scan", async () => {
  const root = await temporaryRoot("teamforge-host-session-appears-");
  const host = new TeamForgeHostOrchestrator({ workspaceRoot });
  const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  try {
    const fixture = await hostFixture(root);
    const plan = () => host.planHost({ launchSettingsPath: fixture.launchPath });
    const commit = review => host.commitHost({
      planId: review.planId, reviewFingerprint: review.reviewFingerprint, confirmation: "PUBLISH",
    });
    const first = await commit(await plan());
    assert.equal(first.state, "host_ready", JSON.stringify(first.failure));
    assert.equal((await host.stop()).state, "idle");
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const sessions = path.dirname(database);
    const archiveRoot = path.join(path.dirname(sessions), "archived-sessions");
    const originalDb=path.join(path.dirname(sessions),"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const originalBytes=await readFile(originalDb);
    for (const mode of ["appeared", "replaced"]) {
      await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), mode);
      const prior = path.join(root, mode);
      if (mode === "replaced") {
        await mkdir(sessions);
        await writeFile(database, "prior unrelated data");
      }
      const review = await plan();
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      const publication = host.plans.get(review.planId).publication;
      const recheck = publication.assertSourceUnchanged;
      let calls=0, inode;
      publication.assertSourceUnchanged = async () => {
        calls++;
        await recheck();
        if (mode === "replaced") await fs.rename(sessions, prior);
        await mkdir(sessions);
        await writeFile(database, mode);
        inode=(await fs.stat(database,{bigint:true})).ino;
      };
      const result = await commit(review);
      assert.equal(result.state, "host_ready",JSON.stringify(result.failure));
      assert.equal(result.previousSessionArchived, undefined);
      assert.equal(result.baseline.revision, mode === "appeared" ? 2 : 3);
      if (mode === "replaced") assert.equal(await readFile(path.join(prior,path.basename(database)),"utf8"),"prior unrelated data");
      assert.equal(calls,1);
      assert.equal((await fs.stat(database,{bigint:true})).ino,inode);
      assert.equal(await readFile(database, "utf8"), mode);
      assert.deepEqual(await readFile(originalDb),originalBytes);
      await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
      await host.stop();
      await rm(sessions,{recursive:true});
    }
  } finally {
    await host.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host retains and reopens the prior generation after successor startup fails", {timeout:120000}, async () => {
  const root=await temporaryRoot("teamforge-june-host-start-");
  const orchestrator=new TeamForgeHostOrchestrator({workspaceRoot});
  let editor;
  try {
    const f=await hostFixture(root);
    const start=async()=>{
      const p=await orchestrator.planHost({launchSettingsPath:f.launchPath});
      assert.equal(p.state,"awaiting_publish_confirmation",JSON.stringify(p.failure));
      return orchestrator.commitHost({planId:p.planId,reviewFingerprint:p.reviewFingerprint,confirmation:"PUBLISH"});
    };
    const first=await start(); assert.equal(first.state,"host_ready");
    editor=await durableEditor(f);
    const seed=await editor.request("hierarchy_seed",{
      userId:"host-editor",sceneId:FIXTURE_SCENE_GUID,baseRevision:0,authorityEpoch:editor.ack.authorityEpoch,
      objects:[{objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`,name:"Confirmed",
        parentObjectId:"",siblingIndex:0,localPosition:{x:0,y:0,z:0},localRotation:{x:0,y:0,z:0,w:1},
        localScale:{x:1,y:1,z:1}}]
    });
    assert.equal(seed.type,"hierarchy_seed_accepted");
    editor.socket.close();
    assert.equal((await orchestrator.stop()).state,"idle");
    const asset=path.join(f.projectRoot,"Assets","Host.txt");
    const original=await readFile(asset);
    const managed=path.join(f.projectRoot,"TeamForgeProjects");
    const db=path.join(managed,".teamforge-coordinator","generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const published=()=>new ProjectPeerEngine({managedRoot:managed}).publishedBaseline(f.projectUuid);
    const before=await readFile(db);
    await writeFile(asset,"candidate not yet published\n");
    const originalEnsure=orchestrator.lifecycle.ensureCoordinator;
    let calls=0;
    orchestrator.lifecycle.ensureCoordinator=async()=>{ calls++; throw new Error("isolated startup failure"); };
    let failed;
    try{ failed=await start(); }finally{ orchestrator.lifecycle.ensureCoordinator=originalEnsure; }
    assert.equal(calls,1);
    assert.equal(failed.state,"needs_action");
    assert.match(JSON.stringify(failed), /start_coordinator/);
    assert.equal(failed.failure.previousSessionArchived,undefined);
    assert(!JSON.stringify(failed.failure).includes(db));
    assert.deepEqual(await readFile(db),before);
    assert.equal((await published()).descriptorHash,first.baseline.descriptorHash);
    assert.equal((await orchestrator.stop()).state,"idle");
    await writeFile(asset,original);
    const retry=await start();
    assert.equal(retry.state,"host_ready",JSON.stringify(retry.failure));
    assert.equal(retry.baseline.revision,first.baseline.revision);
    assert.equal(retry.previousSessionArchived,undefined);
    const guest=await durableEditor(f,"restart-after-unpublished-generation");
    try{
      assert.equal(guest.ack.durableSessionId,editor.ack.durableSessionId);
      assert.notEqual(guest.ack.authorityEpoch,editor.ack.authorityEpoch);
      const snapshot=await guest.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision,seed.serverRevision);
      assert.equal(snapshot.objects[0]?.name,"Confirmed");
    }finally{guest.socket.close();}
  }finally{editor?.socket.close();await orchestrator.stop().catch(()=>{});await cleanup(root);}
});

test("private M5 successor leaves two confirmed durable Sessions on the approved baseline",
  { skip: process.platform !== "linux", timeout: 120_000 }, async t => {
    const root = await temporaryRoot("teamforge-m5-two-durable-");
    const host = new TeamForgeHostOrchestrator({ workspaceRoot });
    const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    t.after(async () => {
      try { await host.stop(); }
      finally {
        if (previousDatabase !== undefined) process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
        await cleanup(root);
      }
    });
    const fixture = await hostFixture(root);
    const second = { ...fixture, sessionId: "second-durable-session" };
    const launchSettingsPath = fixture.launchPath;
    const commit = async () => {
      const plan = await host.planHost({ launchSettingsPath });
      assert.equal(plan.state, "awaiting_publish_confirmation", JSON.stringify(plan.failure));
      const result = await host.commitHost({
        planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
      });
      assert.equal(result.state, "host_ready", JSON.stringify(result.failure));
      return result;
    };
    const first = await commit();
    const sessions = [fixture, second];
    const edits = [];
    for (const [index, session] of sessions.entries()) {
      const editor = await durableEditor(session);
      t.after(() => editor.socket.close());
      assert.equal(editor.ack.durableSessionRecoveryEnabled, true, JSON.stringify(editor.ack));
      const position = index === 0 ? { x: 7, y: 8, z: 9 } : { x: -4, y: 5, z: 6 };
      edits.push({ edit: await confirmUnsavedHostMove(editor, position), ack: editor.ack });
    }
    assert.notEqual(edits[0].ack.durableSessionId, edits[1].ack.durableSessionId);
    const source = path.join(fixture.projectRoot, "Assets/Host.txt");
    const previous = await readFile(source);
    await writeFile(source, "unpublished next revision\n");
    const directory = path.join(root, "private-m5");
    await mkdir(directory, { mode: 0o700 });
    const input = {
      launchSettingsPath, launchSettingsDigest: createHash("sha256").update(await readFile(launchSettingsPath)).digest("hex"),
      projectUuid: fixture.projectUuid, revision: first.baseline.revision, manifestHash: first.baseline.manifestHash,
      descriptorHash: first.baseline.descriptorHash,
    };
    const { preparePrivateHostCheckpoint, recoverPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
    const candidate = await preparePrivateHostCheckpoint(input, { directory, maxChunkBytes: 262_144 });
    assert.equal(candidate.shared, false);
    assert.equal(candidate.revision, input.revision + 1);
    assert.deepEqual(await recoverPrivateHostCheckpoint(input, { directory }), { ...candidate, state: "recovered_locally" });
    const blocked = await host.planHost({ launchSettingsPath });
    assert.equal(blocked.failure?.rawCode, "host_stop_required", JSON.stringify(blocked));
    for (const session of sessions) {
      const guest = await durableEditor(session, "late-guest");
      t.after(() => guest.socket.close());
      assert.equal((await guest.snapshot("project_registry_snapshot")).baseline.descriptorHash, input.descriptorHash);
    }
    await writeFile(source, previous);
    assert.equal((await host.stop()).state, "idle");
    const { DatabaseSync } = await import("node:sqlite");
    const storeRoot = path.join(fixture.projectRoot,"TeamForgeProjects",".teamforge-coordinator");
    const database = path.join(storeRoot,"generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const db = new DatabaseSync(database, { readOnly: true });
    try {
      for (const [index, session] of sessions.entries()) {
        const { edit, ack } = edits[index];
        const stored = db.prepare("SELECT checkpoint_json FROM session_checkpoints WHERE project_id = ? AND session_id = ?")
          .get(session.projectId, session.sessionId);
        const checkpoint = JSON.parse(stored.checkpoint_json);
        assert.equal(checkpoint.project.descriptorHash, input.descriptorHash);
        assert.equal(checkpoint.lineageId, ack.durableSessionId);
        const receipt = db.prepare("SELECT result_json FROM operation_results WHERE project_id = ? AND session_id = ? AND epoch = ? AND operation_id = ?")
          .get(session.projectId, session.sessionId, ack.authorityEpoch, "kept-move");
        const result = JSON.parse(receipt.result_json);
        assert.equal(result.serverRevision, edit.serverRevision);
        assert.deepEqual(result.localPosition, edit.localPosition);
      }
    } finally { db.close(); }
    const restarted = await commit();
    assert.deepEqual(restarted.baseline, first.baseline);
    for (const [index, session] of sessions.entries()) {
      const { edit, ack } = edits[index];
      const restored = await durableEditor(session, "restored-guest");
      t.after(() => restored.socket.close());
      assert.equal(restored.ack.durableSessionId, ack.durableSessionId);
      assert.notEqual(restored.ack.authorityEpoch, ack.authorityEpoch);
      const staleLock = await restored.request("lock_request", {
        userId: "restored-guest", sceneId: FIXTURE_SCENE_GUID, objectId: edit.objectId, authorityEpoch: ack.authorityEpoch,
      });
      assert.equal(staleLock.type, "error");
      assert.equal(staleLock.code, "authority_epoch_mismatch");
      const snapshot = await restored.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision, edit.serverRevision);
      assert.deepEqual(snapshot.objects.find(row => row.objectId === edit.objectId).localPosition, edit.localPosition);
    }
  });

test("Host recovers a saved sibling independently of a republished Project in the legacy store",
  {timeout:60_000},async t=>{
    const root=await temporaryRoot("teamforge-m5-legacy-siblings-");
    const managed=path.join(root,"Managed");
    const prior=process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const hosts=[];
    t.after(async()=>{
      for(const host of hosts) await host.stop().catch(()=>{});
      if(prior===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=prior;
      await cleanup(root);
    });
    async function source(name){
      const f=await hostFixture(path.join(root,name));
      const launch=JSON.parse(await readFile(f.launchPath,"utf8"));
      const relative=path.relative(root,f.projectRoot).split(path.sep).join("/");
      await fs.unlink(f.launchPath);
      f.launchPath=path.join(root,name+"-launch.json");
      f.projectId="legacy-"+name;
      await writeFile(f.launchPath,JSON.stringify({...launch,
        projectId:f.projectId,sourceProjectRelativePath:relative,
        projectDescriptorRelativePath:relative+"/ProjectSettings/TeamForgeProject.json",
        managedProjectsRelativePath:"Managed",
      }));
      return f;
    }
    const sibling=await source("sibling");
    const publisher=await source("publisher");
    const database=await hostDurableSessionDatabase(managed);
    process.env.TEAMFORGE_DURABLE_SESSION_DB=database;
    async function start(f){
      const host=new TeamForgeHostOrchestrator({workspaceRoot});
      hosts.push(host);
      const review=await host.planHost({launchSettingsPath:f.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      const result=await host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
      return {host,result};
    }
    const persisted={};
    for(const [index,f] of [sibling,publisher].entries()){
      const {host,result}=await start(f);
      assert.equal(result.state,"host_ready",JSON.stringify(result.failure));
      const editor=await durableEditor(f);
      try {
        const position={x:index+7,y:index+8,z:index+9};
        const edit=await confirmUnsavedHostMove(editor,position);
        persisted[f.projectId]={descriptor:result.baseline.descriptorHash,position,revision:edit.serverRevision,id:editor.ack.durableSessionId,epoch:editor.ack.authorityEpoch};
      } finally { editor.socket.close(); await host.stop(); }
    }
    const before=await readFile(database);
    const { DatabaseSync } = await import("node:sqlite");
    const readPublisher = () => {
      const db = new DatabaseSync(database,{readOnly:true});
      try {
        return {
          checkpoint: db.prepare("SELECT revision,epoch,checksum,checkpoint_json FROM session_checkpoints WHERE project_id = ?").get(publisher.projectId),
          receipts: db.prepare("SELECT revision,epoch,operation_id,result_json FROM operation_results WHERE project_id = ? ORDER BY revision,operation_id").all(publisher.projectId)
        };
      } finally { db.close(); }
    };
    const oldPublisher = readPublisher();
    assert.ok(oldPublisher.checkpoint && oldPublisher.receipts.length > 0);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    await writeFile(path.join(publisher.projectRoot,"Assets","Host.txt"),"new signed version\n");
    const republished=await start(publisher);
    assert.equal(republished.result.state,"host_ready",JSON.stringify(republished.result.failure));
    assert.equal(republished.result.baseline.revision,2);
    assert.equal(republished.result.previousSessionArchived,undefined);
    assert.deepEqual(await readFile(database),before);
    // Identical pathname is not ownership. The operator-selected path must
    // retain its existing strict startup and leave the previous rows untouched.
    process.env.TEAMFORGE_DURABLE_SESSION_DB=database;
    const explicit=await start(sibling);
    assert.equal(explicit.result.state,"needs_action",JSON.stringify(explicit.result.failure));
    assert.equal(explicit.result.failure.rawCode,"lifecycle_child_exited");
    assert.deepEqual(await readFile(database),before);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const resumed=await start(sibling);
    assert.equal(resumed.result.state,"host_ready",JSON.stringify(resumed.result.failure));
    for(const presenceOnly of [false,true]){
      const mistaken=await durableEditor({...publisher,serverPort:sibling.serverPort,sessionId:"different-scope"},"misrouted-editor",presenceOnly);
      try {
        assert.equal(mistaken.ack.type,"error",JSON.stringify(mistaken.ack));
        assert.equal(mistaken.ack.code,"project_not_hosted");
      } finally { mistaken.socket.close(); }
    }
    const unrelated=await durableEditor({...sibling,projectId:"unaffected-legacy-project"},"legacy-presence",true);
    try { assert.equal(unrelated.ack.type,"hello_ack",JSON.stringify(unrelated.ack)); }
    finally { unrelated.socket.close(); }
    const guest=await durableEditor(sibling,"restored-sibling");
    try {
      const concurrentPublisher = await durableEditor(publisher,"live-successor");
      try {
        assert.equal((await concurrentPublisher.snapshot("project_registry_snapshot")).baseline.descriptorHash,
          republished.result.baseline.descriptorHash);
      } finally { concurrentPublisher.socket.close(); }
      const expected=persisted[sibling.projectId];
      assert.equal(guest.ack.durableSessionId,expected.id);
      assert.notEqual(guest.ack.authorityEpoch,expected.epoch);
      const snapshot=await guest.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision,expected.revision);
      assert.deepEqual(snapshot.objects[0]?.localPosition,expected.position);
    } finally {
      guest.socket.close();
      await resumed.host.stop();
      await republished.host.stop();
    }
    assert.deepEqual(readPublisher(),oldPublisher);
    const descriptorHash = republished.result.baseline.descriptorHash;
    const generation = path.join(managed,".teamforge-coordinator","generations",descriptorHash);
    const unavailable = generation + "-test-unavailable";
    await fs.rename(generation, unavailable);
    try {
      const blockedPublisher = await start(publisher);
      assert.equal(blockedPublisher.result.state,"needs_action",JSON.stringify(blockedPublisher.result));
      assert.equal(blockedPublisher.result.failure.stage,"prepare_session_store");
      await assert.rejects(fs.lstat(generation),{code:"ENOENT"});
      const stillAvailable = await start(sibling);
      assert.equal(stillAvailable.result.state,"host_ready",JSON.stringify(stillAvailable.result.failure));
      try {
        const reader = await durableEditor(sibling,"independent-of-missing-successor");
        try {
          const expected = persisted[sibling.projectId];
          assert.equal(reader.ack.durableSessionId,expected.id);
          const snapshot = await reader.snapshot("hierarchy_snapshot");
          assert.equal(snapshot.serverRevision,expected.revision);
          assert.deepEqual(snapshot.objects[0]?.localPosition,expected.position);
        } finally { reader.socket.close(); }
        const mistake = await durableEditor({...publisher,serverPort:sibling.serverPort},"missing-successor-on-wrong-host");
        try { assert.equal(mistake.ack.code,"project_not_hosted"); } finally { mistake.socket.close(); }
      } finally { await stillAvailable.host.stop(); }
      assert.deepEqual(readPublisher(),oldPublisher);
      await assert.rejects(fs.lstat(generation),{code:"ENOENT"});
    } finally { await fs.rename(unavailable,generation); }
    const correct=await start(publisher);
    assert.equal(correct.result.state,"host_ready",JSON.stringify(correct.result.failure));
    const current=await durableEditor(publisher,"routed-publisher");
    try{
      assert.equal((await current.snapshot("project_registry_snapshot")).baseline.descriptorHash,
        republished.result.baseline.descriptorHash);
    } finally { current.socket.close(); await correct.host.stop(); }
    assert.deepEqual(readPublisher(),oldPublisher);
  });

test("first publication preserves a different active project in the legacy store",
  {timeout:60_000},async t=>{
    const root=await temporaryRoot("teamforge-m5-legacy-siblings-");
    const managed=path.join(root,"Managed");
    const prior=process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const hosts=[];
    t.after(async()=>{
      for(const host of hosts) await host.stop().catch(()=>{});
      if(prior===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=prior;
      await cleanup(root);
    });
    async function source(name){
      const f=await hostFixture(path.join(root,name));
      const launch=JSON.parse(await readFile(f.launchPath,"utf8"));
      const relative=path.relative(root,f.projectRoot).split(path.sep).join("/");
      await fs.unlink(f.launchPath);
      f.launchPath=path.join(root,name+"-launch.json");
      f.projectId="legacy-"+name;
      await writeFile(f.launchPath,JSON.stringify({...launch,
        projectId:f.projectId,sourceProjectRelativePath:relative,
        projectDescriptorRelativePath:relative+"/ProjectSettings/TeamForgeProject.json",
        managedProjectsRelativePath:"Managed",
      }));
      return f;
    }
    const sibling=await source("sibling");
    const publisher=await source("publisher");
    const database=await hostDurableSessionDatabase(managed);
    process.env.TEAMFORGE_DURABLE_SESSION_DB=database;
    async function start(f){
      const host=new TeamForgeHostOrchestrator({workspaceRoot});
      hosts.push(host);
      const review=await host.planHost({launchSettingsPath:f.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      const result=await host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
      return {host,result};
    }
    const persisted={};
    for(const [index,f] of [sibling].entries()){
      const {host,result}=await start(f);
      assert.equal(result.state,"host_ready",JSON.stringify(result.failure));
      const editor=await durableEditor(f);
      try {
        const position={x:index+7,y:index+8,z:index+9};
        const edit=await confirmUnsavedHostMove(editor,position);
        persisted[f.projectId]={descriptor:result.baseline.descriptorHash,position,revision:edit.serverRevision,id:editor.ack.durableSessionId,epoch:editor.ack.authorityEpoch};
      } finally { editor.socket.close(); await host.stop(); }
    }
    const before=await readFile(database);
    const legacyIdentity=await fs.stat(database,{bigint:true});
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const published=await start(publisher);
    assert.equal(published.result.state,"host_ready",JSON.stringify(published.result.failure));
    assert.equal(published.result.baseline.revision,1);
    assert.equal(published.result.previousSessionArchived,undefined);
    await published.host.stop();
    assert.deepEqual(await readFile(database),before);
    const restarted=await start(publisher);
    assert.equal(restarted.result.state,"host_ready",JSON.stringify(restarted.result.failure));
    assert.equal(restarted.result.baseline.revision,1);
    await restarted.host.stop();
    assert.deepEqual(await readFile(database),before);
    const after=await fs.stat(database,{bigint:true});
    assert.deepEqual([after.dev,after.ino],[legacyIdentity.dev,legacyIdentity.ino]);
    const resumed=await start(sibling);
    assert.equal(resumed.result.state,"host_ready",JSON.stringify(resumed.result.failure));
    const guest=await durableEditor(sibling,"restored-sibling");
    try {
      const expected=persisted[sibling.projectId];
      assert.equal(guest.ack.durableSessionId,expected.id);
      assert.notEqual(guest.ack.authorityEpoch,expected.epoch);
      const snapshot=await guest.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision,expected.revision);
      assert.deepEqual(snapshot.objects[0]?.localPosition,expected.position);
    } finally { guest.socket.close(); await resumed.host.stop(); }
  });

test("first publication stays isolated when a legacy owner starts after path selection",
  {timeout:60_000},async t=>{
    const root=await temporaryRoot("teamforge-m5-legacy-siblings-");
    const managed=path.join(root,"Managed");
    const prior=process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const hosts=[];
    t.after(async()=>{
      for(const host of hosts) await host.stop().catch(()=>{});
      if(prior===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=prior;
      await cleanup(root);
    });
    async function source(name){
      const f=await hostFixture(path.join(root,name));
      const launch=JSON.parse(await readFile(f.launchPath,"utf8"));
      const relative=path.relative(root,f.projectRoot).split(path.sep).join("/");
      await fs.unlink(f.launchPath);
      f.launchPath=path.join(root,name+"-launch.json");
      f.projectId="legacy-"+name;
      await writeFile(f.launchPath,JSON.stringify({...launch,
        projectId:f.projectId,sourceProjectRelativePath:relative,
        projectDescriptorRelativePath:relative+"/ProjectSettings/TeamForgeProject.json",
        managedProjectsRelativePath:"Managed",
      }));
      return f;
    }
    const sibling=await source("sibling");
    const publisher=await source("publisher");
    const database=await hostDurableSessionDatabase(managed);
    async function start(f, lifecycleManager){
      const host=new TeamForgeHostOrchestrator({workspaceRoot,lifecycleManager});
      hosts.push(host);
      const review=await host.planHost({launchSettingsPath:f.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      const result=await host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
      assert.equal(result.state,"host_ready",JSON.stringify(result.failure));
      return {host,result};
    }
    let owner, editor, initial, identity, selected;
    t.after(()=>editor?.socket.close());
    const lifecycle=new TeamForgeProcessLifecycleManager({workspaceRoot});
    const ensure=lifecycle.ensureCoordinator.bind(lifecycle);
    lifecycle.ensureCoordinator=async options=>{
      selected=options.environment.TEAMFORGE_DURABLE_SESSION_DB;
      await assert.rejects(fs.stat(database),{code:"ENOENT"});
      process.env.TEAMFORGE_DURABLE_SESSION_DB=database;
      try { owner=await start(sibling); } finally { delete process.env.TEAMFORGE_DURABLE_SESSION_DB; }
      editor=await durableEditor(sibling);
      initial=await confirmUnsavedHostMove(editor,{x:7,y:8,z:9});
      identity=await fs.stat(database,{bigint:true});
      return ensure(options);
    };
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const fresh=await start(publisher,lifecycle);
    assert.notEqual(selected,database);
    assert.equal(fresh.result.baseline.revision,1);
    const finalPosition={x:19,y:23,z:29};
    const edited=await editor.request("transform_update",{
      userId:"host-editor",sceneId:FIXTURE_SCENE_GUID,authorityEpoch:editor.ack.authorityEpoch,
      objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`,operationId:"move-after-other-publish",
      baseRevision:initial.serverRevision,localPosition:finalPosition,
      localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},
    });
    assert.equal(edited.type,"transform_applied",JSON.stringify(edited));
    assert.ok(edited.serverRevision>initial.serverRevision);
    const after=await fs.stat(database,{bigint:true});
    assert.deepEqual([after.dev,after.ino],[identity.dev,identity.ino]);
    await fresh.host.stop();
    const reopened=await start(publisher);
    assert.equal(reopened.result.baseline.revision,1);
    await reopened.host.stop();
    const lineage=editor.ack.durableSessionId;
    editor.socket.close();
    await owner.host.stop();
    const recovered=await start(sibling);
    const guest=await durableEditor(sibling,"legacy-after-race");
    try {
      assert.equal(guest.ack.durableSessionId,lineage);
      const snapshot=await guest.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision,edited.serverRevision);
      assert.deepEqual(snapshot.objects[0]?.localPosition,finalPosition);
    } finally { guest.socket.close(); await recovered.host.stop(); }
  });

test("owned generation refuses a healthy legacy listener without changing its state",
  {timeout:60_000},async t=>{
    const root=await temporaryRoot("teamforge-m5-compatible-listener-");
    const fixture=await hostFixture(root);
    const managed=path.join(fixture.projectRoot,"TeamForgeProjects");
    const database=await hostDurableSessionDatabase(managed);
    const owner=new TeamForgeHostOrchestrator({workspaceRoot});
    const newcomer=new TeamForgeHostOrchestrator({workspaceRoot});
    const explicitReuse=new TeamForgeProcessLifecycleManager({workspaceRoot});
    const previous=process.env.TEAMFORGE_DURABLE_SESSION_DB;
    let editor;
    t.after(async()=>{
      editor?.socket.close();
      await newcomer.stop();
      await owner.stop();
      if(previous===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=previous;
      await cleanup(root);
    });
    async function start(host){
      const review=await host.planHost({launchSettingsPath:fixture.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      return host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
    }
    process.env.TEAMFORGE_DURABLE_SESSION_DB=database;
    const live=await start(owner);
    assert.equal(live.state,"host_ready",JSON.stringify(live.failure));
    editor=await durableEditor(fixture);
    const edit=await confirmUnsavedHostMove(editor);
    const original=(await new ProjectPeerEngine({managedRoot:managed}).publishedBaseline(fixture.projectUuid));
    const legacyIdentity=await fs.stat(database,{bigint:true});
    const ordinary=await explicitReuse.ensureCoordinator({port:fixture.serverPort,environment:{TEAMFORGE_DURABLE_SESSION_DB:database}});
    assert.equal(ordinary.owned,false);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    await writeFile(path.join(fixture.projectRoot,"Assets","Host.txt"),"candidate signed revision");
    const attempted=await start(newcomer);
    assert.equal(attempted.state,"needs_action",JSON.stringify(attempted));
    assert.equal(attempted.failure.kind,"port_conflict",JSON.stringify(attempted.failure));
    assert.equal(attempted.failure.action,"inspect_port_owner");
    assert.equal(attempted.failure.stage,"start_coordinator");
    assert.equal(attempted.failure.previousSessionArchived,undefined);
    assert.equal(newcomer.lifecycle.records.size,0);
    await assert.rejects(owner.lifecycle.ensureCoordinator({
      port:fixture.serverPort,requireOwnedStore:true,
      environment:{TEAMFORGE_DURABLE_SESSION_DB:path.join(root,"different.sqlite")},
    }),error=>error.code==="lifecycle_identity_mismatch");
    const after=await fs.stat(database,{bigint:true});
    assert.deepEqual([after.dev,after.ino],[legacyIdentity.dev,legacyIdentity.ino]);
    assert.deepEqual(await new ProjectPeerEngine({managedRoot:managed}).publishedBaseline(fixture.projectUuid),original);
    assert.equal((await editor.request("ping",{clientTimestampUnixMs:Date.now()})).type,"pong");
    const observer=await durableEditor(fixture,"owner-after-refusal");
    try {
      const snapshot=await observer.snapshot("hierarchy_snapshot");
      assert.equal(snapshot.serverRevision,edit.serverRevision);
      assert.deepEqual(snapshot.objects[0]?.localPosition,{x:7,y:8,z:9});
      assert.equal(observer.ack.durableSessionId,editor.ack.durableSessionId);
    } finally { observer.socket.close(); }
    assert.equal((await owner.health()).state,"host_ready");
  });

test("an Editor Host refuses the Session it replaced, and continues the last one, also when files were saved since",
  { timeout: 45_000 }, async t => {
    const root = await temporaryRoot("teamforge-host-session-");
    const previous = process.env.TEAMFORGE_DURABLE_SESSION_DB;
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const host = new TeamForgeHostOrchestrator({workspaceRoot});
    const editors=[];
    t.after(async()=>{
      for(const editor of editors) editor.socket.close();
      await host.stop();
      if(previous!==undefined) process.env.TEAMFORGE_DURABLE_SESSION_DB=previous;
      await cleanup(root);
    });
    const fixture=await hostFixture(root);
    const start=async options=>{
      const review=await host.planHost({launchSettingsPath:fixture.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      if (review.review.firstPublish) assert.equal(review.previousBaselineDescriptorHash,"");
      return host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH",onlyThisSession:true,...options});
    };
    const join=async(sessionId,userId)=>{
      const editor=await durableEditor({...fixture,sessionId},userId);
      editors.push(editor);
      return editor;
    };
    const initial = await start();
    assert.equal(initial.state,"host_ready");
    const initialHash = initial.baseline.descriptorHash;
    const teammate=await join(fixture.sessionId,"host-editor");
    const edit=await confirmUnsavedHostMove(teammate);
    assert.equal((await join("another-session","mistaken")).ack.code,"session_replaced");
    const closed=once(teammate.socket,"close");
    await host.stop();
    const [code,reason]=await closed;
    assert.deepEqual([code,String(reason)],[1001,"host_stopped"]);

    // The next day the launch settings name a new Session.
    const launch=JSON.parse(await readFile(fixture.launchPath,"utf8"));
    await writeFile(fixture.launchPath,JSON.stringify({...launch,sessionId:"next-day"}));

    // A rejected new publication must keep the previously approved Baseline
    // distinguishable from the proposed one on the subsequent review.
    const hostFile = path.join(fixture.projectRoot, "Assets", "Host.txt");
    await writeFile(hostFile, "reviewed new file\n");
    const rejectedPlan = await host.planHost({launchSettingsPath:fixture.launchPath, previousHostedSessionId:fixture.sessionId});
    assert.equal(rejectedPlan.state,"awaiting_publish_confirmation",JSON.stringify(rejectedPlan.failure));
    assert.equal(rejectedPlan.previousBaselineDescriptorHash,initialHash);
    assert.equal(rejectedPlan.previousBaselineRevision,initial.baseline.revision);
    assert.equal(rejectedPlan.verifiedPreviousSessionId,fixture.sessionId);
    assert.equal(rejectedPlan.review.reuseExistingBaseline,false);
    await writeFile(hostFile,"changed after review\n");
    const rejected = await host.commitHost({planId:rejectedPlan.planId,
      reviewFingerprint:rejectedPlan.reviewFingerprint,confirmation:"PUBLISH",onlyThisSession:true});
    assert.equal(rejected.state,"needs_action",JSON.stringify(rejected));
    assert.equal(rejected.failure.rawCode,"source_changed");
    await writeFile(hostFile,"host baseline\n");
    const preservedPlan = await host.planHost({launchSettingsPath:fixture.launchPath, previousHostedSessionId:fixture.sessionId});
    assert.equal(preservedPlan.state,"awaiting_publish_confirmation",JSON.stringify(preservedPlan.failure));
    assert.equal(preservedPlan.previousBaselineDescriptorHash,initialHash);
    assert.equal(preservedPlan.verifiedPreviousSessionId,fixture.sessionId);
    const restored = await host.commitHost({planId:preservedPlan.planId,
      reviewFingerprint:preservedPlan.reviewFingerprint,confirmation:"PUBLISH",
      onlyThisSession:true,continueSessionId:fixture.sessionId});
    assert.equal(restored.state,"host_ready",JSON.stringify(restored.failure));
    assert.equal(restored.baseline.descriptorHash,initialHash);
    const restoredPeer=await join(fixture.sessionId,"after-refused-publish");
    const preserved=await restoredPeer.snapshot("hierarchy_snapshot");
    assert.equal(restoredPeer.ack.durableSessionId,teammate.ack.durableSessionId);
    assert.equal(preserved.serverRevision,edit.serverRevision);
    assert.deepEqual(preserved.objects[0]?.localPosition,{x:7,y:8,z:9});
    await host.stop();

    const fresh=await start();
    assert.equal(fresh.state,"host_ready",JSON.stringify(fresh.failure));
    assert.equal((await join(fixture.sessionId,"teammate")).ack.code,"session_replaced");
    assert.equal((await join("next-day","teammate")).ack.type,"hello_ack");
    await host.stop();

    const continued=await start({continueSessionId:fixture.sessionId});
    assert.equal(continued.state,"host_ready",JSON.stringify(continued.failure));
    assert.equal(JSON.parse(continued.invite).payload?.sessionId ?? JSON.parse(continued.invite).sessionId,fixture.sessionId);
    const back=await join(fixture.sessionId,"teammate");
    assert.equal((await back.snapshot("hierarchy_snapshot")).serverRevision,edit.serverRevision);
    assert.equal((await join("next-day","mistaken")).ack.code,"session_replaced");
    await host.stop();

    await writeFile(path.join(fixture.projectRoot,"Assets","Host.txt"),"changed");
    // Guests get the Scene as it was published, whichever one the Host has open now.
    const savedScene="saved again\n";
    await writeFile(path.join(fixture.projectRoot,"Assets","Scene.unity"),savedScene);
    const goesOn=await start({continueSessionId:fixture.sessionId,requireRealtimeBootstrap:true,
      realtimeJoinCode:sessionJoinCode(fixture,
        {scenePath:"Assets/Made since.unity",sceneGuid:"c".repeat(32),sceneSha256:createHash("sha256").update(savedScene).digest("hex")})});
    assert.equal(goesOn.state,"host_ready",JSON.stringify(goesOn.failure));
    assert.deepEqual(goesOn.baseline,continued.baseline);
    assert.deepEqual(parseSessionJoinCode(JSON.parse(goesOn.bootstrapInvite).sessionJoinCode).sceneBaseline,
      {scenePath:"Assets/Scene.unity",sceneGuid:FIXTURE_SCENE_GUID,sha256:createHash("sha256").update("saved scene\n").digest("hex")});
    const again=await join(fixture.sessionId,"teammate");
    assert.equal((await again.snapshot("hierarchy_snapshot")).serverRevision,edit.serverRevision);
    assert.equal((await host.health()).state,"host_ready");
    await host.stop();
    const published=await start();
    assert.equal(published.state,"host_ready",JSON.stringify(published.failure));
    assert.equal(published.baseline.revision,continued.baseline.revision+1);
    assert.notEqual(published.baseline.descriptorHash, initialHash);
    await host.stop();
    const nextReview = await host.planHost({launchSettingsPath:fixture.launchPath, previousHostedSessionId:fixture.sessionId});
    assert.equal(nextReview.state,"awaiting_publish_confirmation",JSON.stringify(nextReview.failure));
    assert.equal(nextReview.previousBaselineDescriptorHash,published.baseline.descriptorHash);
    assert.equal(nextReview.previousBaselineRevision,published.baseline.revision);
    assert.equal(nextReview.verifiedPreviousSessionId,"","A legacy name from A must not become an approved recovery of B.");
    const notContinued = await host.commitHost({planId:nextReview.planId, reviewFingerprint:nextReview.reviewFingerprint,
      confirmation:"PUBLISH",onlyThisSession:true,continueSessionId:fixture.sessionId});
    assert.equal(notContinued.state,"needs_action");
    assert.equal(notContinued.failure.rawCode,"owner_metadata_mismatch");

  });

test("owned generation handoff accepts alternate sessions for its project but not a mistaken project",
  { timeout: 45_000 }, async t => {
    const root = await temporaryRoot("teamforge-m5-project-selection-");
    const previous = process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const host = new TeamForgeHostOrchestrator({workspaceRoot});
    const guests=[];
    t.after(async()=>{
      for(const guest of guests) guest.socket.close();
      await host.stop();
      if(previous===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=previous;
      await cleanup(root);
    });
    const fixture=await hostFixture(root);
    async function start(f) {
      const review=await host.planHost({launchSettingsPath:f.launchPath});
      assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
      const ready=await host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
      assert.equal(ready.state,"host_ready",JSON.stringify(ready.failure));
      return ready;
    }
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const first=await start(fixture);
    const firstDb=path.join(fixture.projectRoot,"TeamForgeProjects",".teamforge-coordinator","generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
    const launchOptions={port:fixture.serverPort,requireOwnedStore:true,ownedProjectUuid:first.baseline.projectUuid,generationDescriptorHash:first.baseline.descriptorHash,environment:{TEAMFORGE_DURABLE_SESSION_DB:firstDb}};
    assert.equal((await host.lifecycle.ensureCoordinator({...launchOptions,ownedProjectId:fixture.projectId})).reused,true);
    await assert.rejects(host.lifecycle.ensureCoordinator({...launchOptions,ownedProjectId:"other-project"}),
      error=>error.code==="lifecycle_identity_mismatch");
    await assert.rejects(host.lifecycle.ensureCoordinator({port:fixture.serverPort}),
      error=>error.code==="lifecycle_identity_mismatch");
    for (const presenceOnly of [false,true]) {
      const guest=await durableEditor({...fixture,projectId:"other-project"},"wrong-project",presenceOnly);
      guests.push(guest);
      assert.equal(guest.ack.type,"error",JSON.stringify(guest.ack));
      assert.equal(guest.ack.errorCode ?? guest.ack.code,"project_not_hosted",JSON.stringify(guest.ack));
    }
    const alternate=await durableEditor({...fixture,sessionId:"another-session"},"same-project");
    guests.push(alternate);
    assert.equal(alternate.ack.type,"hello_ack");
    assert.match(alternate.ack.durableSessionId,/^[a-f0-9-]{36}$/u);
    assert.equal((await alternate.snapshot("project_registry_snapshot")).baseline.descriptorHash,first.baseline.descriptorHash);
    const original=await durableEditor(fixture);
    guests.push(original);
    const edit=await confirmUnsavedHostMove(original);
    await host.stop();
    await writeFile(path.join(fixture.projectRoot,"Assets","Host.txt"),"approved successor");
    // A normal new publication must not bypass an existing owner of the
    // reviewed predecessor merely by selecting a different DB/port.
    const {acquireOwnedGenerationWriterFences}=await import("../src/owned-generation-writer-fence.mjs");
    if(["linux","win32"].includes(process.platform)){
      const managed=path.join(fixture.projectRoot,"TeamForgeProjects");
      const before=await readFile(firstDb);
      const approved=await new ProjectPeerEngine({managedRoot:managed}).publishedBaseline(first.baseline.projectUuid);
      const held=await acquireOwnedGenerationWriterFences(managed,[first.baseline.descriptorHash]);
      try{
        const review=await host.planHost({launchSettingsPath:fixture.launchPath});
        assert.equal(review.state,"awaiting_publish_confirmation",JSON.stringify(review.failure));
        const refused=await host.commitHost({planId:review.planId,reviewFingerprint:review.reviewFingerprint,confirmation:"PUBLISH"});
        assert.equal(refused.state,"needs_action",JSON.stringify(refused));
        assert.equal(refused.failure.rawCode,"durable_store_busy",JSON.stringify(refused.failure));
        assert.deepEqual(await readFile(firstDb),before);
        assert.deepEqual(await new ProjectPeerEngine({managedRoot:managed}).publishedBaseline(first.baseline.projectUuid),approved);
      }finally{await held.close();}
    }
    const second=await start(fixture);
    assert.equal(second.baseline.revision,2);
    const resumed=await durableEditor(fixture,"actual-successor");
    guests.push(resumed);
    assert.equal((await resumed.snapshot("project_registry_snapshot")).baseline.descriptorHash,second.baseline.descriptorHash);
    assert.notEqual(resumed.ack.durableSessionId,original.ack.durableSessionId);
    assert.ok(edit.serverRevision>0);
    await host.stop();

    // An operator-selected database and standalone deployment remain unscoped.
    const operator=await hostFixture(path.join(root,"operator"));
    process.env.TEAMFORGE_DURABLE_SESSION_DB=path.join(root,"operator.sqlite");
    await start(operator);
    for(const projectId of [operator.projectId,"other-project"]){
      const guest=await durableEditor({...operator,projectId},"operator-"+projectId,true);
      guests.push(guest);
      assert.equal(guest.ack.type,"hello_ack",JSON.stringify(guest.ack));
    }
  });

test("same signed Host generation takes over another endpoint after its owner stops", {timeout:45000}, async t => {
  const root=await temporaryRoot("teamforge-same-generation-");
  const f=await hostFixture(root);
  const previous=process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  const [a,b,c,d]=Array.from({length:4},()=>new TeamForgeHostOrchestrator({workspaceRoot}));
  const sockets=[];
  t.after(async ()=>{
    for(const socket of sockets) socket.terminate();
    for(const host of [d,c,b,a]) await host.stop();
    if(previous===undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB=previous;
    await cleanup(root);
  });
  const start=async(host,launchPath)=>{
    const plan=await host.planHost({launchSettingsPath:launchPath});
    assert.equal(plan.state,"awaiting_publish_confirmation",JSON.stringify(plan.failures));
    return host.commitHost({planId:plan.planId,reviewFingerprint:plan.reviewFingerprint,confirmation:"PUBLISH"});
  };
  const connect=async(fixture,user)=>{
    const e=await durableEditor(fixture,user);
    sockets.push(e.socket);
    assert.equal(e.ack.type,"hello_ack",JSON.stringify(e.ack));
    return e;
  };
  const original=await start(a,f.launchPath);
  assert.equal(original.state,"host_ready",JSON.stringify(original.failure));
  const first=await connect(f,"host-editor");
  const kept=await confirmUnsavedHostMove(first);
  const serverPort=await unusedPort();
  const alternate=JSON.parse(await readFile(f.launchPath,"utf8"));
  alternate.serverAddress="http://127.0.0.1:"+serverPort;
  const secondLaunch=path.join(f.projectRoot,"same-generation-alternate.launch.json");
  await writeFile(secondLaunch,JSON.stringify(alternate));
  const second=await start(b,secondLaunch);
  assert.equal(second.state,"needs_action",JSON.stringify(second.failure));
  assert.equal(second.failure?.stage,"start_coordinator");
  assert.equal(second.failure?.rawCode,"durable_store_busy");
  assert.equal(second.failure?.recoverable,true);
  assert.match(second.failure?.message, /Changing ports does not release the store/u);
  const target={
    userId:"host-editor",sceneId:FIXTURE_SCENE_GUID,authorityEpoch:first.ack.authorityEpoch,
    objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`,
  };
  const secondPosition={x:17,y:18,z:19};
  const update=await first.request("transform_update",{
    ...target,operationId:"second-ordinary-move",baseRevision:kept.serverRevision,localPosition:secondPosition,
    localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},
  });
  assert.equal(update.type,"transform_applied",JSON.stringify(update));
  assert.equal(update.serverRevision,kept.serverRevision+1);
  for(const socket of sockets) socket.terminate();
  await b.stop();
  await a.stop();
  const restarted=await start(c,secondLaunch);
  assert.equal(restarted.state,"host_ready",JSON.stringify(restarted.failure));
  assert.equal(restarted.baseline.descriptorHash,original.baseline.descriptorHash);
  const reopened=await connect({...f,serverPort},"host-editor");
  assert.equal(reopened.ack.durableSessionId,first.ack.durableSessionId);
  assert.notEqual(reopened.ack.authorityEpoch,first.ack.authorityEpoch);
  const snapshot=await reopened.snapshot("hierarchy_snapshot");
  assert.equal(snapshot.serverRevision,update.serverRevision);
  assert.deepEqual(snapshot.objects[0].localPosition,secondPosition);
  const movedTarget={...target,authorityEpoch:reopened.ack.authorityEpoch};
  assert.equal((await reopened.request("lock_request",movedTarget)).type,"lock_granted");
  const finalPosition={x:27,y:28,z:29};
  const finalUpdate=await reopened.request("transform_update",{
    ...movedTarget,operationId:"move-on-alternate-endpoint",baseRevision:snapshot.serverRevision,localPosition:finalPosition,
    localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},
  });
  assert.equal(finalUpdate.type,"transform_applied",JSON.stringify(finalUpdate));
  assert.equal(finalUpdate.serverRevision,3);
  reopened.socket.terminate();
  await c.stop();
  const back=await start(d,f.launchPath);
  assert.equal(back.state,"host_ready",JSON.stringify(back.failure));
  assert.equal(back.baseline.descriptorHash,original.baseline.descriptorHash);
  const returned=await connect(f,"returned");
  const returnedSnapshot=await returned.snapshot("hierarchy_snapshot");
  assert.equal(returned.ack.durableSessionId,first.ack.durableSessionId);
  assert.equal(returnedSnapshot.serverRevision,3);
  assert.deepEqual(returnedSnapshot.objects[0].localPosition,finalPosition);

});

// Cross the normal Host publish, real Coordinator/Seed, Guest update review and
// Core activation boundary. The child is an argument probe, not Unity itself.
test("real Host generations, reviewed Guest update and Core preserve both A histories",
  { timeout: 90000, skip: !process.env.TF_CROSSOVER_PROBE }, async () => {
    const root = await temporaryRoot("teamforge-real-generation-cross-");
    const previousDatabase = process.env.TEAMFORGE_DURABLE_SESSION_DB;
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const host = new TeamForgeHostOrchestrator({ workspaceRoot });
    let editor, nextEditor, proc;
    try {
      const fixture = await hostFixture(root);
      const packages=path.join(fixture.projectRoot,"Packages");
      const packageRoot=path.join(packages,"com.eunsung.teamforge");
      await mkdir(packageRoot,{recursive:true});
      await writeFile(path.join(packages,"manifest.json"),JSON.stringify({
        dependencies:{"com.eunsung.teamforge":"file:com.eunsung.teamforge"},
      }));
      await writeFile(path.join(packageRoot,"package.json"),JSON.stringify({
        name:"com.eunsung.teamforge",version:"0.5.1",
      }));
      const source = path.join(fixture.projectRoot,"Assets/Guest.txt");
      await writeFile(source,"A host signed\n");
      const commit = async () => {
        const plan = await host.planHost({ launchSettingsPath:fixture.launchPath });
        assert.equal(plan.state,"awaiting_publish_confirmation",JSON.stringify(plan.failure));
        const result = await host.commitHost({ planId:plan.planId,reviewFingerprint:plan.reviewFingerprint,
          confirmation:"PUBLISH",realtimeJoinCode:sessionJoinCode(fixture),requireRealtimeBootstrap:true });
        assert.equal(result.state,"host_ready",JSON.stringify(result.failure));
        return result;
      };
      const managedRoot=path.join(root,"GuestManaged"),stateRoot=path.join(root,"LauncherState");
      const { TeamForgeGuestOrchestrator }=await import("../src/guest-orchestrator.mjs");
      const receive = async (ready,{review=false,approved=true}={}) => {
        const guest=new TeamForgeGuestOrchestrator();
        const reviews=[];
        guest.on("guestEvent",event=>{
          if(event.event==="trust")guest.trust({challengeId:event.challengeId,approved:true});
          if(event.event==="project_update_review"){
            reviews.push(event);
            assert.equal(event.currentRevision,1);
            assert.equal(event.proposedRevision,2);
            assert.ok(event.changes.some(change=>change.path==="Assets/Guest.txt"&&change.kind==="modified"),JSON.stringify(event.changes));
            assert.deepEqual(guest.reviewProjectUpdate({challengeId:event.challengeId,approved}),{accepted:true,approved});
          }
        });
        const task=guest.start({invite:ready.bootstrapInvite,managedRoot,stateRoot,reviewProjectUpdate:review});
        if(!approved){
          await assert.rejects(task,{code:"project_update_declined"});
          assert.equal(reviews.length,1,"Must refuse only after an actual update review");
          return null;
        }
        const result=await task;
        if(review)assert.equal(reviews.length,1,"Second signed baseline required explicit review");
        return result;
      };
      const first=await commit(); assert.equal(first.baseline.revision,1);
      const a=await receive(first); assert.equal(a.baselineRevision,1);
      const marker=path.join(a.activePath,"Assets/Guest.txt");
      assert.equal(await readFile(marker,"utf8"),"A host signed\n");
      await writeFile(marker,"A guest unsent\n");
      editor=await durableEditor(fixture);
      assert.equal(editor.ack.type,"hello_ack");
      const kept=await confirmUnsavedHostMove(editor);
      const aLineage=editor.ack.durableSessionId;
      editor.socket.close();
      assert.equal((await host.stop()).state,"idle");
      const storeRoot=path.join(fixture.projectRoot,"TeamForgeProjects",".teamforge-coordinator","generations");
      const adb=path.join(storeRoot,first.baseline.descriptorHash,"durable-sessions.sqlite");
      const aDbBytes=await readFile(adb);
      const { DatabaseSync }=await import("node:sqlite");
      function receipt(database,epoch) {
        const db=new DatabaseSync(database,{readOnly:true});
        try { return JSON.parse(db.prepare("SELECT result_json FROM operation_results WHERE project_id=? AND session_id=? AND epoch=? AND operation_id=?")
            .get(fixture.projectId,fixture.sessionId,epoch,"kept-move").result_json); }
        finally {db.close();}
      }
      assert.deepEqual(receipt(adb,editor.ack.authorityEpoch).localPosition,kept.localPosition);
      const aPointer=path.join(managedRoot,fixture.projectUuid,"metadata","current.json");
      const pointerBefore=await readFile(aPointer);
      proc=spawn(process.env.TF_CROSSOVER_PROBE,["--signed-activation-cross",managedRoot,stateRoot],
        {stdio:["pipe","pipe","pipe"]});
      const lines=createInterface({input:proc.stdout})[Symbol.asyncIterator]();
      const exit=new Promise((resolve,reject)=>{proc.on("error",reject);proc.on("exit",resolve);});
      let errors=""; proc.stderr.on("data",chunk=>{errors+=chunk;});
      proc.stdin.write(JSON.stringify(a)+"\n");
      assert.equal((await lines.next()).value,"A_REFRESHED",errors);
      await writeFile(source,"B host signed\n");
      const second=await commit(); assert.equal(second.baseline.revision,2);
      assert.notEqual(second.baseline.descriptorHash,first.baseline.descriptorHash);
      await receive(second,{review:true,approved:false});
      assert.deepEqual(await readFile(aPointer),pointerBefore);
      assert.equal(await readFile(marker,"utf8"),"A guest unsent\n");
      const b=await receive(second,{review:true});
      assert.equal(b.baselineRevision,2);
      assert.equal(await readFile(path.join(b.activePath,"Assets/Guest.txt"),"utf8"),"B host signed\n");
      proc.stdin.end(JSON.stringify(b)+"\n");
      assert.equal((await lines.next()).value,"A_SUPERSEDED",errors);
      assert.equal((await lines.next()).value,"B_STARTED_ONCE_A_OFFLINE_PRESERVED",errors);
      assert.equal(await exit,0,errors);
      nextEditor=await durableEditor(fixture);
      assert.equal(nextEditor.ack.type,"hello_ack");
      assert.notEqual(nextEditor.ack.durableSessionId,aLineage);
      assert.equal((await nextEditor.snapshot("project_registry_snapshot")).baseline.descriptorHash,second.baseline.descriptorHash);
      assert.equal((await nextEditor.snapshot("hierarchy_snapshot")).serverRevision,0);
      const newer=await confirmUnsavedHostMove(nextEditor,{x:10,y:11,z:12});
      const bEpoch=nextEditor.ack.authorityEpoch;
      nextEditor.socket.close();
      assert.equal((await host.stop()).state,"idle");
      const bdb=path.join(storeRoot,second.baseline.descriptorHash,"durable-sessions.sqlite");
      assert.deepEqual(receipt(bdb,bEpoch).localPosition,newer.localPosition);
      assert.deepEqual(await readFile(adb),aDbBytes);
      assert.equal(await readFile(marker,"utf8"),"A guest unsent\n");
      console.log("REAL_GENERATION_CROSS: A reviewed decline preserved pointer; B received; Core A blocked; A/B durable receipts independent");
    }finally{
      if(proc&&proc.exitCode===null)proc.kill();
      editor?.socket.close();nextEditor?.socket.close();
      await host.stop().catch(()=>{});
      if(previousDatabase===undefined)delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=previousDatabase;
      await cleanup(root);
    }
  });

// Cross-platform prerequisite for M5: authenticate the actual owned
// Coordinator child, retain A's durable edits through a cancel and exact
// controlled shutdown, then reopen the same A. No private B approval,
// filesystem transition, or Editor launch is involved in this test.
test("M5 owned Coordinator pause cancel and controlled close preserve A across restart", {timeout:90_000}, async t=>{
  const root=await temporaryRoot("teamforge-owned-pause-restart-");
  const previousDatabase=process.env.TEAMFORGE_DURABLE_SESSION_DB;
  delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
  const host=new TeamForgeHostOrchestrator({workspaceRoot,enablePrivateOfflinePause:true});
  const reopenedHost=new TeamForgeHostOrchestrator({workspaceRoot});
  let editor,blocked,resumed,reopened;
  const closeEditor=async client=>{
    if(client?.socket.readyState===WebSocket.OPEN) {
      const closed=once(client.socket,"close");
      client.socket.close();
      await closed;
    }
  };
  try {
    const fixture=await hostFixture(root);
    const start=async(target,allowPortRetry=false)=>{
      let ready;
      for(let attempt=0;attempt<(allowPortRetry?3:1);attempt++){
        if(attempt>0){
          fixture.serverPort=await unusedPort();
          const settings=JSON.parse(await readFile(fixture.launchPath,"utf8"));
          settings.serverAddress="http://127.0.0.1:"+fixture.serverPort;
          await writeFile(fixture.launchPath,JSON.stringify(settings));
        }
        const plan=await target.planHost({launchSettingsPath:fixture.launchPath});
        assert.equal(plan.state,"awaiting_publish_confirmation",JSON.stringify(plan.failure));
        ready=await target.commitHost({planId:plan.planId,reviewFingerprint:plan.reviewFingerprint,confirmation:"PUBLISH",
          realtimeJoinCode:sessionJoinCode(fixture),requireRealtimeBootstrap:true});
        if(ready.state!=="needs_action" || ready.failure?.rawCode!=="port_conflict" || ready.failure?.stage!=="start_coordinator")break;
      }
      assert.equal(ready.state,"host_ready",JSON.stringify(ready.failure));
      return ready;
    };
    const a=await start(host,true);
    const identity={projectId:fixture.projectId,descriptorHash:a.baseline.descriptorHash};
    const pointerPath=path.join(fixture.projectRoot,"TeamForgeProjects",fixture.projectUuid,"metadata","published.json");
    const pointer=await readFile(pointerPath);
    editor=await durableEditor(fixture);
    const first=await confirmUnsavedHostMove(editor);
    const epoch=editor.ack.authorityEpoch,lineage=editor.ack.durableSessionId;
    const handle=host.coordinatorHandle;
    assert.equal(handle.owned,true);
    await assert.rejects(host.lifecycle.prepareCoordinatorOfflinePause({...handle,handleId:"forged"},identity),{code:"private_pause_unavailable"});
    await assert.rejects(host.lifecycle.prepareCoordinatorOfflinePause(handle,{...identity,descriptorHash:"f".repeat(64)}),{code:"private_pause_unavailable"});
    await assert.rejects(host.lifecycle.prepareCoordinatorOfflinePause(handle,identity),{code:"private_pause_project_busy"});
    assert.equal(editor.socket.readyState,WebSocket.OPEN);
    await closeEditor(editor);
    const seedStopped=await host.lifecycle.stopSeed(host.seedHandle);
    assert.deepEqual([seedStopped.stopped,seedStopped.owned],[true,true]);
    host.seedHandle=null;
    const prepare=async()=>{
      const deadline=Date.now()+3000;
      while(true){
        try {return await host.lifecycle.prepareCoordinatorOfflinePause(handle,identity);}
        catch(error){if(error.code!=="private_pause_project_busy"||Date.now()>=deadline)throw error;await new Promise(r=>setTimeout(r,10));}
      }
    };
    const pause=await prepare();
    assert.deepEqual([pause.checkpoints.length,pause.checkpoints[0].revision,pause.checkpoints[0].epoch,pause.checkpoints[0].lineageId,
      pause.commitPermitted,pause.editorResumePermitted],[1,first.serverRevision,epoch,lineage,false,false]);
    blocked=await durableEditor(fixture,"blocked-during-pause");
    assert.equal(blocked.ack.code,"private_project_paused");
    await closeEditor(blocked);
    assert.equal(await host.lifecycle.cancelCoordinatorOfflinePause(handle,{...identity,token:randomUUID()}),false);
    assert.equal(await host.lifecycle.cancelCoordinatorOfflinePause(handle,{...identity,token:pause.token}),true);
    assert.equal(await host.lifecycle.cancelCoordinatorOfflinePause(handle,{...identity,token:pause.token}),false);
    resumed=await durableEditor(fixture);
    assert.equal(resumed.ack.authorityEpoch,epoch);
    assert.equal(resumed.ack.durableSessionId,lineage);
    const snapshot=await resumed.snapshot("hierarchy_snapshot");
    assert.equal(snapshot.serverRevision,first.serverRevision);
    assert.deepEqual(snapshot.objects[0].localPosition,first.localPosition);
    const target={userId:"host-editor",sceneId:FIXTURE_SCENE_GUID,authorityEpoch:epoch,
      objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`};
    assert.equal((await resumed.request("lock_request",target)).type,"lock_granted");
    const position={x:19,y:20,z:21};
    const second=await resumed.request("transform_update",{...target,operationId:"after-pause-cancel",baseRevision:snapshot.serverRevision,
      localPosition:position,localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
    assert.equal(second.type,"transform_applied");
    assert.equal(second.serverRevision,first.serverRevision+1);
    await closeEditor(resumed);
    const cut=await prepare();
    assert.equal(cut.checkpoints[0].revision,second.serverRevision);
    const stopped=await host.lifecycle.stopCoordinatorOfflinePause(handle,{...identity,token:cut.token,checkpoints:cut.checkpoints});
    assert.deepEqual([stopped.stopped,stopped.owned,stopped.graceful,stopped.exitCode],[true,true,true,0]);
    host.coordinatorHandle=null;
    await host.stop();
    assert.deepEqual(await readFile(pointerPath),pointer);
    const ready=await start(reopenedHost);
    assert.equal(ready.baseline.descriptorHash,a.baseline.descriptorHash);
    assert.deepEqual(await readFile(pointerPath),pointer);
    reopened=await durableEditor(fixture);
    assert.equal(reopened.ack.type,"hello_ack");
    assert.equal(reopened.ack.durableSessionId,lineage);
    assert.notEqual(reopened.ack.authorityEpoch,epoch);
    const after=await reopened.snapshot("hierarchy_snapshot");
    assert.equal(after.serverRevision,second.serverRevision);
    assert.deepEqual(after.objects[0].localPosition,position);
    console.log("OWNED_A_CUT: authenticated child pause/cancel, exact close, and A reopened with its acknowledged edits; no B activation");
  }finally{
    for(const client of [editor,blocked,resumed,reopened])client?.socket.terminate();
    await host.stop().catch(()=>{});
    await reopenedHost.stop().catch(()=>{});
    if(previousDatabase===undefined)delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB=previousDatabase;
    await cleanup(root);
  }
});

// M5 prerequisite: staging a signed candidate while A is live must not
// publish it, revoke existing authority, or make later saves go unnoticed.
for (const finalAction of ["observe","close","lost-close","expired-close","commit-pointer-kill","commit-source-kill","commit-route-kill"]) test("live Host privately stages B while A continues editing; stale B is refused: "+finalAction,
  {timeout:90000, skip:process.platform !== "linux"}, async t => {
    const root=await temporaryRoot("teamforge-live-private-checkpoint-");
    const previousDatabase=process.env.TEAMFORGE_DURABLE_SESSION_DB;
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    const host=new TeamForgeHostOrchestrator({workspaceRoot,enablePrivateOfflinePause:true});
    let editor, witness, publisher, activationProbe;
    try {
      const f=await hostFixture(root);
      const packages=path.join(f.projectRoot,"Packages");
      const packageRoot=path.join(packages,"com.eunsung.teamforge");
      await mkdir(packageRoot,{recursive:true});
      await writeFile(path.join(packages,"manifest.json"),JSON.stringify({
        dependencies:{"com.eunsung.teamforge":"file:com.eunsung.teamforge"},
      }));
      await writeFile(path.join(packageRoot,"package.json"),JSON.stringify({
        name:"com.eunsung.teamforge",version:"0.5.1",
      }));
      const plan=await host.planHost({launchSettingsPath:f.launchPath});
      const first=await host.commitHost({planId:plan.planId, reviewFingerprint:plan.reviewFingerprint,confirmation:"PUBLISH",realtimeJoinCode:sessionJoinCode(f),requireRealtimeBootstrap:true});
      assert.equal(first.state,"host_ready",JSON.stringify(first.failure));
      const guestRoot=path.join(root,"GuestManaged"), stateRoot=path.join(root,"LauncherState");
      const {TeamForgeGuestOrchestrator}=await import("../src/guest-orchestrator.mjs");
      const guest=new TeamForgeGuestOrchestrator();
      guest.on("guestEvent",event=>{
        if(event.event==="trust")guest.trust({challengeId:event.challengeId,approved:true});
      });
      const a=await guest.start({invite:first.bootstrapInvite,managedRoot:guestRoot,stateRoot});
      assert.equal(a.baselineRevision,1);
      const guestEdit=path.join(a.activePath,"Assets","Host.txt");
      await writeFile(guestEdit,"Guest unpublished A");
      const guestPointer=path.join(guestRoot,f.projectUuid,"metadata","current.json");
      const guestPointerBefore=await readFile(guestPointer);
      // Keep an actual Launcher Core preparation for A waiting across the
      // real interrupted private B decision. Other fixture variants are unchanged.
      let activationLines, activationExit, activationPipeError;
      const boundedActivation=async(task,step)=>{
        let deadline;
        try{
          return await Promise.race([task,new Promise((_,reject)=>{
            deadline=setTimeout(()=>reject(new Error("Launcher crossover timed out: "+step)),15000);
          })]);
        }finally{clearTimeout(deadline);}
      };
      const expectActivation=async expected=>{
        const line=await boundedActivation(activationLines.next(),expected);
        assert.equal(activationPipeError,undefined,"Launcher crossover pipe failed");
        assert.equal(line.value,expected);
      };
      if(finalAction==="commit-pointer-kill" && process.env.TF_CROSSOVER_PROBE){
        activationProbe=spawn(process.env.TF_CROSSOVER_PROBE,["--private-activation-cross",guestRoot,stateRoot],
          {stdio:["pipe","pipe","pipe"]});
        activationLines=createInterface({input:activationProbe.stdout})[Symbol.asyncIterator]();
        activationExit=new Promise((resolve,reject)=>{
          activationProbe.on("error",reject);
          activationProbe.on("exit",resolve);
        });
        // Observe early rejection while the Host fixture is busy.
        activationExit.catch(()=>{});
        activationProbe.stderr.resume(); // Credentials and local paths must not enter CI logs.
        activationProbe.stdin.on("error",error=>{activationPipeError=error.code??"pipe_error";});
        activationProbe.stdin.write(JSON.stringify(a)+"\n");
        await expectActivation("A_REFRESHED");
      }
      editor=await durableEditor(f);
      const firstMove=await confirmUnsavedHostMove(editor);
      const pin={...first.baseline,launchSettingsPath:f.launchPath};
      const publicPath=path.join(f.projectRoot,"TeamForgeProjects",f.projectUuid,"metadata","published.json");
      const sourceDescriptor=path.join(f.projectRoot,"ProjectSettings","TeamForgeProject.json");
      const approved=await readFile(publicPath), localDescriptor=await readFile(sourceDescriptor);
      const directory=path.join(root,"PrivateB");
      await mkdir(directory,{mode:0o700});
      const source=path.join(f.projectRoot,"Assets","Host.txt");
      await writeFile(source,"B saved content\n");
      const {preparePrivateHostCheckpoint,readPrivateHostCheckpoint,checkPrivateHostCheckpoint,reviewPrivateHostCheckpoint,exportPrivateHostCheckpoint}=await import("../src/host-private-checkpoint.mjs");
      const prepared=await preparePrivateHostCheckpoint(pin,{directory,maxChunkBytes:1000000});
      assert.equal(prepared.shared,false);
      assert.equal(prepared.revision,2);
      const options={directory,expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash};
      assert.equal((await checkPrivateHostCheckpoint(pin,options)).state,"source_matches_candidate");
      const review=await reviewPrivateHostCheckpoint(pin,options);
      assert.equal(review.state,"private_review_ready");
      assert.equal(review.shared,false);
      assert.equal(review.baseline.descriptorHash,first.baseline.descriptorHash);
      assert.equal(review.candidate.descriptorHash,prepared.descriptorHash);
      assert.deepEqual(review.review.changedPreview,["Assets/Host.txt"]);
      assert.equal(review.review.changed,1);
      assert.deepEqual(await readFile(publicPath),approved);
      assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
      assert.equal((await host.health()).baseline.revision,1);

      const bundleRoot=path.join(root,"HandoverB");
      const exported=await exportPrivateHostCheckpoint(pin,{...options,bundleRoot});
      assert.equal(exported.state,"private_candidate_exported");
      const {stagePrivateGuestCandidate,inspectPrivateGuestCandidate}=await import("../src/private-transition-bundle.mjs");
      const stagingRequest={managedRoot:guestRoot,stateRoot,bundleRoot,
        previousDescriptorHash:first.baseline.descriptorHash,candidateManifestHash:prepared.manifestHash,
        candidateDescriptorHash:prepared.descriptorHash};
      const staged=await stagePrivateGuestCandidate(stagingRequest);
      const recheck=await inspectPrivateGuestCandidate({...stagingRequest,projectId:f.projectId,projectUuid:f.projectUuid,stageId:staged.stageId});
      assert.equal(recheck.savedCandidateMatches,true);
      assert.equal(recheck.commitPermitted,false);
      assert.equal(staged.state,"private_candidate_staged");
      assert.equal(staged.editorResumePermitted,false);
      const stagedAsset=path.join(staged.stagingPath,"project","Assets","Host.txt");
      assert.equal(await readFile(stagedAsset,"utf8"),"B saved content\n");
      assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
      const {loadStoredPublication}=await import("../src/stored-publication.mjs");
      await assert.rejects(loadStoredPublication({managedRoot:guestRoot,projectId:f.projectId,projectUuid:f.projectUuid,
        manifestHash:prepared.manifestHash,descriptorHash:prepared.descriptorHash,requireApproved:true}),
        {code:"baseline_not_approved"});
      const candidate=JSON.parse(await readFile(path.join(directory,"candidate.json"),"utf8"));
      // A second actual Guest receives A using the normal invite and keeps
      // independent local work. A readiness set cannot omit either Guest.
      const guest2Root=path.join(root,"Guest2Managed"), state2Root=path.join(root,"Launcher2");
      const guest2=new TeamForgeGuestOrchestrator();
      guest2.on("guestEvent",event=>{
        if(event.event==="trust")guest2.trust({challengeId:event.challengeId,approved:true});
      });
      const a2=await guest2.start({invite:first.bootstrapInvite,managedRoot:guest2Root,stateRoot:state2Root});
      assert.equal(a2.baselineRevision,1);
      const edit2=path.join(a2.activePath,"Assets","Host.txt");
      await writeFile(edit2,"Different Guest A edit");
      const stage2Request={...stagingRequest,managedRoot:guest2Root,stateRoot:state2Root};
      const staged2=await stagePrivateGuestCandidate(stage2Request);
      const exact1={...stagingRequest,projectId:f.projectId,projectUuid:f.projectUuid,stageId:staged.stageId};
      const exact2={...stage2Request,projectId:f.projectId,projectUuid:f.projectUuid,stageId:staged2.stageId};
      const {generateIdentity,loadIdentity}=await import("../src/identity.mjs");
      const {createPrivateReadinessRound,signPrivateReadiness,verifyPrivateReadinessSet}=await import("../src/private-readiness.mjs");
      const owner=await loadIdentity(new ProjectPeerEngine({managedRoot:path.join(f.projectRoot,"TeamForgeProjects")}).ownerKeyPath(f.projectUuid));
      const id1=generateIdentity("Synthetic Guest 1"),id2=generateIdentity("Synthetic Guest 2");
      const expectedContext={projectId:f.projectId,projectUuid:f.projectUuid,
        previousDescriptorHash:first.baseline.descriptorHash,candidateDescriptorHash:prepared.descriptorHash,
        candidateManifestHash:prepared.manifestHash,revision:2,ownerKeyId:candidate.descriptor.ownerKeyId,
        publisherKeyId:candidate.descriptor.publisherKeyId};
      const expectedRoster=[
        {participantId:"guest-one",keyId:id1.keyId,publicKey:id1.publicKey,stageId:staged.stageId},
        {participantId:"guest-two",keyId:id2.keyId,publicKey:id2.publicKey,stageId:staged2.stageId}];
      const {createPrivateHostReadinessRound,reviewPrivateHostReadiness}=await import("../src/host-private-checkpoint.mjs");
      const challenge=await createPrivateHostReadinessRound(pin,options,expectedRoster);
      assert.equal(challenge.body.candidateDescriptorHash,prepared.descriptorHash);
      assert.equal(challenge.body.previousDescriptorHash,first.baseline.descriptorHash);
      const optionsFor=(request,identity,participantId)=>({challenge,request,identity,participantId});
      const aReceipt=await signPrivateReadiness(optionsFor(exact1,id1,"guest-one"));
      await assert.rejects(signPrivateReadiness(optionsFor(exact1,id2,"guest-one")),{code:"private_readiness_invalid"});
      await assert.rejects(signPrivateReadiness(optionsFor(exact2,id1,"guest-one")),{code:"private_readiness_invalid"});
      const staged2Asset=path.join(staged2.stagingPath,"project","Assets","Host.txt");
      await writeFile(staged2Asset,"changed candidate");
      await assert.rejects(signPrivateReadiness(optionsFor(exact2,id2,"guest-two")),{code:"active_revision_exists"});
      await writeFile(staged2Asset,"B saved content\n");
      const bReceipt=await signPrivateReadiness(optionsFor(exact2,id2,"guest-two"));
      const verification={challenge,expectedContext,expectedRoster,expectedRoundId:challenge.body.roundId};
      const match=verifyPrivateReadinessSet({...verification,receipts:[bReceipt,aReceipt]});
      const hostProof={challenge,expectedRoster,expectedRoundId:challenge.body.roundId,receipts:[bReceipt,aReceipt]};
      const hostReview=await reviewPrivateHostReadiness(pin,options,hostProof);
      assert.equal(hostReview.hostSavedCandidateMatches,true);
      assert.equal(hostReview.commitPermitted,false);
      assert.equal(hostReview.editorResumePermitted,false);
      assert.deepEqual(match,{state:"private_readiness_receipts_match",roundId:challenge.body.roundId,
        participants:2,commitPermitted:false,editorResumePermitted:false});
      const bad={code:"private_readiness_invalid"};
      for(const receipts of [[aReceipt],[aReceipt,aReceipt],[aReceipt,{...bReceipt,stageId:staged.stageId}],
          [aReceipt,{...bReceipt,savedCandidateMatches:false}],[aReceipt,{...bReceipt,signature:aReceipt.signature}]])
        assert.throws(()=>verifyPrivateReadinessSet({...verification,receipts}),bad);
      assert.throws(()=>verifyPrivateReadinessSet({...verification,expectedRoster:[expectedRoster[0]],receipts:[aReceipt]}),bad);
      assert.throws(()=>verifyPrivateReadinessSet({...verification,now:challenge.body.expiresAt,receipts:[aReceipt,bReceipt]}),bad);
      const next=createPrivateReadinessRound({context:expectedContext,participants:expectedRoster,ownerIdentity:owner});
      assert.throws(()=>verifyPrivateReadinessSet({...verification,challenge:next,receipts:[aReceipt,bReceipt]}),bad);
      assert.throws(()=>verifyPrivateReadinessSet({...verification,challenge:next,expectedRoundId:next.body.roundId,receipts:[aReceipt,bReceipt]}),bad);
      assert.throws(()=>createPrivateReadinessRound({context:expectedContext,
        participants:[expectedRoster[0],{...expectedRoster[1],stageId:staged.stageId}],ownerIdentity:owner}),bad);
      assert.throws(()=>verifyPrivateReadinessSet({...verification,expectedContext:{...expectedContext,revision:3},receipts:[aReceipt,bReceipt]}),bad);
      assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
      assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
      console.log("PRIVATE_READINESS_SET: two actual staged Guests, full signed round, tampering/omission/replay refused; activation remains forbidden");
      let verifyWindowsHistory;
      if(finalAction==="observe"){
        const {createWindowsHostReadinessRoundInSlot,reviewWindowsHostReadinessInSlot}=await import("../src/host-private-checkpoint.mjs");
        const {PrivateCheckpointChunkStore}=await import("../src/private-storage-policy.mjs");
        const bytes=await readFile(path.join(directory,"candidate.json"));
        const chunks=new PrivateCheckpointChunkStore(path.join(directory,"chunks"));
        // Logical Windows storage adapter backed by verified Linux fixture B.
        // Windows DACL/identity/pipe behavior is a separate packaged CI test.
        const client={readCheckpointRecord:async()=>Buffer.from(bytes),
          readChunk:(hash,size)=>chunks.read(hash,size),putChunk:()=>{throw Error("unexpected write")}};
        const windowsOptions={...options,client};
        const windowsRound=await createWindowsHostReadinessRoundInSlot(pin,windowsOptions,expectedRoster);
        const {signWindowsPrivateReadiness}=await import("../src/private-readiness.mjs");
        const unsupportedWindowsAudit=optionsFor(exact1,id1,"guest-one");
        const {bundleRoot:unusedImportRoot,...auditOnly}=unsupportedWindowsAudit.request;
        assert.ok(unusedImportRoot);
        await assert.rejects(signWindowsPrivateReadiness({...unsupportedWindowsAudit,request:auditOnly,challenge:windowsRound},
          {runtimeRoot:root,manifestSha256:"0".repeat(64)}),{code:"checkpoint_platform_unverified"});
        const windowsReceipts=await Promise.all([
          signPrivateReadiness({...optionsFor(exact1,id1,"guest-one"),challenge:windowsRound}),
          signPrivateReadiness({...optionsFor(exact2,id2,"guest-two"),challenge:windowsRound})]);
        const windowsProof={challenge:windowsRound,expectedRoster,expectedRoundId:windowsRound.body.roundId,receipts:windowsReceipts};
        const windowsMatch=await reviewWindowsHostReadinessInSlot(pin,windowsOptions,windowsProof);
        assert.deepEqual([windowsMatch.participants,windowsMatch.hostSavedCandidateMatches,windowsMatch.commitPermitted,windowsMatch.editorResumePermitted],
          [2,true,false,false]);
        await assert.rejects(reviewWindowsHostReadinessInSlot(pin,windowsOptions,{...windowsProof,receipts:[aReceipt,bReceipt]}),
          {code:"private_readiness_invalid"});
        assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
        assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
        console.log("WINDOWS_LOGICAL_HOST_READINESS: real two staged Guest audits match shared owner round; no activation authority.");
        verifyWindowsHistory=async checkpoints=>{
          const {persistWindowsOfflineTransitionInSlot}=await import("../src/host-private-checkpoint.mjs");
          let record=null,writes=0,loseReply=true;
          const stages=new Map();
          const history={acquirePrepareLease:async()=>{},
            readCheckpointRecord:async kind=>kind==="candidate"&&record?Buffer.from(record):null,
            writeStage:async(name,bytes)=>{writes++;stages.set(name,Buffer.from(bytes));},
            read:async name=>Buffer.from(stages.get(name)),
            seal:async(name,bytes)=>{assert.equal(record,null);assert.deepEqual(stages.get(name),bytes);
              record=Buffer.from(bytes);if(loseReply){loseReply=false;throw Error("fixture lost seal reply");}}};
          const save=(proof=windowsProof,cut=checkpoints)=>persistWindowsOfflineTransitionInSlot(pin,windowsOptions,history,proof,cut);
          await assert.rejects(save({...windowsProof,receipts:[windowsReceipts[0]]}),{code:"private_readiness_invalid"});
          assert.equal(writes,0);
          await assert.rejects(save(),{code:"private_transition_intent_unconfirmed"});
          const exact=Buffer.from(record);
          const kept=await save();
          assert.deepEqual([kept.historicalOnly,kept.freshOfflineCutRequired,kept.commitPermitted,kept.editorResumePermitted],
            [true,true,false,false]);
          assert.deepEqual(kept.checkpoints,checkpoints);
          assert.deepEqual(await save(),kept);
          const mismatch=structuredClone(checkpoints);mismatch[0].revision++;
          await assert.rejects(save(windowsProof,mismatch),{code:"private_transition_intent_conflict"});
          assert.deepEqual(record,exact);assert.equal(writes,1);
          const damaged=JSON.parse(exact);damaged.body.checkpoints[0].revision++;
          record=Buffer.from(JSON.stringify(damaged));
          await assert.rejects(save(),{code:"private_transition_intent_conflict"});
          assert.equal(writes,1);
          console.log("WINDOWS_LOGICAL_HISTORICAL_RECORD: actual cut and signed readiness, lost seal retry exact, mismatched and tampered records refused");
        };
        const {exportWindowsHostCheckpointInSlot}=await import("../src/host-private-checkpoint.mjs");
        const {ChunkStore}=await import("../src/content-store.mjs");
        const exportRoot=path.join(root,"WindowsPortable");
        await mkdir(exportRoot,{mode:0o700});
        const exportChunks=new ChunkStore(path.join(exportRoot,"chunks"));
        const recordFile=kind=>path.join(exportRoot,kind==="intent"?".prepare-intent.json":"candidate.json");
        const pending=new Map();
        // Test adapter writes only inside a fresh private fixture. Native
        // Windows root ACL, file identity and atomic seal exercised in CI.
        const destinationClient={
          acquirePrepareLease:async()=>{},
          readCheckpointRecord:kind=>readFile(recordFile(kind)).catch(e=>{if(e.code==="ENOENT")return null;throw e;}),
          writePrepareIntent:async(name,data)=>pending.set(name,Buffer.from(data)),
          writeStage:async(name,data)=>pending.set(name,Buffer.from(data)),
          read:async name=>Buffer.from(pending.get(name)),
          sealPrepareIntent:async(name,data)=>{assert.deepEqual(pending.get(name),data);await writeFile(recordFile("intent"),data,{mode:0o600,flag:"wx"});},
          seal:async(name,data)=>{assert.deepEqual(pending.get(name),data);await writeFile(recordFile("candidate"),data,{mode:0o600,flag:"wx"});},
          putChunk:(hash,data)=>exportChunks.put(data,hash),
          readChunk:(hash,size)=>exportChunks.read(hash,size),
        };
        const exported=await exportWindowsHostCheckpointInSlot(pin,windowsOptions,{client:destinationClient,bundleId:randomUUID(),maxChunkBytes:8*1024*1024});
        assert.deepEqual([exported.manifestHash,exported.descriptorHash,exported.commitPermitted],[prepared.manifestHash,prepared.descriptorHash,false]);
        const envelope=JSON.parse(await readFile(recordFile("candidate"),"utf8"));
        assert.deepEqual(Object.keys(envelope).sort(),["descriptor","manifest"]);
        const exportedRequest={...stage2Request,bundleRoot:exportRoot,bundleFormat:exported.bundleFormat};
        await assert.rejects(stagePrivateGuestCandidate({...exportedRequest,projectUuid:randomUUID()}),{code:"invalid_checkpoint_record"});
        await assert.rejects(stagePrivateGuestCandidate({...exportedRequest,projectId:"unrelated-project"}),{code:"invalid_checkpoint_record"});
        await writeFile(recordFile("candidate"),JSON.stringify({...envelope,privateHostPin:"do-not-copy"}));
        await assert.rejects(stagePrivateGuestCandidate(exportedRequest),{code:"invalid_checkpoint_record"});
        await writeFile(recordFile("candidate"),JSON.stringify(envelope));
        const stagedEnvelope=await stagePrivateGuestCandidate(exportedRequest);
        assert.deepEqual([stagedEnvelope.state,stagedEnvelope.manifestHash,stagedEnvelope.editorResumePermitted],
          ["private_candidate_staged",prepared.manifestHash,false]);
        const materialized=await inspectPrivateGuestCandidate({...exportedRequest,projectId:f.projectId,projectUuid:f.projectUuid,stageId:stagedEnvelope.stageId});
        assert.equal(materialized.savedCandidateMatches,true);
        assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
        assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
        console.log("WINDOWS_LOGICAL_TRANSPORT: verified envelope, real inactive Guest stage, extra private field refused; A unchanged.");

      }
      publisher=new CoordinatorClient({serverAddress:`http://127.0.0.1:${f.serverPort}`,
        projectId:f.projectId,sessionId:f.sessionId,userId:"candidate-publisher",userName:"Candidate publisher",
        authenticationToken:String(process.env.TEAMFORGE_AUTH_TOKEN??"")});
      assert.equal((await publisher.connect()).baseline.descriptorHash,first.baseline.descriptorHash);
      await assert.rejects(publisher.publishBaseline(candidate.descriptor),{code:"durable_checkpoint_required"});
      publisher.close();
      assert.equal((await host.health()).baseline.revision,1);

      const target={userId:"host-editor",sceneId:FIXTURE_SCENE_GUID,authorityEpoch:editor.ack.authorityEpoch,
        objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`};
      const moved=await editor.request("transform_update",{...target,operationId:"after-private-candidate",
        baseRevision:firstMove.serverRevision,localPosition:{x:21,y:22,z:23},
        localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
      assert.equal(moved.type,"transform_applied",JSON.stringify(moved));
      assert.equal(moved.serverRevision,firstMove.serverRevision+1);
      // Host-level offline cut is an explicitly opted-in, one-shot observation.
      // Missing confirmation / wrong proof cannot stop the current owned Seed.
      const request={confirmation:"ALL_PARTICIPANTS_SAVED_AND_LEFT",options,proof:hostProof};
      const originalSeed=host.seedHandle.handleId;
      const originalCoordinator=host.coordinatorHandle.handleId;
      const missing=await host.observePrivateOfflineCut({...request,confirmation:""});
      assert.equal(missing.state,"needs_action");
      const incomplete=await host.observePrivateOfflineCut({...request,proof:{...hostProof,receipts:[aReceipt]}});
      assert.equal(incomplete.state,"needs_action");
      assert.equal(host.seedHandle.handleId,originalSeed);
      const busy=await host.observePrivateOfflineCut(request);
      assert.equal(busy.state,"needs_action");
      assert.equal(busy.failure.rawCode,"private_pause_project_busy");
      assert.equal((await host.health()).state,"host_ready",JSON.stringify(busy.failure));
      assert.equal(host.coordinatorHandle.handleId,originalCoordinator);
      assert.notEqual(host.seedHandle.handleId,originalSeed);
      assert.equal(editor.socket.readyState,1,"busy observation must never disconnect an Editor");
      const heldSeed=host.seedHandle.handleId;
      const priorEpoch=editor.ack.authorityEpoch, priorLineage=editor.ack.durableSessionId;
      await new Promise(resolve=>{editor.socket.once("close",resolve);editor.socket.close();});
      // Actual owned lifecycle handle rejects forged and mismatched scopes.
      const identity={projectId:f.projectId,descriptorHash:first.baseline.descriptorHash};
      await assert.rejects(host.lifecycle.prepareCoordinatorOfflinePause({...host.coordinatorHandle,handleId:"forged"},identity),
        {code:"private_pause_unavailable"});
      await assert.rejects(host.lifecycle.prepareCoordinatorOfflinePause(host.coordinatorHandle,{...identity,descriptorHash:"f".repeat(64)}),
        {code:"private_pause_unavailable"});
      const actualPrepare=host.lifecycle.prepareCoordinatorOfflinePause.bind(host.lifecycle);
      const intercept=t.mock.method(host.lifecycle,"prepareCoordinatorOfflinePause",async (...args)=>{
        const cut=await actualPrepare(...args);
        if(verifyWindowsHistory)await verifyWindowsHistory(cut.checkpoints);
        assert.equal((await host.snapshot()).state,"needs_action");
        assert.equal((await host.health()).state,"needs_action");
        assert.equal(await host.lifecycle.cancelCoordinatorOfflinePause(host.coordinatorHandle,{...identity,token:randomUUID()}),false);
        const refused=await durableEditor(f,"fresh-During-cut");
        assert.equal(refused.ack.code,"private_project_paused");
        refused.socket.close();
        return cut;
      });
      const cut=await host.observePrivateOfflineCut(request);
      intercept.mock.restore();
      assert.equal(cut.state,"private_offline_cut_observed",JSON.stringify(cut.failure));
      assert.equal(cut.aResumed,true);
      assert.equal(cut.commitPermitted,false);
      assert.equal(cut.editorResumePermitted,false);
      assert.equal(cut.checkpoints.length,1);
      assert.equal(cut.checkpoints[0].revision,moved.serverRevision);
      assert.equal(cut.checkpoints[0].epoch,priorEpoch);
      assert.equal(cut.checkpoints[0].lineageId,priorLineage);
      assert.match(cut.checkpoints[0].checksum,/^[a-f0-9]{64}$/);
      assert.equal(cut.candidateDescriptorHash,prepared.descriptorHash);
      assert.equal(cut.roundId,challenge.body.roundId);
      assert.equal(host.coordinatorHandle.handleId,originalCoordinator);
      assert.notEqual(host.seedHandle.handleId,heldSeed);
      assert.equal((await host.health()).state,"host_ready");
      // Real process interruption on both sides of the private intent's
      // rename. Use the actual previously fenced Host cut from this fixture;
      // the new process never receives any private key through its stdin.
      const {readPrivateOfflineTransition}=await import("../src/host-private-checkpoint.mjs");
      const intentPath=path.join(directory,".offline-transition","candidate.json");
      const writerCode=`
        import fs from "node:fs/promises";
        import {syncBuiltinESMExports} from "node:module";
        const original=fs.rename;
        fs.rename=async (from,to)=>{
          if(to.endsWith("/.offline-transition/candidate.json")){
            if(process.argv[1]==="before") process.kill(process.pid,"SIGKILL");
            await original(from,to);
            process.kill(process.pid,"SIGKILL");
          }
          return original(from,to);
        };
        syncBuiltinESMExports();
        let json="";for await(const chunk of process.stdin)json+=chunk;
        const {pin,options,proof,checkpoints}=JSON.parse(json);
        const {persistPrivateOfflineTransition}=await import("./src/host-private-checkpoint.mjs");
        await persistPrivateOfflineTransition(pin,options,proof,checkpoints);
      `;
      async function interruptIntent(when) {
        const child=spawn(process.execPath,["--input-type=module","-e",writerCode,when],
          {cwd:path.join(workspaceRoot,"project-peer"),stdio:["pipe","pipe","pipe"]});
        let errors="";child.stderr.on("data",chunk=>{errors+=chunk;});
        const exited=once(child,"exit");
        child.stdin.end(JSON.stringify({pin,options,proof:hostProof,checkpoints:cut.checkpoints}));
        assert.deepEqual(await exited,[null,"SIGKILL"],errors);
      }
      await interruptIntent("before");
      await assert.rejects(readFile(intentPath),{code:"ENOENT"});
      await interruptIntent("after");
      const retained=await readFile(intentPath);
      const reader=spawn(process.execPath,["--input-type=module","-e",`
        import {readPrivateOfflineTransition} from "./src/host-private-checkpoint.mjs";
        let json="";for await(const chunk of process.stdin)json+=chunk;
        const {pin,options}=JSON.parse(json);
        console.log(JSON.stringify(await readPrivateOfflineTransition(pin,options)));
      `],{cwd:path.join(workspaceRoot,"project-peer"),stdio:["pipe","pipe","pipe"]});
      const readerDone=once(reader,"exit");
      let readerOutput="",readerError="";
      reader.stdout.on("data",chunk=>{readerOutput+=chunk;});
      reader.stderr.on("data",chunk=>{readerError+=chunk;});
      reader.stdin.end(JSON.stringify({pin,options}));
      assert.deepEqual(await readerDone,[0,null],readerError);
      const persisted=await readPrivateOfflineTransition(pin,options);
      assert.deepEqual(JSON.parse(readerOutput),persisted);
      assert.equal(persisted.state,"private_transition_prepared");
      assert.equal(persisted.historicalOnly,true);
      assert.equal(persisted.freshOfflineCutRequired,true);
      assert.equal(persisted.commitPermitted,false);
      assert.deepEqual(persisted.checkpoints,cut.checkpoints);
      if(finalAction==="observe") {
        const formerSeed=host.seedHandle.handleId;
        const rejected=await host.recordPrivateOfflineTransition({...request,confirmation:""});
        assert.equal(rejected.state,"needs_action");
        assert.equal(host.seedHandle.handleId,formerSeed);
        const recorded=await host.recordPrivateOfflineTransition(request);
        assert.equal(recorded.state,"private_offline_recorded",JSON.stringify(recorded.failure));
        assert.deepEqual([recorded.aResumed,recorded.historicalOnly,recorded.generationPrepared,
          recorded.commitPermitted,recorded.editorResumePermitted],[true,true,false,false,false]);
        assert.deepEqual(await readPrivateOfflineTransition(pin,options),persisted);
        await assert.rejects(fs.lstat(path.join(directory,".offline-transition","generation")),{code:"ENOENT"});
        assert.equal(host.coordinatorHandle.handleId,originalCoordinator);
        assert.notEqual(host.seedHandle.handleId,formerSeed);
        assert.equal((await host.health()).state,"host_ready");
        console.log("HOST_HISTORICAL_RECORD: opted-in actual fence and exact prior record, A resumed; generation not created");
      }
      // The same private preparation also builds a *real* B SQLite
      // generation with the Coordinator schema. Kill the writer around the
      // final directory publication and recover only that exact B.
      const generationDirectory=path.join(directory,".offline-transition","generation");
      const generationDb=path.join(generationDirectory,"durable-sessions.sqlite");
      const generationWriter=`
        import fs from "node:fs/promises";
        import {syncBuiltinESMExports} from "node:module";
        const original=fs.rename;
        fs.rename=async(from,to)=>{
          if(to.endsWith("/.offline-transition/generation")){
            if(process.argv[1]==="before") process.kill(process.pid,"SIGKILL");
            await original(from,to);
            process.kill(process.pid,"SIGKILL");
          }
          return original(from,to);
        };
        syncBuiltinESMExports();
        let json="";for await(const chunk of process.stdin)json+=chunk;
        const {pin,options}=JSON.parse(json);
        const {preparePrivateOfflineGeneration}=await import("./src/host-private-checkpoint.mjs");
        await preparePrivateOfflineGeneration(pin,options);
      `;
      async function interruptGeneration(when) {
        const child=spawn(process.execPath,["--input-type=module","-e",generationWriter,when],
          {cwd:path.join(workspaceRoot,"project-peer"),stdio:["pipe","pipe","pipe"]});
        let errors="";child.stderr.on("data",chunk=>{errors+=chunk;});
        const exited=once(child,"exit");
        child.stdin.end(JSON.stringify({pin,options}));
        assert.deepEqual(await exited,[null,"SIGKILL"],errors);
      }
      await interruptGeneration("before");
      await assert.rejects(fs.lstat(generationDirectory),{code:"ENOENT"});
      await interruptGeneration("after");
      const beforeGeneration=await fs.lstat(generationDb);
      const {openDurableSessionStore}=await import("../../server/src/durable-session-store.mjs");
      const checkB=openDurableSessionStore({filePath:generationDb,existingOnly:true,generationDescriptorHash:prepared.descriptorHash});
      try{assert.deepEqual(checkB.loadAll(),[]);}finally{checkB.close();}
      // Managed draft ingestion is exact-byte and unapproved. Force real
      // process death between each visibility boundary; no A selection or
      // B route may change. Retrying never regenerates the signed descriptor.
      const managedRoot=path.join(f.projectRoot,"TeamForgeProjects");
      const metadata=path.join(managedRoot,f.projectUuid,"metadata");
      const manifestPath=path.join(metadata,"manifests",prepared.manifestHash+".json");
      const descriptorPath=path.join(metadata,"descriptors",prepared.descriptorHash+".json");
      const changedChunk=candidate.manifest.files.find(file=>file.path==="Assets/Host.txt").chunks[0];
      const chunkPath=path.join(metadata,"chunks",changedChunk.hash.slice(0,2),changedChunk.hash);
      const stageWriter=`
        import fs from "node:fs/promises";
        import {syncBuiltinESMExports} from "node:module";
        for(const method of ["link","rename"]){
          const original=fs[method];
          fs[method]=async(from,to)=>{
            if(to===process.argv[1]){
              if(process.argv[2]==="before")process.kill(process.pid,"SIGKILL");
              await original(from,to);process.kill(process.pid,"SIGKILL");
            }
            return original(from,to);
          };
        }
        syncBuiltinESMExports();
        let json="";for await(const chunk of process.stdin)json+=chunk;
        const {pin,options}=JSON.parse(json);
        const {stagePrivateManagedDraft}=await import("./src/host-private-checkpoint.mjs");
        await stagePrivateManagedDraft(pin,options);
      `;
      async function interruptStage(destination,when){
        const child=spawn(process.execPath,["--input-type=module","-e",stageWriter,destination,when],
          {cwd:path.join(workspaceRoot,"project-peer"),stdio:["pipe","pipe","pipe"]});
        let errors="";child.stderr.on("data",chunk=>{errors+=chunk;});
        const exited=once(child,"exit");child.stdin.end(JSON.stringify({pin,options}));
        assert.deepEqual(await exited,[null,"SIGKILL"],errors);
        assert.deepEqual(await readFile(publicPath),approved);
        assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
        assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      }
      const {stagePrivateManagedDraft}=await import("../src/host-private-checkpoint.mjs");
      const select={managedRoot,projectId:f.projectId,projectUuid:f.projectUuid,
        manifestHash:prepared.manifestHash,descriptorHash:prepared.descriptorHash};
      await interruptStage(chunkPath,"before");
      await assert.rejects(fs.lstat(chunkPath),{code:"ENOENT"});
      await interruptStage(chunkPath,"after");
      const chunkBytes=await readFile(chunkPath),chunkInode=(await fs.lstat(chunkPath)).ino;
      await assert.rejects(fs.lstat(manifestPath),{code:"ENOENT"});
      // Corruption must be refused instead of silently repaired.
      await writeFile(chunkPath,"unknown existing chunk");
      await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"invalid_stored_chunk"});
      assert.equal(await readFile(chunkPath,"utf8"),"unknown existing chunk");
      await writeFile(chunkPath,chunkBytes);
      const {withProcessBoundLock}=await import("../src/process-bound-lock.mjs");
      await withProcessBoundLock(path.join(metadata,"published.lock"),async()=>{
        await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"published_pointer_busy"});
      },{busyCode:"fixture_busy",busyMessage:"Fixture lock"});
      await withProcessBoundLock(path.join(metadata,"activation.lock"),async()=>{
        await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"activation_busy"});
      },{busyCode:"fixture_busy",busyMessage:"Fixture lock"});
      await assert.rejects(fs.lstat(manifestPath),{code:"ENOENT"});
      await interruptStage(manifestPath,"after");
      assert.deepEqual(JSON.parse(await readFile(manifestPath)),candidate.manifest);
      await assert.rejects(fs.lstat(descriptorPath),{code:"ENOENT"});
      await interruptStage(descriptorPath,"before");
      await assert.rejects(loadStoredPublication({...select,requireApproved:false}),{code:"descriptor_unavailable"});
      await writeFile(descriptorPath,"unrecognized bytes");
      await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"metadata_hash_collision"});
      assert.equal(await readFile(descriptorPath,"utf8"),"unrecognized bytes");
      await fs.unlink(descriptorPath);
      await interruptStage(descriptorPath,"after");
      const exactDraft=await loadStoredPublication({...select,requireApproved:false});
      assert.deepEqual(exactDraft.manifest,candidate.manifest);
      assert.deepEqual(exactDraft.descriptor,candidate.descriptor);
      await assert.rejects(loadStoredPublication({...select,requireApproved:true}),{code:"baseline_not_approved"});
      const signedBytes=await readFile(descriptorPath),signedInode=(await fs.lstat(descriptorPath)).ino;
      const manifestInode=(await fs.lstat(manifestPath)).ino;
      const managedGeneration=path.join(managedRoot,".teamforge-coordinator","generations",prepared.descriptorHash);
      const managedDb=path.join(managedGeneration,"durable-sessions.sqlite");
      const stagedRoute=path.join(managedRoot,".teamforge-coordinator","generation-routes",f.projectUuid,prepared.descriptorHash);
      await interruptStage(managedGeneration,"before");
      await assert.rejects(fs.lstat(managedGeneration),{code:"ENOENT"});
      await interruptStage(managedGeneration,"after");
      const managedInode=(await fs.lstat(managedDb)).ino;
      const managedBytes=await readFile(managedDb);
      assert.deepEqual(managedBytes,await readFile(generationDb));
      assert.notEqual(managedInode,(await fs.lstat(generationDb)).ino);
      await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
      // Neither an already routed generation nor an occupied foreign file
      // may be overwritten as an alleged empty B.
      await mkdir(stagedRoute,{recursive:true,mode:0o700});
      await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"private_managed_generation_conflict"});
      assert.deepEqual(await readFile(managedDb),managedBytes);
      await fs.rmdir(stagedRoute);
      const occupied=managedGeneration+".fixture-original";
      await fs.rename(managedGeneration,occupied);
      await mkdir(managedGeneration,{mode:0o700});
      const wrongManaged=openDurableSessionStore({filePath:managedDb,generationDescriptorHash:first.baseline.descriptorHash});
      wrongManaged.close();
      const wrongManagedBytes=await readFile(managedDb);
      await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"private_managed_generation_conflict"});
      assert.deepEqual(await readFile(managedDb),wrongManagedBytes);
      await fs.rename(managedGeneration,managedGeneration+".fixture-wrong");
      await fs.rename(occupied,managedGeneration);
      // A new actual offline cut and matching proof must reuse the signed
      // bytes and exact privately staged B database, not patch A's pointer.
      const preparedCut=await host.preparePrivateOfflineTransition(request);
      assert.equal(preparedCut.managedDraftPrepared,true,JSON.stringify(preparedCut.failure));
      assert.equal(preparedCut.managedDraftDescriptorHash,prepared.descriptorHash);
      assert.equal(preparedCut.managedGenerationPrepared,true);
      assert.equal((await fs.lstat(managedDb)).ino,managedInode);
      assert.deepEqual(await readFile(managedDb),managedBytes);
      await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
      console.log("UNROUTED_MANAGED_B: process kills before/after managed DB rename, exact copy reused, wrong binding and existing route refused");
      assert.equal((await fs.lstat(chunkPath)).ino,chunkInode);
      assert.equal((await fs.lstat(manifestPath)).ino,manifestInode);
      assert.equal((await fs.lstat(descriptorPath)).ino,signedInode);
      assert.deepEqual(await readFile(descriptorPath),signedBytes);
      assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      await assert.rejects(loadStoredPublication({...select,requireApproved:true}),{code:"baseline_not_approved"});
      console.log("MANAGED_B_DRAFT_CRASH: exact chunks and signed metadata reused across five process kills; corrupt entries refused; A unchanged");
      assert.equal(preparedCut.state,"private_transition_prepared",JSON.stringify(preparedCut.failure));
      assert.equal(preparedCut.aResumed,true);
      assert.equal(preparedCut.generationPrepared,true);
      assert.equal(preparedCut.generationDescriptorHash,prepared.descriptorHash);
      assert.equal((await fs.lstat(generationDb)).ino,beforeGeneration.ino);
      assert.deepEqual(await readFile(intentPath),retained);
      if(finalAction!=="observe"){
        const closeRequest={...request,confirmation:"CLOSE_REVIEWED_A"};
        assert.equal((await host.closePrivateOfflineTransition(request)).state,"needs_action");
        assert.equal((await host.health()).state,"host_ready");
        const handle=host.coordinatorHandle;
        const child=host.lifecycle.records.get(handle.handleId).child;
        const actualClose=host.lifecycle.stopCoordinatorOfflinePause.bind(host.lifecycle);
        let expired=false;
        const prepare=host.lifecycle.prepareCoordinatorOfflinePause.bind(host.lifecycle);
        const short=finalAction==="expired-close"?t.mock.method(host.lifecycle,"prepareCoordinatorOfflinePause",async(h,p)=>{
          const result=await prepare(h,{...p,ttlMilliseconds:25});
          await new Promise(r=>setTimeout(r,60));
          expired=true;
          return result;
        }):null;
        let lost=false;
        const intercepted=t.mock.method(host.lifecycle,"stopCoordinatorOfflinePause",async (h,p)=>{
          await assert.rejects(actualClose(h,{...p,token:"00000000-0000-4000-8000-000000000000"}),{code:"private_pause_stop_unconfirmed"});
          const changed=structuredClone(p.checkpoints);changed[0].revision++;
          if(!expired)await assert.rejects(actualClose(h,{...p,checkpoints:changed}),{code:"private_pause_checkpoint_mismatch"});
          if(finalAction==="lost-close"){
            const emit=child.emit;
            t.mock.method(child,"emit",function(event,...args){
              if(event==="message"&&args[0]?.type==="private_pause_stopped"){lost=true;return true;}
              return emit.call(this,event,...args);
            });
          }
          return actualClose(h,p);
        });
        const closed=await host.closePrivateOfflineTransition(closeRequest);
        intercepted.mock.restore();
        short?.mock.restore();
        if(finalAction==="expired-close"){
          assert.equal(expired,true);
          assert.equal(closed.state,"needs_action");
          assert.equal(closed.failure.rawCode,"private_pause_stop_unconfirmed");
          assert.equal(child.exitCode,null,"expired cut must not stop the process");
          assert.equal(host.seedHandle,null);
          const admitted=await durableEditor(f,"after-expiry");
          assert.equal(admitted.ack.authorityEpoch,priorEpoch);
          assert.deepEqual((await admitted.snapshot("hierarchy_snapshot")).objects[0].localPosition,{x:21,y:22,z:23});
          admitted.socket.close();
          assert.equal((await host.stop()).state,"idle");
        }else if(finalAction==="close"||finalAction.startsWith("commit-")){
          assert.equal(closed.state,"private_transition_a_closed",JSON.stringify(closed.failure));
          assert.equal(closed.aStopped,true);
          assert.equal(closed.closedReceiptRecorded,true);
          const receiptBytes=await readFile(path.join(directory,".offline-transition","closed-a.json"));
          const receipt=JSON.parse(receiptBytes);
          const {verifyText}=await import("../src/identity.mjs");
          assert.equal(verifyText(owner.publicKey,JSON.stringify(receipt.body),receipt.signature),true);
          assert.deepEqual(receipt.body.checkpoints,closed.checkpoints);
          assert.equal(receipt.body.commitPermitted,false);
          assert.equal(closed.commitPermitted,false);
          assert.equal(closed.editorResumePermitted,false);
          assert.equal(host.coordinatorHandle,null);
        }else{
          assert.equal(lost,true);
          assert.equal(closed.state,"needs_action");
          assert.notEqual(closed.aStopped,true);
        }
        if(finalAction!=="close"&&!finalAction.startsWith("commit-")) await assert.rejects(fs.lstat(path.join(directory,".offline-transition","closed-a.json")),{code:"ENOENT"});
        assert.equal(child.exitCode,0);
        assert.equal(host.seedHandle,null);
        assert.notEqual((await host.health()).state,"host_ready");
        if(finalAction!=="expired-close")assert.equal((await host.planHost({launchSettingsPath:f.launchPath})).state,"needs_action");
        assert.deepEqual(await readFile(publicPath),approved);
        assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
        assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
        assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
        assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
        assert.deepEqual(await readFile(managedDb),managedBytes);
        await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
        const adb=path.join(managedRoot,".teamforge-coordinator","generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
        const {verifyClosedDurableSessionCut}=await import("../../server/src/durable-session-store.mjs");
        const unchanged=await readFile(adb);
        const priorCut=(await readPrivateOfflineTransition(pin,options)).checkpoints;
        assert.deepEqual(verifyClosedDurableSessionCut(adb,first.baseline.descriptorHash,priorCut),priorCut);
        const different=structuredClone(priorCut);different[0].revision++;
        assert.throws(()=>verifyClosedDurableSessionCut(adb,first.baseline.descriptorHash,different),{code:"SCOPE_CONFLICT"});
        assert.throws(()=>verifyClosedDurableSessionCut(adb,prepared.descriptorHash,priorCut),{code:"SCOPE_CONFLICT"});
        await writeFile(adb+"-wal","occupied sidecar");
        assert.throws(()=>verifyClosedDurableSessionCut(adb,first.baseline.descriptorHash,priorCut),{code:"STORAGE_ERROR"});
        assert.equal(await readFile(adb+"-wal","utf8"),"occupied sidecar");
        await fs.unlink(adb+"-wal");
        assert.deepEqual(await readFile(adb),unchanged);
        const {DatabaseSync}=await import("node:sqlite");
        const {pathToFileURL}=await import("node:url");
        const readUri=pathToFileURL(adb);readUri.searchParams.set("mode","ro");readUri.searchParams.set("immutable","1");
        const db=new DatabaseSync(readUri.href,{readOnly:true});
        try{
          const rows=db.prepare("SELECT operation_id FROM operation_results WHERE project_id=? AND session_id=?").all(f.projectId,f.sessionId);
          assert.ok(rows.some(row=>row.operation_id==="kept-move"));
          assert.ok(rows.some(row=>row.operation_id==="after-private-candidate"));
        }finally{db.close();}
        if(finalAction==="close"||finalAction.startsWith("commit-")){
          const successor={confirmation:"START_REVIEWED_B_BLOCKED",pin,options};
          const receiptPath=path.join(directory,".offline-transition","closed-a.json");
          const receipt=await readFile(receiptPath);
          const tampered=JSON.parse(receipt);
          tampered.body.checkpoints[0].revision++;
          await writeFile(receiptPath,JSON.stringify(tampered));
          assert.equal((await host.startPrivateOfflineSuccessor(successor)).state,"needs_action");
          assert.equal(host.coordinatorHandle,null);
          await writeFile(receiptPath,receipt);
          assert.equal((await host.startPrivateOfflineSuccessor({...successor,confirmation:"PUBLISH"})).state,"needs_action");
          const contender=new TeamForgeProcessLifecycleManager({workspaceRoot});
          const oldArgs={host:"127.0.0.1",port:0,authToken:String(process.env.TEAMFORGE_AUTH_TOKEN??""),
            environment:(await hostCoordinatorEnvironment({managedRoot})).variables,requireOwnedStore:true,
            ownedProjectId:f.projectId,ownedProjectUuid:first.baseline.projectUuid,generationDescriptorHash:first.baseline.descriptorHash,resumeOwnedStore:true};
          oldArgs.environment.TEAMFORGE_DURABLE_SESSION_DB=adb;
          try{
            // Existing live A on another port must make B fail without ever
            // choosing a different generation. Its restart rotates authority
            // and must not be done in the successful B fixture, so test the lock
            // using a separate actual SQLite owner in the same old database.
            const {spawnSync}=await import("node:child_process");
            const storeURL=new URL("../../server/src/durable-session-store.mjs",import.meta.url).href;
            const tryWriter=()=>spawnSync(process.execPath,["--input-type=module","-e",
              'import {openDurableSessionStore} from '+JSON.stringify(storeURL)+';try{openDurableSessionStore({filePath:process.argv[1],existingOnly:true,generationDescriptorHash:process.argv[2]}).close();console.log("WROTE_OPEN")}catch(e){console.log(e.code,e.cause?.errcode);process.exitCode=23}',adb,first.baseline.descriptorHash],{encoding:"utf8",timeout:10000});
            const actual=await host.startPrivateOfflineSuccessor(successor);
            assert.equal(actual.state,"private_successor_started_blocked",JSON.stringify(actual.failure));
            assert.equal(actual.candidateDescriptorHash,prepared.descriptorHash);
            assert.equal(actual.commitPermitted,false);
            assert.equal(actual.editorResumePermitted,false);
            assert.equal(host.seedHandle,null);
            assert.equal(host.coordinatorHandle.owned,true);
            const health=await fetch('http://127.0.0.1:'+f.serverPort+'/health').then(r=>r.json());
            assert.equal(health.privateSuccessorBlocked,true);
            assert.equal(health.projectRegistries,0);
            assert.equal(health.sessions,0);
            const {recoverPrivateZeroWalGeneration}=await import("../../server/src/durable-session-store.mjs");
            assert.throws(()=>recoverPrivateZeroWalGeneration(managedDb,prepared.descriptorHash,{expectedBytes:managedBytes}),{code:"STORAGE_ERROR"});

            const rejected=async()=>{
              const socket=new WebSocket('ws://127.0.0.1:'+f.serverPort+'/ws',{headers:{Authorization:'Bearer '+String(process.env.TEAMFORGE_AUTH_TOKEN??"")}});
              let code;
              await new Promise((resolve,reject)=>{
                socket.once("unexpected-response",(_request,response)=>{code=response.statusCode;response.resume();socket.terminate();resolve();});
                socket.once("open",()=>{socket.terminate();reject(new Error("Private B accepted a websocket."));});
                socket.on("error",()=>{});
              });
              assert.equal(code,503);
            };
            await rejected();
            const blockedWrite=tryWriter();
            assert.equal(blockedWrite.status,23,"Another process must not open A while B holds the cut");
            assert.match(blockedWrite.stdout,/STORAGE_ERROR (5|6)\b/u);
            await assert.rejects(contender.ensureCoordinator(oldArgs),{code:"durable_store_busy"});
            await assert.rejects(contender.ensureCoordinator({host:"127.0.0.1",port:f.serverPort}),{code:"port_conflict"});
            assert.notEqual((await host.health()).state,"host_ready");
            assert.equal((await host.planHost({launchSettingsPath:f.launchPath})).state,"needs_action");
            assert.equal((await host.startPrivateOfflineSuccessor(successor)).state,"needs_action");
            assert.deepEqual(await readFile(publicPath),approved);
            assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
            await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
            // Graceful stop releases A and leaves exact empty B eligible
            // for a second blocked start. A kill is different: SQLite can
            // leave sidecars, which are not silently removed or treated as clean.
            assert.equal((await host.stop()).state,"idle");
            assert.deepEqual(await readFile(adb),unchanged);
            assert.equal(tryWriter().status,0);
            assert.deepEqual(await readFile(adb),unchanged);
            const restarted=await host.startPrivateOfflineSuccessor(successor);
            assert.equal(restarted.state,"private_successor_started_blocked",JSON.stringify(restarted.failure));
            await rejected();
            const bChild=host.lifecycle.records.get(host.coordinatorHandle.handleId).child;
            const exited=once(bChild,"exit");bChild.kill("SIGKILL");await exited;
            assert.equal((await host.stop()).state,"idle");
            assert.deepEqual(await readFile(adb),unchanged);
            const filesBefore=await readdir(managedGeneration);
            const bytesBefore=await Promise.all(filesBefore.map(name=>readFile(path.join(managedGeneration,name))));
            console.log("B_CRASH_RETAINED_FILES",filesBefore.map((name,i)=>[name,bytesBefore[i].length]));
            const afterKill=await host.startPrivateOfflineSuccessor(successor);
            assert.equal(afterKill.state,"needs_action");
            assert.equal(afterKill.failure.rawCode,"STORAGE_ERROR");
            assert.deepEqual(await readdir(managedGeneration),filesBefore);
            assert.deepEqual(await Promise.all(filesBefore.map(name=>readFile(path.join(managedGeneration,name)))),bytesBefore);
            // Explicit recovery refuses a nonempty WAL without removing it,
            // then lets SQLite reconcile the exact zero-byte aftermath.
            const recovery={...successor,confirmation:"RECOVER_REVIEWED_B_BLOCKED"};
            const snapshotPrior=()=>Promise.all(["","-wal","-shm","-journal"].map(async suffix=>{
              try{return {suffix,bytes:await readFile(adb+suffix)};}
              catch(error){if(error.code==="ENOENT")return {suffix,bytes:null};throw error;}
            }));
            const priorBeforeRecovery=await snapshotPrior();
            const {acquireOwnedGenerationWriterFences}=await import("../src/owned-generation-writer-fence.mjs");
            const recoveryFence=await acquireOwnedGenerationWriterFences(managedRoot,[first.baseline.descriptorHash]);
            try{
              const busyRecovery=await host.startPrivateOfflineSuccessor(recovery);
              assert.equal(busyRecovery.state,"needs_action");
              assert.deepEqual(await snapshotPrior(),priorBeforeRecovery);
              assert.deepEqual(await readdir(managedGeneration),filesBefore);
              assert.deepEqual(await Promise.all(filesBefore.map(name=>readFile(path.join(managedGeneration,name)))),bytesBefore);
              assert.deepEqual(await readFile(publicPath),approved);
              await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
            }finally{await recoveryFence.close();}
            assert.equal((await host.stop()).state,"idle");
            // Explicit recovery is verification-only: a missing B store is
            // not restaged or recreated, and A is not cleaned on that refusal.
            for(const missing of [managedGeneration,managedDb,chunkPath]){
              // Keep the retained DB outside the generation so the missing
              // main-file case is distinct from an unexpected directory entry.
              const retained=path.join(root,"retained-recovery-"+randomUUID());
              await fs.rename(missing,retained);
              try{
                const refusedMissing=await host.startPrivateOfflineSuccessor(recovery);
                assert.equal(refusedMissing.state,"needs_action");
                await assert.rejects(fs.lstat(missing),{code:"ENOENT"});
                assert.deepEqual(await snapshotPrior(),priorBeforeRecovery);
                assert.deepEqual(await readFile(publicPath),approved);
                await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
              }finally{await fs.rename(retained,missing);}
              assert.equal((await host.stop()).state,"idle");
            }
            const wal=managedDb+"-wal";
            assert.equal((await readFile(wal)).length,0);
            await writeFile(wal,"unverified committed bytes");
            const rejectedWal=await host.startPrivateOfflineSuccessor(recovery);
            assert.equal(rejectedWal.state,"needs_action");
            assert.equal(await readFile(wal,"utf8"),"unverified committed bytes");
            assert.deepEqual(await snapshotPrior(),priorBeforeRecovery);
            assert.deepEqual(await readFile(publicPath),approved);
            await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
            await writeFile(wal,Buffer.alloc(0));
            assert.equal((await host.stop()).state,"idle");
            const recovered=await host.startPrivateOfflineSuccessor(recovery);
            assert.equal(recovered.state,"private_successor_started_blocked",JSON.stringify(recovered.failure));
            await rejected();
            assert.equal((await host.stop()).state,"idle");
            assert.deepEqual(await readFile(adb),unchanged);
            assert.deepEqual(await readFile(managedDb),managedBytes);
            assert.equal(tryWriter().status,0);
            assert.deepEqual(await readFile(publicPath),approved);
            assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
            console.log("PRIVATE_SUCCESSOR_ZERO_WAL: nonempty WAL refused unchanged; explicit empty-WAL recovery opens exact B blocked after kill");

            await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
            assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
            assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
            assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
            console.log("PRIVATE_SUCCESSOR_BLOCKED: actual B start, 503, A SQLite lease blocks other Host on separate port, graceful restart; SIGKILL releases A and preserves refused B sidecars, no publication");
            // Separate explicit commit, performed by the *same child* that
            // owns A's SQLite lease. Start blocked; committing only records
            // the exact signed B publication. The ordinary Host requires Stop
            // and then opens the approved B generation, never A in B's store.
            const crashAt=finalAction==="commit-pointer-kill"?publicPath:finalAction==="commit-source-kill"?sourceDescriptor:finalAction==="commit-route-kill"?stagedRoute:null;
            const originalFork=host.lifecycle.forkProcess;
            if(crashAt){
              const preload=path.join(root,"kill-after-publication-rename.mjs");
              const method=finalAction==="commit-route-kill"?"mkdir":"rename";
              await writeFile(preload,'import fs from "node:fs/promises";import {syncBuiltinESMExports} from "node:module";const method='+JSON.stringify(method)+';const original=fs[method];fs[method]=async(...args)=>{const result=await original(...args);const target=method==="mkdir"?args[0]:args[1];if(target==='+JSON.stringify(crashAt)+')process.kill(process.pid,"SIGKILL");return result;};syncBuiltinESMExports();');
              host.lifecycle.forkProcess=(modulePath,args,config)=>originalFork(modulePath,args,
                {...config,execArgv:[...(config.execArgv??[]),"--import",pathToFileURL(preload).href]});
            }
            const committing=await host.startPrivateOfflineSuccessor(successor);
            host.lifecycle.forkProcess=originalFork;
            assert.equal(committing.state,"private_successor_started_blocked",JSON.stringify(committing.failure));
            await rejected();
            const commit={...successor,confirmation:"COMMIT_REVIEWED_B"};
            assert.equal((await host.commitPrivateOfflineSuccessor(successor)).state,"needs_action");
            assert.equal((await host.commitPrivateOfflineSuccessor({...commit,options:{...options,expectedDescriptorHash:first.baseline.descriptorHash}})).state,"needs_action");
            assert.deepEqual(await readFile(publicPath),approved);
            const cc=host.lifecycle.records.get(host.coordinatorHandle.handleId).child;
            const result=await host.commitPrivateOfflineSuccessor(commit);
            if(crashAt){
              assert.equal(result.state,"needs_action",JSON.stringify(result));
              assert.equal(cc.signalCode,"SIGKILL");
              const crashedPointer=JSON.parse(await readFile(publicPath,"utf8"));
              assert.equal(crashedPointer.descriptorHash,prepared.descriptorHash);
              if(finalAction==="commit-pointer-kill")assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
              else assert.notDeepEqual(await readFile(sourceDescriptor),localDescriptor);
              if(finalAction==="commit-route-kill")assert.equal((await fs.lstat(stagedRoute)).isDirectory(),true);
              else await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
              assert.equal((await host.stop()).state,"idle");
              // Existing A must be rejected *before* opening its SQLite
              // store, even if a stale plan reaches the child after B's
              // durable decision. Existing crash aftermath is preserved.
              const snapshotA=async()=>Promise.all(["","-wal","-shm","-journal"].map(async suffix=>{
                try{return {suffix,bytes:await readFile(adb+suffix)};}
                catch(error){if(error.code==="ENOENT")return {suffix,bytes:null};throw error;}
              }));
              const interruptedA=await snapshotA();
              await assert.rejects(contender.ensureCoordinator(oldArgs),{code:"owner_metadata_mismatch"});
              await contender.stopAll();
              assert.deepEqual(await snapshotA(),interruptedA);
              if(finalAction!=="commit-route-kill"){
                const premature=await host.planHost({launchSettingsPath:f.launchPath});
                if(premature.state==="awaiting_publish_confirmation"){
                  const notReady=await host.commitHost({planId:premature.planId,reviewFingerprint:premature.reviewFingerprint,confirmation:"PUBLISH"});
                  assert.notEqual(notReady.state,"host_ready");
                }
                assert.equal((await host.stop()).state,"idle");
              }
              const partialSource=await readFile(sourceDescriptor);
              const unexpectedSource=JSON.parse(partialSource);
              unexpectedSource.descriptorHash="ab".repeat(32);unexpectedSource.manifestHash="ef".repeat(32);
              await writeFile(sourceDescriptor,JSON.stringify(unexpectedSource));
              const conflict=await host.reconcilePrivateOfflineSuccessor({...commit,confirmation:"RECONCILE_COMMITTED_B"});
              assert.equal(conflict.state,"needs_action");
              assert.deepEqual(JSON.parse(await readFile(sourceDescriptor,"utf8")),unexpectedSource);
              assert.equal(JSON.parse(await readFile(publicPath,"utf8")).descriptorHash,prepared.descriptorHash);
              await writeFile(sourceDescriptor,partialSource);
              assert.equal((await host.stop()).state,"idle");
              const reconcile={...commit,confirmation:"RECONCILE_COMMITTED_B"};
              if(finalAction!=="commit-route-kill"){
                const {acquireOwnedGenerationWriterFences}=await import("../src/owned-generation-writer-fence.mjs");
                const snapshotPair=async()=>Promise.all([adb,managedDb].flatMap(db=>["","-wal","-shm","-journal"].map(async suffix=>{
                  try{return {db,suffix,bytes:await readFile(db+suffix)};}
                  catch(error){if(error.code==="ENOENT")return {db,suffix,bytes:null};throw error;}
                })));
                const beforePair=await snapshotPair(),beforePointer=await readFile(publicPath);
                const assertUnchanged=async(before=beforePair)=>{
                  assert.deepEqual(await snapshotPair(),before);
                  assert.deepEqual(await readFile(publicPath),beforePointer);
                  assert.deepEqual(await readFile(sourceDescriptor),partialSource);
                  await assert.rejects(fs.lstat(stagedRoute),{code:"ENOENT"});
                };
                const fence=await acquireOwnedGenerationWriterFences(managedRoot,[first.baseline.descriptorHash]);
                try{
                  assert.equal((await host.reconcilePrivateOfflineSuccessor(reconcile)).state,"needs_action");
                  await assertUnchanged();
                }finally{await fence.close();}
                assert.equal((await host.stop()).state,"idle");
                // A valid A must remain byte-for-byte intact if B's WAL is
                // nonempty. Both immutable proofs precede any SQLite cleanup.
                const wal=managedDb+"-wal",original=beforePair.find(row=>row.db===managedDb&&row.suffix==="-wal").bytes;
                const unsafe=Buffer.from("nonempty B WAL refusal fixture");
                await writeFile(wal,unsafe);
                try{
                  const withUnsafe=await snapshotPair();
                  assert.equal((await host.reconcilePrivateOfflineSuccessor(reconcile)).state,"needs_action");
                  await assertUnchanged(withUnsafe);
                }finally{if(original===null)await fs.unlink(wal);else await writeFile(wal,original);}
                await assertUnchanged();
                assert.equal((await host.stop()).state,"idle");
              }
              const repaired=await host.reconcilePrivateOfflineSuccessor(reconcile);
              assert.equal(repaired.state,"private_successor_reconciled",JSON.stringify(repaired.failure));
              assert.equal(repaired.descriptorHash,prepared.descriptorHash);
              assert.equal(repaired.editorResumePermitted,false);
              console.log("PRIVATE_SUCCESSOR_COMMIT_CRASH_RECOVERED",finalAction,"exact B retained; no A rollback");
            }else{
              assert.equal(result.state,"private_successor_committed_blocked",JSON.stringify(result.failure));
              assert.equal(result.descriptorHash,prepared.descriptorHash);
              assert.equal(result.manifestHash,prepared.manifestHash);
              assert.equal(result.admissionBlocked,true);
              assert.equal(result.editorResumePermitted,false);
              await rejected();
              assert.notEqual((await host.health()).state,"host_ready");
              assert.equal((await host.commitPrivateOfflineSuccessor(commit)).state,"needs_action");
              assert.equal((await host.stop()).state,"idle");
            }
            const repeat=await host.reconcilePrivateOfflineSuccessor({...commit,confirmation:"RECONCILE_COMMITTED_B"});
            assert.equal(repeat.state,"private_successor_reconciled",JSON.stringify(repeat.failure));
            assert.equal(repeat.alreadyReconciled,true);
            const newPointer=JSON.parse(await readFile(publicPath,"utf8"));
            assert.equal(newPointer.descriptorHash,prepared.descriptorHash);
            assert.equal(newPointer.manifestHash,prepared.manifestHash);
            assert.equal(newPointer.baselineRevision,2);
            const {readUnityProjectDescriptor}=await import("../src/unity-project-descriptor.mjs");
            const sourceB=await readUnityProjectDescriptor(f.projectRoot,{explicitPath:sourceDescriptor,expectedProjectUuid:f.projectUuid,required:true});
            assert.equal(sourceB.descriptor.descriptorHash,prepared.descriptorHash);
            assert.equal((await fs.lstat(stagedRoute)).isDirectory(),true);
            assert.equal((await host.stop()).state,"idle");
            assert.deepEqual(await readFile(adb),unchanged);
            assert.deepEqual(await readFile(managedDb),managedBytes);
            await assert.rejects(contender.ensureCoordinator(oldArgs));
            await contender.stopAll();
            assert.deepEqual(await readFile(adb),unchanged);
            const planB=await host.planHost({launchSettingsPath:f.launchPath});
            assert.equal(planB.state,"awaiting_publish_confirmation",JSON.stringify(planB.failure));
            const readyB=await host.commitHost({planId:planB.planId,reviewFingerprint:planB.reviewFingerprint,
              confirmation:"PUBLISH",realtimeJoinCode:sessionJoinCode(f),requireRealtimeBootstrap:true});
            assert.equal(readyB.state,"host_ready",JSON.stringify(readyB.failure));
            assert.equal(readyB.baseline.descriptorHash,prepared.descriptorHash);
            assert.equal(readyB.baseline.revision,2);
            const freshGuest=new TeamForgeGuestOrchestrator();
            freshGuest.on("guestEvent",event=>{if(event.event==="trust")freshGuest.trust({challengeId:event.challengeId,approved:true});});
            const joinedB=await freshGuest.start({invite:readyB.bootstrapInvite,managedRoot:path.join(root,"GuestBManaged"),stateRoot:path.join(root,"GuestBLauncher")});
            assert.equal(joinedB.baselineRevision,2);
            assert.equal(await readFile(path.join(joinedB.activePath,"Assets","Host.txt"),"utf8"),"B saved content\n");
            assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
            assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
            assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
            if(activationProbe){
              const updateGuest=async approvedUpdate=>{
                const g=new TeamForgeGuestOrchestrator();
                let reviews=0;
                g.on("guestEvent",event=>{
                  if(event.event==="project_update_review"){
                    reviews++;
                    assert.equal(event.currentRevision,1);
                    assert.equal(event.proposedRevision,2);
                    assert.equal(event.currentManifestHash,first.baseline.manifestHash);
                    assert.equal(event.proposedManifestHash,prepared.manifestHash);
                    assert.equal(event.savedWork.differentOnBoth,1);
                    assert.deepEqual(g.reviewProjectUpdate({challengeId:event.challengeId,approved:approvedUpdate}),
                      {accepted:true,approved:approvedUpdate});
                  }
                });
                const task=g.start({invite:readyB.bootstrapInvite,managedRoot:guestRoot,stateRoot,reviewProjectUpdate:true});
                if(!approvedUpdate){
                  await assert.rejects(task,{code:"project_update_declined"});
                  assert.equal(reviews,1);
                  return null;
                }
                const updated=await task;
                assert.equal(reviews,1);
                return updated;
              };
              await updateGuest(false);
              assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
              assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
              const updated=await updateGuest(true);
              assert.equal(updated.baselineRevision,2);
              const handoffBytes=await readFile(updated.handoffPath);
              assert.equal(createHash("sha256").update(handoffBytes).digest("hex"),updated.handoffSha256);
              const handoff=JSON.parse(handoffBytes);
              assert.equal(handoff.descriptorHash,prepared.descriptorHash);
              assert.equal(handoff.manifestHash,prepared.manifestHash);
              assert.equal(await readFile(path.join(updated.activePath,"Assets","Host.txt"),"utf8"),"B saved content\n");
              activationProbe.stdin.end(JSON.stringify(updated)+"\n");
              await expectActivation("A_SUPERSEDED");
              await expectActivation("B_STARTED_ONCE_A_OFFLINE_PRESERVED");
              assert.equal(await boundedActivation(activationExit,"exit"),0);
              assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
              assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
              assert.deepEqual(await readFile(adb),unchanged);
              console.log("PRIVATE_RECOVERED_B_CORE_CROSS: real interrupted B, staged Guest reviewed decline then approval, stale A launch refused, offline A and B child passed");
            }
            const bEditor=await durableEditor(f);
            assert.notEqual(bEditor.ack.authorityEpoch,priorEpoch);
            // B begins fresh, not with A's retained edit/checkpoint.
            const bSnapshot=await bEditor.snapshot("hierarchy_snapshot");
            assert.equal(bSnapshot.objects.length,0);
            const bMove=await confirmUnsavedHostMove(bEditor);
            assert.ok(bMove);
            // Announced old A peers can reconnect for instructions, but
            // cannot acquire realtime write authority inside approved B.
            const retired=await loadStoredPublication({managedRoot,projectId:f.projectId,projectUuid:f.projectUuid,
              descriptorHash:first.baseline.descriptorHash,manifestHash:first.baseline.manifestHash,requireApproved:false});
            const stalePeer=await durableEditor(f,"stale-a-editor");
            const {projectId:oldProjectId,descriptorSchemaVersion:oldSchemaVersion,...retiredWire}=retired.descriptor;
            const announceResult=await stalePeer.request("project_peer_announce",{...retiredWire,userId:"stale-a-editor",
              completeBaseline:false,availableChunkCount:0,totalChunkCount:1,endpoint:"http://127.0.0.1:5091/teamforge-transfer/v1",
              transferToken:randomUUID().replaceAll("-", ""),ownerProofSignature:""});
            assert.ok(["project_peer_joined","project_peer_updated","project_sync_required"].includes(announceResult.type),JSON.stringify(announceResult));
            const sync=announceResult.type==="project_sync_required"?announceResult:await stalePeer.snapshot("project_sync_required");
            assert.equal(sync.reason,"baseline_outdated");
            const staleLock=await stalePeer.request("lock_request",{userId:"stale-a-editor",sceneId:FIXTURE_SCENE_GUID,
              authorityEpoch:stalePeer.ack.authorityEpoch,objectId:`GlobalObjectId_V1-2-${FIXTURE_SCENE_GUID}-10-0`});
            assert.equal(staleLock.code,"project_sync_required");
            stalePeer.socket.close();
            bEditor.socket.close();
            assert.equal((await host.stop()).state,"idle");
            assert.deepEqual(await readFile(adb),unchanged);
            const updatedB=await readFile(managedDb);
            assert.notDeepEqual(updatedB,managedBytes);
            const postEditRecovery=await host.reconcilePrivateOfflineSuccessor({...commit,confirmation:"RECONCILE_COMMITTED_B"});
            assert.equal(postEditRecovery.alreadyReconciled,true,JSON.stringify(postEditRecovery.failure));
            assert.deepEqual(await readFile(managedDb),updatedB);
            assert.deepEqual(await readFile(adb),unchanged);
            console.log("PRIVATE_SUCCESSOR_COMMIT: exact B pointer/source/route, actual normal Host B, signed Guest download, fresh B edit; announced stale A lock refused; A DB and two Guest edits preserved");

          }finally{await contender.stopAll();}
        }
        console.log("CONTROLLED_A_CLOSE",finalAction,"real exit, A receipts and Guest edits remain",(finalAction==="close"||finalAction.startsWith("commit-"))?"followed by explicit B commit fixture":"B unapproved");
        return;
      }
      const movedPrivate=path.join(directory,".offline-transition","fixture-original-generation");
      await fs.rename(generationDirectory,movedPrivate);
      await mkdir(generationDirectory,{mode:0o700});
      const wrongStore=openDurableSessionStore({filePath:generationDb,generationDescriptorHash:first.baseline.descriptorHash});
      wrongStore.close();
      const wrongBytes=await readFile(generationDb);
      const wrongGeneration=await host.preparePrivateOfflineTransition(request);
      assert.equal(wrongGeneration.state,"needs_action");
      assert.equal(wrongGeneration.failure.rawCode,"private_generation_conflict");
      assert.deepEqual(await readFile(generationDb),wrongBytes);
      assert.equal((await host.health()).state,"host_ready");
      await fs.rename(generationDirectory,path.join(directory,".offline-transition","fixture-wrong-generation"));
      await fs.rename(movedPrivate,generationDirectory);
      console.log("PRIVATE_B_DATABASE_CRASH: exact empty B binding preserved, wrong generation refused, no A pointer update");
      const altered=JSON.parse(retained);altered.body.checkpoints[0].revision++;
      await writeFile(intentPath,JSON.stringify(altered));
      await assert.rejects(readPrivateOfflineTransition(pin,options),{code:"private_transition_intent_conflict"});
      const refusedIntent=await host.preparePrivateOfflineTransition(request);
      assert.equal(refusedIntent.state,"needs_action");
      assert.equal(refusedIntent.failure.rawCode,"private_transition_intent_conflict");
      assert.equal((await host.health()).state,"host_ready");
      await writeFile(intentPath,retained);
      assert.deepEqual(await readFile(publicPath),approved);
      assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
      assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      assert.equal(await readFile(edit2,"utf8"),"Different Guest A edit");
      assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
      const candidateRoute=path.join(f.projectRoot,"TeamForgeProjects",".teamforge-coordinator",
        "generation-routes",f.projectUuid,prepared.descriptorHash);
      await assert.rejects(fs.lstat(candidateRoute),{code:"ENOENT"});
      assert.equal((await host.health()).baseline.revision,1);
      console.log("PRIVATE_INTENT_CRASH: before rename absent, after rename exact signed record, live fresh cut reused bytes; tampering refused and A retained");
      // A later save during the actual fenced interval must invalidate the
      // observed B and still restore the exact A Seed before reporting failure.
      const changeDuringPause=t.mock.method(host.lifecycle,"prepareCoordinatorOfflinePause",async (...args)=>{
        const cut=await actualPrepare(...args);
        await writeFile(source,"Source changed during A pause\n");
        return cut;
      });
      const staleCut=await host.observePrivateOfflineCut(request);
      changeDuringPause.mock.restore();
      assert.equal(staleCut.state,"needs_action");
      assert.equal(staleCut.failure.rawCode,"checkpoint_source_differs");
      assert.equal((await host.health()).state,"host_ready");
      await writeFile(source,"B saved content\n");
      // A health started with a live old Seed must not return stale Ready
      // after a review retires that Seed, even if the old reply was valid.
      let enterHealth,releaseHealth;
      const healthEntered=new Promise(r=>enterHealth=r), healthGate=new Promise(r=>releaseHealth=r);
      const originalStatus=host.lifecycle.seedStatus.bind(host.lifecycle);
      let firstStatus=true;
      const delayedStatus=t.mock.method(host.lifecycle,"seedStatus",async (...args)=>{
        const value=await originalStatus(...args);
        if(firstStatus){firstStatus=false;enterHealth();await healthGate;}
        return value;
      });
      const oldHealth=host.health();
      await healthEntered;
      // Simulate a single genuinely lost PREPARED IPC reply after the actual
      // child installed its fence. The manager already knows its random token.
      const record=host.lifecycle.records.get(host.coordinatorHandle.handleId);
      const originalEmit=record.child.emit;
      let didLose, observedToken, cancelledLostCut=false;
      const lost=new Promise(r=>didLose=r);
      const dropReply=t.mock.method(record.child,"emit",function(event,...args){
        if(event==="message"&&args[0]?.type==="private_pause_prepared"&&!observedToken){
          observedToken=args[0].pause.token;
          didLose();
          return true;
        }
        if(event==="message"&&args[0]?.type==="private_pause_cancelled"&&args[0].cancelled===true)
          cancelledLostCut=true;
        return originalEmit.call(this,event,...args);
      });
      const lostCut=host.observePrivateOfflineCut(request);
      try {
        await lost;
        const refused=await durableEditor(f,"lost-ack-during-cut");
        assert.equal(refused.ack.code,"private_project_paused");
        refused.socket.close();
        releaseHealth();
        assert.equal((await oldHealth).state,"needs_action");
        const result=await lostCut;
        assert.equal(result.state,"needs_action");
        assert.equal(result.failure.rawCode,"private_pause_ipc_timeout");
        assert.equal(cancelledLostCut,true,"the actual owned child confirmed cancellation of the lost-ACK cut");
        assert.equal((await host.health()).state,"host_ready",
          "own token cancellation after lost prepare ACK must restore A before TTL");
      } finally {releaseHealth();dropReply.mock.restore();delayedStatus.mock.restore();}
      editor=await durableEditor(f);
      assert.equal(editor.ack.authorityEpoch,priorEpoch);
      assert.equal(editor.ack.durableSessionId,priorLineage);
      assert.deepEqual((await editor.snapshot("hierarchy_snapshot")).objects[0].localPosition,{x:21,y:22,z:23});
      assert.deepEqual(await readFile(publicPath),approved);
      assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
      console.log("ACTUAL_HOST_OFFLINE_CUT: active Editor refused; owned A Seed restarted, same Coordinator epoch/revision and Guest work retained");
      await writeFile(source,"C saved content after B\n");
      await assert.rejects(reviewPrivateHostReadiness(pin,options,hostProof),{code:"checkpoint_source_differs"});
      await assert.rejects(readPrivateOfflineTransition(pin,options),{code:"checkpoint_source_differs"});
      await assert.rejects(stagePrivateManagedDraft(pin,options),{code:"checkpoint_source_differs"});
      await assert.rejects(createPrivateHostReadinessRound(pin,options,expectedRoster),{code:"checkpoint_source_differs"});
      await assert.rejects(checkPrivateHostCheckpoint(pin,options),{code:"checkpoint_source_differs"});
      await assert.rejects(reviewPrivateHostCheckpoint(pin,options),{code:"checkpoint_source_differs"});
      assert.deepEqual(await readPrivateHostCheckpoint(pin,options),prepared);
      await assert.rejects(exportPrivateHostCheckpoint(pin,{...options,bundleRoot:path.join(root,"StaleB")}),
        {code:"checkpoint_source_differs"});
      assert.deepEqual(await readFile(guestPointer),guestPointerBefore);
      assert.equal(await readFile(guestEdit,"utf8"),"Guest unpublished A");
      assert.equal(await readFile(stagedAsset,"utf8"),"B saved content\n");
      // A local readiness result may still be true after a later Host save;
      // it is never permission to commit the now-stale Host transition.
      assert.equal((await inspectPrivateGuestCandidate({...stagingRequest,projectId:f.projectId,projectUuid:f.projectUuid,stageId:staged.stageId})).commitPermitted,false);
      assert.deepEqual(await readFile(publicPath),approved);
      assert.deepEqual(await readFile(sourceDescriptor),localDescriptor);
      witness=await durableEditor(f,"witness");
      assert.equal(witness.ack.durableSessionId,editor.ack.durableSessionId);
      assert.equal(witness.ack.authorityEpoch,editor.ack.authorityEpoch);
      assert.equal((await witness.snapshot("project_registry_snapshot")).baseline.descriptorHash,first.baseline.descriptorHash);
      const h=await witness.snapshot("hierarchy_snapshot");
      assert.equal(h.serverRevision,moved.serverRevision);
      assert.deepEqual(h.objects[0].localPosition,{x:21,y:22,z:23});
      // A newer actual committed edit invalidates the persisted cut even
      // when B saved bytes and the original signed round again match.
      await writeFile(source,"B saved content\n");
      assert.equal((await editor.request("lock_request",target)).type,"lock_granted");
      const later=await editor.request("transform_update",{...target,operationId:"after-intent",
        baseRevision:moved.serverRevision,localPosition:{x:31,y:32,z:33},
        localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
      assert.equal(later.type,"transform_applied",JSON.stringify(later));
      await Promise.all([editor.socket,witness.socket].map(socket=>new Promise(resolve=>{
        socket.once("close",resolve);socket.close();
      })));
      const differentCut=await host.preparePrivateOfflineTransition(request);
      assert.equal(differentCut.state,"needs_action");
      assert.equal(differentCut.failure.rawCode,"private_transition_intent_conflict");
      assert.deepEqual(await readFile(intentPath),retained);
      const finalWitness=await durableEditor(f,"after-intent-witness");
      assert.deepEqual((await finalWitness.snapshot("hierarchy_snapshot")).objects[0].localPosition,{x:31,y:32,z:33});
      finalWitness.socket.close();
      await writeFile(source,"C saved content after B\n");
      assert.equal((await host.stop()).state,"idle");
      const dbPath=path.join(f.projectRoot,"TeamForgeProjects",".teamforge-coordinator","generations",first.baseline.descriptorHash,"durable-sessions.sqlite");
      const {DatabaseSync}=await import("node:sqlite");
      const db=new DatabaseSync(dbPath,{readOnly:true});
      try {
        const rows=db.prepare("SELECT operation_id FROM operation_results WHERE project_id=? AND session_id=?").all(f.projectId,f.sessionId);
        assert.ok(rows.some(row=>row.operation_id==="kept-move"));
        assert.ok(rows.some(row=>row.operation_id==="after-private-candidate"));
        assert.ok(rows.some(row=>row.operation_id==="after-intent"));
      } finally {db.close();}
      console.log("LIVE_PRIVATE_CHECKPOINT: A authority and two receipts retained; signed B staged in inactive Guest; Guest A edit retained; C save rejects B export");
    } finally {
      if(activationProbe?.pid && activationProbe.exitCode===null && activationProbe.signalCode===null){
        const stopped=once(activationProbe,"exit");
        if(activationProbe.kill()) await stopped.catch(()=>{});
      }
      publisher?.close();editor?.socket.close();witness?.socket.close();
      await host.stop().catch(()=>{});
      if(previousDatabase===undefined)delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
      else process.env.TEAMFORGE_DURABLE_SESSION_DB=previousDatabase;
      await cleanup(root);
    }
  });

// Exercise ordinary Git tools rather than approximating a branch switch with
// a single write. Never use the developer's repository or Git configuration.
async function fixtureGit(cwd, ...args) {
  const { stdout } = await promisify(execFile)("git", [
    "-c", "core.hooksPath=" + path.join(cwd, "unused-hooks"),
    "-c", "commit.gpgsign=false", "-c", "user.name=Fixture",
    "-c", "user.email=fixture@example.invalid", ...args,
  ], { cwd, env: { ...process.env, GIT_CONFIG_NOSYSTEM: "1", GIT_CONFIG_GLOBAL: process.platform === "win32" ? "NUL" : "/dev/null" },
    timeout: 15_000, maxBuffer: 131_072 });
  return stdout.trim();
}

test("ordinary Git branch switch after Host review requires fresh approval and preserves staged/local edits", async t => {
  const root = await temporaryRoot("teamforge-native-git-");
  const runner = new TeamForgeHostOrchestrator({ workspaceRoot });
  try {
    try { await fixtureGit(root, "--version"); }
    catch (error) { if (error.code === "ENOENT") return t.skip("Git not installed"); throw error; }
    const f = await hostFixture(root);
    const g = (...args) => fixtureGit(f.projectRoot, ...args);
    const asset = name => path.join(f.projectRoot, "Assets", name);
    await writeFile(path.join(f.projectRoot, ".gitignore"), "/TeamForgeProjects/\n/ProjectSettings/TeamForgeProject.json\n/teamforge-project-peer.launch.json\n/Assets/Local.txt\n");
    await g("init", "-b", "original");
    await g("add", "Assets", "Packages", "ProjectSettings/ProjectVersion.txt", ".gitignore");
    await g("commit", "-m", "Original project");
    const originalCommit = await g("rev-parse", "HEAD");
    await g("switch", "-c", "candidate");
    await writeFile(asset("Host.txt"), "candidate branch bytes\n");
    await g("add", "Assets/Host.txt");
    await g("commit", "-m", "Candidate project");
    const candidateCommit = await g("rev-parse", "HEAD");
    await g("switch", "original");
    await writeFile(asset("Local.txt"), "ordinary ignored local asset\n");
    await writeFile(asset("Staged.txt"), "staged local asset\n");
    await g("add", "Assets/Staged.txt");
    const fingerprint = async () => [await g("rev-parse", "HEAD"), await g("status", "--porcelain=v1", "--untracked-files=all"),
      await g("diff", "--cached", "--binary"), await g("diff", "--binary")];
    const before = await fingerprint();
    const first = await runner.planHost({ launchSettingsPath: f.launchPath });
    assert.equal(first.state, "awaiting_publish_confirmation", JSON.stringify(first.failure));
    assert.ok(first.review.addedPreview.includes("Assets/Local.txt"));
    assert.ok(first.review.addedPreview.includes("Assets/Staged.txt"));
    assert.deepEqual(await fingerprint(), before);
    assert.equal(before[0], originalCommit);
    await g("switch", "candidate"); // Git carries nonconflicting staged and ignored edits.
    const switched = await fingerprint();
    assert.equal(switched[0], candidateCommit);
    const result = await runner.commitHost({planId:first.planId, reviewFingerprint:first.reviewFingerprint, confirmation:"PUBLISH"});
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.kind, "source_changed");
    assert.equal(result.failure.action, "review_source_and_replan");
    assert.equal(runner.coordinatorHandle, null);
    assert.equal(runner.seedHandle, null);
    assert.deepEqual(await fingerprint(), switched);
    assert.equal(await readFile(asset("Host.txt"), "utf8"), "candidate branch bytes\n");
    assert.equal(await readFile(asset("Local.txt"), "utf8"), "ordinary ignored local asset\n");
    assert.equal(await readFile(asset("Staged.txt"), "utf8"), "staged local asset\n");
    const engine = new ProjectPeerEngine({ managedRoot:path.join(f.projectRoot,"TeamForgeProjects") });
    assert.equal(await engine.publishedBaseline(f.projectUuid), null);
    const fresh = await runner.planHost({launchSettingsPath:f.launchPath});
    assert.equal(fresh.state, "awaiting_publish_confirmation");
    assert.notEqual(fresh.reviewFingerprint, first.reviewFingerprint);
    assert.deepEqual(await fingerprint(), switched);
    const ready = await runner.commitHost({planId:fresh.planId, reviewFingerprint:fresh.reviewFingerprint, confirmation:"PUBLISH",
      preferredSeedPort:await unusedPort(), realtimeJoinCode:sessionJoinCode(f), requireRealtimeBootstrap:true});
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
    assert.equal(ready.baseline.revision, 1);
    const publication = await engine.loadPublication({projectId:f.projectId,projectUuid:f.projectUuid,
      manifestHash:ready.baseline.manifestHash,descriptorHash:ready.baseline.descriptorHash,requireApproved:true});
    for (const name of ["Host.txt", "Local.txt", "Staged.txt"]) {
      const file = publication.manifest.files.find(e=>e.path==="Assets/"+name);
      assert.ok(file, name);
      const bytes = Buffer.concat(await Promise.all(file.chunks.map(c=>publication.store.read(c.hash,c.size))));
      assert.deepEqual(bytes, await readFile(asset(name)));
    }
    assert.deepEqual(await fingerprint(), switched);
    assert.equal((await runner.stop()).state, "idle");
  } finally { await runner.stop().catch(() => {}); await cleanup(root); }
});

test("ordinary Git ignored Unity Assets remain reviewable while nested repository/worktree metadata is omitted", async t => {
  const root = await temporaryRoot("teamforge-native-git-manifest-");
  try {
    try { await fixtureGit(root, "--version"); }
    catch (error) { if (error.code === "ENOENT") return t.skip("Git not installed"); throw error; }
    const project = path.join(root, "project");
    await createUnityProject(project, {
      assetFiles: {"Assets/Tracked.txt":"tracked", "Assets/Tracked.txt.meta":"guid: aa1234567890abcdef1234567890abcd\n"},
    });
    await writeFile(path.join(project, ".gitignore"), "/Assets/Ignored.txt\n/Assets/Ignored.txt.meta\n/Packages/com.fixture.direct/\n/Packages/com.fixture.linked/\n");
    const g = (...args) => fixtureGit(project, ...args);
    await g("init", "-b", "main");
    await g("add", "Assets", "Packages", "ProjectSettings", ".gitignore");
    await g("commit", "-m", "Project");
    await writeFile(path.join(project, "Assets/Ignored.txt"), "saved ordinary ignored Asset");
    await writeFile(path.join(project, "Assets/Ignored.txt.meta"), "guid: bb1234567890abcdef1234567890abcd\n");
    assert.equal(await g("check-ignore", "Assets/Ignored.txt"), "Assets/Ignored.txt");
    const direct = path.join(project, "Packages/com.fixture.direct");
    await mkdir(direct);
    await writeFile(path.join(direct,"package.json"), JSON.stringify({name:"com.fixture.direct",version:"1.0.0"}));
    await writeFile(path.join(direct,"Runtime.cs"), "class DirectFixture {}\n");
    await fixtureGit(direct, "init", "-b", "main");
    await fixtureGit(direct, "add", ".");
    await fixtureGit(direct, "commit", "-m", "Embedded package");
    const origin = path.join(root,"local-package");
    const linked = path.join(project,"Packages/com.fixture.linked");
    await mkdir(origin);
    await writeFile(path.join(origin,"package.json"), JSON.stringify({name:"com.fixture.linked",version:"1.0.0"}));
    await writeFile(path.join(origin,"Runtime.cs"), "class LinkedFixture {}\n");
    await fixtureGit(origin, "init", "-b", "main");
    await fixtureGit(origin, "add", ".");
    await fixtureGit(origin, "commit", "-m", "Local package");
    await fixtureGit(origin, "worktree", "add", "--detach", linked, "HEAD");
    const pointer = await readFile(path.join(linked,".git"));
    assert.match(pointer.toString("utf8"), /^gitdir: /);
    const statusBefore = await g("status", "--porcelain=v1", "--untracked-files=all");
    const directBefore = await fixtureGit(direct,"rev-parse","HEAD");
    const linkedBefore = await fixtureGit(linked,"rev-parse","HEAD");
    const store = new ChunkStore(path.join(root,"chunks"));
    const {manifest} = await buildManifest({projectRoot:project, projectUuid:randomUUID(), baselineRevision:1, store});
    const files = new Map(manifest.files.map(file => [file.path,file]));
    for (const name of ["Assets/Tracked.txt","Assets/Tracked.txt.meta","Assets/Ignored.txt","Assets/Ignored.txt.meta",
      "Packages/com.fixture.direct/package.json","Packages/com.fixture.direct/Runtime.cs",
      "Packages/com.fixture.linked/package.json","Packages/com.fixture.linked/Runtime.cs"]) {
      const entry = files.get(name);
      assert.ok(entry, name);
      const bytes = Buffer.concat(await Promise.all(entry.chunks.map(c => store.read(c.hash,c.size))));
      assert.deepEqual(bytes, await readFile(path.join(project,...name.split("/"))), name);
    }
    assert.equal([...files.keys()].some(name=>name.split("/").some(p=>p.toLowerCase()===".git")),false);
    assert.equal(files.has(".gitignore"),false);
    assert.equal(await g("status","--porcelain=v1","--untracked-files=all"),statusBefore);
    assert.equal(await fixtureGit(direct,"rev-parse","HEAD"),directBefore);
    assert.equal(await fixtureGit(linked,"rev-parse","HEAD"),linkedBefore);
    assert.deepEqual(await readFile(path.join(linked,".git")),pointer);
  } finally { await cleanup(root); }
});
