import path from "node:path";
import { lstat } from "node:fs/promises";
import { MAXIMUM_CHUNK_SIZE, SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { ChunkStore } from "./content-store.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import {
  assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax,
  canonicalizeThroughExistingDirectory, isPathInsideOrEqual,
} from "./filesystem-safety.mjs";
import { scanMatchingManifestFiles, uniqueManifestChunks, validateManifest } from "./manifest.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { parseUnityProjectVersionMarker } from "./unity-version-policy.mjs";

const VERSION_PATH = "ProjectSettings/ProjectVersion.txt";
const MAXIMUM_VERSION_BYTES = 65_536;
// Keep the first opt-in bounded while the verified source is held in memory.
const MAXIMUM_COPY_BUFFER_BYTES = 2 * MAXIMUM_CHUNK_SIZE;

function matchesExpected(value, pin) {
  return value?.projectUuid === pin.projectUuid && value.baselineRevision === pin.baselineRevision &&
    value.manifestHash === pin.manifestHash && value.descriptorHash === pin.descriptorHash &&
    value.unityVersion === pin.unityVersion;
}

// The pin and owner key ID must come from the receiving workflow's independent
// signed-baseline/trust context, never from browsing to a local folder. This
// preview supplies counts only; callers must revalidate any later byte reuse.
export async function previewMatchingProjectCopy(options) {
  return (await inspectMatchingProjectCopy(options)).preview;
}

async function inspectMatchingProjectCopy({
  selectedProjectRoot, expectedBaseline, trustedOwnerKeyId, descriptor, manifest, maximumScanBytes, signal,
} = {}, maximumBufferedBytes = 0, hasVerifiedChunk, writeVerifiedChunk, streamRemaining = false) {
  throwIfDownloadCancelled(signal);
  const pin = expectedBaseline ? { ...expectedBaseline } : null;
  if (!Number.isSafeInteger(maximumScanBytes) || maximumScanBytes < 1 ||
      typeof selectedProjectRoot !== "string" || !path.isAbsolute(selectedProjectRoot) ||
      typeof trustedOwnerKeyId !== "string" || !SHA256_PATTERN.test(trustedOwnerKeyId) ||
      !pin || typeof pin.projectUuid !== "string" || !UUID_PATTERN.test(pin.projectUuid) ||
      pin.projectUuid !== pin.projectUuid.toLowerCase() ||
      !Number.isSafeInteger(pin.baselineRevision) || pin.baselineRevision < 1 ||
      typeof pin.manifestHash !== "string" || !SHA256_PATTERN.test(pin.manifestHash) ||
      typeof pin.descriptorHash !== "string" || !SHA256_PATTERN.test(pin.descriptorHash) ||
      typeof pin.unityVersion !== "string" || !pin.unityVersion || pin.unityVersion.length > 64) {
    fail("invalid_matching_copy_request", "Select an explicit local Project and supply an independently pinned signed Baseline and scan byte budget.");
  }
  // Snapshot the in-memory signed metadata before the first await so comparison
  // and validation cannot accidentally observe two different caller objects.
  const target = structuredClone(manifest);
  validateDescriptor(descriptor, { expectedProjectUuid: pin.projectUuid, expectedManifestHash: pin.manifestHash, trustedOwnerKeyId });
  if (!matchesExpected(descriptor, pin) || target?.baselineRevision !== pin.baselineRevision) {
    fail("matching_copy_baseline_mismatch", "The signed Baseline does not match the pinned revision.");
  }
  validateManifest(target, { expectedProjectUuid: pin.projectUuid, expectedManifestHash: pin.manifestHash });
  const targetVersion = target.files.find(file => file.path === VERSION_PATH);
  if (!targetVersion || targetVersion.size < 1 || targetVersion.size > MAXIMUM_VERSION_BYTES) {
    fail("matching_copy_version_mismatch", "The signed Baseline must include a bounded Unity version file.");
  }
  const safety = { code: "matching_copy_path_unavailable", message: "The selected Project requires an ordinary local path." };
  assertOrdinaryLocalPathSyntax(selectedProjectRoot, safety);
  const projectRoot = await assertNoRedirectedDirectorySegments(selectedProjectRoot, safety);
  const readSelectedDescriptor = async () => {
    await assertNoRedirectedDirectorySegments(path.join(projectRoot, "ProjectSettings"), safety);
    try {
      return await readUnityProjectDescriptor(projectRoot, { required: true });
    } catch {
      fail("matching_copy_descriptor_unavailable", "The selected Project does not have a readable TeamForge descriptor.");
    }
  };
  const before = await readSelectedDescriptor();
  if (!matchesExpected(before.descriptor, pin)) {
    fail("matching_copy_identity_mismatch", "The selected Project does not identify the exact pinned Baseline.");
  }

  // Retain only the bounded signed ProjectVersion.txt content in memory for
  // checking the actual Editor version. No other chunk bytes are retained.
  const versionSizes = new Map(targetVersion.chunks.map(chunk => [chunk.hash, chunk.size]));
  const versionContent = new Map();
  const acceptedSizes = maximumBufferedBytes > 0 || writeVerifiedChunk
    ? new Map(uniqueManifestChunks(target).map(chunk => [chunk.hash, chunk.size]))
    : null;
  const buffered = new Map();
  const verifiedCached = new Set();
  let bufferedBytes = 0;
  let writeError;
  const store = { async put(buffer, hash) {
    if (versionSizes.get(hash) === buffer.length && !versionContent.has(hash)) {
      versionContent.set(hash, Buffer.from(buffer));
    }
    if (acceptedSizes?.get(hash) !== buffer.length || buffered.has(hash) || verifiedCached.has(hash)) return;
    if (writeVerifiedChunk) {
      try { await writeVerifiedChunk(hash, buffer); }
      catch (error) { writeError = error; throw error; }
      verifiedCached.add(hash);
      return;
    }
    const fits = buffer.length <= maximumBufferedBytes - bufferedBytes;
    if (!fits && !streamRemaining) return;
    if (hasVerifiedChunk && await hasVerifiedChunk(hash, buffer.length)) {
      // Reserve the limited donor buffer for bytes the Guest does not already have.
      // The downloader rechecks the cache before relying on a chunk.
      verifiedCached.add(hash);
      return;
    }
    if (!fits) return;
    buffered.set(hash, Buffer.from(buffer));
    bufferedBytes += buffer.length;
  } };
  let scanned, unscannedPaths;
  try {
    ({ files: scanned, unscannedPaths } = await scanMatchingManifestFiles({
      projectRoot, pathSizes: new Map(target.files.map(file => [file.path, file.size])), chunkSize: target.chunkSize,
      maximumScanBytes, store, signal, reuseSignedPrefixes: streamRemaining,
      requiredPathForPartialScan: maximumBufferedBytes > 0 || writeVerifiedChunk ? VERSION_PATH : undefined,
    }));
  } catch (error) {
    throwIfDownloadCancelled(signal);
    if (writeError) throw writeError;
    if (error?.code === "matching_copy_scan_limit" || error?.code === "download_cancelled" ||
        error?.code === "matching_copy_version_mismatch") throw error;
    fail("matching_copy_scan_failed", "The selected Project could not be safely scanned within the existing publication limits.");
  }
  throwIfDownloadCancelled(signal);
  const after = await readSelectedDescriptor();
  throwIfDownloadCancelled(signal);
  if (after.digest !== before.digest) {
    fail("matching_copy_identity_changed", "The selected Project descriptor changed during preview.");
  }

  const localFiles = new Map(scanned.map(file => [file.path, file]));
  const localVersion = localFiles.get(VERSION_PATH);
  if (localVersion?.fileHash !== targetVersion.fileHash || localVersion?.size !== targetVersion.size ||
      targetVersion.chunks.some(chunk => !versionContent.has(chunk.hash))) {
    fail("matching_copy_version_mismatch", "The selected Unity version file differs from the signed Baseline.");
  }
  const versionText = Buffer.concat(targetVersion.chunks.map(chunk => versionContent.get(chunk.hash))).toString("utf8");
  if (parseUnityProjectVersionMarker(versionText, { requireInline: true }) !== pin.unityVersion) {
    fail("matching_copy_version_mismatch", "The selected Unity Editor version differs from the signed Baseline.");
  }

  let matchingFileCount = 0;
  for (const expected of target.files) {
    const local = localFiles.get(expected.path);
    if (local && local.fileHash === expected.fileHash && local.size === expected.size &&
        local.executable === expected.executable && local.script === expected.script && local.kind === expected.kind) {
      matchingFileCount += 1;
    }
  }
  const localChunks = new Map(uniqueManifestChunks({ files: scanned }).map(chunk => [chunk.hash, chunk.size]));
  let matchingChunkCount = 0;
  let matchingChunkBytes = 0;
  let missingChunkCount = 0;
  let missingChunkBytes = 0;
  let unverifiedChunkCount = 0;
  let unverifiedChunkBytes = 0;
  const unscannedHashes = new Set(target.files.filter(file => unscannedPaths.has(file.path))
    .flatMap(file => file.chunks.map(chunk => chunk.hash)));
  for (const chunk of uniqueManifestChunks(target)) {
    if (localChunks.get(chunk.hash) === chunk.size) {
      matchingChunkCount += 1;
      matchingChunkBytes += chunk.size;
    } else if (unscannedHashes.has(chunk.hash)) {
      unverifiedChunkCount += 1;
      unverifiedChunkBytes += chunk.size;
    } else {
      missingChunkCount += 1;
      missingChunkBytes += chunk.size;
    }
  }
  const preview = Object.freeze({
    state: unscannedPaths.size > 0 ? "matching_copy_partial_preview" : "matching_copy_preview",
    matchingFileCount,
    missingOrChangedFileCount: target.totalFiles - matchingFileCount - unscannedPaths.size,
    ...(unscannedPaths.size > 0 ? {
      unscannedFileCount: unscannedPaths.size, unverifiedChunkCount, unverifiedChunkBytes,
    } : {}),
    matchingChunkCount, matchingChunkBytes, missingChunkCount, missingChunkBytes,
  });
  return { preview, buffered, verifiedCached };
}

// Check before any receive writes, including creation of a future managed root.
export async function validateMatchingCopySource(selectedProjectRoot, ...writableRoots) {
  const safety = { code: "matching_copy_path_unavailable", message: "The selected Project must be separate from receive storage." };
  try {
    const [source, ...roots] = await Promise.all([selectedProjectRoot, ...writableRoots].map(async value => {
      assertOrdinaryLocalPathSyntax(value, safety);
      const verified = await assertNoRedirectedDirectorySegments(value, safety);
      return await canonicalizeThroughExistingDirectory(verified, safety);
    }));
    const sourceEntry = await lstat(source);
    if (sourceEntry.isDirectory() && !sourceEntry.isSymbolicLink() &&
        !roots.some(root => isPathInsideOrEqual(root, source) || isPathInsideOrEqual(source, root))) {
      return source;
    }
  } catch { /* Do not return platform path errors or canonical aliases to the caller. */ }
  fail(safety.code, safety.message);
}

// Internal receive helper: the caller must have explicit donor consent and an
// independently verified live Baseline. Full preview checks finish before any
// cache write, and only target hashes are copied to a separate owned cache.
export async function prepareMatchingCopyCache({
  managedRoot, cache, maximumBufferedBytes, isSelectedBaselineCurrent, streamRemaining = false, ...options
}) {
  const { selectedProjectRoot, signal } = options;
  throwIfDownloadCancelled(signal);
  if (!(cache instanceof ChunkStore) || typeof isSelectedBaselineCurrent !== "function" ||
      !Number.isSafeInteger(maximumBufferedBytes) || maximumBufferedBytes < 1 ||
      maximumBufferedBytes > MAXIMUM_COPY_BUFFER_BYTES ||
      !Number.isSafeInteger(options.maximumScanBytes) || maximumBufferedBytes > options.maximumScanBytes) {
    fail("invalid_matching_copy_request", "A managed cache, current Baseline check and bounded copy budget are required.");
  }
  const safety = { code: "matching_copy_path_unavailable", message: "The selected Project and the verified managed cache must use separate ordinary paths." };
  const [source, managed, cacheRoot] = await Promise.all([selectedProjectRoot, managedRoot, cache.root].map(value => {
    assertOrdinaryLocalPathSyntax(value, safety);
    return assertNoRedirectedDirectorySegments(value, safety);
  }));
  if (!isPathInsideOrEqual(managed, cacheRoot) || isPathInsideOrEqual(cacheRoot, managed) ||
      isPathInsideOrEqual(managed, source) || isPathInsideOrEqual(source, managed)) {
    fail(safety.code, safety.message);
  }
  const check = async () => {
    throwIfDownloadCancelled(signal);
    if (await isSelectedBaselineCurrent() !== true) {
      fail("matching_copy_baseline_stale", "The selected signed Baseline changed before local cache reuse.");
    }
    throwIfDownloadCancelled(signal);
  };
  await check();
  const inspected = await inspectMatchingProjectCopy(
    options, maximumBufferedBytes, async (hash, size) => {
      throwIfDownloadCancelled(signal);
      const cached = await cache.has(hash, size, true);
      throwIfDownloadCancelled(signal);
      return cached;
    }, undefined, streamRemaining,
  );
  let { preview } = inspected;
  const { buffered, verifiedCached } = inspected;
  await check();
  let copiedChunkCount = 0;
  let copiedChunkBytes = 0;
  const writeChunk = async (hash, bytes) => {
    await check();
    if (await cache.has(hash, bytes.length, true)) return;
    await check();
    await assertNoRedirectedDirectorySegments(cacheRoot, safety);
    await check();
    // If state changes after this call has started, that one verified cache
    // write may finish. Do not delete shared verified chunks or activate here.
    await cache.put(bytes, hash);
    copiedChunkCount += 1;
    copiedChunkBytes += bytes.length;
  };
  for (const [hash, bytes] of buffered) await writeChunk(hash, bytes);
  if (streamRemaining && preview.matchingChunkCount > buffered.size + verifiedCached.size) {
    // The first pass proved the selected identity/version and inspected the signed paths.
    // Release the bounded buffer before the second pass. Each additional chunk is
    // independently matched to the signed manifest and written to the separate
    // cache, never the source project. No whole-project allocation or size cutoff.
    buffered.clear();
    ({ preview } = await inspectMatchingProjectCopy(options, 0, undefined, writeChunk, streamRemaining));
  }
  await check();
  return Object.freeze({ ...preview, copiedChunkCount, copiedChunkBytes });
}
