import assert from "node:assert/strict";
import test from "node:test";
import { inspectSerializedColliderSceneValues } from "../src/serialized-collider-scene.mjs";
import { COLLIDER_VALUE_LIMIT } from "../src/component-collider-contract.mjs";

const sceneGuid = "c".repeat(32);
const gid = n => `GlobalObjectId_V1-2-${sceneGuid}-${n}-0`;
const boxType = "UnityEngine.BoxCollider";
const prefabFields = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";
const text = v => `{x: ${v.x}, y: ${v.y}, z: ${v.z}}`;

function inspect(center, size) {
  const identity = { objectId: gid(10), componentId: gid(20), typeName: boxType };
  return inspectSerializedColliderSceneValues({
    sceneGuid,
    sceneBytes: Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
      `--- !u!1 &10\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 20}\n` +
      `--- !u!65 &20\nBoxCollider:\n${prefabFields}  m_GameObject: {fileID: 10}\n  m_IsTrigger: 0\n` +
      `  m_Center: ${text(center)}\n  m_Size: ${text(size)}\n`),
    identityBaseline: { records: [identity] },
    propertySnapshot: { properties: [
      { ...identity, propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
      { ...identity, propertyPath: "m_Center", valueKind: "vector3", value: center },
      { ...identity, propertyPath: "m_Size", valueKind: "vector3", value: size },
    ] },
  });
}

test("signed Scene comparison admits ordinary large level Colliders up to Unity's precision limit", () => {
  // A 500-unit floor is normal level geometry, not an invalid Scene.
  const floor = inspect({ x: -250, y: 0.5, z: 0 }, { x: 500, y: 1, z: COLLIDER_VALUE_LIMIT });
  assert.equal(floor.status, "signed_text_scene_colliders_equal_to_publisher_observation_offline", floor.reason);
  assert.equal(floor.componentCount, 1);
});

test("signed Scene comparison refuses Collider values past Unity's 100,000-unit precision limit", () => {
  for (const [center, size] of [
    [{ x: 0, y: 0, z: 0 }, { x: 1, y: COLLIDER_VALUE_LIMIT + 1, z: 1 }],
    [{ x: -(COLLIDER_VALUE_LIMIT + 1), y: 0, z: 0 }, { x: 1, y: 1, z: 1 }],
    [{ x: 0, y: 0, z: 0 }, { x: -0.5, y: 1, z: 1 }],
  ]) assert.equal(inspect(center, size).error, "wp6_serialized_collider_values_mismatch");
});

function inspectCapsule(saved, signed) {
  const identity = { objectId: gid(10), componentId: gid(20), typeName: "UnityEngine.CapsuleCollider" };
  return inspectSerializedColliderSceneValues({
    sceneGuid,
    sceneBytes: Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
      `--- !u!1 &10\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 20}\n` +
      `--- !u!136 &20\nCapsuleCollider:\n${prefabFields}  m_GameObject: {fileID: 10}\n  m_IsTrigger: 0\n` +
      `  m_Radius: ${saved.radius}\n  m_Height: ${saved.height}\n  m_Direction: ${saved.direction}\n` +
      "  m_Center: {x: 0, y: 0, z: 0}\n"),
    identityBaseline: { records: [identity] },
    propertySnapshot: { properties: [
      { ...identity, propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
      { ...identity, propertyPath: "m_Center", valueKind: "vector3", value: { x: 0, y: 0, z: 0 } },
      { ...identity, propertyPath: "m_Radius", valueKind: "float", value: signed.radius },
      { ...identity, propertyPath: "m_Height", valueKind: "float", value: signed.height },
      { ...identity, propertyPath: "m_Direction", valueKind: "int32", value: signed.direction },
    ] },
  });
}

test("signed Scene comparison admits a CapsuleCollider only when radius, height and axis all match (#1143)", () => {
  const unityCapsule = { radius: 0.5, height: 2, direction: 1 };
  const equal = inspectCapsule(unityCapsule, unityCapsule);
  assert.equal(equal.status, "signed_text_scene_colliders_equal_to_publisher_observation_offline", equal.reason);
  assert.equal(equal.componentCount, 1);
  for (const signed of [{ ...unityCapsule, radius: 0.75 }, { ...unityCapsule, height: 3 }, { ...unityCapsule, direction: 2 }])
    assert.equal(inspectCapsule(unityCapsule, signed).error, "wp6_serialized_collider_values_mismatch", JSON.stringify(signed));
  assert.equal(inspectCapsule({ ...unityCapsule, direction: 3 }, { ...unityCapsule, direction: 3 }).error,
    "wp6_serialized_collider_values_mismatch", "Unity has no fourth capsule axis.");
});
