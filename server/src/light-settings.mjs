// A Light a teammate creates from Unity's Light menu (#1143). The values the
// Light shows in the Inspector travel with the new object, so every Editor
// builds the same light. Like a UI layout, a row says hasLight: true when it
// carries one, because Unity's JsonUtility cannot leave a nested object out.

export const LIGHT_TYPES = Object.freeze(["directional", "point", "spot"]);
export const LIGHT_SHADOWS = Object.freeze(["none", "hard", "soft"]);
export const LIGHT_MODES = Object.freeze(["realtime", "mixed", "baked"]);
const FIELDS = Object.freeze(["type", "color", "intensity", "range", "spotAngle", "shadows", "mode"]);
// Unity's own Inspector limits, with generous room for a typed-in value.
const MAXIMUM_INTENSITY = 1_000_000;
const MAXIMUM_RANGE = 1_000_000;

function finiteIn(value, minimum, maximum) {
  return typeof value === "number" && Number.isFinite(value) && value >= minimum && value <= maximum;
}

/** The first reason this light is not one, or null. */
export function validateLight(value, name = "light") {
  if (value === null || typeof value !== "object" || Array.isArray(value)) return `${name} must be an object.`;
  const unknown = Object.keys(value).find(key => !FIELDS.includes(key));
  if (unknown) return `${name}.${unknown} is not a Light field.`;
  if (!LIGHT_TYPES.includes(value.type)) return `${name}.type must be directional, point or spot.`;
  const color = value.color;
  if (color === null || typeof color !== "object" || Array.isArray(color) ||
      Object.keys(color).some(key => !["r", "g", "b"].includes(key)) ||
      !["r", "g", "b"].every(channel => finiteIn(color[channel], 0, 1)))
    return `${name}.color must hold r, g and b between 0 and 1.`;
  if (!finiteIn(value.intensity, 0, MAXIMUM_INTENSITY)) return `${name}.intensity must be a finite value of at least 0.`;
  if (!finiteIn(value.range, 0, MAXIMUM_RANGE)) return `${name}.range must be a finite value of at least 0.`;
  if (!finiteIn(value.spotAngle, 1, 179)) return `${name}.spotAngle must be between 1 and 179 degrees.`;
  if (!LIGHT_SHADOWS.includes(value.shadows)) return `${name}.shadows must be none, hard or soft.`;
  if (!LIGHT_MODES.includes(value.mode)) return `${name}.mode must be realtime, mixed or baked.`;
  return null;
}

export function carriesLight(message) {
  return message?.hasLight !== false && Object.hasOwn(message ?? {}, "light");
}

/** The first reason a message's optional Light fields are wrong, or null. */
export function validateOptionalLight(message) {
  if (Object.hasOwn(message, "hasLight") && typeof message.hasLight !== "boolean") return "hasLight must be a boolean.";
  if (message.hasLight === true && !Object.hasOwn(message, "light")) return "hasLight requires a light.";
  return carriesLight(message) ? validateLight(message.light) : null;
}

function copyLight(value) {
  return { type: value.type, color: { r: value.color.r, g: value.color.g, b: value.color.b },
    intensity: value.intensity, range: value.range, spotAngle: value.spotAngle,
    shadows: value.shadows, mode: value.mode };
}

/** The Light fields of a row that carries one, spread-ready. */
export function lightFieldOf(source) {
  return source && carriesLight(source) ? { hasLight: true, light: copyLight(source.light) } : {};
}
