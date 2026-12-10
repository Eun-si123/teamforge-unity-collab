import assert from "node:assert/strict";
import { fork } from "node:child_process";
import { once } from "node:events";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { TeamForgeHostOrchestrator } from "../src/host-orchestrator.mjs";
import { TeamForgeProcessLifecycleManager } from "../src/process-lifecycle.mjs";

const workspaceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
const cliPath = fileURLToPath(new URL("../src/host-orchestrator-cli.mjs", import.meta.url));

// A real owned child that behaves like a stuck lifecycle Seed: it proves its
// identity, then never answers the authenticated stop. It only leaves when its
// parent's IPC channel goes away, which is exactly the parent-disconnect
// cleanup the bridge relies on once it can no longer confirm a Stop.
const stuckSeedSource = `
import { writeFileSync } from "node:fs";
const marker = process.env.TEAMFORGE_TEST_EXIT_MARKER ?? "";
const finish = () => {
  if (marker) { try { writeFileSync(marker, "parent_disconnect"); } catch {} }
  process.exit(0);
};
process.on("message", () => {});
process.on("disconnect", finish);
if (process.env.TEAMFORGE_TEST_BRIDGE_READY === "1") {
  process.send({ type: "bridge_fixture_ready" });
  // This real child must not outlive a failed fixture.
  setTimeout(() => process.exit(2), 30_000).unref();
}
if (process.env.TEAMFORGE_TEST_SEED_READY === "1") {
  process.send({
    channel: "teamforge-lifecycle-v1",
    type: "ready",
    kind: "seed",
    instanceId: process.env.TEAMFORGE_LIFECYCLE_INSTANCE_ID,
    identity: JSON.parse(process.env.TEAMFORGE_TEST_SEED_IDENTITY ?? "{}"),
  });
}
setInterval(() => {}, 1000);
`;

async function writeStuckSeed(directory) {
  const fixturePath = path.join(directory, "stuck-seed.mjs");
  await writeFile(fixturePath, stuckSeedSource);
  return fixturePath;
}

async function temporaryRoot(label) {
  return mkdtemp(path.join(os.tmpdir(), label));
}

async function listen(server) {
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  return server.address().port;
}

function acceptsConnections(port) {
  return new Promise((resolve) => {
    const socket = net.createConnection({ host: "127.0.0.1", port });
    socket.once("connect", () => { socket.destroy(); resolve(true); });
    socket.once("error", () => { socket.destroy(); resolve(false); });
    socket.setTimeout(1_000, () => { socket.destroy(); resolve(false); });
  });
}

function exited(pid) {
  try {
    process.kill(pid, 0);
    return false;
  } catch (error) {
    if (error?.code === "ESRCH") return true;
    throw error;
  }
}

// A child's own parent-disconnect cleanup runs just after its parent exits.
async function markerText(filePath, timeoutMilliseconds = 10_000) {
  const deadline = Date.now() + timeoutMilliseconds;
  let last;
  while (Date.now() < deadline) {
    try {
      return await readFile(filePath, "utf8");
    } catch (error) {
      last = error;
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
  }
  throw last;
}

// A released child is unref'd on purpose, so its exit event cannot be awaited
// with once(): a test that only listens on an unref'd handle lets the event
// loop empty before the child is reaped. A ref'd poll keeps the turn alive.
async function waitFor(predicate, label, timeoutMilliseconds = 10_000) {
  const deadline = Date.now() + timeoutMilliseconds;
  while (Date.now() < deadline) {
    if (predicate()) return;
    await new Promise((resolve) => setTimeout(resolve, 25));
  }
  assert.fail(`${label} did not happen within ${timeoutMilliseconds} ms`);
}

function seedIdentity({ sessionId, boundPort }) {
  return {
    projectId: "wp3-host",
    projectUuid: "0f6dbd3f-3f3a-4c88-b1bf-4d6f5c1f0a11",
    sessionId,
    baselineRevision: 1,
    manifestHash: "a".repeat(64),
    boundHost: "127.0.0.1",
    boundPort,
    endpoint: `direct://127.0.0.1:${boundPort}/${"b".repeat(64)}`,
    transferTokenFingerprint: "c".repeat(64),
  };
}

function seedArguments(identity) {
  return [
    "seed",
    "--project-id", identity.projectId,
    "--session", identity.sessionId,
    "--server", "http://127.0.0.1:5080",
    "--realtime-path", "/ws",
    "--manifest-hash", identity.manifestHash,
    "--host", "127.0.0.1",
    "--port", "0",
    "--advertised-host", "127.0.0.1",
  ];
}

async function stuckOwnedSeed({ root, fixturePath, identity, exitMarker = "" }) {
  const manager = new TeamForgeProcessLifecycleManager({
    workspaceRoot,
    preflight: async () => ({
      failures: [],
      runtimeStrategy: { nodeExecutable: process.execPath },
    }),
    forkProcess(_modulePath, _arguments, options) {
      return fork(fixturePath, [], {
        ...options,
        env: {
          ...options.env,
          TEAMFORGE_TEST_SEED_READY: "1",
          TEAMFORGE_TEST_SEED_IDENTITY: JSON.stringify(identity),
          TEAMFORGE_TEST_EXIT_MARKER: exitMarker,
        },
      });
    },
  });
  const handle = await manager.ensureSeed({
    arguments: seedArguments(identity),
    expectedIdentity: identity,
    host: "127.0.0.1",
    port: 0,
    timeoutMilliseconds: 10_000,
  });
  assert.equal(handle.owned, true);
  assert.equal(typeof handle.pid, "number");
  return { manager, handle };
}

test("Stop force-stops only the owned Seed that ignores it and reports a verified exit (#667)", { timeout: 60_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-stuck-seed-");
  const outside = net.createServer((socket) => socket.end());
  let orchestrator;
  let manager;
  try {
    const fixturePath = await writeStuckSeed(root);
    // An external listener that reuses the advertised Seed port must survive a
    // forced Stop: ownership comes from the fork, never from the port.
    const externalPort = await listen(outside);
    const identity = seedIdentity({ sessionId: "stuck-seed", boundPort: externalPort });
    let handle;
    ({ manager, handle } = await stuckOwnedSeed({ root, fixturePath, identity }));
    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot, lifecycleManager: manager });
    orchestrator.seedHandle = handle;

    const stopped = await orchestrator.stop();

    assert.equal(stopped.state, "idle", JSON.stringify(stopped.failure));
    assert.equal(stopped.forcedCleanup, true);
    assert.equal(stopped.stopped.length, 1);
    assert.equal(stopped.stopped[0].stopped, true);
    assert.equal(stopped.stopped[0].forced, true);
    assert.equal(stopped.stopped[0].graceful, false);
    assert.equal(orchestrator.seedHandle, null);
    assert.equal(manager.records.size, 0);
    assert.equal(exited(handle.pid), true, "the owned child must be verifiably gone");
    assert.equal(await acceptsConnections(externalPort), true,
      "an unproven listener on the same port must never be signalled");
  } finally {
    // Never leave the fixture child behind when an assertion fails first.
    await manager?.stopAll({ forceOwnedAfterTimeout: true }).catch(() => {});
    await new Promise((resolve) => outside.close(resolve));
    await orchestrator?.stop().catch(() => {});
    await rm(root, { recursive: true, force: true });
  }
});

test("Stop never reports Idle over an unconfirmed child, and the bridge release lets it clean up (#667)", { timeout: 60_000 }, async () => {
  const root = await temporaryRoot("teamforge-host-refused-stop-");
  let orchestrator;
  let manager;
  try {
    const fixturePath = await writeStuckSeed(root);
    const exitMarker = path.join(root, "child-exited.txt");
    const identity = seedIdentity({ sessionId: "refused-stop", boundPort: 5091 });
    let handle;
    ({ manager, handle } = await stuckOwnedSeed({ root, fixturePath, identity, exitMarker }));
    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot, lifecycleManager: manager });
    orchestrator.seedHandle = handle;

    // Even the owned force fallback cannot confirm this stop: ownership stays.
    const realStopSeed = manager.stopSeed.bind(manager);
    const realStopAll = manager.stopAll.bind(manager);
    manager.stopSeed = async () => ({ state: "needs_action", stopped: false, owned: true });
    manager.stopAll = async () => [{ state: "needs_action", stopped: false, owned: true }];
    try {
      const refused = await orchestrator.stop();
      assert.equal(refused.state, "needs_action");
      assert.equal(refused.failure.rawCode, "host_stop_incomplete");
      assert.notEqual(orchestrator.seedHandle, null);
      assert.equal([...manager.records.values()].some((entry) => entry.owned), true);
      assert.equal(exited(handle.pid), false);

      const plan = await orchestrator.planHost({ launchSettingsPath: path.join(root, "missing.json") });
      assert.equal(plan.failure?.rawCode, "host_stop_required");
    } finally {
      manager.stopSeed = realStopSeed;
      manager.stopAll = realStopAll;
    }

    // Bridge shutdown equivalent: no retry can follow, so our IPC is released
    // and the child runs its own parent-disconnect cleanup.
    const released = orchestrator.releaseUnconfirmedChildren();
    assert.equal(released.released, 1);
    const record = manager.records.get(handle.handleId);
    await waitFor(() => record.child.exitCode !== null || record.child.signalCode !== null,
      "released child exit");
    assert.equal(await readFile(exitMarker, "utf8"), "parent_disconnect");
    assert.equal(manager.records.size, 1, "releasing IPC must not drop ownership");

    const retried = await orchestrator.stop();
    assert.equal(retried.state, "idle", JSON.stringify(retried.failure));
    assert.equal(retried.forcedCleanup, undefined);
    assert.equal(manager.records.size, 0);
  } finally {
    await manager?.stopAll({ forceOwnedAfterTimeout: true }).catch(() => {});
    await orchestrator?.stop().catch(() => {});
    await rm(root, { recursive: true, force: true });
  }
});

test("Host bridge exits after an unconfirmed shutdown instead of lingering with a live child (#667)", { timeout: 60_000 }, async () => {
  const root = await temporaryRoot("teamforge-bridge-shutdown-");
  let bridge;
  try {
    const fixturePath = await writeStuckSeed(root);
    const marker = path.join(root, "bridge-child-exited.txt");
    const releasedMarker = path.join(root, "bridge-released-child.json");
    const orchestratorUrl = new URL("../src/host-orchestrator.mjs", import.meta.url).href;
    // The injected Stop leaves one real, still-owned child behind and reports
    // the unconfirmed outcome; the bridge itself must then release and exit.
    const preload = `
      import { fork } from "node:child_process";
      import { once } from "node:events";
      import { writeFileSync } from "node:fs";
      import { TeamForgeHostOrchestrator } from ${JSON.stringify(orchestratorUrl)};
      const release = TeamForgeHostOrchestrator.prototype.releaseUnconfirmedChildren;
      TeamForgeHostOrchestrator.prototype.releaseUnconfirmedChildren = function () {
        const owned = this.lifecycle.records.get("stuck").child;
        const result = release.call(this);
        writeFileSync(${JSON.stringify(releasedMarker)}, JSON.stringify({
          pid: owned.pid, connected: owned.connected, released: result.released,
        }));
        return result;
      };
      TeamForgeHostOrchestrator.prototype.stop = async function () {
        const child = fork(${JSON.stringify(fixturePath)}, [], {
          stdio: ["ignore", "pipe", "pipe", "ipc"],
          execArgv: [],
          env: { ...process.env, TEAMFORGE_TEST_EXIT_MARKER: ${JSON.stringify(marker)}, TEAMFORGE_TEST_BRIDGE_READY: "1" },
        });
        child.stdout.on("data", () => {});
        child.stderr.on("data", () => {});
        // A spawned OS process is not yet a started Node fixture. Wait for
        // its disconnect handler before the bridge can release the IPC pipe.
        try {
          const [ready] = await once(child, "message", { signal: AbortSignal.timeout(10_000) });
          if (ready?.type !== "bridge_fixture_ready") throw new Error("fixture did not announce readiness");
        } catch (error) {
          child.kill();
          throw error;
        }
        this.lifecycle = { records: new Map([["stuck", { owned: true, child }]]) };
        return { apiVersion: 1, operation: "stop", state: "needs_action" };
      };`;
    const child = fork(cliPath, ["--workspace-root", workspaceRoot], {
      stdio: ["pipe", "pipe", "pipe", "ipc"],
      execArgv: ["--import", `data:text/javascript,${encodeURIComponent(preload)}`],
    });
    bridge = child;
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => { stdout += chunk; });
    child.stderr.setEncoding("utf8").on("data", (chunk) => { stderr += chunk; });
    child.stdin.end('{"requestId":"health-before-eof","operation":"health"}\n');

    const [code, signal] = await once(child, "close", { signal: AbortSignal.timeout(40_000) });
    assert.equal(signal, null);
    assert.equal(code, 1);
    assert.equal(JSON.parse(stdout.trim()).requestId, "health-before-eof");
    assert.equal(stderr, "TeamForge Host bridge stopped: host_stop_incomplete\n");
    const released = JSON.parse(await readFile(releasedMarker, "utf8"));
    assert.ok(Number.isSafeInteger(released.pid) && released.pid > 0);
    assert.equal(released.released, 1);
    assert.equal(released.connected, false);
    await waitFor(() => exited(released.pid), "the released owned child exited");
    // Windows may terminate the non-detached process itself before it
    // writes its own receipt. Above, require the real release and the exact
    // owned PID to exit on every platform. On POSIX also require that receipt.
    if (process.platform !== "win32") {
      assert.equal(await markerText(marker), "parent_disconnect",
        "the released child must clean itself up instead of being left with no owner");
    }
  } finally {
    // A bridge that does not stop must not keep the test run alive.
    if (bridge && bridge.exitCode === null && bridge.signalCode === null) bridge.kill("SIGKILL");
    await rm(root, { recursive: true, force: true });
  }
});
