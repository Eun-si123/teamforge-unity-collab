import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import {
  hierarchySnapshotAdmissionByteLength,
  hierarchySnapshotMessage,
  setHierarchyRecordTransform,
  snapshotAdmissionByteLength,
  validateHierarchyOperation,
} from "../src/hierarchy-model.mjs";
import {
  captureRealtimeCheckpoint,
  createSessionAuthority,
  makeSessionKey,
  restoreRealtimeCheckpoint,
} from "../src/session-authority.mjs";

// A UI object created or moved to another parent lands at its anchored
// layout, not at a localPosition that depends on the sender's Game view (#1143).
const config = Object.freeze({ ...DEFAULTS });
const panelId = `tf:${"a".repeat(32)}`;
const otherParentId = `tf:${"b".repeat(32)}`;
const key = (objectId) => JSON.stringify(["scene", objectId]);

function connection(overrides = {}) {
  const value = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsRectTransformLayout: true, supportsRectTransformCreate: true, userId: "editor-a", userName: "Editor A", userColor: "#336699",
    projectId: "project-a", sessionId: "session-a", ...overrides,
  };
  value.sessionKey = makeSessionKey(value.projectId, value.sessionId);
  return value;
}

const layout = (x = -120) => ({
  anchoredPosition: { x, y: 40, z: 0 },
  anchorMin: { x: 1, y: 1 }, anchorMax: { x: 1, y: 1 },
  pivot: { x: 0.5, y: 0.5 }, sizeDelta: { x: 240, y: 80 },
});
const pose = () => ({
  localPosition: { x: 840, y: 500, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
});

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
  const create = (operationId, objectId, fields = {}) => operation(operationId, "create_object", {
    objectId, name: "Panel", parentObjectId: "", siblingIndex: 0, ...pose(), ...fields });
  return { authority, session, operation, create };
}

test("a created UI object keeps its layout in the Hierarchy and in its peers' rows (#1143)", () => {
  const { session, create } = setup();
  const applied = create("create", panelId, { hasRectLayout: true, rectLayout: layout() }).effects.at(-1).message;
  assert.equal(applied.type, "hierarchy_applied");
  const row = applied.changedObjects.find((item) => item.objectId === panelId);
  assert.equal(row.hasRectLayout, true);
  assert.deepEqual(row.rectLayout, layout());
  assert.deepEqual(session.hierarchyObjects.get(key(panelId)).rectLayout, layout());
  assert.deepEqual(hierarchySnapshotMessage(session).objects[0].rectLayout, layout());
});

test("a UI layout on a Hierarchy edit needs the capability and the right kind (#1143)", () => {
  const legacy = connection({ supportsRectTransformLayout: false });
  const { session, create } = setup(legacy);
  const refused = create("create", panelId, { hasRectLayout: true, rectLayout: layout() });
  assert.equal(refused.effects[0].message.code, "rect_transform_layout_not_negotiated");
  assert.equal(session.hierarchyObjects.size, 0);

  // Unity always writes the field; a false flag carries nothing.
  const plain = create("create-plain", panelId, { hasRectLayout: false, rectLayout: { bogus: true } });
  assert.equal(plain.effects.at(-1).message.type, "hierarchy_applied");
  assert.equal(Object.hasOwn(session.hierarchyObjects.get(key(panelId)), "rectLayout"), false);

  const base = { requestId: "r", operationId: "o", userId: "u", sceneId: "scene", objectId: panelId, baseRevision: 0 };
  assert.match(validateHierarchyOperation({ ...base, kind: "rename_object", name: "N", rectLayout: layout() }, config),
    /create_object or reparent_object only/);
  assert.match(validateHierarchyOperation({ ...base, kind: "create_object", name: "N", parentObjectId: "", siblingIndex: 0,
    ...pose(), rectLayout: { ...layout(), pivot: { x: 0.5 } } }, config), /pivot\.y/);
});

test("a reparent replaces the layout, a plain reparent clears it, and a retry must match it (#1143)", () => {
  const { authority, session, create, operation } = setup();
  create("parent", otherParentId);
  create("create", panelId, { rectLayout: layout() });
  authority.dispatch({ type: "lock_request", connection: connection(), nowUnixMs: 3_000,
    message: { requestId: "lock", userId: "editor-a", sceneId: "scene", objectId: panelId } });

  const move = { objectId: panelId, parentObjectId: otherParentId, siblingIndex: 0, ...pose(), rectLayout: layout(30) };
  const moved = operation("move", "reparent_object", move).effects.at(-1).message;
  assert.equal(moved.type, "hierarchy_applied");
  assert.deepEqual(moved.changedObjects.find((item) => item.objectId === panelId).rectLayout, layout(30));

  const changedRetry = operation("move", "reparent_object", { ...move, requestId: "again", rectLayout: layout(31) });
  assert.equal(changedRetry.effects[0].message.code, "operation_id_conflict", "the layout is part of the operation");

  const back = operation("back", "reparent_object", { objectId: panelId, parentObjectId: "", siblingIndex: 1, ...pose() })
    .effects.at(-1).message;
  assert.equal(back.type, "hierarchy_applied");
  assert.equal(Object.hasOwn(session.hierarchyObjects.get(key(panelId)), "rectLayout"), false,
    "a pose without a layout leaves no stale anchors behind");
});

test("a UI move keeps the Hierarchy row and the retained Transform in step through a reparent and a restart (#1143)", () => {
  const editor = connection();
  const { authority, session, create, operation } = setup(editor);
  create("parent", otherParentId);
  create("create", panelId, { rectLayout: layout() });
  authority.dispatch({ type: "lock_request", connection: editor, nowUnixMs: 3_000,
    message: { requestId: "lock", userId: editor.userId, sceneId: "scene", objectId: panelId } });
  const update = authority.dispatch({ type: "transform_update", connection: editor, nowUnixMs: 3_500,
    message: { requestId: "drag", operationId: "drag", userId: editor.userId, sceneId: "scene", objectId: panelId,
      baseRevision: session.revision, ...pose(), hasRectLayout: true, rectLayout: layout(10) } });
  assert.equal(update.effects.at(-1).message.type, "transform_applied");
  assert.deepEqual(session.hierarchyObjects.get(key(panelId)).rectLayout, layout(10));

  operation("move", "reparent_object", { objectId: panelId, parentObjectId: otherParentId, siblingIndex: 0, ...pose(),
    rectLayout: layout(20) });
  assert.deepEqual(session.transforms.get(key(panelId)).rectLayout, layout(20),
    "a late joiner's Transform snapshot places the object at its new layout");

  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  assert.deepEqual(restored.hierarchyObjects.get(key(panelId)).rectLayout, layout(20));
  assert.deepEqual(restored.transforms.get(key(panelId)).rectLayout, layout(20));

  const broken = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  broken.hierarchy.objects.find((row) => row.objectId === panelId).rectLayout.sizeDelta.x = "wide";
  assert.throws(() => restoreRealtimeCheckpoint(broken, config), /invalid object record/);
});

test("a repeated seed of a Scene whose UI object gained a layout is still the same Scene (#1143)", () => {
  const editor = connection();
  const authority = createSessionAuthority(config);
  authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: 1_000 });
  const session = authority.sessions.get(editor.sessionKey);
  const seed = (requestId) => authority.dispatch({ type: "hierarchy_seed", connection: editor, nowUnixMs: 2_000,
    message: { requestId, userId: editor.userId, sceneId: "scene", baseRevision: session.revision,
      objects: [{ objectId: "saved-panel", name: "Panel", parentObjectId: "", siblingIndex: 0, ...pose() }] } });
  assert.equal(seed("seed").effects[0].message.type, "hierarchy_seed_accepted");
  setHierarchyRecordTransform(session, session.hierarchyObjects.get(key("saved-panel")), { ...pose(), rectLayout: layout() });
  assert.equal(seed("seed-again").effects[0].message.type, "hierarchy_seed_accepted");
});

test("the remembered Hierarchy length follows a layout gained, changed and dropped (#1143)", () => {
  const { session, create } = setup();
  create("create", panelId);
  const measured = () => snapshotAdmissionByteLength(hierarchySnapshotMessage(session));
  assert.equal(hierarchySnapshotAdmissionByteLength(session), measured());
  const record = session.hierarchyObjects.get(key(panelId));
  for (const transform of [{ ...pose(), rectLayout: layout() }, { ...pose(), rectLayout: layout(123456.5) }, pose()]) {
    setHierarchyRecordTransform(session, record, transform);
    assert.equal(hierarchySnapshotAdmissionByteLength(session), measured());
  }
});
