import { ANY_ROW_VALUES } from "./component-values.mjs";
import { MAX_INBOUND_MESSAGE_BYTES } from "./policy-profile.mjs";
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
