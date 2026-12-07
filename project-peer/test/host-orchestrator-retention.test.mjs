import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { copyFile, mkdir, mkdtemp, readFile, readdir, writeFile } from "node:fs/promises";
import { createHash } from "node:crypto";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "src");
const secret = "fixture-control-secret-value-0123456789";

// A disposable workspace that keeps the real bridge implementation and replaces
// only the orchestrator, so the retention/control contract is exercised end to
// end without publishing a Project or binding a real Seed.
async function disposableWorkspace() {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-retention-"));
  const target = path.join(root, "project-peer", "src");
  await mkdir(target, { recursive: true });
  for (const entry of await readdir(sourceRoot)) {
    if (!entry.endsWith(".mjs")) continue;
    await copyFile(path.join(sourceRoot, entry), path.join(target, entry));
  }
  const stoppedPath = path.join(root, "stopped.json");
  await writeFile(path.join(target, "host-orchestrator.mjs"), `import { readFileSync, writeFileSync } from "node:fs";
const ready = {
  apiVersion: 1,
  operation: "commitHost",
  state: "host_ready",
  server: { ready: true, owned: true },
  seed: { ready: true, owned: true, port: 5091 },
  baseline: { revision: 3, projectUuid: "fixture-project-uuid" },
  invite: "{\\"fixture\\":\\"invite\\"}",
  bootstrapInvite: JSON.stringify({ format: "teamforge-bootstrap-v1", revision: 3 }),
};
export class TeamForgeHostOrchestrator {
  constructor({ workspaceRoot }) {
    this.workspaceRoot = workspaceRoot;
    this.ready = ready;
  }
  async health() {
    if (!this.ready) return { apiVersion: 1, operation: "health", state: "needs_action", failure: { rawCode: "host_direct_peer_unavailable" } };
    return { apiVersion: 1, operation: "health", state: "host_ready", server: { ready: true, owned: true }, seed: { ready: true, owned: true, port: 5091 }, baseline: { revision: this.ready.baseline.revision } };
  }
  async snapshot() {
    if (!this.ready) return { apiVersion: 1, operation: "snapshot", state: "needs_action", failure: { rawCode: "host_direct_peer_unavailable" } };
    return { ...this.ready, operation: "snapshot" };
  }
  async stop() {
    const stopped = this.ready !== null;
    this.ready = null;
    let previous = { stopped: false };
    try { previous = JSON.parse(readFileSync(${JSON.stringify(stoppedPath)}, "utf8")); } catch { /* First stop. */ }
    writeFileSync(${JSON.stringify(stoppedPath)}, JSON.stringify({ stopped: stopped || previous.stopped === true }));
    return { apiVersion: 1, operation: "stop", state: "idle", stopped: stopped ? [{ handleId: "fixture", stopped: true }] : [] };
  }
}
`);
  return { root, script: path.join(target, "host-orchestrator-cli.mjs"), stoppedPath };
}

function readFrames(stream) {
  const frames = [];
  const waiters = [];
  let buffer = "";
  stream.setEncoding("utf8");
  stream.on("data", (chunk) => {
    buffer += chunk;
    let index;
    while ((index = buffer.indexOf("\n")) >= 0) {
      const line = buffer.slice(0, index);
      buffer = buffer.slice(index + 1);
      if (!line.trim()) continue;
      const frame = JSON.parse(line);
      const waiter = waiters.shift();
      if (waiter) waiter(frame);
      else frames.push(frame);
    }
  });
  return {
    next(timeoutMilliseconds = 5_000) {
      if (frames.length) return Promise.resolve(frames.shift());
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          const position = waiters.indexOf(waiter);
          if (position >= 0) waiters.splice(position, 1);
          reject(new Error("Timed out waiting for a Host bridge frame."));
        }, timeoutMilliseconds);
        const waiter = (frame) => { clearTimeout(timer); resolve(frame); };
        waiters.push(waiter);
      });
    },
  };
}

function startBridge({ root, script, controlSecret, graceMilliseconds }) {
  const env = { ...process.env };
  delete env.TEAMFORGE_HOST_CONTROL_SECRET;
  delete env.TEAMFORGE_HOST_RETAIN_GRACE_MS;
  if (controlSecret !== undefined) env.TEAMFORGE_HOST_CONTROL_SECRET = controlSecret;
  if (graceMilliseconds !== undefined) env.TEAMFORGE_HOST_RETAIN_GRACE_MS = String(graceMilliseconds);
  const child = spawn(process.execPath, [script, "--workspace-root", root], {
    cwd: root,
    env,
    stdio: ["pipe", "pipe", "pipe"],
    windowsHide: true,
  });
  return { child, frames: readFrames(child.stdout) };
}

async function sendPipe(frames, child, request) {
  child.stdin.write(`${JSON.stringify(request)}\n`);
  return frames.next();
}

// Minimal single-client NDJSON control connection used by the assertions.
async function connectControl(port) {
  const socket = net.createConnection({ host: "127.0.0.1", port });
  await once(socket, "connect");
  const frames = readFrames(socket);
  let closed = false;
  socket.on("close", () => { closed = true; });
  return {
    socket,
    frames,
    handshake(token) {
      socket.write(`${JSON.stringify({ controlVersion: 1, token })}\n`);
      return frames.next();
    },
    request(payload) {
      socket.write(`${JSON.stringify(payload)}\n`);
      return frames.next();
    },
    get closed() { return closed; },
  };
}

function portFromControl(frame) {
  assert.equal(frame.state, "control_ready");
  assert.equal(frame.controlProtocol, "teamforge-host-control-v1");
  assert.equal(typeof frame.controlPort, "number");
  return frame.controlPort;
}

async function waitForExit(child, timeoutMilliseconds) {
  if (child.exitCode !== null) return child.exitCode;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("The retained Host bridge did not exit in time.")), timeoutMilliseconds);
    child.once("exit", (code) => { clearTimeout(timer); resolve(code); });
  });
}

async function waitForFile(file, timeoutMilliseconds) {
  const deadline = Date.now() + timeoutMilliseconds;
  while (Date.now() < deadline) {
    try {
      return JSON.parse(await readFile(file, "utf8"));
    } catch {
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
  }
  throw new Error("The fixture runtime did not report a stop.");
}

test("A retained Host bridge keeps its runtime across pipe loss and only the authenticated control client may reattach", async () => {
  const workspace = await disposableWorkspace();
  const { child, frames } = startBridge({ ...workspace, controlSecret: secret });
  try {
    const control = await sendPipe(frames, child, { requestId: "c1", operation: "control" });
    const port = portFromControl(control);
    assert.equal(control.bridgePid, child.pid);
    assert.equal(typeof control.bridgeStartedAtUnixMs, "number");
    assert.match(control.workspaceRootHash, /^[0-9a-f]{64}$/u);

    const detach = await sendPipe(frames, child, { requestId: "d1", operation: "detach" });
    assert.equal(detach.state, "retained");
    assert.equal(detach.controlPort, port);
    child.stdin.end();
    await new Promise((resolve) => setTimeout(resolve, 300));
    assert.equal(child.exitCode, null, "The runtime must not stop when its Editor pipe closes.");

    const rejected = await connectControl(port);
    const refused = await rejected.handshake("not-the-secret-value-0123456789abcd");
    assert.equal(refused.state, "control_unauthorized");
    await once(rejected.socket, "close");

    const client = await connectControl(port);
    const attached = await client.handshake(secret);
    assert.equal(attached.state, "control_attached");
    assert.equal(attached.bridgePid, child.pid);
    assert.equal(attached.bridgeStartedAtUnixMs, control.bridgeStartedAtUnixMs);
    assert.equal(attached.workspaceRootHash, control.workspaceRootHash);

    const snapshot = await client.request({ requestId: "s1", operation: "snapshot" });
    assert.equal(snapshot.state, "host_ready");
    assert.equal(snapshot.operation, "snapshot");
    assert.equal(snapshot.baseline.revision, 3);
    assert.equal(snapshot.seed.port, 5091);
    assert.ok(snapshot.bootstrapInvite.length > 0);

    const health = await client.request({ requestId: "h1", operation: "health" });
    assert.equal(health.state, "host_ready");

    // A reattached Editor is read-only plus Stop; it may never publish again
    // through a channel an attacker on the same machine could replay.
    const refusedOperation = await client.request({ requestId: "p1", operation: "planHost" });
    assert.equal(refusedOperation.state, "needs_action");
    assert.equal(refusedOperation.failure.rawCode, "control_operation_refused");
    const refusedCommit = await client.request({ requestId: "p2", operation: "commitHost" });
    assert.equal(refusedCommit.failure.rawCode, "control_operation_refused");

    const stopped = await client.request({ requestId: "x1", operation: "stop" });
    assert.equal(stopped.state, "idle");
    assert.equal(await waitForExit(child, 5_000), 0);
    assert.deepEqual(await waitForFile(workspace.stoppedPath, 5_000), { stopped: true });
  } finally {
    if (child.exitCode === null) child.kill("SIGKILL");
  }
});

test("A retained Host bridge stops its runtime when the owning Editor process exits", async () => {
  const workspace = await disposableWorkspace();
  const relay = path.join(workspace.root, "owner-relay.mjs");
  const detachedPath = path.join(workspace.root, "detached.json");
  await writeFile(relay, `import { spawn } from "node:child_process";
import { writeFileSync } from "node:fs";
const child = spawn(process.execPath, [${JSON.stringify(workspace.script)}, "--workspace-root", ${JSON.stringify(workspace.root)}], {
  cwd: ${JSON.stringify(workspace.root)},
  env: { ...process.env },
  stdio: ["pipe", "pipe", "inherit"],
});
child.stdout.setEncoding("utf8");
child.stdin.write(JSON.stringify({ requestId: "h1", operation: "health" }) + "\\n");
setTimeout(() => {
  child.stdin.write(JSON.stringify({ requestId: "d1", operation: "detach" }) + "\\n");
  child.stdin.end();
}, 200);
setTimeout(() => {
  writeFileSync(${JSON.stringify(detachedPath)}, JSON.stringify({ detached: true }));
  process.exit(0);
}, 600);
`);
  const owner = spawn(process.execPath, [relay], {
    cwd: workspace.root,
    env: { ...process.env, TEAMFORGE_HOST_CONTROL_SECRET: secret, TEAMFORGE_HOST_RETAIN_GRACE_MS: "600000" },
    stdio: ["ignore", "pipe", "pipe"],
    windowsHide: true,
  });
  try {
    await waitForFile(detachedPath, 5_000);
    await waitForExit(owner, 5_000);
    // The bridge is reparented once its owner exits; the owner monitor is the
    // only thing that can stop the still-running Coordinator/Seed from here.
    assert.deepEqual(await waitForFile(workspace.stoppedPath, 15_000), { stopped: true });
  } finally {
    if (owner.exitCode === null) owner.kill("SIGKILL");
  }
});

test("Without a control secret the bridge keeps its ordinary single-Editor lifetime", async () => {
  const workspace = await disposableWorkspace();
  const { child, frames } = startBridge({ ...workspace, controlSecret: undefined });
  try {
    const health = await sendPipe(frames, child, { requestId: "h1", operation: "health" });
    assert.equal(health.state, "host_ready");
    const control = await sendPipe(frames, child, { requestId: "c1", operation: "control" });
    assert.equal(control.state, "needs_action");
    assert.equal(control.failure.rawCode, "host_retention_unavailable");

    const detach = await sendPipe(frames, child, { requestId: "d1", operation: "detach" });
    assert.equal(detach.state, "needs_action");
    assert.equal(detach.failure.rawCode, "host_retention_unavailable");

    child.stdin.end();
    assert.equal(await waitForExit(child, 5_000), 0);
    assert.deepEqual(await waitForFile(workspace.stoppedPath, 5_000), { stopped: true });
  } finally {
    if (child.exitCode === null) child.kill("SIGKILL");
  }
});

test("A retained runtime that nobody reattaches stops at its grace deadline", async () => {
  const workspace = await disposableWorkspace();
  const { child, frames } = startBridge({ ...workspace, controlSecret: secret, graceMilliseconds: 1_000 });
  try {
    await sendPipe(frames, child, { requestId: "h1", operation: "health" });
    portFromControl(await sendPipe(frames, child, { requestId: "c1", operation: "control" }));
    await sendPipe(frames, child, { requestId: "d1", operation: "detach" });
    child.stdin.end();
    assert.equal(await waitForExit(child, 8_000), 1);
    assert.deepEqual(await waitForFile(workspace.stoppedPath, 5_000), { stopped: true });
  } finally {
    if (child.exitCode === null) child.kill("SIGKILL");
  }
});
