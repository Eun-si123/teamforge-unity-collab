// Inspector values of one kind of Component on a Hierarchy row, such as a
// Light or a Renderer's Materials (#1143). A row says hasLight: true beside
// its light, because Unity's JsonUtility cannot leave a nested object out.

/**
 * The checks and copies every such field shares. `kind` is the operation that
 * changes it, `changed` the server's own mark that it changed in this Session.
 *
 * A Light or Camera travels with the object it was created on, and only a row
 * that carries one can change it. `anyRow` marks values any object can gain in
 * the Session through `kind`, such as a Component someone adds. It names the
 * hello capability, the hello_ack field, the stem of the refusal codes and the
 * words for a message.
 *
 * An operation replaces the values unless `combine` says how a row's values
 * and newer ones make the next; text says why a row cannot hold them. Such an
 * edit names only what it changes, so it applies on top of any newer row.
 *
 * `component` is the Unity type a Light or Camera row describes: once someone
 * removes that Component, the row says so and no longer has these values.
 */
export function componentValueField({ field, label, validate, copy, combine = null, anyRow = null, component = null }) {
  const title = field[0].toUpperCase() + field.slice(1);
  const has = `has${title}`;
  const changed = `${field}Changed`;
  const carries = source => source?.[has] !== false && Object.hasOwn(source ?? {}, field);
  return Object.freeze({
    field, label, has, changed, carries, combine, component, anyRow: anyRow && Object.freeze(anyRow),
    kind: `set_${field.replace(/[A-Z]/gu, letter => `_${letter.toLowerCase()}`)}`,
    /** The first reason a message's optional fields are wrong, or null. */
    validateOptional(message) {
      if (Object.hasOwn(message, has) && typeof message[has] !== "boolean") return `${has} must be a boolean.`;
      if (message[has] === true && !Object.hasOwn(message, field)) return `${has} requires ${field}.`;
      return carries(message) ? validate(message[field], field) : null;
    },
    /** The fields of a row that carries the values, spread-ready. */
    fieldOf: source => source && carries(source) ? { [has]: true, [field]: copy(source[field]) } : {},
  });
}

export function finiteIn(value, minimum, maximum) {
  return typeof value === "number" && Number.isFinite(value) && value >= minimum && value <= maximum;
}

export const ASSET_REFERENCE = /^[0-9a-f]{32}:-?[1-9][0-9]{0,18}$/;
/** An asset as Unity stores the reference, "<asset GUID>:<local file id>", or "" for none. */
export function isAssetReferenceOrEmpty(value) {
  return value === "" || (typeof value === "string" && ASSET_REFERENCE.test(value));
}

/**
 * The checks and the copy of a Component that can be added and removed. Its
 * value says whether the object has one; a removed Component keeps no values,
 * whatever Unity's JsonUtility wrote beside `present: false`. `rules` maps each
 * field to a check of its value and what it must be.
 */
export function removableComponent(label, rules) {
  const names = Object.keys(rules);
  return {
    validate(value, name) {
      if (value === null || typeof value !== "object" || Array.isArray(value)) return `${name} must be an object.`;
      if (typeof value.present !== "boolean") return `${name}.present must be a boolean.`;
      if (!value.present) return null;
      const unknown = Object.keys(value).find(key => key !== "present" && !names.includes(key));
      if (unknown) return `${name}.${unknown} is not ${label} field.`;
      const wrong = names.find(key => !rules[key][0](value[key]));
      return wrong ? `${name}.${wrong} must be ${rules[wrong][1]}.` : null;
    },
    copy: value => value.present
      ? { present: true, ...Object.fromEntries(names.map(key => [key, value[key]])) } : { present: false },
  };
}
export const booleanRule = Object.freeze([value => typeof value === "boolean", "a boolean"]);
export const numberRule = (minimum, maximum) =>
  Object.freeze([value => finiteIn(value, minimum, maximum), `a finite number from ${minimum} to ${maximum}`]);
export const integerRule = (minimum, maximum) =>
  Object.freeze([value => Number.isInteger(value) && value >= minimum && value <= maximum, `an integer from ${minimum} to ${maximum}`]);
export const choiceRule = (...choices) => Object.freeze([value => choices.includes(value), `one of ${choices.join(", ")}`]);
export const assetRule = Object.freeze([isAssetReferenceOrEmpty, "empty or an asset GUID and local file id"]);
