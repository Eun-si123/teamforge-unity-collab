import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import { hierarchySnapshotMessage, validateHierarchyOperation } from "../src/hierarchy-model.mjs";
import {
  captureRealtimeCheckpoint,
  createSessionAuthority,
  makeSessionKey,
  restoreRealtimeCheckpoint,
} from "../src/session-authority.mjs";

// A Prefab instance placed during the Session reaches every Editor as one
// create that names the asset and lists the objects Unity builds for it, in
// the asset's order (#1143, #600).
const config = Object.freeze({ ...DEFAULTS });
const guid = "0123456789abcdef0123456789abcdef";
const id = (digit) => `tf:${digit.repeat(32)}`;
const rootId = id("a");
const key = (objectId) => JSON.stringify(["scene", objectId]);

function connection(overrides = {}) {
  const value = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true, userId: "editor-a", userName: "Editor A",
    userColor: "#336699", projectId: "project-a", sessionId: "session-a", ...overrides,
  };
  value.sessionKey = makeSessionKey(value.projectId, value.sessionId);
  return value;
}

const pose = () => ({
  localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
});
const part = (objectId, parentObjectId, siblingIndex, name, extra = {}) =>
  ({ objectId, name, parentObjectId, siblingIndex, ...pose(), ...extra });
// Root > Body > Wheel, and Root > Light.
const parts = () => [
  part(id("b"), rootId, 0, "Body"),
  part(id("c"), id("b"), 0, "Wheel", { activeState: "inactive" }),
  part(id("d"), rootId, 1, "Light", { tag: "Untagged", layer: 4, staticFlags: 0 }),
];

function setup(editor = connection()) {
  const authority = createSessionAuthority(config);
  authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: 1_000 });
  const session = authority.sessions.get(editor.sessionKey);
  authority.dispatch({ type: "hierarchy_seed", connection: editor, nowUnixMs: 2_000,
    message: { requestId: "seed", userId: editor.userId, sceneId: "scene", baseRevision: 0, objects: [] } });
  const operation = (operationId, kind, fields, sender = editor) => authority.dispatch({
    type: "hierarchy_operation", connection: sender, nowUnixMs: 3_000,
    message: { requestId: operationId, operationId, userId: sender.userId, sceneId: "scene",
      baseRevision: session.revision, kind, ...fields },
  });
  const place = (operationId = "place", fields = {}, sender = editor) => operation(operationId, "create_object", {
    objectId: rootId, name: "Car", parentObjectId: "", siblingIndex: 0, ...pose(),
    prefabAssetGuid: guid, prefabParts: parts(), ...fields }, sender);
  return { authority, session, operation, place };
}

test("a placed Prefab instance commits its root and every part in one revision (#1143)", () => {
  const { session, place } = setup();
  const applied = place().effects.at(-1).message;
  assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, session.revision, "one revision for the whole instance");
  const byId = new Map(applied.changedObjects.map((row) => [row.objectId, row]));
  assert.equal(byId.get(rootId).prefabAssetGuid, guid);
  assert.deepEqual([id("b"), id("c"), id("d")].map((objectId) => byId.get(objectId).prefabPart), [true, true, true]);
  assert.equal(byId.get(id("c")).parentObjectId, id("b"));
  assert.equal(byId.get(id("d")).siblingIndex, 1);
  assert.equal(byId.get(id("c")).activeState, "inactive");
  assert.equal(byId.get(id("d")).layer, 4);
  assert.equal(session.hierarchyObjects.size, 4);

  const snapshot = hierarchySnapshotMessage(session);
  assert.equal(snapshot.objects.find((row) => row.objectId === rootId).prefabAssetGuid, guid);
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  assert.equal(restored.hierarchyObjects.get(key(id("b"))).prefabPart, true);
  assert.equal(restored.hierarchyObjects.get(key(rootId)).prefabAssetGuid, guid);

  const broken = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  broken.hierarchy.objects.find((row) => row.objectId === rootId).prefabAssetGuid = "not-a-guid";
  assert.throws(() => restoreRealtimeCheckpoint(broken, config), /invalid object record/);
});

test("a Prefab placement must list its parts in the asset's exact order (#1143)", () => {
  const base = {
    requestId: "r", operationId: "o", userId: "u", sceneId: "scene", objectId: rootId, baseRevision: 0,
    kind: "create_object", name: "Car", parentObjectId: "", siblingIndex: 0, ...pose(), prefabAssetGuid: guid,
  };
  const invalid = (fields) => validateHierarchyOperation({ ...base, ...fields }, config);
  assert.equal(invalid({ prefabParts: parts() }), null);
  assert.equal(invalid({ prefabParts: [] }), null, "a Prefab with no children has no parts");
  assert.match(invalid({ prefabAssetGuid: "0123456789ABCDEF0123456789ABCDEF" }), /32 lowercase/);
  assert.match(invalid({ prefabAssetGuid: "", prefabParts: parts() }), /requires prefabAssetGuid/);
  assert.match(invalid({ kind: "rename_object", name: "N" }), /create_object only/);
  assert.match(invalid({ primitiveTemplate: "cube-v1" }), /cannot also be a primitive/);
  const skipped = parts();
  skipped[2].siblingIndex = 2;
  assert.match(invalid({ prefabParts: skipped }), /follow the earlier parts/);
  const orphan = parts();
  orphan[1].parentObjectId = id("e");
  assert.match(invalid({ prefabParts: orphan }), /instance root or an earlier part/);
  const reused = parts();
  reused[0].objectId = rootId;
  assert.match(invalid({ prefabParts: reused }), /new logical objectId/);
  assert.match(invalid({ prefabParts: [{ ...parts()[0], primitiveTemplate: "cube-v1" }] }), /not a Prefab part field/);
  assert.match(invalid({ prefabParts: [{ ...parts()[0], localRotation: { x: 0, y: 0, z: 0, w: 0 } }] }), /quaternion/);
});

test("only Editors that can place a Prefab instance may share one (#1143)", () => {
  const legacy = connection({ connectionId: "legacy", userId: "legacy", supportsPrefabInstanceCreate: false });
  const { authority, session, place } = setup();
  const notNegotiated = setup(legacy).place("legacy-place", {}, legacy);
  assert.equal(notNegotiated.effects[0].message.code, "prefab_instance_create_not_negotiated");

  authority.dispatch({ type: "register_presence", connection: legacy, requestId: "legacy-hello", nowUnixMs: 1_500 });
  const blocked = place("blocked");
  assert.equal(blocked.effects[0].message.type, "hierarchy_conflict");
  assert.equal(blocked.effects[0].message.reason, "hierarchy_prefab_instance_peer_unsupported");
  assert.equal(session.hierarchyObjects.size, 0);
});

test("a retry must name the same asset and parts (#1143)", () => {
  const { place } = setup();
  assert.equal(place().effects.at(-1).message.type, "hierarchy_applied");
  const changed = parts();
  changed[0].name = "Chassis";
  const conflict = place("place", { requestId: "again", prefabParts: changed });
  assert.equal(conflict.effects[0].message.code, "operation_id_conflict");
});

test("the inside of a placed instance follows its asset; the instance itself moves and deletes whole (#1143)", () => {
  const { session, operation, place } = setup();
  place();
  const otherId = id("f");
  operation("other", "create_object", { objectId: otherId, name: "Other", parentObjectId: "", siblingIndex: 1, ...pose() });
  const reason = (result) => result.effects.at(-1).message.reason;
  assert.equal(reason(operation("delete-part", "delete_object", { objectId: id("c") })), "prefab_instance_structure");
  assert.equal(reason(operation("move-part", "reparent_object", {
    objectId: id("b"), parentObjectId: "", siblingIndex: 0, ...pose() })), "prefab_instance_structure");
  assert.equal(reason(operation("reorder-part", "reorder_sibling", { objectId: id("d"), siblingIndex: 0 })),
    "prefab_instance_structure");
  assert.equal(reason(operation("add-inside", "create_object", {
    objectId: id("9"), name: "Added", parentObjectId: id("b"), siblingIndex: 1, ...pose() })), "prefab_instance_structure");
  assert.equal(reason(operation("move-inside", "reparent_object", {
    objectId: otherId, parentObjectId: rootId, siblingIndex: 2, ...pose() })), "prefab_instance_structure");

  const renamed = operation("rename-part", "rename_object", { objectId: id("d"), name: "Headlight" }).effects.at(-1).message;
  assert.equal(renamed.type, "hierarchy_applied", "a name is an ordinary override");
  const moved = operation("move-root", "reparent_object", {
    objectId: rootId, parentObjectId: otherId, siblingIndex: 0, ...pose() }).effects.at(-1).message;
  assert.equal(moved.type, "hierarchy_applied", JSON.stringify(moved));
  const deleted = operation("delete-root", "delete_object", { objectId: rootId }).effects.at(-1).message;
  assert.equal(deleted.type, "hierarchy_applied");
  assert.deepEqual(deleted.deletedObjectIds.toSorted(), [rootId, id("b"), id("c"), id("d")].toSorted());
  assert.equal(session.hierarchyObjects.size, 1);
});
