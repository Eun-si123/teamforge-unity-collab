import { CAMERA } from "./camera-settings.mjs";
import { ANY_ROW_VALUES } from "./component-values.mjs";
import { hasNonDefaultObjectSettings, isPrefabStructureRow, objectKeyForHierarchy } from "./hierarchy-model.mjs";
import { LIGHT } from "./light-settings.mjs";
import { carriesPrefabPlacement, prefabParts } from "./prefab-placement.mjs";
import { carriesRectLayout } from "./rect-transform-layout.mjs";

// What an Editor has to have negotiated for a change of the Hierarchy, and every
// other Editor in the Session too: one without it would keep the old value or
// build something else, and nobody would know. So the change is refused instead.

const isCreate = message => message.kind === "create_object";
const placedParts = message => carriesPrefabPlacement(message) ? prefabParts(message) : [];

export function hasLegacyHierarchyPeer(session, connection, capability) {
  for (const member of session.members.values()) {
    if (member.connectionId !== connection.connectionId &&
        member.supportsHierarchySync && !member[capability]) return true;
  }
  return false;
}

/** Whether this changes which objects a Prefab instance has, beside its root. */
export function changesPrefabInstance(session, connection, message, existing) {
  return message.prefabOverrides === true ||
    (message.kind === "delete_object" && existing?.prefabPart === true) ||
    ((isCreate(message) || message.kind === "reparent_object") && connection.supportsPrefabOverrides === true &&
      isPrefabStructureRow(session.hierarchyObjects.get(objectKeyForHierarchy(message.sceneId.trim(), message.parentObjectId?.trim() ?? ""))));
}

// In the order they are looked at. `needs` is what the sender itself has to have
// negotiated, and `capability` what everyone else has to.
const RULES = Object.freeze([
  { applies: message => message.kind === "set_active_state" || message.activeState === "inactive" ||
      placedParts(message).some(part => part.activeState === "inactive"),
    needs: [], capability: "supportsHierarchyActiveState",
    peerCode: "hierarchy_active_state_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply GameObject active state. Update TeamForge there first." },
  // Saved Scene seeds and new objects on the defaults are values that Editor already has.
  { applies: message => message.kind === "set_object_settings" ||
      (isCreate(message) && [message, ...placedParts(message)].some(hasNonDefaultObjectSettings)),
    needs: [], capability: "supportsHierarchyObjectSettings",
    peerCode: "hierarchy_object_settings_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply GameObject Tag, Layer or Static changes. Update TeamForge there first." },
  { applies: message => isCreate(message) && carriesRectLayout(message), capability: "supportsRectTransformCreate",
    code: "rect_transform_create_not_negotiated", detail: "Creating a UI object requires the negotiated RectTransform create capability.",
    peerCode: "hierarchy_rect_transform_create_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot create UI objects yet. Update TeamForge there first." },
  { applies: message => message.kind === LIGHT.kind, capability: "supportsLightEdit",
    code: "light_edit_not_negotiated", detail: "Changing a shared Light requires the negotiated Light edit capability.",
    peerCode: "hierarchy_light_edit_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply Light changes yet. Update TeamForge there first." },
  { applies: message => isCreate(message) && LIGHT.carries(message), capability: "supportsLightCreate",
    code: "light_create_not_negotiated", detail: "Creating a Light requires the negotiated Light create capability.",
    peerCode: "hierarchy_light_create_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot create Lights yet. Update TeamForge there first." },
  { applies: message => message.kind === CAMERA.kind || (isCreate(message) && CAMERA.carries(message)),
    capability: "supportsCamera",
    code: "camera_not_negotiated", detail: "Creating or changing a shared Camera requires the negotiated Camera capability.",
    peerCode: "hierarchy_camera_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot apply Cameras yet. Update TeamForge there first." },
  ...ANY_ROW_VALUES.map(value => ({ applies: message => message.kind === value.kind, capability: value.anyRow.capability,
    code: `${value.anyRow.code}_not_negotiated`,
    detail: `Changing ${value.anyRow.words} on a shared object requires the negotiated ${value.label} capability.`,
    peerCode: `hierarchy_${value.anyRow.code}_peer_unsupported`,
    peerDetail: `Another Editor in this Session cannot apply changed ${value.anyRow.words} yet. Update TeamForge there first.` })),
  { applies: carriesPrefabPlacement, capability: "supportsPrefabInstanceCreate",
    code: "prefab_instance_create_not_negotiated", detail: "Placing a Prefab instance requires the negotiated Prefab instance capability.",
    peerCode: "hierarchy_prefab_instance_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot place Prefab instances yet. Update TeamForge there first." },
  { applies: message => message.prefabChildScaleIds !== undefined, capability: "supportsPrefabChildScale",
    code: "prefab_child_scale_not_negotiated", detail: "Prefab child scales require negotiated support.",
    peerCode: "hierarchy_prefab_child_scale_peer_unsupported",
    peerDetail: "Another Editor cannot apply a placed Prefab child scale. Update TeamForge there first." },
  { applies: message => message.prefabChildActiveIds !== undefined, capability: "supportsPrefabChildActive",
    needs: ["supportsPrefabChildActive", "supportsPrefabChildScale", "supportsHierarchyActiveState"],
    code: "prefab_child_active_not_negotiated", detail: "Prefab child activation requires negotiated support.",
    peerCode: "hierarchy_prefab_child_active_peer_unsupported",
    peerDetail: "Another Editor cannot apply a placed Prefab child checkbox. Update TeamForge there first." },
  { applies: (message, isInstanceChange) => isInstanceChange, capability: "supportsPrefabOverrides",
    needs: message => message.prefabOverrides === true ? ["supportsPrefabOverrides"] : [],
    code: "prefab_overrides_not_negotiated", detail: "Changing what is inside a Prefab instance requires negotiated support.",
    peerCode: "hierarchy_prefab_overrides_peer_unsupported",
    peerDetail: "Another Editor in this Session cannot change what is inside a Prefab instance yet. Update TeamForge there first." },
]);

/** The first reason not to take this change: `isPeer` when another Editor is it. Null when there is none. */
export function unsupportedHierarchyChange(session, connection, message, existing) {
  const isInstanceChange = changesPrefabInstance(session, connection, message, existing);
  for (const rule of RULES) {
    if (!rule.applies(message, isInstanceChange)) continue;
    const needs = typeof rule.needs === "function" ? rule.needs(message) : rule.needs ?? [rule.capability];
    if (needs.some(capability => connection[capability] !== true)) return { code: rule.code, detail: rule.detail };
    if (rule.capability === "supportsPrefabInstanceCreate" && message.prefabParts?.length &&
        (connection.supportsPrefabSourceOrder === true) !== (message.prefabSourceOrderHash !== undefined))
      return { code: "prefab_source_order_mismatch", detail: "A Prefab with children must include its source order exactly when negotiated." };
    if (hasLegacyHierarchyPeer(session, connection, rule.capability)) return { isPeer: true, code: rule.peerCode, detail: rule.peerDetail };
  }
  return null;
}
