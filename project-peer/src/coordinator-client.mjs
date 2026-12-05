import { EventEmitter } from "node:events";
import { randomUUID } from "node:crypto";
import { WebSocket } from "ws";
import { REALTIME_PROTOCOL_VERSION, SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { fail, TeamForgePeerError } from "./errors.mjs";
import { LEGACY_CONNECTION_DEFAULTS } from "./policy-profile.mjs";
import { websocketUrl } from "./url-policy.mjs";

const MAXIMUM_COORDINATOR_MESSAGE_BYTES = 1_048_576;

// Coordinator errors arrive over the network and may later be shown in
// reconnect diagnostics. Do not propagate unbounded or control-filled text.
function boundedCoordinatorText(value, maximum) {
  return typeof value === "string" && value.length <= maximum &&
    // Reject lone UTF-16 surrogates and bidi format controls without banning
    // valid emoji pairs/ZWJ sequences used in readable error text.
    !/[\p{Cc}\p{Zl}\p{Zp}\uD800-\uDFFF\u061C\u200E\u200F\u202A-\u202E\u2066-\u2069]/u.test(value);
}

function descriptorCoordinatorFields(descriptor) {
  return {
    projectUuid: descriptor.projectUuid,
    baselineRevision: descriptor.baselineRevision,
    manifestHash: descriptor.manifestHash,
    descriptorHash: descriptor.descriptorHash,
    unityVersion: descriptor.unityVersion,
    teamForgePackageVersion: descriptor.teamForgePackageVersion,
    realtimeProtocolVersion: descriptor.realtimeProtocolVersion,
    transferProtocolVersion: descriptor.transferProtocolVersion,
    manifestSchemaVersion: descriptor.manifestSchemaVersion,
    ownerKeyId: descriptor.ownerKeyId,
    ownerPublicKey: descriptor.ownerPublicKey,
    publisherKeyId: descriptor.publisherKeyId,
    publisherPublicKey: descriptor.publisherPublicKey,
    publisherAuthorization: descriptor.publisherAuthorization,
    baselineSignature: descriptor.baselineSignature,
  };
}

export class CoordinatorClient extends EventEmitter {
  constructor({
    serverAddress,
    realtimePath = LEGACY_CONNECTION_DEFAULTS.realtimePath,
    authenticationToken = "",
    userId,
    userName,
    userColor = "#64B5F6",
    projectId,
    sessionId,
    timeoutMilliseconds = LEGACY_CONNECTION_DEFAULTS.coordinatorTimeoutMilliseconds,
  }) {
    super();
    for (const [name, value, maximum] of [
      ["userId", userId, 128], ["userName", userName, 64], ["projectId", projectId, 128],
      ["sessionId", sessionId, 128],
    ]) {
      if (typeof value !== "string" || value.trim().length === 0 || value.length > maximum ||
          /[\u0000-\u001f\u007f]/u.test(value)) {
        fail("invalid_coordinator_identity", `${name} is invalid.`);
      }
    }
    if (!/^#[0-9a-fA-F]{6}$/u.test(userColor) || !Number.isInteger(timeoutMilliseconds) ||
        timeoutMilliseconds < 100 || timeoutMilliseconds > 300_000) {
      fail("invalid_coordinator_configuration", "Coordinator color or timeout is invalid.");
    }
    this.url = websocketUrl(serverAddress, realtimePath);
    this.authenticationToken = authenticationToken;
    this.userId = userId.trim();
    this.userName = userName.trim();
    this.userColor = userColor.toUpperCase();
    this.projectId = projectId.trim();
    this.sessionId = sessionId.trim();
    this.timeoutMilliseconds = timeoutMilliseconds;
    this.socket = null;
    this.connectionId = "";
    this.projectTransferEnabled = false;
    this.snapshot = null;
    this.pendingConnect = null;
    this.pendingRequests = new Map();
  }

  async connect() {
    if (this.pendingConnect) {
      return this.pendingConnect.promise;
    }
    if (this.socket?.readyState === WebSocket.OPEN && this.projectTransferEnabled && this.snapshot) {
      return this.snapshot;
    }
    const headers = this.authenticationToken
      ? { authorization: `Bearer ${this.authenticationToken}` }
      : undefined;
    const socket = new WebSocket(this.url, { headers, perMessageDeflate: false, maxPayload: MAXIMUM_COORDINATOR_MESSAGE_BYTES });
    this.socket = socket;
    this.connectionId = "";
    this.projectTransferEnabled = false;
    this.snapshot = null;
    const helloRequestId = randomUUID();
    const attempt = { helloRequestId, stage: "websocket_open" };
    let timer;
    const connected = new Promise((resolve, reject) => {
      Object.assign(attempt, { resolve, reject });
      this.pendingConnect = attempt;
      timer = setTimeout(() => {
        const stage = attempt.stage;
        const message = stage === "websocket_open"
          ? "Coordinator WebSocket did not open before the deadline."
          : stage === "hello_ack"
            ? "Coordinator did not acknowledge the hello request before the deadline."
            : "Coordinator did not provide a Project registry snapshot before the deadline.";
        reject(new TeamForgePeerError("coordinator_timeout", message, { stage }));
      }, this.timeoutMilliseconds);
      socket.once("open", () => {
        if (this.socket !== socket) return;
        attempt.stage = "hello_ack";
        this.#send({
          type: "hello",
          protocolVersion: REALTIME_PROTOCOL_VERSION,
          requestId: helloRequestId,
          userName: this.userName,
          projectId: this.projectId,
          sessionId: this.sessionId,
          supportsPresence: false,
          supportsTransformSync: false,
          supportsProjectTransfer: true,
          userId: this.userId,
          userColor: this.userColor,
        });
      });
      socket.on("message", (data, isBinary) => this.#receive(socket, data, isBinary));
      socket.once("unexpected-response", (_request, response) => {
        if (this.socket !== socket) return;
        const status = Number(response?.statusCode) || 0;
        reject(new TeamForgePeerError(
          status === 401 || status === 403 ? "access_code_incorrect" : "coordinator_error",
          status === 401 || status === 403
            ? "Coordinator rejected the supplied access code."
            : `Coordinator rejected the WebSocket upgrade with HTTP ${status || "unknown"}.`,
          { httpStatus: status },
        ));
        // Handling unexpected-response replaces ws's default handshake cleanup.
        // Reject first so termination cannot replace the status-specific error.
        socket.terminate();
      });
      socket.on("error", (error) => {
        if (this.socket === socket) reject(new TeamForgePeerError("coordinator_error", error.message));
      });
      socket.once("close", (code, reason) => {
        this.#detachConnection(socket, new TeamForgePeerError(
          "coordinator_closed",
          "Coordinator closed before the request was acknowledged.",
        ), { code, reason: reason.toString("utf8") });
      });
    });
    attempt.promise = connected.catch((error) => {
      this.#detachConnection(socket, error, { code: 1006, reason: "connection_failed" });
      if (socket.readyState !== WebSocket.CLOSED) socket.terminate();
      throw error;
    }).finally(() => {
      clearTimeout(timer);
      if (this.pendingConnect === attempt) this.pendingConnect = null;
    });
    return attempt.promise;
  }

  #detachConnection(socket, error, closeEvent) {
    // A retired transport cannot clear a successor's handshake or requests.
    if (this.socket !== socket) return;
    this.socket = null;
    this.connectionId = "";
    this.projectTransferEnabled = false;
    this.snapshot = null;
    this.pendingConnect?.reject(error);
    this.pendingConnect = null;
    this.#rejectPendingRequests(error);
    this.emit("close", closeEvent);
  }

  #receive(socket, data, isBinary) {
    if (this.socket !== socket) return;
    if (isBinary) {
      socket.close(1002, "binary_not_supported");
      return;
    }
    let message;
    try {
      message = JSON.parse(data.toString("utf8"));
    } catch {
      this.socket?.close(1002, "invalid_json");
      return;
    }
    if (!message || message.protocolVersion !== REALTIME_PROTOCOL_VERSION || typeof message.type !== "string") {
      this.socket?.close(1002, "invalid_envelope");
      return;
    }
    if (message.type === "hello_ack") {
      if (message.requestId !== this.pendingConnect?.helloRequestId ||
          typeof message.connectionId !== "string" || !message.projectTransferEnabled) {
        this.pendingConnect?.reject(
          new TeamForgePeerError("project_transfer_not_negotiated", "Server did not negotiate Project Transfer."),
        );
        this.socket?.close(1002, "project_transfer_not_negotiated");
        return;
      }
      this.connectionId = message.connectionId;
      this.projectTransferEnabled = true;
      this.pendingConnect.stage = "project_registry_snapshot";
      this.emit("hello", message);
      return;
    }
    if (message.type === "project_registry_snapshot") {
      if (!this.projectTransferEnabled || message.projectId !== this.projectId || !Array.isArray(message.peers)) {
        this.socket?.close(1002, "invalid_project_snapshot");
        return;
      }
      if (message.projectUuid && !UUID_PATTERN.test(message.projectUuid)) {
        this.socket?.close(1002, "invalid_project_uuid");
        return;
      }
      this.snapshot = message;
      this.pendingConnect?.resolve(message);
      this.emit("snapshot", message);
      return;
    }
    if ([
      "project_peer_joined", "project_peer_updated", "project_peer_left",
      "project_baseline_changed", "project_sync_required",
    ].includes(message.type)) {
      if (message.type === "project_baseline_changed") {
        this.snapshot = this.snapshot ? { ...this.snapshot, projectUuid: message.baseline?.projectUuid, baseline: message.baseline } : this.snapshot;
        this.#resolveRequest(message.requestId, message, "publish");
      } else if (message.type !== "project_sync_required") {
        this.#updatePeerSnapshot(message);
        if (message.type !== "project_peer_left") this.#resolveRequest(message.requestId, message, "announce");
      }
      this.emit(message.type, message);
      return;
    }
    if (message.type === "project_baseline_transition_preview") {
      // A preview is never a baseline_changed acknowledgement and must not
      // mutate the approved Project snapshot or mark any Peer as activated.
      this.#resolveRequest(message.requestId, message, "transitionPreview");
      return;
    }
    if (message.type === "error") {
      const code = typeof message.code === "string" &&
        /^[A-Za-z][A-Za-z0-9_]{0,63}$/u.test(message.code)
        ? message.code : "coordinator_protocol_error";
      const diagnostic = boundedCoordinatorText(message.message, 512) && message.message.length > 0
        ? message.message : "Coordinator returned an error.";
      const requestId = boundedCoordinatorText(message.requestId, 128) ? message.requestId : "";
      const error = new TeamForgePeerError(code, diagnostic, { requestId });
      this.emit("protocolError", error);
      this.#rejectRequest(requestId, error);
      if (this.pendingConnect) {
        this.pendingConnect.reject(error);
      }
    }
  }

  #updatePeerSnapshot({ type, peer }) {
    const current = this.snapshot;
    if (!current || !peer || !UUID_PATTERN.test(current.projectUuid) ||
        peer.projectUuid !== current.projectUuid || !boundedCoordinatorText(peer.connectionId, 128) || !peer.connectionId) return;
    const peers = current.peers.filter((entry) =>
      typeof entry?.connectionId === "string" && entry.connectionId !== peer.connectionId);
    if (type !== "project_peer_left") {
      if (peer.descriptorVerified !== true || !SHA256_PATTERN.test(peer.descriptorHash) ||
          !SHA256_PATTERN.test(peer.manifestHash) || !Number.isSafeInteger(peer.baselineRevision) ||
          peer.baselineRevision < 1 || ![0, 1, 2, 3, 99].includes(peer.seedRank)) return;
      peers.push(peer);
      peers.sort((left, right) => left.seedRank - right.seedRank ||
        left.observedLatencyMilliseconds - right.observedLatencyMilliseconds ||
        left.connectionId.localeCompare(right.connectionId));
    } else if (peers.length === current.peers.length) {
      return;
    }
    const next = { ...current, peers };
    // Updates share the same byte budget as an initial registry snapshot.
    if (Buffer.byteLength(JSON.stringify(next)) > MAXIMUM_COORDINATOR_MESSAGE_BYTES) {
      this.socket?.close(1009, "project_snapshot_too_large");
      return;
    }
    this.snapshot = next;
  }

  #send(message) {
    if (!this.socket || this.socket.readyState !== WebSocket.OPEN) {
      fail("coordinator_not_connected", "Coordinator WebSocket is not connected.");
    }
    this.socket.send(JSON.stringify(message));
  }

  #resolveRequest(requestId, value, expectedKind) {
    const pending = this.pendingRequests.get(requestId);
    if (!pending || pending.kind !== expectedKind) {
      return;
    }
    this.pendingRequests.delete(requestId);
    clearTimeout(pending.timer);
    pending.resolve(value);
  }

  #rejectRequest(requestId, error) {
    const pending = this.pendingRequests.get(requestId);
    if (!pending) {
      return;
    }
    this.pendingRequests.delete(requestId);
    clearTimeout(pending.timer);
    pending.reject(error);
  }

  #rejectPendingRequests(error) {
    for (const requestId of this.pendingRequests.keys()) {
      this.#rejectRequest(requestId, error);
    }
  }

  announce({
    descriptor,
    completeBaseline,
    availableChunkCount,
    totalChunkCount,
    endpoint,
    transferToken,
    ownerProofSignature = "",
  }) {
    const requestId = randomUUID();
    const acknowledgement = new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#rejectRequest(requestId, new TeamForgePeerError(
          "coordinator_timeout",
          "Coordinator did not acknowledge the Project Peer announcement.",
          { requestId },
        ));
      }, this.timeoutMilliseconds);
      this.pendingRequests.set(requestId, { resolve, reject, timer, kind: "announce" });
    });
    try {
      this.#send({
      type: "project_peer_announce",
      protocolVersion: REALTIME_PROTOCOL_VERSION,
      requestId,
      userId: this.userId,
      ...descriptorCoordinatorFields(descriptor),
      completeBaseline,
      availableChunkCount,
      totalChunkCount,
      endpoint,
      transferToken,
      ownerProofSignature,
      });
    } catch (error) {
      this.#rejectRequest(requestId, error);
    }
    return acknowledgement.then((message) => {
      const peer = message?.peer;
      if (!peer || peer.projectUuid !== descriptor.projectUuid ||
          peer.baselineRevision !== descriptor.baselineRevision ||
          peer.manifestHash !== descriptor.manifestHash || peer.endpoint !== endpoint ||
          peer.transferToken !== transferToken || peer.completeBaseline !== completeBaseline ||
          peer.availableChunkCount !== availableChunkCount || peer.totalChunkCount !== totalChunkCount) {
        throw new TeamForgePeerError(
          "invalid_announce_acknowledgement",
          "Coordinator acknowledged a different Project Peer advertisement.",
          { requestId },
        );
      }
      return message;
    });
  }

  publishBaseline(descriptor) {
    const requestId = randomUUID();
    const acknowledgement = new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#rejectRequest(requestId, new TeamForgePeerError(
          "coordinator_timeout",
          "Coordinator did not acknowledge the Baseline publication.",
          { requestId },
        ));
      }, this.timeoutMilliseconds);
      this.pendingRequests.set(requestId, { resolve, reject, timer, kind: "publish" });
    });
    try {
      this.#send({
      type: "project_baseline_publish",
      protocolVersion: REALTIME_PROTOCOL_VERSION,
      requestId,
      userId: this.userId,
      ...descriptorCoordinatorFields(descriptor),
      });
    } catch (error) {
      this.#rejectRequest(requestId, error);
    }
    return acknowledgement.then((message) => {
      const baseline = message?.baseline;
      if (!baseline || baseline.projectUuid !== descriptor.projectUuid ||
          baseline.baselineRevision !== descriptor.baselineRevision ||
          baseline.manifestHash !== descriptor.manifestHash ||
          baseline.descriptorHash !== descriptor.descriptorHash) {
        throw new TeamForgePeerError(
          "invalid_publish_acknowledgement",
          "Coordinator acknowledged a different Baseline descriptor.",
          { requestId },
        );
      }
      return message;
    });
  }

  previewBaselineTransition(descriptor) {
    const requestId = randomUUID();
    const response = new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#rejectRequest(requestId, new TeamForgePeerError("coordinator_timeout",
          "Coordinator did not answer the read-only signed Project transition preview.", {requestId}));
      }, this.timeoutMilliseconds);
      this.pendingRequests.set(requestId, {resolve, reject, timer, kind:"transitionPreview"});
    });
    try {
      this.#send({
        type: "project_baseline_transition_preview", protocolVersion:REALTIME_PROTOCOL_VERSION,
        requestId, userId:this.userId, ...descriptorCoordinatorFields(descriptor),
      });
    } catch (error) { this.#rejectRequest(requestId, error); }
    return response.then(value => {
      const expectedFields = ["currentBaselineRevision", "candidateBaselineRevision",
        "blockerCount", "retainedSceneCount", "retainedComponentSessions",
        "retainedRealtimeSessions", "retainedDurableCheckpoints",
        "sceneSourceChangeCount", "priorMetadataChangeCount", "runtimeSourceChangeCount",
        "existingPrefabChangeCount", "priorAssetChangeCount", "identicalMetaCount",
        "duplicateGuidCount", "invalidGuidCount", "auditedMetadataFiles",
        "candidateVerifiedFileCount", "candidateVerifiedByteCount", "candidateVerifiedChunkCount"];
      if (value.type !== "project_baseline_transition_preview" ||
          value.candidateBaselineRevision !== descriptor.baselineRevision ||
          !Number.isSafeInteger(value.currentBaselineRevision) ||
          value.currentBaselineRevision !== descriptor.baselineRevision - 1 ||
          !["no_saved_changes", "source_inputs_unchanged", "source_reconciliation_required"].includes(value.status) ||
          expectedFields.some(field => !Number.isSafeInteger(value[field]) || value[field] < 0) ||
          value.commitPermitted !== false || value.durableCheckpointRequired !== true ||
          value.peerRefreshRequired !== true ||
          !["verified", "resource_limit"].includes(value.candidateContentAuditStatus) ||
          value.candidateStoredChunksVerified !== (value.candidateContentAuditStatus === "verified") ||
          (value.candidateContentAuditStatus === "resource_limit" &&
            (value.candidateVerifiedFileCount !== 0 || value.candidateVerifiedByteCount !== 0 ||
             value.candidateVerifiedChunkCount !== 0)) ||
          (value.candidateContentAuditStatus === "verified" &&
            (value.candidateVerifiedFileCount === 0 || value.candidateVerifiedChunkCount === 0)) ||
          !["verified", "resource_limit"].includes(value.candidateMetadataAuditStatus) ||
          (value.candidateMetadataAuditStatus === "resource_limit" &&
            (value.auditedMetadataFiles !== 0 || value.duplicateGuidCount !== 0 || value.invalidGuidCount !== 0)) ||
          value.blockerCount < value.sceneSourceChangeCount ||
          value.blockerCount < value.priorAssetChangeCount ||
          value.blockerCount < value.identicalMetaCount ||
          value.blockerCount < value.duplicateGuidCount ||
          value.blockerCount < value.invalidGuidCount ||
          value.retainedComponentSessions > value.retainedRealtimeSessions ||
          value.retainedDurableCheckpoints > value.retainedRealtimeSessions ||
          (value.status === "source_inputs_unchanged" &&
            (value.blockerCount !== 0 || value.retainedSceneCount === 0)) ||
          (value.status === "no_saved_changes" && value.blockerCount !== 0) ||
          (value.status === "source_reconciliation_required" && value.blockerCount === 0 &&
            value.retainedSceneCount > 0)) {
        throw new TeamForgePeerError("invalid_transition_preview",
          "Coordinator returned an inconsistent read-only Project transition result.", {requestId});
      }
      return Object.freeze(value);
    });
  }

  close() {
    const socket = this.socket;
    if (!socket) return;
    this.#detachConnection(socket, new TeamForgePeerError(
      "coordinator_closed",
      "Coordinator client was closed before the request completed.",
    ), { code: 1000, reason: "client_close" });
    if (socket.readyState === WebSocket.CONNECTING) {
      socket.terminate();
    } else if (socket.readyState !== WebSocket.CLOSED) {
      socket.close(1000, "client_close");
    }
  }
}

export { descriptorCoordinatorFields, websocketUrl };
