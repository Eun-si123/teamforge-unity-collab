// Durable JSON for Project identity and mutable metadata pointers.
import { randomUUID } from "node:crypto";
import { constants } from "node:fs";
import { link, mkdir, open, rename, rm } from "node:fs/promises";
import path from "node:path";
import { fail } from "./errors.mjs";

export async function syncMetadataDirectory(directory) {
  // Windows does not expose a portable directory fsync FileHandle. File data
  // is still flushed before the rename/link; do not assert power-cut safety
  // beyond the filesystem/OS guarantees on that platform.
  if (process.platform === "win32") return;
  const handle = await open(directory, constants.O_RDONLY | (constants.O_DIRECTORY ?? 0));
  try { await handle.sync(); }
  finally { await handle.close(); }
}

async function createFlushedTemporary(destination, json) {
  const temporary = `${destination}.${randomUUID()}.tmp`;
  let handle;
  try {
    handle = await open(temporary, "wx", 0o600);
    await handle.writeFile(json, "utf8");
    await handle.sync();
    await handle.close();
    handle = null;
    return temporary;
  } catch (error) {
    try { await handle?.close(); } finally { await rm(temporary, {force:true}).catch(() => {}); }
    throw error;
  }
}

const serialize = value => `${JSON.stringify(value, null, 2)}\n`;

function withinMetadataLimit(serialized,maximumBytes) {
  if (!Number.isSafeInteger(maximumBytes) || maximumBytes < 1 ||
      maximumBytes > 64 * 1024 * 1024 || Buffer.byteLength(serialized,"utf8") > maximumBytes)
    fail("stored_metadata_size_limit",
      "Managed Project metadata exceeds the supported signed-source byte budget.");
  return serialized;
}

export async function writeJsonAtomic(destination, value) {
  const directory = path.dirname(destination);
  await mkdir(directory, { recursive: true });
  const temporary = await createFlushedTemporary(destination,serialize(value));
  try {
    await rename(temporary,destination);
    // A returned success on POSIX means the rename's directory entry has
    // also been flushed. A failure after rename is an UNCERTAIN publication,
    // not an invitation to overwrite or to claim a rollback.
    try { await syncMetadataDirectory(directory); }
    catch {
      fail("metadata_durability_unconfirmed",
        "Metadata was renamed but directory durability could not be confirmed. Inspect the existing approved state before retrying.");
    }
  } finally {
    await rm(temporary,{force:true}).catch(() => {});
  }
}


// Exclusive creation preserves Project UUID identity: another owner or an
// already present file must not be silently replaced.
export async function writeJsonExclusive(destination, value) {
  const directory = path.dirname(destination);
  await mkdir(directory, {recursive:true});
  const temporary = await createFlushedTemporary(destination,
    withinMetadataLimit(serialize(value),64 * 1024));
  try {
    await link(temporary,destination);
    try { await syncMetadataDirectory(directory); }
    catch {
      fail("metadata_durability_unconfirmed",
        "Metadata identity was installed but directory durability could not be confirmed. Inspect the existing state before retrying.");
    }
  } finally {
    await rm(temporary,{force:true}).catch(() => {});
  }
}
