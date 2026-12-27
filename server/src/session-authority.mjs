import { assetEditLists, commitAssetEdit, listsOf, restoreAssetEdits, validateAssetEdit } from "./asset-edits.mjs";
import { assetMediaOutcome, isCodePath, restoreAssetMedia, validateAssetMedia } from "./asset-media.mjs";
import { commitAssetDeletes, forgetAssetDelete, restoreAssetDeletes, validateAssetDeletes } from "./asset-deletes.mjs";
import { commitAssetPackages, restoreAssetPackages, validateAssetPackages } from "./asset-packages.mjs";
import { commitAssetMoves, hasMovedCode, restoreAssetMoves, validateAssetMoves } from "./asset-moves.mjs";
import { commitAssetFile, restoreAssetFiles, validateAssetFile } from "./asset-files.mjs";
import { carriesRectLayout, rectLayoutFieldOf, validateOptionalRectLayout } from "./rect-transform-layout.mjs";
import { ANY_ROW_VALUES, anyRowCapabilitiesOf } from "./component-values.mjs";
import { CAMERA } from "./camera-settings.mjs";
import { LIGHT } from "./light-settings.mjs";
import { carriesPrefabPlacement, prefabParts } from "./prefab-placement.mjs";
import { withSiblingShifts } from "./sibling-shifts.mjs";
import {
  PROTOCOL_VERSION,
  errorMessage,
  validateQuaternion,
  validateText,
  validateTextOrEmpty,
  validateVector3,
} from "./protocol.mjs";
import {
  noteHierarchyStructureChange,
  isPrefabStructureRow,
  hierarchyOperationFingerprint,
  hierarchyRecordForTransform,
  setHierarchyRecordTransform,
  snapshotAdmissionByteLength,
  hierarchySnapshotAdmissionByteLength,
  hierarchySnapshotMessage,
  SNAPSHOT_REQUEST_ID_HEADROOM_BYTES,
  differOnlyInPlace,
  durableHierarchySnapshot,
  objectKeyForHierarchy,
  prepareHierarchyOperation,
  prepareHierarchySeed,
  restoreHierarchyCheckpoint,
  validateHierarchyOperation,
  validateHierarchySeed,
  isPrimitiveTemplate,
  isStockSurface,
  carriesHierarchyActiveState,
  carriesHierarchyObjectSettings,
  hasNonDefaultObjectSettings,
} from "./hierarchy-model.mjs";
import {
  hierarchyBudgetRefusal,
  hierarchySnapshotBudget,
  transformBudgetRefusal,
  transformSnapshotBudget,
} from "./policy-profile.mjs";
import { frozenProjection } from "./frozen-projection.mjs";
import {
  commitComponentPropertyTransaction,
  readComponentPropertyTransaction,
  retireComponentPropertyTransaction,
  seedComponentPropertyTransaction,
} from "./component-property-transaction.mjs";
import { inspectComponentRecoveryPreview } from "./component-property-recovery-preview.mjs";

export const AUTHORITY_EFFECTS = Object.freeze({
  SEND: "send",
  BROADCAST: "broadcast",
  CLOSE: "close",
  CONNECTION_SUPERSEDED: "connection_superseded",
  SEND_BOUNDED: "send_bounded",
});

export function makeSessionKey(projectId, sessionId) {
  return JSON.stringify([projectId, sessionId]);
}

export function createSessionState() {
  return {
    members: new Map(),
    locks: new Map(),
    transforms: new Map(),
    hierarchyObjects: new Map(),
    hierarchyTombstones: new Map(),
    hierarchySceneIds: new Set(),
    // The revision that last changed which objects exist or their order.
    hierarchyStructureRevision: 0,
    // The same for the children of one parent, by its key. A parent that is
    // not listed had its children changed at hierarchyChildrenKnownSince or before.
    hierarchyChildrenRevisions: new Map(),
    hierarchyChildrenKnownSince: 0,
    operations: new Map(),
    // Project assets have no place in a Scene, so no revision either.
    assetEdits: new Map(),
    assetEditBytes: 0,
    assetFiles: new Map(),
    assetFileBytes: 0,
    // By GUID. Their contents are in mediaStore, which the server opens.
    assetMedia: new Map(),
    assetMediaStateBytes: 0,
    mediaStore: null,
    // By GUID: where one is that was moved.
    assetMoves: new Map(),
    assetMoveBytes: 0,
    // By GUID: what someone deleted and others may still have.
    assetDeletes: new Map(),
    assetDeleteBytes: 0,
    // By name: the Unity packages that someone installed, changed or removed.
    assetPackages: new Map(),
    revision: 0,
  };
}

// Unchanged rows come back as the frozen copies handed out last time, so the
// durable store reuses their canonical text (#1143).
const durableTransformRows = new WeakMap();

export function captureRealtimeCheckpoint(session) {
  return {
    // A v1 Coordinator silently ignores new row fields. Once a marked child
    // has been committed, retain v2 (scale), v3 (activeSelf) or v4 (any change) after deletion so historical receipts
    // cannot be replayed by a downgraded Coordinator. Legacy sessions stay v1.
    version: session.prefabOverridesUsed === true ? 4 : session.prefabChildActiveUsed === true ? 3 : session.prefabChildScaleUsed === true ? 2 : 1,
    revision: session.revision,
    hierarchy: durableHierarchySnapshot(session),
    transforms: Array.from(session.transforms.values(), row => frozenProjection(durableTransformRows, row, {...row,
      requestId: "",
      localPosition: copyVector3(row.localPosition),
      localRotation: copyQuaternion(row.localRotation),
      localScale: copyVector3(row.localScale),
      ...rectLayoutFieldOf(row),
    })),
    ...(session.assetEdits.size ? { assetEdits: [...session.assetEdits.values()] } : {}),
    ...(session.assetFiles.size ? { assetFiles: [...session.assetFiles.values()] } : {}),
    ...(session.assetMedia.size ? { assetMedia: [...session.assetMedia.values()] } : {}),
    ...(session.assetMoves.size ? { assetMoves: [...session.assetMoves.values()] } : {}),
    ...(session.assetDeletes.size ? { assetDeletes: [...session.assetDeletes.values()] } : {}),
    ...(session.assetPackages.size ? { assetPackages: [...session.assetPackages.values()] } : {}),
  };
}

export function restoreRealtimeCheckpoint(checkpoint, config) {
  if (!checkpoint || (![1, 2, 3, 4].includes(checkpoint.version)) || !Number.isSafeInteger(checkpoint.revision) || checkpoint.revision < 0 ||
      !Array.isArray(checkpoint.transforms) || checkpoint.transforms.length > config.maxRetainedTransforms)
    throw new Error("The stored realtime Session does not match the supported checkpoint format or limits.");

  const revision = checkpoint.revision;
  const hierarchy = restoreHierarchyCheckpoint(checkpoint.hierarchy, revision, config);
  if (checkpoint.version === 1 && [...hierarchy.hierarchyObjects.values()].some(row => row.prefabChildScale === true))
    throw new Error("The stored realtime Session does not match the supported checkpoint format.");
  if (checkpoint.version < 3 && [...hierarchy.hierarchyObjects.values()].some(row => row.prefabChildActive === true))
    throw new Error("The stored realtime Session does not match the supported checkpoint format.");
  if (checkpoint.version < 4 && [...hierarchy.hierarchyObjects.values()].some(row => row.prefabRemoved !== undefined))
    throw new Error("The stored realtime Session does not match the supported checkpoint format.");
  // Each later version requires the earlier capabilities too; retain every fence even after deletion.
  const session = {...createSessionState(), ...hierarchy, revision, hierarchyStructureRevision: revision,
    hierarchyChildrenKnownSince: revision,
    ...(checkpoint.version >= 2 ? {prefabChildScaleUsed:true} : {}),
    ...(checkpoint.version >= 3 ? {prefabChildActiveUsed:true} : {}),
    ...(checkpoint.version === 4 ? {prefabOverridesUsed:true} : {})};
  restoreAssetEdits(session, checkpoint.assetEdits);
  restoreAssetFiles(session, checkpoint.assetFiles);
  restoreAssetMedia(session, checkpoint.assetMedia);
  restoreAssetMoves(session, checkpoint.assetMoves);
  restoreAssetDeletes(session, checkpoint.assetDeletes);
  restoreAssetPackages(session, checkpoint.assetPackages);
  for (const row of checkpoint.transforms) {
    if (!row || row.type !== "transform_applied" || row.protocolVersion !== PROTOCOL_VERSION ||
        validateTransformUpdate({...row, requestId: "restored"}) || row.sceneId !== row.sceneId.trim() ||
        row.objectId !== row.objectId.trim() || !Number.isSafeInteger(row.serverRevision) ||
        row.serverRevision <= row.baseRevision || row.serverRevision > revision ||
        !Number.isSafeInteger(row.serverTimestampUnixMs) || row.serverTimestampUnixMs < 0)
      throw new Error("The stored realtime Session contains an invalid Transform.");
    const key = makeObjectKey(row.sceneId, row.objectId);
    if (session.transforms.has(key) || session.hierarchyTombstones.has(key))
      throw new Error("The stored Transform conflicts with the current Hierarchy identity.");
    session.transforms.set(key, hierarchyRecordForTransform(row, row.operationId, row.userId,
      row.baseRevision, row.serverRevision, row.serverTimestampUnixMs));
  }
  if (snapshotByteLength(session, Number.MAX_SAFE_INTEGER) > transformSnapshotBudget(config))
    throw new Error("The stored Transform snapshot exceeds its recovery response budget.");
  return session;
}

function makeObjectKey(sceneId, objectId) {
  return JSON.stringify([sceneId, objectId]);
}

function copyVector3(value) {
  return { x: value.x, y: value.y, z: value.z };
}

function copyQuaternion(value) {
  return { x: value.x, y: value.y, z: value.z, w: value.w };
}

function normalizedQuaternion(value) {
  const magnitude = Math.hypot(value.x, value.y, value.z, value.w);
  return {
    x: value.x / magnitude,
    y: value.y / magnitude,
    z: value.z / magnitude,
    w: value.w / magnitude,
  };
}

function transformFingerprint(message, sceneId, objectId, operationId, userId) {
  return JSON.stringify({
    messageType: "transform_update",
    operationId,
    userId,
    sceneId,
    objectId,
    baseRevision: message.baseRevision,
    ...(Object.hasOwn(message,"expectedTransformRevision") ? {expectedTransformRevision:message.expectedTransformRevision} : {}),
    localPosition: copyVector3(message.localPosition),
    localRotation: copyQuaternion(message.localRotation),
    localScale: copyVector3(message.localScale),
    ...rectLayoutFieldOf(message),
  });
}

function initialPresence(connection, timestamp) {
  return {
    userId: connection.userId,
    connectionId: connection.connectionId,
    displayName: connection.userName,
    color: connection.userColor,
    sceneId: "",
    sceneName: "",
    selectedObjectId: "",
    selectedObjectName: "",
    hasSceneView: false,
    cameraPosition: { x: 0, y: 0, z: 0 },
    cameraRotation: { x: 0, y: 0, z: 0, w: 1 },
    cameraPivot: { x: 0, y: 0, z: 0 },
    cameraSize: 10,
    cameraOrthographic: false,
    activity: "Connected",
    lastHeartbeatUnixMs: timestamp,
  };
}

function validatePresenceUpdate(message) {
  return (
    validateText(message.requestId, "requestId", 128) ??
    validateText(message.userId, "userId", 128) ??
    validateTextOrEmpty(message.sceneId, "sceneId", 128) ??
    validateTextOrEmpty(message.sceneName, "sceneName", 128) ??
    validateTextOrEmpty(message.selectedObjectId, "selectedObjectId", 512) ??
    validateTextOrEmpty(message.selectedObjectName, "selectedObjectName", 128) ??
    (typeof message.hasSceneView === "boolean" ? null : "hasSceneView must be a boolean.") ??
    validateVector3(message.cameraPosition, "cameraPosition") ??
    validateQuaternion(message.cameraRotation, "cameraRotation") ??
    validateVector3(message.cameraPivot, "cameraPivot") ??
    (Number.isFinite(message.cameraSize) && message.cameraSize >= 0.001 && message.cameraSize <= 1_000_000_000
      ? null
      : "cameraSize must be a finite number between 0.001 and 1000000000.") ??
    (typeof message.cameraOrthographic === "boolean" ? null : "cameraOrthographic must be a boolean.") ??
    validateTextOrEmpty(message.activity, "activity", 64)
  );
}

function presenceFromUpdate(connection, message, timestamp) {
  return {
    userId: connection.userId,
    connectionId: connection.connectionId,
    displayName: connection.userName,
    color: connection.userColor,
    sceneId: message.sceneId.trim(),
    sceneName: message.sceneName.trim(),
    selectedObjectId: message.selectedObjectId.trim(),
    selectedObjectName: message.selectedObjectName.trim(),
    hasSceneView: message.hasSceneView,
    cameraPosition: copyVector3(message.cameraPosition),
    cameraRotation: copyQuaternion(message.cameraRotation),
    cameraPivot: copyVector3(message.cameraPivot),
    cameraSize: message.cameraSize,
    cameraOrthographic: message.cameraOrthographic,
    activity: message.activity.trim(),
    lastHeartbeatUnixMs: timestamp,
  };
}

function validateLockTarget(message) {
  return (
    validateText(message.requestId, "requestId", 128) ??
    validateText(message.userId, "userId", 128) ??
    validateText(message.sceneId, "sceneId", 128) ??
    validateText(message.objectId, "objectId", 512)
  );
}

function validateTransformUpdate(message) {
  const validationError =
    validateLockTarget(message) ??
    validateText(message.operationId, "operationId", 128) ??
    validateVector3(message.localPosition, "localPosition") ??
    validateQuaternion(message.localRotation, "localRotation") ??
    validateVector3(message.localScale, "localScale") ??
    validateOptionalRectLayout(message);
  if (validationError) {
    return validationError;
  }
  if (!Number.isSafeInteger(message.baseRevision) || message.baseRevision < 0) {
    return "baseRevision must be a non-negative safe integer.";
  }
  if (Object.hasOwn(message,"expectedTransformRevision") &&
      (!Number.isSafeInteger(message.expectedTransformRevision) || message.expectedTransformRevision < 0)) {
    return "expectedTransformRevision must be a non-negative safe integer.";
  }
  const rotationMagnitudeSquared =
    message.localRotation.x * message.localRotation.x +
    message.localRotation.y * message.localRotation.y +
    message.localRotation.z * message.localRotation.z +
    message.localRotation.w * message.localRotation.w;
  if (rotationMagnitudeSquared < 0.000001 || rotationMagnitudeSquared > 4) {
    return "localRotation must be a usable normalized quaternion.";
  }
  return null;
}

function send(connectionId, message) {
  return { type: AUTHORITY_EFFECTS.SEND, connectionId, message };
}

function close(connectionId, code, reason) {
  return { type: AUTHORITY_EFFECTS.CLOSE, connectionId, code, reason };
}

function broadcast(session, channel, message, excludedConnectionId = "") {
  const connectionIds = [];
  for (const member of session.members.values()) {
    if (member.connectionId === excludedConnectionId) {
      continue;
    }
    if (channel === "transform" && !member.supportsTransformSync) {
      continue;
    }
    if (channel === "hierarchy" && !member.supportsHierarchySync) {
      continue;
    }
    if (channel === "assets" && !member.supportsAssetEdits) {
      continue;
    }
    if (channel === "asset files" && !member.supportsAssetFiles) {
      continue;
    }
    if (channel === "asset media" && !member.supportsAssetMedia) {
      continue;
    }
    if (channel === "asset scripts" && !member.supportsAssetScripts) {
      continue;
    }
    if (channel === "asset moves" && !member.supportsAssetMoves) {
      continue;
    }
    if (channel === "script moves" && !(member.supportsAssetMoves && member.supportsAssetScripts)) {
      continue;
    }
    if (channel === "asset deletes" && !member.supportsAssetDeletes) {
      continue;
    }
    if (channel === "asset packages" && !member.supportsAssetPackages) {
      continue;
    }
    connectionIds.push(member.connectionId);
  }
  return {
    type: AUTHORITY_EFFECTS.BROADCAST,
    channel,
    connectionIds,
    message,
  };
}

// Before the session has the new rows. An Editor that cannot count along gets them all.
function broadcastApplied(session, applied) {
  const everyone = broadcast(session, "hierarchy", applied);
  const canShift = [...session.members.values()].filter(member => member.supportsSiblingShifts).map(member => member.connectionId);
  const shifts = canShift.length === 0 ? null : withSiblingShifts(applied,
    row => session.hierarchyObjects.get(objectKeyForHierarchy(row.sceneId, row.objectId)), differOnlyInPlace);
  if (shifts === null) return [everyone];
  const isShifted = new Set(canShift);
  return [
    { ...everyone, connectionIds: everyone.connectionIds.filter(id => isShifted.has(id)), message: shifts },
    { ...everyone, connectionIds: everyone.connectionIds.filter(id => !isShifted.has(id)) },
  ].filter(effect => effect.connectionIds.length > 0);
}

function boundedSend(connectionId, message, maximumBytes, code, detail) {
  return {
    type: AUTHORITY_EFFECTS.SEND_BOUNDED,
    connectionId,
    message,
    maximumBytes,
    error: errorMessage(code, detail, message.requestId ?? ""),
    closeCode: 1009,
    closeReason: code,
  };
}

function lockReleasedMessage(lockState, reason, requestId, timestamp) {
  return {
    type: "lock_released",
    protocolVersion: PROTOCOL_VERSION,
    requestId,
    sceneId: lockState.sceneId,
    objectId: lockState.objectId,
    previousOwnerUserId: lockState.ownerUserId,
    previousOwnerConnectionId: lockState.ownerConnectionId,
    reason,
    serverTimestampUnixMs: timestamp,
  };
}

function transformSnapshotMessage(session, requestId, timestamp,
  transforms = Array.from(session.transforms.values()), locks = Array.from(session.locks.values())) {
  return {
    type: "transform_snapshot",
    protocolVersion: PROTOCOL_VERSION,
    requestId,
    serverRevision: session.revision,
    transforms,
    locks,
    serverTimestampUnixMs: timestamp,
  };
}

// Every Transform update and lock grant checks that late joiners can still
// receive the Transform snapshot. Serializing every retained row each time
// made that check grow with the number of moved objects (#1143). A retained
// row is never edited; each change stores a new row. Measure a row once and
// freeze it, so an edit in place fails loudly instead of leaving a stale length.
const retainedTransformRowBytes = new WeakMap();

function retainedTransformRowByteLength(row) {
  let bytes = retainedTransformRowBytes.get(row);
  if (bytes === undefined) {
    for (const value of Object.values(row)) {
      if (value !== null && typeof value === "object") Object.freeze(value);
    }
    Object.freeze(row);
    bytes = Buffer.byteLength(JSON.stringify(row));
    retainedTransformRowBytes.set(row, bytes);
  }
  return bytes;
}

// Only the authority's immutable grants are measured once. A renewal replaces
// the whole row; a release or a refused grant leaves no total to invalidate.
const grantedLockBytes = new WeakMap();

// Equals snapshotAdmissionByteLength(transformSnapshotMessage(session, ...)):
// each array replaces its own empty "[]" in the envelope, joined by commas.
export function transformSnapshotAdmissionByteLength(session) {
  let rows = 0;
  let rowBytes = 0;
  for (const row of session.transforms.values()) {
    rows += 1;
    rowBytes += retainedTransformRowByteLength(row);
  }
  const transformBytes = rowBytes + Math.max(0, rows - 1);
  let lockBytes = 0;
  for (const lock of session.locks.values()) {
    const bytes = grantedLockBytes.get(lock);
    // Unknown rows retain native array serialization, including the array
    // index passed to a row's toJSON and any changes since the last check.
    if (bytes === undefined)
      return snapshotAdmissionByteLength(transformSnapshotMessage(session, "", 0, [])) + transformBytes;
    lockBytes += bytes;
  }
  const envelopeBytes = snapshotAdmissionByteLength(transformSnapshotMessage(session, "", 0, [], []));
  return envelopeBytes + transformBytes + lockBytes + Math.max(0, session.locks.size - 1);
}

function snapshotByteLength(session, timestamp) {
  return Buffer.byteLength(JSON.stringify(transformSnapshotMessage(session, "", timestamp)));
}

function hierarchyConflictMessage(session, message, reason, detail, authoritativeObject, timestamp) {
  return {
    type: "hierarchy_conflict",
    protocolVersion: PROTOCOL_VERSION,
    requestId: message.requestId ?? "",
    operationId: message.operationId ?? "",
    sceneId: typeof message.sceneId === "string" ? message.sceneId.trim() : "",
    objectId: typeof message.objectId === "string" ? message.objectId.trim() : "",
    reason,
    detail,
    serverRevision: session.revision,
    authoritativeObject: authoritativeObject ? { ...authoritativeObject } : null,
    serverTimestampUnixMs: timestamp,
  };
}

function countLocksForConnection(session, connectionId) {
  let count = 0;
  for (const lockState of session.locks.values()) {
    if (lockState.ownerConnectionId === connectionId) {
      count += 1;
    }
  }
  return count;
}

// `bytes` is the size of a result that can be large: one deletion among 2,000
// siblings renumbers them all, and thousands of those took over 1 GiB (#1143).
const MAX_RECENT_RESULT_BYTES = 64 * 1024 * 1024;
function registerRecentOperation(session, operationId, fingerprint, applied, maximumOperations, bytes = 0) {
  session.operations.set(operationId, { fingerprint, applied, bytes });
  session.recentResultBytes = (session.recentResultBytes ?? 0) + bytes;
  while (session.operations.size > maximumOperations || session.recentResultBytes > MAX_RECENT_RESULT_BYTES) {
    const [oldest, entry] = session.operations.entries().next().value;
    session.operations.delete(oldest);
    session.recentResultBytes -= entry.bytes ?? 0;
  }
}

function activeStateNegotiationError(connection, message) {
  return carriesHierarchyActiveState(message) && !connection.supportsHierarchyActiveState
    ? send(connection.connectionId, errorMessage(
      "hierarchy_active_state_not_negotiated",
      "GameObject active state requires the negotiated Hierarchy active-state capability.",
      message.requestId ?? "",
    ))
    : null;
}

function objectSettingsNegotiationError(connection, message) {
  return carriesHierarchyObjectSettings(message) && !connection.supportsHierarchyObjectSettings
    ? send(connection.connectionId, errorMessage(
      "hierarchy_object_settings_not_negotiated",
      "GameObject Tag, Layer and Static flags require the negotiated Hierarchy object-settings capability.",
      message.requestId ?? "",
    ))
    : null;
}

// What a connection must have negotiated to seed a saved object's Component
// values, or to send an operation that carries them (#1143). A refusal names
// the capability, and a teammate's Editor without it blocks the operation:
// it would build an empty GameObject or keep the old values.
const SEEDED_COMPONENT_VALUES = Object.freeze([
  { value: LIGHT, capability: "supportsLightEdit", code: "light_edit_not_negotiated",
    detail: "Saved Scene Light values require the negotiated Light edit capability." },
  { value: CAMERA, capability: "supportsCamera", code: "camera_not_negotiated",
    detail: "Saved Scene Camera values require the negotiated Camera capability." },
  ...ANY_ROW_VALUES.map(value => ({ value, capability: value.anyRow.capability, code: `${value.anyRow.code}_not_negotiated`,
    detail: `Saved ${value.anyRow.words} require the negotiated ${value.label} capability.` })),
]);
const COMPONENT_VALUE_OPERATIONS = Object.freeze([
  { applies: message => message.kind === LIGHT.kind, capability: "supportsLightEdit",
    code: "light_edit_not_negotiated", detail: "Changing a shared Light requires the negotiated Light edit capability.",
    peerCode: "hierarchy_light_edit_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply Light changes yet. Update TeamForge there first." },
  { applies: message => message.kind === "create_object" && LIGHT.carries(message), capability: "supportsLightCreate",
    code: "light_create_not_negotiated", detail: "Creating a Light requires the negotiated Light create capability.",
    peerCode: "hierarchy_light_create_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot create Lights yet. Update TeamForge there first." },
  { applies: message => message.kind === CAMERA.kind || (message.kind === "create_object" && CAMERA.carries(message)),
    capability: "supportsCamera",
    code: "camera_not_negotiated", detail: "Creating or changing a shared Camera requires the negotiated Camera capability.",
    peerCode: "hierarchy_camera_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply Cameras yet. Update TeamForge there first." },
  ...ANY_ROW_VALUES.map(value => ({ applies: message => message.kind === value.kind, capability: value.anyRow.capability,
    code: `${value.anyRow.code}_not_negotiated`,
    detail: `Changing ${value.anyRow.words} on a shared object requires the negotiated ${value.label} capability.`,
    peerCode: `hierarchy_${value.anyRow.code}_peer_unsupported`,
    peerDetail: `Another Editor in this Session cannot apply changed ${value.anyRow.words} yet. Update TeamForge there first.` })),
]);

function seededComponentValueError(connection, message) {
  if (!Array.isArray(message.objects)) return null;
  const missing = SEEDED_COMPONENT_VALUES.find(rule =>
    connection[rule.capability] !== true && message.objects.some(rule.value.carries));
  return missing ? send(connection.connectionId, errorMessage(missing.code, missing.detail, message.requestId ?? "")) : null;
}

function rectLayoutNegotiationError(connection, message) {
  return carriesRectLayout(message) && connection.supportsRectTransformLayout !== true
    ? send(connection.connectionId, errorMessage(
      "rect_transform_layout_not_negotiated",
      "UI layout (RectTransform anchors, pivot and size) requires the negotiated RectTransform layout capability.",
      message.requestId ?? "",
    ))
    : null;
}

function hasLegacyHierarchyPeer(session, connection, capability = "supportsHierarchyActiveState") {
  for (const member of session.members.values()) {
    if (member.connectionId !== connection.connectionId &&
        member.supportsHierarchySync && !member[capability]) return true;
  }
  return false;
}

function hierarchyTargetCompatibilityError(session, connection, sceneId, objectId) {
  if (session.componentPropertySceneId === sceneId &&
      (!connection.supportsComponentPropertySync ||
       (session.componentStructureSceneId === sceneId && !connection.supportsComponentStructureSync) ||
       !session.componentPropertyConnections?.has(connection.connectionId))) {
    return { code: "component_sync_required",
      message: "Join this Scene with Collider property synchronization before acquiring edit authority." };
  }
  if (!session.hierarchySceneIds.has(sceneId)) {
    return null;
  }
  if (!connection.supportsHierarchySync) {
    return {
      code: "hierarchy_sync_required",
      message: "This Scene has authoritative Phase 4 Hierarchy state; Transform/Lock edits require Hierarchy Sync capability.",
    };
  }
  const key = objectKeyForHierarchy(sceneId, objectId);
  if (session.hierarchyTombstones.has(key)) {
    return {
      code: "hierarchy_object_deleted",
      message: "The Hierarchy target was deleted and cannot be locked or transformed.",
    };
  }
  if (!session.hierarchyObjects.has(key)) {
    return {
      code: "hierarchy_object_missing",
      message: "The Hierarchy target is not part of the authoritative Scene state.",
    };
  }
  return null;
}

export class SessionAuthority {
  constructor(config) {
    this.config = config;
    this.sessions = new Map();
  }

  getOrCreateSession(key) {
    let session = this.sessions.get(key);
    if (!session) {
      session = createSessionState();
      this.sessions.set(key, session);
    }
    return session;
  }

  deleteSessionIfUnused(key, session = this.sessions.get(key)) {
    if (session && session.members.size === 0 && !session.componentPropertySceneId && !session.durableRetained) {
      this.sessions.delete(key);
      return true;
    }
    return false;
  }

  activeSession(connection) {
    const session = this.sessions.get(connection.sessionKey);
    const record = session?.members.get(connection.userId);
    if (!session || !record || record.connectionId !== connection.connectionId) {
      return null;
    }
    return { session, record };
  }

  // WP6 test-only Session adapter. These methods are NOT socket commands:
  // WebSocket dispatch has no route to them and capability negotiation remains
  // deliberately disabled. Local prepared seeds are never accepted from peers.
  // The caller must still establish seed provenance, verified component owner,
  // rollback/resnapshot and compatibility before any future wire integration.
  seedComponentPropertiesForLocalTest(sessionKey, identityBaseline, snapshot, policy, maxOperations) {
    const session = this.sessions.get(sessionKey);
    if (!session) return Object.freeze({
      error: "component_session_missing",
      reason: "No active authoritative Session exists for this local Component seed.",
    });
    return seedComponentPropertyTransaction(session, identityBaseline, snapshot, policy, maxOperations);
  }

  inspectComponentPropertiesForLocalTest(sessionKey) {
    const session = this.sessions.get(sessionKey);
    if (!session) return Object.freeze({
      error: "component_session_missing",
      reason: "No authoritative Session exists for a local Component observation.",
    });
    return readComponentPropertyTransaction(session);
  }

  commitComponentPropertyForLocalTest(connection, intent, operationId, nowUnixMs) {
    const active = this.activeSession(connection);
    if (!active) return Object.freeze({
      error: "component_session_not_registered",
      reason: "Only the active connection may test an authoritative Component transaction.",
    });
    if (!connection.supportsHierarchySync || !active.record.supportsHierarchySync) {
      return Object.freeze({
        error: "component_hierarchy_capability_required",
        reason: "Component transactions require supported authoritative Hierarchy identity.",
      });
    }
    return commitComponentPropertyTransaction(active.session, intent, operationId, connection, nowUnixMs);
  }

  retireComponentPropertiesForLocalTest(sessionKey) {
    const session = this.sessions.get(sessionKey);
    return session ? retireComponentPropertyTransaction(session) : false;
  }

  // Read-only preview authority boundary. The optional socket route calls
  // this ONLY after both server and Hierarchy-capable client explicitly opted
  // in. The active authenticated Session and connection membership are checked
  // again here before any property values can be read. No mutation/seed API
  // is exposed through this route; default and legacy sockets cannot call it.
  inspectComponentRecoveryPreview(connection, request, maximumBytes) {
    const active = connection && typeof connection === "object"
      ? this.activeSession(connection) : null;
    if (!active) return Object.freeze({
      error: "component_recovery_session_not_registered",
      reason: "The active server-owned connection must be registered first.",
    });
    return inspectComponentRecoveryPreview(
      active.session, connection, request, maximumBytes,
    );
  }

  dispatch(command) {
    switch (command.type) {
      case "register_presence":
        return this.#registerPresence(command.connection, command.requestId, command.nowUnixMs);
      case "remove_presence":
        return this.#removePresence(command.connection, command.nowUnixMs, command.broadcast !== false);
      case "presence_update":
        return this.#updatePresence(command.connection, command.message, command.nowUnixMs);
      case "hierarchy_seed":
        return this.#handleHierarchySeed(command.connection, command.message, command.nowUnixMs);
      case "hierarchy_operation":
        return this.#handleHierarchyOperation(command.connection, command.message, command.nowUnixMs);
      case "asset_edit":
        return this.#handleAssetEdit(command.connection, command.message);
      case "asset_file":
        return this.#handleAssetFile(command.connection, command.message);
      case "asset_media":
        return this.#handleAssetMedia(command.connection, command.message);
      case "asset_moves":
        return this.#handleAssetMoves(command.connection, command.message);
      case "asset_deletes":
        return this.#handleAssetDeletes(command.connection, command.message);
      case "asset_packages":
        return this.#handleAssetPackages(command.connection, command.message);
      case "lock_request":
        return this.#handleLockRequest(command.connection, command.message, command.nowUnixMs);
      case "lock_release":
        return this.#handleLockRelease(command.connection, command.message, command.nowUnixMs);
      case "transform_update":
        return this.#handleTransformUpdate(command.connection, command.message, command.nowUnixMs);
      case "expire_locks":
        return this.#expireAllLocks(command.nowUnixMs);
      case "revoke_locks":
        return this.#revokeLocksForConnections(command.connectionIds, command.reason, command.nowUnixMs);
      default:
        throw new TypeError(`Unsupported Session Authority command: ${command.type}`);
    }
  }

  #releaseLock(session, objectKey, reason, requestId, timestamp, shouldBroadcast = true) {
    const lockState = session.locks.get(objectKey);
    if (!lockState) {
      return [];
    }
    session.locks.delete(objectKey);
    const released = lockReleasedMessage(lockState, reason, requestId, timestamp);
    return shouldBroadcast ? [broadcast(session, "transform", released)] : [];
  }

  #releaseLocksForConnection(session, connectionId, reason, timestamp, shouldBroadcast = true) {
    const effects = [];
    for (const [objectKey, lockState] of Array.from(session.locks.entries())) {
      if (lockState.ownerConnectionId === connectionId) {
        effects.push(...this.#releaseLock(session, objectKey, reason, "", timestamp, shouldBroadcast));
      }
    }
    return effects;
  }

  // Server-side revocation of edit authority. The Server only calls this for
  // connections its Coordinator no longer admits (for example after a signed
  // Project Baseline change), so a current Editor is never left waiting for a
  // lease held by an Editor that can no longer commit (#652). Each retired
  // lock is released exactly once and broadcast with the revocation reason.
  #revokeLocksForConnections(connectionIds, reason, timestamp) {
    const effects = [];
    const targets = new Set(
      Array.isArray(connectionIds)
        ? connectionIds.filter((connectionId) => typeof connectionId === "string" && connectionId.length > 0)
        : [],
    );
    if (targets.size === 0) return { effects };
    const label = typeof reason === "string" && reason.length > 0 && reason.length <= 64
      ? reason : "authority_revoked";
    for (const session of this.sessions.values()) {
      for (const [objectKey, lockState] of Array.from(session.locks.entries())) {
        if (targets.has(lockState.ownerConnectionId)) {
          effects.push(...this.#releaseLock(session, objectKey, label, "", timestamp));
        }
      }
    }
    return { effects };
  }

  #expireSessionLocks(session, timestamp) {
    const effects = [];
    // This runs on every drag update. #releaseLock only deletes the current
    // key and builds effects; delivery waits until after dispatch returns.
    for (const [objectKey, lockState] of session.locks) {
      if (lockState.expiresAtUnixMs <= timestamp) {
        effects.push(...this.#releaseLock(session, objectKey, "lease_expired", "", timestamp));
      }
    }
    return effects;
  }

  #expireAllLocks(timestamp) {
    const effects = [];
    for (const session of this.sessions.values()) {
      effects.push(...this.#expireSessionLocks(session, timestamp));
    }
    return { effects };
  }

  #registerPresence(connection, requestId, timestamp) {
    const key = makeSessionKey(connection.projectId, connection.sessionId);
    const session = this.getOrCreateSession(key);
    const effects = [];
    const previous = session.members.get(connection.userId);
    if (previous && previous.connectionId !== connection.connectionId) {
      effects.push(...this.#releaseLocksForConnection(
        session,
        previous.connectionId,
        "session_superseded",
        timestamp,
      ));
      effects.push({
        type: AUTHORITY_EFFECTS.CONNECTION_SUPERSEDED,
        connectionId: previous.connectionId,
        reason: "session_superseded",
      });
    }

    const record = {
      connectionId: connection.connectionId,
      userId: connection.userId,
      supportsTransformSync: connection.supportsTransformSync,
      supportsHierarchySync: connection.supportsHierarchySync,
      supportsComponentPropertySync: connection.supportsComponentPropertySync === true,
      supportsComponentStructureSync: connection.supportsComponentStructureSync === true,
      supportsStockSurfaces: connection.supportsStockSurfaces === true,
      supportsPrimitiveTemplateSync: connection.supportsPrimitiveTemplateSync === true,
      supportsHierarchyActiveState: connection.supportsHierarchyActiveState === true,
      supportsHierarchyObjectSettings: connection.supportsHierarchyObjectSettings === true,
      supportsRectTransformLayout: connection.supportsRectTransformLayout === true,
      supportsRectTransformCreate: connection.supportsRectTransformCreate === true,
      supportsLightCreate: connection.supportsLightCreate === true,
      supportsLightEdit: connection.supportsLightEdit === true,
      supportsCamera: connection.supportsCamera === true,
      ...anyRowCapabilitiesOf(connection),
      supportsPrefabInstanceCreate: connection.supportsPrefabInstanceCreate === true,
      supportsPrefabChildScale: connection.supportsPrefabChildScale === true,
      supportsPrefabChildActive: connection.supportsPrefabChildActive === true,
      supportsPrefabOverrides: connection.supportsPrefabOverrides === true,
      supportsSiblingShifts: connection.supportsSiblingShifts === true,
      supportsAssetEdits: connection.supportsAssetEdits === true,
      supportsAssetFiles: connection.supportsAssetFiles === true,
      supportsAssetMedia: connection.supportsAssetMedia === true,
      supportsAssetScripts: connection.supportsAssetScripts === true,
      supportsAssetMoves: connection.supportsAssetMoves === true,
      supportsAssetDeletes: connection.supportsAssetDeletes === true,
      supportsAssetPackages: connection.supportsAssetPackages === true,
      supportsMessageParts: connection.supportsMessageParts === true,
      presence: initialPresence(connection, timestamp),
    };
    session.members.set(connection.userId, record);

    if (previous && previous.connectionId !== connection.connectionId) {
      effects.push(send(
        previous.connectionId,
        errorMessage("session_superseded", "A newer connection replaced this editor presence."),
      ));
      effects.push(close(previous.connectionId, 4001, "session_superseded"));
      effects.push(broadcast(session, "presence", {
        type: "presence_updated",
        protocolVersion: PROTOCOL_VERSION,
        requestId: "",
        presence: record.presence,
      }, connection.connectionId));
    } else {
      effects.push(broadcast(session, "presence", {
        type: "user_joined",
        protocolVersion: PROTOCOL_VERSION,
        requestId: "",
        presence: record.presence,
      }, connection.connectionId));
    }

    effects.push(send(connection.connectionId, {
      type: "presence_snapshot",
      protocolVersion: PROTOCOL_VERSION,
      requestId,
      members: Array.from(session.members.values(), (member) => member.presence),
      serverTimestampUnixMs: timestamp,
    }));

    // Before any file, so that one made during the Session is made where it is now.
    if (connection.supportsAssetMoves)
      for (const moves of listsOf(Array.from(session.assetMoves.values()).filter(move => connection.supportsAssetScripts || !isCodePath(move.path))))
        effects.push(send(connection.connectionId, { type: "asset_moves_snapshot", protocolVersion: PROTOCOL_VERSION, requestId, moves }));
    if (connection.supportsAssetDeletes)
      for (const deletes of listsOf(session.assetDeletes.values()))
        effects.push(send(connection.connectionId, { type: "asset_deletes_snapshot", protocolVersion: PROTOCOL_VERSION, requestId, deletes }));
    if (connection.supportsAssetPackages)
      for (const packages of listsOf(session.assetPackages.values()))
        effects.push(send(connection.connectionId, { type: "asset_packages_snapshot", protocolVersion: PROTOCOL_VERSION, requestId, packages }));
    // First, so that nobody uses a new Prefab before the new model in it is there.
    if (connection.supportsAssetMedia)
      for (const files of listsOf(Array.from(session.assetMedia.values()).filter(file => connection.supportsAssetScripts || !isCodePath(file.path))))
        effects.push(send(connection.connectionId, { type: "asset_media_snapshot", protocolVersion: PROTOCOL_VERSION, requestId, files }));
    // Before the Hierarchy, whose objects can be instances of a new Prefab.
    if (connection.supportsAssetFiles)
      for (const files of listsOf(session.assetFiles.values()))
        effects.push(send(connection.connectionId, { type: "asset_files_snapshot", protocolVersion: PROTOCOL_VERSION, requestId, files }));
    if (connection.supportsHierarchySync) {
      // This Editor is already a member, so the Session budget is the one it
      // can receive: in parts only when it negotiated them (#1143).
      effects.push(boundedSend(
        connection.connectionId,
        hierarchySnapshotMessage(session, requestId, timestamp),
        hierarchySnapshotBudget(this.config, session),
        "hierarchy_snapshot_too_large",
        connection.supportsMessageParts === true
          ? "The retained Hierarchy snapshot exceeds this server's effective message budget."
          : "This Session's Hierarchy is larger than one message. Update TeamForge to join it.",
      ));
    }
    if (connection.supportsTransformSync) {
      effects.push(...this.#expireSessionLocks(session, timestamp));
      // Like the Hierarchy above: in parts only when this Editor negotiated
      // them, otherwise one message (#1143).
      effects.push(boundedSend(
        connection.connectionId,
        transformSnapshotMessage(session, requestId, timestamp),
        transformSnapshotBudget(this.config, session),
        "snapshot_too_large",
        connection.supportsMessageParts === true
          ? "The retained Transform snapshot exceeds this server's effective message budget."
          : "This Session has more moved objects than fit one message. Update TeamForge to join it.",
      ));
    }
    if (connection.supportsAssetEdits) {
      const lists = assetEditLists(session);
      for (const [index, assets] of (lists.length ? lists : [[]]).entries())
        effects.push(send(connection.connectionId, { type: "asset_edits_snapshot", protocolVersion: PROTOCOL_VERSION, requestId,
          assets, more: index + 1 < lists.length }));
    }
    return { effects, sessionKey: key };
  }

  #removePresence(connection, timestamp, shouldBroadcast) {
    if (!connection.supportsPresence || !connection.sessionKey) {
      return { effects: [] };
    }
    const session = this.sessions.get(connection.sessionKey);
    const current = session?.members.get(connection.userId);
    if (!session || !current || current.connectionId !== connection.connectionId) {
      return { effects: [] };
    }
    const effects = this.#releaseLocksForConnection(
      session,
      connection.connectionId,
      "connection_closed",
      timestamp,
      shouldBroadcast,
    );
    session.members.delete(connection.userId);
    if (this.deleteSessionIfUnused(connection.sessionKey, session)) {
      return { effects };
    }
    if (shouldBroadcast) {
      effects.push(broadcast(session, "presence", {
        type: "user_left",
        protocolVersion: PROTOCOL_VERSION,
        requestId: "",
        userId: connection.userId,
        connectionId: connection.connectionId,
        serverTimestampUnixMs: timestamp,
      }));
    }
    return { effects };
  }

  #updatePresence(connection, message, timestamp) {
    if (!connection.supportsPresence) {
      return { effects: [send(connection.connectionId, errorMessage(
        "presence_not_negotiated",
        "Presence must be enabled in the Hello message.",
        message.requestId ?? "",
      ))] };
    }
    const validationError = validatePresenceUpdate(message);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_presence",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "presence_identity_mismatch",
        "Presence updates can only modify the identity negotiated by this connection.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "presence_not_registered",
        "Presence registration is not active.",
        message.requestId,
      ))] };
    }
    const presence = presenceFromUpdate(connection, message, timestamp);
    // A teammate may have sampled the selection before a concurrent Hierarchy delete.
    // Keep camera/heartbeat updates and untracked local selections; only a known deletion clears it.
    if (presence.selectedObjectId && active.session.hierarchyTombstones.has(
      objectKeyForHierarchy(presence.sceneId, presence.selectedObjectId))) {
      presence.selectedObjectId = "";
      presence.selectedObjectName = "";
    }
    active.record.presence = presence;
    return { effects: [broadcast(active.session, "presence", {
      type: "presence_updated",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      presence: active.record.presence,
    })] };
  }

  #requireCapability(connection, capability, requestId) {
    if (connection[capability]) {
      return null;
    }
    const hierarchy = capability === "supportsHierarchySync";
    return send(connection.connectionId, errorMessage(
      hierarchy ? "hierarchy_sync_not_negotiated" : "transform_sync_not_negotiated",
      hierarchy
        ? "Hierarchy Sync must be enabled in the Hello message."
        : "Transform Sync must be enabled in the Hello message.",
      requestId ?? "",
    ));
  }

  // The last value of each property wins, in the order the edits arrive here.
  // Everyone is told, the sender too, so all apply them in that order.
  #handleAssetEdit(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetEdits) return refuse("asset_edits_not_negotiated", "Asset values must be enabled in the Hello message.");
    const invalid = validateAssetEdit(message);
    if (invalid) return refuse("invalid_asset_edit", invalid);
    if (message.userId !== connection.userId) return refuse("asset_edit_identity_mismatch", "Asset values can only be sent with this connection's identity.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const refused = commitAssetEdit(active.session, message);
    if (refused) return refuse(refused, refused === "asset_edits_limit" ? "This Session cannot hold more changed asset values."
      : refused === "asset_list_outdated" ? "A teammate changed the same list first. This Editor sends its change again, to what the list is now."
      : "The asset is of another type for a teammate.");
    const { asset, assetType, values } = message;
    return { effects: [broadcast(active.session, "assets", { type: "asset_edit_applied", protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId, userId: connection.userId, connectionId: connection.connectionId, asset, assetType, values })] };
  }

  #handleAssetFile(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetFiles) return refuse("asset_files_not_negotiated", "New asset files must be enabled in the Hello message.");
    const invalid = validateAssetFile(message);
    if (invalid) return refuse("invalid_asset_file", invalid);
    if (message.userId !== connection.userId) return refuse("asset_file_identity_mismatch", "Asset files can only be sent with this connection's identity.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const outcome = commitAssetFile(active.session, message);
    if (outcome === "asset_files_limit") return refuse(outcome, "This Session cannot hold more new asset files.");
    if (outcome === "asset_file_outdated") return refuse(outcome, "A teammate changed this file first.");
    const { asset, path, data } = message;
    if (outcome !== "kept" && data !== "") forgetAssetDelete(active.session, asset.slice(0, 32));
    const file = data === "" ? { asset, path: "", data } : outcome === "kept" ? { asset, path, data } : active.session.assetFiles.get(asset.slice(0, 32));
    const answer = { type: "asset_file_applied", protocolVersion: PROTOCOL_VERSION, requestId: message.requestId, userId: connection.userId,
      connectionId: connection.connectionId, ...file, outcome };
    return { effects: [outcome === "added" || outcome === "changed" ? broadcast(active.session, "asset files", answer) : send(connection.connectionId, answer)] };
  }

  // `wanted` when the contents have to be sent first. Then the same message is handled again.
  #handleAssetMedia(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetMedia) return refuse("asset_media_not_negotiated", "New media files must be enabled in the Hello message.");
    const invalid = validateAssetMedia(message);
    if (invalid) return refuse("invalid_asset_media", invalid);
    if (message.userId !== connection.userId) return refuse("asset_media_identity_mismatch", "Media files can only be sent with this connection's identity.");
    // Only an Editor that also asks before it takes one can send one.
    if (isCodePath(message.path) && !connection.supportsAssetScripts) return refuse("asset_scripts_not_negotiated", "Scripts must be enabled in the Hello message.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const outcome = assetMediaOutcome(active.session, message, this.config, true);
    if (outcome === "wanted") return { effects: [], wanted: true };
    if (outcome === "asset_media_outdated") return refuse(outcome, "A teammate changed this file first.");
    if (outcome === "asset_media_too_large") return refuse(outcome, `A media file can be at most ${this.config.maxAssetMediaFileBytes} bytes.`);
    if (outcome === "asset_media_limit") return refuse(outcome, "This Session cannot hold more media files.");
    if (outcome !== "kept" && message.path !== "") forgetAssetDelete(active.session, message.asset);
    const file = active.session.assetMedia.get(message.asset) ?? { asset: message.asset, path: "", sha256: "", size: 0, meta: "" };
    const answer = { type: "asset_media_applied", protocolVersion: PROTOCOL_VERSION, requestId: message.requestId, userId: connection.userId,
      connectionId: connection.connectionId, ...file, outcome };
    return { effects: [outcome === "added" || outcome === "changed" ? broadcast(active.session, isCodePath(file.path) ? "asset scripts" : "asset media", answer) : send(connection.connectionId, answer)] };
  }

  // As with values, the last place of an asset that arrives here counts, and
  // everyone is told, the sender too, so all move it in that order.
  #handleAssetMoves(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetMoves) return refuse("asset_moves_not_negotiated", "Moved assets must be enabled in the Hello message.");
    const invalid = validateAssetMoves(message);
    if (invalid) return refuse("invalid_asset_moves", invalid);
    if (message.userId !== connection.userId) return refuse("asset_moves_identity_mismatch", "Assets can only be moved with this connection's identity.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const hasCode = hasMovedCode(message.moves);
    if (hasCode && !connection.supportsAssetScripts) return refuse("asset_scripts_not_negotiated", "Scripts must be enabled in the Hello message.");
    const outcome = commitAssetMoves(active.session, message.moves);
    if (outcome === "asset_moves_limit") return refuse(outcome, "This Session cannot hold more moved assets.");
    const answer = { type: "asset_moves_applied", protocolVersion: PROTOCOL_VERSION, requestId: message.requestId, userId: connection.userId,
      connectionId: connection.connectionId, moves: message.moves.map(({ asset, path }) => ({ asset, path })), outcome };
    return { effects: [outcome === "moved" ? broadcast(active.session, hasCode ? "script moves" : "asset moves", answer) : send(connection.connectionId, answer)] };
  }

  // Only tells: what a teammate still has is theirs to delete.
  #handleAssetDeletes(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetDeletes) return refuse("asset_deletes_not_negotiated", "Deleted assets must be enabled in the Hello message.");
    const invalid = validateAssetDeletes(message);
    if (invalid) return refuse("invalid_asset_deletes", invalid);
    if (message.userId !== connection.userId) return refuse("asset_deletes_identity_mismatch", "Assets can only be deleted with this connection's identity.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const deletes = commitAssetDeletes(active.session, message.deletes, active.session.members.get(connection.userId).presence.displayName);
    if (deletes === null) return refuse("asset_deletes_limit", "This Session cannot hold more deleted assets.");
    const answer = { type: "asset_deletes_applied", protocolVersion: PROTOCOL_VERSION, requestId: message.requestId, userId: connection.userId,
      connectionId: connection.connectionId, deletes, outcome: deletes.length === 0 ? "kept" : "deleted" };
    return { effects: [deletes.length === 0 ? send(connection.connectionId, answer) : broadcast(active.session, "asset deletes", answer)] };
  }

  // Only tells, too: each user installs it, or not.
  #handleAssetPackages(connection, message) {
    const refuse = (code, detail) => ({ effects: [send(connection.connectionId, errorMessage(code, detail, message.requestId ?? ""))] });
    if (!connection.supportsAssetPackages) return refuse("asset_packages_not_negotiated", "Packages must be enabled in the Hello message.");
    const invalid = validateAssetPackages(message);
    if (invalid) return refuse("invalid_asset_packages", invalid);
    if (message.userId !== connection.userId) return refuse("asset_packages_identity_mismatch", "Packages can only be named with this connection's identity.");
    const active = this.activeSession(connection);
    if (!active) return refuse("session_not_registered", "Session registration is not active.");
    const packages = commitAssetPackages(active.session, message.packages, active.session.members.get(connection.userId).presence.displayName);
    if (packages === null) return refuse("asset_packages_limit", "This Session cannot hold more packages.");
    const answer = { type: "asset_packages_applied", protocolVersion: PROTOCOL_VERSION, requestId: message.requestId, userId: connection.userId,
      connectionId: connection.connectionId, packages, outcome: packages.length === 0 ? "kept" : "changed" };
    return { effects: [packages.length === 0 ? send(connection.connectionId, answer) : broadcast(active.session, "asset packages", answer)] };
  }

  #handleHierarchySeed(connection, message, timestamp) {
    const missingCapability = this.#requireCapability(connection, "supportsHierarchySync", message.requestId);
    if (missingCapability) return { effects: [missingCapability] };
    const validationError = validateHierarchySeed(message, this.config);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_hierarchy_seed",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    const activeStateError = activeStateNegotiationError(connection, message) ??
      objectSettingsNegotiationError(connection, message) ?? seededComponentValueError(connection, message);
    if (activeStateError) return { effects: [activeStateError] };
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "hierarchy_identity_mismatch",
        "Hierarchy messages can only use this connection's identity.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "session_not_registered",
        "Session registration is not active.",
        message.requestId,
      ))] };
    }
    const { session } = active;
    const prepared = prepareHierarchySeed(session, message, this.config, timestamp);
    if (prepared.error) {
      return { effects: [send(connection.connectionId, hierarchyConflictMessage(
        session,
        message,
        prepared.error,
        prepared.reason,
        null,
        timestamp,
      ))] };
    }
    if (!prepared.idempotent) {
      // A first seed can introduce inactive objects without a later toggle.
      // Refuse before registering the Scene or broadcasting inconsistent state.
      if (message.objects.some((row) => row.activeState === "inactive") && hasLegacyHierarchyPeer(session, connection)) {
        return { effects: [send(connection.connectionId, hierarchyConflictMessage(
          session, message, "hierarchy_active_state_peer_unsupported",
          "Another Editor in this Session cannot apply GameObject active state. Update TeamForge there first.",
          null, timestamp,
        ))] };
      }
      session.hierarchyObjects = prepared.nextObjects;
    }
    session.hierarchySceneIds.add(message.sceneId.trim());
    const effects = [send(connection.connectionId, {
      type: "hierarchy_seed_accepted",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      sceneId: message.sceneId.trim(),
      serverRevision: session.revision,
      idempotent: prepared.idempotent,
      serverTimestampUnixMs: timestamp,
    })];
    if (!prepared.idempotent) {
      // When confirmed Transform state replaced seeded values, the seeding
      // Editor also needs the authoritative snapshot, not only its peers.
      effects.push(broadcast(
        session,
        "hierarchy",
        hierarchySnapshotMessage(session, "", timestamp),
        prepared.reconciledCount > 0 ? "" : connection.connectionId,
      ));
    }
    return { effects };
  }

  #handleHierarchyOperation(connection, message, timestamp) {
    const missingCapability = this.#requireCapability(connection, "supportsHierarchySync", message.requestId);
    if (missingCapability) return { effects: [missingCapability] };
    const validationError = validateHierarchyOperation(message, this.config);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_hierarchy_operation",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    const activeStateError = activeStateNegotiationError(connection, message) ??
      objectSettingsNegotiationError(connection, message) ?? rectLayoutNegotiationError(connection, message);
    if (activeStateError) return { effects: [activeStateError] };
    const reviewedRecovery = Object.hasOwn(message, "expectedHierarchyRevision");
    const reviewedReparent = reviewedRecovery && message.kind === "reparent_object";
    const reviewedSibling = reviewedRecovery && message.kind === "reorder_sibling";
    if (reviewedRecovery && !(reviewedReparent
      ? connection.supportsHierarchyReparentRecovery : reviewedSibling
        ? connection.supportsHierarchySiblingRecovery : connection.supportsHierarchyRenameRecovery)) {
      return { effects: [send(connection.connectionId, errorMessage(
        "hierarchy_recovery_not_negotiated",
        "A reviewed Hierarchy operation requires its negotiated durable recovery capability.",
        message.requestId,
      ))] };
    }
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "hierarchy_identity_mismatch",
        "Hierarchy operations can only use this connection's identity.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "session_not_registered",
        "Session registration is not active.",
        message.requestId,
      ))] };
    }
    const { session } = active;
    const sceneId = message.sceneId.trim();
    if (session.componentPropertySceneId === sceneId &&
        (!connection.supportsComponentPropertySync ||
       (session.componentStructureSceneId === sceneId && !connection.supportsComponentStructureSync) ||
         !session.componentPropertyConnections?.has(connection.connectionId))) {
      return { effects: [send(connection.connectionId, errorMessage("component_sync_required",
        "Join the Collider Scene before editing its Hierarchy.", message.requestId))] };
    }
    const operationId = message.operationId.trim();
    const fingerprint = hierarchyOperationFingerprint(message);
    const duplicate = session.operations.get(operationId);
    if (isStockSurface(message.primitiveTemplate) &&
        (!connection.supportsStockSurfaces || hasLegacyHierarchyPeer(session, connection, "supportsStockSurfaces"))) {
      return { effects: [send(connection.connectionId, errorMessage("stock_surface_editor_required",
        "Every connected Hierarchy Editor must support stock Plane and Quad. The object stays local.", message.requestId))] };
    }
    const primitiveOperation = isPrimitiveTemplate(message.primitiveTemplate) || duplicate?.applied.componentTopologyChanged === true;
    if (primitiveOperation) {
      const context = this.primitiveLifecycle?.context(connection,message,session) ?? {
        error:"primitive_template_sync_required",reason:"Primitive template synchronization is disabled or unavailable.",
      };
      if (context.error) return {effects:[send(connection.connectionId,errorMessage(context.error,context.reason,message.requestId))]};
    }
    if (duplicate) {
      if (duplicate.fingerprint !== fingerprint) return {effects:[send(connection.connectionId,errorMessage(
        "operation_id_conflict","Operation ID was already used for a different operation.",message.requestId))]};
      // A rename or sibling receipt can outlive the last surface. A
      // returning older Editor may now join but cannot decode that receipt.
      // Topology retries below already rebuild rows from current state.
      if (!connection.supportsStockSurfaces && !duplicate.applied.componentTopologyChanged &&
          duplicate.applied.changedObjects?.some(row => isStockSurface(row.primitiveTemplate))) {
        return { effects: [send(connection.connectionId, errorMessage("stock_surface_editor_required",
          "That earlier edit includes a Plane or Quad. Reconnect with an updated Editor to review it.", message.requestId))] };
      }
      if (duplicate.applied.componentTopologyChanged) {
        const replay = this.primitiveLifecycle.replay(connection,message,session,duplicate.applied,timestamp);
        return replay.error ? {effects:[send(connection.connectionId,errorMessage(replay.error,replay.reason,message.requestId))]} :
          {effects:[send(connection.connectionId,replay.hierarchy),send(connection.connectionId,replay.topology)]};
      }
      return { effects: [send(connection.connectionId, {
        ...duplicate.applied,
        requestId: message.requestId,
        ...(reviewedRecovery ? { replayed: true } : {}),
      })] };
    }
    const retained = this.inspectDurableOperation?.(connection, session, operationId, fingerprint);
    if (retained) {
      return { effects: [send(connection.connectionId, errorMessage(retained.error, retained.reason, message.requestId))] };
    }

    const effects = this.#expireSessionLocks(session, timestamp);
    const objectId = message.objectId.trim();
    const objectKey = objectKeyForHierarchy(sceneId, objectId);
    const lockState = session.locks.get(objectKey);
    const targetLockedByOther = Boolean(lockState && lockState.ownerConnectionId !== connection.connectionId);
    const existingHierarchyRecord = session.hierarchyObjects.get(objectKey) ?? null;
    if (reviewedRecovery) {
      if (!lockState || targetLockedByOther) {
        effects.push(send(connection.connectionId, errorMessage(
          "lock_required",
          "The connection must own an active lock before resubmitting a Hierarchy operation.",
          message.requestId,
        )));
        return { effects };
      }
      if (message.baseRevision !== session.revision ||
          message.expectedHierarchyRevision !== existingHierarchyRecord?.hierarchyRevision ||
          (reviewedSibling && message.parentObjectId !== existingHierarchyRecord?.parentObjectId) ||
          (reviewedReparent && message.expectedTransformRevision !== (session.transforms.get(objectKey)?.serverRevision ?? 0))) {
        effects.push(send(connection.connectionId, errorMessage(
          "hierarchy_recovery_conflict",
          "The shared state changed after review. Refresh it and review the local change again.",
          message.requestId,
        )));
        return { effects };
      }
    }
    const requestedParentObjectId = typeof message.parentObjectId === "string" ? message.parentObjectId.trim() : "";
    const parentIdsToCheck = new Set();
    if ((message.kind === "create_object" || message.kind === "reparent_object") && requestedParentObjectId) {
      parentIdsToCheck.add(requestedParentObjectId);
    }
    if (existingHierarchyRecord &&
        (message.kind === "delete_object" ||
         message.kind === "reparent_object" ||
         message.kind === "reorder_sibling") &&
        existingHierarchyRecord.parentObjectId) {
      parentIdsToCheck.add(existingHierarchyRecord.parentObjectId);
    }
    for (const parentObjectId of parentIdsToCheck) {
      const parentLock = session.locks.get(objectKeyForHierarchy(sceneId, parentObjectId));
      if (parentLock && parentLock.ownerConnectionId !== connection.connectionId) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(
          session,
          message,
          "parent_locked_by_other_user",
          "A parent child-list affected by this Hierarchy edit is locked by another connection.",
          existingHierarchyRecord,
          timestamp,
        )));
        return { effects };
      }
    }
    // An Editor without the capability would keep showing the old active
    // checkbox, so refuse a change it cannot apply instead of diverging.
    if ((message.kind === "set_active_state" || message.activeState === "inactive" ||
         (carriesPrefabPlacement(message) && prefabParts(message).some(part => part.activeState === "inactive"))) &&
        hasLegacyHierarchyPeer(session, connection)) {
      effects.push(send(connection.connectionId, hierarchyConflictMessage(
        session,
        message,
        "hierarchy_active_state_peer_unsupported",
        "Another Editor in this Session cannot apply GameObject active state. Update TeamForge there first.",
        existingHierarchyRecord,
        timestamp,
      )));
      return { effects };
    }
    // An Editor without the capability would keep the old Tag, Layer or
    // Static flags, or build a new object with Unity's defaults, so refuse
    // what it cannot apply instead of diverging. Saved Scene seeds and new
    // objects on the defaults are values that Editor already has.
    if ((message.kind === "set_object_settings" ||
         (message.kind === "create_object" && (hasNonDefaultObjectSettings(message) ||
          (carriesPrefabPlacement(message) && prefabParts(message).some(hasNonDefaultObjectSettings))))) &&
        hasLegacyHierarchyPeer(session, connection, "supportsHierarchyObjectSettings")) {
      effects.push(send(connection.connectionId, hierarchyConflictMessage(
        session,
        message,
        "hierarchy_object_settings_peer_unsupported",
        "Another Editor in this Session cannot apply GameObject Tag, Layer or Static changes. Update TeamForge there first.",
        existingHierarchyRecord,
        timestamp,
      )));
      return { effects };
    }
    // A created UI object needs a RectTransform on every Editor. One without
    // the capability would build a plain GameObject and diverge.
    if (message.kind === "create_object" && carriesRectLayout(message)) {
      if (connection.supportsRectTransformCreate !== true) {
        return { effects: [send(connection.connectionId, errorMessage(
          "rect_transform_create_not_negotiated",
          "Creating a UI object requires the negotiated RectTransform create capability.",
          message.requestId,
        ))] };
      }
      if (hasLegacyHierarchyPeer(session, connection, "supportsRectTransformCreate")) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(
          session, message, "hierarchy_rect_transform_create_peer_unsupported",
          "Another Editor in this Session cannot create UI objects yet. Update TeamForge there first.",
          existingHierarchyRecord, timestamp,
        )));
        return { effects };
      }
    }
    for (const rule of COMPONENT_VALUE_OPERATIONS) {
      if (!rule.applies(message)) continue;
      if (connection[rule.capability] !== true)
        return { effects: [send(connection.connectionId, errorMessage(rule.code, rule.detail, message.requestId))] };
      if (hasLegacyHierarchyPeer(session, connection, rule.capability)) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(
          session, message, rule.peerCode, rule.peerDetail, existingHierarchyRecord, timestamp)));
        return { effects };
      }
    }
    // Every Editor must instantiate the asset and bind its parts, or it would
    // build a plain GameObject and diverge.
    if (carriesPrefabPlacement(message)) {
      if (connection.supportsPrefabInstanceCreate !== true) {
        return { effects: [send(connection.connectionId, errorMessage(
          "prefab_instance_create_not_negotiated",
          "Placing a Prefab instance requires the negotiated Prefab instance capability.",
          message.requestId,
        ))] };
      }
      if (message.prefabParts?.length &&
          (connection.supportsPrefabSourceOrder === true) !== (message.prefabSourceOrderHash !== undefined)) {
        return { effects: [send(connection.connectionId, errorMessage(
          "prefab_source_order_mismatch",
          "A Prefab with children must include its source order exactly when negotiated.",
          message.requestId,
        ))] };
      }
      if (hasLegacyHierarchyPeer(session, connection, "supportsPrefabInstanceCreate")) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(
          session, message, "hierarchy_prefab_instance_peer_unsupported",
          "Another Editor in this Session cannot place Prefab instances yet. Update TeamForge there first.",
          existingHierarchyRecord, timestamp,
        )));
        return { effects };
      }
    }
    if (message.prefabChildScaleIds !== undefined) {
      if (connection.supportsPrefabChildScale !== true) return {effects:[send(connection.connectionId, errorMessage(
        "prefab_child_scale_not_negotiated", "Prefab child scales require negotiated support.", message.requestId))]};
      if (hasLegacyHierarchyPeer(session, connection, "supportsPrefabChildScale")) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(session,message,
          "hierarchy_prefab_child_scale_peer_unsupported",
          "Another Editor cannot apply a placed Prefab child scale. Update TeamForge there first.",
          existingHierarchyRecord,timestamp)));
        return {effects};
      }
    }
    if (message.prefabChildActiveIds !== undefined) {
      if (connection.supportsPrefabChildActive !== true || connection.supportsPrefabChildScale !== true ||
          connection.supportsHierarchyActiveState !== true) return {effects:[send(connection.connectionId, errorMessage(
        "prefab_child_active_not_negotiated", "Prefab child activation requires negotiated support.", message.requestId))]};
      if (hasLegacyHierarchyPeer(session, connection, "supportsPrefabChildActive")) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(session,message,
          "hierarchy_prefab_child_active_peer_unsupported", "Another Editor cannot apply a placed Prefab child checkbox. Update TeamForge there first.",
          existingHierarchyRecord,timestamp)));
        return {effects};
      }
    }
    const changesPrefabInstance = message.prefabOverrides === true ||
      (message.kind === "delete_object" && existingHierarchyRecord?.prefabPart === true) ||
      ((message.kind === "create_object" || message.kind === "reparent_object") && connection.supportsPrefabOverrides === true &&
        isPrefabStructureRow(session.hierarchyObjects.get(objectKeyForHierarchy(sceneId, message.parentObjectId?.trim() ?? ""))));
    if (changesPrefabInstance) {
      if (message.prefabOverrides === true && connection.supportsPrefabOverrides !== true) return { effects: [send(connection.connectionId, errorMessage(
        "prefab_overrides_not_negotiated", "Changing what is inside a Prefab instance requires negotiated support.", message.requestId))] };
      if (hasLegacyHierarchyPeer(session, connection, "supportsPrefabOverrides")) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(session, message,
          "hierarchy_prefab_overrides_peer_unsupported",
          "Another Editor in this Session cannot change what is inside a Prefab instance yet. Update TeamForge there first.",
          existingHierarchyRecord, timestamp)));
        return { effects };
      }
    }
    const prepared = prepareHierarchyOperation(
      session,
      message,
      connection,
      this.config,
      targetLockedByOther,
      timestamp,
    );
    if (prepared.conflict) {
      effects.push(send(connection.connectionId, hierarchyConflictMessage(
        session,
        message,
        prepared.conflict,
        prepared.reason,
        prepared.authoritativeObject,
        timestamp,
      )));
      return { effects };
    }
    if (message.kind === "delete_object") {
      if (!this.primitiveLifecycle) {
        const colliderView = session.componentPropertySceneId === sceneId ? readComponentPropertyTransaction(session) : null;
        if (colliderView?.properties?.some(row=>prepared.deletedObjectIds.includes(row.objectId))) {
          effects.push(send(connection.connectionId,hierarchyConflictMessage(session,message,
            "component_structure_sync_required","Deleting an admitted Collider owner requires Component structure synchronization (M2).",
            existingHierarchyRecord,timestamp)));
          return {effects};
        }
      }
      for (const deletedObjectId of prepared.deletedObjectIds) {
        const subtreeLock = session.locks.get(objectKeyForHierarchy(sceneId, deletedObjectId));
        if (subtreeLock && subtreeLock.ownerConnectionId !== connection.connectionId) {
          effects.push(send(connection.connectionId, hierarchyConflictMessage(
            session,
            message,
            "subtree_locked_by_other_user",
            "Delete was blocked because an object in the subtree is locked by another connection.",
            existingHierarchyRecord,
            timestamp,
          )));
          return { effects };
        }
      }
    }

    const nextRetainedTransform = prepared.transformState && session.transforms.has(objectKey)
      ? hierarchyRecordForTransform(prepared.transformState, operationId, connection.userId,
          session.revision, prepared.serverRevision, timestamp)
      : null;
    if (nextRetainedTransform) {
      const transforms = new Map(session.transforms);
      transforms.set(objectKey, nextRetainedTransform);
      const projectedBytes = transformSnapshotAdmissionByteLength({ ...session, transforms });
      if (projectedBytes > transformSnapshotBudget(this.config, session)) {
        effects.push(send(connection.connectionId, hierarchyConflictMessage(
          session, message, "snapshot_size_limit",
          transformBudgetRefusal("This edit", projectedBytes, this.config, session),
          existingHierarchyRecord, timestamp,
        )));
        return { effects };
      }
    }

    const applied = {
      type: "hierarchy_applied",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      operationId,
      userId: connection.userId,
      kind: message.kind,
      sceneId,
      objectId,
      // The revision it was applied on, which can be newer than the one its
      // sender had seen. A receiver at this revision has missed nothing.
      baseRevision: session.revision,
      serverRevision: prepared.serverRevision,
      changedObjects: prepared.changedObjects,
      deletedObjectIds: prepared.deletedObjectIds,
      serverTimestampUnixMs: timestamp,
    };
    // Moving an object past thousands of siblings renumbers them all. A result
    // that no Editor can receive in one message would close every connection.
    const appliedBytes = Buffer.byteLength(JSON.stringify(applied)) + SNAPSHOT_REQUEST_ID_HEADROOM_BYTES;
    if (appliedBytes > this.config.maxMessageBytes) {
      effects.push(send(connection.connectionId, hierarchyConflictMessage(
        session, message, "hierarchy_snapshot_size_limit",
        `This edit changes ${prepared.changedObjects.length} objects at once and would need a ${appliedBytes}-byte message, ` +
          `above the ${this.config.maxMessageBytes}-byte limit. Group the objects under a parent, then retry.`,
        existingHierarchyRecord, timestamp,
      )));
      return { effects };
    }
    const primitivePlan = this.primitiveLifecycle?.prepare(connection,message,session,prepared,applied,timestamp) ?? null;
    if (primitivePlan?.error) {
      effects.push(send(connection.connectionId,hierarchyConflictMessage(session,message,
        primitivePlan.error,primitivePlan.reason,existingHierarchyRecord,timestamp)));
      return {effects};
    }
    if (message.kind === "delete_object" && !primitivePlan) {
      const colliderView = session.componentPropertySceneId === sceneId ? readComponentPropertyTransaction(session) : null;
      if (colliderView?.properties?.some(row=>prepared.deletedObjectIds.includes(row.objectId))) {
        effects.push(send(connection.connectionId,hierarchyConflictMessage(session,message,
          "component_structure_sync_required","Deleting an admitted Collider owner requires Component structure synchronization (M2).",
          existingHierarchyRecord,timestamp)));
        return {effects};
      }
    }
    if (primitivePlan) applied.componentTopologyChanged = true;
    const publicationEffects = [];
    const publishHierarchy = () => {
      const appliedBroadcasts = broadcastApplied(session, applied);
      session.hierarchyObjects = prepared.nextObjects;
      if (message.prefabChildScaleIds !== undefined) session.prefabChildScaleUsed = true;
      if (message.prefabChildActiveIds !== undefined) {
        session.prefabChildActiveUsed = true;
        session.prefabChildScaleUsed = true;
      }
      if (changesPrefabInstance) session.prefabOverridesUsed = true;
      session.hierarchyTombstones = prepared.nextTombstones;
      session.revision = prepared.serverRevision;
      noteHierarchyStructureChange(session, message.kind, sceneId, prepared);
      for (const deletedObjectId of prepared.deletedObjectIds) {
        const deletedKey = objectKeyForHierarchy(sceneId, deletedObjectId);
        publicationEffects.push(...this.#releaseLock(session, deletedKey, "hierarchy_deleted", "", timestamp));
        session.transforms.delete(deletedKey);
      }
      if (nextRetainedTransform) {
        session.transforms.set(objectKey, nextRetainedTransform);
      }
      registerRecentOperation(session, operationId, fingerprint, applied, this.config.maxRecentOperations, appliedBytes);
      publicationEffects.push(...appliedBroadcasts);
      if (prepared.deletedObjectIds.length > 0) {
        this.#clearDeletedPresenceReferences(session, sceneId, prepared.deletedObjectIds, timestamp, publicationEffects);
      }
    };
    if (primitivePlan) {
      const committed = primitivePlan.commit(publishHierarchy);
      if (committed.error) {
        effects.push(send(connection.connectionId,hierarchyConflictMessage(session,message,
          committed.error,committed.reason,existingHierarchyRecord,timestamp)));
        return {effects};
      }
      effects.push(...publicationEffects);
      effects.push({type:AUTHORITY_EFFECTS.BROADCAST,connectionIds:committed.connectionIds,message:committed.topology});
    } else {
      publishHierarchy();effects.push(...publicationEffects);
    }

    return { effects };
  }

  #clearDeletedPresenceReferences(session, sceneId, deletedObjectIds, timestamp, effects) {
    const deleted = new Set(deletedObjectIds);
    for (const member of session.members.values()) {
      const presence = member.presence;
      if (!presence || presence.sceneId !== sceneId || !deleted.has(presence.selectedObjectId)) {
        continue;
      }
      member.presence = {
        ...presence,
        selectedObjectId: "",
        selectedObjectName: "",
        lastHeartbeatUnixMs: timestamp,
      };
      effects.push(broadcast(session, "presence", {
        type: "presence_updated",
        protocolVersion: PROTOCOL_VERSION,
        requestId: "",
        presence: member.presence,
      }));
    }
  }

  #handleLockRequest(connection, message, timestamp) {
    const missingCapability = this.#requireCapability(connection, "supportsTransformSync", message.requestId);
    if (missingCapability) return { effects: [missingCapability] };
    const validationError = validateLockTarget(message);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_lock_request",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "lock_identity_mismatch",
        "A lock can only be requested for this connection's identity.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "session_not_registered",
        "Session registration is not active.",
        message.requestId,
      ))] };
    }
    const { session } = active;
    const effects = this.#expireSessionLocks(session, timestamp);
    const sceneId = message.sceneId.trim();
    const objectId = message.objectId.trim();
    const objectKey = makeObjectKey(sceneId, objectId);
    const compatibilityError = hierarchyTargetCompatibilityError(session, connection, sceneId, objectId);
    if (compatibilityError) {
      effects.push(send(connection.connectionId, errorMessage(
        compatibilityError.code,
        compatibilityError.message,
        message.requestId,
      )));
      return { effects };
    }
    const existing = session.locks.get(objectKey);
    if (existing && existing.ownerConnectionId !== connection.connectionId) {
      effects.push(send(connection.connectionId, {
        type: "lock_denied",
        protocolVersion: PROTOCOL_VERSION,
        requestId: message.requestId,
        reason: "locked_by_other_user",
        lockState: existing,
        serverTimestampUnixMs: timestamp,
      }));
      return { effects };
    }
    if (!existing && session.locks.size >= this.config.maxLocksPerSession) {
      effects.push(send(connection.connectionId, errorMessage(
        "session_lock_limit",
        "The session lock safety limit was reached.",
        message.requestId,
      )));
      return { effects };
    }
    if (!existing && countLocksForConnection(session, connection.connectionId) >= this.config.maxLocksPerConnection) {
      effects.push(send(connection.connectionId, errorMessage(
        "connection_lock_limit",
        "This connection's lock safety limit was reached.",
        message.requestId,
      )));
      return { effects };
    }
    const lockState = Object.freeze({
      sceneId,
      objectId,
      ownerUserId: connection.userId,
      ownerConnectionId: connection.connectionId,
      ownerDisplayName: connection.userName,
      ownerColor: connection.userColor,
      expiresAtUnixMs: timestamp + this.config.lockLeaseMilliseconds,
    });
    grantedLockBytes.set(lockState, Buffer.byteLength(JSON.stringify(lockState)));
    session.locks.set(objectKey, lockState);
    // Locks are part of the Transform snapshot every late joiner receives.
    const lockSnapshotBytes = transformSnapshotAdmissionByteLength(session);
    if (lockSnapshotBytes > transformSnapshotBudget(this.config, session)) {
      if (existing) session.locks.set(objectKey, existing);
      else session.locks.delete(objectKey);
      effects.push(send(connection.connectionId, errorMessage(
        "snapshot_size_limit",
        transformBudgetRefusal("Granting this lock", lockSnapshotBytes, this.config, session),
        message.requestId,
      )));
      return { effects };
    }
    effects.push(send(connection.connectionId, {
      type: "lock_granted",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      lockState,
      serverTimestampUnixMs: timestamp,
    }));
    effects.push(broadcast(session, "transform", {
      type: "lock_state_changed",
      protocolVersion: PROTOCOL_VERSION,
      requestId: "",
      lockState,
      serverTimestampUnixMs: timestamp,
    }, connection.connectionId));
    return { effects };
  }

  #handleLockRelease(connection, message, timestamp) {
    const missingCapability = this.#requireCapability(connection, "supportsTransformSync", message.requestId);
    if (missingCapability) return { effects: [missingCapability] };
    const validationError = validateLockTarget(message);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_lock_release",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "lock_identity_mismatch",
        "A lock can only be released by this connection's identity.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "session_not_registered",
        "Session registration is not active.",
        message.requestId,
      ))] };
    }
    const { session } = active;
    const effects = this.#expireSessionLocks(session, timestamp);
    const objectKey = makeObjectKey(message.sceneId.trim(), message.objectId.trim());
    const existing = session.locks.get(objectKey);
    if (!existing) {
      effects.push(send(connection.connectionId, {
        type: "lock_released",
        protocolVersion: PROTOCOL_VERSION,
        requestId: message.requestId,
        sceneId: message.sceneId.trim(),
        objectId: message.objectId.trim(),
        previousOwnerUserId: "",
        previousOwnerConnectionId: "",
        reason: "already_unlocked",
        serverTimestampUnixMs: timestamp,
      }));
      return { effects };
    }
    if (existing.ownerConnectionId !== connection.connectionId) {
      effects.push(send(connection.connectionId, errorMessage(
        "lock_not_owned",
        "The object lock is owned by another connection.",
        message.requestId,
      )));
      return { effects };
    }
    effects.push(...this.#releaseLock(session, objectKey, "client_release", message.requestId, timestamp));
    return { effects };
  }

  #handleTransformUpdate(connection, message, timestamp) {
    const missingCapability = this.#requireCapability(connection, "supportsTransformSync", message.requestId);
    if (missingCapability) return { effects: [missingCapability] };
    const validationError = validateTransformUpdate(message);
    if (validationError) {
      return { effects: [send(connection.connectionId, errorMessage(
        "invalid_transform",
        validationError,
        message.requestId ?? "",
      ))] };
    }
    const layoutError = rectLayoutNegotiationError(connection, message);
    if (layoutError) return { effects: [layoutError] };
    const reviewedRecovery = Object.hasOwn(message,"expectedTransformRevision");
    if (reviewedRecovery && !connection.supportsDurableSessionRecovery) {
      return {effects:[send(connection.connectionId,errorMessage("transform_recovery_not_negotiated",
        "A reviewed Transform requires durable Session recovery capability.",message.requestId))]};
    }
    if (message.userId !== connection.userId) {
      return { effects: [send(connection.connectionId, errorMessage(
        "transform_identity_mismatch",
        "Transform updates can only use this connection's identity.",
        message.requestId,
      ))] };
    }
    const active = this.activeSession(connection);
    if (!active) {
      return { effects: [send(connection.connectionId, errorMessage(
        "session_not_registered",
        "Session registration is not active.",
        message.requestId,
      ))] };
    }
    const { session } = active;
    const sceneId = message.sceneId.trim();
    const objectId = message.objectId.trim();
    const objectKey = makeObjectKey(sceneId, objectId);
    const compatibilityError = hierarchyTargetCompatibilityError(session, connection, sceneId, objectId);
    if (compatibilityError) {
      return { effects: [send(connection.connectionId, errorMessage(
        compatibilityError.code,
        compatibilityError.message,
        message.requestId,
      ))] };
    }
    const operationId = message.operationId.trim();
    const fingerprint = transformFingerprint(message, sceneId, objectId, operationId, connection.userId);
    const duplicate = session.operations.get(operationId);
    if (duplicate) {
      return { effects: [send(
        connection.connectionId,
        duplicate.fingerprint !== fingerprint
          ? errorMessage(
              "operation_id_conflict",
              "Operation ID was already used for a different operation.",
              message.requestId,
            )
          : { ...duplicate.applied, requestId: message.requestId },
      )] };
    }
    const retained = this.inspectDurableOperation?.(connection, session, operationId, fingerprint);
    if (retained) {
      return { effects: [send(connection.connectionId, errorMessage(retained.error, retained.reason, message.requestId))] };
    }
    // Receipts are retained in commit order. A request that observed less than
    // the last evicted revision could be a delayed duplicate. A genuine edit
    // can still proceed from any retained base.
    const minimumBaseRevision = session.durableEpoch ? session.durableForgottenRevision ?? 0
      : (session.operations.values().next().value?.applied.serverRevision ?? 1) - 1;
    if (message.baseRevision < minimumBaseRevision) {
      return { effects: [send(connection.connectionId, errorMessage(
        "transform_refresh_required",
        "This Transform predates the retained operation history. Refresh shared state and review local work before retrying.",
        message.requestId,
      ))] };
    }
    const effects = this.#expireSessionLocks(session, timestamp);
    const lockState = session.locks.get(objectKey);
    if (!lockState || lockState.ownerConnectionId !== connection.connectionId) {
      effects.push(send(connection.connectionId, errorMessage(
        "lock_required",
        "The connection must own an active lock before updating Transform.",
        message.requestId,
      )));
      return { effects };
    }
    if (message.baseRevision > session.revision) {
      effects.push(send(connection.connectionId, errorMessage(
        "revision_ahead",
        `baseRevision ${message.baseRevision} is ahead of server revision ${session.revision}.`,
        message.requestId,
      )));
      return { effects };
    }
    const currentObjectState = session.transforms.get(objectKey);
    if (reviewedRecovery && (message.baseRevision !== session.revision ||
        message.expectedTransformRevision !== (currentObjectState?.serverRevision ?? 0))) {
      effects.push(send(connection.connectionId,errorMessage("transform_recovery_conflict",
        "The shared Transform or Session changed after review. Refresh shared state and review the local value again.",message.requestId)));
      return {effects};
    }
    if (!currentObjectState && session.transforms.size >= this.config.maxRetainedTransforms) {
      effects.push(send(connection.connectionId, errorMessage(
        "session_object_limit",
        "The session retained-Transform safety limit was reached.",
        message.requestId,
      )));
      return { effects };
    }
    const nextRevision = session.revision + 1;
    const applied = {
      type: "transform_applied",
      protocolVersion: PROTOCOL_VERSION,
      requestId: message.requestId,
      operationId,
      userId: connection.userId,
      sceneId,
      objectId,
      baseRevision: message.baseRevision,
      serverRevision: nextRevision,
      localPosition: copyVector3(message.localPosition),
      localRotation: normalizedQuaternion(message.localRotation),
      localScale: copyVector3(message.localScale),
      // An Editor without the capability ignores this field and keeps
      // applying localPosition, as before this field existed.
      ...rectLayoutFieldOf(message),
      serverTimestampUnixMs: timestamp,
    };
    const hierarchyRecord = session.hierarchyObjects.get(objectKey) ?? null;
    const previousHierarchyTransform = hierarchyRecord
      ? {
          localPosition: copyVector3(hierarchyRecord.localPosition),
          localRotation: copyQuaternion(hierarchyRecord.localRotation),
          localScale: copyVector3(hierarchyRecord.localScale),
          ...rectLayoutFieldOf(hierarchyRecord),
        }
      : null;
    session.transforms.set(objectKey, applied);
    if (hierarchyRecord) {
      setHierarchyRecordTransform(session, hierarchyRecord, {
        localPosition: copyVector3(message.localPosition),
        localRotation: normalizedQuaternion(message.localRotation),
        localScale: copyVector3(message.localScale),
        ...rectLayoutFieldOf(message),
      });
    }
    const transformSnapshotBytes = transformSnapshotAdmissionByteLength(session);
    const transformBudget = transformSnapshotBudget(this.config, session);
    const hierarchyBudget = hierarchySnapshotBudget(this.config, session);
    const transformRefused = transformSnapshotBytes > transformBudget;
    // Measure the proposed Hierarchy before any rollback, so a refusal names
    // the size this move would need rather than the restored one.
    const hierarchySnapshotBytes = transformRefused ? 0 : hierarchySnapshotAdmissionByteLength(session);
    if (transformRefused || hierarchySnapshotBytes > hierarchyBudget) {
      if (currentObjectState) session.transforms.set(objectKey, currentObjectState);
      else session.transforms.delete(objectKey);
      if (hierarchyRecord && previousHierarchyTransform) {
        setHierarchyRecordTransform(session, hierarchyRecord, previousHierarchyTransform);
      }
      effects.push(send(connection.connectionId, errorMessage(
        "snapshot_size_limit",
        transformRefused
          ? transformBudgetRefusal("This Transform", transformSnapshotBytes, this.config, session)
          : hierarchyBudgetRefusal("This Transform", hierarchySnapshotBytes, this.config, session),
        message.requestId,
      )));
      return { effects };
    }
    session.revision = nextRevision;
    registerRecentOperation(session, operationId, fingerprint, applied, this.config.maxRecentOperations);
    effects.push(broadcast(session, "transform", applied));
    return { effects };
  }
}

export function createSessionAuthority(config) {
  return new SessionAuthority(config);
}
