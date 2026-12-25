import assert from "node:assert/strict";
import { test } from "node:test";
import { prepareHierarchySeed } from "../src/hierarchy-model.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as defaults } from "../src/policy-profile.mjs";
import { MATERIALS, MAXIMUM_MATERIAL_SLOTS, validateMaterials } from "../src/renderer-materials.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";

const red = `${"a".repeat(32)}:2100000`;
const embedded = `${"b".repeat(32)}:-5754084590386383431`;
const builtIn = "0000000000000000f000000000000000:10303";
const sceneId = "f".repeat(32);
const savedId = index => `GlobalObjectId_V1-2-${sceneId}-${index}-0`;
const key = index => JSON.stringify([sceneId, savedId(index)]);

function seed(count, config = defaults, materials = [red]) {
  const session = createSessionState();
  const objects = Array.from({ length: count }, (_, index) => ({
    objectId: savedId(index + 1), name: "Wall", parentObjectId: "", siblingIndex: index,
    localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    hasMaterials: true, materials,
  }));
  return { session, prepared: prepareHierarchySeed(session,
    { requestId: "seed", userId: "a", sceneId, baseRevision: 0, objects }, config) };
}

test("Material slots hold only asset references or an empty slot (#1143)", () => {
  for (const slots of [[], [""], [red], [embedded, "", builtIn], Array(MAXIMUM_MATERIAL_SLOTS).fill(red)])
    assert.equal(validateMaterials(slots), null, JSON.stringify(slots).slice(0, 80));
  for (const slots of [null, red, {}, [null], [1], ["Assets/Red.mat"], [red.toUpperCase()], [`${red} `],
    [`${"a".repeat(32)}:0`], ["a".repeat(32)], Array(MAXIMUM_MATERIAL_SLOTS + 1).fill(red)])
    assert.notEqual(validateMaterials(slots), null, JSON.stringify(slots).slice(0, 80));
});

test("hasMaterials false beside an empty array means none are reported, as JsonUtility sends it", () => {
  assert.deepEqual(MATERIALS.fieldOf({ hasMaterials: false, materials: [] }), {});
  assert.deepEqual(MATERIALS.fieldOf({ hasMaterials: true, materials: [] }), { hasMaterials: true, materials: [] });
  assert.match(MATERIALS.validateOptional({ hasMaterials: true }), /requires materials/);
});

test("Materials keep their slots and changed mark across a durable restart", () => {
  const { session, prepared } = seed(1, defaults, [red, "", embedded]);
  assert.equal(prepared.error, undefined, prepared.reason);
  session.hierarchyObjects = prepared.nextObjects;
  session.hierarchySceneIds.add(sceneId);
  session.hierarchyObjects.get(key(1)).materialsChanged = true;
  const checkpoint = structuredClone(captureRealtimeCheckpoint(session));
  const row = restoreRealtimeCheckpoint(checkpoint, defaults).hierarchyObjects.get(key(1));
  assert.deepEqual(row.materials, [red, "", embedded]);
  assert.equal(row.materialsChanged, true);
  checkpoint.hierarchy.objects[0].materials = ["Assets/Red.mat"];
  assert.throws(() => restoreRealtimeCheckpoint(checkpoint, defaults), /invalid object record/);
});

test("a Scene that fits only without its Materials is still shared, without them", () => {
  const roomy = seed(200);
  assert.deepEqual(roomy.prepared.nextObjects.get(key(1)).materials, [red]);
  const size = objects => Buffer.byteLength(JSON.stringify(Array.from(objects.values())));
  const full = size(roomy.prepared.nextObjects);
  const bare = size(new Map(Array.from(roomy.prepared.nextObjects, ([id, { hasMaterials, materials, ...row }]) => [id, row])));
  // Halfway between the two sizes: too small for the Materials, enough without.
  const tight = { ...defaults, maxHierarchyAssembledBytes: 0, maxHierarchySnapshotBytes: Math.round((full + bare) / 2) };
  const { prepared } = seed(200, tight);
  assert.equal(prepared.error, undefined, prepared.reason);
  assert.equal(Object.hasOwn(prepared.nextObjects.get(key(1)), "materials"), false);
  assert.equal(seed(200, { ...tight, maxHierarchySnapshotBytes: Math.round(bare / 2) }).prepared.error,
    "hierarchy_snapshot_size_limit");
});
