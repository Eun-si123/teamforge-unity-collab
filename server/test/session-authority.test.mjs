import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import {
  AUTHORITY_EFFECTS,
  captureRealtimeCheckpoint,
  createSessionAuthority,
  makeSessionKey,
  restoreRealtimeCheckpoint,
} from "../src/session-authority.mjs";

const config = Object.freeze({ ...DEFAULTS });

function connection(overrides = {}) {
  const value = {
    connectionId: "connection-a",
    supportsPresence: true,
    supportsTransformSync: true,
    supportsHierarchySync: true,
    userId: "editor-a",
    userName: "Editor A",
    userColor: "#336699",
    projectId: "project-a",
    sessionId: "session-a",
    sessionKey: makeSessionKey("project-a", "session-a"),
    ...overrides,
  };
  value.sessionKey = makeSessionKey(value.projectId, value.sessionId);
  return value;
}

function register(authority, value, nowUnixMs = 1_000) {
  return authority.dispatch({
    type: "register_presence",
    connection: value,
    requestId: `hello-${value.connectionId}`,
    nowUnixMs,
  });
}

function transformState() {
  return {
    localPosition: { x: 1, y: 2, z: 3 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
  };
}

function effectMessages(result) {
  return result.effects.map((effect) => effect.message?.type ?? effect.type);
}

test("a Transform that crosses a revision digit still fits a late joiner's snapshot (#672)", () => {
  const editor = connection();
  const nowUnixMs = 1_800_000_000_000;
  const target = { userId: editor.userId, sceneId: "scene", objectId: "object" };
  const largeId = "가".repeat(128);
  const makeAuthority = (maxSnapshotBytes) => {
    const authority = createSessionAuthority({ ...config, maxSnapshotBytes });
    register(authority, editor, nowUnixMs);
    assert.equal(authority.dispatch({ type: "lock_request", connection: editor,
      message: { ...target, requestId: "lock" }, nowUnixMs }).effects[0].message.type, "lock_granted");
    const update = (revision, requestId, operationId) => authority.dispatch({
      type: "transform_update", connection: editor, nowUnixMs,
      message: { ...target, ...transformState(), requestId, operationId, baseRevision: revision },
    }).effects.at(-1).message;
    for (let revision = 0; revision < 9; revision++) {
      assert.equal(update(revision, `request-${revision}`, `operation-${revision}`).serverRevision, revision + 1);
    }
    return { authority, update };
  };
  const lateSnapshot = (authority) => authority.dispatch({
    type: "register_presence", nowUnixMs, requestId: largeId,
    connection: connection({ connectionId: "late", userId: "late" }),
  }).effects.find((effect) => effect.message?.type === "transform_snapshot");

  const normal = makeAuthority(config.maxSnapshotBytes);
  assert.equal(normal.update(9, largeId, largeId).serverRevision, 10);
  const snapshot = lateSnapshot(normal.authority).message;
  const wireBytes = Buffer.byteLength(JSON.stringify(snapshot));
  const limited = makeAuthority(wireBytes - 1);
  const rejected = limited.update(9, largeId, largeId);
  const late = lateSnapshot(limited.authority);
  const lateBytes = Buffer.byteLength(JSON.stringify(late.message));
  assert.equal(rejected.code, "snapshot_size_limit", `${rejected.type}, ${lateBytes}/${late.maximumBytes} bytes`);
  assert.equal(late.message.serverRevision, 9);
  assert.equal(late.message.transforms[0].operationId, "operation-8");
  assert.ok(lateBytes <= late.maximumBytes);

  const exactLimit = Buffer.byteLength(JSON.stringify({ ...snapshot,
    requestId: "\ud800".repeat(128), serverRevision: Number.MAX_SAFE_INTEGER,
    serverTimestampUnixMs: Number.MAX_SAFE_INTEGER,
  }));
  const exact = makeAuthority(exactLimit);
  assert.equal(exact.update(9, largeId, largeId).serverRevision, 10);
  const oneByteShort = makeAuthority(exactLimit - 1);
  assert.equal(oneByteShort.update(9, largeId, largeId).code, "snapshot_size_limit");

  const checkpoint = captureRealtimeCheckpoint(normal.authority.sessions.get(editor.sessionKey));
  const restored = restoreRealtimeCheckpoint(checkpoint, { ...config, maxSnapshotBytes: wireBytes - 1 });
  assert.equal(restored.revision, 10);
  assert.deepEqual([...restored.transforms.values()], checkpoint.transforms);
});

test("reparenting cannot grow retained Transform state past the snapshot limit (#672)", () => {
  const editor = connection();
  const nowUnixMs = 1_800_000_000_000;
  const parentObjectId = "tf:11111111111111111111111111111111";
  const objectId = "tf:22222222222222222222222222222222";
  const identity = { userId: editor.userId, sceneId: "scene" };
  const setup = (maxSnapshotBytes) => {
    const authority = createSessionAuthority({ ...config, maxSnapshotBytes });
    register(authority, editor, nowUnixMs);
    const send = (type, message) => authority.dispatch({ type, connection: editor,
      message: { ...identity, ...message }, nowUnixMs }).effects.at(-1).message;
    assert.equal(send("hierarchy_seed", { requestId: "seed", baseRevision: 0, objects: [] }).type, "hierarchy_snapshot");
    for (const [revision, id] of [parentObjectId, objectId].entries()) {
      assert.equal(send("hierarchy_operation", { requestId: `create-${revision}`, operationId: `create-${revision}`,
        kind: "create_object", objectId: id, baseRevision: revision, name: `Object ${revision}`,
        parentObjectId: "", siblingIndex: revision, ...transformState() }).type, "hierarchy_applied");
    }
    assert.equal(send("lock_request", { requestId: "lock", objectId }).type, "lock_state_changed");
    assert.equal(send("transform_update", { requestId: "move", operationId: "move", objectId,
      baseRevision: 2, ...transformState() }).type, "transform_applied");
    return { authority, reparent: () => send("hierarchy_operation", {
      requestId: "reparent", operationId: "가".repeat(128), kind: "reparent_object", objectId,
      parentObjectId, baseRevision: 3, siblingIndex: 0, ...transformState(),
      localPosition: { x: 123.456789012345, y: 123.456789012345, z: 123.456789012345 },
      localScale: { x: 1.23456789012345, y: 1.23456789012345, z: 1.23456789012345 },
    }) };
  };
  const snapshots = (authority) => authority.dispatch({
    type: "register_presence", nowUnixMs, requestId: "가".repeat(128),
    connection: connection({ connectionId: "late", userId: "late" }),
  }).effects.filter((effect) => effect.type === AUTHORITY_EFFECTS.SEND_BOUNDED).map((effect) => effect.message);

  const normal = setup(config.maxSnapshotBytes);
  assert.equal(normal.reparent().type, "hierarchy_applied");
  const [, afterReparent] = snapshots(normal.authority);
  const limit = Buffer.byteLength(JSON.stringify(afterReparent)) - 1;
  const limited = setup(limit);
  const rejected = limited.reparent();
  assert.equal(rejected.reason, "snapshot_size_limit", rejected.type);
  const [hierarchy, transform] = snapshots(limited.authority);
  assert.equal(hierarchy.serverRevision, 3);
  assert.equal(hierarchy.objects.find((row) => row.objectId === objectId).parentObjectId, "");
  assert.equal(transform.transforms[0].operationId, "move");
  assert.ok(Buffer.byteLength(JSON.stringify(transform)) <= limit);
});

test("Session Authority registers Presence and returns ordered transport effects without sockets", () => {
  const authority = createSessionAuthority(config);
  const editor = connection();
  const result = register(authority, editor);

  assert.equal(result.sessionKey, editor.sessionKey);
  assert.deepEqual(effectMessages(result), [
    "user_joined",
    "presence_snapshot",
    "hierarchy_snapshot",
    "transform_snapshot",
  ]);
  assert.equal(authority.sessions.get(editor.sessionKey).members.get(editor.userId).connectionId, editor.connectionId);
  assert.equal(result.effects.some((effect) => "socket" in effect), false);
});

test("Session Authority freezes lease expiry ordering and grants the next requester", () => {
  const authority = createSessionAuthority(config);
  const editorA = connection();
  const editorB = connection({
    connectionId: "connection-b",
    userId: "editor-b",
    userName: "Editor B",
    userColor: "#993366",
  });
  register(authority, editorA);
  register(authority, editorB);

  const lock = {
    requestId: "lock-a",
    userId: editorA.userId,
    sceneId: "scene-a",
    objectId: "object-a",
  };
  const granted = authority.dispatch({
    type: "lock_request",
    connection: editorA,
    message: lock,
    nowUnixMs: 2_000,
  });
  assert.deepEqual(effectMessages(granted), ["lock_granted", "lock_state_changed"]);
  assert.equal(granted.effects[0].message.lockState.expiresAtUnixMs, 2_000 + config.lockLeaseMilliseconds);

  const handoff = authority.dispatch({
    type: "lock_request",
    connection: editorB,
    message: { ...lock, requestId: "lock-b", userId: editorB.userId },
    nowUnixMs: 2_000 + config.lockLeaseMilliseconds,
  });
  assert.deepEqual(effectMessages(handoff), ["lock_released", "lock_granted", "lock_state_changed"]);
  assert.equal(handoff.effects[0].message.reason, "lease_expired");
});

test("a drag expires adjacent leases in order without skipping a renewed selection", () => {
  const authority = createSessionAuthority(config);
  const a = connection();
  const b = connection({ connectionId: "connection-b", userId: "editor-b" });
  register(authority, a);
  register(authority, b);
  const sceneId = "scene";
  function lock(editor, objectId, nowUnixMs = 2_000) {
    const result = authority.dispatch({
      type: "lock_request", connection: editor, nowUnixMs,
      message: { requestId: `lock-${objectId}-${nowUnixMs}`, userId: editor.userId, sceneId, objectId },
    });
    assert.equal(result.effects[0].message.type, "lock_granted");
  }
  lock(a, "first");
  lock(b, "second");
  lock(a, "moving");
  lock(b, "third");
  lock(a, "fourth");
  lock(a, "moving", 2_001);

  const due = 2_000 + config.lockLeaseMilliseconds;
  const tick = nowUnixMs => authority.dispatch({ type: "expire_locks", nowUnixMs }).effects;
  assert.deepEqual(tick(due - 1), []);
  const move = authority.dispatch({
    type: "transform_update", connection: a, nowUnixMs: due,
    message: { requestId: "move", userId: a.userId, sceneId, objectId: "moving",
      operationId: "drag", baseRevision: 0, ...transformState() },
  });
  assert.deepEqual(effectMessages(move),
    ["lock_released", "lock_released", "lock_released", "lock_released", "transform_applied"]);
  assert.deepEqual(move.effects.slice(0, 4).map(({ message }) => message.objectId),
    ["first", "second", "third", "fourth"]);
  assert.deepEqual(tick(due), []);
  assert.deepEqual(tick(due + 1).map(({ message }) => message.objectId), ["moving"]);
});

test("Session Authority revokes exactly the named connections' locks with one broadcast each (#652)", () => {
  const authority = createSessionAuthority(config);
  const editorA = connection();
  const editorB = connection({
    connectionId: "connection-b",
    userId: "editor-b",
    userName: "Editor B",
    userColor: "#993366",
  });
  const editorC = connection({
    connectionId: "connection-c",
    userId: "editor-c",
    userName: "Editor C",
    userColor: "#669933",
  });
  for (const editor of [editorA, editorB, editorC]) register(authority, editor);
  const lock = (editor, objectId) => authority.dispatch({
    type: "lock_request",
    connection: editor,
    message: { requestId: `lock-${objectId}`, userId: editor.userId, sceneId: "scene-a", objectId },
    nowUnixMs: 2_000,
  });
  lock(editorA, "object-a");
  lock(editorA, "object-b");
  lock(editorB, "object-c");

  const revoked = authority.dispatch({
    type: "revoke_locks",
    connectionIds: [editorA.connectionId],
    reason: "project_baseline_changed",
    nowUnixMs: 3_000,
  });
  assert.deepEqual(effectMessages(revoked), ["lock_released", "lock_released"]);
  assert.deepEqual(
    revoked.effects.map((effect) => effect.message.objectId).sort(),
    ["object-a", "object-b"],
  );
  for (const effect of revoked.effects) {
    assert.equal(effect.message.reason, "project_baseline_changed");
    assert.equal(effect.message.previousOwnerConnectionId, editorA.connectionId);
  }
  const session = authority.sessions.get(editorA.sessionKey);
  assert.deepEqual(Array.from(session.locks.values()).map((lockState) => lockState.objectId), ["object-c"]);
  // A connection that is not named keeps its authority; an empty or malformed
  // list is a no-op rather than a session-wide release.
  for (const connectionIds of [[], null, [null, 7], undefined]) {
    const untouched = authority.dispatch({
      type: "revoke_locks", connectionIds, reason: "project_baseline_changed", nowUnixMs: 3_500,
    });
    assert.deepEqual(untouched.effects, []);
  }
  assert.equal(session.locks.size, 1);
  const unnamed = authority.dispatch({
    type: "revoke_locks", connectionIds: [editorB.connectionId], reason: "", nowUnixMs: 4_000,
  });
  // A missing reason still names an exact, bounded authority reason.
  assert.equal(unnamed.effects[0].message.reason, "authority_revoked");
  assert.equal(session.locks.size, 0);
});

test("Session Authority preserves stale Transform acceptance, revision, and operation replay rules", () => {
  const authority = createSessionAuthority(config);
  const editor = connection({ supportsHierarchySync: false });
  register(authority, editor);
  authority.dispatch({
    type: "lock_request",
    connection: editor,
    message: { requestId: "lock", userId: editor.userId, sceneId: "scene", objectId: "object" },
    nowUnixMs: 2_000,
  });

  const first = {
    requestId: "transform-1",
    operationId: "operation-1",
    userId: editor.userId,
    sceneId: "scene",
    objectId: "object",
    baseRevision: 0,
    ...transformState(),
  };
  const applied1 = authority.dispatch({
    type: "transform_update",
    connection: editor,
    message: first,
    nowUnixMs: 3_000,
  });
  assert.equal(applied1.effects.at(-1).message.serverRevision, 1);

  const stale = { ...first, requestId: "transform-2", operationId: "operation-2" };
  const applied2 = authority.dispatch({
    type: "transform_update",
    connection: editor,
    message: stale,
    nowUnixMs: 4_000,
  });
  assert.equal(applied2.effects.at(-1).message.serverRevision, 2);

  const replay = authority.dispatch({
    type: "transform_update",
    connection: editor,
    message: { ...stale, requestId: "transform-2-retry" },
    nowUnixMs: 5_000,
  });
  assert.equal(replay.effects[0].message.serverRevision, 2);
  assert.equal(replay.effects[0].message.requestId, "transform-2-retry");

  const conflict = authority.dispatch({
    type: "transform_update",
    connection: editor,
    message: { ...stale, requestId: "transform-conflict", localPosition: { x: 9, y: 9, z: 9 } },
    nowUnixMs: 6_000,
  });
  assert.equal(conflict.effects[0].message.code, "operation_id_conflict");
  assert.equal(authority.sessions.get(editor.sessionKey).revision, 2);
});

test("memory-only authority refuses an evicted Transform at the default receipt limit (#655)", () => {
  const authority = createSessionAuthority(config);
  const editor = connection({ supportsHierarchySync: false });
  register(authority, editor);
  const target = { userId: editor.userId, sceneId: "receipt-scene", objectId: "receipt-object" };
  authority.dispatch({ type: "lock_request", connection: editor,
    message: { ...target, requestId: "receipt-lock" }, nowUnixMs: 2_000 });
  const apply = (message) => authority.dispatch({
    type: "transform_update", connection: editor, message, nowUnixMs: 3_000,
  });
  const operation = (index) => ({ ...target, ...transformState(), requestId: `transform-${index}`,
    operationId: `operation-${index}`, baseRevision: index - 1 });
  const first = operation(1);
  assert.equal(apply(first).effects[0].message.serverRevision, 1);
  const second = { ...operation(2), baseRevision: 0, localPosition: { x: 2, y: 0, z: 0 } };
  assert.equal(apply(second).effects[0].message.serverRevision, 2);
  const lastRevision = config.maxRecentOperations + 1;
  for (let revision = 3; revision <= lastRevision; revision += 1) {
    const applied = apply({ ...operation(revision), localPosition: { x: 9, y: 0, z: 0 } });
    assert.equal(applied.effects[0].message.serverRevision, revision);
  }
  const session = authority.sessions.get(editor.sessionKey);
  assert.equal(session.operations.size, config.maxRecentOperations);
  assert.equal(session.operations.has(first.operationId), false);
  const stateBefore = structuredClone(session);

  const evicted = apply({ ...first, requestId: "evicted-retry" });
  assert.equal(evicted.effects.length, 1);
  assert.equal(evicted.effects[0].type, AUTHORITY_EFFECTS.SEND);
  assert.equal(evicted.effects[0].message.code, "transform_refresh_required");
  const cached = apply({ ...second, requestId: "cached-retry" });
  assert.equal(cached.effects[0].type, AUTHORITY_EFFECTS.SEND);
  assert.equal(cached.effects[0].message.serverRevision, 2);
  assert.deepEqual(session, stateBefore);

  const atFloor = apply({ ...operation(lastRevision + 1), baseRevision: 1 });
  assert.equal(atFloor.effects[0].message.serverRevision, lastRevision + 1);
  const refreshed = apply(operation(lastRevision + 2));
  assert.equal(refreshed.effects[0].message.serverRevision, lastRevision + 2);
});

test("Session Authority rejects ambiguous and logical baseline identities without mutating existing state", () => {
  const authority = createSessionAuthority(config);
  const editor = connection();
  register(authority, editor);
  const object = {
    objectId: "global-root",
    name: "Root",
    parentObjectId: "",
    siblingIndex: 0,
    ...transformState(),
  };
  const seed = (sceneId, objects) => authority.dispatch({
    type: "hierarchy_seed",
    connection: editor,
    message: { requestId: `seed-${sceneId}`, userId: editor.userId, sceneId, baseRevision: 0, objects },
    nowUnixMs: 2_000,
  });
  assert.equal(seed("existing-scene", [object]).effects[0].message.type, "hierarchy_seed_accepted");
  const state = authority.sessions.get(editor.sessionKey);
  const before = structuredClone(state);

  for (const objects of [
    [object, { ...object, name: "Conflicting duplicate" }],
    [object, { ...object, objectId: " global-root " }],
    [{ ...object, objectId: " tf:0123456789abcdef0123456789abcdef " }],
  ]) {
    const rejected = seed("new-scene", objects);
    assert.equal(rejected.effects.length, 1);
    assert.equal(rejected.effects[0].message.code, "invalid_hierarchy_seed");
    assert.deepEqual(state, before, "Rejected seed must preserve all authoritative state");
  }

  const accepted = seed("new-scene", [{ ...object, objectId: " global-second " }]);
  assert.equal(accepted.effects[0].message.type, "hierarchy_seed_accepted");
  assert.equal(state.hierarchyObjects.size, 2);
  assert.equal(state.hierarchySceneIds.has("new-scene"), true);
  assert.equal(state.revision, 0);
});

test("a first Scene seed cannot publish inactive state to an already joined legacy Hierarchy Editor", () => {
  const authority = createSessionAuthority(config);
  const capable = connection({ supportsHierarchyActiveState: true });
  const legacy = connection({ connectionId: "legacy", userId: "legacy" });
  const transformOnly = connection({ connectionId: "transform-only", userId: "transform-only", supportsHierarchySync: false });
  register(authority, capable);
  register(authority, legacy);
  register(authority, transformOnly);
  const session = authority.sessions.get(capable.sessionKey);
  const seed = (sceneId, activeState) => authority.dispatch({
    type: "hierarchy_seed", connection: capable,
    message: { requestId: `seed-${sceneId}`, userId: capable.userId, sceneId, baseRevision: 0,
      objects: [{ objectId: "global-root", name: "Root", parentObjectId: "", siblingIndex: 0,
        ...transformState(), ...(activeState ? { activeState } : {}) }],
    },
    nowUnixMs: 2_000,
  });
  const before = structuredClone(session);
  const refused = seed("inactive", "inactive");
  assert.deepEqual(effectMessages(refused), ["hierarchy_conflict"]);
  assert.equal(refused.effects[0].message.reason, "hierarchy_active_state_peer_unsupported");
  assert.deepEqual(session, before, "the rejected seed must not register the Scene or broadcast a partial snapshot");

  assert.equal(seed("active", "active").effects[0].message.type, "hierarchy_seed_accepted");
  assert.equal(seed("old-format").effects[0].message.type, "hierarchy_seed_accepted");
  authority.dispatch({ type: "remove_presence", connection: legacy, nowUnixMs: 2_000 });
  const admitted = seed("inactive", "inactive");
  assert.deepEqual(effectMessages(admitted), ["hierarchy_seed_accepted", "hierarchy_snapshot"]);
  const repeated = seed("inactive", "inactive");
  assert.deepEqual(effectMessages(repeated), ["hierarchy_seed_accepted"]);
  assert.equal(repeated.effects[0].message.idempotent, true);
});

test("Tag, Layer or Static values an older Editor cannot apply are refused while it is joined (#1143)", () => {
  const authority = createSessionAuthority(config);
  const capable = connection({ supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true });
  const activeOnly = connection({ connectionId: "active-only", userId: "active-only", supportsHierarchyActiveState: true });
  register(authority, capable);
  register(authority, activeOnly);
  const session = authority.sessions.get(capable.sessionKey);
  const seed = (sceneId, settings) => authority.dispatch({
    type: "hierarchy_seed", connection: capable,
    message: { requestId: `seed-${sceneId}`, userId: capable.userId, sceneId, baseRevision: session.revision,
      objects: [{ objectId: "global-root", name: "Root", parentObjectId: "", siblingIndex: 0, ...transformState(), ...settings }],
    },
    nowUnixMs: 2_000,
  });
  const operation = (operationId, kind, fields, sender = capable) => authority.dispatch({
    type: "hierarchy_operation", connection: sender,
    message: { requestId: operationId, operationId, userId: sender.userId, sceneId: "scene", baseRevision: session.revision,
      kind, ...fields },
    nowUnixMs: 3_000,
  });

  // Saved Scene values are in every Editor's copy of the Project already.
  assert.equal(seed("scene", { tag: "MainCamera", layer: 4, staticFlags: 1 }).effects[0].message.type, "hierarchy_seed_accepted");
  const seeded = session.hierarchyObjects.get(JSON.stringify(["scene", "global-root"]));
  assert.deepEqual([seeded.tag, seeded.layer, seeded.staticFlags, seeded.objectSettingsChanged], ["MainCamera", 4, 1, undefined]);

  const notNegotiated = operation("legacy-set", "set_object_settings",
    { objectId: "global-root", tag: "Player", layer: 0, staticFlags: 0 }, activeOnly);
  assert.equal(notNegotiated.effects[0].message.code, "hierarchy_object_settings_not_negotiated");
  const refused = operation("set-with-legacy-peer", "set_object_settings",
    { objectId: "global-root", tag: "Player", layer: 8, staticFlags: 1 });
  assert.deepEqual(effectMessages(refused), ["hierarchy_conflict"]);
  assert.equal(refused.effects[0].message.reason, "hierarchy_object_settings_peer_unsupported");
  assert.equal(session.hierarchyObjects.get(JSON.stringify(["scene", "global-root"])).tag, "MainCamera");

  // An older Editor builds a new object with Unity's defaults, so only a new
  // object on the defaults is published while it is joined.
  const create = (operationId, digit, settings) => operation(operationId, "create_object", {
    objectId: `tf:${digit.padStart(32, "0")}`, name: "Created", parentObjectId: "", siblingIndex: 1,
    ...transformState(), ...settings });
  const createRefused = create("create-on-layer", "1", { tag: "Untagged", layer: 4, staticFlags: 0 });
  assert.deepEqual(effectMessages(createRefused), ["hierarchy_conflict"]);
  assert.equal(createRefused.effects[0].message.reason, "hierarchy_object_settings_peer_unsupported");
  assert.equal(session.hierarchyObjects.has(JSON.stringify(["scene", `tf:${"1".padStart(32, "0")}`])), false);
  const plain = create("create-on-defaults", "2", { tag: "Untagged", layer: 0, staticFlags: 0 });
  assert.equal(plain.effects.at(-1).message.type, "hierarchy_applied");
  assert.equal(session.hierarchyObjects.get(JSON.stringify(["scene", `tf:${"2".padStart(32, "0")}`])).objectSettingsChanged, undefined);

  authority.dispatch({ type: "remove_presence", connection: activeOnly, nowUnixMs: 4_000 });
  const applied = operation("set-after-update", "set_object_settings",
    { objectId: "global-root", tag: "Player", layer: 8, staticFlags: 1 });
  const changed = applied.effects.at(-1).message.changedObjects.find((row) => row.objectId === "global-root");
  assert.deepEqual([changed.tag, changed.layer, changed.staticFlags, changed.objectSettingsChanged], ["Player", 8, 1, true]);
  const createdLater = create("create-after-update", "3", { tag: "Untagged", layer: 4, staticFlags: 0 });
  const createdRow = createdLater.effects.at(-1).message.changedObjects.find((row) => row.layer === 4);
  assert.equal(createdRow.objectSettingsChanged, true, "a later older Editor is refused at hello for this object too");
});

test("Session Authority preserves exact Hierarchy revision and non-resurrectable tombstones", () => {
  const authority = createSessionAuthority(config);
  const editor = connection();
  register(authority, editor);
  const seed = authority.dispatch({
    type: "hierarchy_seed",
    connection: editor,
    message: {
      requestId: "seed",
      userId: editor.userId,
      sceneId: "scene",
      baseRevision: 0,
      objects: [],
    },
    nowUnixMs: 2_000,
  });
  assert.equal(seed.effects[0].message.type, "hierarchy_seed_accepted");

  const objectId = "tf:11111111111111111111111111111111";
  const create = {
    requestId: "create",
    operationId: "operation-create",
    userId: editor.userId,
    sceneId: "scene",
    objectId,
    kind: "create_object",
    baseRevision: 0,
    name: "Object",
    parentObjectId: "",
    siblingIndex: 0,
    ...transformState(),
  };
  const created = authority.dispatch({
    type: "hierarchy_operation",
    connection: editor,
    message: create,
    nowUnixMs: 3_000,
  });
  assert.equal(created.effects.at(-1).message.serverRevision, 1);

  const deleted = authority.dispatch({
    type: "hierarchy_operation",
    connection: editor,
    message: {
      requestId: "delete",
      operationId: "operation-delete",
      userId: editor.userId,
      sceneId: "scene",
      objectId,
      kind: "delete_object",
      baseRevision: 1,
    },
    nowUnixMs: 4_000,
  });
  assert.equal(deleted.effects.at(-1).message.serverRevision, 2);

  const resurrect = authority.dispatch({
    type: "hierarchy_operation",
    connection: editor,
    message: { ...create, requestId: "resurrect", operationId: "operation-resurrect", baseRevision: 2 },
    nowUnixMs: 5_000,
  });
  assert.equal(resurrect.effects.at(-1).message.reason, "object_id_tombstoned");
  assert.equal(authority.sessions.get(editor.sessionKey).revision, 2);
});

test("Session Authority emits supersede cleanup before close and replacement Presence", () => {
  const authority = createSessionAuthority(config);
  const previous = connection();
  register(authority, previous);
  authority.dispatch({
    type: "lock_request",
    connection: previous,
    message: { requestId: "lock", userId: previous.userId, sceneId: "scene", objectId: "object" },
    nowUnixMs: 2_000,
  });
  const replacement = connection({ connectionId: "connection-new" });
  const result = register(authority, replacement, 3_000);

  assert.deepEqual(effectMessages(result), [
    "lock_released",
    AUTHORITY_EFFECTS.CONNECTION_SUPERSEDED,
    "error",
    AUTHORITY_EFFECTS.CLOSE,
    "presence_updated",
    "presence_snapshot",
    "hierarchy_snapshot",
    "transform_snapshot",
  ]);
  assert.equal(result.effects[0].message.reason, "session_superseded");
  assert.equal(result.effects[3].code, 4001);
});

test("Superseded connections cannot mutate Presence or acquire locks after replacement", () => {
  const authority = createSessionAuthority(config);
  const previous = connection();
  const replacement = connection({ connectionId: "connection-replacement" });
  register(authority, previous);
  register(authority, replacement, 2_000);
  const state = authority.sessions.get(previous.sessionKey);
  const beforePresence = structuredClone(state.members.get(previous.userId).presence);

  const stalePresence = authority.dispatch({
    type: "presence_update",
    connection: previous,
    message: {
      requestId: "stale-presence", userId: previous.userId, sceneId: "scene", sceneName: "Stale",
      selectedObjectId: "", selectedObjectName: "", hasSceneView: false,
      cameraPosition: { x: 0, y: 0, z: 0 }, cameraRotation: { x: 0, y: 0, z: 0, w: 1 },
      cameraPivot: { x: 0, y: 0, z: 0 }, cameraSize: 10, cameraOrthographic: false, activity: "Selecting",
    },
    nowUnixMs: 3_000,
  });
  assert.equal(stalePresence.effects[0].message.code, "presence_not_registered");
  assert.deepEqual(state.members.get(previous.userId).presence, beforePresence);

  const staleLock = authority.dispatch({
    type: "lock_request",
    connection: previous,
    message: { requestId: "stale-lock", userId: previous.userId, sceneId: "scene", objectId: "object" },
    nowUnixMs: 3_000,
  });
  assert.equal(staleLock.effects[0].message.code, "session_not_registered");
  assert.equal(state.locks.size, 0);

  const staleClose = authority.dispatch({ type: "remove_presence", connection: previous, nowUnixMs: 4_000 });
  assert.deepEqual(staleClose.effects, []);
  assert.equal(
    authority.sessions.get(replacement.sessionKey)?.members.get(replacement.userId)?.connectionId,
    replacement.connectionId,
  );
});

test("Presence, Transform, Lock, Hierarchy, late join, and reconnect are directionally symmetric", () => {
  assert.deepEqual(runDirectionalAuthorityScenario(false), runDirectionalAuthorityScenario(true));
});

function runDirectionalAuthorityScenario(reverseActors) {
  const authority = createSessionAuthority(config);
  const editorA = connection();
  const editorB = connection({
    connectionId: "connection-b",
    userId: "editor-b",
    userName: "Editor B",
    userColor: "#993366",
  });
  const actor = reverseActors ? editorB : editorA;
  register(authority, editorA);
  register(authority, editorB, 1_100);

  authority.dispatch({
    type: "hierarchy_seed",
    connection: actor,
    message: { requestId: "seed", userId: actor.userId, sceneId: "scene", baseRevision: 0, objects: [] },
    nowUnixMs: 2_000,
  });

  const rootA = "tf:11111111111111111111111111111111";
  const rootB = "tf:22222222222222222222222222222222";
  const child = "tf:33333333333333333333333333333333";
  const sibling = "tf:44444444444444444444444444444444";
  const create = (objectId, name, parentObjectId, baseRevision, siblingIndex = 0) => authority.dispatch({
    type: "hierarchy_operation",
    connection: actor,
    message: {
      requestId: `create-${objectId}`,
      operationId: `operation-create-${objectId}`,
      userId: actor.userId,
      sceneId: "scene",
      objectId,
      kind: "create_object",
      baseRevision,
      name,
      parentObjectId,
      siblingIndex,
      ...transformState(),
    },
    nowUnixMs: 3_000 + baseRevision,
  });
  create(rootA, "Root A", "", 0);
  create(rootB, "Root B", "", 1, 1);
  create(child, "Child", rootA, 2);
  create(sibling, "Sibling", rootB, 3);

  const presence = authority.dispatch({
    type: "presence_update",
    connection: actor,
    message: {
      requestId: "presence-child",
      userId: actor.userId,
      sceneId: "scene",
      sceneName: "Scene",
      selectedObjectId: child,
      selectedObjectName: "Child",
      hasSceneView: false,
      cameraPosition: { x: 0, y: 0, z: 0 },
      cameraRotation: { x: 0, y: 0, z: 0, w: 1 },
      cameraPivot: { x: 0, y: 0, z: 0 },
      cameraSize: 10,
      cameraOrthographic: false,
      activity: "Selecting",
    },
    nowUnixMs: 4_100,
  });
  assert.deepEqual(effectMessages(presence), ["presence_updated"]);

  const lock = authority.dispatch({
    type: "lock_request",
    connection: actor,
    message: { requestId: "lock-child", userId: actor.userId, sceneId: "scene", objectId: child },
    nowUnixMs: 4_200,
  });
  assert.deepEqual(effectMessages(lock), ["lock_granted", "lock_state_changed"]);

  const transformed = authority.dispatch({
    type: "transform_update",
    connection: actor,
    message: {
      requestId: "transform-child",
      operationId: "operation-transform-child",
      userId: actor.userId,
      sceneId: "scene",
      objectId: child,
      baseRevision: 4,
      ...transformState(),
    },
    nowUnixMs: 4_300,
  });
  assert.equal(transformed.effects.at(-1).message.serverRevision, 5);

  const hierarchyOperation = (
    kind,
    baseRevision,
    overrides = {},
    nowUnixMs = 5_000 + baseRevision,
  ) => authority.dispatch({
    type: "hierarchy_operation",
    connection: actor,
    message: {
      requestId: kind,
      operationId: `operation-${kind}`,
      userId: actor.userId,
      sceneId: "scene",
      objectId: child,
      kind,
      baseRevision,
      ...overrides,
    },
    nowUnixMs,
  });
  const renamed = hierarchyOperation("rename_object", 5, { name: "Renamed Child" });
  const reparented = hierarchyOperation("reparent_object", 6, {
    parentObjectId: rootB,
    siblingIndex: 1,
    ...transformState(),
  });
  const reordered = hierarchyOperation("reorder_sibling", 7, { siblingIndex: 0 });
  assert.equal(
    reparented.effects.at(-1).message.type,
    "hierarchy_applied",
    JSON.stringify(reparented.effects.at(-1).message),
  );
  assert.deepEqual(
    [renamed, reparented, reordered].map((result) => result.effects.at(-1).message.serverRevision),
    [6, 7, 8],
  );

  const late = connection({
    connectionId: "connection-late",
    userId: "editor-late",
    userName: "Late Editor",
    userColor: "#669933",
  });
  const lateJoin = register(authority, late, 6_000);
  const lateHierarchy = lateJoin.effects.find((effect) => effect.message?.type === "hierarchy_snapshot").message;
  const lateTransform = lateJoin.effects.find((effect) => effect.message?.type === "transform_snapshot").message;
  assert.equal(lateHierarchy.serverRevision, 8);
  assert.equal(lateTransform.serverRevision, 8);
  assert.equal(lateHierarchy.objects.find((item) => item.objectId === child).name, "Renamed Child");
  assert.equal(lateHierarchy.objects.find((item) => item.objectId === child).parentObjectId, rootB);
  assert.equal(lateHierarchy.objects.find((item) => item.objectId === child).siblingIndex, 0);

  authority.dispatch({
    type: "lock_release",
    connection: actor,
    message: { requestId: "release-child", userId: actor.userId, sceneId: "scene", objectId: child },
    nowUnixMs: 6_100,
  });
  const deleted = hierarchyOperation("delete_object", 8, {}, 6_200);
  assert.equal(deleted.effects.find((effect) => effect.message?.type === "presence_updated")
    .message.presence.selectedObjectId, "");
  const operationRevisions = [transformed, renamed, reparented, reordered, deleted]
    .map((result) => result.effects.find((effect) => Number.isSafeInteger(effect.message?.serverRevision))
      ?.message.serverRevision);
  assert.deepEqual(operationRevisions, [5, 6, 7, 8, 9]);

  const replacement = connection({
    ...actor,
    connectionId: `replacement-${actor.userId}`,
  });
  const reconnected = register(authority, replacement, 7_000);
  const reconnectHierarchy = reconnected.effects.find((effect) => effect.message?.type === "hierarchy_snapshot").message;

  const session = authority.sessions.get(actor.sessionKey);
  assert.equal(session.revision, 9);
  const rolesByConnectionId = new Map([
    [actor.connectionId, "actor"],
    [(reverseActors ? editorA : editorB).connectionId, "observer"],
    [late.connectionId, "late"],
    [replacement.connectionId, "replacement"],
  ]);
  const normalizedRoutes = (result) => result.effects.map((effect) => ({
    type: effect.message?.type ?? effect.type,
    direct: effect.connectionId ? rolesByConnectionId.get(effect.connectionId) : undefined,
    broadcast: effect.connectionIds?.map((connectionId) => rolesByConnectionId.get(connectionId)).sort(),
  }));
  return {
    operationRevisions,
    directionalRoutes: [presence, lock, transformed, renamed, reparented, reordered, deleted]
      .map(normalizedRoutes),
    lateSnapshotOrder: effectMessages(lateJoin),
    reconnectSnapshotOrder: effectMessages(reconnected),
    finalRevision: session.revision,
    finalObjectIds: Array.from(session.hierarchyObjects.values(), (item) => item.objectId).sort(),
    tombstoneIds: Array.from(session.hierarchyTombstones.values(), (item) => item.objectId).sort(),
    reconnectRevision: reconnectHierarchy.serverRevision,
    lockCount: session.locks.size,
    transformCount: session.transforms.size,
  };
}

test("restoring a retained logical Transform requires the exact authoritative Scene", () => {
  const editor=connection(), authority=createSessionAuthority(config), objectId="tf:"+"a".repeat(32);
  register(authority,editor);
  const send=(type,message)=>{
    const effects=authority.dispatch({type,connection:editor,nowUnixMs:2000,
      message:{userId:editor.userId,sceneId:"scene-a",...message}}).effects;
    return (type==="lock_request"?effects.find(effect=>effect.message?.requestId===message.requestId):effects.at(-1)).message;
  };
  assert.equal(send("hierarchy_seed",{requestId:"seed",baseRevision:0,objects:[]}).type,"hierarchy_snapshot");
  assert.equal(send("hierarchy_operation",{requestId:"create",operationId:"create",kind:"create_object",
    objectId,baseRevision:0,name:"Leaf",parentObjectId:"",siblingIndex:0,...transformState()}).type,"hierarchy_applied");
  assert.equal(send("lock_request",{requestId:"lock",objectId}).type,"lock_granted");
  const moved=send("transform_update",{requestId:"move",operationId:"move",objectId,baseRevision:1,
    ...transformState(),localPosition:{x:5,y:6,z:7}});
  assert.equal(moved.type,"transform_applied");
  const checkpoint=JSON.parse(JSON.stringify(captureRealtimeCheckpoint(authority.sessions.get(editor.sessionKey))));
  assert.equal(restoreRealtimeCheckpoint(checkpoint,config).transforms.size,1);
  const wrong=structuredClone(checkpoint);wrong.transforms[0].sceneId="unseeded-scene";
  assert.throws(()=>restoreRealtimeCheckpoint(wrong,config),/stored Transform conflicts with the current Hierarchy identity/);
  const duplicate=structuredClone(checkpoint);duplicate.transforms.push({...duplicate.transforms[0],sceneId:"unseeded-scene"});
  assert.throws(()=>restoreRealtimeCheckpoint(duplicate,config),/stored Transform conflicts with the current Hierarchy identity/);
  // Old ordinary saved-object Transform path still works without a Hierarchy seed.
  assert.equal(send("lock_request",{sceneId:"unseeded-scene",requestId:"saved-lock",objectId:"saved-object"}).type,"lock_granted");
});

test("a retained older ambiguous logical Scene checkpoint is refused without rewriting SQLite", async t => {
  const {mkdtemp,rm}=await import("node:fs/promises");
  const {default:os}=await import("node:os");
  const {default:path}=await import("node:path");
  const {openDurableSessionStore}=await import("../src/durable-session-store.mjs");
  const directory=await mkdtemp(path.join(os.tmpdir(),"teamforge-logical-scope-"));
  t.after(()=>rm(directory,{recursive:true,force:true}));
  const editor=connection(),authority=createSessionAuthority(config);
  register(authority,editor);
  const send=(type,message)=>authority.dispatch({type,connection:editor,nowUnixMs:2000,
    message:{userId:editor.userId,sceneId:"scene-a",...message}}).effects.at(-1).message;
  for(const sceneId of ["scene-a","scene-b"])
    assert.equal(send("hierarchy_seed",{requestId:"seed-"+sceneId,sceneId,baseRevision:0,objects:[]}).type,"hierarchy_snapshot");
  const objectId="tf:"+"b".repeat(32);
  const applied=send("hierarchy_operation",{requestId:"create",operationId:"create",kind:"create_object",
    objectId,baseRevision:0,name:"Leaf",parentObjectId:"",siblingIndex:0,...transformState()});
  assert.equal(applied.type,"hierarchy_applied");
  const state=authority.sessions.get(editor.sessionKey);
  const valid=JSON.parse(JSON.stringify(captureRealtimeCheckpoint(state)));
  const invalid=structuredClone(valid);
  invalid.hierarchy.objects.push({...invalid.hierarchy.objects[0],sceneId:"scene-b"});
  const scope={projectId:"project-a",sessionId:"session-a",projectUuid:"11111111-1111-4111-8111-111111111111"};
  const epoch="22222222-2222-4222-8222-222222222222";
  const entry=state.operations.get("create"),filePath=path.join(directory,"scope.sqlite");
  let db=openDurableSessionStore({filePath});
  try {
    db.commit({scope,epoch,baseRevision:0,revision:1,checkpoint:{realtime:invalid},
      operation:{operationId:"create",userId:editor.userId,fingerprint:entry.fingerprint,result:entry.applied}});
  }finally{db.close();}
  db=openDurableSessionStore({filePath});
  try {
    const before=db.load(scope).checkpoint;
    assert.deepEqual(before.realtime,invalid);
    assert.throws(()=>restoreRealtimeCheckpoint(before.realtime,config),/duplicate Session logical identity across Scenes/);
    assert.deepEqual(db.load(scope).checkpoint,before);
  }finally{db.close();}
  assert.equal(restoreRealtimeCheckpoint(valid,config).hierarchyObjects.size,1);
});
