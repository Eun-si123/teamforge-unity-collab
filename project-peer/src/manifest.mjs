import { createHash } from "node:crypto";
import { lstat, open, readdir, realpath } from "node:fs/promises";
import { constants } from "node:fs";
import path from "node:path";
import {
  DEFAULT_CHUNK_SIZE,
  MANIFEST_SCHEMA_VERSION,
  MAXIMUM_CHUNK_SIZE,
  MINIMUM_CHUNK_SIZE,
  SHA256_PATTERN,
  SIGNED_PUBLICATION_METADATA_LIMIT_BYTES,
  UUID_PATTERN,
} from "./constants.mjs";
import { canonicalJson } from "./canonical-json.mjs";
import { sha256 } from "./hash.mjs";
import { ChunkStore } from "./content-store.mjs";
import {
  assertProjectContentUnchanged, discoverProjectContent, listedEntryKind, normalizeRelativePath, sameSourceIdentity,
} from "./path-policy.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { gitLfsPointerSize, inspectLfsSources } from "./git-lfs-source.mjs";

// Keep newly published sources portable without invalidating historical
// signed manifests. A known directory already has all its parents checked.
export function assertPortableSourceTree(files) {
  const entries = new Map();
  for (const file of files) {
    let entry = file.path;
    let directory = false;
    while (entry) {
      const key = entry.toLowerCase();
      const existing = entries.get(key);
      if (existing) {
        if (existing.entry !== entry || existing.directory !== directory) {
          fail("case_collision", `Project paths '${existing.entry}' and '${entry}' refer to the same name on Windows. Rename one before sharing.`);
        }
        break;
      }
      entries.set(key, { entry, directory });
      const slash = entry.lastIndexOf("/");
      if (slash < 0) break;
      entry = entry.slice(0, slash);
      directory = true;
    }
  }
}

function validateChunkSize(chunkSize) {
  if (!Number.isInteger(chunkSize) || chunkSize < MINIMUM_CHUNK_SIZE || chunkSize > MAXIMUM_CHUNK_SIZE) {
    fail(
      "invalid_chunk_size",
      `Chunk size must be an integer between ${MINIMUM_CHUNK_SIZE} and ${MAXIMUM_CHUNK_SIZE}.`,
    );
  }
}

function unsignedManifest(manifest) {
  const { manifestHash: _manifestHash, signature: _signature, signatures: _signatures, ...unsigned } = manifest;
  return unsigned;
}

export function calculateManifestHash(manifest) {
  return sha256(Buffer.from(canonicalJson(unsignedManifest(manifest)), "utf8"));
}

// Bind reads to discovery's inode and byte budget as well as the current path.
// Path observations alone can describe different namespace states during an
// ancestor swap. This is not an atomic cross-process filesystem lock.
async function sourceFileIdentity(file, projectRoot, canonicalRoot) {
  let rootInfo;
  let info;
  let resolved;
  try {
    [rootInfo, info, resolved] = await Promise.all([
      lstat(projectRoot, { bigint: true }),
      lstat(file.absolutePath, { bigint: true }),
      realpath(file.absolutePath),
    ]);
  } catch {
    fail("source_changed", "Source path could not be safely inspected while building the manifest.");
  }
  const expected = path.resolve(canonicalRoot, ...file.path.split("/"));
  if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink() ||
      !info.isFile() || info.isSymbolicLink() || path.relative(expected, resolved) !== "") {
    fail("source_changed", "Source path changed while building the manifest.");
  }
  return info;
}

const SHA256_PLACEHOLDER = "0".repeat(64);
// Only our own put implementation computes and verifies the digest it returns.
// Other stores may not return a digest; retain their existing input contract.
const putVerifiedChunk = ChunkStore.prototype.put;

async function storeManifestChunk(store, buffer) {
  const put = store.put;
  if (put === putVerifiedChunk) return Reflect.apply(put, store, [buffer]);
  const hash = sha256(buffer);
  await Reflect.apply(put, store, [buffer, hash]);
  return hash;
}

function manifestChunk(hash, size, offset) {
  return { hash, size, offset };
}

function manifestFile(file, size, fileHash, chunks) {
  return { path: file.path, size, fileHash, chunks,
    kind: file.kind, executable: file.executable, script: file.script };
}

function checkPublicationManifestFloor(files, chunkSize) {
  // Compact JSON is the minimum supported representation. Ignore the
  // header, separators and extra offset digits; exact saved size is checked
  // after hashing.
  const chunkFloor = BigInt(Buffer.byteLength(JSON.stringify(manifestChunk(SHA256_PLACEHOLDER, 1, 0))));
  const stride = BigInt(chunkSize);
  const limit = BigInt(SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
  let floor = 0n;
  for (const file of files) {
    const size = file.sourceIdentity.size;
    if (size < 0n || size > BigInt(Number.MAX_SAFE_INTEGER)) {
      fail("source_changed", "Source file exceeds the supported manifest size.");
    }
    floor += BigInt(Buffer.byteLength(JSON.stringify(manifestFile(file, Number(size), SHA256_PLACEHOLDER, [])))) +
      ((size + stride - 1n) / stride) * chunkFloor;
    if (floor > limit) {
      fail("metadata_too_large", `Project Manifest needs at least ${floor} UTF-8 bytes when saved. ` +
        `TeamForge supports up to ${limit} bytes per signed metadata file.`);
    }
  }
}

async function hashFile(file, chunkSize, store, projectRoot, canonicalRoot, signal, lfsCandidates) {
  signal?.throwIfAborted();
  const discovered = file.sourceIdentity;
  if (discovered.size < 0n || discovered.size > BigInt(Number.MAX_SAFE_INTEGER)) {
    fail("source_changed", "Source file exceeds the supported manifest size.");
  }
  const size = Number(discovered.size);
  const before = await sourceFileIdentity(file, projectRoot, canonicalRoot);
  signal?.throwIfAborted();
  if (!sameSourceIdentity(discovered, before)) {
    fail("source_changed", "Source file changed after content discovery.");
  }
  let handle;
  try {
    // A regular file can become a FIFO before open. Nonblocking POSIX open
    // lets the pinned-handle type/identity check reject it without hanging.
    const flags = constants.O_RDONLY | (process.platform === "win32" ? 0 :
      ((constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0)));
    handle = await open(file.absolutePath, flags);
  } catch {
    fail("source_changed", "Source file could not be safely opened while building the manifest.");
  }
  const fileHasher = createHash("sha256");
  const chunks = [];
  let offset = 0;
  let operationFailed = false;
  try {
    const opened = await handle.stat({ bigint: true }).catch(() => {
      fail("source_changed", "Source file could not be safely inspected before hashing.");
    });
    if (!sameSourceIdentity(discovered, opened)) {
      fail("source_changed", "Source file changed before hashing.");
    }
    while (offset < size) {
      signal?.throwIfAborted();
      const length = Math.min(chunkSize, size - offset);
      const buffer = Buffer.allocUnsafe(length);
      let filled = 0;
      while (filled < length) {
        signal?.throwIfAborted();
        const { bytesRead } = await handle.read(buffer, filled, length - filled, offset + filled).catch(() => {
          fail("source_changed", "Source file could not be safely read while building the manifest.");
        });
        if (bytesRead === 0) {
          fail("source_changed", "Source file ended while being read for the manifest.");
        }
        filled += bytesRead;
      }
      signal?.throwIfAborted();
      // One LFS pointer is smaller than the minimum manifest chunk. Reuse
      // these exact pinned bytes, rather than opening files a second time.
      if (lfsCandidates && offset === 0 && buffer.length === size) {
        const expectedSize = gitLfsPointerSize(buffer);
        if (expectedSize !== null) lfsCandidates.set(file.path, expectedSize);
      }
      fileHasher.update(buffer);
      const hash = await storeManifestChunk(store, buffer);
      chunks.push(manifestChunk(hash, buffer.length, offset));
      offset += buffer.length;
    }
    const afterOpen = await handle.stat({ bigint: true }).catch(() => {
      fail("source_changed", "Source file could not be safely inspected after hashing.");
    });
    const afterPath = await sourceFileIdentity(file, projectRoot, canonicalRoot);
    if (!sameSourceIdentity(discovered, afterOpen) || !sameSourceIdentity(discovered, afterPath)) {
      fail("source_changed", "Source file changed while building the manifest.");
    }
  } catch (error) {
    operationFailed = true;
    throw error;
  } finally {
    try { await handle.close(); }
    catch {
      // A store/cancellation/read failure remains the primary error.
      if (!operationFailed) fail("source_changed", "Source file could not be safely closed after hashing.");
    }
  }
  return manifestFile(file, size, fileHasher.digest("hex"), chunks);
}

export async function assertEmbeddedPackageCoverage(projectRoot, manifestFiles, signal) {
  signal?.throwIfAborted();
  const packagePath = path.resolve(projectRoot, "Packages");
  const entries = await readdir(packagePath, { withFileTypes: true });
  const paths = new Set(manifestFiles.map((file) => file.path));
  for (const entry of entries) {
    signal?.throwIfAborted();
    if (!(await listedEntryKind(packagePath, entry)).isDirectory()) {
      continue;
    }
    const packageJson = path.resolve(packagePath, entry.name, "package.json");
    const info = await lstat(packageJson).catch((error) => {
      if (error.code === "ENOENT") return null;
      throw error;
    });
    if (!info) {
      continue;
    }
    const expected = normalizeRelativePath(`Packages/${entry.name}/package.json`);
    if (!info.isFile() || info.isSymbolicLink() || !paths.has(expected)) {
      fail(
        "embedded_package_missing_from_manifest",
        `Embedded package at Packages/${entry.name} is missing its regular package.json from the Publish Manifest.`,
        { packagePath: `Packages/${entry.name}` },
      );
    }
  }
}

// Preview only: hashes exact paths in the independently validated target.
// Ordinary discovery still enumerates the tree and inspects JSON/package metadata.
// The byte budget bounds hashing, not those discovery reads or wall time.
export async function scanMatchingManifestFiles({
  projectRoot, paths, chunkSize, maximumScanBytes, store, signal, requiredPathForPartialScan,
}) {
  throwIfDownloadCancelled(signal);
  validateChunkSize(chunkSize);
  const discovery = await discoverProjectContent(projectRoot, signal);
  throwIfDownloadCancelled(signal);
  assertPortableSourceTree(discovery.files);
  const selected = discovery.files.filter(file => paths.has(file.path));
  const budget = BigInt(maximumScanBytes);
  const size = selected.reduce((total, file) => total + file.sourceIdentity.size, 0n);
  let plan = selected;
  const unscannedPaths = new Set();
  if (size > budget) {
    const required = requiredPathForPartialScan && selected.find(file => file.path === requiredPathForPartialScan);
    if (!required || required.sourceIdentity.size > budget) {
      fail("matching_copy_scan_limit", "The signed-path files exceed the preview hashing byte budget.");
    }
    // Verify the version file first. A too-large file does not stop later files
    // from fitting, and bytes from skipped files are never treated as inspected.
    plan = [required];
    let remaining = budget - required.sourceIdentity.size;
    for (const file of selected) {
      if (file === required) continue;
      const bytes = file.sourceIdentity.size;
      if (bytes > remaining) {
        unscannedPaths.add(file.path);
      } else {
        plan.push(file);
        remaining -= bytes;
      }
    }
  }
  const root = path.resolve(projectRoot);
  const files = [];
  for (const file of plan) {
    files.push(await hashFile(file, chunkSize, store, root, discovery.canonicalRoot, signal));
  }
  throwIfDownloadCancelled(signal);
  await assertProjectContentUnchanged(projectRoot, discovery, signal);
  throwIfDownloadCancelled(signal);
  return { files, unscannedPaths };
}

// Files of one chunk or less, by far the most in a Project, are read and checked together: one at a
// time, tens of thousands took minutes. Their bytes are stored only after each of them was found
// unchanged, and the earliest file that wasn't is the one reported.
const FILES_HASHED_TOGETHER = 16;

async function hashFiles(discovered, chunkSize, store, projectRoot, canonicalRoot, signal, lfsCandidates) {
  const files = [];
  for (let at = 0; at < discovered.length;) {
    let end = at;
    while (end < discovered.length && end - at < FILES_HASHED_TOGETHER &&
        discovered[end].sourceIdentity.size <= BigInt(chunkSize)) end += 1;
    if (end - at < 2) {
      files.push(await hashFile(discovered[at], chunkSize, store, projectRoot, canonicalRoot, signal, lfsCandidates));
      at += 1;
      continue;
    }
    const read = await Promise.allSettled(discovered.slice(at, end).map(async (file) => {
      const bytes = [];
      const hashed = await hashFile(file, chunkSize, {
        put: async (chunk) => { bytes.push(chunk); return sha256(chunk); },
      }, projectRoot, canonicalRoot, signal, lfsCandidates);
      return { hashed, bytes };
    }));
    const failed = read.find(({ status }) => status === "rejected");
    if (failed) throw failed.reason;
    // One after the other where the store takes no more, as the private one on Windows. Else only the
    // first is by itself, so that a full disk is not asked for all the others.
    const chunks = read.flatMap(({ value }) => value.bytes);
    for (const chunk of chunks.splice(0, store.put === putVerifiedChunk ? 1 : chunks.length)) {
      signal?.throwIfAborted();
      await storeManifestChunk(store, chunk);
    }
    const stored = await Promise.allSettled(chunks.map(async (chunk) => {
      signal?.throwIfAborted();
      await storeManifestChunk(store, chunk);
    }));
    const unstored = stored.find(({ status }) => status === "rejected");
    if (unstored) throw unstored.reason;
    files.push(...read.map(({ value }) => value.hashed));
    at = end;
  }
  return files;
}

export async function buildManifest({
  projectRoot,
  projectUuid,
  baselineRevision,
  chunkSize = DEFAULT_CHUNK_SIZE,
  store,
  checkPublicationBudget = false,
  signal,
  retainSourceCheck = false,
  checkGitLfsSource = false,
}) {
  if (!UUID_PATTERN.test(projectUuid ?? "")) {
    fail("invalid_project_uuid", "projectUuid must be a canonical UUID.");
  }
  if (!Number.isSafeInteger(baselineRevision) || baselineRevision < 1) {
    fail("invalid_baseline_revision", "baselineRevision must be a positive safe integer.");
  }
  if (!store || typeof store.put !== "function") {
    fail("invalid_chunk_store", "A content-addressed ChunkStore is required.");
  }
  validateChunkSize(chunkSize);

  const discovery = await discoverProjectContent(projectRoot, signal);
  const canonicalRoot = discovery.canonicalRoot;
  assertPortableSourceTree(discovery.files);
  if (checkPublicationBudget) checkPublicationManifestFloor(discovery.files, chunkSize);
  const lfsCandidates = checkGitLfsSource ? new Map() : null;
  const files = await hashFiles(discovery.files, chunkSize, store, path.resolve(projectRoot), canonicalRoot, signal, lfsCandidates);
  const lfs = lfsCandidates ? await inspectLfsSources(path.resolve(projectRoot), lfsCandidates, signal) : null;
  // Repository attributes can live outside Assets/Packages/ProjectSettings.
  // Keep the actual reviewed result, not an assumption that the tree's
  // file-identity recheck covers those external inputs.
  const assertLfsSourceUnchanged = async signal => {
    if (!lfsCandidates?.size) return;
    const current = await inspectLfsSources(path.resolve(projectRoot), lfsCandidates, signal);
    if (canonicalJson(current) !== canonicalJson(lfs)) {
      fail("source_changed", "Git LFS source attributes changed after review. Review saved Project files again.");
    }
  };
  files.sort((left, right) => left.path < right.path ? -1 : left.path > right.path ? 1 : 0);
  await assertEmbeddedPackageCoverage(projectRoot, files, signal);
  await assertProjectContentUnchanged(projectRoot, discovery, signal);
  await assertLfsSourceUnchanged(signal);
  signal?.throwIfAborted();
  const totalBytes = files.reduce((sum, file) => sum + file.size, 0);
  const totalChunks = files.reduce((sum, file) => sum + file.chunks.length, 0);
  const base = {
    manifestSchemaVersion: MANIFEST_SCHEMA_VERSION,
    projectUuid: projectUuid.toLowerCase(),
    baselineRevision,
    chunkSize,
    totalFiles: files.length,
    totalBytes,
    totalChunks,
    files,
  };
  const manifestHash = calculateManifestHash(base);
  const embeddedPackages = discovery.embeddedPackages.map((embedded) => {
    const prefix = `${embedded.path}/`;
    // Files are already sorted by path. Only inspect this contiguous package
    // range, rather than rescanning unrelated Assets for each package.
    let low = 0;
    let high = files.length;
    while (low < high) {
      const middle = low + Math.floor((high - low) / 2);
      if (files[middle].path < prefix) low = middle + 1;
      else high = middle;
    }
    let fileCount = 0;
    let totalBytes = 0;
    let totalChunks = 0;
    let hasPackageJson = false;
    const descriptorPath = `${prefix}package.json`;
    for (let index = low; index < files.length && files[index].path.startsWith(prefix); index += 1) {
      const file = files[index];
      fileCount += 1;
      totalBytes += file.size;
      totalChunks += file.chunks.length;
      if (file.path === descriptorPath) hasPackageJson = true;
    }
    if (!hasPackageJson) {
      fail(
        "embedded_package_missing_from_manifest",
        `Embedded package ${embedded.name} is missing package.json from the Publish Manifest.`,
        { packageName: embedded.name, packagePath: embedded.path },
      );
    }
    return { ...embedded, fileCount, totalBytes, totalChunks };
  });
  return { manifest: { ...base, manifestHash }, manifestHash, embeddedPackages, omitted: discovery.omitted,
    ...(lfs?.missing.length ? { lfsMissing: lfs.missing } : {}),
    ...(lfs?.unverified.length ? { lfsUnverifiedPaths: lfs.unverified } : {}),
    ...(lfsCandidates?.size ? { assertLfsSourceUnchanged } : {}),
    ...(retainSourceCheck ? { assertSourceUnchanged: async signal => {
      await assertLfsSourceUnchanged(signal);
      await assertProjectContentUnchanged(projectRoot, discovery, signal);
    } } : {}),
  };
}

function validInteger(value, minimum = 0) {
  return Number.isSafeInteger(value) && value >= minimum;
}

export function validateManifest(manifest, {
  expectedProjectUuid = undefined,
  expectedManifestHash = undefined,
} = {}) {
  if (!manifest || typeof manifest !== "object" || Array.isArray(manifest) ||
      manifest.manifestSchemaVersion !== MANIFEST_SCHEMA_VERSION ||
      !UUID_PATTERN.test(manifest.projectUuid ?? "") ||
      !validInteger(manifest.baselineRevision, 1) ||
      !validInteger(manifest.totalFiles) || !validInteger(manifest.totalBytes) ||
      !validInteger(manifest.totalChunks) || !Array.isArray(manifest.files)) {
    fail("invalid_manifest", "Manifest header is invalid.");
  }
  validateChunkSize(manifest.chunkSize);
  if (expectedProjectUuid && manifest.projectUuid.toLowerCase() !== expectedProjectUuid.toLowerCase()) {
    fail("project_uuid_mismatch", "Manifest Project UUID does not match the requested project.");
  }

  const paths = new Set();
  const foldedPaths = new Map();
  let totalBytes = 0;
  let totalChunks = 0;
  let previousPath = "";
  for (const file of manifest.files) {
    const normalized = normalizeRelativePath(file?.path);
    if (normalized !== file.path || (previousPath && previousPath >= file.path) || paths.has(file.path)) {
      fail("invalid_manifest_path_order", "Manifest file paths must be unique and strictly sorted.");
    }
    previousPath = file.path;
    paths.add(file.path);
    const folded = file.path.toLowerCase();
    if (foldedPaths.has(folded) && foldedPaths.get(folded) !== file.path) {
      fail("case_collision", "Manifest contains a case-insensitive path collision.");
    }
    foldedPaths.set(folded, file.path);
    if (!validInteger(file.size) || !SHA256_PATTERN.test(file.fileHash ?? "") ||
        !Array.isArray(file.chunks) || !["asset", "package", "projectSettings"].includes(file.kind) ||
        typeof file.executable !== "boolean" || typeof file.script !== "boolean") {
      fail("invalid_manifest_file", `Manifest file entry is invalid: ${file.path}.`);
    }
    let expectedOffset = 0;
    for (const chunk of file.chunks) {
      if (!SHA256_PATTERN.test(chunk?.hash ?? "") || !validInteger(chunk.size, 1) ||
          chunk.size > manifest.chunkSize || chunk.offset !== expectedOffset) {
        fail("invalid_manifest_chunk", `Manifest chunk entry is invalid: ${file.path}.`);
      }
      expectedOffset += chunk.size;
      totalChunks += 1;
    }
    if (expectedOffset !== file.size || (file.size === 0 && file.chunks.length !== 0)) {
      fail("invalid_manifest_file_size", `Manifest chunks do not reconstruct ${file.path}.`);
    }
    totalBytes += file.size;
  }
  if (manifest.totalFiles !== manifest.files.length || manifest.totalBytes !== totalBytes ||
      manifest.totalChunks !== totalChunks) {
    fail("invalid_manifest_totals", "Manifest totals do not match its file entries.");
  }
  const actualHash = calculateManifestHash(manifest);
  const declaredHash = manifest.manifestHash ?? actualHash;
  if (!SHA256_PATTERN.test(declaredHash) || declaredHash !== actualHash ||
      (expectedManifestHash && expectedManifestHash !== actualHash)) {
    fail("manifest_hash_mismatch", "Manifest hash verification failed.");
  }
  return { manifestHash: actualHash, totalBytes, totalChunks };
}

export function uniqueManifestChunks(manifest) {
  const chunks = new Map();
  for (const file of manifest.files) {
    for (const chunk of file.chunks) {
      const existing = chunks.get(chunk.hash);
      if (existing && existing.size !== chunk.size) {
        fail("chunk_size_conflict", `Chunk ${chunk.hash} has conflicting sizes.`);
      }
      chunks.set(chunk.hash, { hash: chunk.hash, size: chunk.size });
    }
  }
  return Array.from(chunks.values()).sort((left, right) => left.hash.localeCompare(right.hash));
}
