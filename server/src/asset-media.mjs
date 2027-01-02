import { createHash } from "node:crypto";
import { MAXIMUM_FILE_BYTES, hasLiveAssetReference, isAssetPath, isReplacedList, noteWithdrawn, replacedHashes, textOf, versionsBefore } from "./asset-files.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// Images, sounds, videos, models, fonts, Sprite Atlases, text and shaders someone puts into the Project
// during this Session, and Terrain and NavMesh data someone paints or bakes, with
// the import settings Unity keeps beside each in its .meta file (#1143). The Session holds only what a file is: its GUID, path, SHA-256,
// size and .meta text. The contents are in the MediaStore and travel in chunks
// that the receiver asks for one by one, so other edits go in between. As with
// asset files, the first version made from another stays, and a later one
// that was made from the same is refused.
// C# scripts go the same way, to Editors that ask their user before they get
// any of one: whatever is in a script runs on that computer.

const MAXIMUM_FILES = 4_096;
// Small beside the 32 MiB a stored Session can have.
export const MAXIMUM_ASSET_MEDIA_STATE_BYTES = 2_097_152;
export const MAXIMUM_CHUNK_BYTES = 524_288;
const MINIMUM_CHUNK_BYTES = 16_384;
/** A chunk's message holds this much besides its data. */
const CHUNK_ENVELOPE_BYTES = 2_048;
/** As much of a file's start as its type is told from. */
export const HEAD_BYTES = 4_096;
export const ASSET_GUID = /^(?!0{32}$)[0-9a-f]{32}$/;
const SHA256 = /^[0-9a-f]{64}$/;
// The Project Baseline leaves these folders and files out.
const PRIVATE = /(?:^|\/)(?:(?:secrets|node_modules)\/|(?:\.env|credentials)(?:\.[^/]*)?$|(?:(?:teamforge-)?owner-key(?:\.[^/]*)?|teamforgeproject)\.json$)|[/_.-](?:bearer|auth|transfer|server)[_-]?(?:token|secret)(?=[_.-][^/]*$)/i;
// Those that YAML takes for a new line too.
const UNPRINTABLE = /[\u0000-\u0009\u000b-\u001f\u007f-\u009f\u2028\u2029]/;
// One setting to a line, as Unity writes them: none is hidden in another or written another way.
const SETTING = /^  (?:[A-Za-z_][A-Za-z0-9_]*:(?: |$)|- |  )/;

const startsWith = (...starts) => head => starts.some(start => head.subarray(0, start.length).equals(Buffer.from(start, "latin1")));
const chunkFile = (outer, ...inner) => head => startsWith(...outer)(head) && inner.includes(head.toString("latin1", 8, 12));
const isPicture = startsWith("\x89PNG\r\n\x1a\n", "\xff\xd8\xff", "II*\0", "MM\0*", "8BPS", "\x76\x2f\x31\x01", "#?", "BM", "GIF8");
// A TGA has no name for itself, but few values its header can have.
const isTga = head => head.length > 18 && head[1] <= 1 && [1, 2, 3, 9, 10, 11].includes(head[2]) && [8, 15, 16, 24, 32].includes(head[16]);
const isMp3 = head => startsWith("ID3")(head) || head.some((byte, index) => byte === 0xff && (head[index + 1] & 0xe0) === 0xe0);
const isSound = head => chunkFile(["RIFF", "RF64"], "WAVE")(head) || chunkFile(["FORM"], "AIFF", "AIFC")(head) || startsWith("OggS", "fLaC")(head);

// Unity's own file of a Terrain, NavMesh, Mesh, texture, baked lighting or occlusion or, when it is too large
// for an asset file, a ScriptableObject: as text, or binary, where the version of
// Unity follows a header of one of two lengths.
const DATA_TEXT = /^%YAML 1\.1\r?\n%TAG !u! tag:unity3d\.com,2011:\r?\n--- !u!(?:21|28|43|89|114|117|156|187|238|363|1120) &/;
const UNITY_VERSION = /^[0-9]{1,5}\.[0-9]{1,3}\.[0-9]{1,3}[a-z][0-9]{1,3}\0/;
const isData = head => DATA_TEXT.test(head.toString("latin1", 0, 128)) ||
  (head.length > 64 && [20, 48].some(at => UNITY_VERSION.test(head.toString("latin1", at, at + 32))));

// A Sprite Atlas, which only names the images in it.
const ATLAS_TEXT = /^%YAML 1\.1\r?\n%TAG !u! tag:unity3d\.com,2011:\r?\n--- !u!(?:612988286|687078895) &/;
const isAtlas = head => ATLAS_TEXT.test(head.toString("latin1", 0, 128));
const isVideo = head => ["ftyp", "moov", "mdat", "wide", "free", "skip"].includes(head.toString("latin1", 4, 8)) || startsWith("\x1a\x45\xdf\xa3")(head) ||
  chunkFile(["RIFF"], "AVI ")(head);

// The importers that Unity has in C#, each named by its script and never by one of the Project.
const SCRIPTED = "ScriptedImporter";
const madeBy = (fileId, guid, type) => `  script: {fileID: ${fileId}, guid: ${guid}, type: ${type}}`;
const isAny = () => true;
// With this setting Unity writes a C# script from it, to a place under Assets
// that is given from there or from the folder of the file.
const ACTIONS = /\.inputactions$/i;
const WRITES_CODE = "  generateWrapperCode: 1";
const WRITTEN = /^ {2}wrapperCodePath:(?: (?:(?!.*\.\.)[^\s/\\:"'][^\\:"'\p{C}]*\.cs)?)?$/iu;
const isPlainText = head => !head.includes(0);

// Unity reads a picture or sound by its contents, whatever its name says, so
// one kind of picture under another's extension is fine.
const KINDS = [
  { path: /\.(?:png|jpe?g|tiff?|psd|exr|hdr|bmp|gif)$/i, importer: "TextureImporter", isKind: isPicture },
  { path: /\.tga$/i, importer: "TextureImporter", isKind: head => isPicture(head) || isTga(head) },
  { path: /\.(?:wav|ogg|aiff?|flac)$/i, importer: "AudioImporter", isKind: isSound },
  { path: /\.mp3$/i, importer: "AudioImporter", isKind: head => isSound(head) || isMp3(head) },
  { path: /\.fbx$/i, importer: "ModelImporter", isKind: startsWith("Kaydara FBX Binary", "; FBX") },
  { path: /\.(?:mp4|m4v|mov|webm|avi)$/i, importer: "VideoClipImporter", isKind: isVideo },
  { path: /\.spriteatlasv2$/i, importer: "SpriteAtlasImporter", isKind: isAtlas },
  { path: /\.spriteatlas$/i, importer: "NativeFormatImporter", isKind: isAtlas },
  // Lines of plain text, with nothing they have to begin with.
  { path: /\.(?:obj|dae)$/i, importer: "ModelImporter", isKind: isPlainText },
  // The colors and pictures of an .obj.
  { path: /\.mtl$/i, importer: "DefaultImporter", isKind: isPlainText },
  { path: /\.asset$/i, importer: "NativeFormatImporter", isKind: isData },
  { path: /\.[to]tf$/i, importer: "TrueTypeFontImporter", isKind: startsWith("\0\x01\0\0", "true", "OTTO", "ttcf") },
  // Whatever is in these is only read, by the Project's own scripts or for the graphics card.
  { path: /\.(?:txt|json|xml|yaml|csv|md|html?|bytes)$/i, importer: "TextScriptImporter", isKind: isAny },
  { path: /\.shader$/i, importer: "ShaderImporter", isKind: isAny },
  { path: /\.(?:hlsl|cginc)$/i, importer: "ShaderIncludeImporter", isKind: isAny },
  { path: /\.compute$/i, importer: "ComputeShaderImporter", isKind: isAny },
  { path: /\.shadergraph$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(11500000, "625f186215c104763be7675aa2d941aa", 3)] },
  { path: /\.shadersubgraph$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(11500000, "60072b568d64c40a485e0fc55012dc9f", 3)] },
  { path: /\.uxml$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(13804, "0000000000000000e000000000000000", 0)] },
  { path: /\.uss$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(12385, "0000000000000000e000000000000000", 0)] },
  { path: /\.tss$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(12388, "0000000000000000e000000000000000", 0)] },
  // Unity reads this one itself since 6.3.
  { path: /\.svg$/i, importer: SCRIPTED, isKind: isAny, settings: [madeBy(12408, "0000000000000000e000000000000000", 0)] },
  // Drawn in layers, for the 2D packages, which make a Prefab of the Sprites in one.
  { path: /\.ase(?:prite)?$/i, importer: SCRIPTED, isKind: head => startsWith("\xe0\xa5")(head.subarray(4)), settings: [madeBy(11500000, "62a9f0aa5b59740cfbadc7e5f9823bb0", 3)] },
  { path: /\.psb$/i, importer: SCRIPTED, isKind: startsWith("8BPS\0\x02"), settings: [madeBy(11500000, "b2a9591990af98743ba3ff7cf1000886", 3)] },
  // For Unity's glTFast package. A .gltf needs other files beside it.
  { path: /\.glb$/i, importer: SCRIPTED, isKind: startsWith("glTF\x02\0\0\0"), settings: [madeBy(11500000, "715df9372183c47e389bb6e19fbc3b52", 3)] },
  { path: /\.vfx$/i, importer: "VisualEffectImporter", isKind: isPlainText },
  { path: ACTIONS, importer: SCRIPTED, isKind: isAny,
    settings: [madeBy(11500000, "8404be70184654265930450def6a9037", 3), ["  generateWrapperCode: 0", WRITES_CODE]] },
  { path: /\.cs$/i, importer: "MonoImporter", isKind: isPlainText, isCode: true },
  { path: /\.asmdef$/i, importer: "AssemblyDefinitionImporter", isKind: isPlainText, isCode: true },
  { path: /\.asmref$/i, importer: "AssemblyDefinitionReferenceImporter", isKind: isPlainText, isCode: true },
];
// Unity copies what is in here into a build as it is.
const COPIED = /^Assets\/StreamingAssets\//;
const kindOf = path => KINDS.find(kind => kind.path.test(path));

/** One that is the same on every computer and that the Project Baseline takes too. */
export const isPortablePath = path => path.normalize("NFC") === path && !PRIVATE.test(path);

export const isMediaPath = path => isAssetPath(path) && isPortablePath(path) && kindOf(path) !== undefined;

/** Whether this is code that runs on the computer of everyone who takes it. */
export const isCodePath = path => typeof path === "string" && kindOf(path)?.isCode === true;

/** Whether whoever takes this file gets code with it, also when Unity writes that from the file. */
export const isCode = ({ path, meta }) => isCodePath(path) ||
  (typeof path === "string" && ACTIONS.test(path) && metaTextOf(meta)?.split("\n").includes(WRITES_CODE) === true);

/** Whether a file that begins like this is what its extension says. */
export const isMediaContent = (path, head) => kindOf(path).isKind(head);

/** The largest chunk that fits both messages it can travel in, or 0 when they are too small. */
export function mediaChunkBytes(inboundBytes, outboundBytes) {
  const bytes = Math.min(MAXIMUM_CHUNK_BYTES, Math.floor((Math.min(inboundBytes, outboundBytes) - CHUNK_ENVELOPE_BYTES) / 4) * 3);
  return bytes >= MINIMUM_CHUNK_BYTES ? bytes : 0;
}

const metaTextOf = meta => textOf(meta)?.replaceAll("\r\n", "\n") ?? null;

// One importer that only holds settings: the one Unity has for this extension.
function isMeta(text, asset, path) {
  const { importer, settings = [], isCode: isScript } = COPIED.test(path) ? { importer: "DefaultImporter" } : kindOf(path);
  if (!text || UNPRINTABLE.test(text)) return false;
  const [version, guid, ...lines] = text.split("\n");
  const top = lines.filter(line => line !== "" && !line.startsWith(" "));
  // Unity writes none for a script that has the settings of a new one.
  if (isScript && lines.every(line => line === "")) top.push(`${importer}:`);
  return version === "fileFormatVersion: 2" && guid === `guid: ${asset}` && top.pop() === `${importer}:` &&
    (settings.length === 0 || lines.slice(lines.indexOf(`${importer}:`) + 1).every((line, index) => line === "" || (SETTING.test(line) && (index > 0 || line[2] !== " ")))) &&
    settings.every(setting => {
      const allowed = [setting].flat();
      const given = lines.filter(line => line.startsWith(allowed[0].slice(0, allowed[0].indexOf(":") + 1)));
      return given.length === 1 && allowed.includes(given[0]);
    }) &&
    (!lines.includes(WRITES_CODE) || lines.every(line => !line.startsWith("  wrapperCodePath:") || WRITTEN.test(line))) &&
    top.every(line => /^(?:timeCreated: [0-9]{1,13}|licenseType: [A-Za-z]{1,16})$/.test(line));
}

/** Names one version of a file and its settings. */
export const assetMediaHash = ({ sha256, meta }) =>
  createHash("sha256").update(`${sha256}\n${metaTextOf(meta)}`).digest("hex").slice(0, 32);

const bytesOf = file => Buffer.byteLength(JSON.stringify(file));
const copyOf = ({ asset, path, sha256, size, meta, replaces, by }) =>
  Object.freeze({ asset, path, sha256, size, meta, ...(replaces === undefined ? {} : { replaces }), ...(by === undefined ? {} : { by }) });

function mediaError(file) {
  if (typeof file.asset !== "string" || !ASSET_GUID.test(file.asset)) return "asset must be the GUID of a Project asset.";
  if (!isMediaPath(file.path)) return "path must be an image, sound, video, model, font, Sprite Atlas, text, shader, script or .asset file under Assets.";
  if (typeof file.sha256 !== "string" || !SHA256.test(file.sha256)) return "sha256 must be 64 lowercase hexadecimal characters.";
  if (!Number.isSafeInteger(file.size) || file.size < 1) return "size must be the number of bytes in the file.";
  if (typeof file.meta !== "string" || bytesOf({ ...file, replaces: undefined, by: undefined }) > MAXIMUM_FILE_BYTES)
    return `The import settings of a file must be at most ${MAXIMUM_FILE_BYTES} bytes.`;
  if (!isMeta(metaTextOf(file.meta), file.asset, file.path)) return "meta must be the compressed .meta file of this asset, with Unity's own importer for it.";
  if (file.by !== undefined && validateText(file.by, "by", 64)) return "by must be the name of whoever sent a script.";
  return file.replaces === undefined || isReplacedList(file.replaces) ? null : "A file names the one it replaces by its hash.";
}

export const isMediaWithdrawal = message => message.sha256 === "";

/** An empty sha256 requests withdrawal of this version from future joins. */
export function validateAssetMedia(message) {
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (message.replaces === undefined ? null : "replaces is the Coordinator's to say.") ??
    (isMediaWithdrawal(message) && typeof message.asset === "string" && ASSET_GUID.test(message.asset) ? null
      : mediaError({ ...copyOf(message), by: undefined, replaces: message.changedFrom ? [message.changedFrom] : undefined }));
}

/** The contents this Session needs. */
export const mediaContents = session => new Set(Array.from(session.assetMedia.values(), file => file.sha256));

/**
 * "added", "changed", "kept" when nothing changed, "removed", "wanted" while
 * the contents are not here, or why the Session cannot take it. Changes the
 * Session only when `commit` is true. `session.members` says whose name a
 * script has, for whoever is asked about it.
 */
export function assetMediaOutcome(session, message, { maxAssetMediaFileBytes, maxAssetMediaSessionBytes }, commit = false) {
  const prior = session.assetMedia.get(message.asset);
  if (isMediaWithdrawal(message)) {
    if (!prior) return "kept";
    // Of what it was before a teammate changed it. Nobody deleted this one.
    if (message.changedFrom && message.changedFrom !== assetMediaHash(prior)) return "asset_media_outdated";
    // A local deletion cannot retire a texture, model or other data still
    // needed by a live edit. Keep the existing withdrawal policy for code.
    if (!isCode(prior) && hasLiveAssetReference(session, message.asset)) return "kept";
    if (commit) {
      put(session, message.asset, prior, null);
      noteWithdrawn(session, message.asset, prior, assetMediaHash(prior));
    }
    return "removed";
  }
  const by = isCode(message) ? session.members.get(message.userId)?.presence.displayName : undefined;
  let file = copyOf({ ...message, by, replaces: versionsBefore(session, message.asset, message.changedFrom) });
  if (prior) {
    const was = assetMediaHash(prior);
    if (assetMediaHash(message) === was) return session.mediaStore.has(prior.sha256, prior.size) ? "kept" : "wanted";
    // Made from another version than everyone has: a teammate was faster.
    if (message.changedFrom !== was) return "asset_media_outdated";
    file = copyOf({ ...message, by, replaces: replacedHashes(prior, was) });
  }
  if (message.size > maxAssetMediaFileBytes) return "asset_media_too_large";
  const sizes = new Map([[file.sha256, file.size]]);
  for (const other of session.assetMedia.values()) if (other !== prior) sizes.set(other.sha256, other.size);
  let bytes = session.mediaStore.uploadingBytes(file.sha256);
  for (const size of sizes.values()) bytes += size;
  if (bytes > maxAssetMediaSessionBytes || (!prior && session.assetMedia.size >= MAXIMUM_FILES) ||
      session.assetMediaStateBytes + bytesOf(file) - (prior ? bytesOf(prior) : 0) > MAXIMUM_ASSET_MEDIA_STATE_BYTES) return "asset_media_limit";
  if (!session.mediaStore.has(file.sha256, file.size))
    return session.mediaStore.hasRoomFor(file.sha256, file.size) ? "wanted" : "asset_media_disk_full";
  if (commit) put(session, message.asset, prior, file);
  return prior ? "changed" : "added";
}

function put(session, asset, prior, file) {
  if (prior) session.assetMediaStateBytes -= bytesOf(prior);
  if (file) {
    session.assetMediaStateBytes += bytesOf(file);
    session.assetMedia.set(asset, file);
  } else session.assetMedia.delete(asset);
}

export function restoreAssetMedia(session, files) {
  if (files === undefined) return;
  const isValid = file => file !== null && typeof file === "object" && !mediaError(copyOf(file)) && !session.assetMedia.has(file.asset);
  if (!Array.isArray(files) || files.length > MAXIMUM_FILES) throw new Error("The stored realtime Session has invalid media files.");
  for (const file of files) {
    if (!isValid(file)) throw new Error("The stored realtime Session has invalid media files.");
    put(session, file.asset, undefined, copyOf(file));
  }
}
