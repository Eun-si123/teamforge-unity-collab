import assert from "node:assert/strict";
import test from "node:test";
import { inspectSerializedColliderSceneValues } from "../src/serialized-collider-scene.mjs";

// Saved Unity 6 text Scenes as the Editor writes them: every Cube is a
// GameObject, Transform, MeshFilter and MeshRenderer, about 90 lines and
// 2.5 KiB, or about 110 lines with a BoxCollider. Signed Collider admission
// reads the whole saved Scene, so the Scene's size, not only its Collider
// count, decides whether a team can use Collider collaboration in it (#1143).
const sceneGuid = "5f0c4d2e8a1b4c6d9e7f00112233aabb";
const gid = n => `GlobalObjectId_V1-2-${sceneGuid}-${n}-0`;
const boxType = "UnityEngine.BoxCollider";
const unityObject = "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n" +
  "  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";

const sceneSettings = [
  "--- !u!29 &1\nOcclusionCullingSettings:\n  m_ObjectHideFlags: 0\n  serializedVersion: 2\n" +
    "  m_OcclusionBakeSettings:\n    smallestOccluder: 5\n    smallestHole: 0.25\n" +
    "    backfaceThreshold: 100\n  m_SceneGUID: 00000000000000000000000000000000\n" +
    "  m_OcclusionCullingData: {fileID: 0}\n",
  "--- !u!104 &2\nRenderSettings:\n  m_ObjectHideFlags: 0\n  serializedVersion: 10\n" +
    "  m_Fog: 0\n  m_FogColor: {r: 0.5, g: 0.5, b: 0.5, a: 1}\n  m_AmbientMode: 0\n" +
    "  m_SkyboxMaterial: {fileID: 10304, guid: 0000000000000000f000000000000000, type: 0}\n",
].join("");

function cube(index, withCollider) {
  const base = 1_000_000_000 + index * 10;
  const [go, transform, filter, renderer, collider] = [0, 1, 2, 3, 4].map(n => base + n);
  const components = [transform, filter, renderer, ...(withCollider ? [collider] : [])]
    .map(id => `  - component: {fileID: ${id}}\n`).join("");
  return `--- !u!1 &${go}\nGameObject:\n${unityObject}  serializedVersion: 6\n` +
    `  m_Component:\n${components}  m_Layer: 0\n  m_Name: Cube (${index})\n` +
    "  m_TagString: Untagged\n  m_Icon: {fileID: 0}\n  m_NavMeshLayer: 0\n" +
    "  m_StaticEditorFlags: 0\n  m_IsActive: 1\n" +
    (withCollider
      ? `--- !u!65 &${collider}\nBoxCollider:\n${unityObject}  m_GameObject: {fileID: ${go}}\n` +
        "  m_Material: {fileID: 0}\n  m_IncludeLayers:\n    serializedVersion: 2\n    m_Bits: 0\n" +
        "  m_ExcludeLayers:\n    serializedVersion: 2\n    m_Bits: 0\n" +
        "  m_LayerOverridePriority: 0\n  m_IsTrigger: 0\n  m_ProvidesContacts: 0\n" +
        "  m_Enabled: 1\n  serializedVersion: 3\n  m_Size: {x: 1, y: 1, z: 1}\n" +
        "  m_Center: {x: 0, y: 0, z: 0}\n"
      : "") +
    `--- !u!23 &${renderer}\nMeshRenderer:\n${unityObject}  m_GameObject: {fileID: ${go}}\n` +
    "  m_Enabled: 1\n  m_CastShadows: 1\n  m_ReceiveShadows: 1\n  m_DynamicOccludee: 1\n" +
    "  m_StaticShadowCaster: 0\n  m_MotionVectors: 1\n  m_LightProbeUsage: 1\n" +
    "  m_ReflectionProbeUsage: 1\n  m_RayTracingMode: 2\n  m_RayTraceProcedural: 0\n" +
    "  m_RayTracingAccelStructBuildFlagsOverride: 0\n  m_RayTracingAccelStructBuildFlags: 1\n" +
    "  m_SmallMeshCulling: 1\n  m_ForceMeshLod: -1\n  m_MeshLodSelectionBias: 0\n" +
    "  m_RenderingLayerMask: 1\n  m_RendererPriority: 0\n  m_Materials:\n" +
    "  - {fileID: 2100000, guid: 31321ba15b8f8eb4c954353edc038b1d, type: 2}\n" +
    "  m_StaticBatchInfo:\n    firstSubMesh: 0\n    subMeshCount: 0\n" +
    "  m_StaticBatchRoot: {fileID: 0}\n  m_ProbeAnchor: {fileID: 0}\n" +
    "  m_LightProbeVolumeOverride: {fileID: 0}\n  m_ScaleInLightmap: 1\n  m_ReceiveGI: 1\n" +
    "  m_PreserveUVs: 0\n  m_IgnoreNormalsForChartDetection: 0\n  m_ImportantGI: 0\n" +
    "  m_StitchLightmapSeams: 1\n  m_SelectedEditorRenderState: 3\n  m_MinimumChartSize: 4\n" +
    "  m_AutoUVMaxDistance: 0.5\n  m_AutoUVMaxAngle: 89\n  m_LightmapParameters: {fileID: 0}\n" +
    "  m_GlobalIlluminationMeshLod: 0\n  m_SortingLayerID: 0\n  m_SortingLayer: 0\n" +
    "  m_SortingOrder: 0\n  m_MaskInteraction: 0\n  m_AdditionalVertexStreams: {fileID: 0}\n" +
    `--- !u!33 &${filter}\nMeshFilter:\n${unityObject}  m_GameObject: {fileID: ${go}}\n` +
    "  m_Mesh: {fileID: 10202, guid: 0000000000000000e000000000000000, type: 0}\n" +
    `--- !u!4 &${transform}\nTransform:\n${unityObject}  m_GameObject: {fileID: ${go}}\n` +
    "  serializedVersion: 2\n  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}\n" +
    `  m_LocalPosition: {x: ${index % 64}, y: 0, z: ${Math.floor(index / 64)}}\n` +
    "  m_LocalScale: {x: 1, y: 1, z: 1}\n  m_ConstrainProportionsScale: 0\n" +
    "  m_Children: []\n  m_Father: {fileID: 0}\n  m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}\n";
}

function level(objects, colliders, newline = "\n") {
  const text = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + sceneSettings +
    Array.from({ length: objects }, (_, i) => cube(i, i < colliders)).join("");
  const records = Array.from({ length: colliders }, (_, i) => ({
    objectId: gid(1_000_000_000 + i * 10), componentId: gid(1_000_000_000 + i * 10 + 4),
    typeName: boxType,
  }));
  return {
    sceneGuid,
    sceneBytes: Buffer.from(newline === "\n" ? text : text.replaceAll("\n", newline)),
    identityBaseline: { records },
    propertySnapshot: { properties: records.flatMap(row => [
      { ...row, propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
      { ...row, propertyPath: "m_Center", valueKind: "vector3", value: { x: 0, y: 0, z: 0 } },
      { ...row, propertyPath: "m_Size", valueKind: "vector3", value: { x: 1, y: 1, z: 1 } },
    ]) },
  };
}

const admitted = "signed_text_scene_colliders_equal_to_publisher_observation_offline";

test("a saved Scene of 4,096 rendered Cubes with 512 BoxColliders passes signed Collider admission (#1143)", () => {
  // 4,096 is the Unity Editor's Scene inventory limit for Collider
  // collaboration, and 512 is the Collider limit.
  const input = level(4_096, 512);
  let lines = 1;
  for (const byte of input.sceneBytes) if (byte === 10) lines++;
  assert.ok(lines > 131_072, `the realistic Scene has ${lines} lines`);
  assert.ok(input.sceneBytes.length < 16 * 1024 * 1024, `${input.sceneBytes.length} bytes`);

  const result = inspectSerializedColliderSceneValues(input);
  assert.equal(result.status, admitted, result.reason);
  assert.equal(result.componentCount, 512);
  assert.equal(result.propertyCount, 1_536);
  assert.equal(result.savedOwnerIds.length, 4_096);
});

test("a saved Scene with Windows line endings is read the same as one with Unix line endings", () => {
  // A Scene checked out with Git's autocrlf has CRLF endings. The Unity
  // Editor witness reads it with StringReader.ReadLine, which strips them.
  for (const newline of ["\n", "\r\n"]) {
    const result = inspectSerializedColliderSceneValues(level(3, 2, newline));
    assert.equal(result.status, admitted, `${JSON.stringify(newline)}: ${result.reason}`);
    assert.equal(result.savedOwnerIds.length, 3);
  }
  // A changed Collider value is still caught through CRLF endings.
  const changed = level(3, 2, "\r\n");
  changed.propertySnapshot.properties[2] = {
    ...changed.propertySnapshot.properties[2], value: { x: 2, y: 1, z: 1 },
  };
  assert.equal(inspectSerializedColliderSceneValues(changed).error,
    "wp6_serialized_collider_values_mismatch");
});
