import assert from "node:assert/strict";
import test from "node:test";
import {
  durableHierarchySnapshot,
  hierarchyExceedsSnapshotAdmission,
  hierarchySnapshotMessage,
  hierarchyOperationFingerprint,
  snapshotAdmissionByteLength,
  exceedsSnapshotAdmission,
  SNAPSHOT_REQUEST_ID_HEADROOM_BYTES,
  isLogicalHierarchyObjectId,
  noteHierarchyStructureChange,
  prepareHierarchyOperation,
  prepareHierarchySeed,
  restoreHierarchyCheckpoint,
  validateHierarchyOperation,
  validateHierarchySeed,
} from "../src/hierarchy-model.mjs";
import { createSessionState } from "../src/session-authority.mjs";

const config = Object.freeze({
  maxHierarchyObjects: 3,
  maxHierarchyTombstones: 4,
  maxHierarchySnapshotBytes: 1024 * 1024,
  maxHierarchyDepth: 8,
  maxHierarchyNameLength: 128,
});

function transform() {
  return {
    localPosition: { x: 0, y: 0, z: 0 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
  };
}

function saved(objectId, parentObjectId = "", siblingIndex = 0) {
  return {
    objectId,
    name: objectId,
    parentObjectId,
    siblingIndex,
    ...transform(),
  };
}

function seed(sceneId, baseRevision, objects) {
  return {
    requestId: `seed-${sceneId}`,
    userId: "editor-a",
    sceneId,
    baseRevision,
    objects,
  };
}

function session() {
  return {
    revision: 0,
    hierarchyObjects: new Map(),
    hierarchyTombstones: new Map(),
    hierarchySceneIds: new Set(),
  };
}

test("Hierarchy byte admission preserves the exact sorted wire budget", () => {
  const state = session();
  state.revision = 12;
  state.hierarchySceneIds = new Set(["scene-b", "scene-a"]);
  state.hierarchyObjects.set("b", {
    ...saved("b"),
    sceneId: "scene-b",
    name: "  받은 오브젝트 🎭  ",
    createdRevision: 1,
    hierarchyRevision: 12,
  });
  state.hierarchyObjects.set("a", {
    ...saved("a"),
    sceneId: "scene-a",
    name: "Café",
    createdRevision: 2,
    hierarchyRevision: 12,
  });
  for (const [objectId, deletedRevision] of [["late", 11], ["early", 3]]) {
    state.hierarchyTombstones.set(objectId, {
      sceneId: "scene-a",
      objectId,
      deletedRevision,
      deletedByUserId: "유저",
      serverTimestampUnixMs: 1700000000000,
    });
  }
  const worst = Number.MAX_SAFE_INTEGER;
  const wire = hierarchySnapshotMessage({ ...state, revision: worst }, "", worst);
  assert.deepEqual(wire.sceneIds, ["scene-a", "scene-b"]);
  assert.deepEqual(wire.objects.map(({ objectId }) => objectId), ["a", "b"]);
  assert.deepEqual(wire.tombstones.map(({ objectId }) => objectId), ["early", "late"]);
  const limit = Buffer.byteLength(JSON.stringify(wire)) + SNAPSHOT_REQUEST_ID_HEADROOM_BYTES;
  assert.equal(hierarchyExceedsSnapshotAdmission(state, limit - 1), true);
  assert.equal(hierarchyExceedsSnapshotAdmission(state, limit), false);
  assert.equal(hierarchyExceedsSnapshotAdmission(state, limit + 1), false);
  assert.deepEqual([...state.hierarchyObjects.keys()], ["b", "a"]);
});

test("hierarchy names preserve printable leading/trailing spaces instead of revision-loop normalization", () => {
  const message = seed("scene-spaces", 0, [{ ...saved("global-spaced"), name: "  Spaced Name  " }]);
  assert.equal(validateHierarchySeed(message, config), null);
  const prepared = prepareHierarchySeed(session(), message, config);
  assert.equal(prepared.error, undefined);
  assert.equal(Array.from(prepared.nextObjects.values())[0].name, "  Spaced Name  ");
});

test("logical hierarchy IDs are strict lowercase session IDs", () => {
  assert.equal(isLogicalHierarchyObjectId("tf:0123456789abcdef0123456789abcdef"), true);
  assert.equal(isLogicalHierarchyObjectId("tf:0123456789ABCDEF0123456789abcdef"), false);
  assert.equal(isLogicalHierarchyObjectId("tf:0123"), false);
  assert.equal(isLogicalHierarchyObjectId("GlobalObjectId_V1-2-scene-1-0"), false);
});

test("clean hierarchy seed rejects duplicate normalized identities instead of selecting the last record", () => {
  for (const duplicateId of ["global-root", " global-root "]) {
    const message = seed("scene-a", 0, [
      saved("global-root"),
      { ...saved(duplicateId), name: "Conflicting record", localPosition: { x: 99, y: 0, z: 0 } },
    ]);
    assert.match(validateHierarchySeed(message, config), /duplicate objectId/);
  }
});

test("clean hierarchy seed rejects logical identities after normalizing whitespace", () => {
  const message = seed("scene-a", 0, [saved(" tf:0123456789abcdef0123456789abcdef ")]);
  assert.match(validateHierarchySeed(message, config), /saved-object identity/);
});

test("clean hierarchy seed preserves unique normalized identities and duplicate display names", () => {
  const message = seed(" scene-a ", 0, [
    { ...saved(" global-root "), name: "Same name" },
    { ...saved(" global-child ", " global-root "), name: "Same name" },
  ]);
  assert.equal(validateHierarchySeed(message, config), null);
  const prepared = prepareHierarchySeed(session(), message, config);
  assert.equal(prepared.error, undefined);
  assert.equal(prepared.nextObjects.size, 2);
  assert.equal(prepared.nextObjects.get(JSON.stringify(["scene-a", "global-child"])).parentObjectId, "global-root");
  assert.deepEqual(Array.from(prepared.nextObjects.values(), (record) => record.name), ["Same name", "Same name"]);
});

test("clean hierarchy seed canonicalizes independent sibling groups without mixing parents", () => {
  const message = seed("scene-groups", 0, [
    saved("root-b", "", 4),
    saved("child-b2", "root-b", 1),
    saved("root-a", "", 4),
    saved("child-a2", "root-a", 7),
    saved("child-b1", "root-b", 1),
    saved("child-a1", "root-a", 2),
  ]);
  const expandedConfig = { ...config, maxHierarchyObjects: 10 };
  assert.equal(validateHierarchySeed(message, expandedConfig), null);
  const prepared = prepareHierarchySeed(session(), message, expandedConfig);
  assert.equal(prepared.error, undefined);
  const get = (id) => prepared.nextObjects.get(JSON.stringify(["scene-groups", id]));
  assert.equal(get("root-a").siblingIndex, 0);
  assert.equal(get("root-b").siblingIndex, 1);
  assert.equal(get("child-a1").siblingIndex, 0);
  assert.equal(get("child-a2").siblingIndex, 1);
  assert.equal(get("child-b1").siblingIndex, 0);
  assert.equal(get("child-b2").siblingIndex, 1);
  for (const record of prepared.nextObjects.values()) {
    assert.equal(record.hierarchyRevision, 0);
  }
});

test("first Hierarchy seed ignores expired leases and edit state in other Scenes (#671)", () => {
  const model = session();
  const now = 100;
  const key = (sceneId) => JSON.stringify([sceneId, "global-missing"]);
  const expired = { sceneId: "scene-a", expiresAtUnixMs: now };
  model.locks = new Map([
    [key("scene-a"), expired],
    [key("scene-b"), { sceneId: "scene-b", expiresAtUnixMs: now + 1 }],
  ]);
  model.transforms = new Map([[key("scene-b"), { sceneId: "scene-b" }]]);
  const message = seed("scene-a", 0, []);
  assert.equal(prepareHierarchySeed(model, message, config, now).error, undefined);

  expired.expiresAtUnixMs = now + 1;
  const refused = prepareHierarchySeed(model, message, config, now);
  assert.equal(refused.error, "hierarchy_seed_conflict");
  assert.match(refused.reason, /locked object/);
});

test("clean hierarchy seed identifies parent cycles separately from excessive acyclic depth", () => {
  const cyclic = seed("scene-a", 0, [saved("global-a", "global-b"), saved("global-b", "global-a")]);
  assert.equal(validateHierarchySeed(cyclic, config), null);
  const cyclicState = session();
  assert.deepEqual(prepareHierarchySeed(cyclicState, cyclic, config), {
    error: "invalid_hierarchy_seed",
    reason: "Hierarchy contains a parent cycle.",
  });
  assert.equal(cyclicState.hierarchyObjects.size, 0);

  const deep = seed("scene-a", 0, [
    saved("global-a"), saved("global-b", "global-a"), saved("global-c", "global-b"),
  ]);
  const shallowConfig = { ...config, maxHierarchyDepth: 1 };
  assert.equal(validateHierarchySeed(deep, shallowConfig), null);
  assert.deepEqual(prepareHierarchySeed(session(), deep, shallowConfig), {
    error: "invalid_hierarchy_seed",
    reason: "Hierarchy exceeds the configured maximum parent depth.",
  });
});

test("clean hierarchy seed rejects logical identities and aggregate Session growth", () => {
  const invalidLogical = seed("scene-a", 0, [saved("tf:0123456789abcdef0123456789abcdef")]);
  assert.match(validateHierarchySeed(invalidLogical, config), /saved-object identity/);

  const state = session();
  const first = seed("scene-a", 0, [saved("global-a"), saved("global-b", "global-a")]);
  assert.equal(validateHierarchySeed(first, config), null);
  const preparedFirst = prepareHierarchySeed(state, first, config);
  assert.equal(preparedFirst.error, undefined);
  state.hierarchyObjects = preparedFirst.nextObjects;
  state.hierarchySceneIds.add("scene-a");

  const second = seed("scene-b", 0, [saved("global-c"), saved("global-d")]);
  assert.equal(validateHierarchySeed(second, config), null);
  const preparedSecond = prepareHierarchySeed(state, second, config);
  assert.equal(preparedSecond.error, "hierarchy_object_limit");
  assert.equal(state.hierarchyObjects.size, 2, "prepare must not mutate authoritative state on rejection");
});

test("hierarchy operations reject malformed logical create IDs and stale revisions without mutation", () => {
  const state = session();
  const first = seed("scene-a", 0, [saved("global-root")]);
  state.hierarchyObjects = prepareHierarchySeed(state, first, config).nextObjects;
  state.hierarchySceneIds.add("scene-a");

  const malformed = {
    requestId: "request-create",
    operationId: "operation-create",
    userId: "editor-a",
    sceneId: "scene-a",
    objectId: "tf:BAD",
    kind: "create_object",
    baseRevision: 0,
    name: "Child",
    parentObjectId: "global-root",
    siblingIndex: 0,
    ...transform(),
  };
  assert.match(validateHierarchyOperation(malformed, config), /logical objectId/);

  const unseeded = {
    ...malformed,
    objectId: "tf:0123456789abcdef0123456789abcdef",
    sceneId: "scene-b",
    baseRevision: 0,
  };
  assert.equal(validateHierarchyOperation(unseeded, config), null);
  const unseededPrepared = prepareHierarchyOperation(state, unseeded, { userId: "editor-a" }, config, false);
  assert.equal(unseededPrepared.conflict, "hierarchy_scene_unseeded");

  const stale = {
    ...malformed,
    objectId: "tf:0123456789abcdef0123456789abcdef",
    baseRevision: 1,
  };
  assert.equal(validateHierarchyOperation(stale, config), null);
  const prepared = prepareHierarchyOperation(state, stale, { userId: "editor-a" }, config, false);
  assert.equal(prepared.conflict, "stale_revision");
  assert.equal(state.hierarchyObjects.size, 1);
  assert.equal(state.revision, 0);
});

const wideConfig = Object.freeze({
  ...config,
  maxHierarchyObjects: 16,
  maxHierarchyTombstones: 16,
});

function commitPrepared(state, prepared) {
  assert.equal(prepared.conflict, undefined);
  assert.equal(prepared.error, undefined);
  if (prepared.nextObjects) state.hierarchyObjects = prepared.nextObjects;
  if (prepared.nextTombstones) state.hierarchyTombstones = prepared.nextTombstones;
  if (Number.isSafeInteger(prepared.serverRevision)) state.revision = prepared.serverRevision;
  return prepared;
}

function operation(kind, overrides = {}) {
  const result = {
    requestId: `request-${kind}`,
    operationId: `operation-${kind}`,
    userId: "editor-a",
    kind,
    sceneId: "scene-ops",
    objectId: "tf:11111111111111111111111111111111",
    baseRevision: 0,
    ...overrides,
  };
  if (kind === "create_object") {
    Object.assign(result, {
      name: "Duplicate Name",
      parentObjectId: "global-root",
      siblingIndex: 1,
      ...transform(),
      ...overrides,
    });
  } else if (kind === "rename_object") {
    result.name = overrides.name ?? "Renamed";
  } else if (kind === "reparent_object") {
    Object.assign(result, {
      parentObjectId: overrides.parentObjectId ?? "global-root",
      siblingIndex: overrides.siblingIndex ?? 0,
      ...transform(),
      ...overrides,
    });
  } else if (kind === "reorder_sibling") {
    result.siblingIndex = overrides.siblingIndex ?? 0;
  }
  return result;
}

test("clean Hierarchy seeds reject nonprintable C1 and Unicode separator names", () => {
  for (const codePoint of [0x80, 0x85, 0x9f, 0x2028, 0x2029]) {
    const name = `Before${String.fromCodePoint(codePoint)}After`;
    const message = seed("scene-names", 0, [{ ...saved("global-root"), name }]);
    assert.match(validateHierarchySeed(message, config), /printable characters/, `U+${codePoint.toString(16)}`);
  }
});

test("create and rename Hierarchy operations reject nonprintable C1 and Unicode separator names", () => {
  for (const codePoint of [0x80, 0x85, 0x9f, 0x2028, 0x2029]) {
    const name = `Before${String.fromCodePoint(codePoint)}After`;
    for (const kind of ["create_object", "rename_object"]) {
      assert.match(validateHierarchyOperation(operation(kind, { name }), config), /printable characters/,
        `${kind} U+${codePoint.toString(16)}`);
    }
  }
  const printable = "  한글 🌈👩‍💻  ";
  assert.equal(validateHierarchySeed(seed("scene-names", 0, [{ ...saved("global-root"), name: printable }]), config), null);
  for (const kind of ["create_object", "rename_object"]) {
    assert.equal(validateHierarchyOperation(operation(kind, { name: printable }), config), null);
  }
});

test("create, reorder, and reparent preserve initial transform while canonicalizing sibling order", () => {
  const state = session();
  const baseline = seed("scene-ops", 0, [
    saved("global-root"),
    { ...saved("global-a", "global-root", 0), name: "Duplicate Name" },
    { ...saved("global-b", "global-root", 1), name: "Other" },
  ]);
  state.hierarchyObjects = prepareHierarchySeed(state, baseline, wideConfig).nextObjects;
  state.hierarchySceneIds.add("scene-ops");

  const createdMessage = operation("create_object", {
    localPosition: { x: 7, y: 8, z: 9 },
    localScale: { x: 2, y: 3, z: 4 },
  });
  assert.equal(validateHierarchyOperation(createdMessage, wideConfig), null);
  const created = commitPrepared(
    state,
    prepareHierarchyOperation(state, createdMessage, { userId: "editor-a" }, wideConfig, false),
  );
  const createdRecord = created.changedObjects.find((item) => item.objectId === createdMessage.objectId);
  assert.equal(createdRecord.name, "Duplicate Name", "duplicate GameObject names must remain allowed");
  assert.deepEqual(createdRecord.localPosition, { x: 7, y: 8, z: 9 });
  assert.deepEqual(createdRecord.localScale, { x: 2, y: 3, z: 4 });
  assert.equal(createdRecord.siblingIndex, 1);
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", "global-b"])).siblingIndex, 2);

  const reordered = commitPrepared(
    state,
    prepareHierarchyOperation(
      state,
      operation("reorder_sibling", { baseRevision: 1, siblingIndex: 0 }),
      { userId: "editor-a" },
      wideConfig,
      false,
    ),
  );
  assert.equal(reordered.serverRevision, 2);
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", createdMessage.objectId])).siblingIndex, 0);
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", "global-a"])).siblingIndex, 1);

  const movedToRoot = commitPrepared(
    state,
    prepareHierarchyOperation(
      state,
      operation("reparent_object", { baseRevision: 2, parentObjectId: "", siblingIndex: 0 }),
      { userId: "editor-a" },
      wideConfig,
      false,
    ),
  );
  assert.equal(movedToRoot.serverRevision, 3);
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", createdMessage.objectId])).parentObjectId, "");
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", createdMessage.objectId])).siblingIndex, 0);

  commitPrepared(
    state,
    prepareHierarchyOperation(
      state,
      operation("reparent_object", { baseRevision: 3, parentObjectId: "global-root", siblingIndex: 99 }),
      { userId: "editor-a" },
      wideConfig,
      false,
    ),
  );
  const childSiblings = Array.from(state.hierarchyObjects.values())
    .filter((item) => item.sceneId === "scene-ops" && item.parentObjectId === "global-root")
    .sort((a, b) => a.siblingIndex - b.siblingIndex);
  assert.deepEqual(childSiblings.map((item) => item.siblingIndex), [0, 1, 2]);
  assert.equal(childSiblings.at(-1).objectId, createdMessage.objectId, "out-of-range sibling index must clamp canonically");
});

test("GameObject active state is tracked only when reported and survives other edits and recovery (#1143)", () => {
  const state = session();
  const baseline = seed("scene-ops", 0, [
    { ...saved("global-root"), activeState: "active" },
    { ...saved("global-a", "global-root", 0), activeState: "inactive" },
    saved("legacy-untracked", "global-root", 1),
  ]);
  assert.equal(validateHierarchySeed(baseline, wideConfig), null);
  assert.match(validateHierarchySeed(seed("scene-ops", 0, [{ ...saved("x"), activeState: true }]), wideConfig),
    /activeState must be active or inactive/);
  state.hierarchyObjects = prepareHierarchySeed(state, baseline, wideConfig).nextObjects;
  state.hierarchySceneIds.add("scene-ops");
  const record = (objectId) => state.hierarchyObjects.get(JSON.stringify(["scene-ops", objectId]));
  assert.equal(record("global-a").activeState, "inactive");
  assert.equal(Object.hasOwn(record("legacy-untracked"), "activeState"), false,
    "an absent value means untracked, never active");

  const toggle = operation("set_active_state", { objectId: "global-a", activeState: "active" });
  assert.equal(validateHierarchyOperation(toggle, wideConfig), null);
  assert.match(validateHierarchyOperation(operation("set_active_state", { objectId: "global-a" }), wideConfig),
    /requires activeState/);
  assert.match(validateHierarchyOperation(operation("set_active_state", { objectId: "global-a", activeState: false }), wideConfig),
    /activeState must be active or inactive/);
  assert.match(validateHierarchyOperation(operation("rename_object", { objectId: "global-a", activeState: "inactive" }), wideConfig),
    /create_object or set_active_state only/);
  const applied = commitPrepared(state,
    prepareHierarchyOperation(state, toggle, { userId: "editor-a" }, wideConfig, false));
  assert.equal(applied.serverRevision, 1);
  assert.deepEqual(applied.changedObjects.map((item) => [item.objectId, item.activeState, item.hierarchyRevision]),
    [["global-a", "active", 1]]);

  const locked = prepareHierarchyOperation(state,
    operation("set_active_state", { objectId: "global-a", activeState: "inactive", baseRevision: 1 }),
    { userId: "editor-a" }, wideConfig, true);
  assert.equal(locked.conflict, "locked_by_other_user");
  assert.equal(record("global-a").activeState, "active", "a refused toggle leaves authority unchanged");

  commitPrepared(state, prepareHierarchyOperation(state,
    operation("rename_object", { objectId: "global-a", baseRevision: 1, name: "Renamed" }),
    { userId: "editor-a" }, wideConfig, false));
  assert.equal(record("global-a").activeState, "active", "other edits keep the active state");

  const createdMessage = operation("create_object", { baseRevision: 2, activeState: "inactive" });
  assert.equal(validateHierarchyOperation(createdMessage, wideConfig), null);
  const created = commitPrepared(state,
    prepareHierarchyOperation(state, createdMessage, { userId: "editor-a" }, wideConfig, false));
  assert.equal(created.changedObjects.find((item) => item.objectId === createdMessage.objectId).activeState, "inactive");

  const snapshot = hierarchySnapshotMessage(state);
  const restored = restoreHierarchyCheckpoint(snapshot, state.revision, wideConfig);
  assert.equal(restored.hierarchyObjects.get(JSON.stringify(["scene-ops", createdMessage.objectId])).activeState, "inactive");
  assert.equal(Object.hasOwn(restored.hierarchyObjects.get(JSON.stringify(["scene-ops", "legacy-untracked"])), "activeState"), false);
  const corrupt = structuredClone(snapshot);
  corrupt.objects.find((item) => item.objectId === "global-a").activeState = "hidden";
  assert.throws(() => restoreHierarchyCheckpoint(corrupt, state.revision, wideConfig), /invalid object record/);
});

test("GameObject Tag, Layer and Static flags are tracked only when reported and survive other edits and recovery (#1143)", () => {
  const state = session();
  const settings = (tag, layer, staticFlags) => ({ tag, layer, staticFlags });
  const baseline = seed("scene-ops", 0, [
    { ...saved("global-root"), ...settings("Untagged", 0, 0) },
    { ...saved("global-a", "global-root", 0), ...settings("MainCamera", 5, 4) },
    // Unity's JsonUtility always writes integers; without a tag they mean nothing.
    { ...saved("legacy-untracked", "global-root", 1), tag: "", layer: 0, staticFlags: 0 },
  ]);
  assert.equal(validateHierarchySeed(baseline, wideConfig), null);
  for (const invalid of [settings("Player", 32, 0), settings("Player", -1, 0), settings("Player", 0, -1),
    settings("Player", 0, 2 ** 31), settings(" Player", 0, 0), settings("Player\n", 0, 0), settings(7, 0, 0),
    settings("Player", 1.5, 0), { tag: "Player" }]) {
    assert.match(validateHierarchySeed(seed("scene-ops", 0, [{ ...saved("x"), ...invalid }]), wideConfig),
      /tag, layer and staticFlags/, JSON.stringify(invalid));
  }
  state.hierarchyObjects = prepareHierarchySeed(state, baseline, wideConfig).nextObjects;
  state.hierarchySceneIds.add("scene-ops");
  const record = (objectId) => state.hierarchyObjects.get(JSON.stringify(["scene-ops", objectId]));
  const settingsOf = (objectId) => ({ tag: record(objectId).tag, layer: record(objectId).layer, staticFlags: record(objectId).staticFlags });
  assert.deepEqual(settingsOf("global-a"), settings("MainCamera", 5, 4));
  for (const field of ["tag", "layer", "staticFlags"])
    assert.equal(Object.hasOwn(record("legacy-untracked"), field), false, "an absent tag means untracked, never default");

  const change = operation("set_object_settings", { objectId: "global-a", ...settings("Player", 8, 1) });
  assert.equal(validateHierarchyOperation(change, wideConfig), null);
  assert.match(validateHierarchyOperation(operation("set_object_settings", { objectId: "global-a" }), wideConfig),
    /requires tag, layer and staticFlags/);
  assert.match(validateHierarchyOperation(operation("set_object_settings", { objectId: "global-a", ...settings("Player", 40, 0) }), wideConfig),
    /tag, layer and staticFlags must be/);
  assert.match(validateHierarchyOperation(operation("rename_object", { objectId: "global-a", ...settings("Player", 0, 0) }), wideConfig),
    /create_object or set_object_settings only/);
  assert.equal(validateHierarchyOperation(operation("rename_object", { objectId: "global-a", name: "Same", tag: "", layer: 0, staticFlags: 0 }), wideConfig),
    null, "untracked integer defaults on other operations are ignored");
  const applied = commitPrepared(state,
    prepareHierarchyOperation(state, change, { userId: "editor-a" }, wideConfig, false));
  assert.equal(applied.serverRevision, 1);
  assert.deepEqual(applied.changedObjects.map((item) => [item.objectId, item.tag, item.layer, item.staticFlags, item.hierarchyRevision]),
    [["global-a", "Player", 8, 1, 1]]);
  assert.notEqual(hierarchyOperationFingerprint(change),
    hierarchyOperationFingerprint({ ...change, layer: 9 }), "a replay with other settings is not the same operation");

  const locked = prepareHierarchyOperation(state,
    operation("set_object_settings", { objectId: "global-a", baseRevision: 1, ...settings("Untagged", 0, 0) }),
    { userId: "editor-a" }, wideConfig, true);
  assert.equal(locked.conflict, "locked_by_other_user");
  assert.deepEqual(settingsOf("global-a"), settings("Player", 8, 1), "a refused change leaves authority unchanged");

  commitPrepared(state, prepareHierarchyOperation(state,
    operation("rename_object", { objectId: "global-a", baseRevision: 1, name: "Renamed" }),
    { userId: "editor-a" }, wideConfig, false));
  assert.deepEqual(settingsOf("global-a"), settings("Player", 8, 1), "other edits keep the settings");

  const createdMessage = operation("create_object", { baseRevision: 2, ...settings("EditorOnly", 3, 127) });
  assert.equal(validateHierarchyOperation(createdMessage, wideConfig), null);
  const created = commitPrepared(state,
    prepareHierarchyOperation(state, createdMessage, { userId: "editor-a" }, wideConfig, false));
  assert.equal(created.changedObjects.find((item) => item.objectId === createdMessage.objectId).layer, 3);

  const snapshot = hierarchySnapshotMessage(state);
  const restored = restoreHierarchyCheckpoint(snapshot, state.revision, wideConfig);
  const restoredCreated = restored.hierarchyObjects.get(JSON.stringify(["scene-ops", createdMessage.objectId]));
  assert.deepEqual([restoredCreated.tag, restoredCreated.layer, restoredCreated.staticFlags], ["EditorOnly", 3, 127]);
  assert.equal(Object.hasOwn(restored.hierarchyObjects.get(JSON.stringify(["scene-ops", "legacy-untracked"])), "tag"), false);
  assert.equal(restored.hierarchyObjects.get(JSON.stringify(["scene-ops", "global-a"])).objectSettingsChanged, true,
    "an in-Session change stays marked through recovery, so an older Editor is still refused afterwards");
  assert.equal(restoredCreated.objectSettingsChanged, true,
    "a new object published with values other than the defaults is marked, because an older Editor creates it with the defaults");
  for (const damage of [{ layer: 32 }, { tag: undefined }, { staticFlags: "1" }, { objectSettingsChanged: false }]) {
    const corrupt = structuredClone(snapshot);
    Object.assign(corrupt.objects.find((item) => item.objectId === "global-a"), damage);
    assert.throws(() => restoreHierarchyCheckpoint(corrupt, state.revision, wideConfig), /invalid object record/, JSON.stringify(damage));
  }
  const plainMessage = operation("create_object", { baseRevision: 3, objectId: `tf:${"2".padStart(32, "0")}`,
    ...settings("Untagged", 0, 0) });
  commitPrepared(state, prepareHierarchyOperation(state, plainMessage, { userId: "editor-a" }, wideConfig, false));
  assert.equal(Object.hasOwn(state.hierarchyObjects.get(JSON.stringify(["scene-ops", plainMessage.objectId])), "objectSettingsChanged"),
    false, "a new object on the defaults needs no mark");
});

test("delete removes a full logical subtree, tombstones every ID, and prevents resurrection", () => {
  const state = session();
  state.hierarchyObjects = prepareHierarchySeed(
    state,
    seed("scene-ops", 0, [saved("global-root")]),
    wideConfig,
  ).nextObjects;
  state.hierarchySceneIds.add("scene-ops");

  const parentId = "tf:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
  const childId = "tf:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
  commitPrepared(state, prepareHierarchyOperation(
    state,
    operation("create_object", { objectId: parentId, siblingIndex: 0 }),
    { userId: "editor-a" }, wideConfig, false,
  ));
  commitPrepared(state, prepareHierarchyOperation(
    state,
    operation("create_object", {
      operationId: "operation-create-child",
      requestId: "request-create-child",
      objectId: childId,
      baseRevision: 1,
      parentObjectId: parentId,
      siblingIndex: 0,
    }),
    { userId: "editor-a" }, wideConfig, false,
  ));

  const deleted = commitPrepared(state, prepareHierarchyOperation(
    state,
    operation("delete_object", { objectId: parentId, baseRevision: 2 }),
    { userId: "editor-a" }, wideConfig, false,
  ));
  assert.equal(deleted.serverRevision, 3);
  assert.deepEqual(new Set(deleted.deletedObjectIds), new Set([parentId, childId]));
  assert.equal(state.hierarchyObjects.has(JSON.stringify(["scene-ops", parentId])), false);
  assert.equal(state.hierarchyObjects.has(JSON.stringify(["scene-ops", childId])), false);
  assert.equal(state.hierarchyTombstones.has(JSON.stringify(["scene-ops", parentId])), true);
  assert.equal(state.hierarchyTombstones.has(JSON.stringify(["scene-ops", childId])), true);

  const renameAfterDelete = prepareHierarchyOperation(
    state,
    operation("rename_object", { objectId: parentId, baseRevision: 3 }),
    { userId: "editor-a" }, wideConfig, false,
  );
  assert.equal(renameAfterDelete.conflict, "object_deleted");

  const recreate = prepareHierarchyOperation(
    state,
    operation("create_object", { objectId: parentId, baseRevision: 3 }),
    { userId: "editor-a" }, wideConfig, false,
  );
  assert.equal(recreate.conflict, "object_id_tombstoned");
});

test("changed Component values survive a restart, and a damaged checkpoint is refused (#1143)", () => {
  const state = session();
  commitPrepared(state, prepareHierarchySeed(state, seed("scene-ops", 0, [saved("player")]), wideConfig));
  state.hierarchySceneIds.add("scene-ops");
  const componentEdits = [{ type: "Game.Player, Assembly-CSharp", index: 0, count: 1, values: [
    { path: "speed", kind: "number", value: "2.5" }, { path: "title", kind: "text", value: "대장" }] }];
  commitPrepared(state, prepareHierarchyOperation(state, operation("set_component_edits", {
    objectId: "player", baseRevision: state.revision, hasComponentEdits: true, componentEdits }), { userId: "editor-a" }, wideConfig, false));
  const checkpoint = JSON.parse(JSON.stringify(durableHierarchySnapshot(state)));
  const restored = { ...restoreHierarchyCheckpoint(checkpoint, state.revision, wideConfig), revision: state.revision };
  assert.deepEqual([...restored.hierarchyObjects.values()][0].componentEdits, componentEdits);
  assert.deepEqual(JSON.parse(JSON.stringify(durableHierarchySnapshot(restored))), checkpoint);
  const damaged = structuredClone(checkpoint);
  damaged.objects[0].componentEdits[0].values[0].kind = "code";
  assert.throws(() => restoreHierarchyCheckpoint(damaged, state.revision, wideConfig), /invalid object record/);
});

const LIGHT_VALUES = Object.freeze({ type: "spot", color: { r: 1, g: 1, b: 1 }, intensity: 1, range: 12,
  spotAngle: 45, shadows: "hard", mode: "realtime" });
const CAMERA_VALUES = Object.freeze({ projection: "perspective", fieldOfView: 60, orthographicSize: 5, nearClipPlane: 0.3,
  farClipPlane: 1000, clearFlags: "solidColor", backgroundColor: { r: 0.2, g: 0.3, b: 0.5, a: 1 }, depth: 0, audioListener: true });

test("a removed Light or Camera takes its own values off the row (#1143)", () => {
  const state = session();
  commitPrepared(state, prepareHierarchySeed(state, seed("scene-ops", 0, [
    { ...saved("lamp"), hasLight: true, light: LIGHT_VALUES, hasCamera: true, camera: CAMERA_VALUES }]), wideConfig));
  state.hierarchySceneIds.add("scene-ops");
  const send = (kind, fields) => prepareHierarchyOperation(state, operation(kind, {
    objectId: "lamp", baseRevision: state.revision, operationId: `${kind}-${state.revision}`, ...fields }), { userId: "editor-a" }, wideConfig, false);
  const row = () => [...state.hierarchyObjects.values()][0];
  commitPrepared(state, send("set_light", { hasLight: true, light: { ...LIGHT_VALUES, intensity: 2 } }));
  assert.equal(row().light.intensity, 2);
  const removal = [{ type: "UnityEngine.Light, UnityEngine.CoreModule", index: 0, count: 0, whole: true, values: [] }];
  commitPrepared(state, send("set_component_edits", { hasComponentEdits: true, componentEdits: removal }));
  assert.deepEqual([row().light, row().hasLight, row().lightChanged], [undefined, undefined, undefined]);
  assert.deepEqual(row().camera, CAMERA_VALUES);
  assert.deepEqual(row().componentEdits, removal);
  // Someone who had not seen that yet cannot bring half of it back.
  assert.equal(send("set_light", { hasLight: true, light: LIGHT_VALUES }).conflict, "hierarchy_light_not_shared");
  const checkpoint = JSON.parse(JSON.stringify(durableHierarchySnapshot(state)));
  assert.deepEqual(JSON.parse(JSON.stringify(durableHierarchySnapshot({
    ...restoreHierarchyCheckpoint(checkpoint, state.revision, wideConfig), revision: state.revision }))), checkpoint);
});

test("a restart preserves saved deletion records even when the next subtree would overflow (#1143)", () => {
  const limits = { ...wideConfig, maxHierarchyTombstones: 3 };
  const live = session();
  const rows = [
    saved("z-old"), saved("parent", "", 1), saved("child", "parent"),
    saved("next", "", 2), saved("leaf", "next"),
  ];
  commitPrepared(live, prepareHierarchySeed(live, seed("scene-ops", 0, rows), limits));
  live.hierarchySceneIds.add("scene-ops");
  function remove(state, objectId) {
    const message = operation("delete_object", { objectId, baseRevision: state.revision, operationId: objectId });
    const prepared = prepareHierarchyOperation(state, message, { userId: "editor-a" }, limits, false, 1000 + state.revision);
    return prepared;
  }
  commitPrepared(live, remove(live, "z-old"));
  assert.deepEqual(commitPrepared(live, remove(live, "parent")).deletedObjectIds, ["parent", "child"], "publish the parent first");
  const checkpoint = durableHierarchySnapshot(live);
  const restored = { ...restoreHierarchyCheckpoint(checkpoint, live.revision, limits), revision: live.revision };
  assert.deepEqual(durableHierarchySnapshot(restored), checkpoint);

  // The next saved subtree would require two more records. Neither the
  // live nor recovered Coordinator may acknowledge a partial deletion.
  for (const state of [live, restored]) {
    const refused = remove(state, "next");
    assert.equal(refused.conflict, "hierarchy_tombstone_limit");
    assert.match(refused.reason, /5 saved deletion records.*3-record limit/u);
    assert.equal(refused.authoritativeObject.objectId, "next");
    assert.deepEqual(durableHierarchySnapshot(state), checkpoint);
    assert.equal(state.hierarchyTombstones.size, 3);
    assert.equal(state.hierarchyTombstones.has(JSON.stringify(["scene-ops", "z-old"])), true);
    const rename = operation("rename_object", { objectId: "next", name: "Still shared", baseRevision: state.revision });
    commitPrepared(state, prepareHierarchyOperation(state, rename, { userId: "editor-a" }, limits, false, 2000));
  }
  assert.deepEqual(hierarchySnapshotMessage(live, "", 0), hierarchySnapshotMessage(restored, "", 0));
});

test("missing parents, cycles, and concurrent same-revision edits fail closed without mutating authoritative state", () => {
  const state = session();
  state.hierarchyObjects = prepareHierarchySeed(
    state,
    seed("scene-ops", 0, [saved("global-root"), saved("global-child", "global-root")]),
    wideConfig,
  ).nextObjects;
  state.hierarchySceneIds.add("scene-ops");

  const missingParent = prepareHierarchyOperation(
    state,
    operation("reparent_object", {
      objectId: "global-child",
      parentObjectId: "missing-parent",
      baseRevision: 0,
    }),
    { userId: "editor-a" }, wideConfig, false,
  );
  assert.equal(missingParent.conflict, "missing_parent");
  assert.equal(state.revision, 0);

  const cycle = prepareHierarchyOperation(
    state,
    operation("reparent_object", {
      objectId: "global-root",
      parentObjectId: "global-child",
      baseRevision: 0,
    }),
    { userId: "editor-a" }, wideConfig, false,
  );
  assert.equal(cycle.conflict, "parent_cycle");
  assert.equal(state.revision, 0);

  const firstRename = operation("rename_object", {
    objectId: "global-child",
    name: "First Writer",
    operationId: "first-writer",
    requestId: "first-writer",
    baseRevision: 0,
  });
  const secondRename = operation("rename_object", {
    objectId: "global-child",
    name: "Second Writer",
    operationId: "second-writer",
    requestId: "second-writer",
    baseRevision: 0,
  });
  commitPrepared(state, prepareHierarchyOperation(state, firstRename, { userId: "editor-a" }, wideConfig, false));
  const staleSecond = prepareHierarchyOperation(state, secondRename, { userId: "editor-b" }, wideConfig, false);
  assert.equal(staleSecond.conflict, "stale_revision");
  assert.equal(state.revision, 1);
  assert.equal(state.hierarchyObjects.get(JSON.stringify(["scene-ops", "global-child"])).name, "First Writer");
});

test("snapshot admission counts the envelope and UTF-8 bytes at the exact boundary (#658)", () => {
  const record = {
    sceneId: "scene-가나다", objectId: "GlobalObjectId_V1-2-가-1-0", name: "한글 이름 🎈",
    parentObjectId: "", siblingIndex: 0,
    localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 }, createdRevision: 0, hierarchyRevision: 3,
  };
  const session = {
    revision: 3,
    hierarchySceneIds: new Set(["scene-가나다"]),
    hierarchyObjects: new Map([[JSON.stringify(["scene-가나다", record.objectId]), record]]),
    hierarchyTombstones: new Map(),
  };
  const snapshot = hierarchySnapshotMessage(session, "r", 1);
  const encoded = Buffer.byteLength(JSON.stringify(snapshot));
  const bytes = snapshotAdmissionByteLength(snapshot);
  assert.ok(encoded > JSON.stringify(snapshot).length, "Korean names and the emoji are multi-byte");
  // The admission envelope also reserves the widest revision and timestamp.
  assert.ok(bytes >= encoded + SNAPSHOT_REQUEST_ID_HEADROOM_BYTES);
  // The exact budget is receivable; one byte less is not.
  assert.equal(exceedsSnapshotAdmission(snapshot, bytes), false);
  assert.equal(exceedsSnapshotAdmission(snapshot, bytes - 1), true);
  // The requestId headroom covers the largest escaping correlation ID, so an
  // admitted snapshot cannot grow past its budget in the wire envelope.
  const longest = hierarchySnapshotMessage(session, "\u0001".repeat(128), 1);
  assert.ok(Buffer.byteLength(JSON.stringify(longest)) <= bytes);
  assert.equal(exceedsSnapshotAdmission(longest, bytes), false);
});

test("a teammate's paste elsewhere does not make a structural edit stale (#1143)", () => {
  const pasted = `tf:${"b".repeat(32)}`;
  // Sent at revision 1, answered after the teammate's edit became revision 2.
  const at = (kind, fields, teammates, objectId = "child") => {
    const state = createSessionState();
    commitPrepared(state, prepareHierarchySeed(state, seed("scene-ops", 0, [saved("parent"), saved("child", "parent"),
      saved("inner", "child"), saved("other", "", 1), saved("target", "other")]), wideConfig));
    state.hierarchySceneIds.add("scene-ops");
    state.revision = 1;
    for (const [teammatesKind, changed] of teammates) {
      const message = operation(teammatesKind, { sceneId: "scene-ops", baseRevision: state.revision, ...changed });
      const prepared = commitPrepared(state, prepareHierarchyOperation(state, message, { userId: "editor-b" }, wideConfig, false));
      noteHierarchyStructureChange(state, teammatesKind, "scene-ops", prepared);
    }
    return prepareHierarchyOperation(state, operation(kind, { sceneId: "scene-ops", objectId, baseRevision: 1, ...fields }),
      { userId: "editor-a" }, wideConfig, false).conflict ?? "applied";
  };
  const under = parentObjectId => ["create_object", { objectId: pasted, name: "Pasted", parentObjectId, siblingIndex: 0, ...transform() }];
  const deleted = objectId => ["delete_object", { objectId }];
  const create = ["create_object", { name: "New", parentObjectId: "parent", siblingIndex: 1, ...transform() }, `tf:${"a".repeat(32)}`];
  const move = ["reparent_object", { parentObjectId: "target", siblingIndex: 0, ...transform() }];
  const expect = (expected, [kind, fields, objectId], ...teammates) =>
    assert.equal(at(kind, fields, teammates, objectId), expected, `${kind} after ${JSON.stringify(teammates.map(([, changed]) => changed))}`);

  for (const edit of [create, move, ["reorder_sibling", { siblingIndex: 0 }], ["delete_object", {}]]) {
    expect("applied", edit);
    expect("applied", edit, under("other"));
    expect("applied", edit, under(""), deleted(pasted));
  }
  // The list it is placed in, leaves or deletes changed.
  expect("stale_revision", create, under("parent"));
  expect("stale_revision", move, under("target"));
  expect("stale_revision", move, under("parent"));
  expect("stale_revision", ["reorder_sibling", { siblingIndex: 0 }], under("parent"));
  expect("stale_revision", ["delete_object", {}], under("child"));
  expect("stale_revision", ["delete_object", {}], under("inner"));
  expect("stale_revision", ["delete_object", {}, "parent"], under("inner"));
  expect("stale_revision", ["delete_object", {}], ["rename_object", { objectId: "inner", name: "Renamed" }]);
  expect("stale_revision", ["delete_object", {}, "parent"], ["rename_object", { objectId: "inner", name: "Renamed" }]);
  expect("applied", ["delete_object", {}], ["rename_object", { objectId: "target", name: "Renamed" }]);
  // What it names was deleted or moved: the sender hears of that first.
  expect("stale_revision", create, deleted("parent"));
  expect("stale_revision", move, deleted("target"));
  expect("stale_revision", move, deleted("child"));
  expect("stale_revision", ["reparent_object", { parentObjectId: "target", siblingIndex: 0, ...transform() }, "parent"],
    ["reparent_object", { objectId: "other", parentObjectId: "child", siblingIndex: 0, ...transform() }]);
});

test("only a change to what an edit depends on makes it stale (#1143)", () => {
  const at = (kind, overrides, change = () => {}) => {
    const state = { ...session(), transforms: new Map(), hierarchyStructureRevision: 0 };
    commitPrepared(state, prepareHierarchySeed(state, seed("scene-ops", 0, [saved("parent"), saved("child", "parent")]), wideConfig));
    state.hierarchySceneIds.add("scene-ops");
    state.revision = 5;
    change(state, state.hierarchyObjects.get(JSON.stringify(["scene-ops", "child"])));
    return prepareHierarchyOperation(state, operation(kind, { sceneId: "scene-ops", objectId: "child", baseRevision: 3, ...overrides }),
      { userId: "editor-a" }, wideConfig, false).conflict ?? "applied";
  };
  const created = { objectId: `tf:${"a".repeat(32)}`, name: "New", parentObjectId: "", siblingIndex: 0, ...transform() };
  const toRoot = { parentObjectId: "", siblingIndex: 0, ...transform() };
  const structural = [["create_object", created], ["reparent_object", toRoot], ["reorder_sibling", { siblingIndex: 0 }], ["delete_object", {}]];
  for (const [kind, fields] of [["rename_object", { name: "Name" }], ["set_active_state", { activeState: "inactive" }], ...structural])
    assert.equal(at(kind, fields), "applied", kind);
  for (const [kind, fields] of [["rename_object", { name: "Name" }], ...structural.slice(1)])
    assert.equal(at(kind, fields, (_, child) => { child.hierarchyRevision = 4; }), "stale_revision", kind);
  for (const [kind, fields] of structural) {
    assert.equal(at(kind, fields, state => { state.hierarchyStructureRevision = 4; }), "stale_revision", kind);
    assert.equal(at(kind, fields, state => { delete state.hierarchyStructureRevision; }), "stale_revision", `${kind} without a known order`);
  }
  assert.equal(at("rename_object", { name: "Name" }, state => { state.hierarchyStructureRevision = 4; }), "applied");
  assert.equal(at("rename_object", { name: "Name", baseRevision: 6 }), "stale_revision", "a revision this Session never reached");
  // Adding a Component says anew what all of its type have, so a teammate's value in one has to be known.
  const component = (type, more) => ({ componentEdits: [{ type, index: 0, count: 1, values: [], ...more }] });
  const known = (_, child) => { child.hierarchyRevision = 4; child.componentEdits = component("A.Door, A").componentEdits; };
  for (const [type, more, expected] of [["A.Door, A", { whole: true }, "stale_revision"], ["A.Door, A", {}, "applied"], ["A.Lamp, A", { whole: true }, "applied"]])
    assert.equal(at("set_component_edits", component(type, more), known), expected, `${type} ${JSON.stringify(more)}`);
  assert.equal(at("set_component_edits", component("A.Door, A", { whole: true }), (_, child) => { known(_, child); child.hierarchyRevision = 2; }), "applied");
  // Its message carries the pose the sender saw.
  const movedSince = state => { state.transforms.set(JSON.stringify(["scene-ops", "child"]), { serverRevision: 4 }); };
  assert.equal(at("reparent_object", toRoot, movedSince), "stale_revision");
  assert.equal(at("rename_object", { name: "Name" }, movedSince), "applied");
  assert.equal(at("create_object", { ...created, primitiveTemplate: "cube-v1" }), "applied");
  assert.equal(at("delete_object", {}, (_, child) => { child.primitiveTemplate = "cube-v1"; }), "applied");
});

test("a Scene the Session does not know can be seeded while teammates work in another (#1143)", () => {
  const state = session();
  state.revision = 7;
  assert.equal(prepareHierarchySeed(state, seed("scene-new", 4, [saved("root")]), wideConfig).error, undefined);
  assert.equal(prepareHierarchySeed(state, seed("scene-new", 8, [saved("root")]), wideConfig).error, "hierarchy_seed_revision_conflict");
  state.hierarchySceneIds.add("scene-new");
  assert.equal(prepareHierarchySeed(state, seed("scene-new", 4, [saved("root")]), wideConfig).error, "hierarchy_seed_revision_conflict");
});
