// The single server-side description of the Collider types TeamForge shares:
// their exact serialized properties, value kinds, sign rules, defaults and
// the numeric limit. Admission, the live property ledger, structure changes
// and the signed saved-Scene comparison all read it, so they cannot drift.
//
// The limit is not a resource budget. Unity's Inspector warns about float
// precision once a value passes 100,000 units, so values past that are
// treated as invalid input rather than ordinary authoring. The upstream
// property foundation independently caps any value at 1,000,000.
export const COLLIDER_VALUE_LIMIT = 100_000;

const property = (path, kind, initial, nonnegative = false, minimum = 0, maximum = 0) =>
  Object.freeze({ path, kind, nonnegative, initial: kind === "vector3" ? Object.freeze(initial) : initial,
    ...(kind === "int32" ? { minimum, maximum } : {}) });

export const COLLIDER_TYPES = Object.freeze({
  "UnityEngine.BoxCollider": Object.freeze([
    property("m_IsTrigger", "boolean", false),
    property("m_Center", "vector3", { x: 0, y: 0, z: 0 }),
    property("m_Size", "vector3", { x: 1, y: 1, z: 1 }, true),
  ]),
  "UnityEngine.SphereCollider": Object.freeze([
    property("m_IsTrigger", "boolean", false),
    property("m_Center", "vector3", { x: 0, y: 0, z: 0 }),
    property("m_Radius", "float", 0.5, true),
  ]),
  // The initial capsule is the one Unity fits to its built-in Capsule and
  // Cylinder meshes (2 units tall, radius 0.5, along Y). m_Direction is the
  // capsule axis: 0 = X, 1 = Y, 2 = Z.
  "UnityEngine.CapsuleCollider": Object.freeze([
    property("m_IsTrigger", "boolean", false),
    property("m_Center", "vector3", { x: 0, y: 0, z: 0 }),
    property("m_Radius", "float", 0.5, true),
    property("m_Height", "float", 2, true),
    property("m_Direction", "int32", 1, true, 0, 2),
  ]),
});

// Unity's saved-Scene YAML class ID and document root for each type.
export const COLLIDER_YAML = Object.freeze({
  "UnityEngine.BoxCollider": Object.freeze({ classId: 65, root: "BoxCollider:" }),
  "UnityEngine.SphereCollider": Object.freeze({ classId: 135, root: "SphereCollider:" }),
  "UnityEngine.CapsuleCollider": Object.freeze({ classId: 136, root: "CapsuleCollider:" }),
});

export const MAX_COLLIDERS = 512;
export const MAX_COLLIDER_PROPERTIES = MAX_COLLIDERS *
  Math.max(...Object.values(COLLIDER_TYPES).map(properties => properties.length));

export const COLLIDER_TYPE_NAMES = Object.freeze(Object.keys(COLLIDER_TYPES));

export function colliderProperty(typeName, path) {
  return Object.hasOwn(COLLIDER_TYPES, typeName)
    ? COLLIDER_TYPES[typeName].find(entry => entry.path === path) ?? null : null;
}

export function colliderNumberInRange(value, nonnegative = false) {
  return typeof value === "number" && Number.isFinite(value) &&
    value >= (nonnegative ? 0 : -COLLIDER_VALUE_LIMIT) && value <= COLLIDER_VALUE_LIMIT;
}

// True only for an allowlisted property with the exact kind and an in-range value.
export function colliderValueInRange(typeName, path, kind, value) {
  const entry = colliderProperty(typeName, path);
  if (!entry || entry.kind !== kind) return false;
  if (kind === "boolean") return typeof value === "boolean";
  if (kind === "float") return colliderNumberInRange(value, entry.nonnegative);
  if (kind === "int32") return Number.isInteger(value) && value >= entry.minimum && value <= entry.maximum;
  return value !== null && typeof value === "object" && !Array.isArray(value) &&
    [value.x, value.y, value.z].every(axis => colliderNumberInRange(axis, entry.nonnegative));
}

// A fresh policy each call: the transaction pins its own copy when seeded.
export function colliderPropertyPolicy() {
  return { maxProperties: MAX_COLLIDER_PROPERTIES, allowedProperties: new Map(COLLIDER_TYPE_NAMES.map(typeName => [typeName,
    new Map(COLLIDER_TYPES[typeName].map(entry => [entry.path,
      entry.kind === "boolean" ? { kind: "boolean" }
        : entry.kind === "int32" ? { kind: "int32", minimum: entry.minimum, maximum: entry.maximum }
        : entry.kind === "vector3" ? { kind: "vector3", maximumAbsolute: COLLIDER_VALUE_LIMIT }
          : { kind: entry.kind, minimum: entry.nonnegative ? 0 : -COLLIDER_VALUE_LIMIT, maximum: COLLIDER_VALUE_LIMIT }]))])) };
}
