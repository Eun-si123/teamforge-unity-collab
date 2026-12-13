import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import {
  durableHierarchySnapshot, hierarchyRecordForTransform, hierarchySnapshotMessage,
  prepareHierarchySeed, setHierarchyRecordTransform,
} from "../src/hierarchy-model.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as defaults } from "../src/policy-profile.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";

// A confirmed edit in a large Scene used to re-encode every object of the
// durable checkpoint. Unchanged rows are now frozen copies whose canonical
// text the store reuses; these tests pin that reuse to the exact bytes and
// verdicts of a full encoding, and to the latest values of a changed row (#1143).

const scope = Object.freeze({
  projectId: "frozen-reuse-project",
  sessionId: "frozen-reuse-session",
  projectUuid: "11111111-1111-4111-8111-111111111111",
});
const epoch = "22222222-2222-4222-8222-222222222222";
const sceneId = "e".repeat(32);
const objectId = (index) => `GlobalObjectId_V1-2-${sceneId}-${9_223_372_036_854_770_000n + BigInt(index)}-0`;

async function stores(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-frozen-reuse-"));
  const opened = [];
  t.after(async () => {
    for (const store of opened) store.close();
    await rm(root, { recursive: true, force: true });
  });
  return (name, options = {}) => {
    const store = openDurableSessionStore({ filePath: path.join(root, `${name}.sqlite`), ...options });
    opened.push(store);
    return store;
  };
}

function deepFreeze(value) {
  if (value && typeof value === "object") {
    for (const child of Object.values(value)) deepFreeze(child);
    Object.freeze(value);
  }
  return value;
}

function nested(levels) {
  let value = { leaf: "x", n: -0, list: [1.5, true, null, "é"] };
  for (let level = 0; level < levels; level += 1) value = { level, value };
  return value;
}

function expectInvalid(run) {
  assert.throws(run, error => error.code === "INVALID_INPUT");
}

test("a frozen value stores the same bytes and gets the same limits as an equal unfrozen one (#1143)", async t => {
  const open = await stores(t);
  const plain = open("plain");
  const frozenStore = open("frozen");
  const shared = deepFreeze(nested(55));
  const write = (store, checkpoint, revision = 1) =>
    store.commit({ scope, epoch, baseRevision: revision === 1 ? 0 : 1, revision: 1, checkpoint });

  const expected = write(plain, { a: nested(55), b: [nested(55)] }).checksum;
  // The first write measures the frozen value, the second reuses its text.
  assert.equal(write(frozenStore, { a: shared, b: [shared] }).checksum, expected);
  assert.equal(write(frozenStore, { a: shared, b: [shared] }, 2).checksum, expected);

  // 55 levels fit at the top. Nine levels deeper they exceed the depth
  // limit, whether the value is encoded afresh or taken from the reuse.
  let deeper = shared;
  for (let level = 0; level < 9; level += 1) deeper = { deeper };
  let deeperPlain = nested(55);
  for (let level = 0; level < 9; level += 1) deeperPlain = { deeper: deeperPlain };
  expectInvalid(() => write(plain, deeperPlain, 2));
  expectInvalid(() => write(frozenStore, deeper, 2));

  // Only frozen values are reused: an unfrozen one changed in place is
  // encoded again with its new values.
  const unfrozen = open("unfrozen");
  const live = nested(3);
  unfrozen.commit({ scope, epoch, baseRevision: 0, revision: 1, checkpoint: { live } });
  live.value.level = 99;
  unfrozen.commit({ scope, epoch, baseRevision: 1, revision: 1, checkpoint: { live } });
  assert.equal(unfrozen.load(scope).checkpoint.live.value.level, 99);

  // A smaller store limit still counts the reused text in full.
  const small = open("small", { maxCheckpointBytes: 1024 });
  expectInvalid(() => small.commit({ scope, epoch, baseRevision: 0, revision: 1, checkpoint: { a: shared } }));
  assert.equal(small.load(scope), null);
  assert.equal(frozenStore.load(scope).checksum, expected);
});

test("a confirmed move reuses unchanged rows and stores the moved one's latest values (#1143)", async t => {
  const session = createSessionState();
  const seeded = prepareHierarchySeed(session, {
    requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0,
    objects: [0, 1, 2].map(index => ({
      objectId: objectId(index), name: `Cube ${index}`, parentObjectId: index ? objectId(0) : "",
      siblingIndex: index ? index - 1 : 0, localPosition: { x: index, y: 0, z: 0 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    })),
  }, defaults);
  assert.equal(seeded.error, undefined, seeded.reason);
  session.hierarchyObjects = seeded.nextObjects;
  session.hierarchySceneIds.add(sceneId);
  session.revision = 1;
  const records = [...session.hierarchyObjects.values()];
  const keyOf = record => [...session.hierarchyObjects].find(([, value]) => value === record)[0];
  const moved = records.find(record => record.objectId === objectId(2));

  const first = captureRealtimeCheckpoint(session);
  assert.deepEqual(durableHierarchySnapshot(session), hierarchySnapshotMessage(session, "", 0));
  assert.ok(first.hierarchy.objects.every(Object.isFrozen));

  const position = { x: 9, y: 8, z: 7 };
  setHierarchyRecordTransform(session, moved, { ...moved, localPosition: position });
  session.revision = 2;
  session.transforms.set(keyOf(moved), hierarchyRecordForTransform(moved, "move-1", "editor-a", 1, 2, 1_700_000_000_000));
  // A change made in place by any other path is picked up as well.
  records.find(record => record.objectId === objectId(1)).name = "Renamed in place";

  const second = captureRealtimeCheckpoint(session);
  assert.deepEqual(second.hierarchy, hierarchySnapshotMessage(session, "", 0));
  const byId = snapshot => new Map(snapshot.hierarchy.objects.map(row => [row.objectId, row]));
  assert.equal(byId(second).get(objectId(0)), byId(first).get(objectId(0)), "unchanged row is reused");
  assert.notEqual(byId(second).get(objectId(1)), byId(first).get(objectId(1)));
  assert.equal(byId(second).get(objectId(1)).name, "Renamed in place");
  assert.deepEqual(byId(second).get(objectId(2)).localPosition, position);

  const open = await stores(t);
  let store = open("session");
  store.commit({ scope, epoch, baseRevision: 0, revision: 1, checkpoint: { realtime: first } });
  store.commit({ scope, epoch, baseRevision: 1, revision: 1, checkpoint: { realtime: second } });
  store.close();
  store = open("session");
  const restored = restoreRealtimeCheckpoint(store.load(scope).checkpoint.realtime, defaults);
  const restoredMoved = [...restored.hierarchyObjects.values()].find(record => record.objectId === objectId(2));
  assert.deepEqual(restoredMoved.localPosition, position);
  assert.equal(restored.transforms.size, 1);
  assert.equal([...restored.hierarchyObjects.values()].find(record => record.objectId === objectId(1)).name,
    "Renamed in place");
});
