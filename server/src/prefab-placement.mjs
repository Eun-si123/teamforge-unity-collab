import { carriesRectLayout, validateOptionalRectLayout } from "./rect-transform-layout.mjs";
import {
  isLogicalHierarchyObjectId,
  isPrimitiveTemplate,
  validateHierarchyName,
  validateOptionalActiveState,
  validateOptionalObjectSettings,
  validateTransformFields,
} from "./hierarchy-model.mjs";

// The signed Scene alone cannot detect local edits to a Prefab asset.
// Preserve the sender's ordered source identities independently of names.
const SOURCE_ORDER = /^[0-9a-f]{64}$/u;
const PREFAB_ASSET_GUID = /^[0-9a-f]{32}$/u;
const PART_FIELDS = new Set([
  "objectId", "name", "parentObjectId", "siblingIndex", "localPosition", "localRotation", "localScale",
  "activeState", "tag", "layer", "staticFlags", "hasRectLayout", "rectLayout",
]);

// Which objects of its asset an instance no longer has (#1143): each by its
// place in the asset, as child indices from the root, such as "0/2".
const ASSET_PATH = /^(?:0|[1-9][0-9]{0,4})(?:\/(?:0|[1-9][0-9]{0,4}))*$/u;

function validRemovedPaths(value, maximum) {
  if (!Array.isArray(value) || value.length === 0 || value.length > maximum ||
      !value.every(path => typeof path === "string" && path.length <= 1024 && ASSET_PATH.test(path))) return false;
  const paths = new Set(value);
  // What goes with a removed object is not listed again.
  return paths.size === value.length && value.every(path => {
    for (let end = path.lastIndexOf("/"); end > 0; end = path.lastIndexOf("/", end - 1))
      if (paths.has(path.slice(0, end))) return false;
    return true;
  });
}

function validSourceOrder(value) {
  return typeof value === "string" && SOURCE_ORDER.test(value);
}

export function isPrefabAssetGuid(value) {
  return typeof value === "string" && PREFAB_ASSET_GUID.test(value);
}

/** True when a message places a Prefab instance. Unity writes "" when it does not. */
export function carriesPrefabPlacement(message) {
  return typeof message?.prefabAssetGuid === "string" && message.prefabAssetGuid !== "";
}

function prefabParts(message) {
  return Array.isArray(message.prefabParts) ? message.prefabParts : [];
}

/** The first reason a message's optional Prefab placement is wrong, or null. */
export function validatePrefabPlacement(message, config) {
  const listsParts = message.prefabParts !== undefined && message.prefabParts !== null &&
    !(Array.isArray(message.prefabParts) && message.prefabParts.length === 0);
  if (!carriesPrefabPlacement(message)) {
    if (message.prefabSourceOrderHash !== undefined) return "prefabSourceOrderHash requires prefabAssetGuid.";
    if (message.prefabRemoved !== undefined) return "prefabRemoved requires prefabAssetGuid.";
    // A deletion says so when the object is inside an instance, which the
    // server does not know of one that was saved in the Scene.
    if (message.prefabOverrides !== undefined && !(message.prefabOverrides === true && message.kind === "delete_object"))
      return "prefabOverrides must be true, with prefabAssetGuid or on a delete_object.";
    if (message.prefabChildActiveIds !== undefined) return "prefabChildActiveIds requires prefabAssetGuid.";
    if (message.prefabChildScaleIds !== undefined) return "prefabChildScaleIds requires prefabAssetGuid.";
    if (message.prefabAssetGuid !== undefined && message.prefabAssetGuid !== null && message.prefabAssetGuid !== "")
      return "prefabAssetGuid must be a string.";
    return listsParts ? "prefabParts requires prefabAssetGuid." : null;
  }
  if (message.kind !== "create_object") return "prefabAssetGuid is allowed on a create_object only.";
  if (!isPrefabAssetGuid(message.prefabAssetGuid)) return "prefabAssetGuid must be 32 lowercase hexadecimal characters.";
  if (isPrimitiveTemplate(message.primitiveTemplate)) return "A Prefab instance cannot also be a primitive template.";
  if (message.prefabParts !== undefined && message.prefabParts !== null && !Array.isArray(message.prefabParts))
    return "prefabParts must be an array.";
  const parts = prefabParts(message);
  if (message.prefabSourceOrderHash !== undefined &&
      (!(parts.length || message.prefabRemoved !== undefined) || !validSourceOrder(message.prefabSourceOrderHash)))
    return "prefabSourceOrderHash requires parts and 64 lowercase hexadecimal characters.";
  if (message.prefabOverrides !== undefined && message.prefabOverrides !== true) return "prefabOverrides must be true when present.";
  if (message.prefabRemoved !== undefined && (message.prefabOverrides !== true || !validSourceOrder(message.prefabSourceOrderHash) ||
      !validRemovedPaths(message.prefabRemoved, config.maxHierarchyObjects)))
    return "prefabRemoved requires prefabOverrides, a source-order witness and distinct places in the asset.";
  if (parts.length >= config.maxHierarchyObjects) return "The Prefab instance exceeds the Hierarchy object safety limit.";
  const rootId = message.objectId.trim();
  const ids = new Set([rootId]);
  const childCounts = new Map([[rootId, 0]]);
  for (let index = 0; index < parts.length; index += 1) {
    const part = parts[index];
    const prefix = `prefabParts[${index}]`;
    if (part === null || typeof part !== "object" || Array.isArray(part)) return `${prefix} must be an object.`;
    const unknown = Object.keys(part).find(key => !PART_FIELDS.has(key));
    if (unknown) return `${prefix}.${unknown} is not a Prefab part field.`;
    if (!isLogicalHierarchyObjectId(part.objectId) || ids.has(part.objectId))
      return `${prefix}.objectId must be a new logical objectId in tf:<32 lowercase hex> format.`;
    if (typeof part.parentObjectId !== "string" || !ids.has(part.parentObjectId))
      return `${prefix}.parentObjectId must be the instance root or an earlier part.`;
    if (part.siblingIndex !== childCounts.get(part.parentObjectId))
      return `${prefix}.siblingIndex must follow the earlier parts of the same parent.`;
    const error = validateHierarchyName(part.name, `${prefix}.name`, config.maxHierarchyNameLength) ??
      validateTransformFields(part, prefix) ??
      validateOptionalActiveState(part.activeState, `${prefix}.activeState`) ??
      validateOptionalObjectSettings(part, `${prefix}.`) ??
      validateOptionalRectLayout(part);
    if (error) return error;
    ids.add(part.objectId);
    childCounts.set(part.parentObjectId, part.siblingIndex + 1);
    childCounts.set(part.objectId, 0);
  }
  if (message.prefabChildScaleIds !== undefined) {
    const marked = message.prefabChildScaleIds;
    if (!validSourceOrder(message.prefabSourceOrderHash) || !Array.isArray(marked) || !marked.length ||
        marked.length > parts.length || new Set(marked).size !== marked.length)
      return "prefabChildScaleIds requires unique Prefab parts and a source-order witness.";
    const selected = new Set(marked);
    const canonical = parts.filter(part => selected.has(part.objectId));
    if (canonical.length !== marked.length || canonical.some((part, index) =>
      part.objectId !== marked[index] || carriesRectLayout(part)))
      return "prefabChildScaleIds must name non-RectTransform parts in their source order.";
  }
  if (message.prefabChildActiveIds !== undefined) {
    const ids = message.prefabChildActiveIds;
    // One authored child checkbox per initial placement for this bounded feature.
    if (!validSourceOrder(message.prefabSourceOrderHash) || !Array.isArray(ids) || ids.length !== 1 ||
        !parts.some(part => part.objectId === ids[0] && !carriesRectLayout(part) &&
          (part.activeState === "active" || part.activeState === "inactive")))
      return "prefabChildActiveIds requires one ordinary Prefab part, explicit active state and a source-order witness.";
  }
  return null;
}

/** The Prefab placement in a message's identity, spread-ready. */
export function prefabPlacementFingerprintOf(message) {
  if (!carriesPrefabPlacement(message)) return message.prefabOverrides === true ? { prefabOverrides: true } : {};
  return {
    ...prefabFieldsOf(message),
    ...(message.prefabOverrides === true ? { prefabOverrides: true } : {}),
    ...(message.prefabChildScaleIds !== undefined ? { prefabChildScaleIds: [...message.prefabChildScaleIds] } : {}),
    ...(message.prefabChildActiveIds !== undefined ? { prefabChildActiveIds: [...message.prefabChildActiveIds] } : {}),
    prefabParts: prefabParts(message).map(part => Object.fromEntries(
      [...PART_FIELDS].filter(field => Object.hasOwn(part, field)).map(field => [field, part[field]]))),
  };
}

/** The Prefab fields of a stored row, spread-ready. */
export function prefabFieldsOf(record) {
  if (isPrefabAssetGuid(record?.prefabAssetGuid)) return {
    prefabAssetGuid: record.prefabAssetGuid,
    ...(record.prefabSourceOrderHash !== undefined ? { prefabSourceOrderHash: record.prefabSourceOrderHash } : {}),
    ...(record.prefabRemoved !== undefined ? { prefabRemoved: [...record.prefabRemoved] } : {}),
  };
  if (record?.prefabPart !== true) return {};
  // The marks are of an ordinary Transform. A part that someone gave a UI
  // Component since has a layout instead, and no Editor takes both (#1143).
  const ordinary = !carriesRectLayout(record);
  return { prefabPart: true,
    ...(ordinary && record.prefabChildScale === true ? { prefabChildScale: true } : {}),
    ...(ordinary && record.prefabChildActive === true ? { prefabChildActive: true } : {}) };
}

/**
 * What an instance no longer has once this part is gone too. `recordOf` finds
 * a row by its objectId, `childrenOf` the rows under one. Null when the part
 * has no instance that says so.
 */
export function prefabRemovedAfter(part, recordOf, childrenOf) {
  const ancestry = [];
  let root = part;
  while (root?.prefabPart === true) {
    ancestry.unshift(root);
    root = recordOf(root.parentObjectId);
  }
  if (!isPrefabAssetGuid(root?.prefabAssetGuid) || !validSourceOrder(root.prefabSourceOrderHash)) return null;
  const removed = root.prefabRemoved ?? [];
  let path = "";
  for (const record of ancestry) {
    // The rows count what is left and what someone added; the asset has all its own.
    const gone = removed.filter(other => other.startsWith(path) && !other.includes("/", path.length))
      .map(other => Number(other.slice(path.length))).sort((left, right) => left - right);
    let index = childrenOf(record.parentObjectId)
      .filter(row => row.prefabPart === true && row.siblingIndex < record.siblingIndex).length;
    for (const other of gone) if (other <= index) index += 1;
    path += `${index}/`;
  }
  return { root, removed: [...removed.filter(other => !other.startsWith(path)), path.slice(0, -1)].sort() };
}

/** A row that belongs to a Prefab instance placed in this Session. */
export function isSessionPrefabRow(record) {
  return isLogicalHierarchyObjectId(record?.objectId) &&
    (isPrefabAssetGuid(record.prefabAssetGuid) || record.prefabPart === true);
}

/** True when a stored row's Prefab fields are malformed. */
export function hasInvalidStoredPrefabFields(row) {
  if (row.prefabSourceOrderHash !== undefined &&
      (!validSourceOrder(row.prefabSourceOrderHash) || row.prefabAssetGuid === undefined)) return true;
  if (row.prefabAssetGuid !== undefined && (!isPrefabAssetGuid(row.prefabAssetGuid) || !isLogicalHierarchyObjectId(row.objectId)))
    return true;
  if (row.prefabRemoved !== undefined &&
      (row.prefabSourceOrderHash === undefined || !validRemovedPaths(row.prefabRemoved, Number.MAX_SAFE_INTEGER))) return true;
  if (row.prefabChildScale !== undefined && (row.prefabChildScale !== true || row.prefabPart !== true || carriesRectLayout(row))) return true;
  if (row.prefabChildActive !== undefined && (row.prefabChildActive !== true || row.prefabPart !== true || carriesRectLayout(row) ||
      (row.activeState !== "active" && row.activeState !== "inactive"))) return true;
  if (row.prefabPart !== undefined && (row.prefabPart !== true || !isLogicalHierarchyObjectId(row.objectId) ||
      row.prefabAssetGuid !== undefined)) return true;
  return false;
}

export { prefabParts };
