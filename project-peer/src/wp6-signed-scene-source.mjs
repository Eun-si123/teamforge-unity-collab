// WP6 source-only, read-only verified published *bytes* bridge.
// This does not parse Unity YAML, establish in-memory Component values,
// mutate active files, or authorize a realtime Inspector operation.
import { createHash } from "node:crypto";
import { types as nodeTypes } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { inspectPrefabSlots, inspectSingleTransformSource, inspectSourceRoot } from "./wp6-prefab-slots.mjs";
import { fail } from "./errors.mjs";
import { validateManifest } from "./manifest.mjs";
import { normalizeRelativePath } from "./path-policy.mjs";

const SCENE_GUID = /^[0-9a-f]{32}$/u;
const SHA256 = /^[0-9a-f]{64}$/u;
const MAX_SCENE_BYTES = 128 * 1024 * 1024;
const MAX_META_BYTES = 64 * 1024;
const MAX_FILE_CHUNKS = 2048;
const BASELINE_KEYS = Object.freeze([
  "projectId", "projectUuid", "baselineRevision",
  "manifestHash", "descriptorHash", "ownerKeyId",
]);
const NO_SCENE_CONTENT_ATTESTATION = "signed_manifest_scene_bytes_verified_unparsed";

function pinnedBaseline(value) {
  if (!value || typeof value !== "object" || Array.isArray(value) ||
      nodeTypes.isProxy(value)) return false;
  const prototype = Object.getPrototypeOf(value);
  if (prototype !== Object.prototype && prototype !== null) return false;
  const fields = Object.getOwnPropertyDescriptors(value);
  const keys = Reflect.ownKeys(fields);
  return keys.length === BASELINE_KEYS.length && keys.every(key =>
    typeof key === "string" && BASELINE_KEYS.includes(key) &&
    fields[key].enumerable && Object.hasOwn(fields[key], "value"));
}

function inertStoredPublication(value) {
  if (!value || typeof value !== "object" || Array.isArray(value) ||
      nodeTypes.isProxy(value)) return false;
  const prototype = Object.getPrototypeOf(value);
  if (prototype !== Object.prototype && prototype !== null) return false;
  const descriptors = Object.getOwnPropertyDescriptors(value);
  return ["manifest", "descriptor", "store"].every(key =>
    Object.hasOwn(descriptors, key) &&
    descriptors[key].enumerable &&
    Object.hasOwn(descriptors[key], "value"));
}

function validScenePath(scenePath) {
  if (typeof scenePath !== "string" || scenePath.length > 1024 ||
      !scenePath.startsWith("Assets/") || !scenePath.endsWith(".unity")) return false;
  try {
    return normalizeRelativePath(scenePath) === scenePath;
  } catch {
    return false;
  }
}

function validatedFile(files, filePath, maxBytes) {
  const matches = files.filter(file => file.path === filePath);
  if (matches.length !== 1 || matches[0].kind !== "asset") {
    fail("wp6_scene_source_missing", "The exact Scene and its Unity .meta asset must be present in the signed Manifest.");
  }
  return snapshotFile(matches[0], maxBytes);
}

function snapshotFile(file, maxBytes) {
  if (!Number.isSafeInteger(file.size) || file.size < 1 || file.size > maxBytes ||
      !SHA256.test(file.fileHash) || !Array.isArray(file.chunks) ||
      file.chunks.length < 1 || file.chunks.length > MAX_FILE_CHUNKS) {
    fail("wp6_scene_source_limit", "Scene or Unity metadata exceeds its bounded verification budget.");
  }
  // Copy the validated immutable facts before the first async chunk read.
  // No mutation of a caller's manifest can change which bytes are checked.
  return Object.freeze({
    size: file.size, fileHash: file.fileHash,
    chunks: Object.freeze(file.chunks.map(chunk => Object.freeze({
      hash: chunk.hash, size: chunk.size,
    }))),
  });
}

async function verifiedStoredBytes(file, store, collect = false) {
  const hash = createHash("sha256");
  const parts = collect ? [] : null;
  let position = 0;
  for (const chunk of file.chunks) {
    // Reuse the ChunkStore's opened-inode size and hash checks, never an
    // untrusted storage adapter or a direct unbounded readFile().
    const bytes = await ChunkStore.prototype.read.call(store, chunk.hash, chunk.size);
    position += bytes.length;
    if (position > file.size) {
      fail("wp6_scene_source_size_mismatch", "Signed Scene chunk bytes exceed the expected file size.");
    }
    hash.update(bytes);
    if (parts) parts.push(bytes);
  }
  if (position !== file.size || hash.digest("hex") !== file.fileHash) {
    fail("wp6_scene_source_hash_mismatch", "The reconstructed Scene asset differs from the signed Manifest entry.");
  }
  return parts ? Buffer.concat(parts, position) : null;
}

function verifiedMetaGuid(bytes) {
  // Unity's .meta file binds the Scene's GUID to the exact published asset
  // bytes. This is deliberately NOT a general Unity Scene/YAML parser.
  let content;
  try {
    content = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  } catch {
    fail("wp6_scene_meta_invalid", "Unity Scene metadata is not valid UTF-8.");
  }
  const lines = content.split(/\r?\n/u);
  let count = 0, sceneGuid = "";
  let fileFormatVersionCount = 0;
  for (const line of lines) {
    if (line.startsWith("guid:")) {
      count++;
      const match = /^guid: ([0-9a-f]{32})$/u.exec(line);
      if (!match) fail("wp6_scene_meta_invalid", "Unity metadata has a malformed Scene GUID.");
      sceneGuid = match[1];
    }
    if (line.startsWith("fileFormatVersion:")) {
      fileFormatVersionCount++;
      if (line !== "fileFormatVersion: 2") {
        fail("wp6_scene_meta_invalid", "Unexpected Unity metadata format.");
      }
    }
  }
  if (count !== 1 || fileFormatVersionCount !== 1 ||
      sceneGuid === "00000000000000000000000000000000") {
    fail("wp6_scene_meta_invalid", "Unity Scene metadata requires one canonical nonzero GUID.");
  }
  return sceneGuid;
}

// Narrow reusable binding of a Scene path to the GUID in its signed .meta
// asset. The caller must already hold a validated signed manifest and its own
// content-addressed ChunkStore; this re-reads only the bounded .meta bytes
// from verified chunks and never consults mutable working-tree files.
export async function readSignedSceneMetaGuid({ manifest, store, scenePath } = {}) {
  if (!validScenePath(scenePath) || !(store instanceof ChunkStore) ||
      !Array.isArray(manifest?.files)) {
    fail("wp6_scene_identity_invalid", "A signed manifest, its ChunkStore and a canonical Scene path are required.");
  }
  const metadataFile = validatedFile(manifest.files, scenePath + ".meta", MAX_META_BYTES);
  return verifiedMetaGuid(await verifiedStoredBytes(metadataFile, store, true));
}

function checkPin(expectedBaseline) {
  if (!pinnedBaseline(expectedBaseline) ||
      typeof expectedBaseline.projectId !== "string" ||
      expectedBaseline.projectId.length < 1 ||
      !UUID_PATTERN.test(expectedBaseline.projectUuid ?? "") ||
      !Number.isSafeInteger(expectedBaseline.baselineRevision) ||
      expectedBaseline.baselineRevision < 1 ||
      !SHA256.test(expectedBaseline.manifestHash) ||
      !SHA256.test(expectedBaseline.descriptorHash) ||
      !SHA256.test(expectedBaseline.ownerKeyId)) {
    fail("wp6_scene_baseline_untrusted", "The current server-pinned Project Baseline and Owner key are required.");
  }
}

function checkedPublication(publication, expectedBaseline) {
  if (!inertStoredPublication(publication) ||
      !(publication.store instanceof ChunkStore)) {
    fail("wp6_scene_source_config_invalid", "A real bounded content-addressed ChunkStore is required.");
  }

  const { manifest, descriptor, store } = publication;
  if (!manifest || !descriptor) {
    fail("wp6_scene_source_missing", "Signed Project baseline metadata is missing.");
  }
  // verifyDescriptor authenticates the signature and delegated Publisher
  // authorization under the trusted Owner pin; the expected hash is obtained
  // OUTSIDE the untrusted publication.
  validateDescriptor(descriptor, {
    expectedProjectId: expectedBaseline.projectId,
    expectedProjectUuid: expectedBaseline.projectUuid,
    expectedManifestHash: expectedBaseline.manifestHash,
    trustedOwnerKeyId: expectedBaseline.ownerKeyId,
  });
  if (descriptor.descriptorHash !== expectedBaseline.descriptorHash ||
      descriptor.baselineRevision !== expectedBaseline.baselineRevision) {
    fail("wp6_scene_baseline_mismatch", "The registered Publisher's exact Project Baseline has changed.");
  }
  validateManifest(manifest, {
    expectedProjectUuid: expectedBaseline.projectUuid,
    expectedManifestHash: expectedBaseline.manifestHash,
  });
  if (manifest.baselineRevision !== expectedBaseline.baselineRevision) {
    fail("wp6_scene_baseline_mismatch", "Signed manifest and Publisher Baseline revisions differ.");
  }

  return { store, files: manifest.files, expectedBaseline: { ...expectedBaseline } };
}

function checkedSceneInputs({
  publication, expectedBaseline, scenePath, sceneGuid,
  maxSceneBytes = MAX_SCENE_BYTES,
} = {}) {
  checkPin(expectedBaseline);
  if (!validScenePath(scenePath) || !SCENE_GUID.test(sceneGuid ?? "") ||
      sceneGuid === "00000000000000000000000000000000") {
    fail("wp6_scene_identity_invalid", "The saved Unity Scene needs a canonical asset path and nonzero GUID.");
  }
  if (!Number.isSafeInteger(maxSceneBytes) || maxSceneBytes < 1 || maxSceneBytes > MAX_SCENE_BYTES) {
    fail("wp6_scene_source_config_invalid", "A real bounded content-addressed ChunkStore is required.");
  }
  const input = checkedPublication(publication, expectedBaseline);
  const sceneFile = validatedFile(input.files, scenePath, maxSceneBytes);
  const metadataFile = validatedFile(input.files, scenePath + ".meta", MAX_META_BYTES);
  return { ...input, sceneFile, metadataFile, sceneGuid, scenePath };
}

// IMPORTANT: expectedBaseline must originate from the server-owned CURRENT
// Project Coordinator registry, not a peer's JSON and not the supplied
// descriptor. This API cross-checks a pinned Owner key + signed Baseline
// and reconstructs the actual .unity/.meta bytes from verified stored chunks.
// It makes no claim that a *loaded* Unity Scene or Collider snapshot matches
// those bytes. The user must still implement that independent attestation.
export async function verifyWp6PublishedSceneSource(args) {
  const { sceneFile, metadataFile, store, sceneGuid, scenePath, expectedBaseline } = checkedSceneInputs(args);
  // Metadata first: refuse a wrong asset identity before hashing a large Scene.
  const meta = await verifiedStoredBytes(metadataFile, store, true);
  if (verifiedMetaGuid(meta) !== sceneGuid) {
    fail("wp6_scene_guid_mismatch", "The signed Unity Scene metadata GUID differs from the expected Scene.");
  }
  await verifiedStoredBytes(sceneFile, store);

  return Object.freeze({
    status: NO_SCENE_CONTENT_ATTESTATION,
    projectUuid: expectedBaseline.projectUuid,
    baselineRevision: expectedBaseline.baselineRevision,
    manifestHash: expectedBaseline.manifestHash,
    descriptorHash: expectedBaseline.descriptorHash,
    scenePath, sceneGuid,
    sceneFileSha256: sceneFile.fileHash,
    sceneMetaSha256: metadataFile.fileHash,
    sceneFileBytes: sceneFile.size,
  });
}

// Optional offline inventory only. No caller-provided dependency list, local
// file reads, inferred live Editor state or permission to admit a Scene.
// expectedBaseline has the same Coordinator trust boundary as above.
export async function inspectWp6PublishedPrefabSlots({
  publication, expectedBaseline, scenePath, sceneGuid,
} = {}) {
  const input = checkedSceneInputs({ publication, expectedBaseline, scenePath, sceneGuid,
    maxSceneBytes: 1024 * 1024 });
  const { sceneFile, store, files } = input;
  const inventory = await readWp6PrefabInventory({ files, scenePath, sceneGuid,
    read: (_path, file) => verifiedStoredBytes(file, store, true) });
  return Object.freeze({
    status: "signed_saved_prefab_slots_only", scenePath, sceneGuid,
    manifestHash: input.expectedBaseline.manifestHash, descriptorHash: input.expectedBaseline.descriptorHash,
    sceneFileHash: sceneFile.fileHash, sceneMetaHash: input.metadataFile.fileHash,
    ...inventory,
  });
}

// This index verifies the signed metadata set, not the Editor's AssetDatabase.
// Caller supplies the pinned manifest and a reader verifying each exact entry.
async function indexPrefabSources(files, read) {
  const metadata = new Map(), assets = new Map();
  let metaBytes = 0, chunks = 0;
  // Snapshot before any await. Include non-Prefab metadata for ambiguity;
  // never pick the first path or assume the caller named every source.
  for (const file of files) {
    if (!/^(Assets|Packages)\//iu.test(file.path)) continue;
    const meta = /\.meta$/iu.test(file.path);
    if (!meta && !file.path.endsWith(".prefab")) continue;
    if (meta) metaBytes += file.size;
    chunks += file.chunks.length;
    if (metadata.size + assets.size >= 4096 || metaBytes > 4 * 1024 * 1024 || chunks > 8192) {
      fail("wp6_prefab_inventory_limit", "The signed metadata index exceeds the read-only inventory budget.");
    }
    if (meta) metadata.set(file.path, snapshotFile(file, MAX_META_BYTES));
    else if (file.kind === "asset" && file.path.startsWith("Assets/")) {
      assets.set(file.path, snapshotFile(file, 4 * 1024 * 1024));
    }
  }
  const byGuid = new Map();
  for (const [path, file] of metadata) {
    const guid = verifiedMetaGuid(await read(path, file));
    if (byGuid.has(guid)) fail("wp6_prefab_guid_ambiguous", "Duplicate GUID in the signed metadata index.");
    byGuid.set(guid, path.slice(0, -5));
  }
  function source(guid) {
    const path = byGuid.get(guid);
    const file = assets.get(path);
    if (!file || !metadata.has(path + ".meta")) {
      fail("wp6_prefab_source_missing", "The GUID has no exact signed Assets Prefab source.");
    }
    return { path, file, metaHash: metadata.get(path + ".meta").fileHash };
  }
  return { byGuid, source };
}

// Resolve the source asset before any placement exists. This does not inspect
// a Scene, attest loaded state, or validate an instance or override.
export async function readWp6PrefabAsset({ files, prefabGuid, read }) {
  if (typeof prefabGuid !== "string" || !SCENE_GUID.test(prefabGuid) || prefabGuid === "0".repeat(32)) {
    fail("wp6_prefab_identity_invalid", "Expected a canonical nonzero Prefab GUID.");
  }
  const { source } = await indexPrefabSources(files, read);
  const { path, file, metaHash } = source(prefabGuid);
  const root = inspectSingleTransformSource(await read(path, file));
  return { path, prefabGuid, fileHash: file.fileHash, metaHash, ...root };
}

// Same external Owner/Coordinator pin requirement as the Scene reader above.
// A signed source is not authority to instantiate a Prefab.
export async function inspectWp6PublishedPrefabAsset({ publication, expectedBaseline, prefabGuid } = {}) {
  checkPin(expectedBaseline);
  const input = checkedPublication(publication, expectedBaseline);
  const { fileHash, metaHash, sourceOwner, sourceTransform } = await readWp6PrefabAsset({
    files: input.files, prefabGuid, read: (_path, file) => verifiedStoredBytes(file, input.store, true),
  });
  const { projectUuid, baselineRevision, manifestHash, descriptorHash } = input.expectedBaseline;
  return Object.freeze({
    status: "signed_published_prefab_asset_only", projectUuid, baselineRevision, manifestHash, descriptorHash,
    prefabGuid, fileHash, metaHash, sourceOwner, sourceTransform,
    placementVerified: false, editorApplyVerified: false, networkWriteAuthorized: false,
  });
}

// Shape and budget only. The caller owns Manifest validation and the verified
// byte reader. This returns no signed status, Coordinator pin or write authority.
export async function readWp6PrefabInventory({ files, scenePath, sceneGuid, read }) {
  const sceneFile = validatedFile(files, scenePath, 1024 * 1024);
  const { byGuid, source } = await indexPrefabSources(files, read);
  if (byGuid.get(sceneGuid) !== scenePath) fail("wp6_scene_guid_mismatch", "Scene identity differs.");
  const { slots, ordinarySlots } = inspectPrefabSlots(await read(scenePath, sceneFile));
  const roots = new Map();
  let bytes = 0;
  for (const { guid } of slots) {
    if (roots.has(guid)) continue;
    const { path, file, metaHash } = source(guid);
    bytes += file.size;
    if (roots.size >= 64 || bytes > 16 * 1024 * 1024) {
      fail("wp6_prefab_inventory_limit", "The referenced Prefabs exceed the inventory budget.");
    }
    const root = inspectSourceRoot(await read(path, file));
    roots.set(guid, { path, fileHash: file.fileHash, metaHash, ...root });
  }
  return Object.freeze({
    ordinarySlots: Object.freeze(ordinarySlots.map(slot => Object.freeze(slot))),
    slots: Object.freeze(slots.map(slot => {
      const root = roots.get(slot.guid);
      if ((slot.parent !== "0" || slot.sourceTransform !== undefined) && root.sourceTransform !== slot.sourceTransform) {
        fail("wp6_prefab_root_mismatch", "The placement Transform does not match the signed Prefab root.");
      }
      return Object.freeze({ ...slot, ...root });
    })),
  });
}
