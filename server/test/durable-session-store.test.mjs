import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { link, mkdtemp, readFile, rm, stat, symlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import fs from "node:fs";
import {syncBuiltinESMExports} from "node:module";
import { DatabaseSync } from "node:sqlite";
import test from "node:test";
import { MAXIMUM_ASSET_EDIT_BYTES } from "../src/asset-edits.mjs";
import { MAXIMUM_ASSET_FILE_BYTES } from "../src/asset-files.mjs";
import { MAXIMUM_ASSET_MEDIA_STATE_BYTES } from "../src/asset-media.mjs";
import { MAXIMUM_ASSET_MOVE_BYTES } from "../src/asset-moves.mjs";
import { DEFAULT_MAX_CHECKPOINT_BYTES, DurableSessionStoreError, openDurableSessionStore, initializeReservedEmptyDurableSessionGeneration, verifyEmptyDurableSessionGeneration, holdClosedEmptyDurableSessionGeneration, recoverPrivateZeroWalGeneration, inspectPrivateZeroWalGeneration } from "../src/durable-session-store.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES } from "../src/policy-profile.mjs";

const scope = Object.freeze({
  projectId: "durable-project",
  sessionId: "durable-session",
  projectUuid: "11111111-1111-4111-8111-111111111111",
});
const epoch = "22222222-2222-4222-8222-222222222222";
const nextEpoch = "33333333-3333-4333-8333-333333333333";
const operationId = n => `44444444-4444-4444-8444-${String(n).padStart(12, "0")}`;
const fingerprint = n => createHash("sha256").update(`operation-${n}`).digest("hex");
const checkpoint = revision => ({
  formatVersion: 1,
  hierarchy: [{ objectId: "tf:o:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", name: `Cube ${revision}` }],
  components: { components: [], tombstones: [], properties: [] },
});
const operation = n => ({ operationId: operationId(n), userId: "editor-a", fingerprint: fingerprint(n), result: { type: "hierarchy_applied", serverRevision: n } });
const intent = (revision, fields = {}) => ({
  scope, epoch, baseRevision: revision - 1, revision,
  checkpoint: checkpoint(revision), operation: operation(revision), ...fields,
});
const lookup = n => ({ scope, epoch, operationId: operationId(n), userId: "editor-a", fingerprint: fingerprint(n) });
const expectStoreError = (run, code) => {
  let caught;
  assert.throws(run, error => {
    assert.ok(error instanceof DurableSessionStoreError, `expected DurableSessionStoreError, got ${error?.constructor?.name}`);
    assert.equal(typeof error.code, "string");
    if (code) assert.equal(error.code, code);
    caught = error;
    return true;
  });
  return caught;
};

async function fixture(t, options = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-durable-store-"));
  const filePath = path.join(root, "session.sqlite");
  const opened = [];
  t.after(async () => {
    for (const store of opened.reverse()) store.close();
    await rm(root, { recursive: true, force: true });
  });
  const open = extra => {
    const store = openDurableSessionStore({ filePath, ...options, ...extra });
    opened.push(store);
    return store;
  };
  return { root, filePath, open };
}

test("durable store atomically reopens the canonical checkpoint and exact operation outcome", async t => {
  const f = await fixture(t);
  const store = f.open();
  assert.equal(store.load(scope), null);
  assert.deepEqual(store.loadAll(), []);
  const input = intent(1, { checkpoint: { z: [true, null, 1.5], a: { value: "Collider" } } });
  const saved = store.commit(input);
  assert.equal(saved.replayed, false);
  assert.equal(saved.revision, 1);
  assert.match(saved.checksum, /^[a-f0-9]{64}$/);
  assert.deepEqual(saved.scope, scope);
  input.checkpoint.a.value = "changed by caller";
  saved.checkpoint.a.value = "changed by receiver";
  store.close();
  const restored = f.open();
  assert.deepEqual(restored.load(scope).checkpoint, { a: { value: "Collider" }, z: [true, null, 1.5] });
  assert.equal(restored.load(scope).checksum, saved.checksum);
  assert.deepEqual(restored.loadAll().map(value => value.scope), [scope]);
  const receipt = restored.findOperation(lookup(1));
  assert.equal(receipt.baseRevision, 0);
  assert.equal(receipt.revision, 1);
  assert.equal(receipt.epoch, epoch);
  assert.equal(receipt.operationId, operationId(1));
  assert.equal(receipt.checkpointChecksum, saved.checksum);
  assert.deepEqual(receipt.result, operation(1).result);
  assert.equal(restored.findOperation(lookup(9)), null);
});

test("durable retry does not roll back a newer checkpoint and rejects a changed operation identity", async t => {
  const f = await fixture(t);
  const store = f.open();
  const first = intent(1);
  store.commit(first);
  store.commit(intent(2));
  assert.equal(store.commit({ ...first, checkpoint: { ...first.checkpoint } }).replayed, true);
  assert.equal(store.load(scope).revision, 2);
  assert.deepEqual(store.load(scope).checkpoint, checkpoint(2));
  for (const changed of [
    { operation: { ...first.operation, fingerprint: fingerprint(99) } },
    { operation: { ...first.operation, userId: "editor-b" } },
    { operation: { ...first.operation, result: { different: true } } },
    { checkpoint: checkpoint(99) },
    { baseRevision: 1, revision: 2 },
  ]) expectStoreError(() => store.commit({ ...first, ...changed }), "OPERATION_CONFLICT");
  expectStoreError(() => store.findOperation({ ...lookup(1), userId: "editor-b" }), "OPERATION_CONFLICT");
  expectStoreError(() => store.findOperation({ ...lookup(1), fingerprint: fingerprint(99) }), "OPERATION_CONFLICT");
  assert.equal(store.load(scope).revision, 2);
  assert.deepEqual(store.findOperation(lookup(1)).result, operation(1).result);
});

test("consecutive operations share one checkpoint and are written all or nothing (#1143)", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  const group = { scope, epoch, baseRevision: 1, revision: 3, checkpoint: checkpoint(3), operations: [operation(2), operation(3)] };
  expectStoreError(() => store.commit({ ...group, revision: 2 }), "REVISION_CONFLICT");
  expectStoreError(() => store.commit({ ...group, operations: [] }), "REVISION_CONFLICT");
  expectStoreError(() => store.commit({ ...group, operation: operation(2) }), "REVISION_CONFLICT");
  expectStoreError(() => store.commit({ ...group, operations: [operation(2), operation(2)] }), "OPERATION_CONFLICT");
  // A recorded identity inside a list is refused and nothing is written.
  expectStoreError(() => store.commit({ ...group, operations: [operation(1), operation(3)] }), "OPERATION_CONFLICT");
  assert.equal(store.load(scope).revision, 1);
  assert.equal(store.findOperation(lookup(2)), null);

  const saved = store.commit(group);
  assert.equal(saved.revision, 3);
  assert.deepEqual([2, 3].map(n => store.findOperation(lookup(n)).revision), [2, 3]);
  store.close();
  const db = new DatabaseSync(f.filePath, { readOnly: true });
  try {
    const rows = db.prepare("SELECT base_revision, revision, checkpoint_checksum FROM operation_results " +
      "WHERE revision > 1 ORDER BY revision").all().map(row => ({ ...row }));
    assert.deepEqual(rows, [
      { base_revision: 1, revision: 2, checkpoint_checksum: saved.checksum },
      { base_revision: 2, revision: 3, checkpoint_checksum: saved.checksum },
    ]);
  } finally {
    db.close();
  }
  assert.equal(f.open().load(scope).revision, 3);
});

test("restore rotates every retained scope together or leaves all epochs and receipts untouched", async t => {
  const f = await fixture(t);
  const store = f.open();
  const sibling = { ...scope, sessionId: "sibling" };
  store.commit(intent(1));
  store.commit(intent(1, { scope: sibling }));
  store.commit(intent(2, { scope: sibling }));
  const prior = store.loadAll();
  const rotate = prior.map((row, index) => ({ scope: row.scope, previousEpoch: row.epoch,
    previousChecksum: row.checksum, revision: row.revision, epoch: index === 0 ? nextEpoch : "new-sibling-epoch" }));
  expectStoreError(() => store.rotateRestoredEpochs(rotate.slice(0, 1)), "SCOPE_CONFLICT");
  expectStoreError(() => store.rotateRestoredEpochs([rotate[0], rotate[0]]), "SCOPE_CONFLICT");
  expectStoreError(() => store.rotateRestoredEpochs([rotate[0], {
    ...rotate[1], previousChecksum: "f".repeat(64),
  }]), "REVISION_CONFLICT");
  assert.deepEqual(store.loadAll(), prior);
  assert.equal(store.findOperation(lookup(1)).epoch, epoch);
  assert.equal(store.findOperation({ ...lookup(2), scope: sibling }).revision, 2);

  store.close();
  const afterRejectedRotation = f.open();
  assert.deepEqual(afterRejectedRotation.loadAll(), prior,
    "Rollback must leave the database unchanged when an earlier update already ran.");
  assert.equal(afterRejectedRotation.findOperation({ ...lookup(2), scope: sibling }).revision, 2);
  afterRejectedRotation.rotateRestoredEpochs(rotate);
  afterRejectedRotation.close();
  const reopened = f.open();
  for (const [index, record] of reopened.loadAll().entries()) {
    assert.equal(record.epoch, rotate[index].epoch);
    assert.equal(record.revision, prior[index].revision);
    assert.deepEqual(record.checkpoint, prior[index].checkpoint);
    assert.notEqual(record.checksum, prior[index].checksum);
  }
  const rotated = reopened.loadAll();
  assert.equal(reopened.commit(intent(1)).replayed, true,
    "An already committed receipt may be replayed without reviving its retired epoch.");
  for (const change of [{ userId: "editor-b" }, { fingerprint: fingerprint(99) }]) {
    expectStoreError(() => reopened.commit(intent(1, {
      operation: { ...operation(1), ...change },
    })), "OPERATION_CONFLICT");
  }
  expectStoreError(() => reopened.commit(intent(2)), "EPOCH_CONFLICT");
  assert.deepEqual(reopened.loadAll(), rotated);
  assert.equal(reopened.findOperation(lookup(1)).epoch, epoch);
  assert.equal(reopened.findOperation({ ...lookup(2), scope: sibling }).revision, 2);
});

test("durable CAS, exact scope and explicit epoch rotation fence stale content", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1, { operation: null }));
  store.commit(intent(2));
  const before = store.load(scope);
  expectStoreError(() => store.commit(intent(3, { baseRevision: 1 })), "REVISION_CONFLICT");
  expectStoreError(() => store.commit(intent(3, { revision: 4 })), "REVISION_CONFLICT");
  expectStoreError(() => store.commit(intent(3, { epoch: nextEpoch })), "EPOCH_CONFLICT");
  expectStoreError(() => store.commit(intent(2, { baseRevision: 2, operation: null, epoch: nextEpoch })), "EPOCH_CONFLICT");
  expectStoreError(() => store.commit(intent(2, { baseRevision: 2, operation: null, epoch: nextEpoch, previousEpoch: nextEpoch })), "EPOCH_CONFLICT");
  expectStoreError(() => store.commit(intent(3, { operation: null })), "REVISION_CONFLICT");
  expectStoreError(() => store.commit(intent(1, { scope: { ...scope, projectUuid: "55555555-5555-4555-8555-555555555555" } })));
  assert.deepEqual(store.load(scope), before);
  store.commit(intent(2, { baseRevision: 2, operation: null, epoch: nextEpoch, previousEpoch: epoch }));
  assert.equal(store.load(scope).epoch, nextEpoch);
  assert.equal(store.load(scope).revision, 2);
  assert.equal(store.findOperation(lookup(2)).epoch, epoch);
  expectStoreError(() => store.commit(intent(3)), "EPOCH_CONFLICT");
  store.commit(intent(3, { epoch: nextEpoch }));
  assert.equal(store.load(scope).revision, 3);
  assert.equal(store.findOperation({ ...lookup(3), epoch: nextEpoch }).revision, 3);
  assert.equal(store.findOperation(lookup(3)), null);
});

test("checkpoint-only admission keeps revision and a canonical reorder keeps checksum", async t => {
  const f = await fixture(t);
  const store = f.open();
  const initial = { a: 1, z: { a: 2, z: 3 } };
  const first = store.commit(intent(1, { checkpoint: initial, operation: null }));
  const same = store.commit(intent(1, { baseRevision: 1, checkpoint: { z: { z: 3, a: 2 }, a: 1 }, operation: null }));
  assert.equal(same.checksum, first.checksum);
  store.commit(intent(1, { baseRevision: 1, checkpoint: { ...initial, admittedScene: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }, operation: null }));
  assert.equal(store.load(scope).revision, 1);
  assert.equal(store.load(scope).checkpoint.admittedScene, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
});

test("stored checkpoint bytes are sorted-key JSON and the byte limit counts UTF-8 exactly", async t => {
  // An independent reference for the stored format: keys in code-unit order,
  // otherwise JSON.stringify. Keys repeat across rows, as in a real Scene.
  const reference = value => Array.isArray(value) ? `[${value.map(reference).join(",")}]`
    : value && typeof value === "object"
      ? `{${Object.keys(value).sort().map(key => `${JSON.stringify(key)}:${reference(value[key])}`).join(",")}}`
      : JSON.stringify(value);
  const rows = Array.from({ length: 40 }, (_, index) => ({
    name: `Kübel ${index} 한글 😀 "quoted" \\ \u0001`, zeta: -0, alpha: [index * 0.1, 1e21, 5e-7, true, null],
    "ключ": { b: false, a: index, "": "" }, [`only-${index}`]: index,
  }));
  const value = { rows, Zed: 1, zed: 2, "\u00e9": "\ud800 lone", nested: [[[]], {}] };
  const bytes = Buffer.byteLength(reference(value));
  // "é" is two UTF-8 bytes: replacing the number 1 adds exactly three.
  const accented = { ...value, Zed: "é" };
  const expected = reference(accented);
  assert.equal(Buffer.byteLength(expected), bytes + 3);
  const f = await fixture(t, { maxCheckpointBytes: bytes + 3 });
  const store = f.open();
  store.commit(intent(1, { checkpoint: value, operation: null }));
  store.commit(intent(1, { baseRevision: 1, checkpoint: accented, operation: null }));
  expectStoreError(() => store.commit(intent(1, { baseRevision: 1, checkpoint: { ...value, Zed: "ée" }, operation: null })),
    "INVALID_INPUT");
  store.close();
  const database = new DatabaseSync(f.filePath, { readOnly: true });
  try {
    assert.equal(database.prepare("SELECT checkpoint_json AS json FROM session_checkpoints").get().json, expected);
  } finally {
    database.close();
  }
});

test("the default checkpoint limit holds a Session at every snapshot budget (#1143)", async t => {
  // The Hierarchy may reach the default assembled budget when Editors take
  // it in parts. Transform and Collider snapshots are each at most one Editor
  // message. Saved owner IDs (at most 10,000 of about 80 bytes) and primitive
  // owners (at most 4,096 of about 100 bytes) come on top of them.
  const worst = LEGACY_SERVER_CONNECTION_DEFAULTS.maxHierarchyAssembledBytes +
    2 * UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES + 10_000 * 80 + 4_096 * 100 + MAXIMUM_ASSET_EDIT_BYTES + MAXIMUM_ASSET_FILE_BYTES +
    MAXIMUM_ASSET_MEDIA_STATE_BYTES + MAXIMUM_ASSET_MOVE_BYTES;
  assert.ok(DEFAULT_MAX_CHECKPOINT_BYTES >= worst, `${DEFAULT_MAX_CHECKPOINT_BYTES} < ${worst}`);
  const f = await fixture(t);
  const store = f.open();
  const rows = (count, prefix) => Array.from({ length: count }, (_, index) => ({
    objectId: `GlobalObjectId_V1-2-${"d".repeat(32)}-${9_223_372_036_854_770_000n + BigInt(index)}-0`,
    name: `${prefix} ${index} `.padEnd(128, "x"), detail: "y".repeat(300),
  }));
  const large = { formatVersion: 1, hierarchy: rows(16_000, "Object"), transforms: rows(2_000, "Moved"),
    colliders: rows(2_000, "Collider"), owners: rows(2_500, "Owner"), assets: rows(22_500, "Asset") };
  const bytes = Buffer.byteLength(JSON.stringify(large));
  assert.ok(bytes > worst, `${bytes} bytes`);
  store.commit(intent(1, { checkpoint: large }));
  assert.deepEqual(store.load(scope).checkpoint, large);
  // The limit itself still holds.
  const tooLarge = { ...large, padding: "z".repeat(DEFAULT_MAX_CHECKPOINT_BYTES - bytes) };
  expectStoreError(() => store.commit(intent(2, { checkpoint: tooLarge })), "INVALID_INPUT");
  assert.equal(store.load(scope).revision, 1);
});

test("non-JSON or unbounded caller data is refused without executing accessors or mutating storage", async t => {
  const f = await fixture(t, { maxCheckpointBytes: 4096, maxResultBytes: 2048 });
  const store = f.open();
  store.commit(intent(1));
  const cyclic = {};
  cyclic.self = cyclic;
  let reads = 0;
  const getter = Object.defineProperty({}, "value", { enumerable: true, get() { reads++; return 3; } });
  const hidden = Object.defineProperty({}, "hidden", { enumerable: false, value: 3 });
  let nested = { end: true };
  for (let i = 0; i < 100; i++) nested = { child: nested };
  const invalid = [cyclic, getter, hidden, new Date(), new Map(), new Proxy({}, {}), { value: NaN }, { value: Infinity }, { value: undefined }, { value: 1n }, { value: () => 1 }, { value: Symbol("value") }, { text: "x".repeat(5000) }, nested, Array(2), Array(2 ** 32 - 1)];
  for (const bad of invalid) expectStoreError(() => store.commit(intent(2, { checkpoint: bad })));
  expectStoreError(() => store.commit(intent(2, { operation: { ...operation(2), result: { text: "x".repeat(3000) } } })));
  expectStoreError(() => store.commit(intent(2, { scope: { ...scope, sessionId: "bad\u0000session" } })));
  expectStoreError(() => store.commit(intent(2, { scope: { ...scope, sessionId: "bad\ud800session" } })));
  assert.equal(reads, 0);
  assert.equal(store.load(scope).revision, 1);
  assert.equal(store.findOperation(lookup(2)), null);
});

test("warm checkpoint validation still reads SQLite and isolates caller objects", async t => {
  const f = await fixture(t);
  let connection;
  const exec = DatabaseSync.prototype.exec;
  t.mock.method(DatabaseSync.prototype, "exec", function (sql) {
    const result = Reflect.apply(exec, this, [sql]);
    if (sql === "BEGIN EXCLUSIVE; COMMIT;") connection = this;
    return result;
  });
  const store = f.open();
  try {
    assert.ok(connection, "capture the exclusive fixture connection");
    const first = store.commit(intent(1));
    first.scope.projectId = "unrelated";
    first.checkpoint.hierarchy[0].name = "caller changed its copy";
    assert.equal(store.load(scope).checkpoint.hierarchy[0].name, "Cube 1");

    // Use the fixture's exclusive owner for controlled on-disk corruption;
    // an independent SQLite handle cannot write while the store is open.
    const otherScope = { ...scope, sessionId: "another-durable-session" };
    store.commit(intent(1, { scope: otherScope }));
    const query = connection.prepare("SELECT checkpoint_json AS json, checksum FROM session_checkpoints WHERE session_id = ?");
    const actual = query.get(scope.sessionId);
    const update = connection.prepare("UPDATE session_checkpoints SET checkpoint_json = ?, checksum = ? WHERE session_id = ?");
    update.run(actual.json.replace("Cube 1", "Cube 9"), actual.checksum, scope.sessionId);
    expectStoreError(() => store.load(scope), "INTEGRITY_ERROR");
    expectStoreError(() => store.commit(intent(2)), "INTEGRITY_ERROR");
    update.run(actual.json, "0".repeat(64), scope.sessionId);
    expectStoreError(() => store.load(scope), "INTEGRITY_ERROR");
    update.run(actual.json, actual.checksum, scope.sessionId);
    assert.equal(store.load(scope).checkpoint.hierarchy[0].name, "Cube 1");
    assert.equal(store.commit(intent(2)).revision, 2);
    assert.equal(store.load(otherScope).revision, 1);
  } finally {
    store.close();
  }
});

test("a confirmed edit does not parse its stored checkpoint, yet every reader gets its own copy (#1143)", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  const parse = t.mock.method(JSON, "parse");
  const parsedCheckpoints = () => parse.mock.calls.filter(call => call.arguments[0].includes("Cube")).length;
  const second = store.commit(intent(2));
  assert.equal(store.findOperation(lookup(2)).revision, 2);
  assert.equal(parsedCheckpoints(), 0, "commit and receipt lookup read only revision and epoch");
  assert.deepEqual(second.checkpoint, checkpoint(2));
  second.checkpoint.hierarchy[0].name = "receiver changed its copy";
  assert.equal(second.checkpoint.hierarchy[0].name, "receiver changed its copy");
  const loaded = store.load(scope);
  assert.deepEqual(loaded.checkpoint, checkpoint(2));
  loaded.checkpoint = null;
  assert.equal(loaded.checkpoint, null);
  const replay = store.commit(intent(2));
  assert.equal(replay.replayed, true);
  assert.deepEqual(replay.checkpoint, checkpoint(2));
  assert.deepEqual({ ...store.load(scope) }, { scope, epoch, revision: 2, checksum: second.checksum, checkpoint: checkpoint(2) });
});

test("lazy checkpoints remain readable in frozen receipts and writable in sealed receipts", async t => {
  const f = await fixture(t);
  const store = f.open();
  const parse = t.mock.method(JSON, "parse");
  const parses = () => parse.mock.calls.filter(call => call.arguments[0].includes("Cube")).length;
  const saved = Object.freeze(store.commit(intent(1)));
  const warm = Object.freeze(store.load(scope));
  const sealed = Object.seal(store.load(scope));
  assert.equal(parses(), 0, "freezing or sealing must not eagerly decode the checkpoint");
  assert.deepEqual(saved.checkpoint, checkpoint(1));
  assert.equal(saved.checkpoint, saved.checkpoint);
  assert.equal(parses(), 1, "a frozen receipt still caches its first read");
  assert.deepEqual(warm.checkpoint, checkpoint(1));
  assert.notEqual(saved.checkpoint, warm.checkpoint);
  assert.throws(() => { warm.checkpoint = null; }, TypeError);
  sealed.checkpoint = null;
  assert.equal(sealed.checkpoint, null);
  assert.equal(parses(), 2, "a write before reading does not decode unused JSON");
  assert.deepEqual(store.load(scope).checkpoint, checkpoint(1));
});

test("a large Scene checkpoint keeps its warm receipt and still detects stored tampering (#1143)", async t => {
  const f = await fixture(t);
  let connection;
  const exec = DatabaseSync.prototype.exec;
  t.mock.method(DatabaseSync.prototype, "exec", function (sql) {
    const result = Reflect.apply(exec, this, [sql]);
    if (sql === "BEGIN EXCLUSIVE; COMMIT;") connection = this;
    return result;
  });
  const store = f.open();
  try {
    assert.ok(connection, "capture the exclusive fixture connection");
    // Above the former 512 KiB receipt budget, like a 2,048-object Scene.
    const large = revision => ({ ...checkpoint(revision), padding: "p".repeat(1024 * 1024) });
    const otherScope = { ...scope, sessionId: "another-durable-session" };
    store.commit(intent(1, { checkpoint: large(1) }));
    store.commit(intent(1, { scope: otherScope, checkpoint: large(1) }));
    assert.equal(store.commit(intent(2, { checkpoint: large(2) })).revision, 2);

    const query = connection.prepare("SELECT checkpoint_json AS json, checksum FROM session_checkpoints WHERE session_id = ?");
    const update = connection.prepare("UPDATE session_checkpoints SET checkpoint_json = ?, checksum = ? WHERE session_id = ?");
    for (const target of [scope, otherScope]) {
      const actual = query.get(target.sessionId);
      const cube = target === scope ? "Cube 2" : "Cube 1";
      update.run(actual.json.replace(cube, "Cube 9"), actual.checksum, target.sessionId);
      expectStoreError(() => store.load(target), "INTEGRITY_ERROR");
      update.run(actual.json, "0".repeat(64), target.sessionId);
      expectStoreError(() => store.load(target), "INTEGRITY_ERROR");
      update.run(actual.json, actual.checksum, target.sessionId);
      assert.equal(store.load(target).checkpoint.hierarchy[0].name, cube);
    }
    assert.equal(store.commit(intent(3, { checkpoint: large(3) })).revision, 3);
    assert.equal(store.commit(intent(2, { scope: otherScope, checkpoint: large(2) })).revision, 2);
  } finally {
    store.close();
  }
});

test("stored checksum corruption refuses load and reopen without resetting the database", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  store.close();
  const db = new DatabaseSync(f.filePath);
  const tables = db.prepare("SELECT name FROM sqlite_master WHERE type='table'").all();
  const table = tables.find(row => {
    const columns = db.prepare(`PRAGMA table_info(${JSON.stringify(row.name)})`).all().map(column => column.name);
    return columns.includes("checkpoint_json") && columns.includes("checksum");
  });
  assert.ok(table, "checkpoint table must retain its versioned checksum");
  db.prepare(`UPDATE ${JSON.stringify(table.name)} SET checksum=?`).run("0".repeat(64));
  db.close();
  const bytesBefore = await readFile(f.filePath);
  let rejected;
  try {
    rejected = f.open();
    expectStoreError(() => rejected.loadAll(), "INTEGRITY_ERROR");
  } catch (error) {
    assert.ok(error instanceof DurableSessionStoreError);
    assert.equal(error.code, "INTEGRITY_ERROR");
  } finally { rejected?.close(); }
  assert.deepEqual(await readFile(f.filePath), bytesBefore);
});

test("a corrupt operation result cannot become a replay success", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  store.close();
  const db = new DatabaseSync(f.filePath);
  db.prepare("UPDATE operation_results SET result_json=?").run('{"serverRevision":999,"type":"hierarchy_applied"}');
  db.close();
  let restored;
  try {
    restored = f.open();
    expectStoreError(() => restored.findOperation(lookup(1)), "INTEGRITY_ERROR");
    expectStoreError(() => restored.commit(intent(1)), "INTEGRITY_ERROR");
  } catch (error) {
    assert.ok(error instanceof DurableSessionStoreError);
    assert.equal(error.code, "INTEGRITY_ERROR");
  }
});

test("session quota refuses a second scope atomically and matching operation IDs stay scope-bound", async t => {
  const f = await fixture(t, { maxSessions: 1 });
  const store = f.open();
  store.commit(intent(1));
  const otherScope = { ...scope, sessionId: "other-session" };
  assert.equal(store.hasCapacityFor(scope), true, "an existing scope never needs new capacity");
  assert.equal(store.hasCapacityFor(otherScope), false);
  // An expected quota refusal is distinct from an unknown storage outcome.
  expectStoreError(() => store.commit(intent(1, { scope: otherScope })), "CAPACITY_EXCEEDED");
  assert.equal(store.load(otherScope), null);
  assert.equal(store.findOperation({ ...lookup(1), scope: otherScope }), null);
  assert.equal(store.loadAll().length, 1);
  assert.equal(store.load(scope).revision, 1);
  store.close();
  const expanded = f.open({ maxSessions: 2 });
  expanded.commit(intent(1, { scope: otherScope }));
  assert.equal(expanded.loadAll().length, 2);
  assert.equal(expanded.findOperation({ ...lookup(1), scope: otherScope }).scope.sessionId, "other-session");
  assert.equal(expanded.findOperation(lookup(1)).scope.sessionId, scope.sessionId);
});

test("an unsupported schema or foreign SQLite database is preserved and refused", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  store.close();
  const db = new DatabaseSync(f.filePath);
  db.exec("PRAGMA user_version=2147483647");
  db.close();
  const bytesBefore = await readFile(f.filePath);
  expectStoreError(() => f.open(), "SCHEMA_MISMATCH");
  assert.deepEqual(await readFile(f.filePath), bytesBefore);
  const foreignPath = path.join(f.root, "foreign.sqlite");
  const foreign = new DatabaseSync(foreignPath);
  foreign.exec("CREATE TABLE important (value TEXT); INSERT INTO important VALUES ('preserve me')");
  foreign.close();
  const foreignBefore = await readFile(foreignPath);
  expectStoreError(() => openDurableSessionStore({ filePath: foreignPath }), "SCHEMA_MISMATCH");
  assert.deepEqual(await readFile(foreignPath), foreignBefore);
});

test("SQLite quota exhaustion rolls back the checkpoint and operation journal together", async t => {
  const f = await fixture(t, { maxDatabaseBytes: 64 * 1024, maxCheckpointBytes: 512 * 1024, maxResultBytes: 512 * 1024 });
  const store = f.open();
  store.commit(intent(1));
  const before = store.load(scope);
  const full = expectStoreError(() => store.commit(intent(2, {
    // The small checkpoint UPDATE fits. The following large journal INSERT
    // exceeds SQLite's page quota and must roll that UPDATE back as well.
    checkpoint: checkpoint(2),
    operation: { ...operation(2), result: { text: "y".repeat(128 * 1024) } },
  })), "STORAGE_ERROR");
  assert.equal(full.cause?.errcode, 13, "the write must fail with actual SQLITE_FULL");
  assert.deepEqual(store.load(scope), before);
  assert.equal(store.findOperation(lookup(2)), null);
  store.close();
  const restored = f.open();
  assert.deepEqual(restored.load(scope), before);
  assert.equal(restored.findOperation(lookup(2)), null);
});

test("store ownership is exclusive, close is idempotent, and a fresh owner can reopen", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  expectStoreError(() => f.open(), "STORAGE_ERROR");
  store.close();
  store.close();
  expectStoreError(() => store.load(scope), "CLOSED");
  expectStoreError(() => store.commit(intent(2)), "CLOSED");
  assert.equal(f.open().load(scope).revision, 1);
});

test("invalid paths, symlink targets and non-regular database targets fail closed", async t => {
  const f = await fixture(t);
  expectStoreError(() => openDurableSessionStore({ filePath: "relative.sqlite" }));
  expectStoreError(() => openDurableSessionStore({ filePath: f.root }));
  const original = path.join(f.root, "original.sqlite");
  const alias = path.join(f.root, "alias.sqlite");
  await writeFile(original, "preserve this content");
  try { await symlink(original, alias); }
  catch (error) {
    if (error.code === "EPERM" && process.platform === "win32") return;
    throw error;
  }
  expectStoreError(() => openDurableSessionStore({ filePath: alias }));
  assert.equal(await readFile(original, "utf8"), "preserve this content");
  const walAlias = `${f.filePath}-wal`;
  await symlink(original, walAlias);
  expectStoreError(() => f.open());
  assert.equal(await readFile(original, "utf8"), "preserve this content");
});

test("hard-linked mainfiles and sidecars refuse ambiguous WAL ownership without altering their targets", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  store.close();
  const alias = path.join(f.root, "alias.sqlite");
  try { await link(f.filePath, alias); }
  catch (error) {
    if (process.platform === "win32" && ["EPERM", "ENOTSUP"].includes(error.code)) return;
    throw error;
  }
  const before = await readFile(f.filePath);
  expectStoreError(() => f.open(), "STORAGE_ERROR");
  expectStoreError(() => openDurableSessionStore({ filePath: alias }), "STORAGE_ERROR");
  assert.deepEqual(await readFile(f.filePath), before);
  await rm(alias);
  assert.equal(f.open().load(scope).revision, 1);
  const sidecarTarget = path.join(f.root, "unrelated-content");
  const sidecarDb = path.join(f.root, "sidecar.sqlite");
  await writeFile(sidecarTarget, "preserve sidecar target");
  await link(sidecarTarget, `${sidecarDb}-wal`);
  expectStoreError(() => openDurableSessionStore({ filePath: sidecarDb }), "STORAGE_ERROR");
  assert.equal(await readFile(sidecarTarget, "utf8"), "preserve sidecar target");
});

async function childAtPhase(t, source, args) {
  const child = spawn(process.execPath, ["--input-type=module", "-e", source, ...args], { stdio: ["ignore", "ignore", "pipe", "ipc"] });
  let diagnostics = "";
  child.stderr.setEncoding("utf8");
  child.stderr.on("data", chunk => { diagnostics += chunk; });
  const exited = new Promise(resolve => child.once("exit", (code, signal) => resolve({ code, signal })));
  t.after(async () => {
    if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
    await exited;
  });
  const phase = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`child phase timeout: ${diagnostics}`)), 10000);
    child.once("message", value => { clearTimeout(timer); resolve(value); });
    child.once("error", error => { clearTimeout(timer); reject(error); });
    child.once("exit", code => { clearTimeout(timer); reject(new Error(`child exited before phase (${code}): ${diagnostics}`)); });
  });
  return { child, phase, exited };
}

test("kill after SQLite commit and before reply retains the exact lost-ACK outcome", async t => {
  const f = await fixture(t);
  const moduleUrl = new URL("../src/durable-session-store.mjs", import.meta.url).href;
  const source = `
    import { openDurableSessionStore } from ${JSON.stringify(moduleUrl)};
    const store = openDurableSessionStore({ filePath: process.argv[1] });
    const input = JSON.parse(process.argv[2]);
    store.commit(input);
    process.send({ phase: 'committed' });
    setInterval(() => {}, 1000);
  `;
  const { child, phase, exited } = await childAtPhase(t, source, [f.filePath, JSON.stringify(intent(1))]);
  assert.deepEqual(phase, { phase: "committed" });
  child.kill("SIGKILL");
  await exited;
  const store = f.open();
  assert.equal(store.load(scope).revision, 1);
  assert.deepEqual(store.findOperation(lookup(1)).result, operation(1).result);
  assert.equal(store.commit(intent(1)).replayed, true);
  assert.equal(store.load(scope).revision, 1);
});

test("kill inside an uncommitted SQLite transaction restores the last complete checkpoint and journal", async t => {
  const f = await fixture(t);
  const store = f.open();
  store.commit(intent(1));
  const before = store.load(scope);
  store.close();
  const source = `
    import { DatabaseSync } from 'node:sqlite';
    const db = new DatabaseSync(process.argv[1]);
    db.exec('BEGIN IMMEDIATE');
    const tables = db.prepare("SELECT name FROM sqlite_master WHERE type='table'").all();
    for (const row of tables) {
      const cols = db.prepare('PRAGMA table_info(' + JSON.stringify(row.name) + ')').all().map(c => c.name);
      if (cols.includes('checkpoint_json') && cols.includes('checksum'))
        db.prepare('UPDATE ' + JSON.stringify(row.name) + ' SET checksum=?').run('f'.repeat(64));
      if (cols.includes('operation_id')) db.exec('DELETE FROM ' + JSON.stringify(row.name));
    }
    process.send({ phase: 'uncommitted' });
    setInterval(() => {}, 1000);
  `;
  const { child, phase, exited } = await childAtPhase(t, source, [f.filePath]);
  assert.deepEqual(phase, { phase: "uncommitted" });
  child.kill("SIGKILL");
  await exited;
  const restored = f.open();
  assert.deepEqual(restored.load(scope), before);
  assert.deepEqual(restored.findOperation(lookup(1)).result, operation(1).result);
  assert.ok((await stat(f.filePath)).size > 0);
});

test("parked rows participate in atomic verification without rotating their epochs", async t=>{
  const f=await fixture(t);
  const store=f.open();
  const parkedScope={...scope,sessionId:"parked"};
  store.commit(intent(1));
  store.commit(intent(1,{scope:parkedScope}));
  const old=store.loadAll();
  const row=old.find(x=>x.scope.sessionId===scope.sessionId);
  const parked=old.find(x=>x.scope.sessionId===parkedScope.sessionId);
  const prev=entry=>({scope:entry.scope,previousEpoch:entry.epoch,
    previousChecksum:entry.checksum,revision:entry.revision});
  const rotated={...prev(row),epoch:nextEpoch};
  expectStoreError(()=>store.rotateRestoredEpochs([rotated],[{...prev(parked),previousChecksum:"f".repeat(64)}]),
    "REVISION_CONFLICT");
  assert.deepEqual(store.loadAll(),old);
  expectStoreError(()=>store.rotateRestoredEpochs([rotated],[prev(row)]),"SCOPE_CONFLICT");
  store.rotateRestoredEpochs([rotated],[prev(parked)]);
  assert.equal(store.load(scope).epoch,nextEpoch);
  assert.deepEqual(store.load(parkedScope),parked);
  assert.equal(store.findOperation({...lookup(1),scope:parkedScope}).epoch,parked.epoch);
});

test("existing-only durable store does not create missing artifacts and reopens a literal special-character path", async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-session-resume-"));
  try {
    const absentParent = path.join(root, "not-created");
    const filePath = path.join(root, "Project # resume %.sqlite");
    for (const absent of [path.join(absentParent, "session.sqlite"), filePath]) {
      expectStoreError(() => openDurableSessionStore({ filePath:absent, existingOnly:true }), "STORAGE_ERROR");
    }
    await assert.rejects(stat(absentParent), {code:"ENOENT"});
    await assert.rejects(stat(filePath), {code:"ENOENT"});
    openDurableSessionStore({ filePath }).close();
    const original = await readFile(filePath);
    openDurableSessionStore({ filePath, existingOnly:true }).close();
    assert.deepEqual(await readFile(filePath), original);
  } finally { await rm(root, {recursive:true,force:true}); }
});

test("owned generation binds an empty durable store and refuses different or unscoped baselines", async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-generation-binding-"));
  const a = "a".repeat(64);
  const b = "b".repeat(64);
  const filePath = path.join(root, "generation.sqlite");
  try {
    const first = openDurableSessionStore({ filePath,generationDescriptorHash:a });
    try { assert.deepEqual(first.loadAll(), []); } finally { first.close(); }
    const original = await readFile(filePath);
    for (const existingOnly of [false,true])
      expectStoreError(() => openDurableSessionStore({ filePath,generationDescriptorHash:b,existingOnly }), "SCOPE_CONFLICT");
    expectStoreError(() => openDurableSessionStore({ filePath }), "SCHEMA_MISMATCH");
    assert.deepEqual(await readFile(filePath), original);
    const resumed = openDurableSessionStore({ filePath,generationDescriptorHash:a,existingOnly:true });
    try { assert.deepEqual(resumed.loadAll(), []); } finally { resumed.close(); }
  } finally { await rm(root,{recursive:true,force:true}); }
});

test("M5 offline checkpoint read isolates projects and still rejects damaged target rows", async t => {
  const f=await fixture(t);
  let connection;
  const exec=DatabaseSync.prototype.exec;
  t.mock.method(DatabaseSync.prototype,"exec",function(sql) {
    const result=Reflect.apply(exec,this,[sql]);
    if(sql==="BEGIN EXCLUSIVE; COMMIT;") connection=this;
    return result;
  });
  const store=f.open();
  assert.ok(connection);
  const sibling={...scope,sessionId:"sibling"};
  const unrelated={...scope,projectId:"another-project",projectUuid:"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"};
  const one=store.commit(intent(1));
  store.commit(intent(1,{scope:sibling}));
  store.commit(intent(1,{scope:unrelated}));
  assert.deepEqual(store.loadProject(scope.projectId).map(r=>r.scope),[scope,sibling]);
  assert.deepEqual(store.loadProject("unknown"),[]);
  assert.deepEqual(store.loadProject("another-project").map(r=>r.scope),[unrelated]);
  try {
    const damage=connection.prepare("UPDATE session_checkpoints SET checksum = ? WHERE project_id = ?");
    damage.run("0".repeat(64),unrelated.projectId);
    expectStoreError(()=>store.loadAll(),"INTEGRITY_ERROR");
    assert.equal(store.loadProject(scope.projectId)[0].checksum,one.checksum);
    expectStoreError(()=>store.loadProject(unrelated.projectId),"INTEGRITY_ERROR");
    damage.run("f".repeat(64),scope.projectId);
    expectStoreError(()=>store.loadProject(scope.projectId),"INTEGRITY_ERROR");
  } finally {store.close();}
});

test("initialize only explicitly reserved empty scratch; preserve occupied and sidecar files", async t=>{
  const root=await mkdtemp(path.join(os.tmpdir(),"teamforge-reserved-generation-"));
  t.after(()=>rm(root,{recursive:true,force:true}));
  const filePath=path.join(root,"g.db"),generationDescriptorHash="a".repeat(64);
  const options={filePath,generationDescriptorHash};
  assert.throws(()=>initializeReservedEmptyDurableSessionGeneration(options),{code:"STORAGE_ERROR"});
  await assert.rejects(stat(filePath),{code:"ENOENT"});
  await writeFile(filePath,Buffer.alloc(0),{flag:"wx"});
  // Even ordinary startup must not interpret the existing empty inode as fresh.
  assert.throws(()=>openDurableSessionStore(options),{code:"SCHEMA_MISMATCH"});
  assert.equal((await stat(filePath)).size,0);
  await writeFile(filePath+"-wal","retained",{flag:"wx"});
  assert.throws(()=>initializeReservedEmptyDurableSessionGeneration(options),{code:"STORAGE_ERROR"});
  assert.equal(await readFile(filePath+"-wal","utf8"),"retained");
  await rm(filePath+"-wal");
  const before=await stat(filePath,{bigint:true});
  const created=initializeReservedEmptyDurableSessionGeneration(options);
  try{assert.deepEqual(created.loadAll(),[]);}finally{created.close();}
  const after=await stat(filePath,{bigint:true}),bytes=await readFile(filePath);
  assert.equal(after.ino,before.ino);
  verifyEmptyDurableSessionGeneration(filePath,generationDescriptorHash);
  assert.throws(()=>initializeReservedEmptyDurableSessionGeneration(options),{code:"STORAGE_ERROR"});
  assert.deepEqual(await readFile(filePath),bytes);
});

test("private successor audit is immutable: exact empty binding only, no sidecar or nonempty mutation", async t => {
  const generationDescriptorHash="a".repeat(64);
  const f=await fixture(t,{generationDescriptorHash});
  const store=f.open();
  store.close();
  const initial=await readFile(f.filePath);
  const before=await stat(f.filePath,{bigint:true});
  verifyEmptyDurableSessionGeneration(f.filePath,generationDescriptorHash);
  expectStoreError(()=>verifyEmptyDurableSessionGeneration(f.filePath,"b".repeat(64)),"SCOPE_CONFLICT");
  assert.deepEqual(await readFile(f.filePath),initial);
  assert.equal((await stat(f.filePath,{bigint:true})).mtimeNs,before.mtimeNs);
  for(const suffix of ["-wal","-shm","-journal"]) {
    const sidecar=f.filePath+suffix;
    await writeFile(sidecar,"unrecognized sidecar",{mode:0o600});
    expectStoreError(()=>verifyEmptyDurableSessionGeneration(f.filePath,generationDescriptorHash),"STORAGE_ERROR");
    assert.equal(await readFile(sidecar,"utf8"),"unrecognized sidecar");
    assert.deepEqual(await readFile(f.filePath),initial);
    await rm(sidecar);
  }
  const active=f.open({existingOnly:true});
  active.commit(intent(1));
  active.close();
  const retained=await readFile(f.filePath);
  const retainedStat=await stat(f.filePath,{bigint:true});
  expectStoreError(()=>verifyEmptyDurableSessionGeneration(f.filePath,generationDescriptorHash),"SCOPE_CONFLICT");
  assert.deepEqual(await readFile(f.filePath),retained);
  assert.equal((await stat(f.filePath,{bigint:true})).mtimeNs,retainedStat.mtimeNs);
  const recovered=f.open({existingOnly:true});
  assert.equal(recovered.load(scope).revision,1);
  assert.equal(recovered.findOperation(lookup(1)).operationId,operationId(1));
});


test("private successor opens only an existing bound empty generation without replacing retained rows",async t=>{
  const descriptorHash="a".repeat(64);
  const f=await fixture(t,{generationDescriptorHash:descriptorHash});
  expectStoreError(()=>f.open({requireEmptyGeneration:true}),"INVALID_INPUT");
  await assert.rejects(stat(f.filePath),{code:"ENOENT"});
  expectStoreError(()=>f.open({requireEmptyGeneration:true,existingOnly:true}),"STORAGE_ERROR");
  const empty=f.open();empty.close();
  f.open({requireEmptyGeneration:true,existingOnly:true}).close();
  const old=f.open({existingOnly:true});old.commit(intent(1));old.close();
  const bytes=await readFile(f.filePath);
  expectStoreError(()=>f.open({requireEmptyGeneration:true,existingOnly:true}),"SCOPE_CONFLICT");
  assert.deepEqual(await readFile(f.filePath),bytes);
  const resumed=f.open({existingOnly:true});
  assert.equal(resumed.load(scope).revision,1);
  assert.deepEqual(resumed.findOperation(lookup(1)).result,operation(1).result);
});


test("private recovery refuses an orphan SHM even if its size is ordinary",async t=>{
  const descriptorHash="a".repeat(64);
  const f=await fixture(t,{generationDescriptorHash:descriptorHash});
  f.open().close();
  const exact=await readFile(f.filePath);
  const shm=f.filePath+"-shm",wal=f.filePath+"-wal";
  const orphan=Buffer.alloc(32768,0x5a);
  await writeFile(shm,orphan,{mode:0o600});
  expectStoreError(()=>recoverPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedBytes:exact}),"STORAGE_ERROR");
  assert.deepEqual(await readFile(f.filePath),exact);
  assert.deepEqual(await readFile(shm),orphan);
  await assert.rejects(stat(wal),{code:"ENOENT"});
});


test("clean private successor query-only lease excludes another process and never repairs missing or occupied data",async t=>{
  const descriptorHash="a".repeat(64);
  const f=await fixture(t,{generationDescriptorHash:descriptorHash});
  assert.throws(()=>holdClosedEmptyDurableSessionGeneration(f.filePath,descriptorHash),{code:"ENOENT"});
  await assert.rejects(stat(f.filePath),{code:"ENOENT"});
  f.open().close();
  const exact=await readFile(f.filePath);
  const uri=new URL("../src/durable-session-store.mjs",import.meta.url).href;
  const tryWriter=()=>spawnSync(process.execPath,["--input-type=module","-e",
    'import {openDurableSessionStore} from '+JSON.stringify(uri)+';try{openDurableSessionStore({filePath:process.argv[1],existingOnly:true,generationDescriptorHash:process.argv[2]}).close();console.log("OPEN")}catch(e){console.log(e.code,e.cause?.errcode);process.exitCode=23}',
    f.filePath,descriptorHash],{encoding:"utf8",timeout:10000});
  const lease=holdClosedEmptyDurableSessionGeneration(f.filePath,descriptorHash);
  try{
    const blocked=tryWriter();
    assert.equal(blocked.status,23,blocked.stdout);
    assert.match(blocked.stdout,/STORAGE_ERROR (5|6)\b/u);
  }finally{lease.close();lease.close();}
  assert.deepEqual(await readFile(f.filePath),exact);
  assert.equal(tryWriter().status,0);
  assert.deepEqual(await readFile(f.filePath),exact);
  const wal=f.filePath+"-wal",unverified=Buffer.from("unverified fixture WAL");
  await writeFile(wal,unverified,{flag:"wx"});
  expectStoreError(()=>holdClosedEmptyDurableSessionGeneration(f.filePath,descriptorHash),"STORAGE_ERROR");
  assert.deepEqual(await readFile(wal),unverified);
  assert.deepEqual(await readFile(f.filePath),exact);
  await rm(wal); // only the test's artificial sidecar
  const edited=f.open({existingOnly:true});edited.commit(intent(1));edited.close();
  const occupied=await readFile(f.filePath);
  expectStoreError(()=>holdClosedEmptyDurableSessionGeneration(f.filePath,descriptorHash),"SCOPE_CONFLICT");
  assert.deepEqual(await readFile(f.filePath),occupied);
});

test("read-only interrupted generation proof preserves every byte and never weakens clean startup",async t=>{
  const descriptorHash="a".repeat(64), f=await fixture(t,{generationDescriptorHash:descriptorHash});
  f.open().close();
  const exact=await readFile(f.filePath), wal=f.filePath+"-wal",shm=f.filePath+"-shm",journal=f.filePath+"-journal";
  const proof=(bytes=exact)=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedBytes:bytes});
  const unchanged=async()=>assert.deepEqual(await readFile(f.filePath),exact);
  proof();await unchanged();
  expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,{}),"INVALID_INPUT");
  expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedBytes:exact,expectedCut:[]}),"INVALID_INPUT");
  await writeFile(wal,Buffer.alloc(0));await writeFile(shm,Buffer.alloc(4));
  expectStoreError(proof,"STORAGE_ERROR");assert.equal((await stat(shm)).size,4);
  await rm(wal);await rm(shm);
  if(process.platform!=="win32"){
    const alias=path.join(f.root,"empty-sidecar");
    await writeFile(alias,Buffer.alloc(0));await symlink(alias,wal);
    expectStoreError(proof,"STORAGE_ERROR");await rm(wal);
    await link(alias,wal);expectStoreError(proof,"STORAGE_ERROR");await rm(wal);
    assert.equal((await stat(alias)).size,0);await rm(alias);
  }
  await writeFile(shm,Buffer.alloc(32768,0x5a));
  expectStoreError(proof,"STORAGE_ERROR");
  await writeFile(wal,Buffer.alloc(0));
  const snap=await stat(shm,{bigint:true});
  proof();expectStoreError(()=>verifyEmptyDurableSessionGeneration(f.filePath,descriptorHash),"STORAGE_ERROR");
  expectStoreError(()=>proof(Buffer.alloc(exact.length)),"STORAGE_ERROR");
  expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,"b".repeat(64),{expectedBytes:exact}),"SCOPE_CONFLICT");
  await unchanged();assert.equal((await stat(shm,{bigint:true})).mtimeNs,snap.mtimeNs);
  assert.deepEqual(await readFile(shm),Buffer.alloc(32768,0x5a));assert.equal((await stat(wal)).size,0);
  await writeFile(journal,"retained");
  expectStoreError(proof,"STORAGE_ERROR");assert.equal(await readFile(journal,"utf8"),"retained");
  await rm(journal);await writeFile(wal,"committed frames may exist");
  expectStoreError(proof,"STORAGE_ERROR");assert.equal(await readFile(wal,"utf8"),"committed frames may exist");
  await unchanged();
});

test("immutable and cleanup zero-WAL policies both refuse a different sidecar owner",async t=>{
  const descriptorHash="a".repeat(64),f=await fixture(t,{generationDescriptorHash:descriptorHash});
  f.open().close();
  const exact=await readFile(f.filePath),wal=f.filePath+"-wal";
  await writeFile(wal,Buffer.alloc(0),{flag:"wx"});
  const original=fs.lstatSync;
  // Model only a foreign-owned WAL stat; no root/chown or real external file.
  t.mock.method(fs,"lstatSync",(file,options)=>{
    const result=original(file,options);
    if(file===wal&&options?.bigint)Object.defineProperty(result,"uid",{value:result.uid+1n});
    return result;
  });
  syncBuiltinESMExports();
  try{
    expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedBytes:exact}),"STORAGE_ERROR");
    expectStoreError(()=>recoverPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedBytes:exact}),"STORAGE_ERROR");
  }finally{t.mock.restoreAll();syncBuiltinESMExports();}
  assert.deepEqual(await readFile(f.filePath),exact);
  assert.equal((await stat(wal)).size,0);
});

test("read-only interrupted A verifies exact historical cut with zero-byte WAL, not another revision",async t=>{
  const descriptorHash="a".repeat(64),f=await fixture(t,{generationDescriptorHash:descriptorHash});
  const store=f.open(), lineageId="previous-lineage";
  const saved=store.commit(intent(1,{checkpoint:{...checkpoint(1),lineageId,
    project:{descriptorHash,projectUuid:scope.projectUuid},realtime:{revision:1}}}));
  store.close();
  const exact=await readFile(f.filePath);
  const expectedCut=[{scope,epoch,lineageId,revision:1,checksum:saved.checksum}];
  const wal=f.filePath+"-wal",shm=f.filePath+"-shm";
  await writeFile(wal,Buffer.alloc(0));await writeFile(shm,Buffer.alloc(32768,0xa5));
  assert.deepEqual(inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,{expectedCut}),expectedCut);
  expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,
    {expectedCut:[{...expectedCut[0],revision:2}]}),"SCOPE_CONFLICT");
  expectStoreError(()=>inspectPrivateZeroWalGeneration(f.filePath,descriptorHash,
    {expectedCut:[{...expectedCut[0],lineageId:"another-lineage"}]}),"SCOPE_CONFLICT");
  assert.deepEqual(await readFile(f.filePath),exact);assert.deepEqual(await readFile(shm),Buffer.alloc(32768,0xa5));
  assert.equal((await stat(wal)).size,0);
});

test("only a Session's latest operations are kept, and what a store kept before is forgotten at its next start", async t => {
  const f = await fixture(t);
  const count = file => {
    const db = new DatabaseSync(file, { readOnly: true });
    try { return db.prepare("SELECT count(*) AS n FROM operation_results").get().n; } finally { db.close(); }
  };
  const store = f.open({ maxOperations: 16 });
  let saved;
  for (let n = 1; n <= 40; n++) saved = store.commit(intent(n));
  // Looked at after every second one, for a limit of 16.
  assert.equal(saved.forgottenRevision, 24);
  assert.equal(store.findOperation(lookup(24)), null);
  assert.equal(store.findOperation(lookup(25)).revision, 25);
  assert.equal(store.commit(intent(40)).replayed, true);
  store.close();
  assert.equal(count(f.filePath), 16);

  // As a long Session of an earlier version left it.
  const longer = f.open();
  for (let n = 41; n <= 80; n++) assert.equal(longer.commit(intent(n)).forgottenRevision, 0);
  longer.close();
  assert.equal(count(f.filePath), 56);
  const db = new DatabaseSync(f.filePath);
  db.prepare("UPDATE operation_results SET result_json='{}' WHERE revision = 30").run();
  db.close();
  const next = f.open({ maxOperations: 16 });
  const [row] = next.loadAll();
  next.rotateRestoredEpochs([{ scope, previousEpoch: epoch, previousChecksum: row.checksum, revision: 80, epoch: nextEpoch }]);
  next.close();
  assert.equal(count(f.filePath), 16);
});
