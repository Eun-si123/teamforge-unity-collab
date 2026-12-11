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
