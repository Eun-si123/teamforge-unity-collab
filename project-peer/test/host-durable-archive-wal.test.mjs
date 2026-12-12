import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { copyFile, cp, mkdir, mkdtemp, readFile, readdir, rm, stat } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { archiveHostDurableSessions, hostDurableSessionDatabase } from "../src/host-orchestrator.mjs";
import { openDurableSessionStore } from "../../server/src/durable-session-store.mjs";

async function hashes(directory) {
  const hashes = {};
  for (const name of (await readdir(directory)).sort()) {
    hashes[name] = createHash("sha256").update(await readFile(path.join(directory, name))).digest("hex");
  }
  return hashes;
}

test("Host archives the committed SQLite WAL after writer loss and leaves the next Session independent", async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-real-archive-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const storeFile = await hostDurableSessionDatabase(path.join(root, "managed"));
  const databaseName = path.basename(storeFile);
  const scope = { projectId: "archive", sessionId: "editors", projectUuid: randomUUID() };
  const epoch = randomUUID();
  const operation = {
    operationId: randomUUID(), userId: "editor-a", fingerprint: "a".repeat(64),
    result: { type: "hierarchy_applied", serverRevision: 1 },
  };
  const checkpoint = { hierarchy: [{ name: "Confirmed but not published", siblingIndex: 0 }] };
  const intent = { scope, epoch, operation, checkpoint, baseRevision: 0, revision: 1 };
  const lookup = { scope, epoch, ...operation };
  const moduleUrl = new URL("../../server/src/durable-session-store.mjs", import.meta.url).href;
  const writer = spawnSync(process.execPath, ["--input-type=module", "-e", [
    'import { writeSync } from "node:fs";',
    "import { openDurableSessionStore } from " + JSON.stringify(moduleUrl) + ";",
    "const store = openDurableSessionStore({ filePath: process.argv[1] });",
    "const result = store.commit(JSON.parse(process.argv[2]));",
    "writeSync(1, JSON.stringify({ revision: result.revision, checksum: result.checksum }));",
    // The private child terminates itself without running SQLite clean shutdown.
    'process.kill(process.pid, "SIGKILL");',
  ].join("\n"), storeFile, JSON.stringify(intent)], { timeout: 10_000, encoding: "utf8" });
  assert.ifError(writer.error);
  assert.ok(writer.signal === "SIGKILL" || (Number.isInteger(writer.status) && writer.status !== 0));
  const committed = JSON.parse(writer.stdout);
  assert.equal(committed.revision, 1);
  assert.ok((await stat(storeFile + "-wal")).size > 32);
  const before = await hashes(path.dirname(storeFile));
  const archive = await archiveHostDurableSessions(path.join(root, "managed"));
  assert.deepEqual(await hashes(archive), before);
  assert.equal(await archiveHostDurableSessions(path.join(root, "managed")), null);

  // These are private copies. Opening/checkpointing SQLite must not change the archive.
  const mainOnly = path.join(root, "without-wal");
  await mkdir(mainOnly);
  await copyFile(path.join(archive, databaseName), path.join(mainOnly, databaseName));
  const control = openDurableSessionStore({ filePath: path.join(mainOnly, databaseName) });
  try {
    assert.equal(control.load(scope), null);
    assert.equal(control.findOperation(lookup), null);
  } finally { control.close(); }

  const restored = path.join(root, "restored-copy");
  await cp(archive, restored, { recursive: true });
  const recovered = openDurableSessionStore({ filePath: path.join(restored, databaseName) });
  try {
    assert.deepEqual(recovered.load(scope).checkpoint, checkpoint);
    assert.equal(recovered.load(scope).checksum, committed.checksum);
    assert.deepEqual(recovered.findOperation(lookup).result, operation.result);
    assert.equal(recovered.commit(intent).replayed, true);
    assert.equal(recovered.load(scope).revision, 1);
  } finally { recovered.close(); }

  const fresh = openDurableSessionStore({ filePath: storeFile });
  try {
    assert.equal(fresh.load(scope), null);
    assert.equal(fresh.findOperation(lookup), null);
    fresh.commit({ ...intent, epoch: randomUUID(), checkpoint: { hierarchy: [] }, operation: null });
    assert.deepEqual(fresh.load(scope).checkpoint, { hierarchy: [] });
  } finally { fresh.close(); }
  assert.deepEqual(await hashes(archive), before);
});
