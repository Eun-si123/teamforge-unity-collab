import { createHash } from "node:crypto";
import { gunzipSync } from "node:zlib";
import { ASSET_REFERENCE } from "./component-value-field.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// Asset files someone made during this Session, such as a new Material,
// Prefab or Animator Controller, so that teammates have them before the next Project Baseline
// (#1143). Only text files of Unity's own that hold data: no scripts, no
// importers. The first file of a GUID stays: the values of a Material or
// ScriptableObject change through asset edits, and any other changed file says
// which one it was made from. A file travels compressed, as base64.

const MAXIMUM_FILES = 4_096;
export const MAXIMUM_FILE_BYTES = 49_152;
// A Scene or Prefab of a few hundred objects takes more than that, one of a few thousand no more than this.
const MAXIMUM_WHOLE_FILE_BYTES = 524_288;
const MAXIMUM_TEXT_BYTES = 8_388_608;
export const MAXIMUM_ASSET_FILE_BYTES = 4_194_304;
const MAXIMUM_PATH_LENGTH = 200;
const MAXIMUM_REPLACED = 32;
// Those whose values change one by one, and those that change as a whole.
const VALUES = /\.(?:mat|asset|physicMaterial|physicsMaterial2D|terrainlayer|lighting|signal|guiskin|brush|scenetemplate)$/i;
const WHOLE = /\.(?:prefab|anim|controller|overrideController|mask|playable|mixer|renderTexture|preset|shadervariants|flare|fontsettings|giparams)$/i;
// One made here goes with the objects it was first shared with. What changes in it
// after that is shared as those objects change.
const SCENE = /\.unity$/i;
// Letters every file system takes, and nothing Unity hides or ignores.
const SEGMENT = /^[^\s.\\/:*?"<>|\p{Cc}](?:[^\\/:*?"<>|\p{Cc}]*[^\s.~\\/:*?"<>|\p{Cc}])?$/u;
const RESERVED = /^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)/i;
const HEADER = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!";
const HASH = /^[0-9a-f]{32}$/;
const BASE64 = /^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/;
// Material, MonoBehaviour (a ScriptableObject), the two physics materials,
// Terrain Layer and Lighting Settings.
const CLASSES = new Set(["21", "114", "134", "62", "1953259897", "850595691"]);
// A Prefab, for one, holds Components of any type, but never code.
const WHOLE_CLASS = /^(?!115$)[0-9]{1,10}$/;

const bytesOf = file => Buffer.byteLength(JSON.stringify(file));

/** A path below Assets that every computer takes. */
export function isAssetPath(path) {
  if (typeof path !== "string" || path.length > MAXIMUM_PATH_LENGTH || !path.isWellFormed()) return false;
  const [root, ...names] = path.split("/");
  return root === "Assets" && names.length > 0 && names.every(name => SEGMENT.test(name) && !RESERVED.test(name));
}

export const isScenePath = path => SCENE.test(path);
export const isNewAssetPath = path => isAssetPath(path) && (VALUES.test(path) || WHOLE.test(path) || isScenePath(path));

/** The text of compressed base64, or null. */
export function textOf(data) {
  if (typeof data !== "string" || data.length === 0 || data.length > MAXIMUM_WHOLE_FILE_BYTES || !BASE64.test(data)) return null;
  try {
    return new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(gunzipSync(Buffer.from(data, "base64"), { maxOutputLength: MAXIMUM_TEXT_BYTES }));
  } catch {
    return null;
  }
}

/** Names what a file says, whichever line endings a computer gave it. */
export const assetFileHash = data => createHash("sha256").update(textOf(data).replaceAll("\r\n", "\n")).digest("hex").slice(0, 32);

function fileError(file) {
  if (typeof file.asset !== "string" || !ASSET_REFERENCE.test(file.asset)) return "asset must name a Project asset by GUID and local file id.";
  if (!isNewAssetPath(file.path)) return "path must be a Material, ScriptableObject, Prefab, Scene, animation or similar file under Assets.";
  const isWhole = WHOLE.test(file.path);
  const limit = isWhole || isScenePath(file.path) ? MAXIMUM_WHOLE_FILE_BYTES : MAXIMUM_FILE_BYTES;
  if (bytesOf({ ...file, replaces: undefined }) > limit) return `This new asset file must be at most ${limit} bytes.`;
  const text = textOf(file.data);
  if (!text?.startsWith(HEADER)) return "data must be a compressed Unity text asset.";
  for (const [, id] of text.matchAll(/^--- !u!(\S*)/gm))
    if (!(isWhole || isScenePath(file.path) ? WHOLE_CLASS.test(id) : CLASSES.has(id))) return "data holds an object of a type that is not shared this way.";
  if (file.replaces !== undefined && !(isWhole && isReplacedList(file.replaces)))
    return "Only a Prefab or another file that changes as a whole can replace an earlier one, named by its hash.";
  return null;
}

const guidOf = asset => asset.slice(0, 32);
const copyOf = ({ asset, path, data, replaces }) => Object.freeze({ asset, path, data, ...(replaces === undefined ? {} : { replaces }) });
// `changedFrom` names the file a changed one was made from.
const fileOf = message => copyOf({ ...message, replaces: !message.changedFrom ? undefined : [message.changedFrom] });

// Retain sources that current, canonical live edits still depend on. A
// local withdrawal is not a shared deletion. Saved-file dependency discovery
// is separate; do not guess references from arbitrary text.
export function hasLiveAssetReference(session, guid) {
  const slotPrefix = guid + ":";
  const refPrefix = "asset:" + slotPrefix;
  const isReference = v => v.kind === "reference" && v.value.startsWith(refPrefix);
  for (const row of session.hierarchyObjects.values()) {
    if (row.prefabAssetGuid === guid ||
        row.materials?.some(slot => slot.startsWith(slotPrefix)) ||
        row.componentEdits?.some(edit => edit.values.some(isReference))) return true;
  }
  for (const entry of session.assetEdits.values())
    if (guidOf(entry.asset) !== guid && entry.values.some(isReference)) return true;
  return false;
}

/** Empty data requests withdrawal from future joins. */
export function validateAssetFile(message) {
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (message.replaces === undefined ? null : "replaces is the Coordinator's to say.") ??
    (message.data === "" && typeof message.asset === "string" && ASSET_REFERENCE.test(message.asset) ? null : fileError(fileOf(message)));
}

/** What a changed file takes the place of, by hash. The first is what the Project Baseline has. */
export function replacedHashes(prior, was) {
  const replaced = [...(prior.replaces ?? []).filter(hash => hash !== was), was];
  if (replaced.length > MAXIMUM_REPLACED) replaced.splice(1, replaced.length - MAXIMUM_REPLACED);
  return replaced;
}

/**
 * Whoever has a withdrawn file still can bring it back. What it had been is
 * kept for that as long as the Session runs: whoever joins later with one of
 * those versions did not change it, and needs no copy of it.
 */
export function noteWithdrawn(session, guid, prior, was) {
  session.withdrawnVersions.delete(guid);
  session.withdrawnVersions.set(guid, replacedHashes(prior, was));
  if (session.withdrawnVersions.size > MAXIMUM_FILES) session.withdrawnVersions.delete(session.withdrawnVersions.keys().next().value);
}

/** What a file that nobody shares at the moment takes the place of. */
export function versionsBefore(session, guid, changedFrom) {
  const withdrawn = session.withdrawnVersions.get(guid);
  if (!withdrawn) return changedFrom ? [changedFrom] : undefined;
  return changedFrom ? replacedHashes({ replaces: withdrawn }, changedFrom) : withdrawn;
}

export const isReplacedList = value => Array.isArray(value) && value.length > 0 && value.length <= MAXIMUM_REPLACED &&
  value.every(hash => typeof hash === "string" && HASH.test(hash));

/** "added", "changed", "kept" when nothing changed, or why the Session cannot take it. */
export function commitAssetFile(session, message) {
  const guid = guidOf(message.asset);
  const prior = session.assetFiles.get(guid);
  if (message.data === "") {
    // Removing a local copy does not retire the shared Hierarchy. A late
    // joiner still needs its original Scene to resolve saved object IDs.
    if (!prior || (isScenePath(prior.path) && session.hierarchySceneIds.has(guid))) return "kept";
    // Of what it was before a teammate changed it. Nobody deleted this one.
    if (message.changedFrom && WHOLE.test(prior.path) && message.changedFrom !== assetFileHash(prior.data)) return "asset_file_outdated";
    if (hasLiveAssetReference(session, guid)) return "kept";
    session.assetFiles.delete(guid);
    if (WHOLE.test(prior.path)) noteWithdrawn(session, guid, prior, assetFileHash(prior.data));
    session.assetFileBytes -= bytesOf(prior);
    return "removed";
  }
  if (prior && !message.changedFrom) return "kept";
  let file = copyOf({ ...message, replaces: message.replaces ?? (WHOLE.test(message.path) ? versionsBefore(session, guid, message.changedFrom) : undefined) });
  if (prior) {
    const was = assetFileHash(prior.data);
    if (assetFileHash(message.data) === was) return "kept";
    // Made from another file than everyone has: a teammate was faster.
    if (message.changedFrom !== was || !WHOLE.test(prior.path)) return "asset_file_outdated";
    file = copyOf({ ...message, replaces: replacedHashes(prior, was) });
  }
  const bytes = session.assetFileBytes + bytesOf(file) - (prior ? bytesOf(prior) : 0);
  if ((!prior && session.assetFiles.size >= MAXIMUM_FILES) || bytes > MAXIMUM_ASSET_FILE_BYTES) return "asset_files_limit";
  session.assetFiles.set(guid, file);
  session.assetFileBytes = bytes;
  return prior ? "changed" : "added";
}

export function restoreAssetFiles(session, files) {
  if (files === undefined) return;
  if (!Array.isArray(files)) throw new Error("The stored realtime Session has invalid asset files.");
  for (const file of files)
    if (file === null || typeof file !== "object" || fileError(copyOf(file)) || commitAssetFile(session, file) !== "added")
      throw new Error("The stored realtime Session has invalid asset files.");
}
