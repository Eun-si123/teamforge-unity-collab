// Platform-specific trust for owner-local M5 checkpoint data. The Linux
// backend uses actual filesystem metadata and open handles. Windows stat
// does not expose an equivalent owner/DACL, so never grant access by
// interpreting its placeholder uid or mode as POSIX permissions.
import { constants } from "node:fs";
import { lstat, open } from "node:fs/promises";
import path from "node:path";
import { ChunkStore } from "./content-store.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { fail } from "./errors.mjs";

export function requireLinuxPrivateStorage(message = "Private checkpoint storage is currently verified only on Linux.") {
  if (process.platform !== "linux") fail("checkpoint_platform_unverified", message);
}

function statNumber(value, number) {
  return typeof value === "bigint" ? BigInt(number) : number;
}

export function isOwnedStorageEntry(info) {
  return process.platform === "linux" && info != null &&
    info.uid === statNumber(info.uid, process.getuid());
}

function permitsOwnerMode(info, forbiddenMode) {
  return isOwnedStorageEntry(info) &&
    (info.mode & statNumber(info.mode, forbiddenMode)) === statNumber(info.mode, 0);
}

export function isOwnerStorageDirectory(info, { forbiddenMode = 0o077 } = {}) {
  return Boolean(info?.isDirectory() && !info.isSymbolicLink() &&
    permitsOwnerMode(info, forbiddenMode));
}

export function isOwnerStorageFile(info, { forbiddenMode = 0o077, requireSingleLink = true } = {}) {
  return Boolean(info?.isFile() && !info.isSymbolicLink() &&
    permitsOwnerMode(info, forbiddenMode) &&
    (!requireSingleLink || info.nlink === statNumber(info.nlink, 1)));
}

export function openPrivateStorageRead(filename, { nonBlocking = true } = {}) {
  requireLinuxPrivateStorage();
  return open(filename, constants.O_RDONLY | constants.O_NOFOLLOW |
    (nonBlocking ? constants.O_NONBLOCK : 0));
}

export async function syncPrivateStorageDirectory(directory) {
  requireLinuxPrivateStorage();
  const handle = await open(directory, constants.O_RDONLY | constants.O_DIRECTORY | constants.O_NOFOLLOW);
  try { await handle.sync(); } finally { await handle.close(); }
}

// The ordinary managed ChunkStore stays content-addressed and shared
// according to its current policy. A private Host candidate additionally
// needs owner-private, unaliased files and bucket identities. Reuse its
// bounded hash read while checking the same opened file and final path.
export class PrivateCheckpointChunkStore extends ChunkStore {
  async read(hash, expectedSize) {
    requireLinuxPrivateStorage();
    const bucket = path.dirname(this.pathForHash(hash));
    const reject = () => fail("invalid_stored_chunk", "Private checkpoint chunk path or file is unsafe.");
    const directory = async (name) => {
      try {
        await assertNoRedirectedDirectorySegments(name);
        const entry = await lstat(name, { bigint: true });
        if (!isOwnerStorageDirectory(entry)) reject();
        return entry;
      } catch (error) {
        if (error.code === "ENOENT") fail("chunk_unavailable", "Private checkpoint chunk is unavailable.");
        if (error.code === "unsafe_filesystem_path") reject();
        throw error;
      }
    };
    const [rootBefore, bucketBefore] = await Promise.all([directory(this.root), directory(bucket)]);
    if (rootBefore.dev !== bucketBefore.dev) reject();
    const bytes = await super.read(hash, expectedSize, { entryPolicy: isOwnerStorageFile });
    const [rootAfter, bucketAfter] = await Promise.all([directory(this.root), directory(bucket)]);
    if (rootAfter.dev !== rootBefore.dev || rootAfter.ino !== rootBefore.ino ||
        bucketAfter.dev !== bucketBefore.dev || bucketAfter.ino !== bucketBefore.ino) reject();
    return bytes;
  }
}
