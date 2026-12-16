import assert from "node:assert/strict";
import test from "node:test";
import {
  hierarchySnapshotAdmissionByteLength,
  hierarchySnapshotMessage,
  setHierarchyRecordTransform,
  snapshotAdmissionByteLength,
} from "../src/hierarchy-model.mjs";
import { transformSnapshotAdmissionByteLength } from "../src/session-authority.mjs";

const sceneId = "scene-가나다";
const key = (objectId) => JSON.stringify([sceneId, objectId]);

function record(objectId, name) {
  return {
    sceneId, objectId, name, parentObjectId: "", siblingIndex: 0,
    localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 }, createdRevision: 1, hierarchyRevision: 1,
  };
}

function hierarchySession() {
  const objects = [record("a", "한글 이름 🎈"), record("b", "Café"), record("c", "plain")];
  return {
    revision: 4,
    hierarchySceneIds: new Set([sceneId]),
    hierarchyObjects: new Map(objects.map((row) => [key(row.objectId), row])),
    hierarchyTombstones: new Map(),
  };
}

const measuredFresh = (session) => snapshotAdmissionByteLength(hierarchySnapshotMessage(session));

const awkwardTransforms = [
  { localPosition: { x: -0.000001234, y: 1e21, z: -0 }, localRotation: { x: 0.5, y: -0.5, z: 0.5, w: -0.5 }, localScale: { x: 10, y: 0.1, z: 1 } },
  { localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } },
  { localPosition: { x: 123456.789, y: -98765.4321, z: 5e-324 }, localRotation: { x: 0.7071067811865476, y: 0, z: 0, w: 0.7071067811865476 }, localScale: { x: 2.5, y: 2.5, z: 2.5 } },
];

test("the remembered Hierarchy length follows each moved object exactly (#1143)", () => {
  const session = hierarchySession();
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));
  for (const [index, transform] of awkwardTransforms.entries()) {
    const target = session.hierarchyObjects.get(key(["a", "b", "c"][index]));
    setHierarchyRecordTransform(session, target, transform);
    assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session), `after move ${index}`);
  }
});

test("a replaced Hierarchy, a new Scene or a restored Scene list is measured again (#1143)", () => {
  const session = hierarchySession();
  hierarchySnapshotAdmissionByteLength(session);

  // An edit replaces the map with clones that hold a longer name.
  session.hierarchyObjects = new Map(Array.from(session.hierarchyObjects, ([entryKey, row]) =>
    [entryKey, { ...row, name: `${row.name} renamed 이름` }]));
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));

  session.hierarchyTombstones = new Map([[key("gone"), {
    sceneId, objectId: "gone", deletedRevision: 5, deletedByUserId: "editor-a", serverTimestampUnixMs: 1,
  }]]);
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));

  session.hierarchySceneIds.add("scene-second");
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));

  // Recovery can install a different Scene list of the same size.
  session.hierarchySceneIds = new Set([sceneId, "scene-a-much-longer-replacement"]);
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));
});

test("moving a record outside the current Hierarchy drops the remembered length (#1143)", () => {
  const session = hierarchySession();
  hierarchySnapshotAdmissionByteLength(session);
  const detached = { ...session.hierarchyObjects.get(key("a")) };
  setHierarchyRecordTransform(session, detached, awkwardTransforms[0]);
  // The setter could not tell how the snapshot changed, so it forgot the
  // length. Prove that by editing the live record behind its back.
  session.hierarchyObjects.get(key("a")).name = "edited without the setter in a test";
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measuredFresh(session));
});

function transformRow(objectId, userId, x) {
  return {
    type: "transform_applied", protocolVersion: 1, requestId: "", operationId: "0".repeat(32),
    userId, sceneId, objectId, baseRevision: 1, serverRevision: 2,
    localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 }, serverTimestampUnixMs: 1,
  };
}

function transformSession(rows, locks = []) {
  return {
    revision: 9,
    transforms: new Map(rows.map((row) => [key(row.objectId), row])),
    locks: new Map(locks.map((lock) => [key(lock.objectId), lock])),
  };
}

const transformFresh = (session) => snapshotAdmissionByteLength({
  type: "transform_snapshot", protocolVersion: 1, requestId: "", serverRevision: session.revision,
  transforms: Array.from(session.transforms.values()), locks: Array.from(session.locks.values()),
  serverTimestampUnixMs: 0,
});

test("the Transform snapshot length adds each row once and matches the whole message (#1143)", () => {
  const lock = { sceneId, objectId: "a", ownerUserId: "편집자", ownerConnectionId: "c", expiresAtUnixMs: 9 };
  for (const rows of [[], [transformRow("a", "editor-a", 1)],
    [transformRow("a", "편집자 🎨", -0.5), transformRow("b", "editor-b", 1e-7), transformRow("c", "editor-c", 42)]]) {
    for (const locks of [[], [lock]]) {
      const session = transformSession(rows, locks);
      assert.equal(transformSnapshotAdmissionByteLength(session), transformFresh(session));
      // Measured again from the remembered row lengths.
      assert.equal(transformSnapshotAdmissionByteLength(session), transformFresh(session));
    }
  }
});

test("Transform admission counts each active lock through renewal, rollback and expiry (#1143)", async () => {
  const { DEFAULTS } = await import("../src/config.mjs");
  const { createSessionAuthority, makeSessionKey } = await import("../src/session-authority.mjs");
  const editor = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true,
    userId: "editor-a", userName: '편집자 "A" 🎨', userColor: "#336699", projectId: "project-a", sessionId: "session-a",
    sessionKey: makeSessionKey("project-a", "session-a"),
  };
  const now = 99_999 - DEFAULTS.lockLeaseMilliseconds;
  const setup = (maxSnapshotBytes) => {
    const authority = createSessionAuthority({ ...DEFAULTS, maxSnapshotBytes });
    authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: now });
    const session = authority.sessions.get(editor.sessionKey);
    const grant = (objectId, nowUnixMs = now) => {
      const result = authority.dispatch({ type: "lock_request", connection: editor, nowUnixMs,
        message: { userId: editor.userId, requestId: "lease", sceneId, objectId } });
      assert.equal(transformSnapshotAdmissionByteLength(session), transformFresh(session));
      return result.effects[0].message;
    };
    assert.equal(grant("a").type, "lock_granted");
    return { authority, session, grant };
  };
  const roomy = setup(DEFAULTS.maxSnapshotBytes);
  assert.equal(roomy.grant("b").type, "lock_granted");
  const required = transformFresh(roomy.session);
  const tight = setup(required - 1);
  assert.equal(tight.grant("b").code, "snapshot_size_limit");
  assert.equal(tight.session.locks.size, 1);

  const exact = setup(required);
  const old = exact.grant("b").lockState;
  assert.equal(old.expiresAtUnixMs, 99_999);
  assert.throws(() => { old.expiresAtUnixMs++; }, TypeError);
  // Renewal needs one more byte. Do not extend the old grant on refusal.
  assert.equal(exact.grant("b", now + 1).code, "snapshot_size_limit");
  assert.equal(exact.session.locks.get(key("b")), old);
  const longer = setup(required + 1);
  assert.equal(longer.grant("b").type, "lock_granted");
  const renewed = longer.grant("b", now + 1).lockState;
  assert.equal(renewed.expiresAtUnixMs, 100_000);
  assert.equal(transformFresh(longer.session), required + 1);
  for (const [nowUnixMs, count] of [[99_999, 1], [100_000, 0]]) {
    longer.authority.dispatch({ type: "expire_locks", nowUnixMs });
    assert.equal(longer.session.locks.size, count);
    assert.equal(transformSnapshotAdmissionByteLength(longer.session), transformFresh(longer.session));
  }
});

test("external lock rows stay mutable and count their current bytes alongside Transform rows (#1143)", () => {
  const lock = { sceneId, objectId: "a", ownerDisplayName: "A", expiresAtUnixMs: 99_999 };
  const session = transformSession([transformRow("a", "editor-a", 1), transformRow("b", "editor-b", -1)],
    [lock, { ...lock, objectId: "b" }]);
  const before = transformSnapshotAdmissionByteLength(session);
  assert.equal(before, transformFresh(session));
  lock.expiresAtUnixMs++;
  lock.ownerDisplayName = '한글 "보라" 🎨';
  assert.ok(transformFresh(session) > before);
  assert.equal(transformSnapshotAdmissionByteLength(session), transformFresh(session));
});

test("external lock serialization keeps native array position and current contents (#1143)", () => {
  let suffix = "first";
  const locks = ["a", "b"].map(objectId => ({
    sceneId, objectId,
    toJSON(index) { return { sceneId, objectId, ownerDisplayName: "existing row " + index + ": " + suffix }; },
  }));
  const session = transformSession([transformRow("a", "editor-a", 1)], locks);
  for (const value of ["first", '한글 "두 번째" 🎨']) {
    suffix = value;
    assert.equal(transformSnapshotAdmissionByteLength(session), transformFresh(session));
  }
});

test("a measured Transform row cannot be edited in place (#1143)", () => {
  const row = transformRow("a", "editor-a", 1);
  transformSnapshotAdmissionByteLength(transformSession([row]));
  assert.throws(() => { row.localPosition = { x: 99, y: 0, z: 0 }; }, TypeError);
  assert.throws(() => { row.localPosition.x = 99; }, TypeError);
  assert.equal(row.localPosition.x, 1);
});

test("a move refused for the Hierarchy budget names the size the move would need (#1143)", async () => {
  const { DEFAULTS } = await import("../src/config.mjs");
  const { createSessionAuthority, makeSessionKey } = await import("../src/session-authority.mjs");
  const nowUnixMs = 1_800_000_000_000;
  const editor = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    userId: "editor-a", userName: "Editor A", userColor: "#336699", projectId: "project-a", sessionId: "session-a",
    sessionKey: makeSessionKey("project-a", "session-a"),
  };
  const objectId = "tf:22222222222222222222222222222222";
  const longMove = {
    localPosition: { x: 123.456789012345, y: -98765.4321098765, z: 0.000001234567 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1.23456789012345, y: 1.23456789012345, z: 1.23456789012345 },
  };
  const setup = (maxHierarchySnapshotBytes) => {
    const authority = createSessionAuthority({ ...DEFAULTS, maxHierarchySnapshotBytes });
    authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs });
    const send = (type, message) => authority.dispatch({ type, connection: editor, nowUnixMs,
      message: { userId: editor.userId, sceneId: "scene", ...message } }).effects.at(-1).message;
    assert.equal(send("hierarchy_seed", { requestId: "seed", baseRevision: 0, objects: [] }).type, "hierarchy_snapshot");
    assert.equal(send("hierarchy_operation", { requestId: "create", operationId: "create", kind: "create_object",
      objectId, baseRevision: 0, name: "Object", parentObjectId: "", siblingIndex: 0,
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 } }).type, "hierarchy_applied");
    assert.equal(send("lock_request", { requestId: "lock", objectId }).type, "lock_state_changed");
    const session = authority.sessions.get(editor.sessionKey);
    const move = () => send("transform_update", { requestId: "move", operationId: "move", objectId,
      baseRevision: 1, ...longMove });
    return { session, move };
  };

  const roomy = setup(DEFAULTS.maxHierarchySnapshotBytes);
  const restoredBytes = hierarchySnapshotAdmissionByteLength(roomy.session);
  assert.equal(roomy.move().type, "transform_applied");
  const neededBytes = hierarchySnapshotAdmissionByteLength(roomy.session);
  assert.ok(neededBytes > restoredBytes);

  assert.equal(setup(neededBytes).move().type, "transform_applied");
  const tight = setup(neededBytes - 1);
  const refused = tight.move();
  assert.equal(refused.code, "snapshot_size_limit");
  assert.match(refused.message, new RegExp(`would need a ${neededBytes}-byte `, "u"),
    "the refusal names the size of the proposed Hierarchy, not of the restored one");
  assert.equal(hierarchySnapshotAdmissionByteLength(tight.session), restoredBytes, "the refused move is rolled back");
});
