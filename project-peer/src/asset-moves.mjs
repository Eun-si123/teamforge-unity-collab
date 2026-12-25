// A review hint only. Both paths and both sidecars must actually move.
// Never infer Unity identity from a filename or read live metadata here.
export function* exactAssetMoves(before, after) {
  function uniqueMetadata(files) {
    const result = new Map();
    for (const file of files.values()) {
      if (!file.path.endsWith(".meta")) continue;
      // A duplicated .meta fingerprint is ambiguous even if only one of
      // those paths is added or deleted.
      result.set(file.fileHash, result.has(file.fileHash) ? null : file.path);
    }
    return result;
  }
  // Most updates have no deleted asset pair. Index sidecars only on demand.
  let oldMeta, newMeta;
  const equal = (a, b) => a && b && a.fileHash === b.fileHash &&
    a.kind === b.kind && a.script === b.script && a.executable === b.executable;
  for (const from of before.keys()) {
    if (!from.startsWith("Assets/") || from.endsWith(".meta") || after.has(from) || after.has(from + ".meta")) continue;
    const meta = before.get(from + ".meta");
    if (!meta || meta.size === 0) continue;
    oldMeta ??= uniqueMetadata(before);
    if (oldMeta.get(meta.fileHash) !== meta.path) continue;
    newMeta ??= uniqueMetadata(after);
    const toMeta = newMeta.get(meta.fileHash);
    if (!toMeta || before.has(toMeta)) continue;
    const to = toMeta.slice(0, -5);
    if (!to.startsWith("Assets/") || to.endsWith(".meta") || before.has(to) ||
        !equal(before.get(from), after.get(to)) || !equal(meta, after.get(toMeta))) continue;
    yield { from, to };
  }
}
