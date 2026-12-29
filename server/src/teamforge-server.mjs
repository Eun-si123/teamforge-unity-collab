import { MAXIMUM_ASSET_EDIT_BYTES } from "./asset-edits.mjs";
import { MAXIMUM_ASSET_FILE_BYTES } from "./asset-files.mjs";
import { MAXIMUM_ASSET_DELETE_BYTES } from "./asset-deletes.mjs";
import { MAXIMUM_ASSET_PACKAGE_BYTES } from "./asset-packages.mjs";
import { MAXIMUM_ASSET_MOVE_BYTES } from "./asset-moves.mjs";
import { MAXIMUM_ASSET_MEDIA_STATE_BYTES, assetMediaOutcome, isMediaContent, mediaChunkBytes, mediaContents } from "./asset-media.mjs";
import { MediaStore, mediaFolderOf } from "./media-store.mjs";
import { sessionRequiresExtendedCollider } from "./component-property-transaction.mjs";
import { ComponentCollaboration } from "./component-collaboration.mjs";
import { createServer } from "node:http";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { performance } from "node:perf_hooks";
import { createHash, randomUUID, timingSafeEqual } from "node:crypto";
import { WebSocket, WebSocketServer } from "ws";
import { configFromEnv } from "./config.mjs";
import { DurableSessionRuntime } from "./durable-session-runtime.mjs";
import {
  PROTOCOL_VERSION,
  SERVER_VERSION,
  deterministicColor,
  errorMessage,
  validateEnvelope,
  validateText,
} from "./protocol.mjs";
import {
  COORDINATOR_EFFECTS,
  createProjectCoordinatorCore,
} from "./project-coordinator-core.mjs";
import {
  AUTHORITY_EFFECTS,
  createSessionAuthority,
  makeSessionKey,
} from "./session-authority.mjs";
import {
  UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
  assertEditorReceivableBudgets,
  budgetAlignmentWarnings,
  clientReceiveBudget,
  effectiveSnapshotBudget,
  hierarchySnapshotBudget,
  inboundMessageBudget,
} from "./policy-profile.mjs";
import { helloValidationError, requestedHelloCapabilities } from "./hello-negotiation.mjs";
import { REALTIME_BATCH_ITEMS_PER_RATE_UNIT, REALTIME_BATCH_TYPE, realtimeBatchError, realtimeBatchItemLimit, realtimeBatchRateWeight }
  from "./realtime-batch.mjs";
import { ANY_ROW_VALUES, anyRowCapabilitiesOf, unsupportedChangedValue } from "./component-values.mjs";
import { isChangedSavedLightRow, isSessionCreatedLightRow, isSessionCreatedUiRow, isSharedCameraRow, isStockSurface,
  requiresHierarchyObjectSettings } from "./hierarchy-model.mjs";
import { isSessionPrefabRow } from "./prefab-placement.mjs";
import {
  INBOUND_PART_MESSAGE_TYPES,
  MESSAGE_PART_TYPE,
  MessagePartAssembler,
  OUTBOUND_PART_MESSAGE_TYPES,
  splitIntoParts,
} from "./message-parts.mjs";
import { inspectCurrentSignedProjectForRecoveryPreview }
  from "./component-recovery-project-gate.mjs";
import {
  issueComponentSourceChallenge,
  consumeComponentSourceChallenge,
} from "./component-source-challenge.mjs";

const NOOP_LOGGER = Object.freeze({
  info() {},
  warn() {},
  error() {},
});
const MAX_BUFFERED_BYTES = Symbol("teamForgeMaxBufferedBytes");
const MAX_OUTBOUND_BYTES = Symbol("teamForgeMaxOutboundBytes");
// Set only for a connection that negotiated message parts: the largest
// complete message that may reach it as several frames (#1143).
const MAX_ASSEMBLED_BYTES = Symbol("teamForgeMaxAssembledBytes");
const CLIENT_STATE = Symbol("teamForgeClientState");
const GOODBYE_MILLISECONDS = 300;
// What a slow connection still takes: 50 KB a second.
const SLOW_CONNECTION_BYTES_PER_MILLISECOND = 50;
const MAX_STORED_RESULT_BYTES = 4096;
const DURABLE_REALTIME_WRITES = new Set(["hierarchy_seed", "hierarchy_operation", "transform_update", "asset_edit", "asset_file", "asset_media", "asset_moves", "asset_deletes", "asset_packages"]);
// Requests that would change shared realtime state, acquire edit authority or
// seed a signed Scene into the local ledger. A connection whose announced
// signed Project Baseline is not the published one is refused these while it
// still keeps its local work (#652). lock_release, snapshots, reports and
// presence stay allowed so an outdated Editor can always let go of its locks
// and see how to recover.
const REALTIME_MUTATION_TYPES = new Set(["hierarchy_seed", "hierarchy_operation", "transform_update", "asset_edit", "asset_file", "asset_media", "asset_moves", "asset_deletes", "asset_packages",
  "asset_media_chunk", "lock_request",
  "component_scene_join", "component_property_set", "component_structure_set"]);
const DURABLE_EPOCH_COMMANDS = new Set([...DURABLE_REALTIME_WRITES, "lock_request", "lock_release", "component_scene_join"]);
const CLIENT_ROLE = Object.freeze({
  PENDING: "pending/unidentified",
  UNITY_EDITOR: "Unity Editor realtime",
  REALTIME: "Realtime collaboration client",
  PROJECT_TRANSFER: "Project Transfer client",
  PROJECT_TRANSFER_OBSERVER: "Project Transfer observer",
  PROJECT_PEER: "Project Peer / Seed",
  PROTOCOL: "Protocol client",
});

function classifyAcceptedHello(state) {
  if (state.supportsPresence && state.supportsTransformSync && state.supportsHierarchySync) {
    return CLIENT_ROLE.UNITY_EDITOR;
  }
  if (state.supportsPresence) {
    return CLIENT_ROLE.REALTIME;
  }
  if (state.supportsProjectTransfer) {
    return CLIENT_ROLE.PROJECT_TRANSFER;
  }
  return CLIENT_ROLE.PROTOCOL;
}

function disconnectedClientRole(state) {
  if (!state.helloAccepted) return CLIENT_ROLE.PENDING;
  if (state.clientRole === CLIENT_ROLE.PROJECT_TRANSFER) {
    return CLIENT_ROLE.PROJECT_TRANSFER_OBSERVER;
  }
  return state.clientRole || CLIENT_ROLE.PROTOCOL;
}

function requestPath(request) {
  try {
    return new URL(request.url ?? "/", "http://teamforge.invalid").pathname;
  } catch {
    return "";
  }
}

function writeJson(response, statusCode, body) {
  const payload = JSON.stringify(body);
  response.writeHead(statusCode, {
    "content-type": "application/json; charset=utf-8",
    "content-length": Buffer.byteLength(payload),
    "cache-control": "no-store",
    "x-content-type-options": "nosniff",
  });
  response.end(payload);
}

// For a client that does not read its refusal.
const REFUSAL_TIMEOUT_MS = 5000;

function rejectUpgrade(socket, statusCode, reason) {
  const body = JSON.stringify({ error: reason });
  // Node leaves the socket to whoever took the upgrade: without this, a client
  // that is gone by now would end the whole process.
  socket.on("error", () => socket.destroy());
  // Closed before all of it is sent, the client sees a server that is not there.
  socket.once("finish", () => socket.destroy());
  socket.setTimeout(REFUSAL_TIMEOUT_MS, () => socket.destroy());
  socket.end(
    `HTTP/1.1 ${statusCode} ${reason}\r\n` +
      "Connection: close\r\n" +
      "Content-Type: application/json; charset=utf-8\r\n" +
      `Content-Length: ${Buffer.byteLength(body)}\r\n\r\n` +
      body,
  );
}

function hasValidBearerToken(request, expectedToken) {
  if (!expectedToken) {
    return true;
  }

  const header = request.headers.authorization;
  if (typeof header !== "string" || !header.startsWith("Bearer ")) {
    return false;
  }

  const supplied = Buffer.from(header.slice("Bearer ".length), "utf8");
  const expected = Buffer.from(expectedToken, "utf8");
  return supplied.length === expected.length && timingSafeEqual(supplied, expected);
}

// Keep malformed client correlation IDs out of all outbound responses, including
// bounded authority snapshots, without changing the incoming validation result.
function serializeOutboundMessage(message) {
  if (typeof message === "string") return message;
  const requestId = message?.requestId;
  if (requestId !== undefined && (
    typeof requestId !== "string" || requestId.length > 128 ||
    /[\u0000-\u001f\u007f]/.test(requestId) ||
    validateText(requestId, "requestId", 128) !== null
  )) {
    return JSON.stringify({ ...message, requestId: "" });
  }
  return JSON.stringify(message);
}

function safeSend(socket, message, lazyPayload) {
  if (socket.readyState !== WebSocket.OPEN) {
    return false;
  }

  const maximumBufferedBytes = socket[MAX_BUFFERED_BYTES] ?? Number.MAX_SAFE_INTEGER;
  if (socket.bufferedAmount > maximumBufferedBytes) {
    socket.terminate();
    return false;
  }

  let payload;
  try {
    payload = lazyPayload === undefined ? serializeOutboundMessage(message) : lazyPayload();
  } catch {
    socket.terminate();
    return false;
  }
  // One frame that a client cannot receive is a delayed, opaque disconnect on
  // that client. Refuse it here with the byte counts and the remedy instead
  // (#658). Admission normally prevents this; this is the last boundary.
  const maximumOutboundBytes = socket[MAX_OUTBOUND_BYTES];
  const payloadBytes = Buffer.byteLength(payload, "utf8");
  if (Number.isSafeInteger(maximumOutboundBytes) && payloadBytes > maximumOutboundBytes) {
    // A client that negotiated message parts gets a large Hierarchy snapshot
    // as consecutive frames, sent here back to back so nothing interleaves.
    const parts = payloadBytes <= (socket[MAX_ASSEMBLED_BYTES] ?? 0) &&
      OUTBOUND_PART_MESSAGE_TYPES.has(typeof message === "object" ? message?.type : undefined)
      ? splitIntoParts(payload, maximumOutboundBytes) : null;
    if (!parts) {
      refuseOversizedOutboundMessage(socket, payloadBytes, maximumOutboundBytes);
      return false;
    }
    try {
      for (const part of parts) socket.send(part);
      // Pongs wait behind it and those before it, for as long as a slow connection needs.
      const state = socket[CLIENT_STATE];
      state.lastPongAt = Math.max(state.lastPongAt, performance.now()) + payloadBytes / SLOW_CONNECTION_BYTES_PER_MILLISECOND;
      return true;
    } catch {
      socket.terminate();
      return false;
    }
  }

  try {
    socket.send(payload);
    return true;
  } catch {
    socket.terminate();
    return false;
  }
}

function refuseOversizedOutboundMessage(socket, payloadBytes, maximumOutboundBytes) {
  const refusal = JSON.stringify({
    type: "error",
    protocolVersion: PROTOCOL_VERSION,
    requestId: "",
    code: "outbound_message_budget_exceeded",
    message: `A ${payloadBytes}-byte message exceeds this connection's ${maximumOutboundBytes}-byte ` +
      "outbound budget, so it was not sent. Lower the server's message/snapshot budgets or " +
      `reconnect with a client that can receive at least ${payloadBytes} bytes per message.`,
  });
  try {
    if (socket.readyState === WebSocket.OPEN && Buffer.byteLength(refusal, "utf8") <= maximumOutboundBytes) {
      socket.send(refusal);
    }
  } catch {
    // The connection is closed below either way.
  }
  socket.close(1009, "outbound_message_budget_exceeded");
}

function closeWithProtocolError(socket, code, message, requestId = "") {
  safeSend(socket, errorMessage(code, message, requestId));
  socket.close(1002, code.slice(0, 120));
}

function countMembers(sessions) {
  let count = 0;
  for (const session of sessions.values()) {
    count += session.members.size;
  }
  return count;
}

function countSessionMapEntries(sessions, field) {
  let count = 0;
  for (const session of sessions.values()) {
    count += session[field].size;
  }
  return count;
}

function aggregateSessionCount(authoritySessions, coordinatorSessions) {
  return new Set([...authoritySessions.keys(), ...coordinatorSessions.keys()]).size;
}

const COMPONENT_MESSAGE_TYPES = Object.freeze(["component_scene_join", "component_snapshot_request",
  "component_property_set", "component_structure_set", "component_apply_report", "component_ledger_retire"]);

export function createTeamForgeServer(options = {}) {
  const config = { ...configFromEnv({}), ...options };
  const logger = options.logger ?? NOOP_LOGGER;
  const lifecycleInstanceId = typeof options.lifecycleInstanceId === "string"
    ? options.lifecycleInstanceId
    : "";
  // Explicitly application-only opt-in; no environment variable or
  // package default can silently expose the experimental read-only path.
  const enableComponentRecoveryPreview = options.enableComponentRecoveryPreview === true;
  // Owner-local development control only. No CLI, network or environment exposure.
  const enablePrivateOfflinePause = options.enablePrivateOfflinePause === true;
  // Releasing a retained Collider ledger is destructive authority state, so it
  // is also application-only and off unless the operator opts in explicitly.
  const enableComponentLedgerRetirement = options.enableComponentLedgerRetirement === true;
  const durableCoalescing = durableCoalescingPolicy(options.durableCommitCoalescing);
  const enableComponentPropertySync = config.enableComponentPropertySync === true &&
    typeof config.componentProjectManagedRoot === "string" && config.componentProjectManagedRoot.trim() !== "";
  const enableComponentStructureSync = config.enableComponentStructureSync === true;
  if (enableComponentStructureSync && !enableComponentPropertySync)
    throw new Error("Component structure synchronization requires explicit property synchronization and its managed root.");
  const enablePrimitiveTemplateSync = config.enablePrimitiveTemplateSync === true;
  if (enablePrimitiveTemplateSync && (!enableComponentPropertySync || !enableComponentStructureSync))
    throw new Error("Primitive template synchronization requires Component property/structure synchronization and its managed root.");
  if (enableComponentLedgerRetirement && !enableComponentPropertySync)
    throw new Error("Collider ledger retirement requires explicit Collider property synchronization and its managed root.");
  const ownedProjectId = typeof options.ownedProjectId === "string" ? options.ownedProjectId.trim() : "";
  // The Host of an Editor serves the one Session it was started for.
  const ownedSessionId = ownedProjectId && typeof options.ownedSessionId === "string" ? options.ownedSessionId.trim() : "";
  delete config.ownedProjectId;
  delete config.ownedSessionId;
  delete config.ownedLegacyStore;
  delete config.maximumDurableSessions;
  delete config.resumeOwnedStore;
  delete config.generationDescriptorHash;
  delete config.privateSuccessorCut;
  const privateSuccessorBlocked=options.privateSuccessorCut===true;
  const componentProjectManagedRoot = config.componentProjectManagedRoot;
  const durableSessionDatabasePath = config.durableSessionDatabasePath;
  if (durableSessionDatabasePath && (typeof componentProjectManagedRoot !== "string" || !componentProjectManagedRoot.trim()))
    throw new Error("Durable Sessions require an approved managed Project store.");
  delete config.enableComponentPropertySync;
  delete config.enableComponentStructureSync;
  delete config.enablePrimitiveTemplateSync;
  delete config.componentProjectManagedRoot;
  delete config.durableSessionDatabasePath;
  delete config.logger;
  delete config.lifecycleInstanceId;
  delete config.enableComponentRecoveryPreview;
  delete config.enablePrivateOfflinePause;
  delete config.enableComponentLedgerRetirement;

  assertEditorReceivableBudgets(config);
  // A snapshot budget wider than the wire message budget still runs, but the
  // smaller value is what applies; say so at startup instead of failing later.
  for (const warning of budgetAlignmentWarnings(config)) logger.warn(warning);
  if (config.wsPath === config.healthPath) {
    throw new Error("WebSocket and health paths must be different.");
  }
  if (config.maxLocksPerConnection > config.maxLocksPerSession) {
    throw new Error("maxLocksPerConnection cannot exceed maxLocksPerSession.");
  }
  if (config.heartbeatTimeoutMilliseconds <= config.heartbeatIntervalMilliseconds) {
    throw new Error("heartbeatTimeoutMilliseconds must exceed heartbeatIntervalMilliseconds.");
  }

  const clients = new Set();
  const clientsByConnectionId = new Map();
  const authority = createSessionAuthority(config);
  const sessions = authority.sessions;
  const coordinator = createProjectCoordinatorCore(config);
  const projectSessions = coordinator.sessions;
  const projects = coordinator.projects;
  const componentCollaboration = enableComponentPropertySync ? new ComponentCollaboration({
    coordinator, authority, managedRoot: componentProjectManagedRoot,
    maximumBytes: config.maxMessageBytes, maximumOperations: config.maxRecentOperations, enableStructure:enableComponentStructureSync, enablePrimitives:enablePrimitiveTemplateSync,
  }) : null;
  if (componentCollaboration) componentCollaboration.connections = clientsByConnectionId;
  if (enablePrimitiveTemplateSync) authority.primitiveLifecycle = {
    context:(...args)=>componentCollaboration.primitiveContext(...args),
    prepare:(...args)=>componentCollaboration.prepareHierarchyTopology(...args),
    replay:(...args)=>componentCollaboration.replayHierarchyTopology(...args),
  };
  const startedAt = performance.now();
  let lockSweepTimer = null;
  let connectionSweepTimer = null;
  let stopping = false;
  let startPromise = null;
  let stopPromise = null;
  let durable = null;
  let durableFaulted = false;
  const pendingProjectRequests = new Map();
  const privatePauses = new Map();

  function pausedProject(projectId) {
    const pause = privatePauses.get(projectId);
    if (pause && performance.now() >= pause.deadline) {
      privatePauses.delete(projectId);
      return null;
    }
    return pause ?? null;
  }

  function preparePrivateOfflinePause({projectId, descriptorHash, ttlMilliseconds = 30_000, pauseToken = undefined} = {}) {
    const refuse = code => { throw Object.assign(new Error(code), {code}); };
    if (!enablePrivateOfflinePause || !transportReady || !durable?.ready || durableFaulted || stopping)
      refuse("private_pause_unavailable");
    if (validateText(projectId, "Project ID", 128) || projectId !== projectId.trim() ||
        typeof descriptorHash !== "string" || !/^[a-f0-9]{64}$/u.test(descriptorHash) ||
        !Number.isSafeInteger(ttlMilliseconds) || ttlMilliseconds < 1 || ttlMilliseconds > 300_000 ||
        (pauseToken !== undefined && (typeof pauseToken !== "string" || !/^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/u.test(pauseToken))))
      refuse("invalid_private_pause");
    for (const key of privatePauses.keys()) pausedProject(key);
    if (pausedProject(projectId)) refuse("private_pause_exists");
    flushDeferredGroup();
    // Synchronous fence and observation: there is no await between the admission
    // gate, membership check and SQLite read. Never force-disconnect a member.
    const pause = { token:pauseToken ?? randomUUID(), descriptorHash, deadline:performance.now() + ttlMilliseconds };
    privatePauses.set(projectId,pause);
    try {
      if ([...clientsByConnectionId.values()].some(({state}) => state.projectId === projectId) ||
          [...sessions].some(([key,s]) => JSON.parse(key)[0] === projectId && (s.members.size || s.locks.size)) ||
          [...projectSessions].some(([key,s]) => JSON.parse(key)[0] === projectId && s.members.size) ||
          pendingProjectRequests.has(projectId) || durableGroup?.connection.projectId === projectId)
        refuse("private_pause_project_busy");
      const checkpoints = durable.captureOfflineProject(projectId,descriptorHash);
      if (pausedProject(projectId) !== pause) refuse("private_pause_expired");
      pause.checkpoints=structuredClone(checkpoints);
      return {projectId, descriptorHash, token:pause.token, checkpoints,
        commitPermitted:false, editorResumePermitted:false};
    } catch (error) {
      if (privatePauses.get(projectId) === pause) privatePauses.delete(projectId);
      throw error;
    }
  }

  // Only the exact currently fenced, owned A can be closed this way. The
  // check, recapture and global stop admission gate occur synchronously.
  // Never turn a stale/missing cut into a normal shutdown.
  function stopPrivateOfflinePause({projectId,descriptorHash,token,checkpoints}={}) {
    const refuse=code=>{throw Object.assign(new Error(code),{code});};
    if(!enablePrivateOfflinePause || !ownedProjectId || ownedProjectId!==projectId ||
       descriptorHash!==options.generationDescriptorHash || !transportReady ||
       !durable?.ready || durableFaulted || stopping) refuse("private_pause_unavailable");
    const pause=pausedProject(projectId);
    if(!pause || pause.token!==token || pause.descriptorHash!==descriptorHash)
      refuse("private_pause_stop_unconfirmed");
    if(!isDeepStrictEqual(pause.checkpoints,checkpoints)) refuse("private_pause_checkpoint_mismatch");
    flushDeferredGroup();
    if([...clientsByConnectionId.values()].some(({state})=>state.projectId===projectId) ||
       [...sessions].some(([key,s])=>JSON.parse(key)[0]===projectId && (s.members.size || s.locks.size)) ||
       [...projectSessions].some(([key,s])=>JSON.parse(key)[0]===projectId && s.members.size) ||
       pendingProjectRequests.has(projectId) || durableGroup?.connection.projectId===projectId)
      refuse("private_pause_project_busy");
    const current=durable.captureOfflineProject(projectId,descriptorHash);
    if(!isDeepStrictEqual(current,pause.checkpoints)) refuse("private_pause_checkpoint_mismatch");
    if(pausedProject(projectId)!==pause) refuse("private_pause_expired");
    return stop();
  }

  function cancelPrivateOfflinePause({projectId, token} = {}) {
    const pause = pausedProject(projectId);
    if (!pause || pause.token !== token) return false;
    privatePauses.delete(projectId);
    return true;
  }

  function faultDurableStorage(error) {
    if (durableFaulted) return;
    durableFaulted = true;
    logger.error("Durable Session checkpoint failed. Realtime editing stopped before publishing the result (" +
      (typeof error?.code === "string" ? error.code : "checkpoint_failed") + ").");
    for (const socket of clients) {
      safeSend(socket,errorMessage("durable_storage_unavailable", "The confirmed Session was retained on disk. Restart the Coordinator after checking its storage."));
      socket.close(1011,"durable_storage_unavailable");
    }
  }

  if (durableSessionDatabasePath) authority.inspectDurableOperation = (connection, session, operationId, fingerprint) => {
    if (!operationId.isWellFormed()) {
      return { error: "invalid_operation_identity", reason: "The operation ID must contain valid Unicode text." };
    }
    try {
      if (durableFaulted || !durable) throw new Error("Durable storage is unavailable.");
      if (session.operations.has(operationId)) return null;
      const pending = (deferredGroup?.session === session ? deferredGroup.receipts.length : 0) +
        (durableGroup?.session === session ? durableGroup.receipts.length : 0);
      return durable.inspectOperation(connection, session, operationId, fingerprint, pending);
    } catch (error) {
      faultDurableStorage(error);
      return { error: "durable_storage_unavailable", reason: "The confirmed Session was retained on disk." };
    }
  };

  // What the store keeps of an operation this Session just accepted. A batch
  // takes it at once: one with more edits than the Session remembers recent
  // operations would no longer find its first ones when it is saved (#1143).
  function receiptOf(connection, session, operationId, result = null) {
    const entry = session.operations.get(operationId);
    if (!entry) throw new Error("An accepted operation is missing its authoritative result and fingerprint.");
    // The store is asked only whether it has the operation, and a large result would slow its next start.
    const kept = entry.bytes > MAX_STORED_RESULT_BYTES
      ? {type:entry.applied.type,kind:entry.applied.kind,objectId:entry.applied.objectId,serverRevision:entry.applied.serverRevision} : entry.applied;
    return {operationId,userId:connection.userId,fingerprint:entry.fingerprint,result:result ?? kept};
  }

  // A deferred realtime batch of the same Session is saved first in the same
  // checkpoint, and its replies go out before the caller's (J5).
  function persistDurableResult(connection, session, receipts = []) {
    if (deferredGroup && deferredGroup.session !== session) flushDeferredGroup();
    const pending = deferredGroup ? takeDeferredGroup() : null;
    try {
      if (durableFaulted || !durable || !session) throw new Error("Durable storage is unavailable.");
      const together = pending ? [...pending.receipts, ...receipts] : receipts;
      const startedAt = performance.now();
      durable.commit(connection,session,together.length ? together : null);
      const endedAt = performance.now();
      durableCommitTimes.set(session, {milliseconds:endedAt - startedAt, endedAt});
    } catch (error) {
      faultDurableStorage(error);
      return false;
    }
    if (pending) executeAuthorityEffects(pending.effects);
    return true;
  }

  // Per-connection causal order in durable mode (#673). A message that waits
  // on asynchronous durable admission must not be overtaken by a later,
  // otherwise synchronous message from the same connection (for example a
  // lock_release after a transform_update). Other connections never wait.
  function chainInConnectionOrder(connection, task) {
    const tail = (connection.durableOrderTail ?? Promise.resolve()).then(task).catch(error => {
      logger.error(`Ordered durable request failed (${typeof error?.code === "string" ? error.code : "unexpected"}).`);
    });
    connection.durableOrderTail = tail;
    const projectId = connection.projectId;
    const pending = pendingProjectRequests.get(projectId) ?? new Set();
    pendingProjectRequests.set(projectId,pending);
    pending.add(tail);
    tail.finally(() => {
      if (connection.durableOrderTail === tail) connection.durableOrderTail = null;
      pending.delete(tail);
      if (!pending.size) pendingProjectRequests.delete(projectId);
    });
  }

  function isLiveRealtimeConnection(socket, connection) {
    return !durableFaulted && !stopping && socket.readyState === WebSocket.OPEN &&
      authority.activeSession(connection) !== null;
  }

  function inConnectionOrder(socket, connection, message, task) {
    if (!durable || !connection.durableOrderTail) return task();
    chainInConnectionOrder(connection, () => {
      if (isLiveRealtimeConnection(socket, connection) && admitRealtimeRequest(socket, connection, message))
        return task();
    });
  }

  function withDurableSource(socket, connection, message, dispatch) {
    if (!durable) { dispatch(); return; }
    const admit = (approved, waited = false) => {
      if (!isLiveRealtimeConnection(socket, connection) ||
          (waited && !admitRealtimeRequest(socket, connection, message))) return;
      if (coordinator.projects.get(connection.projectId)?.baseline?.descriptorHash !== approved.descriptorHash) {
        safeSend(socket,errorMessage("durable_source_required","The current approved Project changed. Reconnect to recover its state.",message.requestId ?? ""));
        return;
      }
      try { return dispatch(); } catch (error) { faultDurableStorage(error); }
    };
    const refuse = () => {
      if (socket.readyState === WebSocket.OPEN)
        safeSend(socket,errorMessage("durable_source_required","Wait for the Host to approve the managed signed Project publication, then retry.",message.requestId ?? ""));
    };
    // Cached Project approval stays synchronous. A Scene join can still
    // wait for signed Scene IO, so later commands must wait for its result.
    const cached = durable.approvedFor(connection.projectId, coordinator.projects.get(connection.projectId)?.baseline);
    if (cached && !connection.durableOrderTail) {
      const pending = admit(cached);
      if (typeof pending?.then === "function") chainInConnectionOrder(connection, () => pending);
      return;
    }
    // The baseline is read when this request's turn comes, not when queued.
    chainInConnectionOrder(connection, () => {
      if (!isLiveRealtimeConnection(socket, connection)) return;
      return durable.approveProject(connection.projectId, coordinator.projects.get(connection.projectId)?.baseline)
        .then(approved => admit(approved, true), refuse);
    });
  }

  // The one projection from a Component rejection to the wire (#751). Domain
  // modules keep their own result shapes; only the socket envelope, its bounded
  // identity echoes and the default repair directive are shared here. Consumers
  // must pass the exact error/reason/repair they own: a domain directive such as
  // "none" is preserved, and only a missing one becomes "resnapshot_required".
  function componentRejectedMessage(state, message, {error, reason, repair, epoch, ledger, stale}) {
    return {type:"component_property_rejected",protocolVersion:PROTOCOL_VERSION,
      requestId:typeof message.requestId === "string" ? message.requestId : "",
      operationId:validateText(message.operationId,"operationId",128) === null ? message.operationId : "",
      sceneId:typeof message.sceneId === "string" && /^[0-9a-f]{32}$/u.test(message.sceneId) ? message.sceneId : "",
      epoch:epoch ?? "",serverRevision:authority.activeSession(state)?.session?.revision ?? 0,
      error,reason,repair:repair ?? "resnapshot_required",
      // Domain extras a Component module already reported (retained-ledger
      // identity and stale view, #560) are passed through, never invented here.
      ...(ledger ? {ledger} : {}),...(stale ? {stale} : {})};
  }

  function admitRealtimeRequest(socket, state, message) {
    if (pausedProject(state.projectId)) {
      safeSend(socket,errorMessage("private_project_paused","The Host is reviewing a saved Project. Reconnect when the pause ends.",message.requestId ?? ""));
      return false;
    }
    if (durable && DURABLE_EPOCH_COMMANDS.has(message.type) &&
        (!state.supportsDurableSessionRecovery || typeof message.authorityEpoch !== "string" ||
          message.authorityEpoch !== authority.activeSession(state)?.session.durableEpoch)) {
      safeSend(socket,errorMessage("authority_epoch_mismatch","Reconnect and review local work against the current durable Session.",message.requestId ?? ""));
      return false;
    }
    if (!REALTIME_MUTATION_TYPES.has(message.type)) return true;
    const blocked = coordinator.realtimeWriteBlockReason(state);
    if (!blocked) return true;
    const requestId = typeof message.requestId === "string" ? message.requestId : "";
    safeSend(socket, message.type.startsWith("component_")
      ? componentRejectedMessage(state, message, {error:"project_sync_required",
        reason:"Update to the current signed Project before editing. Local unconfirmed work is kept.",
        repair:"resnapshot_required"})
      : errorMessage("project_sync_required",
        `Update to the current signed Project before editing (${blocked}). Local unconfirmed work is kept.`, requestId));
    return false;
  }

  function identifyClientRole(state, role) {
    if (state.clientRole === role) return;
    state.clientRole = role;
    logger.info(`WebSocket identified (${state.connectionId}) [${role}].`);
  }

  function sendBroadcast({ connectionIds, message }) {
    let serialized;
    // Keep the first serialization inside safeSend, after that recipient's
    // eligibility checks. Only the immutable string is reused.
    const lazyPayload = connectionIds.length > 1
      ? () => (serialized ??= serializeOutboundMessage(message))
      : undefined;
    for (const connectionId of connectionIds) {
      const target = clientsByConnectionId.get(connectionId);
      if (target) safeSend(target.socket, message, lazyPayload);
    }
  }

  function executeAuthorityEffects(effects) {
    for (const effect of effects) {
      if (effect.type === AUTHORITY_EFFECTS.SEND) {
        const target = clientsByConnectionId.get(effect.connectionId);
        if (target) {
          safeSend(target.socket, effect.message);
        }
        continue;
      }
      if (effect.type === AUTHORITY_EFFECTS.BROADCAST) {
        sendBroadcast(effect);
        continue;
      }
      if (effect.type === AUTHORITY_EFFECTS.CLOSE) {
        clientsByConnectionId.get(effect.connectionId)?.socket.close(effect.code, effect.reason);
        continue;
      }
      if (effect.type === AUTHORITY_EFFECTS.CONNECTION_SUPERSEDED) {
        const target = clientsByConnectionId.get(effect.connectionId);
        if (target) {
          removeProjectClient(target.state, effect.reason);
        }
        continue;
      }
      if (effect.type === AUTHORITY_EFFECTS.SEND_BOUNDED) {
        const target = clientsByConnectionId.get(effect.connectionId);
        if (!target) {
          continue;
        }
        const payload = serializeOutboundMessage(effect.message);
        if (Buffer.byteLength(payload) > effect.maximumBytes) {
          safeSend(target.socket, effect.error);
          target.socket.close(effect.closeCode, effect.closeReason);
        } else {
          // Keep the message itself so a large snapshot can go in parts.
          safeSend(target.socket, effect.message, () => payload);
        }
        continue;
      }
      throw new TypeError(`Unsupported Session Authority effect: ${effect.type}`);
    }
  }

  // While a realtime batch runs, the edits it confirms are saved together in
  // one checkpoint, and every reply and broadcast it causes waits, in order,
  // until that checkpoint is on disk (J5). Saving each edit on its own rewrote
  // the whole Session once per selected object (#1143). A command that runs
  // later, after asynchronous durable admission, commits on its own.
  let durableGroup = null;
  // When a Session's checkpoint takes long to write (a large Scene), saving
  // after every realtime batch keeps the Coordinator busy writing. A batch
  // that ends soon after the last write instead waits, with its replies, for
  // the next write, which saves the Session's following batches, from any of
  // its Editors, with it (#1143). Any other command saves it first, so nothing
  // overtakes it, and a small Scene still saves each batch at once. The values
  // of an asset, such as a dragged Material slider, wait in the same way.
  let deferredGroup = null;
  let deferredTimer = null;
  const durableCommitTimes = new WeakMap();

  function takeDeferredGroup() {
    const group = deferredGroup;
    deferredGroup = null;
    if (deferredTimer) clearTimeout(deferredTimer);
    deferredTimer = null;
    return group;
  }

  function flushDeferredGroup() {
    const group = takeDeferredGroup();
    if (group) finishDurableGroupNow(group);
  }

  function finishDurableGroupNow(group) {
    if (group.changed && !persistDurableResult(group.connection, group.session, group.receipts)) return;
    executeAuthorityEffects(group.effects);
  }

  // When this batch may wait for the next write, or 0 to save it now.
  function deferredSaveDeadline(group, now) {
    const last = durableCommitTimes.get(group.session);
    if (!last || last.milliseconds < durableCoalescing.slowCommitMs || durableFaulted || stopping) return 0;
    // Leave the Coordinator at least a quarter of its time for other work.
    const window = Math.max(last.milliseconds * durableCoalescing.idleRatio, durableCoalescing.minWindowMs);
    const deadline = Math.min(last.endedAt + window,
      (group.deferredSince ?? now) + durableCoalescing.maxDelayMs);
    return deadline > now ? deadline : 0;
  }

  function finishDurableGroup(group) {
    const now = performance.now();
    const deadline = group.changed ? deferredSaveDeadline(group, now) : 0;
    if (!deadline) {
      finishDurableGroupNow(group);
      return;
    }
    group.deferredSince ??= now;
    deferredGroup = group;
    deferredTimer = setTimeout(flushDeferredGroup, Math.ceil(deadline - now));
    deferredTimer.unref?.();
  }

  function inDurableGroup(state, run) {
    // The Session's next batch joins a batch still waiting to be saved.
    if (deferredGroup && deferredGroup.session !== authority.activeSession(state)?.session) flushDeferredGroup();
    const group = !durable ? null : deferredGroup ? takeDeferredGroup()
      : {connection: state, session: null, receipts: [], changed: false, effects: []};
    durableGroup = group;
    try {
      run();
    } finally {
      durableGroup = null;
      if (group) finishDurableGroup(group);
    }
  }

  function executeAuthorityCommand(command) {
    if (deferredGroup && command.type !== "presence_update") flushDeferredGroup();
    const session = durable && DURABLE_REALTIME_WRITES.has(command.type) ? authority.activeSession(command.connection)?.session : null;
    if (session && !durableFaulted) {
      let admitted;
      try { admitted = durable.canAdmit(command.connection); }
      catch (error) { faultDurableStorage(error); return {effects:[]}; }
      if (!admitted) {
        // Refuse this new Session's first durable write before any in-memory
        // mutation. Established Sessions keep editing (#670).
        const target = clientsByConnectionId.get(command.connection.connectionId);
        if (target) safeSend(target.socket, errorMessage("durable_session_capacity",
          "The Coordinator's durable Session capacity is full. Existing Sessions are unaffected; free retained Sessions, then retry.",
          command.message?.requestId ?? ""));
        return {effects:[]};
      }
    }
    const revisionBefore = session?.revision;
    const result = authority.dispatch(command);
    // Set only while a realtime batch runs, for that batch's own items.
    const group = durableGroup;
    if (session && (session.revision !== revisionBefore || result.effects.some(effect =>
        effect.message?.type === "asset_edit_applied" ||
        (["asset_file_applied", "asset_media_applied", "asset_moves_applied", "asset_deletes_applied", "asset_packages_applied"].includes(effect.message?.type) && effect.message.outcome !== "kept") ||
        (effect.message?.type === "hierarchy_seed_accepted" && !effect.message.idempotent)))) {
      const receipts = session.revision !== revisionBefore
        ? [receiptOf(command.connection, session, command.message.operationId.trim())] : [];
      if (group && (group.session ?? session) === session) {
        group.session = session;
        group.changed = true;
        group.receipts.push(...receipts);
      } else if (!persistDurableResult(command.connection,session,receipts)) return {effects:[]};
    }
    if (group) group.effects.push(...result.effects);
    else executeAuthorityEffects(result.effects);
    return result;
  }

  function executeCoordinatorEffects(effects) {
    for (const effect of effects) {
      if (effect.type === COORDINATOR_EFFECTS.SEND) {
        const target = clientsByConnectionId.get(effect.connectionId);
        if (target) safeSend(target.socket, effect.message);
        continue;
      }
      if (effect.type === COORDINATOR_EFFECTS.BROADCAST) {
        sendBroadcast(effect);
        continue;
      }
      if (effect.type === COORDINATOR_EFFECTS.CLOSE) {
        clientsByConnectionId.get(effect.connectionId)?.socket.close(effect.code, effect.reason);
        continue;
      }
      if (effect.type === COORDINATOR_EFFECTS.SEND_BOUNDED) {
        const target = clientsByConnectionId.get(effect.connectionId);
        if (!target) continue;
        const payload = serializeOutboundMessage(effect.message);
        if (Buffer.byteLength(payload) > effect.maximumBytes) {
          safeSend(target.socket, effect.error);
          target.socket.close(effect.closeCode, effect.closeReason);
        } else {
          safeSend(target.socket, payload);
        }
        continue;
      }
      throw new TypeError(`Unsupported Project Coordinator effect: ${effect.type}`);
    }
  }

  function executeCoordinatorCommand(command) {
    const result = coordinator.dispatch(command);
    for (const connectionId of result.removedConnectionIds ?? []) {
      const target = clientsByConnectionId.get(connectionId);
      if (target) target.state.projectClientRegistered = false;
    }
    executeCoordinatorEffects(result.effects);
    return result;
  }

  function projectRegistrationCapacityError(state) {
    return coordinator.registrationCapacityError(state);
  }

  function registerProjectClient(state) {
    const result = executeCoordinatorCommand({
      type: "register_client",
      connection: state,
      nowUnixMs: Date.now(),
      broadcast: !stopping,
    });
    return result.error;
  }

  function sendProjectSnapshot(state, requestId) {
    executeCoordinatorCommand({
      type: "send_snapshot",
      connection: state,
      requestId,
      nowUnixMs: Date.now(),
    });
  }

  function removeProjectClient(state, reason = "connection_closed") {
    if (!state.projectClientRegistered) return;
    executeCoordinatorCommand({
      type: "remove_client",
      connectionId: state.connectionId,
      reason,
      nowUnixMs: Date.now(),
      broadcast: !stopping,
    });
    state.projectClientRegistered = false;
  }

  function handleProjectPeerAnnounce(_socket, state, message) {
    const result = executeCoordinatorCommand({
      type: "peer_announce",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    });
    if (!result.error) {
      identifyClientRole(state, CLIENT_ROLE.PROJECT_PEER);
      // An announce can itself leave this connection on a signed Baseline the
      // Server does not admit. It must not keep edit authority it held before.
      if (coordinator.realtimeWriteBlockReason(state))
        revokeLocksForFrozenWriters([state.connectionId], "project_baseline_mismatch");
    }
  }

  // Release edit authority held by connections the Coordinator already reports
  // as not-admitted, so a Server refusal and the Session's authority agree
  // (#652). The connection itself stays connected and keeps its local work; it
  // recovers by announcing the current signed Baseline. No lock release is
  // invented for a connection that is still admitted.
  function revokeLocksForFrozenWriters(connectionIds, reason) {
    if (!connectionIds || connectionIds.length === 0) return;
    executeAuthorityCommand({
      type: "revoke_locks",
      connectionIds,
      reason,
      nowUnixMs: Date.now(),
    });
  }

  function frozenWriterConnectionIds(projectId) {
    const connectionIds = [];
    for (const target of clientsByConnectionId.values()) {
      const state = target?.state;
      if (!state || state.projectId !== projectId) continue;
      if (coordinator.realtimeWriteBlockReason(state)) connectionIds.push(state.connectionId);
    }
    return connectionIds;
  }

  function handleProjectBaselinePublish(socket, state, message) {
    const previous = durable?.approvedProjects.get(state.projectId);
    if (previous && message.descriptorHash !== previous.descriptorHash) {
      safeSend(socket,errorMessage("durable_checkpoint_required","Changing the signed Project requires a durable Project checkpoint transition.",message.requestId ?? ""));
      return;
    }
    const transition = componentCollaboration?.inspectBaselinePublication(state,message);
    if (transition) {
      safeSend(socket,errorMessage(transition.error,transition.reason,message.requestId ?? ""));
      return;
    }
    const publishedBefore = coordinator.projects.get(state.projectId)?.baseline?.descriptorHash ?? "";
    executeCoordinatorCommand({
      type: "baseline_publish",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    });
    const publishedAfter = coordinator.projects.get(state.projectId)?.baseline?.descriptorHash ?? "";
    // A published signed Baseline change freezes every already-announced
    // connection that no longer matches it, in the same turn as the change, so
    // no request queued behind this publication can inherit stale authority.
    if (publishedAfter !== publishedBefore)
      revokeLocksForFrozenWriters(frozenWriterConnectionIds(state.projectId), "project_baseline_changed");
  }
  function sweepExpiredLocks() {
    if (stopping) {
      return;
    }
    executeAuthorityCommand({ type: "expire_locks", nowUnixMs: Date.now() });
  }

  function sweepConnections() {
    if (stopping) {
      return;
    }

    const now = performance.now();
    for (const session of sessions.values()) session.mediaStore?.expire(now);
    for (const socket of clients) {
      const state = socket[CLIENT_STATE];
      if (!state) {
        socket.terminate();
        continue;
      }
      if (!state.helloAccepted && now >= state.helloDeadlineAt) {
        socket.terminate();
        continue;
      }
      if (state.helloAccepted && now - state.lastPongAt >= config.heartbeatTimeoutMilliseconds) {
        socket.terminate();
        continue;
      }
      if (now >= state.nextHeartbeatAt && socket.readyState === WebSocket.OPEN) {
        state.nextHeartbeatAt = now + config.heartbeatIntervalMilliseconds;
        try {
          socket.ping();
        } catch {
          socket.terminate();
        }
      }
    }
  }

  function handleHierarchySeed(socket, state, message) {
    withDurableSource(socket,state,message,() => executeAuthorityCommand({
      type: "hierarchy_seed",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    }));
  }


  function handleHierarchyOperation(socket, state, message, batch = undefined) {
    withDurableSource(socket,state,message,() => executeAuthorityCommand({
      type: "hierarchy_operation",
      connection: state,
      message,
      batch,
      nowUnixMs: Date.now(),
    }));
  }

  // "asset_edit", "asset_file", "asset_moves", "asset_deletes" and "asset_packages"
  function handleAsset(socket, state, message) {
    const run = () => executeAuthorityCommand({ type: message.type, connection: state, message, nowUnixMs: Date.now() });
    withDurableSource(socket, state, message, message.type === "asset_edit" ? () => inDurableGroup(state, run) : run);
  }

  // The Session's media files. Opening the store again also clears what a stopped Coordinator left.
  function mediaSession(state) {
    const session = authority.activeSession(state)?.session;
    if (session) session.mediaStore ??= new MediaStore(durable && path.join(mediaFolderOf(durableSessionDatabasePath),
      createHash("sha256").update(state.sessionKey).digest("hex").slice(0, 32)), mediaContents(session));
    return session;
  }

  const refuseMedia = (socket, message, code, detail) => safeSend(socket, errorMessage(code, detail, message.requestId ?? ""));

  // Someone has a new media file. Its contents are asked for, a chunk at a
  // time, unless they are here; then it is part of the Session.
  function handleAssetMedia(socket, state, message) {
    withDurableSource(socket, state, message, () => {
      const session = mediaSession(state);
      const { wanted } = executeAuthorityCommand({ type: "asset_media", connection: state, message, nowUnixMs: Date.now() });
      const { sha256 } = state.mediaUpload ?? {};
      state.mediaUpload = wanted ? message : null;
      // What this Editor sent before is no use any more, unless a teammate sends the same.
      if (![...clientsByConnectionId.values()].some(client => client.state.mediaUpload?.sha256 === sha256)) session?.mediaStore.drop(sha256);
      // The checkpoint on disk still names the replaced contents when it could not be saved.
      if (!durableFaulted) session?.mediaStore.keepOnly(mediaContents(session));
      if (wanted) askForMedia(socket, session, message);
    });
  }

  function askForMedia(socket, session, { requestId, sha256, size }) {
    const offset = session.mediaStore.begin(sha256, size, performance.now());
    safeSend(socket, { type: "asset_media_wanted", protocolVersion: PROTOCOL_VERSION, requestId, sha256, offset });
  }

  function handleAssetMediaChunk(socket, state, chunk) {
    const message = state.mediaUpload;
    const session = mediaSession(state);
    // One at a time, so that chunks nobody asked for cannot pile up while the disk is slow.
    if (!session || !message || chunk.requestId !== message.requestId || chunk.sha256 !== message.sha256 || state.mediaStoring === message) {
      refuseMedia(socket, chunk, "asset_media_not_wanted", "The Coordinator did not ask for these contents.");
      return;
    }
    const bytes = Buffer.from(typeof chunk.data === "string" ? chunk.data : "", "base64");
    if (bytes.length === 0 || bytes.length > state.mediaChunkBytes || bytes.toString("base64") !== chunk.data || !Number.isSafeInteger(chunk.offset)) {
      state.mediaUpload = null;
      refuseMedia(socket, message, "invalid_asset_media", `A chunk must hold 1-${state.mediaChunkBytes} bytes as base64.`);
      return;
    }
    // Meanwhile a teammate may have been faster, or sent the same.
    if (assetMediaOutcome(session, message, config) !== "wanted") {
      handleAssetMedia(socket, state, message);
      return;
    }
    state.mediaStoring = message;
    session.mediaStore.append(message.sha256, chunk.offset, bytes, performance.now(), head => isMediaContent(message.path, head)).finally(() => {
      if (state.mediaStoring === message) state.mediaStoring = null;
    }).then(next => {
      if (state.mediaUpload !== message || !isLiveRealtimeConnection(socket, state)) return;
      // The Project can be paused or replaced since the chunk came.
      if (!admitRealtimeRequest(socket, state, message)) state.mediaUpload = null;
      else if (next === -1) {
        state.mediaUpload = null;
        refuseMedia(socket, message, "invalid_asset_media", "The contents are not what the file's name or its SHA-256 says.");
      } else if (next === message.size) handleAssetMedia(socket, state, message);
      else askForMedia(socket, session, message);
    }).catch(error => {
      logger.warn(`A media file could not be stored (${typeof error?.code === "string" ? error.code : "unexpected"}).`);
      if (state.mediaUpload === message) state.mediaUpload = null;
      refuseMedia(socket, message, "asset_media_unavailable", "The Coordinator could not store this file.");
    });
  }

  // One chunk at a time: its receiver asks for the next when this one arrived.
  function handleAssetMediaGet(socket, state, message) {
    const session = state.supportsAssetMedia ? mediaSession(state) : null;
    if (!session || validateText(message.requestId, "requestId", 128) || !Number.isSafeInteger(message.offset) || message.offset < 0 ||
        !Number.isSafeInteger(message.length) || message.length < 1 || state.mediaReading) {
      refuseMedia(socket, message, "invalid_asset_media", "One part of one media file can be asked for at a time.");
      return;
    }
    const { requestId, sha256, offset } = message;
    const file = Array.from(session.assetMedia.values()).find(entry => entry.sha256 === sha256);
    state.mediaReading = true;
    (file ? session.mediaStore.read(sha256, offset, Math.min(message.length, state.mediaChunkBytes)) : Promise.resolve(null)).catch(error => {
      logger.warn(`A media file could not be read (${typeof error?.code === "string" ? error.code : "unexpected"}).`);
      return null;
    }).then(bytes => {
      state.mediaReading = false;
      if (bytes) safeSend(socket, { type: "asset_media_chunk", protocolVersion: PROTOCOL_VERSION, requestId, sha256, offset, data: bytes.toString("base64") });
      else refuseMedia(socket, message, "asset_media_unavailable", "The Coordinator does not have this file any more.");
    });
  }

  function registerPresence(_socket, state, helloRequestId) {
    // A waiting batch goes first here too: the snapshots below hold its edits,
    // and a replaced connection's lock must not be granted after its release.
    flushDeferredGroup();
    if (durableFaulted) return;
    const result = authority.dispatch({
      type: "register_presence",
      connection: state,
      requestId: helloRequestId,
      nowUnixMs: Date.now(),
    });
    state.sessionKey = result.sessionKey;
    executeAuthorityEffects(result.effects);
  }


  function removePresence(_socket, state) {
    executeAuthorityCommand({
      type: "remove_presence",
      connection: state,
      nowUnixMs: Date.now(),
      broadcast: !stopping,
    });
  }


  function handleLockRequest(socket, state, message) {
    inConnectionOrder(socket, state, message, () => executeAuthorityCommand({
      type: "lock_request",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    }));
  }


  function handleLockRelease(socket, state, message) {
    inConnectionOrder(socket, state, message, () => executeAuthorityCommand({
      type: "lock_release",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    }));
  }


  // Each item is handled as if it had arrived as its own frame, in order.
  function handleRealtimeBatch(socket, state, message) {
    const requestId = typeof message.requestId === "string" ? message.requestId : "";
    if (!state.supportsRealtimeBatch) {
      safeSend(socket, errorMessage("realtime_batch_not_negotiated",
        "Realtime batches require the negotiated realtime-batch capability.", requestId));
      return;
    }
    const batchError = realtimeBatchError(message, realtimeBatchItemLimit(config));
    if (batchError) {
      safeSend(socket, errorMessage("invalid_realtime_batch", batchError, requestId));
      return;
    }
    // The frame itself already counted one unit.
    state.messagesInWindow += realtimeBatchRateWeight(message.messages.length) - 1;
    if (state.messagesInWindow > config.rateLimitPerSecond) {
      safeSend(socket, errorMessage("rate_limited", "Message rate limit exceeded."));
      socket.close(1008, "rate_limited");
      return;
    }
    // One paste can take several frames, which all start from the same revision.
    const batch = state.hierarchyBatch ??= { revisions: new Set(), refused: new Map() };
    const seen = message.messages.find(item => item.type === "hierarchy_operation")?.baseRevision;
    for (const revision of batch.revisions) if (revision <= seen) batch.revisions.delete(revision);
    for (const [objectId, revision] of batch.refused) if (revision < seen) batch.refused.delete(objectId);
    inDurableGroup(state, () => {
      for (const item of message.messages) {
        if (socket.readyState !== WebSocket.OPEN) break;
        if (!admitRealtimeRequest(socket, state, item)) continue;
        // The batch was validated to hold only lock, Transform and Hierarchy items.
        messageHandlers.get(item.type)(socket, state, item, batch);
      }
    });
  }

  function handleTransformUpdate(socket, state, message) {
    withDurableSource(socket,state,message,() => executeAuthorityCommand({
      type: "transform_update",
      connection: state,
      message,
      nowUnixMs: Date.now(),
    }));
  }

  function handlePresenceUpdate(socket, state, message) {
    executeAuthorityCommand({type:"presence_update",connection:state,message,nowUnixMs:Date.now()});
  }

  function handleComponentMessage(socket, state, message) {
    const rejectComponent = result => {
      const live = authority.activeSession(state)?.session;
      const ledger = live && componentCollaboration?.ledgers.get(live);
      safeSend(socket, componentRejectedMessage(state, message, {error:result.error,
        reason:result.reason,repair:result.repair,epoch:ledger?.epoch ?? "",
        ledger:result.ledger,stale:result.stale}));
    };
    if (!componentCollaboration || !state.supportsComponentPropertySync) {
      rejectComponent({error:"component_sync_not_negotiated",reason:"Collider property synchronization was not negotiated."});
      return;
    }
    if (message.type === "component_ledger_retire") {
      // Retiring a retained ledger releases accepted work and reclaims a
      // capacity slot. It stays off unless the operator opts in, and a
      // durable Session is never released behind its SQLite checkpoint.
      if (!enableComponentLedgerRetirement) {
        rejectComponent({error:"component_ledger_retire_not_enabled",
          reason:"Collider ledger retirement is not enabled on this Coordinator."});
        return;
      }
      if (durable) {
        rejectComponent({error:"component_ledger_retire_durable_session",
          reason:"A durable Session retains its Collider ledger on disk; retire it only through its durable Project checkpoint transition."});
        return;
      }
    }
    const deliverComponent = result => {
      // The answer tells of the Session's current revision.
      flushDeferredGroup();
      if (!isLiveRealtimeConnection(socket, state)) return;
      if (result.error) { rejectComponent(result); return; }
      if (message.type === "component_scene_join") {
        const current = authority.activeSession(state)?.session;
        const ledger = current && componentCollaboration.ledgers.get(current);
        if (ledger?.sceneRequirementPending) {
          ledger.sceneRequirementPending = false;
          // Existing compatible Editors must gate this Scene's lock/edit
          // requests before applying their own Collider join snapshot.
          const required = {type:"component_scene_required",protocolVersion:PROTOCOL_VERSION,
            sceneId:ledger.sceneId,serverRevision:current.revision,
            ...(current.componentStructureSceneId ? {requiresStructure:true} : {})};
          for (const member of current.members.values()) {
            const peer = clientsByConnectionId.get(member.connectionId);
            if (member.supportsComponentPropertySync && peer?.state.supportsComponentPropertySync)
              safeSend(peer.socket,required);
          }
        }
      }
      if (["component_property_set","component_structure_set"].includes(message.type) && !result.replayed) {
        const current = authority.activeSession(state)?.session;
        const ledger = current && componentCollaboration.ledgers.get(current);
        if (ledger) for (const id of componentCollaboration.recipientConnectionIds(ledger)) {
          const peer = clientsByConnectionId.get(id);
          if (peer) safeSend(peer.socket, id === state.connectionId ? result : {...result,requestId:""});
        }
      } else safeSend(socket,result);
    };
    if (message.type === "component_scene_join") {
      withDurableSource(socket, state, message, () => componentCollaboration
        .join(state, message, () => isLiveRealtimeConnection(socket, state))
        .then(deliverComponent).catch(() => {
          rejectComponent({error:"component_admission_failed",reason:"Signed Scene admission could not complete."});
        }));
    } else inConnectionOrder(socket, state, message, () => {
      if (durableFaulted || stopping || socket.readyState !== WebSocket.OPEN) return;
      if (message.type === "component_ledger_retire") {
        const retired = componentCollaboration.retire(state,message,Date.now());
        if (!retired.message) { rejectComponent(retired); return; }
        // Every other Editor that still points at the released ledger must
        // stop using it; the receipt names exactly what was released.
        for (const id of retired.connectionIds) {
          if (id === state.connectionId) continue;
          const peer = clientsByConnectionId.get(id);
          if (peer) safeSend(peer.socket, {...retired.message,requestId:""});
        }
        safeSend(socket, retired.message);
        return;
      }
      const result = message.type === "component_property_set"
        ? componentCollaboration.commit(state,message,Date.now())
        : message.type === "component_structure_set"
          ? componentCollaboration.structure(state,message,Date.now())
        : message.type === "component_apply_report"
          ? componentCollaboration.report(state,message)
          : componentCollaboration.recover(state,message);
      if (durable && !result.error && !result.replayed && ["component_property_set","component_structure_set"].includes(message.type)) {
        const session = authority.activeSession(state).session;
        if (!persistDurableResult(state,session,[receiptOf(state,session,message.operationId,result)])) return;
      }
      deliverComponent(result);
    });
  }

  // WP6 Test Lab: bounded one-time freshness probe for future signed
  // Active Scene handoff. Echo is intentionally NOT an attestation,
  // an Inspector apply, or an authorization to write Scene/Component data.
  function handleComponentSourceChallenge(socket, state, message) {
    if (!state.supportsComponentRecoveryPreview) {
      safeSend(socket, errorMessage("unsupported_message",
        "Read-only WP6 challenge was not explicitly negotiated.",
        typeof message.requestId === "string" ? message.requestId : ""));
      return;
    }
    const isIssue = message.type === "component_source_challenge_request";
    const fields = isIssue
      ? ["type", "protocolVersion", "requestId", "sceneId"]
      : ["type", "protocolVersion", "requestId", "sceneId", "nonce"];
    if (Object.keys(message).length !== fields.length ||
        Object.keys(message).some(field => !fields.includes(field))) {
      safeSend(socket, errorMessage(
        "component_source_challenge_invalid", "Exact WP6 challenge fields are required.",
        typeof message.requestId === "string" ? message.requestId : ""));
      return;
    }
    const result = isIssue
      ? issueComponentSourceChallenge(
          coordinator, authority, state, message.sceneId)
      : consumeComponentSourceChallenge(
          coordinator, authority, state, message.sceneId, message.nonce);
    if (result.error) {
      safeSend(socket, errorMessage(result.error, result.reason,
        typeof message.requestId === "string" ? message.requestId : ""));
      return;
    }
    safeSend(socket, {
      ...result,
      type: isIssue ? "component_source_challenge" : "component_source_challenge_echo_result",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
    });
  }

  function handleComponentRecoveryPreview(socket, state, message) {
    // Never grant Component reads to legacy or spoofed clients. No
    // network-provided seed or write/Undo operation exists here.
    if (!state.supportsComponentRecoveryPreview) {
      safeSend(socket, errorMessage(
        "unsupported_message", "Component recovery preview was not negotiated.",
        typeof message.requestId === "string" ? message.requestId : "",
      ));
      return;
    }
    const fields = [
      "type", "protocolVersion", "requestId", "sceneId",
      "knownRevision", "knownFingerprint",
    ];
    if (Object.keys(message).length !== fields.length ||
        Object.keys(message).some(field => !fields.includes(field))) {
      safeSend(socket, errorMessage(
        "component_recovery_request_invalid",
        "Component recovery requests require exactly the six defined fields.",
        typeof message.requestId === "string" ? message.requestId : "",
      ));
      return;
    }
    const request = {
      requestId: message.requestId,
      sceneId: message.sceneId,
      knownRevision: message.knownRevision,
      knownFingerprint: message.knownFingerprint,
    };
    // The current realtime Session alone is not enough. The Editor must
    // ALSO be the exact live Project member with a still-valid Owner/
    // Publisher signed Baseline. Otherwise a raw WS client could bypass
    // the opt-in Unity Editor's local Project source check.
    const projectGate = inspectCurrentSignedProjectForRecoveryPreview(
      coordinator, authority, state,
    );
    if (projectGate.error) {
      safeSend(socket, errorMessage(
        projectGate.error, projectGate.reason,
        typeof message.requestId === "string" ? message.requestId : "",
      ));
      return;
    }
    const result = authority.inspectComponentRecoveryPreview(
      state, request, Math.min(64 * 1024, config.maxMessageBytes),
    );
    if (result.error) {
      safeSend(socket, errorMessage(
        result.error, result.reason, typeof message.requestId === "string" ? message.requestId : "",
      ));
      return;
    }
    const response = {
      ...result,
      type: "component_recovery_preview",
      protocolVersion: PROTOCOL_VERSION,
    };
    if (Buffer.byteLength(JSON.stringify(response), "utf8") > config.maxMessageBytes) {
      safeSend(socket, errorMessage(
        "component_recovery_snapshot_size_limit",
        "The Component recovery preview exceeds the configured wire message limit.",
        message.requestId,
      ));
      return;
    }
    safeSend(socket, response);
  }

  // Every message type admitted after Hello, ping and realtime batches.
  const messageHandlers = new Map([
    ...COMPONENT_MESSAGE_TYPES.map(type => [type, handleComponentMessage]),
    ["presence_update", handlePresenceUpdate],
    ["hierarchy_seed", handleHierarchySeed],
    ["hierarchy_operation", handleHierarchyOperation],
    ["asset_edit", handleAsset],
    ["asset_file", handleAsset],
    ["asset_moves", handleAsset],
    ["asset_deletes", handleAsset],
    ["asset_packages", handleAsset],
    ["asset_media", handleAssetMedia],
    ["asset_media_chunk", handleAssetMediaChunk],
    ["asset_media_get", handleAssetMediaGet],
    ["lock_request", handleLockRequest],
    ["lock_release", handleLockRelease],
    ["transform_update", handleTransformUpdate],
    ["component_source_challenge_request", handleComponentSourceChallenge],
    ["component_source_challenge_echo", handleComponentSourceChallenge],
    ["component_recovery_preview_request", handleComponentRecoveryPreview],
    ["project_peer_announce", handleProjectPeerAnnounce],
    ["project_baseline_publish", handleProjectBaselinePublish],
  ]);

  // Without a Project registration this connection cannot use Project
  // Transfer or anything that needs it.
  function dropProjectCapabilities(state) {
    state.supportsProjectTransfer = false;
    state.supportsComponentPropertySync = false;
    state.supportsComponentStructureSync = false;
    state.supportsPrimitiveTemplateSync = false;
  }

  function handleHello(socket, state, message) {
    if (state.helloAccepted) {
      safeSend(socket, errorMessage("hello_already_received", "Hello was already accepted.", message.requestId ?? ""));
      return;
    }

    const wants = requestedHelloCapabilities(message);
    const validationError = helloValidationError(message, wants, { durable: Boolean(durable), enablePrimitiveTemplateSync });
    if (validationError) {
      safeSend(socket, errorMessage("invalid_hello", validationError, message.requestId ?? ""));
      return;
    }

    const requestedProject = message.projectId.trim();
    if (pausedProject(requestedProject)) {
      closeWithProtocolError(socket,"private_project_paused",
        "The Host is reviewing a saved Project. Reconnect when the pause ends.",message.requestId);
      return;
    }
    if ((ownedProjectId && requestedProject !== ownedProjectId) ||
        durable?.isParkedProject(requestedProject)) {
      closeWithProtocolError(socket, "project_not_hosted",
        "This Host serves a different Project. Check the invitation and reconnect.", message.requestId);
      return;
    }
    if (ownedSessionId && message.sessionId.trim() !== ownedSessionId) {
      closeWithProtocolError(socket, "session_replaced",
        "The Host started a new Session. Ask the Host for a new invitation.", message.requestId);
      return;
    }

    const session = wants.supportsHierarchySync
      ? authority.sessions.get(makeSessionKey(message.projectId.trim(), message.sessionId.trim())) : null;
    const hasSurfaces = () => Array.from(session?.hierarchyObjects.values() ?? [])
      .some(row => isStockSurface(row.primitiveTemplate));
    if (!wants.supportsStockSurfaces && hasSurfaces()) {
      closeWithProtocolError(socket, "stock_surface_editor_required",
        "This Session has shared Planes or Quads. Join with a compatible Editor using Built-in, URP with package Lit or HDRP with DefaultHDMaterial.", message.requestId);
      return;
    }
    const extendedColliderEnabled = enableComponentPropertySync && wants.supportsExtendedCollider;
    if (!extendedColliderEnabled && sessionRequiresExtendedCollider(session)) {
      closeWithProtocolError(socket, "extended_collider_editor_required",
        "Update the TeamForge Editor package to join this Scene with Capsule Collider state.", message.requestId);
      return;
    }
    if (wants.supportsHierarchySync && !wants.supportsHierarchyActiveState) {
      // Legacy Hierarchy clients cannot apply an explicitly inactive row.
      // Refuse before accepting hello or registering any Project/Presence state.
      for (const row of session?.hierarchyObjects.values() ?? []) {
        if (row.activeState !== "inactive") continue;
        closeWithProtocolError(socket, "hierarchy_active_state_upgrade_required",
          "This Session has inactive shared GameObjects. Update TeamForge to join Hierarchy Sync.", message.requestId);
        return;
      }
    }
    if (wants.supportsHierarchySync && !wants.supportsHierarchyObjectSettings &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(requiresHierarchyObjectSettings)) {
      // Same boundary for Tag, Layer or Static values shared in this Session.
      closeWithProtocolError(socket, "hierarchy_object_settings_upgrade_required",
        "This Session shared GameObject Tag, Layer or Static values. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync &&
        !(wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsRectTransformCreate) &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(isSessionCreatedUiRow)) {
      // An older Editor would build a plain GameObject for a UI object
      // created in this Session, without its RectTransform and layout.
      closeWithProtocolError(socket, "rect_transform_create_upgrade_required",
        "This Session shared new UI objects. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && !wants.supportsLightCreate &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(isSessionCreatedLightRow)) {
      // An older Editor would build an empty GameObject for a Light created
      // in this Session.
      closeWithProtocolError(socket, "light_create_upgrade_required",
        "This Session shared new Lights. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && !(wants.supportsLightCreate && wants.supportsLightEdit) &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(isChangedSavedLightRow)) {
      // An older Editor would keep the saved values of a Light changed here.
      closeWithProtocolError(socket, "light_edit_upgrade_required",
        "This Session changed saved Lights. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && !wants.supportsCamera &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(isSharedCameraRow)) {
      // An older Editor would miss a created Camera or keep a saved one's old view.
      closeWithProtocolError(socket, "camera_upgrade_required",
        "This Session shared Cameras. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    const unsupportedValue = wants.supportsHierarchySync
      ? unsupportedChangedValue(session?.hierarchyObjects.values() ?? [], wants) : undefined;
    if (unsupportedValue) {
      closeWithProtocolError(socket, `${unsupportedValue.anyRow.code}_upgrade_required`,
        `This Session changed ${unsupportedValue.anyRow.words} on objects. Update TeamForge to join Hierarchy Sync.`, message.requestId);
      return;
    }

    if (wants.supportsHierarchySync &&
        !(wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsPrefabInstanceCreate) &&
        Array.from(session?.hierarchyObjects.values() ?? []).some(isSessionPrefabRow)) {
      // An older Editor could not build a Prefab instance placed in this
      // Session or bind its parts.
      closeWithProtocolError(socket, "prefab_instance_create_upgrade_required",
        "This Session shared placed Prefab instances. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && session?.prefabChildScaleUsed === true &&
        !(wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsPrefabInstanceCreate &&
          wants.supportsPrefabSourceOrder && wants.supportsPrefabChildScale)) {
      closeWithProtocolError(socket, "prefab_child_scale_upgrade_required",
        "This Session shared Prefab child scale overrides. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && session?.prefabChildActiveUsed === true &&
        !(wants.supportsPrefabChildActive && wants.supportsPrefabChildScale && wants.supportsHierarchyActiveState)) {
      closeWithProtocolError(socket, "prefab_child_active_upgrade_required",
        "This Session shared a Prefab child checkbox override. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    if (wants.supportsHierarchySync && !wants.supportsPrefabOverrides && session?.prefabOverridesUsed === true) {
      closeWithProtocolError(socket, "prefab_overrides_upgrade_required",
        "This Session shared a changed Prefab instance. Update TeamForge to join Hierarchy Sync.", message.requestId);
      return;
    }

    state.helloAccepted = true;
    // Never send a frame larger than this client announced it can receive.
    socket[MAX_OUTBOUND_BYTES] = Math.min(config.maxMessageBytes,
      clientReceiveBudget(message.maxReceivedMessageBytes));
    state.componentSnapshotBytes = socket[MAX_OUTBOUND_BYTES];
    state.lastPongAt = performance.now();
    state.nextHeartbeatAt = state.lastPongAt + config.heartbeatIntervalMilliseconds;
    state.supportsPresence = wants.supportsPresence;
    state.supportsTransformSync = wants.supportsTransformSync;
    state.supportsHierarchySync = wants.supportsHierarchySync;
    state.supportsComponentRecoveryPreview =
      enableComponentRecoveryPreview && wants.supportsComponentRecoveryPreview && wants.supportsHierarchySync;
    state.supportsProjectTransfer = wants.supportsProjectTransfer;
    state.supportsComponentPropertySync = enableComponentPropertySync && wants.supportsComponentPropertySync;
    state.supportsComponentStructureSync = enableComponentStructureSync && wants.supportsComponentStructureSync && state.supportsComponentPropertySync;
    state.supportsPrimitiveTemplateSync = enablePrimitiveTemplateSync && wants.supportsPrimitiveTemplateSync && state.supportsComponentStructureSync;
    state.supportsDurableSessionRecovery = Boolean(durable && wants.supportsDurableSessionRecovery && wants.supportsTransformSync);
    state.supportsHierarchyRenameRecovery = state.supportsDurableSessionRecovery && wants.supportsHierarchySync && wants.supportsHierarchyRenameRecovery;
    state.supportsHierarchyReparentRecovery = state.supportsDurableSessionRecovery && wants.supportsHierarchySync && wants.supportsHierarchyReparentRecovery;
    state.supportsHierarchySiblingRecovery = state.supportsDurableSessionRecovery && wants.supportsHierarchySync && wants.supportsHierarchySiblingRecovery;
    state.supportsHierarchyActiveState = wants.supportsHierarchySync && wants.supportsHierarchyActiveState;
    state.supportsHierarchyObjectSettings = wants.supportsHierarchySync && wants.supportsHierarchyObjectSettings;
    // UI layout rides on Transform updates, so it needs Transform Sync.
    state.supportsRectTransformLayout = wants.supportsTransformSync && wants.supportsRectTransformLayout;
    // A created UI object is a new GameObject with a RectTransform, placed by
    // its layout, so creating one needs both the layout and Hierarchy Sync.
    state.supportsRectTransformCreate = state.supportsRectTransformLayout && wants.supportsHierarchySync &&
      wants.supportsRectTransformCreate;
    // A created Light is a new GameObject with a Light component.
    state.supportsLightCreate = wants.supportsHierarchySync && wants.supportsLightCreate;
    // Changing one needs an Editor that can build it in the first place.
    state.supportsLightEdit = state.supportsLightCreate && wants.supportsLightEdit;
    // A created Camera is a new GameObject with a Camera component.
    state.supportsCamera = wants.supportsHierarchySync && wants.supportsCamera;
    // Materials and added Components are part of the Hierarchy row.
    Object.assign(state, anyRowCapabilitiesOf(wants, wants.supportsHierarchySync));
    // A placed Prefab instance can hold UI objects, so it needs the layout too.
    state.supportsPrefabInstanceCreate = state.supportsRectTransformLayout && wants.supportsHierarchySync &&
      wants.supportsPrefabInstanceCreate;
    state.supportsPrefabSourceOrder = state.supportsPrefabInstanceCreate && wants.supportsPrefabSourceOrder;
    state.supportsPrefabChildScale = state.supportsPrefabSourceOrder && wants.supportsPrefabChildScale;
    state.supportsPrefabChildActive = state.supportsPrefabChildScale && state.supportsHierarchyActiveState && wants.supportsPrefabChildActive;
    state.supportsPrefabOverrides = state.supportsPrefabChildActive && wants.supportsPrefabOverrides;
    state.supportsSiblingShifts = wants.supportsHierarchySync && wants.supportsSiblingShifts;
    state.supportsAssetEdits = wants.supportsPresence && wants.supportsAssetEdits;
    state.supportsAssetFiles = state.supportsAssetEdits && wants.supportsAssetFiles;
    state.mediaChunkBytes = mediaChunkBytes(inboundMessageBudget(config), socket[MAX_OUTBOUND_BYTES]);
    state.supportsAssetMedia = state.supportsAssetFiles && wants.supportsAssetMedia && config.maxAssetMediaFileBytes > 0 && state.mediaChunkBytes > 0;
    state.supportsAssetScripts = state.supportsAssetMedia && wants.supportsAssetScripts;
    state.supportsAssetMoves = state.supportsAssetFiles && wants.supportsAssetMoves;
    state.supportsAssetDeletes = state.supportsAssetFiles && wants.supportsAssetDeletes;
    state.supportsAssetPackages = state.supportsAssetFiles && wants.supportsAssetPackages;
    // Like message parts, the flag is ignored where it cannot apply.
    state.supportsRealtimeBatch = wants.supportsTransformSync && wants.supportsRealtimeBatch;
    // Only Hierarchy snapshots and seeds and the late-join Transform
    // snapshot travel in parts, and parts need Hierarchy Sync. Twice the
    // assembled budget may wait in this socket's send buffer, for those two
    // snapshots sent back to back at join (#1143), and what assets have then.
    state.supportsMessageParts = wants.supportsHierarchySync && wants.supportsMessageParts &&
      hierarchySnapshotBudget(config) > effectiveSnapshotBudget(config, "maxHierarchySnapshotBytes");
    if (state.supportsMessageParts) {
      const assembled = hierarchySnapshotBudget(config);
      state.messageParts = new MessagePartAssembler(assembled);
      socket[MAX_ASSEMBLED_BYTES] = assembled;
      socket[MAX_BUFFERED_BYTES] = config.maxBufferedBytes + 2 * assembled;
    }
    if (wants.supportsAssetEdits) socket[MAX_BUFFERED_BYTES] += MAXIMUM_ASSET_EDIT_BYTES + MAXIMUM_ASSET_FILE_BYTES;
    if (state.supportsAssetMoves) socket[MAX_BUFFERED_BYTES] += MAXIMUM_ASSET_MOVE_BYTES;
    if (state.supportsAssetDeletes) socket[MAX_BUFFERED_BYTES] += MAXIMUM_ASSET_DELETE_BYTES;
    if (state.supportsAssetPackages) socket[MAX_BUFFERED_BYTES] += MAXIMUM_ASSET_PACKAGE_BYTES;
    if (state.supportsAssetMedia) socket[MAX_BUFFERED_BYTES] += MAXIMUM_ASSET_MEDIA_STATE_BYTES + 2 * state.mediaChunkBytes;
    const projectBeforeHierarchy = state.supportsHierarchyRenameRecovery || state.supportsHierarchyReparentRecovery ||
      state.supportsHierarchySiblingRecovery;
    state.userId = wants.supportsPresence || wants.supportsProjectTransfer ? message.userId.trim() : state.connectionId;
    state.userColor = wants.supportsPresence ? message.userColor.toUpperCase() : deterministicColor(state.connectionId);
    state.userName = message.userName.trim();
    state.projectId = message.projectId.trim();
    state.sessionId = message.sessionId.trim();
    identifyClientRole(state, classifyAcceptedHello(state));

    let projectRegistrationError = wants.supportsProjectTransfer
      ? projectRegistrationCapacityError(state)
      : null;
    // Collider admission and Hierarchy recovery depend on actual
    // Project registration before the capability is advertised.
    if (!projectRegistrationError && (state.supportsComponentPropertySync || projectBeforeHierarchy))
      projectRegistrationError = registerProjectClient(state);
    if (projectRegistrationError) {
      if (state.supportsDurableSessionRecovery) {
        closeWithProtocolError(socket,"project_session_limit",projectRegistrationError,message.requestId);
        return;
      }
      dropProjectCapabilities(state);
    }
    state.supportsStockSurfaces = state.supportsPrimitiveTemplateSync && wants.supportsStockSurfaces;
    if (wants.supportsStockSurfaces && !state.supportsStockSurfaces && hasSurfaces()) {
      closeWithProtocolError(socket, "stock_surface_editor_required",
        "Primitive synchronization must be available to join this Scene with shared Planes or Quads.", message.requestId);
      return;
    }
    state.supportsExtendedCollider = state.supportsComponentPropertySync && extendedColliderEnabled;
    if (extendedColliderEnabled && !state.supportsExtendedCollider && sessionRequiresExtendedCollider(session)) {
      closeWithProtocolError(socket, "extended_collider_editor_required",
        "Collider synchronization must be available to join this Scene with Capsule Collider state.", message.requestId);
      return;
    }
    const durableSession = state.supportsDurableSessionRecovery
      ? authority.getOrCreateSession(makeSessionKey(state.projectId,state.sessionId)) : null;
    const durableSessionId = durableSession ? durable.lineageFor(durableSession) : null;

    safeSend(socket, {
      type: "hello_ack",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      connectionId: state.connectionId,
      serverVersion: SERVER_VERSION,
      serverTimestampUnixMs: Date.now(),
      // Effective #658 budgets: the client can plan without guessing, and
      // none of them can exceed what a Unity Editor receives in one frame.
      maxInboundMessageBytes: inboundMessageBudget(config),
      maxOutboundMessageBytes: socket[MAX_OUTBOUND_BYTES],
      maxHierarchySnapshotBytes: effectiveSnapshotBudget(config, "maxHierarchySnapshotBytes"),
      maxSnapshotBytes: effectiveSnapshotBudget(config, "maxSnapshotBytes"),
      presenceEnabled: state.supportsPresence,
      transformSyncEnabled: state.supportsTransformSync,
      hierarchySyncEnabled: state.supportsHierarchySync,
      // Do not change legacy hello_ack shape unless this preview is
      // explicitly requested. Do NOT advertise Component/Inspector sync.
      ...(wants.supportsComponentRecoveryPreview
        ? { componentRecoveryPreviewEnabled: state.supportsComponentRecoveryPreview }
        : {}),
      ...(wants.supportsComponentPropertySync ? {
        componentPropertySyncEnabled: state.supportsComponentPropertySync,
        componentStructureSyncEnabled: state.supportsComponentStructureSync,
        ...(state.supportsComponentPropertySync && enableComponentStructureSync ? {componentStructureSceneId:
          authority.sessions.get(makeSessionKey(state.projectId,state.sessionId))?.componentStructureSceneId ?? ""} : {}),
        ...(state.supportsComponentPropertySync ? {componentPropertySceneId:
          authority.sessions.get(makeSessionKey(state.projectId,state.sessionId))?.componentPropertySceneId ?? ""} : {}),
      } : {}),
      ...(wants.supportsPrimitiveTemplateSync ? {primitiveTemplateSyncEnabled:state.supportsPrimitiveTemplateSync} : {}),
      ...(wants.supportsStockSurfaces ? {stockSurfacesEnabled:state.supportsStockSurfaces} : {}),
      ...(wants.supportsExtendedCollider ? {extendedColliderEnabled:state.supportsExtendedCollider} : {}),
      ...(durableSessionId ? {durableSessionRecoveryEnabled:true,authorityEpoch:durableSession.durableEpoch,durableSessionId} : {}),
      ...(state.supportsHierarchyRenameRecovery ? { hierarchyRenameRecoveryEnabled: true } : {}),
      ...(state.supportsHierarchyReparentRecovery ? { hierarchyReparentRecoveryEnabled: true } : {}),
      ...(state.supportsHierarchySiblingRecovery ? { hierarchySiblingRecoveryEnabled: true } : {}),
      ...(state.supportsHierarchyActiveState ? { hierarchyActiveStateEnabled: true } : {}),
      ...(state.supportsHierarchyObjectSettings ? { hierarchyObjectSettingsEnabled: true } : {}),
      ...(state.supportsRectTransformLayout ? { rectTransformLayoutEnabled: true } : {}),
      ...(state.supportsRectTransformCreate ? { rectTransformCreateEnabled: true } : {}),
      ...(state.supportsLightCreate ? { lightCreateEnabled: true } : {}),
      ...(state.supportsLightEdit ? { lightEditEnabled: true } : {}),
      ...(state.supportsCamera ? { cameraEnabled: true } : {}),
      ...Object.fromEntries(ANY_ROW_VALUES.filter(({ anyRow }) => state[anyRow.capability])
        .map(({ anyRow }) => [anyRow.ack, true])),
      ...(state.supportsPrefabInstanceCreate ? { prefabInstanceCreateEnabled: true } : {}),
      ...(state.supportsPrefabSourceOrder ? { prefabSourceOrderEnabled: true } : {}),
      ...(state.supportsPrefabChildScale ? { prefabChildScaleEnabled: true } : {}),
      ...(state.supportsPrefabChildActive ? { prefabChildActiveEnabled: true } : {}),
      ...(state.supportsPrefabOverrides ? { prefabOverridesEnabled: true } : {}),
      ...(state.supportsAssetEdits ? { assetEditsEnabled: true } : {}),
      ...(state.supportsAssetFiles ? { assetFilesEnabled: true } : {}),
      ...(state.supportsAssetMoves ? { assetMovesEnabled: true } : {}),
      ...(state.supportsAssetDeletes ? { assetDeletesEnabled: true } : {}),
      ...(state.supportsAssetPackages ? { assetPackagesEnabled: true } : {}),
      ...(state.supportsAssetMedia ? { assetMediaEnabled: true, maxAssetMediaFileBytes: config.maxAssetMediaFileBytes,
        maxAssetMediaChunkBytes: state.mediaChunkBytes } : {}),
      ...(state.supportsAssetScripts ? { assetScriptsEnabled: true } : {}),
      ...(wants.supportsMessageParts ? { messagePartsEnabled: state.supportsMessageParts,
        ...(state.supportsMessageParts ? { maxAssembledMessageBytes: hierarchySnapshotBudget(config) } : {}) } : {}),
      // A multi-object selection may lock this many objects at once, and
      // its lock, Transform and release messages of one tick may share a frame.
      // The rate figures let the Editor pace a large drag to this server's
      // own message budget instead of a guess that fits every server.
      ...(state.supportsRealtimeBatch ? { realtimeBatchEnabled: true,
        maxRealtimeBatchItems: realtimeBatchItemLimit(config),
        realtimeBatchHierarchy: state.supportsHierarchySync === true,
        maxLocksPerConnection: config.maxLocksPerConnection,
        realtimeBatchItemsPerRateUnit: REALTIME_BATCH_ITEMS_PER_RATE_UNIT,
        rateLimitPerSecond: config.rateLimitPerSecond } : {}),
      projectTransferEnabled: state.supportsProjectTransfer,
      userId: state.userId,
      userColor: state.userColor,
    });

    // Hierarchy recovery needs the signed Project pin to reconcile the first
    // Hierarchy snapshot. Transform still depends on that Hierarchy.
    if (projectBeforeHierarchy) {
      sendProjectSnapshot(state, message.requestId);
    }
    if (state.supportsPresence) {
      registerPresence(socket, state, message.requestId);
    }
    if (state.supportsProjectTransfer && !projectBeforeHierarchy) {
      if (!state.projectClientRegistered)
        projectRegistrationError = registerProjectClient(state);
      if (projectRegistrationError) {
        dropProjectCapabilities(state);
        safeSend(socket, errorMessage("project_session_limit", projectRegistrationError, message.requestId));
      } else {
        state.projectClientRegistered = true;
        sendProjectSnapshot(state, message.requestId);
      }
    } else if (projectRegistrationError) {
      safeSend(socket, errorMessage("project_session_limit", projectRegistrationError, message.requestId));
    }
    return;
  }


  let transportReady = false;
  const httpServer = createServer((request, response) => {
    if (!transportReady || stopping) {
      response.setHeader("Connection", "close");
      writeJson(response, 503, { error: "server_not_ready" });
      return;
    }
    if ((request.method === "GET" || request.method === "HEAD") && requestPath(request) === config.healthPath) {
      if (durableFaulted) { writeJson(response,503,{error:"durable_storage_unavailable"}); return; }
      writeJson(response, 200, {
        status: "ok",
        ...(privateSuccessorBlocked?{privateSuccessorBlocked:true}:{}),
        service: "unity-teamforge-server",
        serverVersion: SERVER_VERSION,
        protocolVersion: PROTOCOL_VERSION,
        healthPath: config.healthPath,
        wsPath: config.wsPath,
        authenticationRequired: Boolean(config.authToken),
        lifecycleInstanceId: lifecycleInstanceId || null,
        uptimeSeconds: Math.floor((performance.now() - startedAt) / 1_000),
        connections: clients.size,
        sessions: aggregateSessionCount(sessions, projectSessions),
        presenceMembers: countMembers(sessions),
        activeLocks: countSessionMapEntries(sessions, "locks"),
        retainedTransforms: countSessionMapEntries(sessions, "transforms"),
        hierarchyObjects: countSessionMapEntries(sessions, "hierarchyObjects"),
        hierarchyTombstones: countSessionMapEntries(sessions, "hierarchyTombstones"),
        hierarchyScenes: Array.from(sessions.values()).reduce(
          (count, session) => count + (session.hierarchySceneIds?.size ?? 0),
          0,
        ),
        projectRegistries: projects.size,
        projectBaselines: Array.from(projects.values()).filter((project) => project.baseline).length,
        projectSessions: projectSessions.size,
        projectClients: coordinator.countMembers(),
        projectPeers: coordinator.countMembers(true),
      });
      return;
    }

    // Unity's WebSocket does not say why it was refused, so an Editor asks once more without one.
    if (requestPath(request) === config.wsPath) {
      const refused = !hasValidBearerToken(request, config.authToken) ? [401, "Unauthorized"]
        : clients.size >= config.maxConnections ? [503, "Service Unavailable"] : [426, "Upgrade Required"];
      if (refused[0] === 426) response.setHeader("Upgrade", "websocket");
      writeJson(response, refused[0], { error: refused[1] });
      return;
    }

    writeJson(response, 404, { error: "not_found" });
  });

  const webSocketServer = new WebSocketServer({
    noServer: true,
    clientTracking: false,
    maxPayload: inboundMessageBudget(config),
    perMessageDeflate: false,
  });

  httpServer.on("upgrade", (request, socket, head) => {
    if (privateSuccessorBlocked || !transportReady || stopping) {
      rejectUpgrade(socket, 503, "Service Unavailable");
      return;
    }
    if (requestPath(request) !== config.wsPath) {
      rejectUpgrade(socket, 404, "Not Found");
      return;
    }
    if (!hasValidBearerToken(request, config.authToken)) {
      rejectUpgrade(socket, 401, "Unauthorized");
      return;
    }
    if (clients.size >= config.maxConnections) {
      rejectUpgrade(socket, 503, "Service Unavailable");
      return;
    }

    webSocketServer.handleUpgrade(request, socket, head, (webSocket) => {
      webSocketServer.emit("connection", webSocket, request);
    });
  });

  webSocketServer.on("connection", (socket) => {
    // Transport deadlines and message windows measure elapsed time. Protocol
    // timestamps and authority leases keep using Unix time.
    const connectedAt = performance.now();
    const state = {
      connectionId: randomUUID(),
      helloAccepted: false,
      clientRole: CLIENT_ROLE.PENDING,
      supportsPresence: false,
      supportsTransformSync: false,
      supportsHierarchySync: false,
      supportsHierarchyRenameRecovery: false,
      supportsHierarchyReparentRecovery: false,
      supportsHierarchySiblingRecovery: false,
      supportsHierarchyActiveState: false,
      supportsHierarchyObjectSettings: false,
      supportsRectTransformLayout: false,
      supportsRectTransformCreate: false,
      supportsLightCreate: false,
      supportsLightEdit: false,
      supportsCamera: false,
      ...anyRowCapabilitiesOf({}),
      supportsPrefabInstanceCreate: false,
      supportsPrefabSourceOrder: false,
      supportsPrefabChildScale: false,
      supportsPrefabChildActive: false,
      supportsPrefabOverrides: false,
      supportsSiblingShifts: false,
      supportsAssetEdits: false,
      supportsAssetFiles: false,
      supportsAssetMedia: false,
      supportsAssetScripts: false,
      supportsAssetMoves: false,
      supportsAssetDeletes: false,
      supportsAssetPackages: false,
      mediaChunkBytes: 0,
      mediaUpload: null,
      mediaStoring: null,
      mediaReading: false,
      supportsComponentRecoveryPreview: false,
      supportsComponentPropertySync: false,
      supportsExtendedCollider: false,
      supportsComponentStructureSync: false,
      supportsPrimitiveTemplateSync: false,
      supportsStockSurfaces: false,
      supportsProjectTransfer: false,
      supportsMessageParts: false,
      messageParts: null,
      projectClientRegistered: false,
      userId: "",
      userColor: "",
      userName: "",
      projectId: "",
      sessionId: "",
      sessionKey: "",
      rateWindowStartedAt: connectedAt,
      messagesInWindow: 0,
      helloDeadlineAt: connectedAt + config.helloTimeoutMilliseconds,
      lastPongAt: connectedAt,
      nextHeartbeatAt: connectedAt + config.heartbeatIntervalMilliseconds,
    };

    socket[MAX_BUFFERED_BYTES] = config.maxBufferedBytes;
    // Every outbound frame must fit what this connection can receive. Until a
    // Hello announces a receive budget, the Editor limit is the conservative
    // bound that all current clients honour (#658).
    socket[MAX_OUTBOUND_BYTES] = Math.min(config.maxMessageBytes, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);
    socket[CLIENT_STATE] = state;
    clients.add(socket);
    clientsByConnectionId.set(state.connectionId, { socket, state });
    logger.info(`WebSocket connected (${state.connectionId}) [pending hello].`);

    socket.on("message", (data, isBinary) => {
      if (durableFaulted) {
        socket.close(1011,"durable_storage_unavailable");
        return;
      }
      const now = performance.now();
      if (now - state.rateWindowStartedAt >= 1_000) {
        state.rateWindowStartedAt = now;
        state.messagesInWindow = 0;
      }
      state.messagesInWindow += 1;
      if (state.messagesInWindow > config.rateLimitPerSecond) {
        safeSend(socket, errorMessage("rate_limited", "Message rate limit exceeded."));
        socket.close(1008, "rate_limited");
        return;
      }

      if (isBinary) {
        closeWithProtocolError(socket, "binary_not_supported", "Only UTF-8 JSON messages are supported.");
        return;
      }

      let message;
      try {
        message = JSON.parse(data.toString("utf8"));
      } catch {
        closeWithProtocolError(socket, "invalid_json", "Message is not valid JSON.");
        return;
      }

      const envelopeError = validateEnvelope(message);
      if (envelopeError) {
        closeWithProtocolError(socket, "invalid_envelope", envelopeError, message?.requestId ?? "");
        return;
      }

      if (!state.helloAccepted && message.type !== "hello") {
        safeSend(
          socket,
          errorMessage("hello_required", "A valid hello message must be sent first.", message.requestId ?? ""),
        );
        return;
      }

      // A message sent in parts is handled once its last part arrives, as if
      // it had come in one frame. Only a Hierarchy seed may arrive this way.
      if (message.type === MESSAGE_PART_TYPE) {
        if (!state.messageParts) {
          closeWithProtocolError(socket, "message_parts_not_negotiated",
            "Message parts require the negotiated message-parts capability.");
          return;
        }
        const assembled = state.messageParts.accept(message);
        if (assembled.error) {
          closeWithProtocolError(socket, "invalid_message_part", assembled.error);
          return;
        }
        if (assembled.complete === undefined) return;
        try {
          message = JSON.parse(assembled.complete);
        } catch {
          closeWithProtocolError(socket, "invalid_json", "The assembled message is not valid JSON.");
          return;
        }
        const assembledError = validateEnvelope(message) ??
          (INBOUND_PART_MESSAGE_TYPES.has(message.type) ? null : "This message type cannot be sent in parts.");
        if (assembledError) {
          closeWithProtocolError(socket, "invalid_envelope", assembledError, message?.requestId ?? "");
          return;
        }
      }

      if (message.type === "hello") {
        handleHello(socket, state, message);
        return;
      }

      if (!admitRealtimeRequest(socket, state, message)) return;

      if (message.type === "ping") {
        const validationError = validateText(message.requestId, "requestId", 128);
        if (validationError || !Number.isSafeInteger(message.clientTimestampUnixMs)) {
          safeSend(
            socket,
            errorMessage(
              "invalid_ping",
              validationError ?? "clientTimestampUnixMs must be a safe integer.",
              message.requestId ?? "",
            ),
          );
          return;
        }
        safeSend(socket, {
          type: "pong",
          protocolVersion: PROTOCOL_VERSION,
          requestId: message.requestId,
          clientTimestampUnixMs: message.clientTimestampUnixMs,
          serverTimestampUnixMs: Date.now(),
        });
        return;
      }

      if (message.type === REALTIME_BATCH_TYPE) {
        handleRealtimeBatch(socket, state, message);
        return;
      }

      const handler = messageHandlers.get(message.type);
      if (handler) {
        handler(socket, state, message);
        return;
      }

      safeSend(
        socket,
        errorMessage("unsupported_message", `Unsupported message type: ${message.type}`, message.requestId ?? ""),
      );
    });

    socket.on("error", (error) => {
      logger.warn(`WebSocket error (${state.connectionId}): ${error.message}`);
    });

    socket.on("pong", () => {
      state.lastPongAt = Math.max(state.lastPongAt, performance.now());
    });

    socket.on("close", () => {
      clients.delete(socket);
      componentCollaboration?.removeConnection(state);
      clientsByConnectionId.delete(state.connectionId);
      removeProjectClient(state);
      removePresence(socket, state);
      logger.info(`WebSocket disconnected (${state.connectionId}) [${disconnectedClientRole(state)}].`);
    });
  });

  httpServer.on("clientError", (_error, socket) => {
    if (socket.writable) {
      socket.end("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
    }
  });

  function stoppingError() {
    return Object.assign(new Error("TeamForge server is stopping or already stopped."), { code: "server_stopping" });
  }

  function start() {
    if (stopping) return Promise.reject(stoppingError());
    if (!startPromise) {
      startPromise = startListening();
      const pending = startPromise;
      pending.catch(() => {
        // A failed bind may be retried while this instance remains open.
        if (startPromise === pending && !stopping) startPromise = null;
      });
    }
    return startPromise;
  }

  async function bindTransport() {
    if (stopping) throw stoppingError();
    await new Promise((resolve, reject) => {
      const onError = (error) => {
        httpServer.off("error", onError);
        httpServer.off("listening", onListening);
        reject(error);
      };
      const onListening = () => {
        httpServer.off("error", onError);
        resolve();
      };
      httpServer.once("error", onError);
      httpServer.once("listening", onListening);
      try {
        httpServer.listen(config.port, config.host);
      } catch (error) {
        onError(error);
      }
    });
  }

  async function startListening() {
    if (durableSessionDatabasePath) {
      try {
        durable = new DurableSessionRuntime({filePath:durableSessionDatabasePath,managedRoot:componentProjectManagedRoot,
          authority,coordinator,components:componentCollaboration,ownedLegacyStore:options.ownedLegacyStore === true,
          existingOnly:options.resumeOwnedStore === true, generationDescriptorHash:options.generationDescriptorHash,
          maxSessions:options.maximumDurableSessions, requireEmptyGeneration:privateSuccessorBlocked});
        const activate = await durable.prepareRestore();
        await bindTransport();
        if (stopping) throw stoppingError();
        activate();
      } catch (error) {
        const cleanupErrors = [];
        try { durable?.close(); }
        catch (cleanupError) { cleanupErrors.push(cleanupError); }
        durable = null;
        componentCollaboration?.clear();
        sessions.clear();
        coordinator.clear();
        try { await closeTransport({ closePending: true }); }
        catch (cleanupError) { cleanupErrors.push(cleanupError); }
        if (cleanupErrors.length) {
          throw new AggregateError([error, ...cleanupErrors], error.message, { cause: error });
        }
        throw error;
      }
      if (componentCollaboration) componentCollaboration.persistAdmission = (connection,session) => {
        if (!persistDurableResult(connection,session)) throw new Error("The Collider admission checkpoint failed.");
      };
    } else {
      await bindTransport();
    }

    // stop() owns a pending listen until it settles, then closes any late
    // listener. Do not recreate timers or advertise readiness after shutdown.
    if (stopping) throw stoppingError();

    const address = httpServer.address();
    if (!address || typeof address === "string") {
      throw new Error("Unable to resolve the listening address.");
    }

    const sweepMilliseconds = Math.max(25, Math.min(1_000, Math.floor(config.lockLeaseMilliseconds / 4)));
    lockSweepTimer = setInterval(sweepExpiredLocks, sweepMilliseconds);
    lockSweepTimer.unref?.();

    const connectionSweepMilliseconds = Math.max(
      10,
      Math.min(
        1_000,
        Math.floor(config.helloTimeoutMilliseconds / 4),
        Math.floor(config.heartbeatIntervalMilliseconds / 4),
      ),
    );
    connectionSweepTimer = setInterval(sweepConnections, connectionSweepMilliseconds);
    connectionSweepTimer.unref?.();

    transportReady = true;
    logger.info(`TeamForge server ${SERVER_VERSION} listening on ${config.host}:${address.port}.`);
    return {
      host: config.host,
      port: address.port,
      healthPath: config.healthPath,
      wsPath: config.wsPath,
    };
  }

  function stop({ closeReason = "" } = {}) {
    if (stopPromise) return stopPromise;
    flushDeferredGroup();
    stopping = true;
    privatePauses.clear();
    stopPromise = stopListening(closeReason);
    return stopPromise;
  }

  // What an Editor reads when the Host ends, instead of a lost connection.
  async function sayGoodbye(closeReason) {
    const open = Array.from(clients).filter((client) => client.readyState === WebSocket.OPEN);
    if (!closeReason || open.length === 0) return;
    let timer;
    const closed = Promise.all(open.map((client) => new Promise((resolve) => client.once("close", resolve))));
    for (const client of open) client.close(1001, closeReason);
    await Promise.race([closed, new Promise((resolve) => { timer = setTimeout(resolve, GOODBYE_MILLISECONDS); })]);
    clearTimeout(timer);
  }

  async function stopListening(closeReason) {
    // Startup never waits for stop: it rejects if shutdown has begun. Waiting
    // here therefore cannot cycle, and preserves ownership of a late listener.
    await startPromise?.catch(() => {});
    if (lockSweepTimer) {
      clearInterval(lockSweepTimer);
      lockSweepTimer = null;
    }
    if (connectionSweepTimer) {
      clearInterval(connectionSweepTimer);
      connectionSweepTimer = null;
    }
    await sayGoodbye(closeReason);
    for (const client of clients) {
      client.terminate();
    }
    clients.clear();
    clientsByConnectionId.clear();
    componentCollaboration?.clear();
    durable?.close();
    sessions.clear();
    coordinator.clear();

    await new Promise((resolve) => webSocketServer.close(() => resolve()));
    await closeTransport();
  }

  async function closeTransport({ closePending = false } = {}) {
    transportReady = false;
    if (httpServer.listening) {
      const closed = new Promise((resolve, reject) => {
        httpServer.close((error) => (error ? reject(error) : resolve()));
      });
      if (closePending) httpServer.closeAllConnections();
      await closed;
    }
  }

  return {
    config,
    httpServer,
    webSocketServer,
    start,
    stop,
    preparePrivateOfflinePause,
    cancelPrivateOfflinePause,
    stopPrivateOfflinePause,
    get connectionCount() {
      return clients.size;
    },
    get presenceSessionCount() {
      return aggregateSessionCount(sessions, projectSessions);
    },
    get presenceMemberCount() {
      return countMembers(sessions);
    },
    get activeLockCount() {
      return countSessionMapEntries(sessions, "locks");
    },
    get projectRegistryCount() {
      return projects.size;
    },
    get projectPeerCount() {
      return coordinator.countMembers(true);
    },
  };
}

// How long a realtime batch may wait to share a slow checkpoint write (#1143).
// slowCommitMs: a write shorter than this never makes a batch wait.
// idleRatio: after a write, the share of its time left for other work.
// minWindowMs: the shortest wait after a write (tests use it).
// maxDelayMs: the longest a batch's replies may wait.
function durableCoalescingPolicy(value = {}) {
  const pick = (name, fallback) => Number.isFinite(value?.[name]) && value[name] >= 0 ? value[name] : fallback;
  return Object.freeze({
    slowCommitMs: pick("slowCommitMs", 25),
    idleRatio: Math.min(pick("idleRatio", 1 / 3), 1),
    minWindowMs: pick("minWindowMs", 0),
    maxDelayMs: Math.min(pick("maxDelayMs", 250), 1_000),
  });
}
