import assert from "node:assert/strict";
import { test } from "node:test";
import { lightFieldOf, validateLight, validateOptionalLight } from "../src/light-settings.mjs";
import { prepareHierarchySeed } from "../src/hierarchy-model.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as defaults } from "../src/policy-profile.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";

const light = Object.freeze({ type: "spot", color: { r: 1, g: 1, b: 1 }, intensity: 2.5, range: 12,
  spotAngle: 45, shadows: "hard", mode: "realtime" });

test("a Light holds only the Inspector values Unity can build again (#1143)", () => {
  assert.equal(validateLight(light), null);
  assert.equal(validateLight({ ...light, type: "directional", spotAngle: 30 }), null);
  assert.match(validateLight({ ...light, intensity: -1 }), /intensity/);
  assert.match(validateLight({ ...light, intensity: Infinity }), /intensity/);
  assert.match(validateLight({ ...light, range: Number.NaN }), /range/);
  assert.match(validateLight({ ...light, spotAngle: 180 }), /spotAngle/);
  assert.match(validateLight({ ...light, color: { r: 1, g: 1 } }), /color/);
  assert.match(validateLight({ ...light, color: { r: 1, g: 1, b: 1, a: 1 } }), /color/);
  assert.match(validateLight({ ...light, shadows: "very soft" }), /shadows/);
  assert.match(validateLight({ ...light, mode: "auto" }), /mode/);
  assert.match(validateLight({ ...light, type: "area" }), /type/);
  assert.match(validateLight([]), /object/);
});

test("hasLight false beside an all-default light means no Light, as JsonUtility sends it", () => {
  const empty = { type: "", color: { r: 0, g: 0, b: 0 }, intensity: 0, range: 0, spotAngle: 0, shadows: "", mode: "" };
  assert.equal(validateOptionalLight({ hasLight: false, light: empty }), null);
  assert.deepEqual(lightFieldOf({ hasLight: false, light: empty }), {});
  assert.match(validateOptionalLight({ hasLight: true }), /requires a light/);
  assert.match(validateOptionalLight({ hasLight: "yes", light }), /boolean/);
  assert.deepEqual(lightFieldOf({ light }), { hasLight: true, light: { ...light, color: { ...light.color } } });
});

const sceneId = "e".repeat(32);
function sessionWith(row) {
  const session = createSessionState();
  const seeded = prepareHierarchySeed(session, { requestId: "seed", userId: "a", sceneId, baseRevision: 0, objects: [{
    objectId: `GlobalObjectId_V1-2-${sceneId}-100-0`, name: "Root", parentObjectId: "", siblingIndex: 0,
    localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  }] }, defaults);
  assert.equal(seeded.error, undefined, seeded.reason);
  session.hierarchyObjects = seeded.nextObjects;
  session.hierarchySceneIds.add(sceneId);
  session.revision = 2;
  session.hierarchyObjects.set(JSON.stringify([sceneId, row.objectId]), {
    sceneId, name: "Spot Light", parentObjectId: "", siblingIndex: 1,
    localPosition: { x: 0, y: 3, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    createdRevision: 2, hierarchyRevision: 2, ...row,
  });
  return session;
}

test("a Light created in the Session survives a durable checkpoint and restart", () => {
  const session = sessionWith({ objectId: `tf:${"a".repeat(32)}`, hasLight: true, light });
  const restored = restoreRealtimeCheckpoint(captureRealtimeCheckpoint(session), defaults);
  const row = restored.hierarchyObjects.get(JSON.stringify([sceneId, `tf:${"a".repeat(32)}`]));
  assert.deepEqual(row.light, light);
});

test("a saved Scene Light keeps its shared values and changed mark across a restart", () => {
  const objectId = `GlobalObjectId_V1-2-${sceneId}-200-0`;
  const session = sessionWith({ objectId, hasLight: true, light, lightChanged: true });
  const restored = restoreRealtimeCheckpoint(captureRealtimeCheckpoint(session), defaults);
  const row = restored.hierarchyObjects.get(JSON.stringify([sceneId, objectId]));
  assert.deepEqual(row.light, light);
  assert.equal(row.lightChanged, true);
});

test("a stored changed mark without Light values is refused at restore", () => {
  const session = sessionWith({ objectId: `GlobalObjectId_V1-2-${sceneId}-200-0` });
  const checkpoint = structuredClone(captureRealtimeCheckpoint(session));
  const stored = JSON.stringify(checkpoint).includes('"lightChanged"');
  assert.equal(stored, false);
  checkpoint.hierarchy.objects[0].lightChanged = true;
  assert.throws(() => restoreRealtimeCheckpoint(checkpoint, defaults), /invalid object record/);
});
