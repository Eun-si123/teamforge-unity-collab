import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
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
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { endpointWithAdvertisedHost, ProjectPeerEngine } from "../src/project-peer.mjs";
import { validateBootstrapInvite } from "../src/bootstrap-invite.mjs";
import { validateInvite } from "../src/invite.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const workspaceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");

async function unusedPort() {
  const server = net.createServer();
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  const port = server.address().port;
  await new Promise((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
  return port;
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
    assert.equal(firstReady.state, "host_ready");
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
    const plan = await orchestrator.planHost({ launchSettingsPath: fixture.launchPath });
    const ready = await orchestrator.commitHost({
      planId: plan.planId, reviewFingerprint: plan.reviewFingerprint, confirmation: "PUBLISH",
      realtimeJoinCode: sessionJoinCode(fixture), requireRealtimeBootstrap: true,
    });
    assert.equal(ready.state, "host_ready", JSON.stringify(ready.failure));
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
        info.size = 64n * 1024n * 1024n * 1024n;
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

async function durableEditor(fixture, userId = "host-editor") {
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
    userColor: "#AABBCC", supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsProjectTransfer: true, supportsDurableSessionRecovery: true, supportsComponentPropertySync: true,
    supportsComponentStructureSync: true, supportsPrimitiveTemplateSync: true,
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
    // changed Baseline. This is the refusal the Host-owned archive resolves.
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    process.env.TEAMFORGE_DURABLE_SESSION_DB = database;
    const blocked = await commit();
    assert.equal(blocked.state, "needs_action");
    assert.match(JSON.stringify(blocked), /durable_checkpoint_required/u);
    delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    assert.equal((await orchestrator.stop()).state, "idle");

    const republished = await commit();
    assert.equal(republished.state, "host_ready", JSON.stringify(republished.failure));
    assert.equal(republished.previousSessionArchived, true);
    assert(republished.baseline.revision > first.baseline.revision);
    const archive = path.join(path.dirname(path.dirname(database)), "archived-sessions");
    const archives = await readdir(archive);
    assert.equal(archives.length, 1);
    const [archived] = archives;
    const archivedPath = path.join(archive, archived, path.basename(database));
    const { DatabaseSync } = await import("node:sqlite");
    const archiveDb = new DatabaseSync(archivedPath, { readOnly: true });
    try {
      const receipt = archiveDb.prepare(`SELECT revision, user_id, result_json FROM operation_results
        WHERE project_id = ? AND session_id = ? AND project_uuid = ? AND epoch = ? AND operation_id = ?`)
        .get(fixture.projectId, fixture.sessionId, fixture.projectUuid, author.ack.authorityEpoch, "durable-host-edit");
      assert.equal(receipt.revision, edit.serverRevision);
      assert.equal(receipt.user_id, "guest-author");
      const result = JSON.parse(receipt.result_json);
      assert.equal(result.type, "transform_applied");
      assert.equal(result.objectId, objectId);
      assert.deepEqual(result.localPosition, localPosition);
      const checkpoint = archiveDb.prepare(`SELECT revision, checkpoint_json FROM session_checkpoints
        WHERE project_id = ? AND session_id = ? AND project_uuid = ?`)
        .get(fixture.projectId, fixture.sessionId, fixture.projectUuid);
      assert.equal(checkpoint.revision, edit.serverRevision);
      const stored = JSON.parse(checkpoint.checkpoint_json);
      assert.equal(stored.lineageId, editor.ack.durableSessionId);
      const retained = stored.realtime.transforms.find(row => row.objectId === objectId);
      assert.equal(retained.operationId, "durable-host-edit");
      assert.equal(retained.serverRevision, edit.serverRevision);
      assert.deepEqual(retained.localPosition, localPosition);
    } finally {
      archiveDb.close();
    }

    fresh = await durableEditor(fixture, "fresh-guest");
    assert.equal(fresh.ack.type, "hello_ack", JSON.stringify(fresh.ack));
    assert.notEqual(fresh.ack.durableSessionId, guest.ack.durableSessionId);
    const nextRegistry = await fresh.snapshot("project_registry_snapshot");
    assert.equal(nextRegistry.baseline.descriptorHash, republished.baseline.descriptorHash);
    assert.equal(nextRegistry.baseline.manifestHash, republished.baseline.manifestHash);
    const nextHierarchy = await fresh.snapshot("hierarchy_snapshot");
    assert.equal(nextHierarchy.serverRevision, 0);
    assert.equal(nextHierarchy.objects.some(row => row.objectId === objectId), false);
    const engine = new ProjectPeerEngine({ managedRoot: path.join(fixture.projectRoot, "TeamForgeProjects") });
    const published = await engine.loadPublication({
      projectId: fixture.projectId, descriptorHash: republished.baseline.descriptorHash,
      manifestHash: republished.baseline.manifestHash, requireApproved: true,
    });
    const scene = published.manifest.files.find(file => file.path === "Assets/Scene.unity");
    const asset = published.manifest.files.find(file => file.path === "Assets/Host.txt");
    assert.equal(scene.fileHash, createHash("sha256").update(expectedScene).digest("hex"));
    assert.equal(asset.fileHash, createHash("sha256").update(unrelatedSavedAsset).digest("hex"));
    const recipient = new ProjectPeerEngine({ managedRoot: path.join(root, "fresh-guest-projects") });
    const downloaded = await recipient.syncFromSnapshot({
      projectId: fixture.projectId, sessionId: fixture.sessionId,
      snapshot: nextRegistry, trustApproval: async () => true, requireLaunchableProject: true,
    });
    try {
      assert.equal(await readFile(path.join(downloaded.activation.activePath, "Assets", "Scene.unity"), "utf8"), expectedScene);
      assert.equal(await readFile(path.join(downloaded.activation.activePath, "Assets", "Host.txt"), "utf8"),
        unrelatedSavedAsset);
    } finally {
      await downloaded.partialServer.stop();
    }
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
  test(`default durable Host can publish a changed Baseline after a confirmed Session (${label})`,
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const before = await readFile(database);
    const archiveRoot = path.join(path.dirname(path.dirname(database)), "archived-sessions");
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const before = await readFile(database);
    const archiveRoot = path.join(path.dirname(path.dirname(database)), "archived-sessions");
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

test("Host rejects a changed reviewed Project descriptor before archiving the prior Session", { timeout: 120_000 }, async () => {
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const originalDatabase = await readFile(database);
    const archiveRoot = path.join(path.dirname(path.dirname(database)), "archived-sessions");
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
    assert.equal(await readFile(descriptor, "utf8"), after);

    assert.equal((await orchestrator.stop()).state, "idle");
    const next = await commit(await plan());
    assert.equal(next.state, "host_ready", JSON.stringify(next.failure));
    assert.equal(next.previousSessionArchived, true);
    assert.equal(next.baseline.revision, first.baseline.revision + 1);
  } finally {
    await orchestrator.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host rejects unusable Coordinator settings before archiving, then accepts a valid alternate route", { timeout: 120_000 }, async () => {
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const archive = path.join(path.dirname(path.dirname(database)), "archived-sessions");
    const before = await readFile(database);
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
    }
    const retry = await publish({ realtimePath: "health/realtime" });
    assert.equal(retry.state, "host_ready", JSON.stringify(retry.failure));
    assert.equal(retry.previousSessionArchived, true);
    assert.equal(retry.baseline.revision, first.baseline.revision + 1);
    const archives = await readdir(archive);
    assert.equal(archives.length, 1);
    assert.deepEqual(await readFile(path.join(archive, archives[0], path.basename(database))), before);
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
    const archiveRoot = path.join(path.dirname(path.dirname(database)), "archived-sessions");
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
      assert.match(failed.failure.message, /not archived/u);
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
    // still prevent archiving, even if the endpoint was free at confirmation.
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

test("Host never archives a Session directory that appeared or was replaced during the final source scan", async () => {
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
    await writeFile(path.join(fixture.projectRoot, "Assets", "Host.txt"), "candidate");
    for (const mode of ["appeared", "replaced"]) {
      const prior = path.join(root, mode);
      if (mode === "appeared") await fs.rename(sessions, prior);
      const review = await plan();
      assert.equal(review.state, "awaiting_publish_confirmation", JSON.stringify(review.failure));
      const publication = host.plans.get(review.planId).publication;
      const recheck = publication.assertSourceUnchanged;
      publication.assertSourceUnchanged = async () => {
        await recheck();
        if (mode === "replaced") await fs.rename(sessions, prior);
        await mkdir(sessions);
        await writeFile(database, mode);
      };
      const failed = await commit(review);
      assert.equal(failed.state, "needs_action");
      assert.equal(failed.failure.rawCode, "lifecycle_identity_mismatch");
      assert.equal(failed.failure.previousSessionArchived, undefined);
      assert.equal(await readFile(database, "utf8"), mode);
      await assert.rejects(readdir(archiveRoot), { code: "ENOENT" });
      assert.equal(host.lifecycle.records.size, 0);
    }
  } finally {
    await host.stop().catch(() => {});
    if (previousDatabase === undefined) delete process.env.TEAMFORGE_DURABLE_SESSION_DB;
    else process.env.TEAMFORGE_DURABLE_SESSION_DB = previousDatabase;
    await cleanup(root);
  }
});

test("Host reports the preserved Session archive when Coordinator startup fails", {timeout:120000}, async () => {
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
    const db=await hostDurableSessionDatabase(path.join(f.projectRoot,"TeamForgeProjects"));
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
    assert.equal(failed.failure.previousSessionArchived,true);
    assert(!JSON.stringify(failed.failure).includes(db));
    await assert.rejects(readFile(db), {code:"ENOENT"});
    const parent=path.join(path.dirname(path.dirname(db)),"archived-sessions");
    const archives=await readdir(parent);
    assert.equal(archives.length,1);
    assert.deepEqual(await readFile(path.join(parent,archives[0],path.basename(db))),before);
    assert.equal((await orchestrator.stop()).state,"idle");
    await assert.rejects(readFile(db),{code:"ENOENT"});
    await writeFile(asset,original);
    const retry=await start();
    assert.equal(retry.state,"host_ready",JSON.stringify(retry.failure));
    assert.equal(retry.baseline.revision,first.baseline.revision);
    assert.equal(retry.previousSessionArchived,undefined);
    assert.notDeepEqual(await readFile(db),before);
    assert.deepEqual(await readFile(path.join(parent,archives[0],path.basename(db))),before);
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
    const database = await hostDurableSessionDatabase(path.join(fixture.projectRoot, "TeamForgeProjects"));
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
