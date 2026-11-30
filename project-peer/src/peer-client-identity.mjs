import { randomUUID } from "node:crypto";
import { userInfo } from "node:os";
import { link, mkdir, open, readFile, rm } from "node:fs/promises";
import path from "node:path";
import { fail } from "./errors.mjs";

async function readIdentity(destination) {
  let source;
  try {
    source = await readFile(destination, "utf8");
  } catch (error) {
    if (error.code === "ENOENT") return null;
    throw error;
  }
  let value;
  try {
    value = JSON.parse(source);
  } catch {
    fail("invalid_peer_identity", "Peer identity is invalid. Restore the existing peer-client.json before retrying.");
  }
  if (!value || typeof value.userId !== "string" || !value.userId.length ||
      typeof value.userName !== "string" || !value.userName.length) {
    fail("invalid_peer_identity", "Peer identity is incomplete. Restore the existing peer-client.json before retrying.");
  }
  return value;
}

export async function peerIdentity(managedRoot) {
  const destination = path.join(managedRoot, "peer-client.json");
  const existing = await readIdentity(destination);
  if (existing) return existing;
  let localName = "Unity User";
  try { localName = userInfo().username || localName; } catch {}
  const created = { schemaVersion: 1, userId: randomUUID().replaceAll("-", ""), userName: localName };
  await mkdir(managedRoot, { recursive: true });

  // Publish only a fully written file, using the same exclusive hard-link
  // pattern as the existing Owner identity writer. Never replace a winner.
  const temporary = path.join(managedRoot, `.peer-client-${randomUUID()}.tmp`);
  const handle = await open(temporary, "wx", 0o600);
  try {
    try {
      await handle.writeFile(`${JSON.stringify(created, null, 2)}\n`, "utf8");
      await handle.sync();
    } finally {
      await handle.close();
    }
    try {
      await link(temporary, destination);
      return created;
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
      const winner = await readIdentity(destination);
      if (!winner) fail("peer_identity_changed", "Peer identity changed during initialization. Retry after other TeamForge processes finish.");
      return winner;
    }
  } finally {
    // A killed process may leave its uniquely named unpublished temporary
    // file, but never an incomplete final identity. Do not adopt or remove
    // another process's temporary files.
    await rm(temporary, { force: true });
  }
}
