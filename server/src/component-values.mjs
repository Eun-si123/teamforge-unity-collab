import { AUDIO_SOURCE, RIGIDBODY } from "./attached-components.mjs";
import { CAMERA } from "./camera-settings.mjs";
import { COMPONENT_EDITS } from "./component-edits.mjs";
import { LIGHT } from "./light-settings.mjs";
import { MATERIALS } from "./renderer-materials.mjs";

// Every kind of Component value a Hierarchy row can carry (#1143). A new kind
// is added here, with its capability in hello-negotiation.mjs.
export const COMPONENT_VALUES = Object.freeze([LIGHT, CAMERA, MATERIALS, RIGIDBODY, AUDIO_SOURCE, COMPONENT_EDITS]);
/** The values any object can gain in the Session. */
export const ANY_ROW_VALUES = Object.freeze(COMPONENT_VALUES.filter(value => value.anyRow));
export const COMPONENT_VALUE_KINDS = Object.freeze(COMPONENT_VALUES.map(value => value.kind));

/** The kind of value an operation such as set_light changes, or undefined. */
export function componentValueOfKind(kind) {
  return COMPONENT_VALUES.find(value => value.kind === kind);
}

/** The first reason a message's or row's Component values are wrong, or null. */
export function validateComponentValues(source) {
  for (const value of COMPONENT_VALUES) {
    const error = value.validateOptional(source);
    if (error) return error;
  }
  return null;
}

/** The values a message or row carries, spread-ready. */
export function componentValueFieldsOf(source) {
  return Object.assign({}, ...COMPONENT_VALUES.map(value => value.fieldOf(source)));
}

/** The server's own marks of which values changed in this Session. */
export function componentValueMarksOf(record) {
  const marks = {};
  for (const value of COMPONENT_VALUES)
    if (record[value.changed] === true && value.carries(record)) marks[value.changed] = true;
  return marks;
}

export function hasInvalidStoredComponentValues(row) {
  return validateComponentValues(row) !== null || COMPONENT_VALUES.some(value =>
    row[value.changed] !== undefined && !(row[value.changed] === true && value.carries(row)));
}

/** Drops the marks, and with `values` the values too, from a row's own copy. */
export function withoutComponentValueFields(row, { values = false } = {}) {
  for (const value of COMPONENT_VALUES) {
    delete row[value.changed];
    if (!values) continue;
    delete row[value.has];
    delete row[value.field];
  }
  return row;
}

/** Takes a Light or Camera off a row whose Components were sent whole without it. */
export function dropReplacedValues(row, edits) {
  for (const value of COMPONENT_VALUES) {
    if (!value.component || !edits.some(edit => edit.whole === true && edit.type.startsWith(`${value.component},`))) continue;
    delete row[value.changed];
    delete row[value.has];
    delete row[value.field];
  }
}

/** The any-row capabilities of a hello, or of a connection, by name. */
export function anyRowCapabilitiesOf(source, enabled = true) {
  return Object.fromEntries(ANY_ROW_VALUES.map(({ anyRow }) => [anyRow.capability, enabled && source[anyRow.capability] === true]));
}

/**
 * The first kind of any-row value that changed in this Session and that this
 * hello cannot apply, or undefined: that Editor would keep the old values.
 */
export function unsupportedChangedValue(rows, wants) {
  const missing = ANY_ROW_VALUES.filter(({ anyRow }) => !wants[anyRow.capability]);
  if (missing.length === 0) return undefined;
  for (const row of rows) {
    const found = missing.find(value => row[value.changed] === true && value.carries(row));
    if (found) return found;
  }
  return undefined;
}
