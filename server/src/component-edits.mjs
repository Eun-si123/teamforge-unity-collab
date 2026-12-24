import { ASSET_REFERENCE, componentValueField } from "./component-value-field.mjs";

// Inspector values of any other Component, the user's own scripts included
// (#1143). A row keeps only what changed in this Session: which Component
// (its type and its place among the same type on the object) and, per
// serialized property, the last value. Everything else is in the saved Scene
// that every Editor already has. A script itself is never here, only its type
// name; an Editor without that type keeps the object as it is.
//
//   [{ type, index, count, values: [{ path, kind, value }] }]
//
// `count` is how many of that type the object has, so a receiver whose object
// differs does not write to another one. Values are text: Unity's JsonUtility
// has no type that holds a number, a name or a reference alike.

export const MAXIMUM_ROW_EDIT_BYTES = 65_536;
const MAXIMUM_COMPONENTS = 64;
const MAXIMUM_VALUE_LENGTH = 16_384;

// "<namespace>.<type>, <assembly>"
const TYPE_NAME = /^[^\s,|:][^,|\p{Cc}]{0,383}, [^\s,|][^,|\p{Cc}]{0,126}$/u;
const PROPERTY_PATH = /^[\p{L}_][^\p{Cc}]{0,255}$/u;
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

export function validateComponentEdits(edits, name = "componentEdits") {
  if (canonicalEdits.has(edits)) return null;
  if (!Array.isArray(edits) || edits.length === 0 || edits.length > MAXIMUM_COMPONENTS)
    return `${name} must be an array of 1 to ${MAXIMUM_COMPONENTS} Components.`;
  const components = new Set();
  for (const [index, edit] of edits.entries()) {
    const label = `${name}[${index}]`;
    if (!onlyHas(edit, ["type", "index", "count", "values"])) return `${label} must hold a type, an index, a count and values.`;
    if (typeof edit.type !== "string" || !TYPE_NAME.test(edit.type)) return `${label}.type is not a Component type name.`;
    if (!Number.isInteger(edit.count) || edit.count < 1 || edit.count > MAXIMUM_COMPONENTS ||
        !Number.isInteger(edit.index) || edit.index < 0 || edit.index >= edit.count)
      return `${label}.index must be below its count of at most ${MAXIMUM_COMPONENTS}.`;
    const key = componentKey(edit);
    if (components.has(key)) return `${label} names a Component twice.`;
    components.add(key);
    if (!Array.isArray(edit.values) || edit.values.length === 0) return `${label}.values must not be empty.`;
    const paths = new Set();
    for (const [position, value] of edit.values.entries()) {
      const error = valueError(value, `${label}.values[${position}]`);
      if (error) return error;
      if (paths.has(value.path)) return `${label}.values[${position}] names a property twice.`;
      paths.add(value.path);
    }
  }
  return editBytes(edits) <= MAXIMUM_ROW_EDIT_BYTES ? null : `${name} must be at most ${MAXIMUM_ROW_EDIT_BYTES} bytes.`;
}

const componentKey = edit => `${edit.index}|${edit.type}`;
const editBytes = edits => Buffer.byteLength(JSON.stringify(edits));

// Rows, replies and checkpoints share one frozen copy of the edits, and a
// merge shares every part it leaves alone, so an edit costs what it changes.
const canonicalEdits = new WeakSet();
function canonical(edits) {
  if (canonicalEdits.has(edits)) return edits;
  const frozen = Object.freeze(edits.map(edit => Object.isFrozen(edit) ? edit : Object.freeze({
    type: edit.type, index: edit.index, count: edit.count,
    values: Object.freeze(edit.values.map(value => Object.isFrozen(value) ? value
      : Object.freeze({ path: value.path, kind: value.kind, value: value.value }))),
  })));
  canonicalEdits.add(frozen);
  return frozen;
}

const ARRAY_SIZE = ".Array.size";
function mergedValues(current, next) {
  const values = new Map(current.map(value => [value.path, value]));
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

/** A row's edits after a newer one, property by property, or null when they are too large for a row. */
export function mergeComponentEdits(current, next) {
  const merged = new Map((current ?? []).map(edit => [componentKey(edit), edit]));
  for (const edit of canonical(next)) {
    const prior = merged.get(componentKey(edit));
    merged.set(componentKey(edit), prior ? Object.freeze({
      type: edit.type, index: edit.index, count: edit.count, values: Object.freeze(mergedValues(prior.values, edit.values)),
    }) : edit);
  }
  const edits = [...merged.values()];
  return edits.length <= MAXIMUM_COMPONENTS && editBytes(edits) <= MAXIMUM_ROW_EDIT_BYTES ? canonical(edits) : null;
}

export const COMPONENT_EDITS = componentValueField({
  field: "componentEdits", label: "Component value", validate: validateComponentEdits, copy: canonical,
  combine: mergeComponentEdits,
  anyRow: { capability: "supportsComponentEdits", ack: "componentEditsEnabled", code: "component_edits", words: "Component values" },
});
