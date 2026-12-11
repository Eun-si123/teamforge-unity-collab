export const unityText = (position = "0", y = "0", name = "Cube", enabled = "1") => [
  "%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:",
  "--- !u!1 &9223372036854775807", "GameObject:",
  "  m_ObjectHideFlags: 0",
  "  m_Component:", "  - component: {fileID: 9223372036854775806}",
  "  m_Name: " + name, "  m_IsActive: " + enabled,
  "--- !u!4 &9223372036854775806", "Transform:",
  "  m_GameObject: {fileID: 9223372036854775807}",
  "  serializedVersion: 2",
  "  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}",
  "  m_LocalPosition: {x: " + position + ", y: " + y + ", z: 0}",
  "  m_LocalScale: {x: 1, y: 1, z: 1}",
  "  m_Children: []", "  m_Father: {fileID: 0}", "",
].join("\n");

// Ordinary object graph with explicit SceneRoots. IDs are strings so
// fixtures also exercise exact identity rather than JS numeric coercion.
export function objectText(id, transform, name, { parent = "0", children = [], components = [], position = "0" } = {}) {
  return [
    "--- !u!1 &" + id, "GameObject:", "  m_Component:", ...[transform,...components].map(ref => "  - component: {fileID: " + ref + "}"),
    "  m_Name: " + name, "  m_IsActive: 1",
    "--- !u!4 &" + transform, "Transform:", "  m_GameObject: {fileID: " + id + "}", "  serializedVersion: 2",
    "  m_LocalPosition: {x: " + position + ", y: 0, z: 0}", "  m_LocalScale: {x: 1, y: 1, z: 1}",
    ...(children.length ? ["  m_Children:", ...children.map(ref => "  - {fileID: " + ref + "}")] : ["  m_Children: []"]),
    "  m_Father: {fileID: " + parent + "}", "",
  ].join("\n");
}
export const sceneGraphText = (objects, roots) =>
  "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + objects.join("") +
  "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n" +
  (roots.length ? "  m_Roots:\n" + roots.map(ref => "  - {fileID: " + ref + "}\n").join("") : "  m_Roots: []\n");
