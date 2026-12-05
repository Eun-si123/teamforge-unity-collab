import { randomUUID } from "node:crypto";
import { constants } from "node:fs";
import { link, lstat, mkdir, open, rename, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { SIGNED_PUBLICATION_METADATA_LIMIT_BYTES } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { syncMetadataDirectory } from "./persistent-metadata.mjs";
import { STORED_MANIFEST_MAX_BYTES } from "./stored-metadata-reader.mjs";

const MAXIMUM_METADATA_READ_BYTES = 16 * 1024 * 1024;
const READ_FLAGS = constants.O_RDONLY | (process.platform === "win32" ? 0
  : (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));

function serializePublicationMetadata(value) {
  return `${JSON.stringify(value, null, 2)}\n`;
}

function assertPublicationMetadataBytes(bytes, kind = "metadata file") {
  if (bytes > SIGNED_PUBLICATION_METADATA_LIMIT_BYTES) {
    fail("metadata_too_large", `Project ${kind} needs ${bytes} UTF-8 bytes when saved. ` +
      `TeamForge supports up to ${SIGNED_PUBLICATION_METADATA_LIMIT_BYTES} bytes per signed metadata file.`);
  }
}

export function assertPublicationMetadataFits({ manifest, descriptor }) {
  // Guest Active validation reads the saved representation. The same JSON
  // without indentation is smaller and fits the default HTTP response.
  for (const [kind, value] of [["Manifest", manifest], ["Descriptor", descriptor]]) {
    assertPublicationMetadataBytes(Buffer.byteLength(serializePublicationMetadata(value)), kind);
  }
}

function sameContentsIdentity(before, after) {
  // Retiring the writer's temporary hard link changes ctime without changing
  // the contents of the file that was installed at the canonical path.
  return after.isFile() && before.dev === after.dev && before.ino === after.ino &&
    before.birthtimeNs === after.birthtimeNs && before.mtimeNs === after.mtimeNs &&
    before.size === after.size && before.mode === after.mode;
}

export async function readPublicationMetadata(destination, maximumBytes = 65_536) {
  const directory = path.dirname(destination);
  await assertNoRedirectedDirectorySegments(directory);
  const before = await lstat(destination, { bigint: true });
  if (!before.isFile() || before.size > BigInt(maximumBytes)) {
    fail("metadata_hash_collision", "Publication metadata is not a bounded regular file.");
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
    await assertNoRedirectedDirectorySegments(directory);
  } finally {
    await handle.close();
  }
  try {
    return { value: JSON.parse(bytes.toString("utf8")), information: before };
  } catch (error) {
    if (!(error instanceof SyntaxError)) throw error;
    return { malformed: true, information: before, bytes };
  }
}

async function syncInstalledMetadata(directory) {
  try { await syncMetadataDirectory(directory); }
  catch {
    fail("metadata_durability_unconfirmed", "Publication metadata is visible but its directory durability could not be confirmed.");
  }
}

export async function writePublicationMetadata(destination, value, { repairDraft, maximumBytes = STORED_MANIFEST_MAX_BYTES } = {}) {
  const serialized = serializePublicationMetadata(value);
  assertPublicationMetadataBytes(Buffer.byteLength(serialized));
  if (!Number.isSafeInteger(maximumBytes) || maximumBytes < 1 || maximumBytes > STORED_MANIFEST_MAX_BYTES ||
      Buffer.byteLength(serialized) > maximumBytes) {
    fail("stored_metadata_size_limit", "Signed publication metadata exceeds its supported read budget.");
  }
  const directory = path.dirname(destination);
  const readExisting = async () => {
    const existing = await readPublicationMetadata(destination, MAXIMUM_METADATA_READ_BYTES);
    if (!existing.malformed) {
      if (!isDeepStrictEqual(existing.value, value)) {
        fail("metadata_hash_collision", "Existing content-addressed metadata differs from the signed publication.");
      }
      assertPublicationMetadataBytes(Number(existing.information.size));
      if (existing.information.size > BigInt(maximumBytes))
        fail("stored_metadata_size_limit", "Existing signed metadata exceeds its supported read budget.");
    }
    return existing;
  };
  const existing = await readExisting().catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (existing && !existing.malformed) return syncInstalledMetadata(directory);
  if (existing && !repairDraft) fail("metadata_hash_collision", "Existing publication metadata is incomplete and requires repair.");

  await mkdir(directory, { recursive: true });
  await assertNoRedirectedDirectorySegments(directory);
  const temporary = `${destination}.${randomUUID()}.tmp`;
  let failed = false;
  try {
    // Publish only complete bytes. Two writers of the same value may race;
    // only one can install the canonical name, and neither can overwrite it.
    await writeFile(temporary, serialized, { flag: "wx", mode: 0o600, flush: true });
    try {
      await link(temporary, destination);
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
      if ((await readExisting()).malformed) {
        if (!repairDraft) fail("metadata_hash_collision", "Existing publication metadata is incomplete and requires repair.");
        await repairDraft(async () => {
          const { malformed, information, bytes } = await readExisting();
          if (!malformed) return;
          if (information.ino <= 0n || information.nlink !== 1n) {
            fail("metadata_hash_collision", "Interrupted draft metadata has an unverifiable file identity.");
          }
          const interrupted = `${destination}.${randomUUID()}.interrupted`;
          // Finish the independent backup before replacing the torn draft.
          await writeFile(interrupted, bytes, { flag: "wx", mode: 0o600, flush: true });
          await syncMetadataDirectory(directory);
          const latest = await lstat(destination, { bigint: true });
          if (!sameContentsIdentity(information, latest) || information.ctimeNs !== latest.ctimeNs || latest.nlink !== 1n) {
            fail("metadata_changed", "Interrupted draft changed during preservation. Retry the operation.");
          }
          await rename(temporary, destination);
        });
      }
    }
    await syncInstalledMetadata(directory);
  } catch (error) {
    failed = true;
    throw error;
  } finally {
    await rm(temporary, { force: true }).catch((error) => {
      if (!failed) throw error;
    });
  }
}
