import { fork as nodeFork } from "node:child_process";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  PRODUCT_VERSION,
  REALTIME_PROTOCOL_VERSION,
  SHA256_PATTERN,
  UUID_PATTERN,
} from "./constants.mjs";
import { normalizeOrchestratorFailure } from "./orchestrator-contract.mjs";
import { inspectPreflight, probePort } from "./unified-preflight.mjs";
import { windowsPrivateSuccessorReviewBinding } from "./windows-private-checkpoint-slot.mjs";

const CHANNEL = "teamforge-lifecycle-v1";
const MAXIMUM_HEALTH_BYTES = 65_536;
const DEFAULT_TIMEOUT_MILLISECONDS = 5_000;
// It checks everything it stored before it is ready, which takes longer after a long Session.
const COORDINATOR_START_MILLISECONDS = 30_000;

export class TeamForgeLifecycleError extends Error {
  constructor(code, message, details = undefined) {
    super(message);
    this.name = "TeamForgeLifecycleError";
    this.code = code;
    this.details = details;
  }
}

function fail(code, message, details) {
  throw new TeamForgeLifecycleError(code, message, details);
}

function validPort(value, allowZero = false) {
  return Number.isInteger(value) && value >= (allowZero ? 0 : 1) && value <= 65_535;
}

function normalizePath(value, fallback) {
  const candidate = String(value ?? fallback).trim();
  if (!candidate || candidate.includes("?") || candidate.includes("#")) {
    fail("invalid_lifecycle_config", "Lifecycle HTTP paths must be non-empty and contain no query or fragment.");
  }
  const normalized = `/${candidate.replace(/^\/+|\/+$/gu, "")}`;
  if (normalized === "/") fail("invalid_lifecycle_config", "Lifecycle paths cannot be the server root.");
  return normalized;
}

function displayHost(host) {
  if (host === "0.0.0.0") return "127.0.0.1";
  if (host === "::") return "::1";
  return host;
}

function httpUrl(host, port, requestPath) {
  const selected = displayHost(host);
  const authority = selected.includes(":") ? `[${selected}]` : selected;
  return `http://${authority}:${port}${requestPath}`;
}

function publicHandle(managerId, record, reused) {
  return Object.freeze({
    managerId,
    handleId: record.handleId,
    kind: record.kind,
    instanceId: record.instanceId,
    owned: record.owned,
    reused,
    pid: record.owned ? record.child?.pid ?? null : null,
    endpoint: record.endpoint,
    identity: record.identity,
  });
}

function externalHandle(managerId, kind, endpoint, identity) {
  return Object.freeze({
    managerId,
    handleId: randomUUID(),
    kind,
    instanceId: identity.lifecycleInstanceId ?? null,
    owned: false,
    reused: true,
    pid: null,
    endpoint,
    identity: Object.freeze({ ...identity }),
  });
}

function failure(code, message) {
  return normalizeOrchestratorFailure({ code, message });
}

async function responseTextBounded(response) {
  const declaredLength = Number(response.headers.get("content-length") ?? "0");
  if (Number.isFinite(declaredLength) && declaredLength > MAXIMUM_HEALTH_BYTES) {
    void response.body?.cancel().catch(() => {});
    fail("server_health_unverified", "Coordinator health response exceeds the bounded identity limit.");
  }
  if (!response.body) return "";
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let text = "";
  let bytesRead = 0;
  let complete = false;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) { complete = true; break; }
      bytesRead += value.byteLength;
      if (bytesRead > MAXIMUM_HEALTH_BYTES) {
        fail("server_health_unverified", "Coordinator health response exceeds the bounded identity limit.");
      }
      text += decoder.decode(value, { stream: true });
    }
    return text + decoder.decode();
  } finally {
    // Stop an oversized or aborted body; never wait for a remote cancellation reply.
    if (!complete) void reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}

export async function probeCoordinatorHealth({
  host = "127.0.0.1",
  port,
  healthPath = "/health",
  wsPath = "/ws",
  authToken = "",
  timeoutMilliseconds = 1_000,
  fetchImplementation = globalThis.fetch,
  expectedPrivateSuccessorBlocked = false,
} = {}) {
  if (!validPort(port)) fail("invalid_lifecycle_config", "Coordinator health probe requires a fixed port.");
  const expectedHealthPath = normalizePath(healthPath, "/health");
  const expectedWsPath = normalizePath(wsPath, "/ws");
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMilliseconds);
  timer.unref?.();
  let identity;
  try {
    const response = await fetchImplementation(httpUrl(host, port, expectedHealthPath), {
      method: "GET",
      redirect: "error",
      signal: controller.signal,
      headers: { accept: "application/json" },
    });
    if (response.status !== 200 || !/^application\/json\b/iu.test(response.headers.get("content-type") ?? "")) {
      void response.body?.cancel().catch(() => {});
      return Object.freeze({ state: "unverified", compatible: false, identity: null });
    }
    // The deadline covers the body read as well as receiving response headers.
    identity = JSON.parse(await responseTextBounded(response));
  } catch {
    return Object.freeze({ state: "unverified", compatible: false, identity: null });
  } finally {
    clearTimeout(timer);
  }
  const structurallyValid = identity && typeof identity === "object" && !Array.isArray(identity) &&
    identity.status === "ok" && identity.service === "unity-teamforge-server" &&
    typeof identity.serverVersion === "string" && Number.isInteger(identity.protocolVersion) &&
    typeof identity.healthPath === "string" && typeof identity.wsPath === "string" &&
    typeof identity.authenticationRequired === "boolean" &&
    (identity.lifecycleInstanceId === null || typeof identity.lifecycleInstanceId === "string");
  if (!structurallyValid) {
    return Object.freeze({ state: "unverified", compatible: false, identity: null });
  }
  const compatible = identity.serverVersion === PRODUCT_VERSION &&
    identity.protocolVersion === REALTIME_PROTOCOL_VERSION &&
    identity.healthPath === expectedHealthPath && identity.wsPath === expectedWsPath &&
    (identity.privateSuccessorBlocked===true)===expectedPrivateSuccessorBlocked;
  if (!compatible) {
    return Object.freeze({ state: "incompatible", compatible: false, identity: Object.freeze(identity) });
  }
  if (identity.authenticationRequired && !authToken) {
    return Object.freeze({ state: "authentication_required", compatible: false, identity: Object.freeze(identity) });
  }
  return Object.freeze({ state: "compatible", compatible: true, identity: Object.freeze(identity) });
}

function waitForChildMessage(child, predicate, timeoutMilliseconds, timeoutCode) {
  return new Promise((resolve, reject) => {
    let settled = false;
    const finish = (callback, value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      child.off("message", onMessage);
      child.off("error", onError);
      child.off("exit", onExit);
      callback(value);
    };
    const onMessage = (message) => {
      if (predicate(message)) finish(resolve, message);
    };
    const onError = () => finish(
      reject,
      new TeamForgeLifecycleError("lifecycle_child_failed", "Owned lifecycle child reported a process error."),
    );
    const onExit = (code, signal) => finish(
      reject,
      new TeamForgeLifecycleError(
        "lifecycle_child_exited",
        "Owned lifecycle child exited before completing the authenticated request.",
        { exitCode: code, signal: signal ?? null },
      ),
    );
    const timer = setTimeout(() => finish(
      reject,
      new TeamForgeLifecycleError(timeoutCode, "Owned lifecycle child did not respond before the timeout."),
    ), timeoutMilliseconds);
    timer.unref?.();
    child.on("message", onMessage);
    child.once("error", onError);
    child.once("exit", onExit);
  });
}

function sendAuthenticated(record, type, timeoutMilliseconds, payload = {}) {
  const replies = {status:"status", stop:"stopped", private_pause_prepare:"private_pause_prepared",
    private_pause_cancel:"private_pause_cancelled",private_pause_stop:"private_pause_stopped",
    private_successor_commit:"private_successor_committed"};
  const timeoutCode = type === "status" ? "lifecycle_status_timeout" :
    type === "stop" ? "graceful_stop_timeout" : type==="private_successor_commit"?"private_successor_commit_timeout":"private_pause_ipc_timeout";
  const requestId = randomUUID();
  const response = waitForChildMessage(
    record.child,
    (message) => message?.channel === CHANNEL && message.instanceId === record.instanceId &&
      message.requestId === requestId &&
      // Keep the existing status/stop reply contract (older children and
      // fixtures omit kind); the newly added private IPC has an exact kind.
      ((type === "status" || type === "stop") || message.kind === record.kind) &&
      (message.type === replies[type] || message.type === "failure"),
    timeoutMilliseconds,
    timeoutCode,
  );
  try { record.child.send({
    ...payload,
    channel: CHANNEL,
    type,
    instanceId: record.instanceId,
    token: record.token,
    requestId,
  }, (error) => {
    if (error) record.lastSendError = error.code ?? "ipc_send_failed";
  }); } catch (error) { record.lastSendError = error?.code ?? "ipc_send_failed"; }
  return response;
}

function waitForClose(child, timeoutMilliseconds) {
  if (child.exitCode !== null || child.signalCode !== null) {
    return Promise.resolve({ code: child.exitCode, signal: child.signalCode });
  }
  return new Promise((resolve, reject) => {
    const onClose = (code, signal) => {
      clearTimeout(timer);
      resolve({ code, signal: signal ?? null });
    };
    const timer = setTimeout(() => {
      child.off("close", onClose);
      reject(new TeamForgeLifecycleError("graceful_stop_timeout", "Owned child did not exit after stop."));
    }, timeoutMilliseconds);
    timer.unref?.();
    child.once("close", onClose);
  });
}

function seedCoreIdentity(value) {
  if (!value || typeof value !== "object" ||
      typeof value.projectId !== "string" || !value.projectId.trim() || value.projectId.length > 128 ||
      !UUID_PATTERN.test(value.projectUuid ?? "") ||
      typeof value.sessionId !== "string" || !value.sessionId.trim() || value.sessionId.length > 128 ||
      !Number.isInteger(value.baselineRevision) || value.baselineRevision < 1 ||
      !SHA256_PATTERN.test(value.manifestHash ?? "")) {
    fail("invalid_seed_identity", "Seed ownership requires exact Project, Session, revision, and manifest identity.");
  }
  return Object.freeze({
    projectId: value.projectId.trim(),
    projectUuid: value.projectUuid.toLowerCase(),
    sessionId: value.sessionId.trim(),
    baselineRevision: value.baselineRevision,
    manifestHash: value.manifestHash,
  });
}

function sameSeedCore(left, right) {
  return left.projectId === right.projectId && left.projectUuid === right.projectUuid &&
    left.sessionId === right.sessionId && left.baselineRevision === right.baselineRevision &&
    left.manifestHash === right.manifestHash;
}

function sameSeedIdentity(left, right) {
  return sameSeedCore(left, right) && left.endpoint === right.endpoint &&
    left.boundHost === right.boundHost && left.boundPort === right.boundPort &&
    left.transferTokenFingerprint === right.transferTokenFingerprint;
}

function seedKey(identity) {
  return [
    identity.projectId,
    identity.projectUuid,
    identity.sessionId,
    identity.baselineRevision,
    identity.manifestHash,
  ].join("\n");
}

// Match cli.mjs parseArguments exactly: the CLI consumes the LAST duplicate
// option. A lifecycle safety check must not inspect a different (first) value.
function lifecycleOptions(arguments_, command) {
  if (!Array.isArray(arguments_) || arguments_[0] !== command ||
      arguments_.some((value) => typeof value !== "string" || value.includes("\u0000"))) {
    fail("invalid_seed_lifecycle_command", `Lifecycle manager accepts only the existing ${command} CLI command.`);
  }
  const options = new Map();
  for (let index = 1; index < arguments_.length; index += 1) {
    const argument = arguments_[index];
    if (!argument.startsWith("--")) {
      fail("invalid_seed_lifecycle_command", "Lifecycle CLI cannot contain extra positional arguments.");
    }
    const equals = argument.indexOf("=");
    const name = argument.slice(2, equals < 0 ? undefined : equals);
    if (!name || options.has(name)) {
      fail("invalid_seed_lifecycle_command", "Lifecycle CLI options must be named and unique.");
    }
    let value;
    if (equals >= 0) {
      value = argument.slice(equals + 1);
    } else if (arguments_[index + 1] !== undefined && !arguments_[index + 1].startsWith("--")) {
      value = arguments_[++index];
    } else {
      value = true;
    }
    options.set(name, value);
  }
  return options;
}

function rejectLifecycleOptions(options, forbidden, message) {
  if (Array.from(options.keys()).some((name) => forbidden.includes(name) || name.startsWith("auth-token"))) {
    fail("invalid_seed_lifecycle_command", message);
  }
}

function validateSeedArguments(arguments_, port) {
  const options = lifecycleOptions(arguments_, "seed");
  rejectLifecycleOptions(options, ["once"],
    "Lifecycle Seed cannot use --once or command-line credentials; pass credentials through the child environment.");
  for (const name of ["managed-root", "launch-settings"]) {
    const value = options.get(name);
    if (value !== undefined && (typeof value !== "string" || !path.isAbsolute(value))) {
      fail("invalid_seed_lifecycle_command", `--${name} must be absolute for lifecycle management.`);
    }
  }
  const commandPort = options.get("port");
  if (typeof commandPort !== "string" || Number(commandPort) !== port) {
    fail("invalid_seed_lifecycle_command", "Seed CLI --port must exactly match the lifecycle request.");
  }
}

function validatePublishingSeedArguments(arguments_, port) {
  const options = lifecycleOptions(arguments_, "publish");
  rejectLifecycleOptions(options, ["once", "confirm-publish"],
    "Publishing Seed confirmation is authenticated IPC only; --once, --confirm-publish, and command-line credentials are forbidden.");
  const launchSettings = options.get("launch-settings");
  if (typeof launchSettings !== "string" || !path.isAbsolute(launchSettings)) {
    fail("invalid_seed_lifecycle_command", "Publishing Seed requires an absolute Unity launch-settings path.");
  }
  const commandPort = options.get("port");
  if (typeof commandPort !== "string" || Number(commandPort) !== port) {
    fail("invalid_seed_lifecycle_command", "Publish CLI --port must exactly match the lifecycle request.");
  }
}

function drain(stream) {
  if (!stream) return;
  stream.on("data", () => {});
}

export class TeamForgeProcessLifecycleManager {
  constructor({
    workspaceRoot,
    forkProcess = nodeFork,
    fetchImplementation = globalThis.fetch,
    portProbe = probePort,
    preflight = inspectPreflight,
    platform = process.platform,
  } = {}) {
    if (!workspaceRoot) fail("invalid_lifecycle_config", "Lifecycle manager requires a workspace root.");
    this.workspaceRoot = path.resolve(workspaceRoot);
    this.managerId = randomUUID();
    this.forkProcess = forkProcess;
    this.fetchImplementation = fetchImplementation;
    this.portProbe = portProbe;
    this.preflight = preflight;
    this.platform = platform;
    this.records = new Map();
    this.coordinatorKeys = new Map();
    this.seedKeys = new Map();
  }

  async #runtime() {
    const result = await this.preflight({
      workspaceRoot: this.workspaceRoot,
      serverPort: 0,
      seedPort: 0,
    });
    const blocking = result.failures.find((item) => item.kind === "dependencies_not_ready");
    if (blocking) fail(blocking.rawCode, blocking.message, { failure: blocking });
    return result;
  }

  #spawn(modulePath, arguments_, env, nodeExecutable) {
    const child = this.forkProcess(modulePath, arguments_, {
      cwd: this.workspaceRoot,
      env,
      execPath: nodeExecutable,
      stdio: ["ignore", "pipe", "pipe", "ipc"],
      windowsHide: true,
      serialization: "json",
    });
    drain(child.stdout);
    drain(child.stderr);
    return child;
  }

  async #ownedStatus(record, timeoutMilliseconds) {
    if (record.child.exitCode !== null || record.child.signalCode !== null || !record.child.connected) {
      return null;
    }
    try {
      const message = await sendAuthenticated(record, "status", timeoutMilliseconds);
      return message.type === "status" && !message.stopping ? message : null;
    } catch {
      return null;
    }
  }

  #forgetExitedBeforeReplacement(record) {
    // Failed IPC/health verification does not prove the child exited. Retain
    // its reuse key and cleanup ownership until exit or an explicit stop.
    if (record.child.exitCode === null && record.child.signalCode === null) {
      fail(
        "lifecycle_identity_mismatch",
        `Previously owned ${record.kind} could not be verified. Retry verification or stop the owned child before replacing it.`,
      );
    }
    this.#forget(record);
  }

  async ensureCoordinator({
    host = "127.0.0.1",
    port = 5080,
    healthPath = "/health",
    wsPath = "/ws",
    authToken = "",
    timeoutMilliseconds = DEFAULT_TIMEOUT_MILLISECONDS,
    startMilliseconds = timeoutMilliseconds === DEFAULT_TIMEOUT_MILLISECONDS ? COORDINATOR_START_MILLISECONDS : timeoutMilliseconds,
    environment = {},
    requireOwnedStore = false,
    ownedProjectId = "",
    ownedSessionId = "",
    ownedProjectUuid = "",
    ownedLegacyStore = false,
    resumeOwnedStore = false,
    expectedPublishedDescriptorHash = "",
    generationDescriptorHash = "",
    enablePrivateOfflinePause = false,
    privateSuccessorCut = null,
  } = {}) {
    if (typeof host !== "string" || !host.trim() || !validPort(port, true)) {
      fail("invalid_lifecycle_config", "Coordinator host/port are invalid.");
    }
    const selectedHost = host.trim();
    const ownedStore = requireOwnedStore ? environment.TEAMFORGE_DURABLE_SESSION_DB : null;
    if (requireOwnedStore && (typeof ownedStore !== "string" || !path.isAbsolute(ownedStore))) {
      fail("invalid_lifecycle_config", "An owned Coordinator requires an absolute Session generation path.");
    }
    if (typeof ownedProjectId !== "string" || ownedProjectId.length > 128 ||
        (ownedProjectId && (!requireOwnedStore || !ownedProjectId.trim()))) {
      fail("invalid_lifecycle_config", "A scoped Coordinator requires a valid owned Host project.");
    }
    if (typeof ownedSessionId !== "string" || ownedSessionId.length > 128 ||
        (ownedSessionId && (!ownedProjectId || !ownedSessionId.trim()))) {
      fail("invalid_lifecycle_config", "Only a scoped Coordinator serves one Session.");
    }
    if (typeof ownedLegacyStore !== "boolean" ||
        (ownedLegacyStore && (!requireOwnedStore || ownedProjectId))) {
      fail("invalid_lifecycle_config", "Legacy Session recovery must use an owned store.");
    }
    const selectedProjectId = ownedProjectId.trim();
    if (typeof ownedProjectUuid !== "string" ||
        (selectedProjectId ? !UUID_PATTERN.test(ownedProjectUuid) || ownedProjectUuid!==ownedProjectUuid.toLowerCase() : ownedProjectUuid !== "")) {
      fail("invalid_lifecycle_config", "A scoped Coordinator requires the exact owned Project UUID.");
    }
    if (typeof generationDescriptorHash !== "string" ||
        (selectedProjectId ? !/^[a-f0-9]{64}$/u.test(generationDescriptorHash) : generationDescriptorHash !== "")) {
      fail("invalid_lifecycle_config", "A scoped Coordinator requires the exact approved Session descriptor hash.");
    }
    if (typeof resumeOwnedStore !== "boolean" || (resumeOwnedStore && !selectedProjectId)) {
      fail("invalid_lifecycle_config", "Existing-only Session startup requires a scoped Host project.");
    }
    if(typeof expectedPublishedDescriptorHash!=="string" ||
        (expectedPublishedDescriptorHash!==""&&(!selectedProjectId||resumeOwnedStore||!SHA256_PATTERN.test(expectedPublishedDescriptorHash))))
      fail("invalid_lifecycle_config","New owned generation requires the exact reviewed predecessor or no prior publication.");
    if (typeof enablePrivateOfflinePause !== "boolean" || (enablePrivateOfflinePause && !selectedProjectId))
      fail("invalid_lifecycle_config","Private pause requires a scoped owned Coordinator.");
    const successorText=privateSuccessorCut===null?"":JSON.stringify(privateSuccessorCut);
    if(privateSuccessorCut!==null && (!enablePrivateOfflinePause || !resumeOwnedStore ||
        privateSuccessorCut?.projectId!==selectedProjectId || privateSuccessorCut?.candidateDescriptorHash!==generationDescriptorHash ||
        Buffer.byteLength(successorText)>96*1024))
      fail("invalid_lifecycle_config","The private successor requires an exact reviewed owned cut.");
    const ownedStoreFingerprint = ownedStore
      ? createHash("sha256").update(JSON.stringify([ownedStore, selectedProjectId, ownedProjectUuid, ownedLegacyStore, generationDescriptorHash,enablePrivateOfflinePause,successorText,ownedSessionId.trim()])).digest("hex") : null;
    const refuseForeignStore = () => fail("lifecycle_identity_mismatch",
      "The Coordinator endpoint does not own this Session generation. The previous Session was not archived. Stop the other Host or select a different endpoint.");
    const selectedHealthPath = normalizePath(healthPath, "/health");
    const selectedWsPath = normalizePath(wsPath, "/ws");
    if (selectedHealthPath === selectedWsPath) {
      fail("invalid_lifecycle_config", "Coordinator health and WebSocket paths must differ.");
    }
    const runtime = await this.#runtime();
    // An owned Coordinator cannot adopt a different access code in place.
    // Keep the reuse key independent of credentials so even empty/non-empty
    // transitions cannot bypass ownership checks or start a second child.
    const key = `${selectedHost}\n${port}\n${selectedHealthPath}\n${selectedWsPath}`;
    const authFingerprint = createHash("sha256").update(String(authToken)).digest("hex");
    const existingId = this.coordinatorKeys.get(key);
    const existing = existingId ? this.records.get(existingId) : null;
    if (existing && existing.authFingerprint !== authFingerprint) {
      // Only a confirmed exit permits a replacement with a new access code.
      // A live child must remain tracked for explicit authenticated shutdown.
      if (existing.child.exitCode === null && existing.child.signalCode === null) {
        fail("lifecycle_identity_mismatch", "Stop the owned Coordinator before changing its access code.");
      }
      this.#forget(existing);
    } else if (existing) {
      const status = await this.#ownedStatus(existing, timeoutMilliseconds);
      if (status) {
        const health = await probeCoordinatorHealth({
          host: existing.endpoint.host,
          port: existing.endpoint.port,
          expectedPrivateSuccessorBlocked:Boolean(successorText),
          healthPath: selectedHealthPath,
          wsPath: selectedWsPath,
          authToken,
          timeoutMilliseconds,
          fetchImplementation: this.fetchImplementation,
        });
        if (health.compatible && health.identity.lifecycleInstanceId === existing.instanceId) {
          if (existing.ownedStoreFingerprint !== ownedStoreFingerprint) refuseForeignStore();
          return publicHandle(this.managerId, existing, true);
        }
      }
      this.#forgetExitedBeforeReplacement(existing);
    }

    if (port > 0) {
      const portState = await this.portProbe({
        host: selectedHost,
        port,
        timeoutMilliseconds: Math.min(timeoutMilliseconds, 1_000),
      });
      if (portState.state !== "no_listener") {
        if (portState.state !== "occupied_unverified") {
          fail("port_conflict", `Coordinator port ${selectedHost}:${port} cannot be safely classified.`);
        }
        const health = await probeCoordinatorHealth({
          host: selectedHost,
          port,
          healthPath: selectedHealthPath,
          wsPath: selectedWsPath,
          authToken,
          timeoutMilliseconds,
          fetchImplementation: this.fetchImplementation,
        });
        if (health.state === "authentication_required") {
          fail("server_authentication_unavailable", "Compatible TeamForge Server requires authentication.");
        }
        if (!health.compatible) {
          fail("port_conflict", "Port accepts connections but verified compatible TeamForge health identity is absent.");
        }
        if (requireOwnedStore) refuseForeignStore();
        return externalHandle(this.managerId, "coordinator", Object.freeze({
          host: selectedHost,
          port,
          healthPath: selectedHealthPath,
          wsPath: selectedWsPath,
          url: httpUrl(selectedHost, port, ""),
        }), health.identity);
      }
    }

    const instanceId = randomUUID();
    const token = randomBytes(32).toString("base64url");
    const childPath = path.resolve(
      path.dirname(fileURLToPath(import.meta.url)),
      "..", "..", "server", "src", "lifecycle-child.mjs",
    );
    const env = {
      ...process.env,
      ...environment,
      TEAMFORGE_HOST: selectedHost,
      TEAMFORGE_PORT: String(port),
      TEAMFORGE_HEALTH_PATH: selectedHealthPath,
      TEAMFORGE_WS_PATH: selectedWsPath,
      TEAMFORGE_AUTH_TOKEN: String(authToken),
      TEAMFORGE_LIFECYCLE_INSTANCE_ID: instanceId,
      TEAMFORGE_LIFECYCLE_TOKEN: token,
      TEAMFORGE_LIFECYCLE_OWNED_PROJECT_ID: selectedProjectId,
      TEAMFORGE_LIFECYCLE_OWNED_SESSION_ID: ownedSessionId.trim(),
      TEAMFORGE_LIFECYCLE_OWNED_PROJECT_UUID: ownedProjectUuid,
      TEAMFORGE_LIFECYCLE_GENERATION_DESCRIPTOR_HASH: generationDescriptorHash,
      TEAMFORGE_LIFECYCLE_RESUME_OWNED_STORE: resumeOwnedStore ? "1" : "0",
      TEAMFORGE_LIFECYCLE_EXPECTED_PUBLISHED_DESCRIPTOR_HASH: expectedPublishedDescriptorHash,
      TEAMFORGE_LIFECYCLE_OWNED_LEGACY: ownedLegacyStore ? "1" : "0",
      TEAMFORGE_LIFECYCLE_PRIVATE_OFFLINE_PAUSE: enablePrivateOfflinePause ? "1" : "0",
      TEAMFORGE_LIFECYCLE_PRIVATE_SUCCESSOR_CUT: successorText,
    };
    const child = this.#spawn(childPath, [], env, runtime.runtimeStrategy.nodeExecutable);
    const record = {
      handleId: randomUUID(),
      kind: "coordinator",
      instanceId,
      token,
      authFingerprint,
      ownedStoreFingerprint,
      privatePauseIdentity:enablePrivateOfflinePause && !successorText ? {projectId:selectedProjectId,descriptorHash:generationDescriptorHash} : null,
      privateSuccessorIdentity:successorText?{projectId:selectedProjectId,descriptorHash:generationDescriptorHash,previousDescriptorHash:privateSuccessorCut.previousDescriptorHash,reviewBinding:privateSuccessorCut.reviewBinding}:null,
      child,
      owned: true,
      endpoint: null,
      identity: null,
      key,
      startupPending: true,
      startupCancelled: false,
      startupStopPromise: null,
    };
    // Forking proves ownership of this child, even before it can prove service
    // identity. Keep it reachable for cleanup without publishing a reuse key.
    this.records.set(record.handleId, record);
    try {
      const ready = await waitForChildMessage(
        child,
        (message) => message?.channel === CHANNEL &&
          (message.type === "ready" || (message.type === "failure" && ["durable_store_busy","durable_generation_fence_unverified"].includes(message.code))) &&
          message.kind === "coordinator" && message.instanceId === instanceId,
        startMilliseconds,
        "coordinator_start_timeout",
      );
      if (record.startupCancelled) fail("operation_cancelled", "Coordinator startup was stopped before readiness.");
      if (ready.type === "failure") {
        if(ready.code==="durable_generation_fence_unverified")
          fail("owner_metadata_mismatch","The owned Session selection changed or could not be verified before opening. Review the approved Baseline again.");
        fail("durable_store_busy", "The Session store is busy. If a previous Host is still using it, stop that Host normally, then retry. Changing ports does not release the store.");
      }
      const endpoint = Object.freeze({
        host: ready.endpoint.host,
        port: ready.endpoint.port,
        healthPath: ready.endpoint.healthPath,
        wsPath: ready.endpoint.wsPath,
        url: httpUrl(ready.endpoint.host, ready.endpoint.port, ""),
      });
      const health = await probeCoordinatorHealth({
        host: endpoint.host,
        port: endpoint.port,
        expectedPrivateSuccessorBlocked:Boolean(successorText),
        healthPath: endpoint.healthPath,
        wsPath: endpoint.wsPath,
        authToken,
        timeoutMilliseconds,
        fetchImplementation: this.fetchImplementation,
      });
      if (record.startupCancelled) fail("operation_cancelled", "Coordinator startup was stopped during identity verification.");
      if (!health.compatible || health.identity.lifecycleInstanceId !== instanceId) {
        fail("lifecycle_identity_mismatch", "Started Coordinator did not present its exact lifecycle identity.");
      }
      record.endpoint = endpoint;
      record.identity = health.identity;
      record.startupPending = false;
      this.coordinatorKeys.set(key, record.handleId);
      return publicHandle(this.managerId, record, false);
    } catch (error) {
      if (this.records.get(record.handleId) === record) {
        try {
          // Only this freshly forked Coordinator is eligible for forced cleanup.
          await this.#stop(publicHandle(this.managerId, record, false), "coordinator", {
            timeoutMilliseconds, forceOwnedAfterTimeout: true,
          });
        } catch {
          // Preserve the startup failure; retain ownership so stopAll can retry.
          if (error instanceof TeamForgeLifecycleError) {
            error.details = { ...error.details, cleanupFailed: true };
          }
        }
      }
      throw error;
    }
  }

  async ensureSeed({
    arguments: arguments_,
    expectedIdentity,
    host = "127.0.0.1",
    port = 0,
    timeoutMilliseconds = DEFAULT_TIMEOUT_MILLISECONDS,
    startMilliseconds = timeoutMilliseconds,
    environment = {},
  } = {}) {
    if (typeof host !== "string" || !host.trim() || !validPort(port, true)) {
      fail("invalid_lifecycle_config", "Seed host/port are invalid.");
    }
    validateSeedArguments(arguments_, port);
    const expected = seedCoreIdentity(expectedIdentity);
    const runtime = await this.#runtime();
    const key = seedKey(expected);
    const existingId = this.seedKeys.get(key);
    const existing = existingId ? this.records.get(existingId) : null;
    if (existing) {
      const status = await this.#ownedStatus(existing, timeoutMilliseconds);
      if (status?.identity && sameSeedIdentity(status.identity, existing.identity)) {
        return publicHandle(this.managerId, existing, true);
      }
      this.#forgetExitedBeforeReplacement(existing);
    }

    if (port > 0) {
      const portState = await this.portProbe({
        host,
        port,
        timeoutMilliseconds: Math.min(timeoutMilliseconds, 1_000),
      });
      if (portState.state !== "no_listener") {
        const ownedAtPort = Array.from(this.records.values()).find(
          (record) => record.kind === "seed" && record.owned && record.identity?.boundPort === port &&
            record.identity?.boundHost === host,
        );
        if (ownedAtPort && sameSeedCore(ownedAtPort.identity, expected)) {
          const status = await this.#ownedStatus(ownedAtPort, timeoutMilliseconds);
          if (status?.identity && sameSeedIdentity(status.identity, ownedAtPort.identity)) {
            return publicHandle(this.managerId, ownedAtPort, true);
          }
        }
        fail("port_conflict", "Direct Seed port is occupied without exact orchestrator-owned Seed identity.");
      }
    }

    const instanceId = randomUUID();
    const token = randomBytes(32).toString("base64url");
    const childPath = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "cli.mjs");
    const env = {
      ...process.env,
      ...environment,
      TEAMFORGE_LIFECYCLE_INSTANCE_ID: instanceId,
      TEAMFORGE_LIFECYCLE_TOKEN: token,
    };
    const child = this.#spawn(childPath, arguments_, env, runtime.runtimeStrategy.nodeExecutable);
    const record = {
      handleId: randomUUID(),
      kind: "seed",
      instanceId,
      token,
      child,
      owned: true,
      endpoint: null,
      identity: null,
      key,
      startupPending: true,
      startupCancelled: false,
      startupStopPromise: null,
    };
    // A forked Seed is owned before readiness, even if it never reports identity.
    this.records.set(record.handleId, record);
    try {
      let ready;
      try {
        ready = await waitForChildMessage(
          child,
          (message) => message?.channel === CHANNEL &&
            (message.type === "ready" || message.type === "failure") &&
            message.kind === "seed" && message.instanceId === instanceId,
          startMilliseconds,
          "seed_start_timeout",
        );
      } catch (error) {
        if (record.startupCancelled) fail("operation_cancelled", "Seed startup was stopped before readiness.");
        if (port > 0) {
          fail("port_conflict", "Direct Seed could not bind or prove ownership on the requested port.", {
            causeCode: error.code,
          });
        }
        throw error;
      }
      if (record.startupCancelled) fail("operation_cancelled", "Seed startup was stopped before readiness.");
      if (ready.type === "failure") {
        fail(ready.code ?? "lifecycle_child_failed", "Direct Seed child failed before readiness.");
      }
      if (!sameSeedCore(ready.identity ?? {}, expected) || !validPort(ready.identity.boundPort) ||
          ready.identity.boundHost !== host || (port > 0 && ready.identity.boundPort !== port) ||
          !SHA256_PATTERN.test(ready.identity.transferTokenFingerprint ?? "")) {
        fail("lifecycle_identity_mismatch", "Started Seed did not report the exact requested ownership identity.");
      }
      const identity = Object.freeze({ ...ready.identity });
      record.endpoint = Object.freeze({
        host: identity.boundHost,
        port: identity.boundPort,
        url: identity.endpoint,
      });
      record.identity = identity;
      if (record.startupCancelled) fail("operation_cancelled", "Seed startup was stopped before publication.");
      record.startupPending = false;
      this.seedKeys.set(key, record.handleId);
      return publicHandle(this.managerId, record, false);
    } catch (error) {
      await this.#cleanupFailedSeedStartup(record, error, timeoutMilliseconds);
      throw error;
    }
  }

  async ensurePublishingSeed({
    arguments: arguments_,
    expectedIdentity,
    publishReviewFingerprint,
    host = "127.0.0.1",
    port = 0,
    timeoutMilliseconds = DEFAULT_TIMEOUT_MILLISECONDS,
    startMilliseconds = timeoutMilliseconds,
    environment = {},
  } = {}) {
    if (typeof host !== "string" || !host.trim() || !validPort(port, true) ||
        !SHA256_PATTERN.test(publishReviewFingerprint ?? "")) {
      fail("invalid_lifecycle_config", "Publishing Seed host, port, or review fingerprint is invalid.");
    }
    validatePublishingSeedArguments(arguments_, port);
    const expected = seedCoreIdentity(expectedIdentity);
    const runtime = await this.#runtime();
    if (this.seedKeys.has(seedKey(expected))) {
      fail("source_changed", "The exact Baseline is already managed; create a fresh Publish review before another commit.");
    }
    if (port > 0) {
      const portState = await this.portProbe({
        host,
        port,
        timeoutMilliseconds: Math.min(timeoutMilliseconds, 1_000),
      });
      if (portState.state !== "no_listener") {
        fail("port_conflict", "Direct Seed publish port is occupied without exact orchestrator ownership.");
      }
    }

    const instanceId = randomUUID();
    const token = randomBytes(32).toString("base64url");
    const childPath = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "cli.mjs");
    const env = {
      ...process.env,
      ...environment,
      TEAMFORGE_LIFECYCLE_INSTANCE_ID: instanceId,
      TEAMFORGE_LIFECYCLE_TOKEN: token,
    };
    const child = this.#spawn(childPath, arguments_, env, runtime.runtimeStrategy.nodeExecutable);
    const record = {
      handleId: randomUUID(),
      kind: "seed",
      instanceId,
      token,
      child,
      owned: true,
      endpoint: null,
      identity: null,
      key: seedKey(expected),
      startupPending: true,
      startupCancelled: false,
      startupStopPromise: null,
    };
    this.records.set(record.handleId, record);
    try {
      const reviewMessage = await waitForChildMessage(
        child,
        (message) => message?.channel === CHANNEL && message.instanceId === instanceId &&
          message.kind === "seed" && (message.type === "publish_review" || message.type === "failure"),
        startMilliseconds,
        "publish_review_timeout",
      ).catch((error) => {
        if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before review.");
        throw error;
      });
      if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before review.");
      if (reviewMessage.type === "failure") {
        fail(reviewMessage.code ?? "lifecycle_child_failed", "Publishing Seed failed before review confirmation.");
      }
      if (reviewMessage.fingerprint !== publishReviewFingerprint) {
        child.send({
          channel: CHANNEL,
          type: "cancel_publish",
          instanceId,
          token,
        }, () => {});
        await waitForClose(child, timeoutMilliseconds).catch(() => {});
        fail("source_changed", "Source or Publish base changed after review; re-review is required.");
      }

      const readyPromise = waitForChildMessage(
        child,
        (message) => message?.channel === CHANNEL && message.instanceId === instanceId &&
          message.kind === "seed" && (message.type === "ready" || message.type === "failure"),
        startMilliseconds,
        "seed_start_timeout",
      );
      // No Publish confirmation is sent until the review fingerprint matches.
      if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before confirmation.");
      child.send({
        channel: CHANNEL,
        type: "confirm_publish",
        instanceId,
        token,
        confirmation: "PUBLISH",
        fingerprint: publishReviewFingerprint,
      }, () => {});
      const ready = await readyPromise.catch((error) => {
        if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before readiness.");
        throw error;
      });
      if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before readiness.");
      if (ready.type === "failure") {
        fail(ready.code ?? "lifecycle_child_failed", "Publishing Seed failed before readiness.");
      }
      if (ready.published !== true || !sameSeedCore(ready.identity ?? {}, expected) ||
          !validPort(ready.identity.boundPort) || ready.identity.boundHost !== host ||
          (port > 0 && ready.identity.boundPort !== port) ||
          !SHA256_PATTERN.test(ready.identity.transferTokenFingerprint ?? "")) {
        fail("lifecycle_identity_mismatch", "Published Seed did not prove the exact approved Baseline identity.");
      }
      const identity = Object.freeze({ ...ready.identity });
      record.endpoint = Object.freeze({
        host: identity.boundHost, port: identity.boundPort, url: identity.endpoint,
      });
      record.identity = identity;
      record.key = seedKey(identity);
      if (record.startupCancelled) fail("operation_cancelled", "Publishing Seed was stopped before publication.");
      record.startupPending = false;
      this.seedKeys.set(record.key, record.handleId);
      return publicHandle(this.managerId, record, false);
    } catch (error) {
      await this.#cleanupFailedSeedStartup(record, error, timeoutMilliseconds);
      throw error;
    }
  }

  async #cleanupFailedSeedStartup(record, error, timeoutMilliseconds) {
    if (this.records.get(record.handleId) !== record) return;
    try {
      // Only this manager's freshly forked Seed may receive force fallback.
      await this.#stop(publicHandle(this.managerId, record, false), "seed", {
        timeoutMilliseconds, forceOwnedAfterTimeout: true,
      });
    } catch {
      // Keep the original failure and retain ownership for stopAll retry.
      if (error instanceof TeamForgeLifecycleError) {
        error.details = { ...error.details, cleanupFailed: true };
      }
    }
  }

  async seedStatus(handle, { timeoutMilliseconds = DEFAULT_TIMEOUT_MILLISECONDS } = {}) {
    if (!handle || handle.kind !== "seed" || handle.managerId !== this.managerId || !handle.owned) {
      return null;
    }
    const record = this.records.get(handle.handleId);
    if (!record || record.instanceId !== handle.instanceId || record.kind !== "seed") {
      return null;
    }
    return this.#ownedStatus(record, timeoutMilliseconds);
  }

  async #stop(handle, expectedKind, {
    timeoutMilliseconds = DEFAULT_TIMEOUT_MILLISECONDS,
    forceOwnedAfterTimeout = false,
  } = {}) {
    if (!handle || handle.kind !== expectedKind || handle.managerId !== this.managerId || !handle.owned) {
      return Object.freeze({
        state: "needs_action",
        stopped: false,
        owned: false,
        failure: failure("operation_cancelled", "Lifecycle stop refused because ownership is not proven."),
      });
    }
    const record = this.records.get(handle.handleId);
    if (!record || record.instanceId !== handle.instanceId || record.kind !== expectedKind) {
      return Object.freeze({
        state: "needs_action",
        stopped: false,
        owned: false,
        failure: failure("operation_cancelled", "Lifecycle stop refused because ownership is stale or unknown."),
      });
    }
    if (record.startupPending) {
      record.startupCancelled = true;
      if (!record.startupStopPromise) {
        record.startupStopForce = forceOwnedAfterTimeout;
        record.startupStopPromise = this.#stopOwnedRecord(record, { timeoutMilliseconds, forceOwnedAfterTimeout });
      }
      const stopping = record.startupStopPromise;
      const stoppingCanForce = record.startupStopForce;
      try {
        return await stopping;
      } catch (error) {
        // An authorized failed-start cleanup can join an ordinary Stop, but
        // must not inherit its refusal to force a freshly owned child.
        // Only retry after the shared attempt settles, with ownership intact.
        if (!forceOwnedAfterTimeout || stoppingCanForce || this.records.get(record.handleId) !== record) {
          throw error;
        }
        if (record.startupStopPromise === stopping) record.startupStopPromise = null;
        return this.#stop(handle, expectedKind, { timeoutMilliseconds, forceOwnedAfterTimeout: true });
      } finally {
        if (record.startupStopPromise === stopping) record.startupStopPromise = null;
      }
    }
    return this.#stopOwnedRecord(record, { timeoutMilliseconds, forceOwnedAfterTimeout });
  }

  #finishAlreadyExitedOwnedRecord(record) {
    // An exited child is no longer running, but its ownership record must be
    // retired. This applies after readiness as well as during startup.
    this.#forget(record);
    return Object.freeze({
      state: "idle", stopped: true, owned: true, graceful: false, forced: false,
      method: "already_exited", platform: this.platform,
      exitCode: record.child.exitCode, signal: record.child.signalCode,
    });
  }

  async #stopOwnedRecord(record, { timeoutMilliseconds, forceOwnedAfterTimeout }) {
    if (record.child.exitCode !== null || record.child.signalCode !== null) {
      return this.#finishAlreadyExitedOwnedRecord(record);
    }
    try {
      const stopped = await sendAuthenticated(record, "stop", timeoutMilliseconds);
      if (stopped.type === "failure" || stopped.graceful !== true) {
        fail("lifecycle_child_failed", "Owned child did not confirm graceful shutdown.");
      }
      const closed = await waitForClose(record.child, timeoutMilliseconds);
      this.#forget(record);
      return Object.freeze({
        state: "idle",
        stopped: true,
        owned: true,
        graceful: true,
        forced: false,
        method: "authenticated_ipc",
        platform: this.platform,
        exitCode: closed.code,
        signal: closed.signal,
      });
    } catch (error) {
      // The child may exit between the initial liveness check and IPC/close.
      // Only actual exit evidence permits forgetting its ownership record.
      if (record.child.exitCode !== null || record.child.signalCode !== null) {
        return this.#finishAlreadyExitedOwnedRecord(record);
      }
      if (!forceOwnedAfterTimeout) throw error;
      record.child.kill("SIGKILL");
      const closed = await waitForClose(record.child, timeoutMilliseconds);
      this.#forget(record);
      return Object.freeze({
        state: "idle",
        stopped: true,
        owned: true,
        graceful: false,
        forced: true,
        method: "owned_child_force_fallback",
        platform: this.platform,
        exitCode: closed.code,
        signal: closed.signal,
      });
    }
  }

  #forget(record) {
    this.records.delete(record.handleId);
    if (record.kind === "coordinator" && this.coordinatorKeys.get(record.key) === record.handleId) {
      this.coordinatorKeys.delete(record.key);
    }
    if (record.kind === "seed" && this.seedKeys.get(record.key) === record.handleId) {
      this.seedKeys.delete(record.key);
    }
  }

  async #privatePauseRequest(handle, type, input, timeoutMilliseconds) {
    const record = handle?.managerId === this.managerId && handle.owned && handle.kind === "coordinator"
      ? this.records.get(handle.handleId) : null;
    const identity = record?.privatePauseIdentity;
    if (!identity || record.kind !== "coordinator" || record.instanceId !== handle.instanceId ||
        record.startupPending || record.child.exitCode !== null || record.child.signalCode !== null ||
        !record.child.connected || input.projectId !== identity.projectId ||
        input.descriptorHash !== identity.descriptorHash)
      fail("private_pause_unavailable","Private pause requires this manager's exact live owned Coordinator.");
    const result = await sendAuthenticated(record,type,timeoutMilliseconds,input);
    if (result.type === "failure") fail(result.code,"Owned Coordinator refused the private pause request.");
    return result;
  }

  async prepareCoordinatorOfflinePause(handle, {projectId,descriptorHash,ttlMilliseconds=30_000}={}) {
    // Retain the exact random handle at the requester before sending. If the
    // child fences A but its response is lost, cancel only our own attempt.
    const token=randomUUID();
    try {
      const result = await this.#privatePauseRequest(handle,"private_pause_prepare",
        {projectId,descriptorHash,ttlMilliseconds,pauseToken:token},10_000);
      const pause=result.pause;
      if (!pause || pause.projectId!==projectId || pause.descriptorHash!==descriptorHash ||
          pause.token!==token || !Array.isArray(pause.checkpoints) || !pause.checkpoints.length ||
          pause.checkpoints.length>128 || pause.commitPermitted!==false || pause.editorResumePermitted!==false)
        fail("private_pause_unavailable","Owned Coordinator did not prove the expected private pause.");
      return pause;
    } catch(error) {
      try { await this.cancelCoordinatorOfflinePause(handle,{projectId,descriptorHash,token}); }
      catch { /* a lost IPC path cannot be called recovered; the fence still expires */ }
      throw error;
    }
  }

  async cancelCoordinatorOfflinePause(handle,{projectId,descriptorHash,token}={}) {
    if (typeof token!=="string" || !/^[a-f0-9-]{36}$/u.test(token)) return false;
    const result=await this.#privatePauseRequest(handle,"private_pause_cancel",{projectId,descriptorHash,pauseToken:token},10_000);
    return result.cancelled===true;
  }

  async stopCoordinatorOfflinePause(handle,{projectId,descriptorHash,token,checkpoints}={}) {
    if(typeof token!=="string" || !Array.isArray(checkpoints) || !checkpoints.length || checkpoints.length>128)
      fail("private_pause_unavailable","An exact live cut is required for controlled shutdown.");
    const record=this.records.get(handle?.handleId);
    const reply=await this.#privatePauseRequest(handle,"private_pause_stop",
      {projectId,descriptorHash,pauseToken:token,checkpoints:structuredClone(checkpoints)},10_000);
    if(reply.graceful!==true || reply.pauseToken!==token)
      fail("private_pause_stop_unconfirmed","The owned Coordinator did not confirm this exact cut.");
    const closed=await waitForClose(record.child,10_000);
    if(closed.code!==0 || closed.signal!==null)
      fail("private_pause_stop_unconfirmed","The owned Coordinator did not exit cleanly.");
    this.#forget(record);
    return Object.freeze({stopped:true,owned:true,graceful:true,forced:false,method:"private_pause_stop",exitCode:closed.code,signal:closed.signal});
  }

  async commitCoordinatorPrivateSuccessor(handle,{confirmation,pin,options}={}){
    const record=handle?.managerId===this.managerId&&handle.owned&&handle.kind==="coordinator"
      ?this.records.get(handle.handleId):null;
    const identity=record?.privateSuccessorIdentity;
    if(!identity||record.instanceId!==handle.instanceId||record.startupPending||
       record.child.exitCode!==null||record.child.signalCode!==null||!record.child.connected||
       confirmation!=="COMMIT_REVIEWED_B"||pin?.descriptorHash!==identity.previousDescriptorHash||
       options?.expectedDescriptorHash!==identity.descriptorHash)
      fail("private_successor_unavailable","The exact live reviewed successor is required.");
    if(process.platform==="win32"){
      let binding;
      try{binding=windowsPrivateSuccessorReviewBinding(pin,options);}catch{fail("private_successor_unavailable","The exact reviewed Windows attempt is required.");}
      if(identity.reviewBinding!==binding)fail("private_successor_unavailable","The exact reviewed Windows attempt is required.");
    }
    const reply=await sendAuthenticated(record,"private_successor_commit",120_000,
      {confirmation,pin:structuredClone(pin),options:structuredClone(options),
        projectId:identity.projectId,descriptorHash:identity.descriptorHash});
    if(reply.type==="failure")fail(reply.code,"The owned child did not confirm the successor approval.");
    const result=reply.result;
    if(result?.published!==true||result.descriptorHash!==identity.descriptorHash||
       result.manifestHash!==options.expectedManifestHash||result.admissionBlocked!==true||
       result.editorResumePermitted!==false)
      fail("private_successor_commit_unconfirmed","The owned child did not confirm the exact blocked successor approval.");
    return Object.freeze(result);
  }

  stopCoordinator(handle, options) {
    return this.#stop(handle, "coordinator", options);
  }

  stopSeed(handle, options) {
    return this.#stop(handle, "seed", options);
  }

  async stopAll(options) {
    const results = [];
    for (const record of Array.from(this.records.values()).filter((item) => item.owned)) {
      try {
        results.push(await this.#stop(publicHandle(this.managerId, record, true), record.kind, options));
      } catch (error) {
        // Without exit evidence the manager retains this record for retry.
        results.push(Object.freeze({
          state: "needs_action",
          stopped: false,
          owned: true,
          failure: failure(error?.code ?? "lifecycle_child_failed", "Owned child did not confirm shutdown."),
        }));
      }
    }
    return Object.freeze(results);
  }
}