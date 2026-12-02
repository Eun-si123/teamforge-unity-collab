import { TeamForgePeerError } from "./errors.mjs";
import { normalizeRelativePath } from "./path-policy.mjs";

const MAXIMUM_FOLDER_META_BYTES = 64 * 1024;
const decoder = new TextDecoder("utf-8", { fatal: true });

// File parents already materialize as directories. Only consider standalone
// Asset metadata whose sibling path is otherwise unoccupied, on any OS.
export function assetFolderCandidates(manifest) {
  const occupied = new Set();
  for (const { path } of manifest.files) {
    let relative = path.toLowerCase();
    if (!relative.startsWith("assets/")) continue;
    while (!occupied.has(relative)) {
      occupied.add(relative);
      const separator = relative.lastIndexOf("/");
      if (separator < 0) break;
      relative = relative.slice(0, separator);
    }
  }
  const candidates = new Map();
  for (const file of manifest.files) {
    if (file.kind !== "asset" || !file.path.startsWith("Assets/") || !file.path.endsWith(".meta") ||
        file.size === 0 || file.size > MAXIMUM_FOLDER_META_BYTES) continue;
    const folder = file.path.slice(0, -".meta".length);
    if (occupied.has(folder.toLowerCase())) continue;
    try { normalizeRelativePath(folder); }
    catch (error) {
      if (!(error instanceof TeamForgePeerError)) throw error;
      // The .meta name is valid, but its sibling might be unsafe on Windows.
      continue;
    }
    candidates.set(file.path, folder);
  }
  return candidates;
}

// Recognize only Unity's canonical folder header and optional DefaultImporter
// block. Contradictory top-level fields and other formats stay opaque files.
export function isUnityFolderMetadata(bytes) {
  let text;
  try { text = decoder.decode(bytes); }
  catch { return false; }
  const [format, guid, kind, importer, ...fields] = text.split(/\r?\n/u);
  if (format !== "fileFormatVersion: 2" || !/^guid: (?!0{32}$)[0-9a-f]{32}$/u.test(guid ?? "") ||
      kind !== "folderAsset: yes") return false;
  if (!importer) return fields.every(line => line.trim() === "");
  return importer === "DefaultImporter:" && fields.every(line => line === "" || line.startsWith("  "));
}
