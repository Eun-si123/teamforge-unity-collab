import { carriesRectLayout, rectLayoutFieldOf, validateOptionalRectLayout } from "./rect-transform-layout.mjs";
import { CAMERA } from "./camera-settings.mjs";
import {
  ANY_ROW_VALUES,
  COMPONENT_VALUES,
  COMPONENT_VALUE_KINDS,
  componentValueFieldsOf,
  componentValueMarksOf,
  componentValueOfKind,
  dropReplacedValues,
  hasInvalidStoredComponentValues,
  validateComponentValues,
  withoutComponentValueFields,
} from "./component-values.mjs";
import { LIGHT } from "./light-settings.mjs";
import {
  carriesPrefabPlacement,
  hasInvalidStoredPrefabFields,
  prefabFieldsOf,
  prefabParts,
  prefabPlacementFingerprintOf,
  prefabRemovedAfter,
  validatePrefabPlacement,
} from "./prefab-placement.mjs";
import {
  validateQuaternion,
  validateText,
  validateTextOrEmpty,
  validateVector3,
} from "./protocol.mjs";
import { hierarchyBudgetRefusal, hierarchySnapshotBudget } from "./policy-profile.mjs";
import { frozenProjection } from "./frozen-projection.mjs";

export const HIERARCHY_OPERATION_KINDS = Object.freeze([
  "create_object",
  "delete_object",
  "rename_object",
  "reparent_object",
  "reorder_sibling",
  "set_active_state",
  "set_object_settings",
  ...COMPONENT_VALUE_KINDS,
]);

// A GameObject's own active checkbox (activeSelf). Records carry it only when
// a capable Editor reported it; an absent value means "not tracked", never
// "active", so an older Editor's seed cannot switch objects on elsewhere.
export const HIERARCHY_ACTIVE_STATES = Object.freeze(["active", "inactive"]);
export function isHierarchyActiveState(value) {
  return typeof value === "string" && HIERARCHY_ACTIVE_STATES.includes(value);
}
export function validateOptionalActiveState(value, name) {
  return value === undefined || value === null || value === "" || isHierarchyActiveState(value)
    ? null : `${name} must be active or inactive when present.`;
}
export function carriesHierarchyActiveState(message) {
  return isHierarchyActiveState(message?.activeState) ||
    (Array.isArray(message?.objects) && message.objects.some(record => isHierarchyActiveState(record?.activeState))) ||
    (Array.isArray(message?.prefabParts) && message.prefabParts.some(record => isHierarchyActiveState(record?.activeState)));
}

// A GameObject's Tag, Layer and Static flags (StaticEditorFlags). A record
// carries all three only when a capable Editor reported them; a missing tag
// means "not tracked", never Untagged/Default/not static, so an older Editor's
// seed cannot reset them elsewhere. Layer and flags are ignored while the tag
// is absent because Unity's JsonUtility always writes integer fields.
export const HIERARCHY_MAX_TAG_LENGTH = 128;
const MAX_STATIC_FLAGS = 0x7fffffff;
function tracksObjectSettings(source) {
  return typeof source?.tag === "string" && source.tag !== "";
}
export function isHierarchyObjectSettings(source) {
  return tracksObjectSettings(source) &&
    validateText(source.tag, "tag", HIERARCHY_MAX_TAG_LENGTH) === null && source.tag === source.tag.trim() &&
    Number.isSafeInteger(source.layer) && source.layer >= 0 && source.layer <= 31 &&
    Number.isSafeInteger(source.staticFlags) && source.staticFlags >= 0 && source.staticFlags <= MAX_STATIC_FLAGS;
}
export function validateOptionalObjectSettings(source, prefix) {
  if (source?.tag === undefined || source.tag === null || source.tag === "") return null;
  return isHierarchyObjectSettings(source) ? null :
    `${prefix}tag, layer and staticFlags must be a canonical tag, a layer from 0 to 31 and non-negative static flags.`;
}
export function objectSettingsOf(source) {
  return isHierarchyObjectSettings(source)
    ? {tag: source.tag, layer: source.layer, staticFlags: source.staticFlags} : {};
}
// Saved Scene values are already in every Editor's copy of the Project. A
// change made during the Session (set_object_settings), or a new object
// published with values other than Unity's defaults, is something an older
// Editor cannot apply: its create path builds the object with the defaults.
export function hasNonDefaultObjectSettings(source) {
  return isHierarchyObjectSettings(source) &&
    (source.tag !== "Untagged" || source.layer !== 0 || source.staticFlags !== 0);
}
export function hasSessionObjectSettingsChange(source) {
  return source?.objectSettingsChanged === true && isHierarchyObjectSettings(source);
}
// Pre-fix Prefab part checkpoints can retain non-default values without
// the marker used by ordinary creates. A legacy late join cannot apply them.
export function requiresHierarchyObjectSettings(source) {
  return hasSessionObjectSettingsChange(source) || (source?.prefabPart === true && hasNonDefaultObjectSettings(source));
}
function objectSettingsChangeOf(source) {
  return hasSessionObjectSettingsChange(source) ? {objectSettingsChanged: true} : {};
}
export function carriesHierarchyObjectSettings(message) {
  return tracksObjectSettings(message) ||
    (Array.isArray(message?.objects) && message.objects.some(tracksObjectSettings)) ||
    (Array.isArray(message?.prefabParts) && message.prefabParts.some(tracksObjectSettings));
}

const LOGICAL_OBJECT_ID = /^tf:[0-9a-f]{32}$/;
// A stock surface owns its immutable MeshCollider as part of the engine
// template. It never supplies mesh data or an editable Collider schema.
export function isStockSurface(template) {
  return template === "plane-v1" || template === "quad-v1";
}
export const PRIMITIVE_TEMPLATE_TYPES = Object.freeze({
  "cube-v1": "UnityEngine.BoxCollider", "sphere-v1": "UnityEngine.SphereCollider",
  // Unity has no cylinder Collider: its Cylinder primitive gets a capsule.
  "capsule-v1": "UnityEngine.CapsuleCollider", "cylinder-v1": "UnityEngine.CapsuleCollider",
});
export function isPrimitiveTemplate(value) {
  return isStockSurface(value) || (typeof value === "string" && Object.hasOwn(PRIMITIVE_TEMPLATE_TYPES,value));
}
const preparedOperations = new WeakMap();
export function isPreparedHierarchyOperation(value,session) {
  const binding = value && typeof value === "object" ? preparedOperations.get(value) : null;
  return binding?.session === session && binding.baseRevision === session?.revision &&
    binding.nextObjects === value.nextObjects && binding.nextTombstones === value.nextTombstones &&
    value.serverRevision === binding.baseRevision + 1;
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

function objectKey(sceneId, objectId) {
  return JSON.stringify([sceneId, objectId]);
}

function cloneRecord(record) {
  return {
    sceneId: record.sceneId,
    objectId: record.objectId,
    name: record.name,
    parentObjectId: record.parentObjectId,
    siblingIndex: record.siblingIndex,
    localPosition: copyVector3(record.localPosition),
    localRotation: copyQuaternion(record.localRotation),
    localScale: copyVector3(record.localScale),
    ...rectLayoutFieldOf(record),
    ...componentValueFieldsOf(record),
    ...componentValueMarksOf(record),
    ...prefabFieldsOf(record),
    createdRevision: record.createdRevision,
    hierarchyRevision: record.hierarchyRevision,
    ...(isPrimitiveTemplate(record.primitiveTemplate) ? {primitiveTemplate:record.primitiveTemplate} : {}),
    ...(isHierarchyActiveState(record.activeState) ? {activeState:record.activeState} : {}),
    ...objectSettingsOf(record),
    ...objectSettingsChangeOf(record),
  };
}

// A UI object's layout goes with its pose: a pose that comes without one
// replaces the old layout too, since the old anchors no longer describe it.
function setRecordRectLayout(record, source) {
  delete record.hasRectLayout;
  delete record.rectLayout;
  Object.assign(record, rectLayoutFieldOf(source));
}

function cloneTombstone(record) {
  return {
    sceneId: record.sceneId,
    objectId: record.objectId,
    deletedRevision: record.deletedRevision,
    deletedByUserId: record.deletedByUserId,
    serverTimestampUnixMs: record.serverTimestampUnixMs,
  };
}

function sceneRecords(objects, sceneId) {
  return Array.from(objects.values()).filter((record) => record.sceneId === sceneId);
}

function childrenOf(objects, sceneId, parentObjectId, excludeObjectId = "") {
  return sceneRecords(objects, sceneId)
    .filter((record) =>
      record.parentObjectId === parentObjectId && record.objectId !== excludeObjectId)
    .sort((left, right) =>
      left.siblingIndex - right.siblingIndex || left.objectId.localeCompare(right.objectId));
}

// `writable` returns the record under a key in a form this edit may change.
function assignSiblingOrder(objects, sceneId, parentObjectId, orderedIds, revision, changedKeys, writable) {
  orderedIds.forEach((objectId, index) => {
    const key = objectKey(sceneId, objectId);
    const record = objects.get(key);
    if (!record) {
      return;
    }
    if (record.siblingIndex !== index) {
      const changed = writable(key);
      changed.siblingIndex = index;
      changed.hierarchyRevision = revision;
      changedKeys.add(key);
    }
  });
}

function insertAtCanonicalIndex(objects, record, requestedIndex, revision, changedKeys, writable) {
  const siblings = childrenOf(objects, record.sceneId, record.parentObjectId, record.objectId);
  const boundedIndex = Math.max(0, Math.min(requestedIndex, siblings.length));
  const orderedIds = siblings.map((item) => item.objectId);
  orderedIds.splice(boundedIndex, 0, record.objectId);
  assignSiblingOrder(objects, record.sceneId, record.parentObjectId, orderedIds, revision, changedKeys, writable);
}

function canonicalizeSceneSiblingOrder(objects, sceneId, revision = 0) {
  // Group once: scanning the whole Scene for every parent makes wide seeds quadratic.
  const siblingsByParent = new Map();
  for (const record of objects.values()) {
    if (record.sceneId !== sceneId) continue;
    if (!siblingsByParent.has(record.parentObjectId)) {
      siblingsByParent.set(record.parentObjectId, []);
    }
    siblingsByParent.get(record.parentObjectId).push(record);
  }
  for (const siblings of siblingsByParent.values()) {
    siblings.sort((left, right) =>
      left.siblingIndex - right.siblingIndex || left.objectId.localeCompare(right.objectId));
    siblings.forEach((record, index) => {
      record.siblingIndex = index;
      if (revision > 0) {
        record.hierarchyRevision = Math.max(record.hierarchyRevision, revision);
      }
    });
  }
}

export function validateTransformFields(record, prefix) {
  const validationError =
    validateVector3(record.localPosition, `${prefix}.localPosition`) ??
    validateQuaternion(record.localRotation, `${prefix}.localRotation`) ??
    validateVector3(record.localScale, `${prefix}.localScale`);
  if (validationError) {
    return validationError;
  }

  const magnitudeSquared =
    record.localRotation.x * record.localRotation.x +
    record.localRotation.y * record.localRotation.y +
    record.localRotation.z * record.localRotation.z +
    record.localRotation.w * record.localRotation.w;
  if (magnitudeSquared < 0.000001 || magnitudeSquared > 4) {
    return `${prefix}.localRotation must be a usable normalized quaternion.`;
  }
  return null;
}


export function validateHierarchyName(value, name, maximumLength) {
  if (typeof value !== "string" || value.length === 0 || value.length > maximumLength || value.trim().length === 0) {
    return `${name} must contain 1-${maximumLength} printable characters.`;
  }
  if (/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/u.test(value)) {
    return `${name} must contain 1-${maximumLength} printable characters.`;
  }
  return null;
}

// A UI object created in this Session: it exists only as this row, so every
// Editor must build it with a RectTransform (#1143).
export function isSessionCreatedUiRow(record) {
  return isLogicalHierarchyObjectId(record?.objectId) && carriesRectLayout(record);
}

// A Light created in this Session: an older Editor would build it as an
// empty GameObject (#1143).
export function isSessionCreatedLightRow(record) {
  return isLogicalHierarchyObjectId(record?.objectId) && LIGHT.carries(record);
}

// A saved Scene Light whose values changed in this Session: an Editor that
// cannot apply them would keep the saved ones (#1143).
export function isChangedSavedLightRow(record) {
  return !isLogicalHierarchyObjectId(record?.objectId) && record?.lightChanged === true && LIGHT.carries(record);
}

// A row whose Camera an older Editor would miss: a Camera created in this
// Session, or a saved one whose values changed here (#1143).
export function isSharedCameraRow(record) {
  return CAMERA.carries(record) && (isLogicalHierarchyObjectId(record?.objectId) || record?.cameraChanged === true);
}

export function isLogicalHierarchyObjectId(value) {
  return typeof value === "string" && LOGICAL_OBJECT_ID.test(value);
}

export function validateHierarchySeed(message, config) {
  const validationError =
    validateText(message.requestId, "requestId", 128) ??
    validateText(message.userId, "userId", 128) ??
    validateText(message.sceneId, "sceneId", 128);
  if (validationError) {
    return validationError;
  }
  if (!Number.isSafeInteger(message.baseRevision) || message.baseRevision < 0) {
    return "baseRevision must be a non-negative safe integer.";
  }
  if (!Array.isArray(message.objects)) {
    return "objects must be an array.";
  }
  if (message.objects.length > config.maxHierarchyObjects) {
    return "Hierarchy seed exceeds the configured object safety limit.";
  }

  const ids = new Set();
  for (let index = 0; index < message.objects.length; index += 1) {
    const record = message.objects[index];
    if (record === null || typeof record !== "object" || Array.isArray(record)) {
      return `objects[${index}] must be an object.`;
    }
    if (record.primitiveTemplate !== undefined && record.primitiveTemplate !== null && record.primitiveTemplate !== "")
      return `objects[${index}].primitiveTemplate is not allowed in a clean baseline seed.`;
    const prefix = `objects[${index}]`;
    const recordError =
      validateText(record.objectId, `${prefix}.objectId`, 512) ??
      validateHierarchyName(record.name, `${prefix}.name`, config.maxHierarchyNameLength) ??
      validateTextOrEmpty(record.parentObjectId, `${prefix}.parentObjectId`, 512) ??
      validateOptionalActiveState(record.activeState, `${prefix}.activeState`) ??
      validateOptionalObjectSettings(record, `${prefix}.`) ??
      validateComponentValues(record) ??
      validateTransformFields(record, prefix);
    if (recordError) {
      return recordError;
    }
    const objectId = record.objectId.trim();
    if (isLogicalHierarchyObjectId(objectId)) {
      return `${prefix}.objectId must use the saved-object identity in a clean baseline seed.`;
    }
    if (!Number.isSafeInteger(record.siblingIndex) || record.siblingIndex < 0) {
      return `${prefix}.siblingIndex must be a non-negative safe integer.`;
    }
    if (ids.has(objectId)) {
      return "Hierarchy seed contains a duplicate objectId.";
    }
    ids.add(objectId);
  }

  for (const record of message.objects) {
    const parentObjectId = record.parentObjectId.trim();
    if (parentObjectId && !ids.has(parentObjectId)) {
      return "Hierarchy seed contains a missing parent object.";
    }
    if (parentObjectId === record.objectId.trim()) {
      return "Hierarchy seed cannot parent an object to itself.";
    }
  }
  return null;
}

export function validateHierarchyOperation(message, config) {
  const validationError =
    validateText(message.requestId, "requestId", 128) ??
    validateText(message.operationId, "operationId", 128) ??
    validateText(message.userId, "userId", 128) ??
    validateText(message.sceneId, "sceneId", 128) ??
    validateText(message.objectId, "objectId", 512);
  if (validationError) {
    return validationError;
  }
  if (!HIERARCHY_OPERATION_KINDS.includes(message.kind)) {
    return "kind is not a supported Hierarchy operation.";
  }
  if (!Number.isSafeInteger(message.baseRevision) || message.baseRevision < 0) {
    return "baseRevision must be a non-negative safe integer.";
  }
  const reviewed = Object.hasOwn(message, "expectedHierarchyRevision");
  const carriesTransformRevision = Object.hasOwn(message, "expectedTransformRevision");
  if (reviewed &&
      (!["rename_object", "reparent_object", "reorder_sibling"].includes(message.kind) ||
       !Number.isSafeInteger(message.expectedHierarchyRevision) ||
       message.expectedHierarchyRevision < 0)) {
    return "expectedHierarchyRevision must be a non-negative safe integer on a supported reviewed Hierarchy operation.";
  }
  if (carriesTransformRevision !== (reviewed && message.kind === "reparent_object") ||
      (carriesTransformRevision &&
       (!Number.isSafeInteger(message.expectedTransformRevision) || message.expectedTransformRevision < 0))) {
    return "A reviewed reparent also requires a non-negative safe integer expectedTransformRevision.";
  }

  if (message.primitiveTemplate !== undefined && message.primitiveTemplate !== null && message.primitiveTemplate !== "" &&
      (message.kind !== "create_object" || !isPrimitiveTemplate(message.primitiveTemplate)))
    return "primitiveTemplate must be cube-v1, sphere-v1, capsule-v1, cylinder-v1, plane-v1 or quad-v1 on a create_object only.";
  if (validateOptionalActiveState(message.activeState, "activeState") ||
      (isHierarchyActiveState(message.activeState) && !["create_object", "set_active_state"].includes(message.kind)))
    return "activeState must be active or inactive, on a create_object or set_active_state only.";
  const settingsError = validateOptionalObjectSettings(message, "");
  if (settingsError) return settingsError;
  const layoutError = validateOptionalRectLayout(message);
  if (layoutError) return layoutError;
  if (carriesRectLayout(message) && !["create_object", "reparent_object"].includes(message.kind))
    return "rectLayout is allowed on a create_object or reparent_object only.";
  const valuesError = validateComponentValues(message);
  if (valuesError) return valuesError;
  // A plain new Light or Camera travels with its values. Any other value
  // follows the created object in its own operation.
  const plainCreate = message.kind === "create_object" && !carriesRectLayout(message) && !carriesPrefabPlacement(message) &&
    (message.primitiveTemplate === undefined || message.primitiveTemplate === null || message.primitiveTemplate === "");
  for (const value of COMPONENT_VALUES) {
    if (!value.carries(message) || message.kind === value.kind || (plainCreate && !value.anyRow)) continue;
    return value.anyRow ? `${value.field} is allowed on ${value.kind} only.`
      : `${value.field} is allowed on a plain create_object or ${value.kind} only.`;
  }
  const prefabError = validatePrefabPlacement(message, config);
  if (prefabError) return prefabError;
  if (tracksObjectSettings(message) && !["create_object", "set_object_settings"].includes(message.kind))
    return "tag, layer and staticFlags are allowed on a create_object or set_object_settings only.";
  if (message.componentEpoch !== undefined && message.componentEpoch !== null && message.componentEpoch !== "" &&
      (typeof message.componentEpoch !== "string" || message.componentEpoch.length > 128 ||
       validateText(message.componentEpoch,"componentEpoch",128) || message.componentEpoch !== message.componentEpoch.trim()))
    return "componentEpoch must be a canonical bounded epoch string.";
  switch (message.kind) {
    case "create_object": {
      if (!isLogicalHierarchyObjectId(message.objectId.trim())) {
        return "create_object requires a logical objectId in tf:<32 lowercase hex> format.";
      }
      return (
        validateHierarchyName(message.name, "name", config.maxHierarchyNameLength) ??
        validateTextOrEmpty(message.parentObjectId, "parentObjectId", 512) ??
        (!Number.isSafeInteger(message.siblingIndex) || message.siblingIndex < 0
          ? "siblingIndex must be a non-negative safe integer."
          : null) ??
        validateTransformFields(message, "create_object")
      );
    }
    case "rename_object":
      return validateHierarchyName(message.name, "name", config.maxHierarchyNameLength);
    case "reparent_object":
      return (
        validateTextOrEmpty(message.parentObjectId, "parentObjectId", 512) ??
        (!Number.isSafeInteger(message.siblingIndex) || message.siblingIndex < 0
          ? "siblingIndex must be a non-negative safe integer."
          : null) ??
        validateTransformFields(message, "reparent_object")
      );
    case "reorder_sibling": {
      if (!Number.isSafeInteger(message.siblingIndex) || message.siblingIndex < 0) {
        return "siblingIndex must be a non-negative safe integer.";
      }
      if (reviewed) {
        if (["localPosition", "localRotation", "localScale"].some(field => Object.hasOwn(message, field))) {
          return "A reviewed sibling reorder cannot include Transform fields.";
        }
        return validateTextOrEmpty(message.parentObjectId, "parentObjectId", 512) ??
          (message.parentObjectId === message.parentObjectId.trim() ? null : "parentObjectId must be canonical.");
      }
      return null;
    }
    case "delete_object":
      return null;
    case "set_active_state":
      return isHierarchyActiveState(message.activeState) ? null : "set_active_state requires activeState active or inactive.";
    case "set_object_settings":
      return isHierarchyObjectSettings(message) ? null : "set_object_settings requires tag, layer and staticFlags.";
    default: {
      const value = componentValueOfKind(message.kind);
      if (!value) return "Unsupported Hierarchy operation.";
      return value.carries(message) ? null : `${value.kind} requires ${value.field}.`;
    }
  }
}

export function hierarchyOperationFingerprint(message) {
  return JSON.stringify({
    messageType: "hierarchy_operation",
    operationId: message.operationId.trim(),
    userId: message.userId.trim(),
    sceneId: message.sceneId.trim(),
    objectId: message.objectId.trim(),
    kind: message.kind,
    baseRevision: message.baseRevision,
    ...(Object.hasOwn(message, "expectedHierarchyRevision")
      ? { expectedHierarchyRevision: message.expectedHierarchyRevision } : {}),
    ...(Object.hasOwn(message, "expectedTransformRevision")
      ? { expectedTransformRevision: message.expectedTransformRevision } : {}),
    name: typeof message.name === "string" ? message.name : "",
    parentObjectId: typeof message.parentObjectId === "string" ? message.parentObjectId.trim() : "",
    siblingIndex: Number.isSafeInteger(message.siblingIndex) ? message.siblingIndex : -1,
    localPosition: message.localPosition ? copyVector3(message.localPosition) : null,
    localRotation: message.localRotation ? copyQuaternion(message.localRotation) : null,
    localScale: message.localScale ? copyVector3(message.localScale) : null,
    ...rectLayoutFieldOf(message),
    ...componentValueFieldsOf(message),
    ...prefabPlacementFingerprintOf(message),
    ...(isPrimitiveTemplate(message.primitiveTemplate) ? {primitiveTemplate:message.primitiveTemplate} : {}),
    ...(typeof message.componentEpoch === "string" && message.componentEpoch ? {componentEpoch:message.componentEpoch} : {}),
    ...(isHierarchyActiveState(message.activeState) ? {activeState:message.activeState} : {}),
    ...objectSettingsOf(message),
  });
}

// What Editors are sent of a row: which Component values changed in this
// Session is the server's own bookkeeping (#1143).
function wireRecord(record) {
  return withoutComponentValueFields(cloneRecord(record));
}

export function differOnlyInPlace(left, right) {
  if (areSameApartFrom(left, right, PLACE_FIELDS)) return true;
  const inOnePlace = record => JSON.stringify({ ...wireRecord(record), siblingIndex: 0, hierarchyRevision: 0 });
  return inOnePlace(left) === inOnePlace(right);
}

const PLACE_FIELDS = new Set(["siblingIndex", "hierarchyRevision"]);

// Thousands of siblings are compared for one deletion in front of them.
function areSameApartFrom(left, right, exempt) {
  const names = Object.keys(left);
  if (names.length !== Object.keys(right).length) return false;
  for (const name of names) {
    const [one, other] = [left[name], right[name]];
    if (one === other || exempt?.has(name)) continue;
    if (typeof one !== "object" || typeof other !== "object" || one === null || other === null ||
        Array.isArray(one) !== Array.isArray(other) || !areSameApartFrom(one, other)) return false;
  }
  return true;
}

function projectHierarchySnapshot(session, requestId, timestamp, ordered,
    projectRecord = wireRecord, projectTombstone = cloneTombstone) {
  const sceneIds = Array.from(session.hierarchySceneIds ?? []);
  const objects = Array.from(session.hierarchyObjects.values(), record => projectRecord(record));
  const tombstones = Array.from(session.hierarchyTombstones.values(), record => projectTombstone(record));
  if (ordered) {
    sceneIds.sort((left, right) => left.localeCompare(right));
    objects.sort((left, right) =>
      left.sceneId.localeCompare(right.sceneId) ||
      left.parentObjectId.localeCompare(right.parentObjectId) ||
      left.siblingIndex - right.siblingIndex ||
      left.objectId.localeCompare(right.objectId));
    tombstones.sort((left, right) => left.deletedRevision - right.deletedRevision || left.objectId.localeCompare(right.objectId));
  }
  return {
    type: "hierarchy_snapshot",
    protocolVersion: 1,
    requestId,
    serverRevision: session.revision,
    sceneIds,
    objects,
    tombstones,
    serverTimestampUnixMs: timestamp,
  };
}

export function hierarchySnapshotMessage(session, requestId = "", timestamp = Date.now()) {
  return projectHierarchySnapshot(session, requestId, timestamp, true);
}

// The same snapshot as hierarchySnapshotMessage(session, "", 0), plus the
// server's own row bookkeeping, for a durable checkpoint: each object and tombstone is a deeply frozen copy, and the copy
// of a row that did not change is the one handed out last time (#1143).
const durableRows = new WeakMap();

export function durableHierarchySnapshot(session) {
  return projectHierarchySnapshot(session, "", 0, true,
    record => frozenProjection(durableRows, record, cloneRecord(record)),
    record => frozenProjection(durableRows, record, cloneTombstone(record)));
}

export function hierarchyExceedsSnapshotAdmission(session, maximumBytes) {
  // JSON array element order does not affect UTF-8 length. Use the same
  // projection and admission envelope but do not sort recovery-only fields.
  return hierarchySnapshotAdmissionByteLength(session) > maximumBytes;
}

// Measuring the whole Hierarchy snapshot serializes every object, which made
// each Transform update in a large Scene cost milliseconds (#1143). Hierarchy
// edits and seeds replace the objects Map and any changed tombstone Map,
// and Scene IDs are only ever added. The one edit made in place, a moved
// object's Transform, goes through setHierarchyRecordTransform, which adjusts
// the remembered length by the exact change in that record's JSON. Anything
// else means the remembered length is not used and the snapshot is measured
// again. The send boundary still measures the real message.
//
// A prepared edit or seed measures its proposed Hierarchy and leaves that
// length here, keyed by the proposed objects Map. The Map is private until the
// authority publishes it, so once the Session holds it with the same
// tombstones and Scene IDs, the length is adopted instead of measured again.
const hierarchyAdmissionMemo = new WeakMap();
const preparedAdmissionLengths = new WeakMap();

function admissionMemoMatches(memo, session) {
  return memo &&
    memo.objects === session.hierarchyObjects &&
    memo.tombstones === session.hierarchyTombstones &&
    memo.sceneIds === session.hierarchySceneIds &&
    memo.sceneIdCount === (session.hierarchySceneIds?.size ?? 0);
}

function currentHierarchyAdmissionMemo(session) {
  const memo = hierarchyAdmissionMemo.get(session);
  if (admissionMemoMatches(memo, session)) return memo;
  const prepared = session.hierarchyObjects ? preparedAdmissionLengths.get(session.hierarchyObjects) : undefined;
  if (!admissionMemoMatches(prepared, session)) return null;
  preparedAdmissionLengths.delete(session.hierarchyObjects);
  hierarchyAdmissionMemo.set(session, prepared);
  return prepared;
}

function rememberPreparedAdmissionLength(shadow, bytes) {
  preparedAdmissionLengths.set(shadow.hierarchyObjects, {
    objects: shadow.hierarchyObjects,
    tombstones: shadow.hierarchyTombstones,
    sceneIds: shadow.hierarchySceneIds,
    sceneIdCount: shadow.hierarchySceneIds?.size ?? 0,
    bytes,
  });
}

function jsonByteLength(value) {
  return Buffer.byteLength(JSON.stringify(value));
}

// The change in a JSON array's length when the entries under `keys` go from
// their values in `before` to those in `after`: each entry's own JSON plus
// the commas between entries. Every other entry is the same in both.
function projectedArrayByteDelta(before, after, keys, project) {
  let delta = 0;
  for (const key of keys) {
    const previous = before.get(key);
    const next = after.get(key);
    if (project === wireRecord && previous && next && areSameApartFrom(previous, next, PLACE_FIELDS)) {
      for (const name of PLACE_FIELDS) delta += String(next[name]).length - String(previous[name]).length;
      continue;
    }
    if (previous) delta -= jsonByteLength(project(previous));
    if (next) delta += jsonByteLength(project(next));
  }
  return delta + Math.max(0, after.size - 1) - Math.max(0, before.size - 1);
}

export function hierarchySnapshotAdmissionByteLength(session) {
  const memo = currentHierarchyAdmissionMemo(session);
  if (memo) return memo.bytes;
  const bytes = snapshotAdmissionByteLength(projectHierarchySnapshot(session, "", 0, false));
  hierarchyAdmissionMemo.set(session, {
    objects: session.hierarchyObjects,
    tombstones: session.hierarchyTombstones,
    sceneIds: session.hierarchySceneIds,
    sceneIdCount: session.hierarchySceneIds?.size ?? 0,
    bytes,
  });
  return bytes;
}

// The JSON of a record's Transform fields, and those that go with one, as
// projectHierarchySnapshot writes them.
// Every other field is the same before and after, so the change in this
// object's JSON is the change in the record's.
function recordTransformByteLength(record) {
  return Buffer.byteLength(JSON.stringify({
    localPosition: copyVector3(record.localPosition),
    localRotation: copyQuaternion(record.localRotation),
    localScale: copyVector3(record.localScale),
    ...rectLayoutFieldOf(record),
    ...prefabFieldsOf(record),
  }));
}

// Replaces the Transform of a record held in session.hierarchyObjects. The
// caller passes values already in stored form (copied, rotation normalized).
export function setHierarchyRecordTransform(session, record, transform) {
  const memo = currentHierarchyAdmissionMemo(session);
  const tracked = memo !== null && session.hierarchyObjects.get(objectKey(record.sceneId, record.objectId)) === record;
  const before = tracked ? recordTransformByteLength(record) : 0;
  record.localPosition = transform.localPosition;
  record.localRotation = transform.localRotation;
  record.localScale = transform.localScale;
  setRecordRectLayout(record, transform);
  if (tracked) memo.bytes += recordTransformByteLength(record) - before;
  else if (memo) hierarchyAdmissionMemo.delete(session);
}

export function hierarchySnapshotByteLength(session) {
  return Buffer.byteLength(JSON.stringify(hierarchySnapshotMessage(session)));
}

// Some valid request IDs contain code units JSON.stringify escapes as six
// ASCII bytes. Leave room for the largest wire envelope, even after a later
// edit in another subsystem grows the shared revision. Disk restore has its
// own checks so checkpoints written with the previous margin stay loadable.
export const SNAPSHOT_REQUEST_ID_HEADROOM_BYTES = 6 * 128;

// The exact number of wire bytes a snapshot message occupies, envelope, UTF-8
// expansions and requestId escapes included. Admission and the send boundary
// both compare this number with one budget (#658).
export function snapshotAdmissionByteLength(snapshot) {
  const envelope = {
    ...snapshot,
    requestId: "",
    serverRevision: Number.MAX_SAFE_INTEGER,
    serverTimestampUnixMs: Number.MAX_SAFE_INTEGER,
  };
  return Buffer.byteLength(JSON.stringify(envelope)) + SNAPSHOT_REQUEST_ID_HEADROOM_BYTES;
}

export function exceedsSnapshotAdmission(snapshot, maximumBytes) {
  return snapshotAdmissionByteLength(snapshot) > maximumBytes;
}

// Disk recovery loads a server-produced snapshot, including runtime logical
// identities. Client baseline seeds continue to require saved object IDs.
export function restoreHierarchyCheckpoint(snapshot, revision, config) {
  if (!snapshot || snapshot.type !== "hierarchy_snapshot" || snapshot.serverRevision !== revision ||
      !Array.isArray(snapshot.sceneIds) || !Array.isArray(snapshot.objects) || !Array.isArray(snapshot.tombstones) ||
      snapshot.objects.length > config.maxHierarchyObjects || snapshot.tombstones.length > config.maxHierarchyTombstones)
    throw new Error("Stored Hierarchy snapshot has the wrong revision or exceeds the configured limits.");

  const hierarchySceneIds = new Set();
  const hierarchyObjects = new Map();
  const hierarchyTombstones = new Map();
  const objectsByScene = new Map();
  const validId = (value, field, maximum) => validateText(value, field, maximum) === null && value === value.trim();
  for (const sceneId of snapshot.sceneIds) {
    if (!validId(sceneId, "sceneId", 128) || hierarchySceneIds.has(sceneId))
      throw new Error("Stored Hierarchy has an invalid or duplicate Scene identity.");
    hierarchySceneIds.add(sceneId);
  }

  const siblingCounts = new Map();
  for (const row of snapshot.objects) {
    if (!row || !hierarchySceneIds.has(row.sceneId) || !validId(row.objectId, "objectId", 512) ||
        validateHierarchyName(row.name, "name", config.maxHierarchyNameLength) ||
        validateTextOrEmpty(row.parentObjectId, "parentObjectId", 512) || row.parentObjectId !== row.parentObjectId.trim() ||
        validateTransformFields(row, "object") || !Number.isSafeInteger(row.siblingIndex) || row.siblingIndex < 0 ||
        !Number.isSafeInteger(row.createdRevision) || row.createdRevision < 0 ||
        !Number.isSafeInteger(row.hierarchyRevision) || row.hierarchyRevision < row.createdRevision || row.hierarchyRevision > revision ||
        (row.primitiveTemplate !== undefined && (!isPrimitiveTemplate(row.primitiveTemplate) || !isLogicalHierarchyObjectId(row.objectId))) ||
        (row.activeState !== undefined && !isHierarchyActiveState(row.activeState)) ||
        validateOptionalRectLayout(row) !== null || hasInvalidStoredPrefabFields(row) ||
        hasInvalidStoredComponentValues(row) ||
        ((row.tag !== undefined || row.layer !== undefined || row.staticFlags !== undefined) && !isHierarchyObjectSettings(row)) ||
        (row.objectSettingsChanged !== undefined && !hasSessionObjectSettingsChange(row)))
      throw new Error("Stored Hierarchy has an invalid object record.");
    const key = objectKey(row.sceneId, row.objectId);
    if (hierarchyObjects.has(key)) throw new Error("Stored Hierarchy has a duplicate object identity.");
    const parentKey = objectKey(row.sceneId, row.parentObjectId);
    const expectedIndex = siblingCounts.get(parentKey) ?? 0;
    if (row.siblingIndex !== expectedIndex) throw new Error("Stored Hierarchy has inconsistent sibling ordering.");
    siblingCounts.set(parentKey, expectedIndex + 1);
    hierarchyObjects.set(key, cloneRecord(row));
    if (!objectsByScene.has(row.sceneId)) objectsByScene.set(row.sceneId, new Map());
    objectsByScene.get(row.sceneId).set(key, row);
  }

  for (const [sceneId, sceneObjects] of objectsByScene) {
    const graphError = validateNoCyclesAndDepth(sceneObjects, sceneId, config.maxHierarchyDepth);
    if (graphError) throw new Error("Stored Hierarchy parent graph is invalid: " + graphError);
    for (const row of sceneObjects.values()) {
      if (row.prefabChildScale !== true && row.prefabChildActive !== true) continue;
      let root = sceneObjects.get(objectKey(sceneId, row.parentObjectId));
      while (root?.prefabPart === true) root = sceneObjects.get(objectKey(sceneId, root.parentObjectId));
      if (!root?.prefabAssetGuid || !root.prefabSourceOrderHash || row.createdRevision <= 0 ||
          root.createdRevision !== row.createdRevision)
        throw new Error(row.prefabChildScale === true ? "Stored Prefab child scale lacks its witnessed instance root." :
          "Stored Prefab child activation lacks its witnessed instance root.");
    }
  }
  for (const row of snapshot.tombstones) {
    if (!row || !hierarchySceneIds.has(row.sceneId) || !validId(row.objectId, "objectId", 512) ||
        !validId(row.deletedByUserId, "deletedByUserId", 128) || !Number.isSafeInteger(row.deletedRevision) ||
        row.deletedRevision < 1 || row.deletedRevision > revision || !Number.isSafeInteger(row.serverTimestampUnixMs) ||
        row.serverTimestampUnixMs < 0)
      throw new Error("Stored Hierarchy has an invalid tombstone record.");
    const key = objectKey(row.sceneId, row.objectId);
    if (hierarchyObjects.has(key) || hierarchyTombstones.has(key))
      throw new Error("Stored Hierarchy has a duplicate tombstone or a live object with the same identity.");
    hierarchyTombstones.set(key, cloneTombstone(row));
  }

  const result = {hierarchySceneIds, hierarchyObjects, hierarchyTombstones};
  const storedBytes = hierarchySnapshotByteLength({...result, revision});
  if (storedBytes > hierarchySnapshotBudget(config))
    throw new Error("Stored Hierarchy cannot fit the configured recovery response budget: " +
      `it needs a ${storedBytes}-byte snapshot message, above the ` +
      `${hierarchySnapshotBudget(config)}-byte effective limit.`);
  return result;
}

function normalizedSeedObjects(message) {
  const objects = new Map();
  for (const source of message.objects) {
    const record = {
      sceneId: message.sceneId.trim(),
      objectId: source.objectId.trim(),
      name: source.name,
      parentObjectId: source.parentObjectId.trim(),
      siblingIndex: source.siblingIndex,
      localPosition: copyVector3(source.localPosition),
      localRotation: normalizedQuaternion(source.localRotation),
      localScale: copyVector3(source.localScale),
      createdRevision: 0,
      hierarchyRevision: message.baseRevision,
      ...(isHierarchyActiveState(source.activeState) ? {activeState:source.activeState} : {}),
      ...objectSettingsOf(source),
      ...componentValueFieldsOf(source),
    };
    objects.set(objectKey(record.sceneId, record.objectId), record);
  }
  canonicalizeSceneSiblingOrder(objects, message.sceneId.trim());
  return objects;
}

// A seed carries no UI layout, and the same Scene seeded again is the same
// Hierarchy whatever layout its UI objects were given since. Component values are
// the same: an older Editor's seed of the same Scene carries none.
function sceneFingerprint(records, sceneId) {
  return JSON.stringify(
    sceneRecords(records, sceneId)
      .map(record => {
        const { hasRectLayout, rectLayout, ...rest } = cloneRecord(record);
        return withoutComponentValueFields(rest, { values: true });
      })
      .sort((left, right) => left.objectId.localeCompare(right.objectId)),
  );
}

// Each object's chain to its root is walked only as far as the first ancestor
// already measured, so a check costs one pass over the Scene rather than one
// walk to the root per object (#1143). Objects are visited in the same order
// and each gets the same verdict as a full walk, so the first error found is
// the same one.
const ON_CURRENT_WALK = -1;
const KEEPS_PARENT_GRAPH = new Set(["rename_object", "set_active_state", "set_object_settings", ...COMPONENT_VALUE_KINDS,
  "reorder_sibling", "delete_object"]);

const DEPTH_LIMIT_ERROR = "Hierarchy exceeds the configured maximum parent depth.";

// How deep an object under parentObjectId sits, counted the way a full pass
// counts it. The parent chain is part of an already checked graph, so the
// walk ends at a root; the limit still bounds it.
function depthUnder(objects, sceneId, parentObjectId, maximumDepth) {
  let depth = 0;
  for (let cursor = parentObjectId; cursor;) {
    depth += 1;
    if (depth > maximumDepth) return { error: DEPTH_LIMIT_ERROR };
    const parent = objects.get(objectKey(sceneId, cursor));
    if (!parent) return { error: "Hierarchy references a missing parent." };
    cursor = parent.parentObjectId;
  }
  return { depth };
}

// A moved subtree fitted the limit where it was, so it can only break it when
// its root lands deeper. Then its height decides, found from one pass over the
// Scene's parent links rather than a full graph check.
function movedSubtreeDepthError(objects, sceneId, objectId, depthBefore, maximumDepth) {
  const record = objects.get(objectKey(sceneId, objectId));
  const placed = depthUnder(objects, sceneId, record.parentObjectId, maximumDepth);
  if (placed.error || placed.depth <= depthBefore) return placed.error ?? null;
  const childrenByParent = new Map();
  for (const candidate of objects.values()) {
    if (candidate.sceneId !== sceneId || !candidate.parentObjectId) continue;
    const children = childrenByParent.get(candidate.parentObjectId);
    if (children) children.push(candidate.objectId);
    else childrenByParent.set(candidate.parentObjectId, [candidate.objectId]);
  }
  let level = [objectId];
  for (let depth = placed.depth; level.length > 0; depth += 1) {
    if (depth > maximumDepth) return DEPTH_LIMIT_ERROR;
    const below = [];
    for (const id of level) {
      const children = childrenByParent.get(id);
      if (children) below.push(...children);
    }
    level = below;
  }
  return null;
}

function validateNoCyclesAndDepth(objects, sceneId, maximumDepth) {
  const byId = new Map();
  for (const record of objects.values()) {
    if (record.sceneId === sceneId) byId.set(record.objectId, record);
  }
  // objectId -> parent links to its root, or ON_CURRENT_WALK while it is on
  // the chain being walked (a parent seen again on that chain is a cycle).
  const depthOf = new Map();
  const path = [];
  for (const record of byId.values()) {
    if (depthOf.has(record.objectId)) continue;
    path.length = 0;
    path.push(record.objectId);
    depthOf.set(record.objectId, ON_CURRENT_WALK);
    let parentObjectId = record.parentObjectId;
    let depth = 0;
    while (parentObjectId) {
      const measured = depthOf.get(parentObjectId);
      if (measured !== undefined && measured !== ON_CURRENT_WALK) {
        depth += 1 + measured;
        if (depth > maximumDepth) {
          return "Hierarchy exceeds the configured maximum parent depth.";
        }
        break;
      }
      depth += 1;
      if (depth > maximumDepth) {
        return "Hierarchy exceeds the configured maximum parent depth.";
      }
      if (measured === ON_CURRENT_WALK) {
        return "Hierarchy contains a parent cycle.";
      }
      const parent = byId.get(parentObjectId);
      if (!parent) {
        return "Hierarchy references a missing parent.";
      }
      path.push(parentObjectId);
      depthOf.set(parentObjectId, ON_CURRENT_WALK);
      parentObjectId = parent.parentObjectId;
    }
    for (let index = 0; index < path.length; index += 1) {
      depthOf.set(path[index], depth - index);
    }
  }
  return null;
}

export function prepareHierarchySeed(session, message, config, timestamp = Date.now()) {
  const sceneId = message.sceneId.trim();
  // A Scene this Session does not know yet has nothing newer to miss; moves
  // confirmed before it are put into its rows below.
  if (message.baseRevision > session.revision ||
      (message.baseRevision < session.revision && session.hierarchySceneIds?.has(sceneId))) {
    return {
      error: "hierarchy_seed_revision_conflict",
      reason: `Hierarchy seed baseRevision ${message.baseRevision} does not match server revision ${session.revision}.`,
    };
  }

  const incoming = normalizedSeedObjects(message);
  const graphError = validateNoCyclesAndDepth(incoming, sceneId, config.maxHierarchyDepth);
  if (graphError) {
    return { error: "invalid_hierarchy_seed", reason: graphError };
  }

  const existingCount = sceneRecords(session.hierarchyObjects, sceneId).length;
  const existingTombstones = Array.from(session.hierarchyTombstones.values())
    .some((record) => record.sceneId === sceneId);
  const sceneAlreadyAuthoritative = session.hierarchySceneIds?.has(sceneId) === true;
  if (sceneAlreadyAuthoritative || existingCount > 0 || existingTombstones) {
    const idempotent =
      !existingTombstones &&
      sceneFingerprint(session.hierarchyObjects, sceneId) === sceneFingerprint(incoming, sceneId);
    return idempotent
      ? { idempotent: true }
      : {
          error: "hierarchy_seed_conflict",
          reason: "This Scene already has a different authoritative Hierarchy state.",
        };
  }

  // A Transform-only Editor may already have confirmed Transform state for
  // objects of this Scene before any Hierarchy existed. The first seed must
  // not roll that back: confirmed authority state wins over the seeding
  // Editor's snapshot, so Hierarchy and Transform snapshots agree (#671).
  for (const [key, confirmed] of session.transforms ?? []) {
    if (confirmed.sceneId === sceneId && !incoming.has(key)) {
      return {
        error: "hierarchy_seed_conflict",
        reason: "The first Scene seed omits an object with a confirmed Transform. Reconcile the Scene before retrying.",
      };
    }
  }
  for (const [key, lock] of session.locks ?? []) {
    if (lock.sceneId === sceneId && lock.expiresAtUnixMs > timestamp && !incoming.has(key)) {
      return {
        error: "hierarchy_seed_conflict",
        reason: "The first Scene seed omits a locked object. Release its lock or include it before retrying.",
      };
    }
  }
  let reconciledCount = 0;
  for (const [key, record] of incoming) {
    const confirmed = session.transforms?.get(key);
    if (!confirmed) continue;
    record.localPosition = copyVector3(confirmed.localPosition);
    record.localRotation = copyQuaternion(confirmed.localRotation);
    record.localScale = copyVector3(confirmed.localScale);
    setRecordRectLayout(record, confirmed);
    reconciledCount += 1;
  }

  const nextObjects = new Map(session.hierarchyObjects);
  for (const [key, record] of incoming) {
    nextObjects.set(key, record);
  }
  if (nextObjects.size > config.maxHierarchyObjects) {
    return {
      error: "hierarchy_object_limit",
      reason: "The combined Session Hierarchy would exceed the configured object safety limit.",
    };
  }
  // The snapshot also lists this Scene once it is registered, including an
  // empty Scene with no objects.
  const shadow = {
    ...session,
    hierarchyObjects: nextObjects,
    hierarchySceneIds: new Set([...(session.hierarchySceneIds ?? []), sceneId]),
  };
  // Entry order does not change the length, so measure without sorting.
  let shadowBytes = snapshotAdmissionByteLength(projectHierarchySnapshot(shadow, "", 0, false));
  // A Scene that only such values push over the budget is shared without them,
  // as it was before rows could carry any. Each is shared once changed.
  if (shadowBytes > hierarchySnapshotBudget(config, session) &&
      Array.from(incoming.values()).some(record => ANY_ROW_VALUES.some(value => value.carries(record)))) {
    for (const record of incoming.values()) {
      for (const value of ANY_ROW_VALUES) {
        delete record[value.has];
        delete record[value.field];
      }
    }
    shadowBytes = snapshotAdmissionByteLength(projectHierarchySnapshot(shadow, "", 0, false));
  }
  if (shadowBytes > hierarchySnapshotBudget(config, session)) {
    return {
      error: "hierarchy_snapshot_size_limit",
      reason: hierarchyBudgetRefusal("The Hierarchy seed", shadowBytes, config, session),
    };
  }
  rememberPreparedAdmissionLength(shadow, shadowBytes);
  return { nextObjects, idempotent: false, reconciledCount };
}

function authoritativeObject(objects, sceneId, objectId) {
  return objects.get(objectKey(sceneId, objectId)) ?? null;
}

// Unity builds the inside of a Prefab instance from its asset. Its parts
// cannot move. Others can have an object of their own inside it only when
// every Editor tells it from the parts.
export function isPrefabStructureRow(record) {
  return Boolean(record) && (record.prefabPart === true || typeof record.prefabAssetGuid === "string");
}

function prefabStructureConflict(record) {
  return {
    conflict: "prefab_instance_structure",
    reason: "The inside of a shared Prefab instance follows its asset and cannot change this way.",
    authoritativeObject: record,
  };
}

function descendantsIncluding(objects, sceneId, rootObjectId) {
  const byParent = new Map();
  for (const record of sceneRecords(objects, sceneId)) {
    if (!byParent.has(record.parentObjectId)) {
      byParent.set(record.parentObjectId, []);
    }
    byParent.get(record.parentObjectId).push(record.objectId);
  }
  const result = [];
  const pending = [rootObjectId];
  while (pending.length > 0) {
    const objectId = pending.shift();
    result.push(objectId);
    for (const child of byParent.get(objectId) ?? []) {
      pending.push(child);
    }
  }
  return result;
}

function wouldCreateCycle(objects, sceneId, objectId, parentObjectId) {
  let cursor = parentObjectId;
  const visited = new Set();
  while (cursor) {
    if (cursor === objectId) {
      return true;
    }
    if (visited.has(cursor)) {
      return true;
    }
    visited.add(cursor);
    const parent = authoritativeObject(objects, sceneId, cursor);
    if (!parent) {
      return false;
    }
    cursor = parent.parentObjectId;
  }
  return false;
}

function changedRecords(objects, changedKeys) {
  return Array.from(changedKeys)
    .map((key) => objects.get(key))
    .filter(Boolean)
    .map(wireRecord)
    .sort((left, right) =>
      left.parentObjectId.localeCompare(right.parentObjectId) ||
      left.siblingIndex - right.siblingIndex ||
      left.objectId.localeCompare(right.objectId));
}

/** The edits that change which objects exist or how they are parented and ordered. */
const HIERARCHY_STRUCTURE_KINDS = Object.freeze(new Set(["create_object", "delete_object", "reparent_object", "reorder_sibling"]));

const changesLength = edits => Array.isArray(edits) &&
  edits.some(edit => !edit.whole && edit.values.some(value => value.path.endsWith(".Array.size")));
// Adding or removing a Component says anew what all of its type have.
const replacesValues = (edits, current) => Array.isArray(edits) &&
  edits.some(edit => edit.whole && current?.some(known => known.type === edit.type));

// The Session revision also advances for every confirmed Transform, so while
// someone drags an object an Editor is always a few revisions behind. An edit
// is stale only when something it depends on changed since: the object itself,
// for a structural edit the children it is placed among or deletes, and for a
// move under another parent, whose message carries a pose, the object's own
// Transform. Otherwise a long paste kept a teammate from creating or moving
// anything until it ended. A shared primitive's Collider is checked where that
// transaction is prepared.
function hasSeenWhatItEdits(session, message, key, ownRevisions) {
  const seen = message.baseRevision;
  if (seen === session.revision) return true;
  const target = session.hierarchyObjects.get(key);
  // Each value it carries stands for itself, and the last writer has it. The elements of a
  // list that someone made longer or shorter stand for that list as it was.
  if (componentValueOfKind(message.kind)?.combine)
    return seen < session.revision && !(target?.hierarchyRevision > seen &&
      (changesLength(message.componentEdits) || replacesValues(message.componentEdits, target.componentEdits)));
  if (seen > session.revision) return false;
  // Moving or deleting one of several gives those behind it another place. What a teammate did to that
  // list before was news to the first of them already, and its name is not what a move or a deletion depends on.
  if (target?.hierarchyRevision > seen &&
      !((message.kind === "reparent_object" || message.kind === "delete_object") && ownRevisions?.has(target.hierarchyRevision))) return false;
  if (!HIERARCHY_STRUCTURE_KINDS.has(message.kind)) return true;
  // An instance whose Prefab changed is deleted and made again, as its Editor has it. A value that a
  // teammate changed in it just before has to be there first.
  if (message.kind === "delete_object" && target) {
    const objects = session.hierarchyObjects;
    const sceneId = message.sceneId.trim();
    for (const id of descendantsIncluding(objects, sceneId, message.objectId.trim())) {
      const revision = objects.get(objectKey(sceneId, id))?.hierarchyRevision;
      if (revision > seen && !ownRevisions?.has(revision)) return false;
    }
  }
  if (!hasSeenChildrenItEdits(session, message, seen, target, ownRevisions)) return false;
  return message.kind !== "reparent_object" || (session.transforms?.get(key)?.serverRevision ?? 0) <= seen;
}

// What the sender itself changed just before, in the same frame, is no news to it.
function hasSeenChildrenItEdits(session, message, seen, target, own) {
  // Unknown after a restore or for a Session built elsewhere: assume just now.
  if ((session.hierarchyStructureRevision ?? session.revision) <= seen) return true;
  const objects = session.hierarchyObjects;
  const sceneId = message.sceneId.trim();
  const unchanged = parentId => {
    const changed = session.hierarchyChildrenRevisions?.get(objectKey(sceneId, parentId)) ??
      session.hierarchyChildrenKnownSince ?? session.revision;
    return changed <= seen || own?.has(changed) === true;
  };
  if (message.kind === "create_object" || message.kind === "reparent_object") {
    // A parent deleted since, or moved under this object, is news to the
    // sender: it applies that first and then looks at its own edit again.
    const parentId = message.parentObjectId.trim();
    if (parentId && !authoritativeObject(objects, sceneId, parentId)) return false;
    if (!unchanged(parentId)) return false;
    if (message.kind === "create_object") return true;
    return Boolean(target) && unchanged(target.parentObjectId) &&
      !wouldCreateCycle(objects, sceneId, message.objectId.trim(), parentId);
  }
  if (!target) return false;
  // Its own place in the list does not matter to a delete, what is in it does.
  if (message.kind === "delete_object") return descendantsIncluding(objects, sceneId, message.objectId.trim()).every(unchanged);
  return unchanged(target.parentObjectId);
}

/** Remembers which lists of children a committed structural edit changed. */
export function noteHierarchyStructureChange(session, kind, sceneId, prepared) {
  if (!HIERARCHY_STRUCTURE_KINDS.has(kind)) return;
  session.hierarchyStructureRevision = prepared.serverRevision;
  session.hierarchyChildrenRevisions ??= new Map();
  for (const parentId of prepared.affectedParentIds)
    session.hierarchyChildrenRevisions.set(objectKey(sceneId, parentId), prepared.serverRevision);
  for (const deletedId of prepared.deletedObjectIds)
    session.hierarchyChildrenRevisions.delete(objectKey(sceneId, deletedId));
}

export function prepareHierarchyOperation(
  session,
  message,
  state,
  config,
  targetLockedByOther,
  timestamp = Date.now(),
  ownRevisions = undefined,
) {
  const sceneId = message.sceneId.trim();
  const objectId = message.objectId.trim();
  if (session.hierarchySceneIds && !session.hierarchySceneIds.has(sceneId)) {
    return {
      conflict: "hierarchy_scene_unseeded",
      reason: "The Scene has no authoritative Hierarchy baseline yet.",
      authoritativeObject: null,
    };
  }
  const key = objectKey(sceneId, objectId);
  const operationRevision = session.revision + 1;
  // The proposed Hierarchy shares every record this edit leaves alone with the
  // current one, and copies a record before its first change, so an edit
  // costs what it touches rather than a copy of the whole Scene (#1143).
  // Records are only ever changed in place through that copy here and through
  // setHierarchyRecordTransform on the published Hierarchy; tombstones are
  // only ever replaced.
  const nextObjects = new Map(session.hierarchyObjects);
  // Only a delete or a lowered retention limit can change the tombstone
  // Map. Copy it before either write; ordinary edits share it read-only.
  const tombstoneLimit = config.maxHierarchyTombstones;
  let nextTombstones = message.kind === "delete_object" || session.hierarchyTombstones.size > tombstoneLimit
    ? new Map(session.hierarchyTombstones)
    : session.hierarchyTombstones;
  const copiedKeys = new Set();
  const writable = (recordKey) => {
    if (!copiedKeys.has(recordKey)) {
      nextObjects.set(recordKey, cloneRecord(nextObjects.get(recordKey)));
      copiedKeys.add(recordKey);
    }
    return nextObjects.get(recordKey);
  };
  const changedKeys = new Set();
  let deletedObjectIds = [];
  const affectedParentIds = new Set();
  let transformState = null;
  let reparentedFromDepth = 0;

  if (!hasSeenWhatItEdits(session, message, key, ownRevisions)) {
    return {
      conflict: "stale_revision",
      reason: `baseRevision ${message.baseRevision} does not match server revision ${session.revision}.`,
      authoritativeObject: authoritativeObject(nextObjects, sceneId, objectId),
    };
  }

  const existing = nextObjects.has(key) ? writable(key) : null;
  const tombstone = nextTombstones.get(key);
  if (message.kind !== "create_object" && !existing) {
    return {
      conflict: tombstone ? "object_deleted" : "missing_object",
      reason: tombstone ? "The object was already deleted." : "The object does not exist in the authoritative Hierarchy.",
      authoritativeObject: null,
    };
  }

  if (message.kind !== "create_object" && targetLockedByOther) {
    return {
      conflict: "locked_by_other_user",
      reason: "The Hierarchy target is locked by another connection.",
      authoritativeObject: existing,
    };
  }

  switch (message.kind) {
    case "create_object": {
      if (existing || tombstone) {
        return {
          conflict: tombstone ? "object_id_tombstoned" : "object_exists",
          reason: tombstone
            ? "The logical objectId is tombstoned and cannot be reused in this Session."
            : "The objectId already exists.",
          authoritativeObject: existing,
        };
      }
      const parts = carriesPrefabPlacement(message) ? prefabParts(message) : [];
      const scaledParts = new Set(message.prefabChildScaleIds ?? []);
      const activeParts = new Set(message.prefabChildActiveIds ?? []);
      if (nextObjects.size + parts.length >= config.maxHierarchyObjects) {
        return { conflict: "hierarchy_object_limit", reason: "The Hierarchy object safety limit was reached." };
      }
      const parentObjectId = message.parentObjectId.trim();
      const parentRecord = parentObjectId ? authoritativeObject(nextObjects, sceneId, parentObjectId) : null;
      if (parentObjectId && !parentRecord) {
        return { conflict: "missing_parent", reason: "The requested parent does not exist." };
      }
      if (state.supportsPrefabOverrides !== true && isPrefabStructureRow(parentRecord)) return prefabStructureConflict(parentRecord);
      for (const part of parts) {
        const partKey = objectKey(sceneId, part.objectId);
        if (nextObjects.has(partKey) || nextTombstones.has(partKey)) {
          return {
            conflict: nextTombstones.has(partKey) ? "object_id_tombstoned" : "object_exists",
            reason: "A part of the Prefab instance reuses an existing or deleted objectId.",
            authoritativeObject: null,
          };
        }
      }
      const record = {
        sceneId,
        objectId,
        name: message.name,
        parentObjectId,
        siblingIndex: 0,
        localPosition: copyVector3(message.localPosition),
        localRotation: normalizedQuaternion(message.localRotation),
        localScale: copyVector3(message.localScale),
        ...rectLayoutFieldOf(message),
        ...componentValueFieldsOf(message),
        createdRevision: operationRevision,
        hierarchyRevision: operationRevision,
        ...(isPrimitiveTemplate(message.primitiveTemplate) ? {primitiveTemplate:message.primitiveTemplate} : {}),
        ...(isHierarchyActiveState(message.activeState) ? {activeState:message.activeState} : {}),
        ...objectSettingsOf(message),
        ...(hasNonDefaultObjectSettings(message) ? {objectSettingsChanged: true} : {}),
        ...(carriesPrefabPlacement(message) ? prefabFieldsOf(message) : {}),
      };
      nextObjects.set(key, record);
      copiedKeys.add(key);
      changedKeys.add(key);
      affectedParentIds.add(parentObjectId);
      insertAtCanonicalIndex(nextObjects, record, message.siblingIndex, operationRevision, changedKeys, writable);
      transformState = cloneRecord(record);
      // The Prefab asset defines these objects, so they keep the asset's
      // order under parents that are themselves new (validated above).
      for (const part of parts) {
        const partRecord = {
          sceneId,
          objectId: part.objectId,
          name: part.name,
          parentObjectId: part.parentObjectId,
          siblingIndex: part.siblingIndex,
          localPosition: copyVector3(part.localPosition),
          localRotation: normalizedQuaternion(part.localRotation),
          localScale: copyVector3(part.localScale),
          ...rectLayoutFieldOf(part),
          prefabPart: true,
          ...(scaledParts.has(part.objectId) ? { prefabChildScale: true } : {}),
          ...(activeParts.has(part.objectId) ? { prefabChildActive: true } : {}),
          createdRevision: operationRevision,
          hierarchyRevision: operationRevision,
          ...(isHierarchyActiveState(part.activeState) ? {activeState:part.activeState} : {}),
          ...objectSettingsOf(part),
          ...(hasNonDefaultObjectSettings(part) ? {objectSettingsChanged: true} : {}),
        };
        const partKey = objectKey(sceneId, part.objectId);
        nextObjects.set(partKey, partRecord);
        copiedKeys.add(partKey);
        changedKeys.add(partKey);
        const depthError = depthUnder(nextObjects, sceneId, part.parentObjectId, config.maxHierarchyDepth).error;
        if (depthError) return { conflict: "invalid_hierarchy", reason: depthError, authoritativeObject: null };
      }
      break;
    }
    case "delete_object": {
      if (existing.prefabPart === true) {
        const after = state.supportsPrefabOverrides === true &&
          prefabRemovedAfter(existing, id => authoritativeObject(nextObjects, sceneId, id), id => childrenOf(nextObjects, sceneId, id));
        if (!after) return prefabStructureConflict(existing);
        const rootKey = objectKey(sceneId, after.root.objectId);
        const root = writable(rootKey);
        root.prefabRemoved = after.removed;
        root.hierarchyRevision = operationRevision;
        changedKeys.add(rootKey);
      }
      const oldParent = existing.parentObjectId;
      affectedParentIds.add(oldParent);
      deletedObjectIds = descendantsIncluding(nextObjects, sceneId, objectId);
      // Eviction takes the oldest Map entry. Within this revision, use the
      // same ID order as a restored checkpoint, without changing the subtree
      // order sent to Editors or used for releasing locks.
      for (const deletedObjectId of deletedObjectIds.toSorted((left, right) => left.localeCompare(right))) {
        const deletedKey = objectKey(sceneId, deletedObjectId);
        nextObjects.delete(deletedKey);
        nextTombstones.delete(deletedKey);
        nextTombstones.set(deletedKey, {
          sceneId,
          objectId: deletedObjectId,
          deletedRevision: operationRevision,
          deletedByUserId: state.userId,
          serverTimestampUnixMs: timestamp,
        });
      }
      const siblings = childrenOf(nextObjects, sceneId, oldParent);
      assignSiblingOrder(
        nextObjects,
        sceneId,
        oldParent,
        siblings.map((record) => record.objectId),
        operationRevision,
        changedKeys,
        writable,
      );
      break;
    }
    case "rename_object":
      existing.name = message.name;
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      break;
    case "reparent_object": {
      const parentObjectId = message.parentObjectId.trim();
      const parentRecord = parentObjectId ? authoritativeObject(nextObjects, sceneId, parentObjectId) : null;
      if (parentObjectId && !parentRecord) {
        return { conflict: "missing_parent", reason: "The requested parent does not exist." };
      }
      if (existing.prefabPart === true) return prefabStructureConflict(existing);
      if (state.supportsPrefabOverrides !== true && isPrefabStructureRow(parentRecord)) return prefabStructureConflict(parentRecord);
      if (wouldCreateCycle(nextObjects, sceneId, objectId, parentObjectId)) {
        return { conflict: "parent_cycle", reason: "The requested parent would create a Hierarchy cycle." };
      }
      const oldParent = existing.parentObjectId;
      reparentedFromDepth = depthUnder(nextObjects, sceneId, oldParent, config.maxHierarchyDepth).depth;
      if (Object.hasOwn(message, "expectedHierarchyRevision") &&
          (oldParent === parentObjectId || message.siblingIndex > childrenOf(nextObjects, sceneId, parentObjectId, objectId).length)) {
        return {
          conflict: "hierarchy_recovery_conflict",
          reason: "The reviewed parent and sibling index must describe an exact move to a different parent.",
          authoritativeObject: existing,
        };
      }
      existing.parentObjectId = parentObjectId;
      existing.localPosition = copyVector3(message.localPosition);
      existing.localRotation = normalizedQuaternion(message.localRotation);
      existing.localScale = copyVector3(message.localScale);
      setRecordRectLayout(existing, message);
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      affectedParentIds.add(oldParent);
      affectedParentIds.add(parentObjectId);
      const oldSiblings = childrenOf(nextObjects, sceneId, oldParent, objectId);
      assignSiblingOrder(
        nextObjects,
        sceneId,
        oldParent,
        oldSiblings.map((record) => record.objectId),
        operationRevision,
        changedKeys,
        writable,
      );
      insertAtCanonicalIndex(nextObjects, existing, message.siblingIndex, operationRevision, changedKeys, writable);
      transformState = cloneRecord(existing);
      break;
    }
    case "set_active_state":
      existing.activeState = message.activeState;
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      break;
    case "set_object_settings":
      Object.assign(existing, objectSettingsOf(message), {objectSettingsChanged: true});
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      break;
    case "reorder_sibling": {
      if (existing.prefabPart === true) return prefabStructureConflict(existing);
      if (Object.hasOwn(message, "expectedHierarchyRevision") &&
          (message.siblingIndex === existing.siblingIndex ||
           message.siblingIndex > childrenOf(nextObjects, sceneId, existing.parentObjectId, objectId).length)) {
        return {
          conflict: "hierarchy_recovery_conflict",
          reason: "The reviewed sibling index must describe an exact move within the current parent.",
          authoritativeObject: existing,
        };
      }
      affectedParentIds.add(existing.parentObjectId);
      insertAtCanonicalIndex(nextObjects, existing, message.siblingIndex, operationRevision, changedKeys, writable);
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      break;
    }
    default: {
      const value = componentValueOfKind(message.kind);
      if (!value) return { conflict: "unsupported_operation", reason: "Unsupported Hierarchy operation." };
      // Only a row that carries a Light or Camera can change it: one this
      // Session created, or a saved one a capable Editor seeded (#1143). Other
      // values can be new to a row: a shared primitive gets its first Material
      // from its template, and any object can gain a Component.
      if (!value.anyRow && !value.carries(existing)) {
        return { conflict: `hierarchy_${value.field}_not_shared`,
          reason: `This object has no shared ${value.label} values.`, authoritativeObject: existing };
      }
      const values = value.fieldOf(message);
      if (value.combine) {
        const combined = value.combine(existing[value.field], message[value.field]);
        if (typeof combined === "string") return { conflict: `hierarchy_${combined}`,
          reason: combined.endsWith("_limit") ? `This object has too many changed ${value.anyRow.words} to share.`
            : `The ${value.anyRow.words} were sent for an object that has changed since.`,
          authoritativeObject: session.hierarchyObjects.get(key) };
        values[value.field] = combined;
      }
      Object.assign(existing, values, {[value.changed]: true});
      if (value.combine) dropReplacedValues(existing, message[value.field]);
      existing.hierarchyRevision = operationRevision;
      changedKeys.add(key);
      break;
    }
  }

  // A refusal from here on comes after the edit changed its copy of the
  // target, so it reports the committed row the client must restore.
  const committedObject = session.hierarchyObjects.get(key) ?? null;
  // The current Hierarchy's graph was checked when it was seeded, restored
  // or edited, so an edit can only break it through the links it changes.
  // A rename, active state, settings or sibling move changes none. A delete
  // removes an object with every descendant, so no remaining object points at
  // a removed one. A new object has no children and its parent exists, so
  // only its own depth can exceed the limit. A reparent, which moves a
  // whole subtree, was already refused above if it made a cycle, so only the
  // subtree's new depth is left to check.
  let graphError = null;
  if (message.kind === "create_object") {
    graphError = depthUnder(nextObjects, sceneId, message.parentObjectId.trim(), config.maxHierarchyDepth).error ?? null;
  } else if (message.kind === "reparent_object") {
    graphError = movedSubtreeDepthError(nextObjects, sceneId, objectId, reparentedFromDepth, config.maxHierarchyDepth);
  } else if (!KEEPS_PARENT_GRAPH.has(message.kind)) {
    graphError = validateNoCyclesAndDepth(nextObjects, sceneId, config.maxHierarchyDepth);
  }
  if (graphError) {
    return { conflict: "invalid_hierarchy", reason: graphError, authoritativeObject: committedObject };
  }
  // Only Session-created logical IDs may age out. A saved ID's deletion is
  // required to reconcile a late Editor's signed baseline. Acknowledging the
  // next deletion and forgetting a prior saved ID leaves that baseline with
  // an unexplained object. If the configured budget cannot hold both, retain
  // the committed history and refuse this edit, not the next Editor's join.
  const evictedTombstoneKeys = [];
  for (const [tombstoneKey, record] of nextTombstones) {
    if (nextTombstones.size <= tombstoneLimit) break;
    if (!isLogicalHierarchyObjectId(record.objectId)) continue;
    nextTombstones.delete(tombstoneKey);
    evictedTombstoneKeys.push(tombstoneKey);
  }
  if (nextTombstones.size > tombstoneLimit) {
    return {
      conflict: "hierarchy_tombstone_limit",
      reason: `This edit needs ${nextTombstones.size} saved deletion records, above the configured ${tombstoneLimit}-record limit. ` +
        "Existing shared deletions were preserved. Review and preserve current work before publishing a new Project baseline.",
      authoritativeObject: committedObject,
    };
  }

  // Re-serializing every object made each edit in a large Scene cost
  // milliseconds (#1143). Only the entries this edit touched can differ, and
  // the revision is not part of the measured envelope, so add their change
  // to the current length.
  const deletedKeys = deletedObjectIds.map((deletedObjectId) => objectKey(sceneId, deletedObjectId));
  let shadowBytes = hierarchySnapshotAdmissionByteLength(session) +
    projectedArrayByteDelta(session.hierarchyObjects, nextObjects,
      new Set([key, ...changedKeys, ...deletedKeys]), wireRecord) +
    projectedArrayByteDelta(session.hierarchyTombstones, nextTombstones,
      new Set([...deletedKeys, ...evictedTombstoneKeys]), cloneTombstone);
  // What was made in this Session and deleted again is in no Scene file, so
  // its oldest records make room before anyone's edit is refused (#1143).
  const budget = hierarchySnapshotBudget(config, session);
  if (shadowBytes > budget) {
    const kept = new Map(nextTombstones);
    let bytes = shadowBytes;
    for (const [tombstoneKey, record] of nextTombstones) {
      if (bytes <= budget * 0.95) break;
      if (!isLogicalHierarchyObjectId(record.objectId) || deletedKeys.includes(tombstoneKey)) continue;
      kept.delete(tombstoneKey);
      bytes -= jsonByteLength(cloneTombstone(record)) + (kept.size > 0 ? 1 : 0);
    }
    if (bytes <= budget) [nextTombstones, shadowBytes] = [kept, bytes];
  }
  if (shadowBytes > budget) {
    return {
      conflict: "hierarchy_snapshot_size_limit",
      reason: hierarchyBudgetRefusal("This edit", shadowBytes, config, session),
      authoritativeObject: committedObject,
    };
  }
  rememberPreparedAdmissionLength({
    ...session,
    hierarchyObjects: nextObjects,
    hierarchyTombstones: nextTombstones,
    revision: operationRevision,
  }, shadowBytes);

  const result = {
    nextObjects,
    nextTombstones,
    serverRevision: operationRevision,
    changedObjects: changedRecords(nextObjects, changedKeys),
    deletedObjectIds,
    affectedParentIds: Array.from(affectedParentIds),
    transformState,
  };
  preparedOperations.set(result,{session,baseRevision:session.revision,nextObjects,nextTombstones});
  return result;
}

export function objectKeyForHierarchy(sceneId, objectId) {
  return objectKey(sceneId, objectId);
}

export function hierarchyRecordForTransform(record, operationId, userId, baseRevision, serverRevision, timestamp = Date.now()) {
  if (!record) {
    return null;
  }
  return {
    type: "transform_applied",
    protocolVersion: 1,
    requestId: "",
    operationId,
    userId,
    sceneId: record.sceneId,
    objectId: record.objectId,
    baseRevision,
    serverRevision,
    localPosition: copyVector3(record.localPosition),
    localRotation: copyQuaternion(record.localRotation),
    localScale: copyVector3(record.localScale),
    ...rectLayoutFieldOf(record),
    serverTimestampUnixMs: timestamp,
  };
}
