import { sessionRequiresExtendedCollider } from "./component-property-transaction.mjs";
import { ANY_ROW_VALUES, anyRowCapabilitiesOf, unsupportedChangedValue } from "./component-values.mjs";
import { isChangedSavedLightRow, isSessionCreatedLightRow, isSessionCreatedUiRow, isSharedCameraRow, isStockSurface,
  requiresHierarchyObjectSettings } from "./hierarchy-model.mjs";
import { MAX_INBOUND_MESSAGE_BYTES } from "./policy-profile.mjs";
import { isSessionPrefabRow } from "./prefab-placement.mjs";
import { validateHtmlColor, validateText } from "./protocol.mjs";

// Optional capability flags a hello may carry, in the order a wrong type is
// reported. A flag counts as requested only when it is exactly true.
export const HELLO_CAPABILITIES = Object.freeze([
  "supportsPresence",
  "supportsTransformSync",
  "supportsHierarchySync",
  "supportsProjectTransfer",
  "supportsComponentRecoveryPreview",
  "supportsComponentPropertySync",
  "supportsExtendedCollider",
  "supportsComponentStructureSync",
  "supportsPrimitiveTemplateSync",
  "supportsStockSurfaces",
  "supportsDurableSessionRecovery",
  "supportsHierarchyRenameRecovery",
  "supportsHierarchyReparentRecovery",
  "supportsHierarchySiblingRecovery",
  "supportsHierarchyActiveState",
  "supportsHierarchyObjectSettings",
  "supportsRectTransformLayout",
  "supportsRectTransformCreate",
  "supportsLightCreate",
  "supportsLightEdit",
  "supportsCamera",
  ...ANY_ROW_VALUES.map(value => value.anyRow.capability),
  "supportsPrefabInstanceCreate",
  "supportsPrefabSourceOrder",
  "supportsPrefabChildScale",
  "supportsPrefabChildActive",
  "supportsPrefabOverrides",
  "supportsSiblingShifts",
  "supportsAssetEdits",
  "supportsAssetFiles",
  "supportsAssetMedia",
  "supportsAssetScripts",
  "supportsAssetMoves",
  "supportsAssetDeletes",
  "supportsAssetPackages",
  "supportsMessageParts",
  "supportsRealtimeBatch",
]);

/** The capabilities a hello asks for, keyed by their message field. */
export function requestedHelloCapabilities(message) {
  return Object.fromEntries(HELLO_CAPABILITIES.map(name => [name, message[name] === true]));
}

/**
 * The first reason this hello cannot be accepted, or null. Checks the text
 * fields, then each capability flag's type, then the dependencies between
 * capabilities and this server's operator settings, then the identity and
 * receive budget that the requested capabilities need.
 */
export function helloValidationError(message, wants, { durable, enablePrimitiveTemplateSync }) {
  const textError =
    validateText(message.requestId, "requestId", 128) ??
    validateText(message.userName, "userName", 64) ??
    validateText(message.projectId, "projectId", 128) ??
    validateText(message.sessionId, "sessionId", 128);
  if (textError) return textError;

  for (const name of HELLO_CAPABILITIES) {
    if (message[name] !== undefined && typeof message[name] !== "boolean") return `${name} must be a boolean.`;
  }

  const editor = wants.supportsHierarchySync || wants.supportsTransformSync;
  const dependencyError =
    (durable && editor && (!wants.supportsDurableSessionRecovery || !wants.supportsProjectTransfer)
      ? "Durable realtime editing requires the Session recovery capability and Project Transfer." : null) ??
    (wants.supportsStockSurfaces && !wants.supportsPrimitiveTemplateSync
      ? "Stock Plane and Quad require primitive template synchronization." : null) ??
    (wants.supportsPrimitiveTemplateSync && (!wants.supportsComponentStructureSync ||
        !wants.supportsComponentPropertySync || !wants.supportsHierarchySync || !wants.supportsProjectTransfer)
      ? "Primitive template synchronization requires Component property/structure, Hierarchy and Project Transfer capabilities." : null) ??
    (enablePrimitiveTemplateSync && editor && (!wants.supportsPrimitiveTemplateSync ||
        !wants.supportsComponentStructureSync || !wants.supportsComponentPropertySync)
      ? "This operator-enabled Session requires primitive template and Component structure capabilities for Editor connections." : null) ??
    (wants.supportsExtendedCollider && !wants.supportsComponentPropertySync
      ? "Extended Collider support requires Component property synchronization." : null) ??
    (wants.supportsComponentStructureSync && !wants.supportsComponentPropertySync
      ? "Component structure synchronization requires property synchronization." : null) ??
    (wants.supportsComponentPropertySync && (!wants.supportsHierarchySync || !wants.supportsProjectTransfer)
      ? "Collider property synchronization requires Hierarchy and Project Transfer capabilities." : null) ??
    (wants.supportsTransformSync && !wants.supportsPresence
      ? "Transform Sync requires Presence capability." : null) ??
    (wants.supportsHierarchySync && (!wants.supportsPresence || !wants.supportsTransformSync)
      ? "Hierarchy Sync requires Presence and Transform Sync capabilities." : null) ??
    (wants.supportsPrefabChildScale && (!wants.supportsPrefabSourceOrder || !wants.supportsPrefabInstanceCreate ||
        !wants.supportsRectTransformLayout || !wants.supportsHierarchySync)
      ? "Prefab child scale requires witnessed Prefab placement and Hierarchy layout capabilities." : null) ??
    (wants.supportsPrefabChildActive && (!wants.supportsPrefabChildScale || !wants.supportsHierarchyActiveState)
      ? "Prefab child activation requires witnessed placement and Hierarchy active-state capabilities." : null) ??
    (wants.supportsPrefabOverrides && !wants.supportsPrefabChildActive
      ? "Prefab overrides require the Prefab child activation capability." : null) ??
    (wants.supportsComponentRecoveryPreview && !wants.supportsHierarchySync
      ? "Read-only Component preview requires Hierarchy Sync capability." : null);
  if (dependencyError) return dependencyError;

  return (wants.supportsPresence || wants.supportsProjectTransfer ? validateText(message.userId, "userId", 128) : null) ??
    (wants.supportsPresence ? validateHtmlColor(message.userColor) : null) ??
    // Optional #658 capability: the largest single message this client can
    // receive. Absent keeps the Editor limit that current clients honour. It
    // may not exceed the server's inbound read budget.
    (message.maxReceivedMessageBytes === undefined ||
     (Number.isSafeInteger(message.maxReceivedMessageBytes) &&
      message.maxReceivedMessageBytes >= 1_024 &&
      message.maxReceivedMessageBytes <= MAX_INBOUND_MESSAGE_BYTES)
      ? null
      : `maxReceivedMessageBytes must be an integer between 1024 and ${MAX_INBOUND_MESSAGE_BYTES}.`);
}

export function hasStockSurfaces(session) {
  return rowsOf(session).some(row => isStockSurface(row.primitiveTemplate));
}

function rowsOf(session) {
  return Array.from(session?.hierarchyObjects.values() ?? []);
}

// What a Session can hold that an older Editor would build wrongly, miss or undo.
// Such an Editor is refused before it is registered anywhere.
const UPGRADES = Object.freeze([
  {
    // Legacy Hierarchy clients cannot apply an explicitly inactive row.
    can: wants => wants.supportsHierarchyActiveState,
    isUsed: (_session, rows) => rows.some(row => row.activeState === "inactive"),
    code: "hierarchy_active_state_upgrade_required", has: "has inactive shared GameObjects",
  },
  {
    can: wants => wants.supportsHierarchyObjectSettings,
    isUsed: (_session, rows) => rows.some(requiresHierarchyObjectSettings),
    code: "hierarchy_object_settings_upgrade_required", has: "shared GameObject Tag, Layer or Static values",
  },
  {
    // It would build a plain GameObject for a UI object created in this
    // Session, without its RectTransform and layout.
    can: wants => wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsRectTransformCreate,
    isUsed: (_session, rows) => rows.some(isSessionCreatedUiRow),
    code: "rect_transform_create_upgrade_required", has: "shared new UI objects",
  },
  {
    // An empty GameObject for a Light created in this Session.
    can: wants => wants.supportsLightCreate,
    isUsed: (_session, rows) => rows.some(isSessionCreatedLightRow),
    code: "light_create_upgrade_required", has: "shared new Lights",
  },
  {
    // The saved values of a Light changed here.
    can: wants => wants.supportsLightCreate && wants.supportsLightEdit,
    isUsed: (_session, rows) => rows.some(isChangedSavedLightRow),
    code: "light_edit_upgrade_required", has: "changed saved Lights",
  },
  {
    // It would miss a created Camera or keep a saved one's old view.
    can: wants => wants.supportsCamera,
    isUsed: (_session, rows) => rows.some(isSharedCameraRow),
    code: "camera_upgrade_required", has: "shared Cameras",
  },
  {
    // It could not build a Prefab instance placed in this Session or bind its parts.
    can: wants => wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsPrefabInstanceCreate,
    isUsed: (_session, rows) => rows.some(isSessionPrefabRow),
    code: "prefab_instance_create_upgrade_required", has: "shared placed Prefab instances",
  },
  {
    can: wants => wants.supportsTransformSync && wants.supportsRectTransformLayout && wants.supportsPrefabInstanceCreate &&
      wants.supportsPrefabSourceOrder && wants.supportsPrefabChildScale,
    isUsed: session => session?.prefabChildScaleUsed === true,
    code: "prefab_child_scale_upgrade_required", has: "shared Prefab child scale overrides",
  },
  {
    can: wants => wants.supportsPrefabChildActive && wants.supportsPrefabChildScale && wants.supportsHierarchyActiveState,
    isUsed: session => session?.prefabChildActiveUsed === true,
    code: "prefab_child_active_upgrade_required", has: "shared a Prefab child checkbox override",
  },
  {
    can: wants => wants.supportsPrefabOverrides,
    isUsed: session => session?.prefabOverridesUsed === true,
    code: "prefab_overrides_upgrade_required", has: "shared a changed Prefab instance",
  },
]);

/** Why the Editor that says this hello cannot join the Session as it is now, or null. */
export function upgradeNeeded(session, wants, extendedColliderEnabled) {
  if (!wants.supportsStockSurfaces && hasStockSurfaces(session)) return {
    code: "stock_surface_editor_required",
    message: "This Session has shared Planes or Quads. Join with a compatible Editor using Built-in, URP with package Lit or HDRP with DefaultHDMaterial.",
  };
  if (!extendedColliderEnabled && sessionRequiresExtendedCollider(session)) return {
    code: "extended_collider_editor_required",
    message: "Update the TeamForge Editor package to join this Scene with Capsule Collider state.",
  };
  if (!wants.supportsHierarchySync) return null;
  const rows = rowsOf(session);
  const upgrade = UPGRADES.find(({ can, isUsed }) => !can(wants) && isUsed(session, rows));
  if (upgrade) return needs(upgrade.code, upgrade.has);
  // Values that any row can have, in their own table.
  const value = unsupportedChangedValue(rows, wants);
  return value ? needs(`${value.anyRow.code}_upgrade_required`, `changed ${value.anyRow.words} on objects`) : null;
}

function needs(code, has) {
  return { code, message: `This Session ${has}. Update TeamForge to join Hierarchy Sync.` };
}

/**
 * What a connection can do: what its hello asks for, as far as the operator
 * has it on (`offers`) and what it builds on is there too. Stock surfaces and
 * extended Colliders also depend on the Project registration that follows.
 */
export function negotiatedCapabilities(wants, offers) {
  const has = requestedHelloCapabilities({});
  const { supportsHierarchySync: hierarchy, supportsTransformSync: transform } = wants;
  has.supportsPresence = wants.supportsPresence;
  has.supportsTransformSync = transform;
  has.supportsHierarchySync = hierarchy;
  has.supportsProjectTransfer = wants.supportsProjectTransfer;
  has.supportsComponentRecoveryPreview = offers.componentRecoveryPreview && wants.supportsComponentRecoveryPreview && hierarchy;
  has.supportsComponentPropertySync = offers.componentPropertySync && wants.supportsComponentPropertySync;
  has.supportsComponentStructureSync = offers.componentStructureSync && wants.supportsComponentStructureSync && has.supportsComponentPropertySync;
  has.supportsPrimitiveTemplateSync = offers.primitiveTemplateSync && wants.supportsPrimitiveTemplateSync && has.supportsComponentStructureSync;
  has.supportsDurableSessionRecovery = offers.durable && wants.supportsDurableSessionRecovery && transform;
  const recovers = has.supportsDurableSessionRecovery && hierarchy;
  has.supportsHierarchyRenameRecovery = recovers && wants.supportsHierarchyRenameRecovery;
  has.supportsHierarchyReparentRecovery = recovers && wants.supportsHierarchyReparentRecovery;
  has.supportsHierarchySiblingRecovery = recovers && wants.supportsHierarchySiblingRecovery;
  has.supportsHierarchyActiveState = hierarchy && wants.supportsHierarchyActiveState;
  has.supportsHierarchyObjectSettings = hierarchy && wants.supportsHierarchyObjectSettings;
  // UI layout rides on Transform updates, so it needs Transform Sync.
  has.supportsRectTransformLayout = transform && wants.supportsRectTransformLayout;
  // A created UI object is a new GameObject with a RectTransform, placed by
  // its layout, so creating one needs both the layout and Hierarchy Sync.
  has.supportsRectTransformCreate = has.supportsRectTransformLayout && hierarchy && wants.supportsRectTransformCreate;
  // A created Light or Camera is a new GameObject with that Component.
  has.supportsLightCreate = hierarchy && wants.supportsLightCreate;
  // Changing one needs an Editor that can build it in the first place.
  has.supportsLightEdit = has.supportsLightCreate && wants.supportsLightEdit;
  has.supportsCamera = hierarchy && wants.supportsCamera;
  // Materials and added Components are part of the Hierarchy row.
  Object.assign(has, anyRowCapabilitiesOf(wants, hierarchy));
  // A placed Prefab instance can hold UI objects, so it needs the layout too.
  has.supportsPrefabInstanceCreate = has.supportsRectTransformLayout && hierarchy && wants.supportsPrefabInstanceCreate;
  has.supportsPrefabSourceOrder = has.supportsPrefabInstanceCreate && wants.supportsPrefabSourceOrder;
  has.supportsPrefabChildScale = has.supportsPrefabSourceOrder && wants.supportsPrefabChildScale;
  has.supportsPrefabChildActive = has.supportsPrefabChildScale && has.supportsHierarchyActiveState && wants.supportsPrefabChildActive;
  has.supportsPrefabOverrides = has.supportsPrefabChildActive && wants.supportsPrefabOverrides;
  has.supportsSiblingShifts = hierarchy && wants.supportsSiblingShifts;
  has.supportsAssetEdits = wants.supportsPresence && wants.supportsAssetEdits;
  has.supportsAssetFiles = has.supportsAssetEdits && wants.supportsAssetFiles;
  has.supportsAssetMedia = has.supportsAssetFiles && wants.supportsAssetMedia && offers.assetMedia;
  has.supportsAssetScripts = has.supportsAssetMedia && wants.supportsAssetScripts;
  has.supportsAssetMoves = has.supportsAssetFiles && wants.supportsAssetMoves;
  has.supportsAssetDeletes = has.supportsAssetFiles && wants.supportsAssetDeletes;
  has.supportsAssetPackages = has.supportsAssetFiles && wants.supportsAssetPackages;
  // Like message parts, the flag is ignored where it cannot apply.
  has.supportsRealtimeBatch = transform && wants.supportsRealtimeBatch;
  // Only Hierarchy snapshots and seeds and the late-join Transform snapshot
  // travel in parts, and parts need Hierarchy Sync.
  has.supportsMessageParts = hierarchy && wants.supportsMessageParts && offers.messageParts;
  return has;
}

// Those that a hello_ack names only when they are on. An earlier Editor gets
// the shape it knows.
const NAMED_WHEN_ON = Object.freeze([
  "HierarchyRenameRecovery", "HierarchyReparentRecovery", "HierarchySiblingRecovery", "HierarchyActiveState", "HierarchyObjectSettings",
  "RectTransformLayout", "RectTransformCreate", "LightCreate", "LightEdit", "Camera",
  "PrefabInstanceCreate", "PrefabSourceOrder", "PrefabChildScale", "PrefabChildActive", "PrefabOverrides",
  "AssetEdits", "AssetFiles", "AssetMoves", "AssetDeletes", "AssetPackages", "AssetMedia", "AssetScripts",
].map(name => Object.freeze([`supports${name}`, `${name[0].toLowerCase()}${name.slice(1)}Enabled`]))
  .concat(ANY_ROW_VALUES.map(({ anyRow }) => Object.freeze([anyRow.capability, anyRow.ack]))));

export function acknowledgedCapabilities(has) {
  return Object.fromEntries(NAMED_WHEN_ON.filter(([capability]) => has[capability]).map(([, field]) => [field, true]));
}
