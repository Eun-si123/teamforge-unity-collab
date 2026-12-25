import { exactAssetMoves } from "./asset-moves.mjs";
import { buildManifest } from "./manifest.mjs";
import { throwIfDownloadCancelled } from "./errors.mjs";

const MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS = 12;
const MAXIMUM_PROJECT_UPDATE_PREVIEW_PATH_LENGTH = 512;
// These characters cause the Launcher's DisplayPath to show only "Path hidden".
// Skip them when choosing examples, not when counting signed changes.
const HIDDEN_PROJECT_UPDATE_PREVIEW_CHARACTERS = /[\p{Cc}\u061c\u200e\u200f\u2028-\u202e\u2066-\u206f]/u;

// Compare saved bytes only. Local file permissions may differ on Windows;
// a path-level match is not proof of equivalent Unity GUIDs or dependencies.
// Never write the local scan to the signed metadata or chunk cache.
export async function reviewGuestSavedWork(current, incoming, signal, captureRecheck) {
  throwIfDownloadCancelled(signal);
  let local, recheck;
  try {
    ({ manifest: local, assertSourceUnchanged: recheck } = await buildManifest({
      projectRoot: current.activePath,
      projectUuid: current.projectUuid,
      baselineRevision: current.baselineRevision,
      chunkSize: current.manifest.chunkSize,
      checkPublicationBudget: true,
      signal,
      retainSourceCheck: typeof captureRecheck === "function",
      store: { put() {} },
    }));
  } catch {
    throwIfDownloadCancelled(signal);
    // A changing source, unsupported local package or unreadable file does
    // not turn into a false "no edits" result. The existing receive path
    // still preserves the old folder and can be declined explicitly.
    return { state: "unavailable" };
  }
  throwIfDownloadCancelled(signal);
  const index = manifest => new Map(manifest.files.map(file => [file.path, file]));
  const base = index(current.manifest);
  const ours = index(local);
  const theirs = index(incoming);
  let localOnly = 0;
  let sameAsHost = 0;
  let differentOnBoth = 0;
  function compare(path) {
    const original = base.get(path)?.fileHash;
    const saved = ours.get(path)?.fileHash;
    const proposed = theirs.get(path)?.fileHash;
    if (saved === original) return;
    if (saved === proposed) sameAsHost++;
    else if (proposed === original) localOnly++;
    else differentOnBoth++;
  }
  for (const path of base.keys()) compare(path);
  for (const path of ours.keys()) if (!base.has(path)) compare(path);
  captureRecheck?.(recheck);
  const result = { state: "compared", localOnly, sameAsHost, differentOnBoth };
  // Choose examples from signed paths alone. Local changes only contribute
  // a count, even when the Guest renamed a file to a private filename.
  const moves = { count: 0, localDifferences: 0, examples: [] };
  function differs(path) {
    const saved = ours.get(path)?.fileHash;
    return saved !== base.get(path)?.fileHash && saved !== theirs.get(path)?.fileHash;
  }
  for (const { from, to } of exactAssetMoves(base, theirs)) {
    moves.count++;
    if ([from, to, from + ".meta", to + ".meta"].some(differs)) moves.localDifferences++;
    if (moves.examples.length < 3 && [from, to].every(path =>
      path.length <= MAXIMUM_PROJECT_UPDATE_PREVIEW_PATH_LENGTH && !HIDDEN_PROJECT_UPDATE_PREVIEW_CHARACTERS.test(path)))
      moves.examples.push({ from, to });
  }
  if (moves.count) result.assetMoves = moves;
  return result;
}

// Keep the existing signed change kinds and strict savedWork schema for
// older Launchers. A pair references two of the same twelve preview rows.
export function guestUpdatePreview(diff, { assetMoves, ...savedWork }) {
  const moveExamples = assetMoves?.examples ?? [];
  const groups = [
    ["added", diff.added], ["modified", diff.changed], ["removed", diff.deleted],
  ].flatMap(([kind, paths]) => {
    // A bulk import can fill all rows before the first Scene or Prefab.
    // Reserve one visible example of each per kind, not their .meta sidecars.
    const selected = kind === "modified" ? [] : moveExamples.map(pair => kind === "removed" ? pair.from : pair.to);
    const eligible = [];
    const featured = new Map();
    for (const filePath of paths) {
      if (filePath.length > MAXIMUM_PROJECT_UPDATE_PREVIEW_PATH_LENGTH) continue;
      const type = /\.(unity|prefab)$/i.exec(filePath)?.[1].toLowerCase();
      const reserve = type && !featured.has(type);
      if (eligible.length >= MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS && !reserve) continue;
      if (HIDDEN_PROJECT_UPDATE_PREVIEW_CHARACTERS.test(filePath)) continue;
      if (reserve) featured.set(type, filePath);
      if (eligible.length < MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS) eligible.push(filePath);
      if (eligible.length === MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS && featured.size === 2) break;
    }
    if (!eligible.length) return [];
    const reserved = new Set([...selected, ...featured.values()]);
    const choices = [...new Set([...reserved, ...eligible])];
    return [{ kind, choices, reserved: Math.max(1, reserved.size) }];
  });
  // At most six Scene/Prefab rows and three pairs. Keep the signed manifest order
  // within each kind after choosing the examples.
  let remaining = MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS - groups.reduce((sum, group) => sum + group.reserved, 0);
  const changes = groups.flatMap(({ kind, choices, reserved }) => {
    const examples = choices.slice(0, reserved + remaining).sort();
    remaining -= examples.length - reserved;
    return examples.map((filePath) => ({ kind, path: filePath }));
  });
  if (!assetMoves) return { changes, savedWork };
  const pairs = moveExamples.map(pair => ({
    from: changes.findIndex(row => row.kind === "removed" && row.path === pair.from),
    to: changes.findIndex(row => row.kind === "added" && row.path === pair.to),
  }));
  return { changes, savedWork, assetMoves: { count: assetMoves.count, localDifferences: assetMoves.localDifferences, pairs } };
}
