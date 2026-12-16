import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import { requestedHelloCapabilities } from "../src/hello-negotiation.mjs";
import { validateOptionalRectLayout, validateRectLayout } from "../src/rect-transform-layout.mjs";
import {
  captureRealtimeCheckpoint,
  createSessionAuthority,
  makeSessionKey,
  restoreRealtimeCheckpoint,
} from "../src/session-authority.mjs";

const config = Object.freeze({ ...DEFAULTS });

function connection(overrides = {}) {
  const value = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true,
    supportsHierarchySync: false, userId: "editor-a", userName: "Editor A", userColor: "#336699",
    projectId: "project-a", sessionId: "session-a", ...overrides,
  };
  value.sessionKey = makeSessionKey(value.projectId, value.sessionId);
  return value;
}

const layout = () => ({
  anchoredPosition: { x: -120, y: 40, z: 0 },
  anchorMin: { x: 1, y: 1 }, anchorMax: { x: 1, y: 1 },
  pivot: { x: 0.5, y: 0.5 }, sizeDelta: { x: 240, y: 80 },
});

function move(editor, overrides = {}) {
  return {
    requestId: "move", operationId: "move-1", userId: editor.userId, sceneId: "scene", objectId: "panel",
    baseRevision: 0, localPosition: { x: 840, y: 500, z: 0 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    rectLayout: layout(), ...overrides,
  };
}

function joinAndLock(authority, editor) {
  authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: 1_000 });
  authority.dispatch({ type: "lock_request", connection: editor, nowUnixMs: 2_000,
    message: { requestId: "lock", userId: editor.userId, sceneId: "scene", objectId: "panel" } });
}

test("a hello asks for UI layout only with an exact true (#1143)", () => {
  assert.equal(requestedHelloCapabilities({ supportsRectTransformLayout: true }).supportsRectTransformLayout, true);
  assert.equal(requestedHelloCapabilities({ supportsRectTransformLayout: "true" }).supportsRectTransformLayout, false);
});

test("a UI layout carries exactly its five finite fields (#1143)", () => {
  assert.equal(validateRectLayout(layout()), null);
  assert.match(validateRectLayout({ ...layout(), offsetMin: { x: 0, y: 0 } }), /offsetMin is not/);
  assert.match(validateRectLayout({ ...layout(), pivot: { x: 0.5 } }), /pivot\.y/);
  assert.match(validateRectLayout({ ...layout(), sizeDelta: { x: 1, y: 1, z: 1 } }), /sizeDelta must be/);
  assert.match(validateRectLayout({ ...layout(), anchorMin: { x: Number.NaN, y: 0 } }), /anchorMin\.x/);
  assert.match(validateRectLayout({ ...layout(), anchoredPosition: { x: 0, y: 0 } }), /anchoredPosition\.z/);
  assert.match(validateRectLayout(null), /must be an object/);
  assert.equal(validateOptionalRectLayout({}), null);
  assert.equal(validateOptionalRectLayout({ hasRectLayout: false }), null);
  assert.equal(validateOptionalRectLayout({ hasRectLayout: true, rectLayout: layout() }), null);
  assert.match(validateOptionalRectLayout({ hasRectLayout: true }), /requires a rectLayout/);
  assert.equal(validateOptionalRectLayout({ hasRectLayout: false, rectLayout: { bogus: true } }), null,
    "a false flag means the zero-filled rectLayout Unity always writes carries nothing");
  assert.match(validateOptionalRectLayout({ hasRectLayout: 1, rectLayout: layout() }), /hasRectLayout must be/);
});

test("an Editor without the capability cannot send a UI layout (#1143)", () => {
  const authority = createSessionAuthority(config);
  const editor = connection();
  joinAndLock(authority, editor);
  const result = authority.dispatch({ type: "transform_update", connection: editor, message: move(editor), nowUnixMs: 3_000 });
  assert.equal(result.effects[0].message.code, "rect_transform_layout_not_negotiated");
  assert.equal(authority.sessions.get(editor.sessionKey).revision, 0);
});

test("a malformed UI layout is refused before any state changes (#1143)", () => {
  const authority = createSessionAuthority(config);
  const editor = connection({ supportsRectTransformLayout: true });
  joinAndLock(authority, editor);
  const result = authority.dispatch({ type: "transform_update", connection: editor, nowUnixMs: 3_000,
    message: move(editor, { rectLayout: { ...layout(), sizeDelta: { x: Infinity, y: 0 } } }) });
  assert.equal(result.effects[0].message.code, "invalid_transform");
  assert.equal(authority.sessions.get(editor.sessionKey).transforms.size, 0);
});

test("a UI layout is shared, replayed, snapshotted and kept across a durable restart (#1143)", () => {
  const authority = createSessionAuthority(config);
  const editor = connection({ supportsRectTransformLayout: true });
  joinAndLock(authority, editor);
  const applied = authority.dispatch({ type: "transform_update", connection: editor, message: move(editor), nowUnixMs: 3_000 })
    .effects.at(-1).message;
  assert.equal(applied.type, "transform_applied");
  assert.deepEqual(applied.rectLayout, layout());
  assert.equal(applied.hasRectLayout, true, "Unity's JsonUtility needs a presence flag");

  const replay = authority.dispatch({ type: "transform_update", connection: editor, nowUnixMs: 4_000,
    message: { ...move(editor), requestId: "retry" } }).effects[0].message;
  assert.deepEqual(replay.rectLayout, layout());
  const changedLayout = authority.dispatch({ type: "transform_update", connection: editor, nowUnixMs: 4_000,
    message: move(editor, { requestId: "other", rectLayout: { ...layout(), sizeDelta: { x: 1, y: 1 } } }) }).effects[0].message;
  assert.equal(changedLayout.code, "operation_id_conflict", "the layout is part of the operation's identity");

  const session = authority.sessions.get(editor.sessionKey);
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  assert.deepEqual(restored.transforms.values().next().value.rectLayout, layout());
});

test("an Editor's move with hasRectLayout false is an ordinary move, also without the capability (#1143)", () => {
  const authority = createSessionAuthority(config);
  const editor = connection();
  joinAndLock(authority, editor);
  const applied = authority.dispatch({ type: "transform_update", connection: editor, nowUnixMs: 3_000,
    message: move(editor, { hasRectLayout: false }) }).effects.at(-1).message;
  assert.equal(applied.type, "transform_applied");
  assert.equal(Object.hasOwn(applied, "rectLayout"), false);
  assert.equal(Object.hasOwn(applied, "hasRectLayout"), false);
});

test("a later move without a UI layout leaves no stale layout behind (#1143)", () => {
  const authority = createSessionAuthority(config);
  const capable = connection({ supportsRectTransformLayout: true });
  joinAndLock(authority, capable);
  authority.dispatch({ type: "transform_update", connection: capable, message: move(capable), nowUnixMs: 3_000 });
  const plain = move(capable, { operationId: "move-2", baseRevision: 1 });
  delete plain.rectLayout;
  const applied = authority.dispatch({ type: "transform_update", connection: capable, message: plain, nowUnixMs: 4_000 })
    .effects.at(-1).message;
  assert.equal(applied.type, "transform_applied");
  assert.equal(Object.hasOwn(applied, "rectLayout"), false);
  assert.equal(Object.hasOwn(applied, "hasRectLayout"), false);
  const session = authority.sessions.get(capable.sessionKey);
  assert.equal(Object.hasOwn(session.transforms.values().next().value, "rectLayout"), false);
});
