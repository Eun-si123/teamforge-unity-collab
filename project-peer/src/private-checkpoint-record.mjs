import { randomUUID } from "node:crypto";
import { lstat, open, rename, rm } from "node:fs/promises";
import path from "node:path";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { fail } from "./errors.mjs";
import { SIGNED_PUBLICATION_METADATA_LIMIT_BYTES } from "./constants.mjs";

const maximumRecordBytes = 2 * SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;

const sameFile = (left, right) => left.isFile() && right.isFile() &&
  left.ino === right.ino && left.dev === right.dev;

function changed() {
  fail("checkpoint_record_changed", "Private checkpoint record changed during staging.");
}

async function readExpected(handle, snapshot) {
  const buffer = Buffer.alloc(snapshot.length + 1);
  let offset = 0;
  while (offset < buffer.length) {
    const { bytesRead } = await handle.read(buffer, offset, buffer.length - offset, offset);
    if (bytesRead === 0) break;
    offset += bytesRead;
  }
  const content = buffer.subarray(0, offset);
  if (!snapshot.equals(content)) changed();
  return content;
}

// Internal commit point for metadata referencing already verified private
// chunks. The caller owns the dedicated directory and must validate scope,
// signature and chunks in verify; no Coordinator or approved pointer here.
export async function replacePrivateCheckpointRecord(directory, bytes, {
  verify, maxBytes, signal,
}) {
  if (!Number.isSafeInteger(maxBytes) || maxBytes <= 0 || maxBytes > maximumRecordBytes ||
      !Buffer.isBuffer(bytes) ||
      bytes.length === 0 || bytes.length > maxBytes || typeof verify !== "function") {
    fail("invalid_checkpoint_record", "Invalid private checkpoint record.");
  }
  const snapshot = Buffer.from(bytes);
  const root = await assertNoRedirectedDirectorySegments(directory);
  const rootInfo = await lstat(root, { bigint: true });
  if (!rootInfo.isDirectory()) fail("unsafe_filesystem_path", "Checkpoint root must be a dedicated directory.");
  const current = path.join(root, "candidate.json");
  return withProcessBoundLock(path.join(root, ".candidate.lock"), async () => {
    const temporary = path.join(root, `.candidate-${randomUUID()}.tmp`);
    let staged = null;
    try {
      signal?.throwIfAborted();
      const handle = await open(temporary, "wx+", 0o600);
      try {
        staged = await handle.stat({ bigint: true });
        await handle.writeFile(snapshot);
        await handle.sync();
        await verify(await readExpected(handle, snapshot));
        await readExpected(handle, snapshot);
      } finally { await handle.close(); }
      signal?.throwIfAborted();
      const found = await lstat(root, { bigint: true });
      await assertNoRedirectedDirectorySegments(root);
      if (rootInfo.ino !== found.ino || rootInfo.dev !== found.dev) {
        fail("unsafe_filesystem_path", "Checkpoint root changed during staging.");
      }
      const entry = await lstat(temporary, { bigint: true });
      if (!sameFile(staged, entry) || entry.size !== BigInt(snapshot.length)) changed();
      await rename(temporary, current);
      staged = null;
    } finally {
      if (staged) {
        const entry = await lstat(temporary, { bigint: true }).catch(() => null);
        if (entry && sameFile(staged, entry)) await rm(temporary, { force: true }).catch(() => {});
      }
    }
  }, { busyCode: "checkpoint_busy", busyMessage: "Another private checkpoint is being prepared." });
}
