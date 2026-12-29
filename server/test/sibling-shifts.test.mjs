import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import { hierarchySnapshotMessage } from "../src/hierarchy-model.mjs";
import { createSessionAuthority, makeSessionKey } from "../src/session-authority.mjs";
import { FEWEST_SHIFTED } from "../src/sibling-shifts.mjs";
import { shiftedRows } from "../test-support/shifted-rows.mjs";

const pose = () => ({
  localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
});
const logicalId = number => `tf:${number.toString(16).padStart(32, "0")}`;

function connection(name, supportsSiblingShifts) {
  return {
    connectionId: `connection-${name}`, userId: `editor-${name}`, userName: name, userColor: "#336699",
    projectId: "project-a", sessionId: "session-a", sessionKey: makeSessionKey("project-a", "session-a"),
    supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true, supportsHierarchyActiveState: true,
    supportsHierarchyObjectSettings: true, supportsRectTransformLayout: true, supportsMessageParts: true, supportsSiblingShifts,
  };
}

/** What an Editor has: the rows it was given, kept up with what it is told. */
class Rows {
  constructor(objects) {
    this.rows = new Map(objects.map(row => [row.objectId, row]));
  }

  take(message) {
    const shifted = shiftedRows(this.rows.values(), message);
    for (const id of message.deletedObjectIds) this.rows.delete(id);
    for (const row of [...shifted, ...message.changedObjects]) this.rows.set(row.objectId, row);
  }

  sorted() {
    return [...this.rows.values()].sort((left, right) => left.objectId.localeCompare(right.objectId));
  }
}

function setup(count, hasOlder = true, nameLength = 0) {
  const authority = createSessionAuthority(Object.freeze({ ...DEFAULTS }));
  const [able, older] = [connection("able", true), connection("older", false)];
  for (const one of hasOlder ? [able, older] : [able]) authority.dispatch({ type: "register_presence", connection: one, requestId: "hello", nowUnixMs: 1_000 });
  const session = authority.sessions.get(able.sessionKey);
  // Every third one is a child of the first.
  const places = { "": 0, "saved-0": 0 };
  const objects = Array.from({ length: count }, (_, index) => {
    const parentObjectId = index % 3 === 0 && index > 0 ? "saved-0" : "";
    return { objectId: `saved-${index}`, name: `Rock ${index}`.padEnd(nameLength, "."), parentObjectId, siblingIndex: places[parentObjectId]++, ...pose() };
  });
  const [seeded] = authority.dispatch({ type: "hierarchy_seed", connection: able, nowUnixMs: 2_000,
    message: { requestId: "seed", userId: able.userId, sceneId: "scene", baseRevision: 0, objects } }).effects;
  assert.equal(seeded.message.type, "hierarchy_seed_accepted", JSON.stringify(seeded.message));
  let operations = 0;
  const operation = (kind, objectId, fields = {}) => {
    const requestId = `operation-${++operations}`;
    const { effects } = authority.dispatch({ type: "hierarchy_operation", connection: able, nowUnixMs: 3_000 + operations,
      message: { requestId, operationId: requestId, userId: able.userId, sceneId: "scene", baseRevision: session.revision, kind, objectId, ...fields } });
    if (effects.some(effect => effect.message?.type === "hierarchy_conflict")) return effects.find(effect => effect.message.type === "hierarchy_conflict").message;
    const told = one => {
      const own = effects.filter(effect => effect.message?.type === "hierarchy_applied" && effect.connectionIds.includes(one.connectionId));
      assert.equal(own.length, 1, JSON.stringify(effects).slice(0, 500));
      return own[0].message;
    };
    return { able: told(able), older: hasOlder ? told(older) : null };
  };
  return { session, operation, rows: () => structuredClone(hierarchySnapshotMessage(session).objects) };
}

test("an object made in front of many siblings only says how far those moved (#1143)", () => {
  const { operation } = setup(600);
  const told = operation("create_object", logicalId(1), { name: "First", parentObjectId: "", siblingIndex: 0, ...pose() });
  assert.deepEqual(told.able.changedObjects.map(row => row.name), ["First"]);
  assert.deepEqual(told.able.siblingShifts, [{ parentObjectId: "", first: 0, count: 401, by: 1 }]);
  assert.equal(told.older.changedObjects.length, 402);
  assert.equal("siblingShifts" in told.older, false);
  assert.ok(JSON.stringify(told.able).length * 50 < JSON.stringify(told.older).length);
});

test("an edit in front of thousands of siblings is refused only where someone needs all their rows (#1143)", () => {
  const refused = setup(6_000, true, 120).operation("delete_object", "saved-1");
  assert.equal(refused.reason, "hierarchy_snapshot_size_limit", JSON.stringify(refused).slice(0, 300));
  const { session, operation } = setup(6_000, false, 120);
  const told = operation("delete_object", "saved-1");
  assert.deepEqual(told.able.siblingShifts, [{ parentObjectId: "", first: 2, count: 3_999, by: -1 }]);
  assert.ok(JSON.stringify(told.able).length < 1_000);
  assert.ok(JSON.stringify([...session.operations.values()].at(-1).applied).length < 1_000, "an answer that is asked for again fits as well");
});

test("a few siblings are told as before (#1143)", () => {
  const { operation } = setup(3);
  const told = operation("create_object", logicalId(1), { name: "First", parentObjectId: "", siblingIndex: 0, ...pose() });
  assert.ok(told.able.changedObjects.length < FEWEST_SHIFTED);
  assert.equal(told.able, told.older);
});

test("whoever counts along has the rows that the others are sent (#1143)", () => {
  const { session, operation, rows } = setup(120);
  const [able, older] = [new Rows(rows()), new Rows(rows())];
  let state = 7;
  const random = below => (state = state * 48271 % 2147483647) % below;
  let shifted = 0;
  for (let step = 1; step <= 300; step++) {
    const present = [...session.hierarchyObjects.values()];
    const target = present[random(present.length)];
    const parentObjectId = ["", "saved-0"].filter(id => id !== target.objectId && (id === "" || present.some(row => row.objectId === id)))[random(2)] ?? "";
    const siblingIndex = random(present.filter(row => row.parentObjectId === parentObjectId).length + 1);
    const kind = ["create_object", "delete_object", "reparent_object", "reorder_sibling", "rename_object"][random(5)];
    if (kind === "delete_object" && target.objectId === "saved-0") continue;
    if (kind === "reparent_object" && target.parentObjectId === parentObjectId) continue;
    const told = {
      create_object: () => operation(kind, logicalId(step), { name: `Made ${step}`, parentObjectId, siblingIndex, ...pose() }),
      delete_object: () => operation(kind, target.objectId),
      reparent_object: () => operation(kind, target.objectId, { parentObjectId, siblingIndex, ...pose() }),
      reorder_sibling: () => operation(kind, target.objectId, { parentObjectId: target.parentObjectId,
        siblingIndex: random(present.filter(row => row.parentObjectId === target.parentObjectId).length) }),
      rename_object: () => operation(kind, target.objectId, { name: `Renamed ${step}` }),
    }[kind]();
    shifted += told.able.siblingShifts ? 1 : 0;
    able.take(JSON.parse(JSON.stringify(told.able)));
    older.take(JSON.parse(JSON.stringify(told.older)));
    assert.deepEqual(able.sorted(), older.sorted(), `${step}: ${kind}`);
  }
  assert.deepEqual(able.sorted(), new Rows(rows()).sorted());
  assert.ok(shifted > 100, `${shifted} of the edits were told as shifts`);
});
