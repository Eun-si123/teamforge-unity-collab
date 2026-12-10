// Shared "exact own key set" predicate for bounded record validation.
//
// Several trust boundaries (Guest trust pins, managed-root markers, Guest state
// markers, bootstrap invites, managed current pointers, lock owner records and
// the Windows identity fence) each reject a record that carries a missing or
// unsupported field. Their key-set test was the same expression in seven places:
// a non-null, non-array object whose enumerable own string keys, sorted, equal
// the expected keys, sorted.
//
// Only that key-set question lives here. Each caller keeps its own value
// formats, error codes, messages, durability and ownership rules, because a
// shared name does not make those contracts equal:
// - the managed-project atomic writer offers an fsync/flush option that the
//   project-peer writer does not, so the two writers stay separate;
// - the Guest bridge frame check accepts optional keys, so it keeps its own
//   subset test;
// - the Guest bridge and human CLI argument parsers read different protocols.
export function hasExactOwnKeys(value, expectedKeys) {
  return Boolean(value) && typeof value === "object" && !Array.isArray(value) &&
    JSON.stringify(Object.keys(value).sort()) === JSON.stringify([...expectedKeys].sort());
}
