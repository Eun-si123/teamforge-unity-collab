import assert from "node:assert/strict";
import test from "node:test";
import {
  hierarchySnapshotAdmissionByteLength,
  hierarchySnapshotMessage,
  prepareHierarchyOperation,
  prepareHierarchySeed,
  setHierarchyRecordTransform,
  snapshotAdmissionByteLength,
  validateHierarchyOperation,
} from "../src/hierarchy-model.mjs";

// Hierarchy edits measure only what they touch, share untouched records with
// the current Hierarchy and skip the parent-graph pass when no parent link
// changes (#1143). These tests hold each shortcut to the full answer.

const sceneId = "scene-편집-비용";
const key = (objectId) => JSON.stringify([sceneId, objectId]);
const measuredFresh = (state) => snapshotAdmissionByteLength(hierarchySnapshotMessage(state));
const editor = { userId: "editor-a" };

function config(overrides = {}) {
  return Object.freeze({
    maxHierarchyObjects: 64,
    maxHierarchyTombstones: 6,
    maxHierarchySnapshotBytes: 1024 * 1024,
    maxHierarchyDepth: 4,
    maxHierarchyNameLength: 128,
    ...overrides,
  });
}

function transform(seed = 0) {
  return {
    localPosition: { x: seed * 0.125, y: -seed, z: 1e-7 * seed },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
  };
}

function saved(objectId, parentObjectId = "", siblingIndex = 0, name = objectId) {
  return { objectId, name, parentObjectId, siblingIndex, ...transform() };
}

function seededState(objects, settings = config()) {
  const state = { revision: 0, hierarchyObjects: new Map(), hierarchyTombstones: new Map(), hierarchySceneIds: new Set() };
  const prepared = prepareHierarchySeed(state, { requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0, objects }, settings);
  assert.equal(prepared.error, undefined, prepared.reason);
  state.hierarchyObjects = prepared.nextObjects;
  state.hierarchySceneIds.add(sceneId);
  return state;
}

let operationCount = 0;
function operation(state, kind, objectId, fields = {}) {
  operationCount += 1;
  const message = {
    requestId: `request-${operationCount}`,
    operationId: `operation-${operationCount}`,
    userId: "editor-a",
    kind,
    sceneId,
    objectId,
    baseRevision: state.revision,
    ...fields,
  };
  assert.equal(validateHierarchyOperation(message, config()), null, `${kind} must be a valid request`);
  return message;
}

function commit(state, prepared) {
  state.hierarchyObjects = prepared.nextObjects;
  state.hierarchyTombstones = prepared.nextTombstones;
  state.revision = prepared.serverRevision;
}

test("the remembered snapshot length counts only what Editors are sent of a changed value (#1143)", () => {
  const settings = config(), state = seededState([saved("plain"), saved("lamp", "", 1)], settings);
  hierarchySnapshotAdmissionByteLength(state);
  for (const [kind, objectId, fields] of [["set_materials", "plain", { hasMaterials: true, materials: [""] }],
    ["set_rigidbody", "lamp", { hasRigidbody: true, rigidbody: { present: false } }], ["delete_object", "plain", {}]]) {
    const prepared = prepareHierarchyOperation(state, operation(state, kind, objectId, fields), editor, settings, false);
    assert.equal(prepared.conflict, undefined, prepared.reason);
    commit(state, prepared);
    assert.equal(hierarchySnapshotAdmissionByteLength(state), measuredFresh(state), kind);
  }
});

// A small deterministic generator, so a failure names a reproducible step.
function generator(seed) {
  let value = seed >>> 0;
  return (limit) => {
    value = (Math.imul(value, 1664525) + 1013904223) >>> 0;
    // The high bits: an LCG's low bits repeat with a short period.
    return Math.floor((value / 2 ** 32) * limit);
  };
}

// An independent, deliberately simple full check of every parent chain.
function referenceGraphError(state, maximumDepth) {
  const byId = new Map(Array.from(state.hierarchyObjects.values(), (row) => [row.objectId, row]));
  for (const row of byId.values()) {
    const seen = new Set([row.objectId]);
    let depth = 0;
    for (let parent = row.parentObjectId; parent; parent = byId.get(parent).parentObjectId) {
      if (!byId.has(parent)) return `missing parent of ${row.objectId}`;
      if (seen.has(parent)) return `cycle through ${row.objectId}`;
      if (++depth > maximumDepth) return `depth of ${row.objectId}`;
      seen.add(parent);
    }
  }
  return null;
}

const names = ["짧음", "A much longer GameObject name that grows the snapshot", "Café 🎈", "x"];

function randomEdit(state, next, created) {
  const ids = Array.from(state.hierarchyObjects.values(), (row) => row.objectId);
  const target = ids[next(ids.length)];
  const choice = next(8);
  if (choice === 0 || ids.length < 4) {
    const objectId = `tf:${(created.count += 1).toString(16).padStart(32, "0")}`;
    return operation(state, "create_object", objectId, {
      name: names[next(names.length)], parentObjectId: target && next(3) !== 0 ? target : "",
      siblingIndex: next(4), ...transform(created.count),
      ...(next(2) ? { activeState: "inactive" } : {}),
    });
  }
  if (choice === 1) return operation(state, "rename_object", target, { name: names[next(names.length)] });
  if (choice === 2) return operation(state, "reorder_sibling", target, { siblingIndex: next(5) });
  if (choice === 3) {
    return operation(state, "reparent_object", target, {
      parentObjectId: next(3) === 0 ? "" : ids[next(ids.length)], siblingIndex: next(4), ...transform(next(9)),
    });
  }
  if (choice === 4) return operation(state, "set_active_state", target, { activeState: next(2) ? "active" : "inactive" });
  if (choice === 5) {
    return operation(state, "set_object_settings", target, { tag: next(2) ? "Player" : "Untagged", layer: next(32), staticFlags: next(8) });
  }
  return operation(state, "delete_object", target);
}

test("every edit's remembered Hierarchy length equals a fresh measurement (#1143)", () => {
  const settings = config({ maxHierarchyDepth: 6 });
  for (const seed of [1, 2, 3, 4, 5]) {
    const state = seededState([
      saved("root"), saved("child-a", "root", 0, "이름 있는 자식"), saved("child-b", "root", 1),
      saved("leaf", "child-a"), saved("other-root", "", 1),
    ], settings);
    const next = generator(seed);
    const created = { count: seed * 1000 };
    let accepted = 0;
    const kinds = new Set();
    for (let step = 0; step < 160; step += 1) {
      const message = randomEdit(state, next, created);
      const before = hierarchySnapshotAdmissionByteLength(state);
      const prepared = prepareHierarchyOperation(state, message, editor, settings, false);
      if (prepared.conflict) {
        assert.equal(hierarchySnapshotAdmissionByteLength(state), before, `seed ${seed} step ${step}: a refused edit changed nothing`);
        continue;
      }
      commit(state, prepared);
      accepted += 1;
      kinds.add(message.kind);
      assert.equal(hierarchySnapshotAdmissionByteLength(state), measuredFresh(state),
        `seed ${seed} step ${step}: ${message.kind}`);
      // Edits that skip the full parent-graph pass must still leave a valid graph.
      assert.equal(referenceGraphError(state, settings.maxHierarchyDepth), null,
        `seed ${seed} step ${step}: ${message.kind} left an invalid graph`);
      // A later move adjusts the adopted length in place.
      const moved = state.hierarchyObjects.values().next().value;
      if (moved && next(3) === 0) {
        setHierarchyRecordTransform(state, moved, {
          localPosition: { x: 123.456789, y: -0.000001, z: 1e21 },
          localRotation: { x: 0, y: 0.7071067811865476, z: 0, w: 0.7071067811865476 },
          localScale: { x: 2, y: 2, z: 2 },
        });
        assert.equal(hierarchySnapshotAdmissionByteLength(state), measuredFresh(state), `seed ${seed} step ${step}: move`);
      }
    }
    assert.ok(accepted > 60, `seed ${seed} accepted only ${accepted} edits`);
    assert.equal(state.hierarchyTombstones.size, settings.maxHierarchyTombstones, "the run must reach tombstone eviction");
    assert.equal(kinds.size, 7, `seed ${seed} accepted only ${Array.from(kinds)}`);
  }
});

test("edits reuse deletion history but never evict from a published Hierarchy (#622)", () => {
  const state = seededState([saved("live"), saved("other", "", 1), saved("gone", "", 2), saved("child", "gone")]);
  const settings = config({ maxHierarchyTombstones: 2 });
  const prepare = (message, limits = settings) => prepareHierarchyOperation(state, message, editor, limits, false);
  commit(state, prepare(operation(state, "delete_object", "gone")));
  const history = state.hierarchyTombstones;
  const before = structuredClone(history);
  const rename = operation(state, "rename_object", "live", { name: "수정 중" });
  const edit = prepare(rename);
  assert.equal(edit.nextTombstones, history);
  commit(state, edit);
  assert.equal(hierarchySnapshotAdmissionByteLength(state), measuredFresh(state));

  const deletion = operation(state, "delete_object", "other");
  const reduced = operation(state, "set_active_state", "live", { activeState: "inactive" });
  for (const [message, limits] of [
    [deletion, settings],
    [reduced, config({ maxHierarchyTombstones: 1 })],
  ]) {
    const beforeBytes = measuredFresh(state);
    const proposed = prepare(message, limits);
    assert.equal(proposed.conflict, "hierarchy_tombstone_limit");
    assert.equal(proposed.nextObjects, undefined);
    assert.equal(proposed.nextTombstones, undefined);
    assert.equal(hierarchySnapshotAdmissionByteLength(state), beforeBytes);
    assert.equal(state.hierarchyTombstones, history);
    assert.deepEqual([...history], [...before]);
  }
  const proposed = prepare(reduced);
  assert.equal(proposed.conflict, undefined, proposed.reason);
  assert.equal(proposed.nextTombstones, history);
  const projected = { ...state };
  commit(projected, proposed);
  const exact = measuredFresh(projected);
  assert.equal(hierarchySnapshotAdmissionByteLength(projected), exact);
  assert.equal(prepare(reduced, { ...settings, maxHierarchySnapshotBytes: exact - 1 }).conflict, "hierarchy_snapshot_size_limit");
  assert.equal(prepare(reduced, { ...settings, maxHierarchySnapshotBytes: exact }).conflict, undefined);
});

test("an edit exactly at the Hierarchy budget is accepted and one byte over is refused with the size it needs (#1143)", () => {
  const state = seededState([saved("root"), saved("child", "root")]);
  const rename = operation(state, "rename_object", "child", { name: "a considerably longer replacement name 이름" });
  const probe = prepareHierarchyOperation(state, rename, editor, config(), false);
  assert.equal(probe.conflict, undefined);
  const neededBytes = measuredFresh({ ...state, hierarchyObjects: probe.nextObjects, hierarchyTombstones: probe.nextTombstones });

  const refused = prepareHierarchyOperation(state, rename, editor, config({ maxHierarchySnapshotBytes: neededBytes - 1 }), false);
  assert.equal(refused.conflict, "hierarchy_snapshot_size_limit");
  assert.match(refused.reason, new RegExp(`would need a ${neededBytes}-byte`));
  // The refusal reports the committed row, not the rejected rename.
  assert.deepEqual(refused.authoritativeObject, state.hierarchyObjects.get(key("child")));
  assert.equal(refused.authoritativeObject.name, "child");

  const accepted = prepareHierarchyOperation(state, rename, editor, config({ maxHierarchySnapshotBytes: neededBytes }), false);
  assert.equal(accepted.conflict, undefined);

  const deletion = operation(state, "delete_object", "root");
  const deleted = prepareHierarchyOperation(state, deletion, editor, config(), false);
  const deletedBytes = measuredFresh({ ...state, hierarchyObjects: deleted.nextObjects, hierarchyTombstones: deleted.nextTombstones });
  const tight = prepareHierarchyOperation(state, deletion, editor, config({ maxHierarchySnapshotBytes: deletedBytes - 1 }), false);
  assert.equal(tight.conflict, "hierarchy_snapshot_size_limit", "tombstones count toward the measured size");
});

test("an edit changes only its own copies of records, even when it is refused or never published (#1143)", () => {
  const state = seededState([saved("root"), saved("a", "root", 0), saved("b", "root", 1), saved("c", "root", 2)]);
  const before = structuredClone(Array.from(state.hierarchyObjects));
  const originals = new Map(state.hierarchyObjects);

  const edits = [
    operation(state, "rename_object", "a", { name: "renamed" }),
    operation(state, "reorder_sibling", "c", { siblingIndex: 0 }),
    operation(state, "reparent_object", "b", { parentObjectId: "", siblingIndex: 0, ...transform(3) }),
    operation(state, "set_active_state", "root", { activeState: "inactive" }),
    operation(state, "set_object_settings", "a", { tag: "Player", layer: 5, staticFlags: 1 }),
    operation(state, "delete_object", "a"),
  ];
  for (const message of edits) {
    const prepared = prepareHierarchyOperation(state, message, editor, config(), false);
    assert.equal(prepared.conflict, undefined, message.kind);
    for (const [entryKey, row] of prepared.nextObjects) {
      if (prepared.changedObjects.some((changed) => key(changed.objectId) === entryKey)) {
        assert.notEqual(row, originals.get(entryKey), `${message.kind} must copy ${entryKey} before changing it`);
      }
    }
  }
  // A refused move and a refused size check leave the published records alone too.
  const tooDeep = operation(state, "reparent_object", "root", { parentObjectId: "c", siblingIndex: 0, ...transform() });
  assert.equal(prepareHierarchyOperation(state, tooDeep, editor, config(), false).conflict, "parent_cycle");
  const tooBig = prepareHierarchyOperation(state, edits[0], editor, config({ maxHierarchySnapshotBytes: 1 }), false);
  assert.equal(tooBig.conflict, "hierarchy_snapshot_size_limit");

  assert.deepEqual(Array.from(state.hierarchyObjects), before);
  for (const [entryKey, row] of state.hierarchyObjects) assert.equal(row, originals.get(entryKey));
});

test("the parent depth limit still holds when a deep chain is reached through an object already measured (#1143)", () => {
  // root -> a -> b -> c is depth 3. "d" is listed after "c" was measured, so
  // its walk stops at "c" and must still add c's depth.
  const settings = config({ maxHierarchyDepth: 3 });
  const empty = () => ({ revision: 0, hierarchyObjects: new Map(), hierarchyTombstones: new Map(), hierarchySceneIds: new Set() });
  const chain = [saved("c", "b"), saved("b", "a"), saved("a", "root"), saved("root")];
  const atLimit = prepareHierarchySeed(empty(), { requestId: "s", userId: "editor-a", sceneId, baseRevision: 0, objects: chain }, settings);
  assert.equal(atLimit.error, undefined);
  const overLimit = prepareHierarchySeed(empty(),
    { requestId: "s", userId: "editor-a", sceneId, baseRevision: 0, objects: [...chain, saved("d", "c")] }, settings);
  assert.equal(overLimit.error, "invalid_hierarchy_seed");
  assert.match(overLimit.reason, /maximum parent depth/);

  const cycle = prepareHierarchySeed(empty(),
    { requestId: "s", userId: "editor-a", sceneId, baseRevision: 0, objects: [saved("p", "q"), saved("q", "p"), saved("r")] }, settings);
  assert.match(cycle.reason, /parent cycle/);
  const missing = prepareHierarchySeed(empty(),
    { requestId: "s", userId: "editor-a", sceneId, baseRevision: 0, objects: [saved("r"), saved("orphan", "nobody")] }, settings);
  assert.match(missing.reason, /missing parent/);

  // A new object under the deepest one is refused, and one level up is not.
  const deepState = seededState(chain, settings);
  const underDeepest = (parentObjectId, objectId) => prepareHierarchyOperation(deepState,
    operation(deepState, "create_object", objectId, { name: "new", parentObjectId, siblingIndex: 0, ...transform() }),
    editor, settings, false);
  const tooDeepCreate = underDeepest("c", `tf:${"d".repeat(32)}`);
  assert.equal(tooDeepCreate.conflict, "invalid_hierarchy");
  assert.match(tooDeepCreate.reason, /maximum parent depth/);
  assert.equal(underDeepest("b", `tf:${"d".repeat(32)}`).conflict, undefined);

  // A move under the deepest object is still refused on an edit.
  const state = seededState(chain, settings);
  const extra = operation(state, "create_object", `tf:${"e".repeat(32)}`, { name: "extra", parentObjectId: "", siblingIndex: 0, ...transform() });
  commit(state, prepareHierarchyOperation(state, extra, editor, settings, false));
  const moveUnderDeepest = operation(state, "reparent_object", `tf:${"e".repeat(32)}`, { parentObjectId: "c", siblingIndex: 0, ...transform() });
  const refused = prepareHierarchyOperation(state, moveUnderDeepest, editor, settings, false);
  assert.equal(refused.conflict, "invalid_hierarchy");
  assert.match(refused.reason, /maximum parent depth/);
  assert.deepEqual(refused.authoritativeObject, state.hierarchyObjects.get(key(`tf:${"e".repeat(32)}`)));
  assert.equal(refused.authoritativeObject.parentObjectId, "");
});

test("every possible move of every subtree gets the same verdict as a full parent-graph check (#1143)", () => {
  // Two trees of different heights under a limit of 3, plus a lone object, so
  // moves land shallower, level and deeper with subtrees of every height.
  const settings = config({ maxHierarchyDepth: 3 });
  const objects = [
    saved("r1"), saved("a", "r1"), saved("b", "a"), saved("c", "b"), saved("d", "a", 1), saved("e", "d"),
    saved("r2", "", 1), saved("f", "r2"), saved("g", "f"), saved("h", "", 2),
  ];
  const state = seededState(objects, settings);
  const ids = objects.map((row) => row.objectId);
  let refusedForDepth = 0;
  let accepted = 0;
  for (const objectId of ids) {
    for (const parentObjectId of ["", ...ids]) {
      const prepared = prepareHierarchyOperation(state,
        operation(state, "reparent_object", objectId, { parentObjectId, siblingIndex: 0, ...transform() }), editor, settings, false);
      const moved = new Map(Array.from(state.hierarchyObjects, ([rowKey, row]) => [rowKey, { ...row }]));
      moved.get(key(objectId)).parentObjectId = parentObjectId;
      const expected = referenceGraphError({ hierarchyObjects: moved }, settings.maxHierarchyDepth);
      const label = `${objectId} under "${parentObjectId}"`;
      if (expected?.startsWith("cycle")) {
        assert.equal(prepared.conflict, "parent_cycle", label);
      } else if (expected) {
        assert.equal(prepared.conflict, "invalid_hierarchy", label);
        assert.match(prepared.reason, /maximum parent depth/, label);
        refusedForDepth += 1;
      } else {
        assert.equal(prepared.conflict, undefined, `${label}: ${prepared.reason}`);
        accepted += 1;
      }
    }
  }
  assert.ok(refusedForDepth > 10 && accepted > 30, `refused ${refusedForDepth}, accepted ${accepted}`);
});

test("the oldest records of what a Session made and deleted make room for the next edit (#1143)", () => {
  const settings = config({ maxHierarchyTombstones: 64 }), state = seededState([saved("gone"), saved("live", "", 1)], settings);
  const apply = (message, limits = settings) => {
    const prepared = prepareHierarchyOperation(state, message, editor, limits, false);
    if (!prepared.conflict) commit(state, prepared);
    return prepared;
  };
  const made = (n) => `tf:${String(n).padStart(32, "0")}`;
  apply(operation(state, "delete_object", "gone"));
  for (let n = 0; n < 20; n++) {
    apply(operation(state, "create_object", made(n), { name: `Tile ${n}`, parentObjectId: "", siblingIndex: 1, ...transform() }));
    apply(operation(state, "delete_object", made(n)));
  }
  const full = config({ maxHierarchyTombstones: 64, maxHierarchySnapshotBytes: measuredFresh(state) });
  const before = [...state.hierarchyTombstones.keys()];
  const rename = apply(operation(state, "rename_object", "live", { name: "a longer name" }), full);
  assert.equal(rename.conflict, undefined, rename.reason);
  const after = [...state.hierarchyTombstones.keys()];
  // Teammates who still have it in their Scene file are told of the first one for good.
  assert.equal(after[0], key("gone"));
  assert.ok(after.length < before.length && after.length > 15);
  assert.deepEqual(after.slice(1), before.slice(before.length - after.length + 1));
  assert.equal(hierarchySnapshotAdmissionByteLength(state), measuredFresh(state));
  assert.equal(apply(operation(state, "rename_object", "live", { name: "x".repeat(120) }),
    config({ maxHierarchySnapshotBytes: 300 })).conflict, "hierarchy_snapshot_size_limit");
  // Also when there are too many of them.
  apply(operation(state, "rename_object", "live", { name: "short" }), config({ maxHierarchyTombstones: 5 }));
  assert.deepEqual([...state.hierarchyTombstones.keys()], [key("gone"), ...[16, 17, 18, 19].map(n => key(made(n)))]);
});
