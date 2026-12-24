import assert from "node:assert/strict";
import { test } from "node:test";
import { cameraFieldOf, validateCamera, validateOptionalCamera } from "../src/camera-settings.mjs";
import { prepareHierarchySeed } from "../src/hierarchy-model.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as defaults } from "../src/policy-profile.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";

const camera = Object.freeze({ projection: "perspective", fieldOfView: 60, orthographicSize: 5, nearClipPlane: 0.3,
  farClipPlane: 1000, clearFlags: "solidColor", backgroundColor: { r: 0.2, g: 0.3, b: 0.5, a: 1 }, depth: 0,
  audioListener: true });

test("a Camera holds only the Inspector values Unity can render again (#1143)", () => {
  assert.equal(validateCamera(camera), null);
  assert.equal(validateCamera({ ...camera, projection: "orthographic", orthographicSize: 0, depth: -100 }), null);
  assert.match(validateCamera({ ...camera, fieldOfView: 0 }), /fieldOfView/);
  assert.match(validateCamera({ ...camera, fieldOfView: 180 }), /fieldOfView/);
  assert.match(validateCamera({ ...camera, nearClipPlane: 0 }), /nearClipPlane/);
  assert.match(validateCamera({ ...camera, farClipPlane: 0.3 }), /farClipPlane/);
  assert.match(validateCamera({ ...camera, farClipPlane: Infinity }), /farClipPlane/);
  assert.match(validateCamera({ ...camera, clearFlags: "color" }), /clearFlags/);
  assert.match(validateCamera({ ...camera, backgroundColor: { r: 1, g: 1, b: 1 } }), /backgroundColor/);
  assert.match(validateCamera({ ...camera, depth: Number.NaN }), /depth/);
  assert.match(validateCamera({ ...camera, audioListener: 1 }), /audioListener/);
  assert.match(validateCamera({ ...camera, viewport: {} }), /not a Camera field/);
  assert.match(validateCamera(null), /object/);
});

test("hasCamera false beside an all-default camera means no Camera, as JsonUtility sends it", () => {
  const empty = { projection: "", fieldOfView: 0, orthographicSize: 0, nearClipPlane: 0, farClipPlane: 0, clearFlags: "",
    backgroundColor: { r: 0, g: 0, b: 0, a: 0 }, depth: 0, audioListener: false };
  assert.equal(validateOptionalCamera({ hasCamera: false, camera: empty }), null);
  assert.deepEqual(cameraFieldOf({ hasCamera: false, camera: empty }), {});
  assert.match(validateOptionalCamera({ hasCamera: true }), /requires a camera/);
  assert.deepEqual(cameraFieldOf({ camera }),
    { hasCamera: true, camera: { ...camera, backgroundColor: { ...camera.backgroundColor } } });
});

const sceneId = "f".repeat(32);
const savedId = `GlobalObjectId_V1-2-${sceneId}-100-0`;
function sessionWith(extra) {
  const session = createSessionState();
  const seeded = prepareHierarchySeed(session, { requestId: "seed", userId: "a", sceneId, baseRevision: 0, objects: [{
    objectId: savedId, name: "Main Camera", parentObjectId: "", siblingIndex: 0,
    localPosition: { x: 0, y: 1, z: -10 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    hasCamera: true, camera,
  }] }, defaults);
  assert.equal(seeded.error, undefined, seeded.reason);
  session.hierarchyObjects = seeded.nextObjects;
  session.hierarchySceneIds.add(sceneId);
  Object.assign(session.hierarchyObjects.get(JSON.stringify([sceneId, savedId])), extra);
  return session;
}

test("a saved Camera keeps its values and changed mark across a durable restart", () => {
  const restored = restoreRealtimeCheckpoint(captureRealtimeCheckpoint(sessionWith({ cameraChanged: true })), defaults);
  const row = restored.hierarchyObjects.get(JSON.stringify([sceneId, savedId]));
  assert.deepEqual(row.camera, camera);
  assert.equal(row.cameraChanged, true);
});

test("a stored invalid Camera or a changed mark without one is refused at restore", () => {
  const checkpoint = structuredClone(captureRealtimeCheckpoint(sessionWith({})));
  const row = checkpoint.hierarchy.objects.find(item => item.objectId === savedId);
  row.camera.farClipPlane = 0.1;
  assert.throws(() => restoreRealtimeCheckpoint(checkpoint, defaults), /invalid object record/);
  delete row.camera;
  delete row.hasCamera;
  row.cameraChanged = true;
  assert.throws(() => restoreRealtimeCheckpoint(checkpoint, defaults), /invalid object record/);
});
