import { validateVector3 } from "./protocol.mjs";

// A UI object's position is relative to its parent's rectangle, and a Screen
// Space Canvas is as large as each Editor's Game view. The same localPosition
// therefore lands in different places on two Editors. These five fields are
// the resolution-independent layout a RectTransform keeps in its Scene file,
// and they travel beside the Transform only on connections that negotiated
// supportsRectTransformLayout (#1143).
const VECTOR2_FIELDS = Object.freeze(["anchorMin", "anchorMax", "pivot", "sizeDelta"]);
const FIELDS = Object.freeze(["anchoredPosition", ...VECTOR2_FIELDS]);
const LIMIT = 1_000_000_000;

function validateVector2(value, name) {
  if (value === null || typeof value !== "object" || Array.isArray(value) ||
      Object.keys(value).some(key => key !== "x" && key !== "y")) {
    return `${name} must be a vector object with x and y.`;
  }
  for (const axis of ["x", "y"]) {
    if (!Number.isFinite(value[axis]) || Math.abs(value[axis]) > LIMIT) {
      return `${name}.${axis} must be a finite coordinate within the safety limit.`;
    }
  }
  return null;
}

/** The first reason this rectLayout is not one, or null. */
export function validateRectLayout(value, name = "rectLayout") {
  if (value === null || typeof value !== "object" || Array.isArray(value)) {
    return `${name} must be an object.`;
  }
  const unknown = Object.keys(value).find(key => !FIELDS.includes(key));
  if (unknown) return `${name}.${unknown} is not a RectTransform layout field.`;
  return validateVector3(value.anchoredPosition, `${name}.anchoredPosition`) ??
    VECTOR2_FIELDS.reduce((error, field) => error ?? validateVector2(value[field], `${name}.${field}`), null);
}

export function copyRectLayout(value) {
  const copy2 = vector => ({ x: vector.x, y: vector.y });
  return {
    anchoredPosition: { x: value.anchoredPosition.x, y: value.anchoredPosition.y, z: value.anchoredPosition.z },
    anchorMin: copy2(value.anchorMin),
    anchorMax: copy2(value.anchorMax),
    pivot: copy2(value.pivot),
    sizeDelta: copy2(value.sizeDelta),
  };
}

/**
 * The first reason a message's optional UI layout fields are wrong, or null.
 * Unity's JsonUtility cannot leave a nested object out, so a row says
 * hasRectLayout: true when it carries one, and an Editor that has no layout
 * to send writes hasRectLayout: false beside an all-zero rectLayout, which
 * then means nothing. A client that can omit fields may send rectLayout alone.
 */
export function validateOptionalRectLayout(message) {
  if (Object.hasOwn(message, "hasRectLayout") && typeof message.hasRectLayout !== "boolean") {
    return "hasRectLayout must be a boolean.";
  }
  if (message.hasRectLayout === true && !Object.hasOwn(message, "rectLayout")) {
    return "hasRectLayout requires a rectLayout.";
  }
  return carriesRectLayout(message) ? validateRectLayout(message.rectLayout) : null;
}

export function carriesRectLayout(message) {
  return message.hasRectLayout !== false && Object.hasOwn(message, "rectLayout");
}

/** The UI layout fields of a row that carries one, spread-ready. */
export function rectLayoutFieldOf(source) {
  return source && carriesRectLayout(source)
    ? { hasRectLayout: true, rectLayout: copyRectLayout(source.rectLayout) } : {};
}
