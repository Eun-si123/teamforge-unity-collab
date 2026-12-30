import { createHash, randomUUID } from "node:crypto";
import { constants } from "node:fs";
import { link, lstat, mkdir, open, rename, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { EARLIER_PUBLICATION_METADATA_LIMIT_BYTES, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES } from "./constants.mjs";
import { fail } from "./errors.mjs";

// More than is written, so that a file that grew is told apart from one that isn't there.
const MAXIMUM_METADATA_READ_BYTES = 2 * SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
const READ_FLAGS = constants.O_RDONLY | (process.platform === "win32" ? 0
  : (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));

function readableMetadata(value) {
  return JSON.stringify(value, null, 2) + "\n";
}

// Only manifest callers opt in; descriptors and other records retain their original representation.
export function encodePublicationManifest(manifest) {
  const readable = readableMetadata(manifest);
  if (Buffer.byteLength(readable) <= EARLIER_PUBLICATION_METADATA_LIMIT_BYTES)
    return { serialized: readable, requiresCompactGuest: false };
  return { serialized: JSON.stringify(manifest) + "\n", requiresCompactGuest: true };
}

function assertPublicationMetadataBytes(bytes, kind = "metadata file") {
  if (bytes > SIGNED_PUBLICATION_METADATA_LIMIT_BYTES) {
    fail("metadata_too_large", `Project ${kind} needs ${bytes} UTF-8 bytes when saved. ` +
      `TeamForge supports up to ${SIGNED_PUBLICATION_METADATA_LIMIT_BYTES} bytes per signed metadata file.`);
  }
}

export function assertPublicationManifestFits(manifest) {
  // The same saved representation must be used by Host and Guest staging.
  const { serialized, requiresCompactGuest } = encodePublicationManifest(manifest);
  assertPublicationMetadataBytes(Buffer.byteLength(serialized), "Manifest");
  return requiresCompactGuest;
}

export function assertPublicationMetadataFits({ manifest, descriptor }) {
  const requiresCompactGuest = assertPublicationManifestFits(manifest);
  assertPublicationMetadataBytes(Buffer.byteLength(readableMetadata(descriptor)), "Descriptor");
  return requiresCompactGuest;
}

function sameContentsIdentity(before, after) {
  // Retiring the writer's temporary hard link changes ctime without changing
  // the contents of the file that was installed at the canonical path.
  return after.isFile() && before.dev === after.dev && before.ino === after.ino &&
    before.birthtimeNs === after.birthtimeNs && before.mtimeNs === after.mtimeNs &&
    before.size === after.size && before.mode === after.mode;
}

export async function readPublicationMetadata(destination, maximumBytes = 65_536, {includeDigest=false}={}) {
  const before = await lstat(destination, { bigint: true });
  if (!before.isFile()) {
    fail("metadata_hash_collision", "Publication metadata is not a bounded regular file.");
  }
  if (before.size > BigInt(maximumBytes)) {
    fail("metadata_hash_collision", "Publication metadata is not a bounded regular file.",
      { oversizedRegularFile: true });
  }
  const handle = await open(destination, READ_FLAGS);
  let bytes;
  try {
    if (!sameContentsIdentity(before, await handle.stat({ bigint: true }))) {
      fail("metadata_changed", "Publication metadata changed before it was opened. Retry the operation.");
    }
    bytes = Buffer.allocUnsafe(Number(before.size));
    let offset = 0;
    while (offset < bytes.length) {
      const { bytesRead } = await handle.read(bytes, offset, bytes.length - offset, offset);
      if (bytesRead === 0) fail("metadata_changed", "Publication metadata ended during verification.");
      offset += bytesRead;
    }
    if (!sameContentsIdentity(before, await handle.stat({ bigint: true })) ||
        !sameContentsIdentity(before, await lstat(destination, { bigint: true }))) {
      fail("metadata_changed", "Publication metadata changed during verification. Retry the operation.");
    }
  } finally {
    await handle.close();
  }
  try {
    return { value: JSON.parse(bytes.toString("utf8")), information: before,
      ...(includeDigest?{digest:createHash("sha256").update(bytes).digest("hex")}:{}) };
  } catch (error) {
    if (!(error instanceof SyntaxError)) throw error;
    return { malformed: true, information: before, bytes };
  }
}

export async function writePublicationMetadata(destination, value, { repairDraft, isManifest = false } = {}) {
  const serialized = isManifest ? encodePublicationManifest(value).serialized : readableMetadata(value);
  assertPublicationMetadataBytes(Buffer.byteLength(serialized));
  const readExisting = async () => {
    const existing = await readPublicationMetadata(destination, MAXIMUM_METADATA_READ_BYTES);
    if (!existing.malformed) {
      if (!isDeepStrictEqual(existing.value, value)) {
        fail("metadata_hash_collision", "Existing content-addressed metadata differs from the signed publication.");
      }
      assertPublicationMetadataBytes(Number(existing.information.size));
    }
    return existing;
  };
  const existing = await readExisting().catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (existing && !existing.malformed) return;
  if (existing && !repairDraft) fail("metadata_hash_collision", "Existing publication metadata is incomplete and requires repair.");

  await mkdir(path.dirname(destination), { recursive: true });
  const temporary = `${destination}.${randomUUID()}.tmp`;
  let failed = false;
  try {
    // Publish only complete bytes. Two writers of the same value may race;
    // only one can install the canonical name, and neither can overwrite it.
    await writeFile(temporary, serialized, { flag: "wx", mode: 0o600, flush: true });
    try {
      await link(temporary, destination);
      return;
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
    }
    if (!(await readExisting()).malformed) return;
    if (!repairDraft) fail("metadata_hash_collision", "Existing publication metadata is incomplete and requires repair.");

    await repairDraft(async () => {
      const { malformed, information, bytes } = await readExisting();
      if (!malformed) return;
      if (information.ino <= 0n || information.nlink !== 1n) {
        fail("metadata_hash_collision", "Interrupted draft metadata has an unverifiable file identity.");
      }
      const interrupted = `${destination}.${randomUUID()}.interrupted`;
      // Save an independent copy before replacing the draft. A kill before
      // the rename leaves the original file eligible for another repair.
      await writeFile(interrupted, bytes, { flag: "wx", mode: 0o600, flush: true });
      const latest = await lstat(destination, { bigint: true });
      if (!sameContentsIdentity(information, latest) || information.ctimeNs !== latest.ctimeNs || latest.nlink !== 1n) {
        fail("metadata_changed", "Interrupted draft changed during preservation. Retry the operation.");
      }
      await rename(temporary, destination);
    });
  } catch (error) {
    failed = true;
    throw error;
  } finally {
    await rm(temporary, { force: true }).catch((error) => {
      if (!failed) throw error;
    });
  }
}
