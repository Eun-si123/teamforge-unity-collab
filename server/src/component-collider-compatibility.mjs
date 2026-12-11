import { PRIMITIVE_TEMPLATE_TYPES } from "./hierarchy-model.mjs";

const EXTENDED_COLLIDER_TYPE = "UnityEngine.CapsuleCollider";

export function primitiveRequiresExtendedCollider(template) {
  return typeof template === "string" && PRIMITIVE_TEMPLATE_TYPES[template] === EXTENDED_COLLIDER_TYPE;
}

// Only call on trusted, validated rows from the live ledger or the restored
// checkpoint. A deleted Collider still contributes a typed catalog row.
export function requiresExtendedColliderRows({ components = [], properties = [], tombstones = [] } = {}) {
  for (const rows of [components, tombstones, properties]) {
    for (const row of rows) if (row.typeName === EXTENDED_COLLIDER_TYPE) return true;
  }
  return false;
}
