#!/usr/bin/env node
// Bounded NDJSON bridge between the Unity Host UX and Project Peer orchestration.
// Requests are deliberately serialized: planning/commit/stop
// operations may share one orchestrator and must not race each other. This file
// dispatches operations; trust, transfer, and activation rules live downstream.
//
// The bridge has two transports for the same serialized orchestrator:
//  * the Unity-owned stdin/stdout pipe, used while the Editor domain is alive;
//  * a loopback control socket, used to reattach after a Unity Assembly Reload
//    dropped the pipe. The control socket exists only when the Editor supplied a
//    per-run control secret and only admits health/snapshot/stop. The retained
//    runtime stops itself when its owning Editor process exits, so a reload (or
//    even an Editor crash) can never leave an unowned Coordinator/Seed behind.
import { createHash, timingSafeEqual } from "node:crypto";
import net from "node:net";
import path from "node:path";
import process from "node:process";
import { isCliEntry } from "./cli-entry.mjs";
import { inspectPreflight, repairDependencies } from "./unified-preflight.mjs";

const workspaceIndex = process.argv.indexOf("--workspace-root");
const workspaceRoot = workspaceIndex >= 0 ? path.resolve(process.argv[workspaceIndex + 1] ?? "") : "";
let orchestrator = null;
// The Unity Host request is metadata, never Project bytes. The 1 MiB ceiling
// leaves substantial room for long local paths; physical Unity request sizes
// must still be measured before this candidate is merged.
const MAXIMUM_FRAME_BYTES = 1_048_576;
let active = Promise.resolve();
let shuttingDown = false;
let shutdownBufferedBytes = 0;
let shutdownPromise = null;

// Retained-runtime control transport. The Unity Editor learns the port and
// identity from the "control" operation over the pipe, keeps the secret in the
// private per-project Library record, and presents both again after a reload.
export const CONTROL_PROTOCOL = "teamforge-host-control-v1";
const CONTROL_VERSION = 1;
const CONTROL_MAXIMUM_HANDSHAKE_BYTES = 4_096;
const CONTROL_MAXIMUM_BUFFER_BYTES = 65_536;
const CONTROL_MAXIMUM_UNPROCESSED_BYTES = 1_048_576;
const CONTROL_HANDSHAKE_TIMEOUT_MILLISECONDS = 10_000;
const CONTROL_OPERATIONS = new Set(["health", "snapshot", "stop"]);
const DEFAULT_RETAIN_GRACE_MILLISECONDS = 900_000;
const RETAIN_OWNER_POLL_MILLISECONDS = 2_000;

const controlSecret = String(process.env.TEAMFORGE_HOST_CONTROL_SECRET ?? "").trim();
// A retained runtime is only reachable through a real 256-bit secret; any
// shorter or malformed value leaves the bridge on the ordinary pipe lifetime.
const retainAcrossAssemblyReload = /^[A-Za-z0-9_-]{32,128}$/u.test(controlSecret);
const ownerPid = Number.isInteger(process.ppid) ? process.ppid : 0;
const startedAtUnixMs = Math.round(Date.now() - process.uptime() * 1_000);
const workspaceRootHash = createHash("sha256").update(workspaceRoot).digest("hex");
const retention = {
  server: null,
  port: 0,
  detached: false,
  client: null,
  graceTimer: null,
  ownerTimer: null,
  exiting: false,
};
let retainGraceMilliseconds = DEFAULT_RETAIN_GRACE_MILLISECONDS;

function configuredRetainGrace() {
  const configured = Number(process.env.TEAMFORGE_HOST_RETAIN_GRACE_MS ?? "");
  return Number.isInteger(configured) && configured >= 1_000 && configured <= 3_600_000
    ? configured
    : DEFAULT_RETAIN_GRACE_MILLISECONDS;
}

function writeFrame(value, sink = process.stdout) {
  // After detach the Editor-owned pipe has no reader. Never block on a leaked
  // pipe buffer; a retained runtime answers through the control socket only.
  if (!sink || sink.destroyed || sink.writableEnded) return;
  sink.write(`${JSON.stringify(value)}\n`);
}

function diagnostic(message) {
  if (retention.detached) return;
  process.stderr.write(message);
}

async function dispatch(request) {
  switch (request?.operation) {
    case "inspect":
      return inspectPreflight({
        workspaceRoot,
        ...(request.arguments?.launchSettingsPath
          ? { launchSettingsPath: request.arguments.launchSettingsPath }
          : {}),
        serverPort: 0,
        seedPort: 0,
      });
    case "repairDependencies":
      // Dependency repair mutates local development state. Keep an explicit
      // confirmation bit at the bridge boundary instead of inferring consent.
      if (request.arguments?.confirmed !== true) {
        throw Object.assign(new Error("Dependency repair requires explicit confirmation."), {
          code: "operation_cancelled",
        });
      }
      return repairDependencies({
        workspaceRoot,
        confirmRepair: true,
        serverPort: 0,
        seedPort: 0,
      });
    case "planHost":
      return (await host()).planHost(request.arguments ?? {});
    case "commitHost":
      return (await host()).commitHost(request.arguments ?? {});
    case "health":
      return (await host()).health();
    case "snapshot":
      return (await host()).snapshot();
    case "stop":
      return orchestrator ? await orchestrator.stop() : {
        apiVersion: 1,
        operation: "stop",
        state: "idle",
        stopped: [],
      };
    case "control":
      return controlStatus();
    case "detach":
      return detachForAssemblyReload();
    default:
      return {
        apiVersion: 1,
        operation: String(request?.operation ?? ""),
        state: "needs_action",
        failure: {
          kind: "unexpected",
          rawCode: "invalid_orchestrator_operation",
          message: "Unknown Host orchestrator operation.",
          recoverable: false,
          action: "export_diagnostics",
        },
      };
  }
}

function controlStatus() {
  if (!retention.server) {
    return {
      apiVersion: 1,
      operation: "control",
      state: "needs_action",
      failure: {
        kind: "unexpected",
        rawCode: "host_retention_unavailable",
        message: "This Host bridge was not started with a retained-runtime control channel.",
        recoverable: true,
        action: "restart_host",
      },
    };
  }
  return {
    apiVersion: 1,
    operation: "control",
    state: "control_ready",
    controlProtocol: CONTROL_PROTOCOL,
    controlPort: retention.port,
    bridgePid: process.pid,
    bridgeStartedAtUnixMs: startedAtUnixMs,
    workspaceRootHash,
  };
}

// A Unity Assembly Reload cannot keep a managed pipe. The Editor asks for this
// detach in beforeAssemblyReload and then reattaches on the control socket.
function detachForAssemblyReload() {
  if (!retention.server) return controlStatus();
  retention.detached = true;
  retainGraceMilliseconds = configuredRetainGrace();
  // Release the pipe reader so the Editor can finish its domain unload; the
  // orchestrator and its owned children keep running.
  process.stdin.pause();
  process.stdin.destroy();
  beginRetainedWait();
  return {
    apiVersion: 1,
    operation: "detach",
    state: "retained",
    controlProtocol: CONTROL_PROTOCOL,
    controlPort: retention.port,
  };
}

async function host() {
  if (!orchestrator) {
    // Lazy import keeps simple inspect/repair operations from constructing the
    // long-lived Host orchestration machinery unless it is actually needed.
    const { TeamForgeHostOrchestrator } = await import("./host-orchestrator.mjs");
    orchestrator = new TeamForgeHostOrchestrator({ workspaceRoot });
  }
  return orchestrator;
}

function ownerStillAlive() {
  if (!ownerPid) return true;
  try {
    process.kill(ownerPid, 0);
    return true;
  } catch (error) {
    // EPERM still proves the process exists; only a missing process may stop us.
    return error?.code === "EPERM";
  }
}

function clearGraceTimer() {
  if (retention.graceTimer) {
    clearTimeout(retention.graceTimer);
    retention.graceTimer = null;
  }
}

function startGraceTimer() {
  if (retention.graceTimer || retention.exiting) return;
  retention.graceTimer = setTimeout(() => {
    retention.graceTimer = null;
    void finishRuntime("reattach_grace_expired", 1);
  }, retainGraceMilliseconds);
  retention.graceTimer.unref?.();
}

function beginRetainedWait() {
  if (retention.exiting) return;
  startOwnerMonitor();
  if (!retention.client) startGraceTimer();
}

function startOwnerMonitor() {
  if (retention.ownerTimer || retention.exiting) return;
  if (!retainAcrossAssemblyReload || !ownerPid) return;
  retention.ownerTimer = setInterval(() => {
    if (ownerStillAlive()) return;
    void finishRuntime("owner_process_exited", 0);
  }, RETAIN_OWNER_POLL_MILLISECONDS);
  retention.ownerTimer.unref?.();
}

// Stops every owned child, closes the control listener and leaves. Used by the
// control-plane stop, the owner-exit guard and the reattach grace deadline.
async function finishRuntime(reason, expectedExitCode) {
  if (retention.exiting) return;
  retention.exiting = true;
  clearGraceTimer();
  if (retention.ownerTimer) {
    clearInterval(retention.ownerTimer);
    retention.ownerTimer = null;
  }
  if (reason) diagnostic(`TeamForge Host retained runtime ended: ${reason}\n`);
  try {
    await shutdown();
  } finally {
    await closeControlServer();
    process.stdin.destroy();
    if (expectedExitCode !== undefined && process.exitCode === undefined) {
      process.exitCode = expectedExitCode;
    }
  }
}

async function closeControlServer() {
  const server = retention.server;
  retention.server = null;
  retention.port = 0;
  const client = retention.client;
  retention.client = null;
  if (client) {
    try { client.end(); } catch { /* The Editor side may already be gone. */ }
  }
  if (!server) return;
  await new Promise((resolve) => server.close(() => resolve()));
}

function controlAuthorized(candidate) {
  if (typeof candidate !== "string") return false;
  const expected = Buffer.from(controlSecret, "utf8");
  const supplied = Buffer.from(candidate, "utf8");
  if (expected.length !== supplied.length) return false;
  return timingSafeEqual(expected, supplied);
}

function unauthorizedFrame() {
  return { controlVersion: CONTROL_VERSION, state: "control_unauthorized" };
}

function attachedFrame() {
  return {
    controlVersion: CONTROL_VERSION,
    controlProtocol: CONTROL_PROTOCOL,
    state: "control_attached",
    bridgePid: process.pid,
    bridgeStartedAtUnixMs: startedAtUnixMs,
    workspaceRootHash,
  };
}

function refusedFrame(requestId, operation) {
  return {
    requestId,
    apiVersion: 1,
    operation: String(operation ?? ""),
    state: "needs_action",
    failure: {
      kind: "unexpected",
      rawCode: "control_operation_refused",
      message: "A retained Host runtime only accepts health, snapshot and stop after a reload.",
      recoverable: false,
      action: "export_diagnostics",
    },
  };
}

function handleControlConnection(socket) {
  socket.setNoDelay(true);
  // Only an unauthenticated connection has a deadline. An attached Editor
  // may legitimately stay quiet while it is not hosting health polls.
  socket.setTimeout(CONTROL_HANDSHAKE_TIMEOUT_MILLISECONDS, () => socket.destroy());
  if (retention.client || retention.exiting) {
    writeFrame({ controlVersion: CONTROL_VERSION, state: "control_busy" }, socket);
    socket.end();
    return;
  }

  let authenticated = false;
  let buffered = Buffer.alloc(0);
  let queue = Promise.resolve();
  let closed = false;

  const handleLine = async (line) => {
    if (!authenticated) {
      let handshake = null;
      try { handshake = JSON.parse(line.toString("utf8")); } catch { /* Refuse below. */ }
      if (handshake?.controlVersion !== CONTROL_VERSION || !controlAuthorized(handshake?.token)) {
        writeFrame(unauthorizedFrame(), socket);
        socket.end();
        return;
      }
      if (retention.client) {
        writeFrame({ controlVersion: CONTROL_VERSION, state: "control_busy" }, socket);
        socket.end();
        return;
      }
      authenticated = true;
      retention.client = socket;
      socket.setTimeout(0);
      clearGraceTimer();
      writeFrame(attachedFrame(), socket);
      return;
    }

    let request = null;
    try {
      request = JSON.parse(line.toString("utf8"));
    } catch {
      writeFrame(refusedFrame("", ""), socket);
      return;
    }
    const requestId = typeof request?.requestId === "string" ? request.requestId : "";
    if (!CONTROL_OPERATIONS.has(request?.operation)) {
      writeFrame(refusedFrame(requestId, request?.operation), socket);
      return;
    }
    let result;
    try {
      result = await dispatch(request);
    } catch (error) {
      result = {
        apiVersion: 1,
        operation: String(request.operation),
        state: "needs_action",
        failure: {
          kind: "unexpected",
          rawCode: error?.code ?? "unexpected_error",
          message: error?.message ?? "Host operation failed.",
          recoverable: false,
          action: "export_diagnostics",
        },
      };
    }
    writeFrame({ requestId, ...result }, socket);
    if (request.operation === "stop" && result?.state === "idle") {
      void finishRuntime("stopped_by_editor", 0);
    }
  };

  socket.on("data", (chunk) => {
    if (closed) return;
    if (buffered.length + chunk.length > CONTROL_MAXIMUM_UNPROCESSED_BYTES) {
      socket.destroy();
      return;
    }
    buffered = buffered.length ? Buffer.concat([buffered, chunk]) : Buffer.from(chunk);
    let index;
    while ((index = buffered.indexOf(10)) >= 0) {
      const maximum = authenticated ? CONTROL_MAXIMUM_BUFFER_BYTES : CONTROL_MAXIMUM_HANDSHAKE_BYTES;
      if (index > maximum) {
        socket.destroy();
        return;
      }
      const line = buffered.subarray(0, index);
      buffered = buffered.subarray(index + 1);
      queue = queue.then(() => (closed ? undefined : handleLine(line))).catch(() => socket.destroy());
    }
  });
  socket.on("error", () => socket.destroy());
  socket.on("close", () => {
    closed = true;
    buffered = Buffer.alloc(0);
    if (retention.client === socket) {
      retention.client = null;
      if (retention.detached) startGraceTimer();
    }
  });
}

async function startControlServer() {
  if (!retainAcrossAssemblyReload) return false;
  const server = net.createServer(handleControlConnection);
  const started = await new Promise((resolve) => {
    const onError = () => resolve(false);
    server.once("error", onError);
    server.listen(0, "127.0.0.1", () => {
      server.off("error", onError);
      resolve(true);
    });
  });
  if (!started) {
    try { server.close(); } catch { /* Nothing was bound. */ }
    return false;
  }
  // A late listener error must never crash a live Host runtime.
  server.on("error", () => {});
  retention.server = server;
  retention.port = server.address().port;
  return true;
}

// Read bytes, not readline's unbounded completed lines. Discard oversized
// frames until their delimiter, then resume at the next frame. Awaiting each
// dispatch before pulling the next chunk applies stream backpressure instead
// of retaining a growing queue of captured request strings.
export async function* readFrames(input, isShuttingDown = () => false, bufferedBytesAtShutdown = () => 0) {
  // Reuse one fixed-size buffer rather than retaining many incoming chunks.
  const frameBuffer = Buffer.alloc(MAXIMUM_FRAME_BYTES);
  let bytes = 0;
  let oversized = false;
  let skipLineFeed = false;

  function* decodeChunk(value) {
    const chunk = Buffer.isBuffer(value) ? value : Buffer.from(value);
    if (chunk.length === 0) return;
    let cursor = 0;
    if (skipLineFeed) {
      if (chunk[0] === 10) cursor = 1;
      skipLineFeed = false;
    }
    while (cursor < chunk.length) {
      let end = cursor;
      while (end < chunk.length && chunk[end] !== 10 && chunk[end] !== 13) end++;
      if (!oversized) {
        const length = end - cursor;
        if (bytes + length > MAXIMUM_FRAME_BYTES) {
          bytes = 0;
          oversized = true;
        } else if (length) {
          chunk.copy(frameBuffer, bytes, cursor, end);
          bytes += length;
        }
      }
      if (end === chunk.length) break;
      const isCarriageReturn = chunk[end] === 13;
      yield oversized
        ? { oversized: true }
        : { line: frameBuffer.toString("utf8", 0, bytes) };
      bytes = 0;
      oversized = false;
      cursor = end + 1;
      if (isCarriageReturn) {
        if (cursor < chunk.length && chunk[cursor] === 10) cursor++;
        else if (cursor === chunk.length) skipLineFeed = true;
      }
    }
  }

  for await (const value of input) {
    yield* decodeChunk(value);
    if (isShuttingDown()) {
      // The signal handler freezes the bytes already readable on stdin before
      // new input can arrive. Drain only that snapshot, never wait for EOF or
      // admit a byte written after shutdown into another Host command.
      let remaining = bufferedBytesAtShutdown();
      while (remaining > 0) {
        const take = Math.min(remaining, input.readableLength);
        if (take <= 0) break;
        const chunk = input.read(take);
        if (chunk === null) break;
        remaining -= chunk.length;
        yield* decodeChunk(chunk);
      }
      return;
    }
  }
  if (oversized) yield { oversized: true };
  else if (bytes > 0) yield { line: frameBuffer.toString("utf8", 0, bytes) };
}

async function handleFrame(frame) {
  let request = null;
  try {
    if (frame.oversized) {
      throw Object.assign(new Error("Host bridge request is too large."), {
        code: "invalid_host_request",
      });
    }
    try {
      request = JSON.parse(frame.line);
    } catch {
      // V8 SyntaxError messages can contain request bytes (including secrets).
      // Keep the existing bridge error code/shape without echoing input.
      throw new SyntaxError("Invalid Host bridge JSON.");
    }
    const requestId = typeof request?.requestId === "string" ? request.requestId : "";
    writeFrame({ requestId, ...(await dispatch(request)) });
  } catch (error) {
    writeFrame({
      requestId: typeof request?.requestId === "string" ? request.requestId : "",
      apiVersion: 1,
      operation: "bridge",
      state: "needs_action",
      failure: {
        kind: "unexpected",
        rawCode: error.code ?? "unexpected_error",
        message: error.message,
        recoverable: false,
        action: "export_diagnostics",
      },
    });
  }
}

function shutdown() {
  if (!shutdownPromise) {
    shuttingDown = true;
    shutdownPromise = (async () => {
      await active.catch(() => {});
      if (!orchestrator) return;
      const result = await orchestrator.stop().catch(() => null);
      if (result?.state !== "idle") {
        process.exitCode = 1;
        diagnostic("TeamForge Host bridge stopped: host_stop_incomplete\n");
        // Nothing is left here that could retry this Stop. Release our IPC to
        // the children the stop could not confirm so they run their own
        // parent-disconnect cleanup instead of staying attached to a bridge
        // that is exiting; their drained pipes would otherwise keep this
        // process alive with no Unity Host to report to.
        try {
          orchestrator.releaseUnconfirmedChildren?.();
        } catch {
          // Teardown stays best effort; the exit status already says it is
          // unconfirmed.
        }
      }
    })();
  }
  return shutdownPromise;
}

// Shutdown never begins another Host operation. Frames that were already
// accepted in the current stdin chunk receive a correlated, fixed cancellation
// response rather than being silently dropped.
export function cancelledHostFrame(frame) {
  let requestId = "";
  if (!frame.oversized) {
    try {
      const candidate = JSON.parse(frame.line);
      if (typeof candidate?.requestId === "string") {
        requestId = candidate.requestId;
      }
    } catch { /* Do not echo malformed input or JSON parser diagnostics. */ }
  }
  return {
    requestId, apiVersion: 1, operation: "bridge", state: "needs_action",
    failure: {
      kind: "unexpected", rawCode: "operation_cancelled",
      message: "Host bridge is stopping.", recoverable: false,
      action: "export_diagnostics",
    },
  };
}

export async function drainBufferedHostFrames(input, {
  isShuttingDown, bufferedBytesAtShutdown = () => 0, dispatchFrame, cancelFrame,
}) {
  for await (const frame of readFrames(input, isShuttingDown, bufferedBytesAtShutdown)) {
    if (isShuttingDown()) cancelFrame(frame);
    else await dispatchFrame(frame);
  }
}

async function serve() {
  await startControlServer();
  try {
    await drainBufferedHostFrames(process.stdin, {
      isShuttingDown: () => shuttingDown,
      bufferedBytesAtShutdown: () => shutdownBufferedBytes,
      dispatchFrame: async (frame) => { active = handleFrame(frame); await active; },
      cancelFrame: (frame) => writeFrame(cancelledHostFrame(frame)),
    });
  } catch (error) {
    if (!shuttingDown && !retention.detached) {
      diagnostic(`TeamForge Host bridge stopped: ${error?.code ?? "host_bridge_failed"}\n`);
      process.exitCode = 1;
    }
  } finally {
    if (!shuttingDown && retention.detached) {
      // The Editor domain is unloading. Keep the orchestrator and its owned
      // children alive until the next domain reattaches or the owner exits.
      beginRetainedWait();
    } else {
      await shutdown();
      await closeControlServer();
      process.stdin.destroy();
    }
  }
}

function signalShutdown() {
  if (retention.detached) {
    void finishRuntime("signal", 0);
    return;
  }
  if (!shuttingDown) shutdownBufferedBytes = process.stdin.readableLength;
  void shutdown();
  // There is no queued byte to preserve; wake an idle stdin iterator without
  // waiting for a future write or EOF. Otherwise serve() drains the snapshot.
  if (shutdownBufferedBytes === 0 && !retention.detached) process.stdin.destroy();
}

if (isCliEntry(import.meta.url)) {
  void serve();
  process.once("SIGINT", signalShutdown);
  process.once("SIGTERM", signalShutdown);
}
