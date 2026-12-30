import { ASSET_REFERENCE, componentValueField } from "./component-value-field.mjs";

// Inspector values of any other Component, the user's own scripts included
// (#1143). A row keeps only what changed in this Session: which Component
// (its type and its place among the same type on the object) and, per
// serialized property, the last value. Everything else is in the saved Scene
// that every Editor already has. A script itself is never here, only its type
// name; an Editor without that type keeps the object as it is.
//
//   [{ type, index, count, whole, values: [{ path, kind, value }] }]
//
// `count` is how many of that type the object has, so a receiver whose object
// differs does not write to another one. Values are text: Unity's JsonUtility
// has no type that holds a number, a name or a reference alike.
//
// Once someone adds or removes a Component, the row says what the object has
// of that type: one `whole` entry with all its values for each, or a single
// `whole` entry of count 0 when none is left. Every Editor can then build the
// same from any earlier state.

// A path of 1,000 points, or a spline or list as long, fits.
export const MAXIMUM_ROW_EDIT_BYTES = 262_144;
const MAXIMUM_COMPONENTS = 64;
// A graph of Visual Scripting is one text, of some hundred characters for each node.
const MAXIMUM_VALUE_LENGTH = 131_072;

// "<namespace>.<type>, <assembly>"
export const TYPE_NAME = /^[^\s,|:][^,|\p{Cc}]{0,383}, [^\s,|][^,|\p{Cc}]{0,126}$/u;
// "<Health>k__BackingField" is how Unity names [field: SerializeField].
const PROPERTY_PATH = /^[\p{L}_<][^\p{Cc}]{0,255}$/u;
const NUMBER = /^(?:-?[0-9]+(?:\.[0-9]+)?(?:E[+-]?[0-9]{1,3})?|-?Infinity|NaN)$/;
const OBJECT = "[^|\\p{Cc}]{1,512}";
const REFERENCES = [/^$/, new RegExp(`^object:${OBJECT}$`, "u"), new RegExp(`^component:${OBJECT}\\|[0-9]{1,2}\\|[^|\\p{Cc}]{3,512}$`, "u")];
const KINDS = Object.freeze({
  boolean: value => value === "0" || value === "1",
  integer: value => /^-?[0-9]{1,20}$/.test(value),
  number: value => value.length <= 32 && NUMBER.test(value),
  text: () => true,
  // Nothing, an asset of the Project, or an object or Component of the Scene.
  reference: value => REFERENCES.some(shape => shape.test(value)) ||
    (value.startsWith("asset:") && ASSET_REFERENCE.test(value.slice(6))),
  // As Unity's JsonUtility writes them.
  curve: value => value.startsWith("{"),
  gradient: value => value.startsWith("{"),
});

function onlyHas(value, names) {
  return value !== null && typeof value === "object" && !Array.isArray(value) &&
    Object.keys(value).every(key => names.includes(key));
}

function valueError(value, name) {
  if (!onlyHas(value, ["path", "kind", "value"])) return `${name} must hold a path, a kind and a value.`;
  if (typeof value.path !== "string" || !PROPERTY_PATH.test(value.path)) return `${name}.path is not a serialized property path.`;
  if (typeof value.kind !== "string" || !Object.hasOwn(KINDS, value.kind)) return `${name}.kind is not supported.`;
  if (typeof value.value !== "string" || value.value.length > MAXIMUM_VALUE_LENGTH || !KINDS[value.kind](value.value))
    return `${name}.value is not a ${value.kind} value of at most ${MAXIMUM_VALUE_LENGTH} characters.`;
  return null;
}

/** The first reason a list of values is wrong, or null. */
export function valuesError(values, name) {
  const paths = new Set();
  for (const [position, value] of values.entries()) {
    const error = valueError(value, `${name}[${position}]`);
    if (error) return error;
    if (paths.has(value.path)) return `${name}[${position}] names a property twice.`;
    paths.add(value.path);
  }
  return null;
}

export function validateComponentEdits(edits, name = "componentEdits") {
  if (canonicalEdits.has(edits)) return null;
  if (!Array.isArray(edits) || edits.length === 0 || edits.length > MAXIMUM_COMPONENTS)
    return `${name} must be an array of 1 to ${MAXIMUM_COMPONENTS} Components.`;
  const components = new Set();
  const byType = new Map();
  for (const [index, edit] of edits.entries()) {
    const label = `${name}[${index}]`;
    if (!onlyHas(edit, ["type", "index", "count", "whole", "values"])) return `${label} must hold a type, an index, a count and values.`;
    if (typeof edit.type !== "string" || !TYPE_NAME.test(edit.type)) return `${label}.type is not a Component type name.`;
    if (edit.whole !== undefined && typeof edit.whole !== "boolean") return `${label}.whole must be a boolean.`;
    if (!Array.isArray(edit.values)) return `${label}.values must be an array.`;
    byType.set(edit.type, [...(byType.get(edit.type) ?? []), edit]);
    if (isRemoval(edit)) continue;
    if (!Number.isInteger(edit.count) || edit.count < 1 || edit.count > MAXIMUM_COMPONENTS ||
        !Number.isInteger(edit.index) || edit.index < 0 || edit.index >= edit.count)
      return `${label}.index must be below its count of at most ${MAXIMUM_COMPONENTS}.`;
    const key = componentKey(edit);
    if (components.has(key)) return `${label} names a Component twice.`;
    components.add(key);
    if (edit.values.length === 0 && !edit.whole) return `${label}.values must not be empty.`;
    const error = valuesError(edit.values, `${label}.values`);
    if (error) return error;
  }
  for (const [type, all] of byType)
    if (all.some(edit => edit.whole) && !all.every(edit => edit.whole && edit.count === all[0].count && all.length === Math.max(edit.count, 1)))
      return `${name} must hold every ${type} of the object, whole.`;
  return editBytes(edits) <= MAXIMUM_ROW_EDIT_BYTES ? null : `${name} must be at most ${MAXIMUM_ROW_EDIT_BYTES} bytes.`;
}

const isRemoval = edit => edit.whole === true && edit.count === 0 && edit.index === 0 && edit.values.length === 0;
const componentKey = edit => `${edit.index}|${edit.type}`;
const editBytes = edits => Buffer.byteLength(JSON.stringify(edits));

// Rows, replies and checkpoints share one frozen copy of the edits, and a
// merge shares every part it leaves alone, so an edit costs what it changes.
const canonicalEdits = new WeakSet();
function canonical(edits) {
  if (canonicalEdits.has(edits)) return edits;
  const frozen = Object.freeze(edits.map(edit => Object.isFrozen(edit) ? edit : Object.freeze({
    type: edit.type, index: edit.index, count: edit.count, ...(edit.whole ? { whole: true } : {}),
    values: Object.freeze(edit.values.map(value => Object.isFrozen(value) ? value
      : Object.freeze({ path: value.path, kind: value.kind, value: value.value }))),
  })));
  canonicalEdits.add(frozen);
  return frozen;
}

const ARRAY_SIZE = ".Array.size";
// Which object a [SerializeReference] field holds. Another one comes with all of its own values.
const OBJECT_TYPE = ".@type";
export function mergedValues(current, next) {
  const values = new Map(current.map(value => [value.path, value]));
  for (const { path } of next.filter(value => value.path.endsWith(OBJECT_TYPE)))
    for (const other of values.keys()) if (other.startsWith(path.slice(0, 1 - OBJECT_TYPE.length))) values.delete(other);
  for (const value of next) {
    if (value.path.endsWith(ARRAY_SIZE)) {
      // An element past the new end is gone; one that comes back later comes
      // with its own values.
      const element = `${value.path.slice(0, -ARRAY_SIZE.length)}.Array.data[`;
      const size = Number(value.value);
      for (const path of values.keys())
        if (path.startsWith(element) && Number.parseInt(path.slice(element.length), 10) >= size) values.delete(path);
    }
    values.set(value.path, value);
  }
  return [...values.values()];
}

/**
 * A row's edits after a newer one: property by property, or type by type where
 * the newer one says what the object has. A string is why it cannot be.
 */
export function mergeComponentEdits(current, next) {
  const newer = canonical(next);
  const replaced = new Set(newer.filter(edit => edit.whole).map(edit => edit.type));
  const merged = new Map((current ?? []).filter(edit => !replaced.has(edit.type)).map(edit => [componentKey(edit), edit]));
  const known = new Map((current ?? []).filter(edit => edit.whole).map(edit => [edit.type, edit.count]));
  for (const edit of newer) {
    // Sent before its Editor knew that the object has another number of them.
    if (!edit.whole && known.has(edit.type) && known.get(edit.type) !== edit.count) return "component_structure_changed";
    const prior = merged.get(componentKey(edit));
    merged.set(componentKey(edit), prior ? Object.freeze({
      ...prior, count: edit.count, values: Object.freeze(mergedValues(prior.values, edit.values)),
    }) : edit);
  }
  const edits = [...merged.values()];
  return edits.length <= MAXIMUM_COMPONENTS && editBytes(edits) <= MAXIMUM_ROW_EDIT_BYTES ? canonical(edits) : "component_edits_limit";
}

export const COMPONENT_EDITS = componentValueField({
  field: "componentEdits", label: "Component value", validate: validateComponentEdits, copy: canonical,
  combine: mergeComponentEdits,
  anyRow: { capability: "supportsAnyComponent", ack: "anyComponentEnabled", code: "component_edits", words: "Component values" },
});
