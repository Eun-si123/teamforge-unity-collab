// A durable checkpoint is captured on every confirmed edit, but in a large
// Scene almost every object in it is unchanged. Handing the store the same
// deeply frozen copy of an unchanged row lets it reuse that row's canonical
// text instead of encoding it again (#1143).
//
// The fresh copy is always built and compared, so a row changed in place, by
// any path, gets a new frozen copy rather than a stale one.
export function frozenProjection(cache, source, fresh) {
  const previous = cache.get(source);
  if (previous !== undefined && samePlainValue(previous, fresh)) return previous;
  const frozen = deepFreeze(fresh);
  cache.set(source, frozen);
  return frozen;
}

function samePlainValue(left, right) {
  if (left === right) return true;
  if (left === null || right === null || typeof left !== "object" || typeof right !== "object" ||
      Array.isArray(left) !== Array.isArray(right)) return false;
  const keys = Object.keys(right);
  if (keys.length !== Object.keys(left).length) return false;
  for (const key of keys) {
    if (!Object.hasOwn(left, key) || !samePlainValue(left[key], right[key])) return false;
  }
  return true;
}

function deepFreeze(value) {
  if (value !== null && typeof value === "object" && !Object.isFrozen(value)) {
    for (const key of Object.keys(value)) deepFreeze(value[key]);
    Object.freeze(value);
  }
  return value;
}
