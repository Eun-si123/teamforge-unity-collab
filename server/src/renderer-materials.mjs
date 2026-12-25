import { componentValueField, isAssetReferenceOrEmpty } from "./component-value-field.mjs";

// The Materials assigned to a Mesh Renderer, slot by slot (#1143). A slot
// names the Material asset the way Unity stores the reference, as
// "<asset GUID>:<local file id>", or is empty when nothing is assigned. The
// Material itself stays an asset of the Project and never travels here.

export const MAXIMUM_MATERIAL_SLOTS = 128;

/** The first reason these are not Material slots, or null. */
export function validateMaterials(value, name = "materials") {
  if (!Array.isArray(value) || value.length > MAXIMUM_MATERIAL_SLOTS)
    return `${name} must be an array of at most ${MAXIMUM_MATERIAL_SLOTS} slots.`;
  const wrong = value.findIndex(slot => !isAssetReferenceOrEmpty(slot));
  return wrong < 0 ? null : `${name}[${wrong}] must be empty or an asset GUID and local file id.`;
}

export const MATERIALS = componentValueField({
  field: "materials", label: "Renderer Materials", validate: validateMaterials, copy: value => value.slice(),
  anyRow: { capability: "supportsRendererMaterials", ack: "rendererMaterialsEnabled", code: "renderer_materials", words: "Materials" },
});
