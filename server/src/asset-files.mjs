import { ASSET_REFERENCE } from "./component-value-field.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// Asset files someone made during this Session, such as a new Material, so
// that teammates have them before the next Project Baseline (#1143). Only
// small text files of Unity's own that hold data: no scripts, no importers.
// The first file of a GUID stays; its values change through asset edits.

const MAXIMUM_FILES = 1_024;
const MAXIMUM_FILE_BYTES = 49_152;
const MAXIMUM_SESSION_BYTES = 4_194_304;
const MAXIMUM_PATH_LENGTH = 200;
const EXTENSION = /\.(?:mat|asset|physicMaterial|physicsMaterial2D|terrainlayer|lighting)$/i;
// Letters every file system takes, and nothing Unity hides or ignores.
const SEGMENT = /^[^\s.\\/:*?"<>|\p{Cc}](?:[^\\/:*?"<>|\p{Cc}]*[^\s.~\\/:*?"<>|\p{Cc}])?$/u;
const RESERVED = /^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)/i;
const HEADER = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!";
// Material, MonoBehaviour (a ScriptableObject), the two physics materials,
// Terrain Layer and Lighting Settings.
const CLASSES = new Set(["21", "114", "134", "62", "1953259897", "850595691"]);

const bytesOf = file => Buffer.byteLength(JSON.stringify(file));

export function isNewAssetPath(path) {
  if (typeof path !== "string" || path.length > MAXIMUM_PATH_LENGTH || !path.isWellFormed() || !EXTENSION.test(path)) return false;
  const [root, ...names] = path.split("/");
  return root === "Assets" && names.length > 0 && names.every(name => SEGMENT.test(name) && !RESERVED.test(name));
}

function fileError(file) {
  if (typeof file.asset !== "string" || !ASSET_REFERENCE.test(file.asset)) return "asset must name a Project asset by GUID and local file id.";
  if (!isNewAssetPath(file.path)) return "path must be a Material, ScriptableObject or similar file under Assets.";
  if (typeof file.text !== "string" || !file.text.isWellFormed() || !file.text.startsWith(HEADER)) return "text must be a Unity text asset.";
  for (const [, id] of file.text.matchAll(/^--- !u!(\S*)/gm))
    if (!CLASSES.has(id)) return "text holds an object of a type that is not shared this way.";
  return bytesOf(file) <= MAXIMUM_FILE_BYTES ? null : `A new asset file must be at most ${MAXIMUM_FILE_BYTES} bytes.`;
}

const guidOf = asset => asset.slice(0, 32);
const copyOf = ({ asset, path, text }) => Object.freeze({ asset, path, text });

/** An empty text takes the file back: whoever joins later does not get it. */
export function validateAssetFile(message) {
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (message.text === "" && typeof message.asset === "string" && ASSET_REFERENCE.test(message.asset) ? null : fileError(copyOf(message)));
}

/** "added", "kept" when nothing changed, or why the Session cannot hold it. */
export function commitAssetFile(session, message) {
  const guid = guidOf(message.asset);
  const prior = session.assetFiles.get(guid);
  if (message.text === "") {
    if (!prior) return "kept";
    session.assetFiles.delete(guid);
    session.assetFileBytes -= bytesOf(prior);
    return "removed";
  }
  if (prior) return "kept";
  const file = copyOf(message);
  const bytes = session.assetFileBytes + bytesOf(file);
  if (session.assetFiles.size >= MAXIMUM_FILES || bytes > MAXIMUM_SESSION_BYTES) return "asset_files_limit";
  session.assetFiles.set(guid, file);
  session.assetFileBytes = bytes;
  return "added";
}

export function restoreAssetFiles(session, files) {
  if (files === undefined) return;
  if (!Array.isArray(files)) throw new Error("The stored realtime Session has invalid asset files.");
  for (const file of files)
    if (file === null || typeof file !== "object" || fileError(copyOf(file)) || commitAssetFile(session, file) !== "added")
      throw new Error("The stored realtime Session has invalid asset files.");
}
