// A Camera made from Unity's Camera menu, or one saved in the Scene (#1143).
// The values the Camera shows in the Inspector travel with the row, so every
// Editor renders the same view. Like a Light, a row says hasCamera: true when
// it carries one, because Unity's JsonUtility cannot leave a nested object out.

export const CAMERA_PROJECTIONS = Object.freeze(["perspective", "orthographic"]);
export const CAMERA_CLEAR_FLAGS = Object.freeze(["skybox", "solidColor", "depth", "nothing"]);
const FIELDS = Object.freeze(["projection", "fieldOfView", "orthographicSize", "nearClipPlane", "farClipPlane",
  "clearFlags", "backgroundColor", "depth", "audioListener"]);
const CHANNELS = Object.freeze(["r", "g", "b", "a"]);
// Unity's own Inspector limits, with generous room for a typed-in value.
const MAXIMUM_DISTANCE = 10_000_000;
const MAXIMUM_DEPTH = 1_000_000;

function finiteIn(value, minimum, maximum) {
  return typeof value === "number" && Number.isFinite(value) && value >= minimum && value <= maximum;
}

/** The first reason this camera is not one, or null. */
export function validateCamera(value, name = "camera") {
  if (value === null || typeof value !== "object" || Array.isArray(value)) return `${name} must be an object.`;
  const unknown = Object.keys(value).find(key => !FIELDS.includes(key));
  if (unknown) return `${name}.${unknown} is not a Camera field.`;
  if (!CAMERA_PROJECTIONS.includes(value.projection)) return `${name}.projection must be perspective or orthographic.`;
  if (!finiteIn(value.fieldOfView, 1e-5, 179)) return `${name}.fieldOfView must be above 0 and at most 179 degrees.`;
  if (!finiteIn(value.orthographicSize, 0, MAXIMUM_DISTANCE)) return `${name}.orthographicSize must be a finite value of at least 0.`;
  if (!finiteIn(value.nearClipPlane, 1e-7, MAXIMUM_DISTANCE)) return `${name}.nearClipPlane must be a finite value above 0.`;
  if (!finiteIn(value.farClipPlane, value.nearClipPlane, MAXIMUM_DISTANCE) || value.farClipPlane === value.nearClipPlane)
    return `${name}.farClipPlane must be beyond nearClipPlane.`;
  if (!CAMERA_CLEAR_FLAGS.includes(value.clearFlags)) return `${name}.clearFlags must be skybox, solidColor, depth or nothing.`;
  const color = value.backgroundColor;
  if (color === null || typeof color !== "object" || Array.isArray(color) ||
      Object.keys(color).some(key => !CHANNELS.includes(key)) || !CHANNELS.every(channel => finiteIn(color[channel], 0, 1)))
    return `${name}.backgroundColor must hold r, g, b and a between 0 and 1.`;
  if (!finiteIn(value.depth, -MAXIMUM_DEPTH, MAXIMUM_DEPTH)) return `${name}.depth must be a finite value.`;
  if (typeof value.audioListener !== "boolean") return `${name}.audioListener must be a boolean.`;
  return null;
}

export function carriesCamera(message) {
  return message?.hasCamera !== false && Object.hasOwn(message ?? {}, "camera");
}

/** The first reason a message's optional Camera fields are wrong, or null. */
export function validateOptionalCamera(message) {
  if (Object.hasOwn(message, "hasCamera") && typeof message.hasCamera !== "boolean") return "hasCamera must be a boolean.";
  if (message.hasCamera === true && !Object.hasOwn(message, "camera")) return "hasCamera requires a camera.";
  return carriesCamera(message) ? validateCamera(message.camera) : null;
}

function copyCamera(value) {
  const color = value.backgroundColor;
  return { projection: value.projection, fieldOfView: value.fieldOfView, orthographicSize: value.orthographicSize,
    nearClipPlane: value.nearClipPlane, farClipPlane: value.farClipPlane, clearFlags: value.clearFlags,
    backgroundColor: { r: color.r, g: color.g, b: color.b, a: color.a }, depth: value.depth,
    audioListener: value.audioListener };
}

/** The Camera fields of a row that carries one, spread-ready. */
export function cameraFieldOf(source) {
  return source && carriesCamera(source) ? { hasCamera: true, camera: copyCamera(source.camera) } : {};
}
