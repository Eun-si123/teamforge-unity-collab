// Pure, narrow saved-Unity-text Scene value comparator used at signed Collider admission.
// No filesystem, networking, native Unity Editor, authority, or writes here.
// Reject unsupported YAML rather than treating unknown Scene fields as values.
import { COLLIDER_TYPES, COLLIDER_VALUE_LIMIT, COLLIDER_YAML, MAX_COLLIDERS } from "./component-collider-contract.mjs";

const MAX_YAML_BYTES = 16 * 1024 * 1024;
const MAX_DOCS = 65_536;
const TYPE_BY_CLASS = new Map(Object.entries(COLLIDER_YAML).map(([typeName, yaml]) => [yaml.classId, typeName]));
const isColliderClass = classId => TYPE_BY_CLASS.has(classId);
const HEADER = /^--- !u!([0-9]{1,10}) &(-?[1-9][0-9]{0,19})$/u;
const COMPONENT = /^  - component: \{fileID: (-?[1-9][0-9]{0,19})\}$/u;
const REF = /^\{fileID: (-?[1-9][0-9]{0,19})\}$/u;
const NUMBER = /^-?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$/u;
const VECTOR = /^\{x: ([^,}]{1,32}), y: ([^,}]{1,32}), z: ([^,}]{1,32})\}$/u;
const GUID = /^[0-9a-f]{32}$/u;
const GLOBAL = /^GlobalObjectId_V1-2-([0-9a-f]{32})-([1-9][0-9]{0,19})-0$/u;

function rejected(reason) {
  return Object.freeze({ error: "wp6_serialized_collider_values_mismatch", reason });
}
function localId(value) {
  if (typeof value !== "string" || !/^-?[1-9][0-9]{0,19}$/u.test(value)) return null;
  const id = BigInt(value);
  return id < -(1n << 63n) || id >= (1n << 63n) || id === 0n
    ? null : BigInt.asUintN(64, id).toString();
}
function globalId(text, sceneGuid) {
  const m = typeof text === "string" ? GLOBAL.exec(text) : null;
  if (!m || m[1] !== sceneGuid) return null;
  const id = BigInt(m[2]);
  return id > 0n && id <= (1n << 64n) - 1n && id.toString() === m[2]
    ? m[2] : null;
}
function finiteFloat(text, nonnegative = false) {
  if (typeof text !== "string" || text.length > 32 || !NUMBER.test(text)) return null;
  const n = Number(text);
  if (!Number.isFinite(n) || n < (nonnegative ? 0 : -COLLIDER_VALUE_LIMIT) || n > COLLIDER_VALUE_LIMIT) return null;
  const f = Math.fround(n);
  return Number.isFinite(f) ? f : null;
}
function sameScalar(actual, wanted) {
  return Number.isFinite(wanted) && Math.fround(wanted) === actual &&
    wanted >= -COLLIDER_VALUE_LIMIT && wanted <= COLLIDER_VALUE_LIMIT;
}
function vector(text, nonnegative = false) {
  const m = typeof text === "string" ? VECTOR.exec(text) : null;
  if (!m) return null;
  const values = m.slice(1).map(t => finiteFloat(t, nonnegative));
  return values.every(v => v !== null) ? values : null;
}
function exactReference(doc, field) {
  const m = REF.exec(doc.fields.get(field) ?? "");
  return m ? localId(m[1]) : null;
}
function plainMapRecord(value) {
  return value && typeof value === "object" && !Array.isArray(value) &&
    (Object.getPrototypeOf(value) === Object.prototype ||
      Object.getPrototypeOf(value) === null);
}

export function inspectSerializedColliderSceneValues({
  sceneBytes, sceneGuid, identityBaseline, propertySnapshot, allowEmpty = false,
} = {}) {
  if (!Buffer.isBuffer(sceneBytes) || sceneBytes.length === 0 ||
      sceneBytes.length > MAX_YAML_BYTES || !GUID.test(sceneGuid ?? "") ||
      sceneGuid === "00000000000000000000000000000000" ||
      !Array.isArray(identityBaseline?.records) ||
      !Array.isArray(propertySnapshot?.properties) ||
      (!allowEmpty && identityBaseline.records.length < 1) ||
      identityBaseline.records.length > MAX_COLLIDERS ||
      !identityBaseline.records.every(row => Object.hasOwn(COLLIDER_TYPES, row?.typeName)) ||
      propertySnapshot.properties.length !== identityBaseline.records.reduce(
        (total, row) => total + COLLIDER_TYPES[row.typeName].length, 0))
    return rejected("Requires a bounded, complete Scene Collider observation and signed-source byte input.");

  let yaml;
  try { yaml = new TextDecoder("utf-8", { fatal: true }).decode(sceneBytes); }
  catch { return rejected("Scene content is not strict UTF-8 text."); }
  if (/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/u.test(yaml))
    return rejected("Scene YAML contains unsupported binary control characters.");
  // Read one line at a time rather than String.split. MAX_YAML_BYTES bounds
  // the work, and a 16 MiB file of bare newlines never becomes millions of
  // retained strings. A 131,072-line cap used to stand here instead; it
  // refused ordinary Scenes of about 1,200 to 1,400 rendered objects, which
  // the Unity Editor witness (no line cap) accepts (#1143).
  let cursor = 0;
  function readLine() {
    if (cursor > yaml.length) return null;
    let end = yaml.indexOf("\n", cursor);
    const last = end < 0;
    if (last) end = yaml.length;
    const line = yaml.slice(cursor, !last && yaml[end - 1] === "\r" ? end - 1 : end);
    cursor = end + 1;
    return line;
  }
  if (readLine() !== "%YAML 1.1" || readLine() !== "%TAG !u! tag:unity3d.com,2011:")
    return rejected("Scene must use the supported Unity text serialization header.");

  const seenIds = new Set(), owners = new Map(), colliders = new Map();
  let current = null, count = 0;
  function finish() {
    if (!current) return true;
    if (current.classId !== 1 && !isColliderClass(current.classId))
      return true;
    if (current.fields.get("m_CorrespondingSourceObject") !== "{fileID: 0}" ||
        current.fields.get("m_PrefabInstance") !== "{fileID: 0}" ||
        current.fields.get("m_PrefabAsset") !== "{fileID: 0}") return false;
    if (current.classId === 1) {
      if (current.root !== "GameObject:" || owners.has(current.id)) return false;
      owners.set(current.id, current);
      return true;
    }
    if (current.root !== COLLIDER_YAML[TYPE_BY_CLASS.get(current.classId)].root ||
        colliders.size >= MAX_COLLIDERS || colliders.has(current.id)) return false;
    colliders.set(current.id, current);
    return true;
  }
  for (let line = readLine(); line !== null; line = readLine()) {
    if (line.length > 16_384)
      return rejected("Unity Scene YAML exceeds the per-line length budget.");
    if (line.startsWith("---")) {
      if (!finish() || ++count > MAX_DOCS)
        return rejected("Scene has unsupported, duplicated or too many YAML documents.");
      const m = HEADER.exec(line);
      const id = m ? localId(m[2]) : null;
      const classId = m ? Number(m[1]) : 0;
      if (!id || !Number.isSafeInteger(classId) || classId < 1 ||
          classId === 1001 || seenIds.has(id))
        return rejected("Scene has invalid, duplicated or Prefab-backed YAML document IDs.");
      seenIds.add(id);
      current = { id, classId, root: null, fields: new Map(), refs: new Set(),
        sawComponents: false };
      continue;
    }
    if (!current) {
      if (line.length) return rejected("Scene has content outside its Unity YAML documents.");
      continue;
    }
    if (current.classId !== 1 && !isColliderClass(current.classId)) continue;
    if (current.root === null) {
      current.root = line;
      continue;
    }
    if (line.startsWith("  m_Component:")) {
      if (current.classId !== 1 || current.sawComponents || line !== "  m_Component:")
        return rejected("GameObject Component references are ambiguous.");
      current.sawComponents = true;
      continue;
    }
    if (current.classId === 1 && current.sawComponents &&
        line.startsWith("  - component:")) {
      const m = COMPONENT.exec(line);
      const reference = m ? localId(m[1]) : null;
      if (!reference || current.refs.has(reference))
        return rejected("GameObject has malformed or duplicate Component references.");
      current.refs.add(reference);
      continue;
    }
    if (line.startsWith("  m_")) {
      const colon = line.indexOf(":", 2);
      if (colon <= 2 || (colon < line.length - 1 && line[colon + 1] !== " "))
        return rejected("Scene property has unsupported serialized structure.");
      const name = line.slice(2, colon);
      if (current.fields.has(name))
        return rejected("Scene contains duplicate serialized property fields.");
      current.fields.set(name, colon === line.length - 1 ? "" : line.slice(colon + 2));
    }
  }
  if (!finish() || count < 1)
    return rejected("Scene has an invalid final YAML document.");

  const expected = new Map();
  for (const row of identityBaseline.records) {
    const componentId = globalId(row.componentId, sceneGuid);
    const ownerId = globalId(row.objectId, sceneGuid);
    if (!componentId || !ownerId || componentId === ownerId ||
        expected.has(componentId) || !Object.hasOwn(COLLIDER_TYPES, row.typeName))
      return rejected("Approved Collider identity cannot map to exact saved Scene local IDs.");
    expected.set(componentId, { ownerId, type: row.typeName, properties: new Map() });
  }
  for (const row of propertySnapshot.properties) {
    const componentId = globalId(row.componentId, sceneGuid);
    const ownerId = globalId(row.objectId, sceneGuid);
    const candidate = expected.get(componentId);
    if (!candidate || candidate.ownerId !== ownerId || candidate.type !== row.typeName ||
        candidate.properties.has(row.propertyPath) ||
        !COLLIDER_TYPES[candidate.type].some(entry => entry.path === row.propertyPath))
      return rejected("Approved property has a missing, repeated or mismatched Collider identity.");
    candidate.properties.set(row.propertyPath, row);
  }
  if (expected.size !== colliders.size)
    return rejected("Signed Unity Scene Collider documents differ from approved complete set.");

  // Every supported Collider reference must occur under its actual owner.
  // Finding the correct owner's reference alone misses an additional forged
  // reference in another GameObject's m_Component list.
  for (const [ownerId, owner] of owners) {
    for (const componentId of owner.refs) {
      if (colliders.has(componentId) && expected.get(componentId)?.ownerId !== ownerId)
        return rejected("A supported Collider is also referenced by a foreign GameObject.");
    }
  }

  for (const [id, collider] of colliders) {
    const wanted = expected.get(id);
    const owner = wanted && owners.get(wanted.ownerId);
    if (!wanted || !owner || !owner.sawComponents || !owner.refs.has(id) ||
        collider.classId !== COLLIDER_YAML[wanted.type].classId ||
        exactReference(collider, "m_GameObject") !== wanted.ownerId ||
        wanted.properties.size !== COLLIDER_TYPES[wanted.type].length)
      return rejected("Signed Collider is missing, owned by another GameObject or has wrong type.");

    const trigger = wanted.properties.get("m_IsTrigger");
    const center = wanted.properties.get("m_Center");
    const extent = wanted.properties.get(wanted.type === "UnityEngine.BoxCollider" ? "m_Size" : "m_Radius");
    const serializedTrigger = collider.fields.get("m_IsTrigger");
    if (trigger?.valueKind !== "boolean" || typeof trigger.value !== "boolean" ||
        !["0", "1"].includes(serializedTrigger) ||
        (serializedTrigger === "1") !== trigger.value ||
        center?.valueKind !== "vector3" || !plainMapRecord(center.value))
      return rejected("Signed Collider trigger or center type differs.");
    const v = vector(collider.fields.get("m_Center"));
    if (!v || !["x","y","z"].every((axis,i) => sameScalar(v[i], center.value[axis])))
      return rejected("Signed Collider center does not match Publisher-approved values.");
    if (wanted.type === "UnityEngine.BoxCollider") {
      if (extent?.valueKind !== "vector3" || !plainMapRecord(extent.value))
        return rejected("Signed BoxCollider size kind is invalid.");
      const size = vector(collider.fields.get("m_Size"), true);
      if (!size || !["x","y","z"].every((axis,i) =>
        sameScalar(size[i], extent.value[axis]) && extent.value[axis] >= 0))
        return rejected("Signed BoxCollider size differs.");
    } else {
      const radius = finiteFloat(collider.fields.get("m_Radius"), true);
      if (extent?.valueKind !== "float" || radius === null ||
          !sameScalar(radius, extent.value) || extent.value < 0)
        return rejected("Signed Collider radius differs.");
    }
    if (wanted.type === "UnityEngine.CapsuleCollider") {
      const height = wanted.properties.get("m_Height");
      const direction = wanted.properties.get("m_Direction");
      const savedHeight = finiteFloat(collider.fields.get("m_Height"), true);
      const savedDirection = collider.fields.get("m_Direction");
      if (height?.valueKind !== "float" || savedHeight === null ||
          !sameScalar(savedHeight, height.value) || height.value < 0)
        return rejected("Signed CapsuleCollider height differs.");
      if (direction?.valueKind !== "int32" || !["0", "1", "2"].includes(savedDirection) ||
          Number(savedDirection) !== direction.value)
        return rejected("Signed CapsuleCollider direction differs.");
    }
  }
  return Object.freeze({
    status: "signed_text_scene_colliders_equal_to_publisher_observation_offline",
    sceneId: sceneGuid,
    componentCount: expected.size,
    propertyCount: propertySnapshot.properties.length,
    savedOwnerIds: Object.freeze([...owners.keys()].map(id => `GlobalObjectId_V1-2-${sceneGuid}-${id}-0`).sort()),
    editorApplyVerified: false,
    networkWriteAuthorized: false,
  });
}
