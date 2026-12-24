// Inspector values of one kind of Component on a Hierarchy row: a Light, a
// Camera or a Renderer's Materials (#1143). A row says hasLight: true beside
// its light, because Unity's JsonUtility cannot leave a nested object out.

/**
 * The checks and copies every such field shares. `kind` is the operation that
 * changes it, `changed` the server's own mark that it changed in this Session.
 */
export function componentValueField({ field, label, validate, copy }) {
  const title = field[0].toUpperCase() + field.slice(1);
  const has = `has${title}`;
  const changed = `${field}Changed`;
  const carries = source => source?.[has] !== false && Object.hasOwn(source ?? {}, field);
  return Object.freeze({
    field, label, has, changed, kind: `set_${field}`, carries,
    /** The first reason a message's optional fields are wrong, or null. */
    validateOptional(message) {
      if (Object.hasOwn(message, has) && typeof message[has] !== "boolean") return `${has} must be a boolean.`;
      if (message[has] === true && !Object.hasOwn(message, field)) return `${has} requires ${field}.`;
      return carries(message) ? validate(message[field]) : null;
    },
    /** The fields of a row that carries the values, spread-ready. */
    fieldOf: source => source && carries(source) ? { [has]: true, [field]: copy(source[field]) } : {},
  });
}
