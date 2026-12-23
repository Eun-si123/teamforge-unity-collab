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

export const prefabGuid = "8".repeat(32);
export const prefabSource = () => "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+
  objectText("10","11","Root",{children:["21"],components:["12"]})+
  "--- !u!114 &12\nMonoBehaviour:\n  m_GameObject: {fileID: 10}\n  minAngle: 0\n  maxAngle: 10\n"+
  objectText("20","21","Child",{parent:"11"});
export const overrideRow = (target,property,value,ref="{fileID: 0}",guid=prefabGuid) => [
  "    - target: {fileID: "+target+", guid: "+guid+", type: 3}",
  "      propertyPath: "+property,
  "      value:"+(value===""?"":" "+value),
  "      objectReference: "+ref,
].join("\n");
export function instanceScene(rows,{id="100",guid=prefabGuid,tail=null,parent="0",stripped=true}={}) {
  return ["%YAML 1.1","%TAG !u! tag:unity3d.com,2011:",
    "--- !u!1001 &"+id,"PrefabInstance:","  m_ObjectHideFlags: 0","  serializedVersion: 2",
    "  m_Modification:","    serializedVersion: 3","    m_TransformParent: {fileID: "+parent+"}",
    ...(rows.length?["    m_Modifications:",...rows]:["    m_Modifications: []"]),
    ...(tail??["    m_RemovedComponents: []","    m_RemovedGameObjects: []","    m_AddedGameObjects: []","    m_AddedComponents: []"]),
    "  m_SourcePrefab: {fileID: 100100000, guid: "+guid+", type: 3}",
    ...(stripped?["--- !u!4 &101 stripped","Transform:",
      "  m_CorrespondingSourceObject: {fileID: 11, guid: "+guid+", type: 3}",
      "  m_PrefabInstance: {fileID: "+id+"}","  m_PrefabAsset: {fileID: 0}"]:[]),
    "--- !u!1660057539 &9223372036854775807","SceneRoots:","  m_Roots:",
    "  - {fileID: "+(stripped?"101":id)+"}","",
  ].join("\n");
}

// An ordinary saved GameObject with a native (not Prefab-owned) Collider.
export function colliderScene(type="Box", center="0", extent="1") {
  const binding=["m_CorrespondingSourceObject","m_PrefabInstance","m_PrefabAsset"]
    .map(key=>"  "+key+": {fileID: 0}\n").join("");
  const actor=objectText("10","11","Hitbox",{components:["12"]})
    .replace("GameObject:\n","GameObject:\n"+binding).replace("Transform:\n","Transform:\n"+binding);
  const collider="--- !u!"+(type==="Box"?"65":"135")+" &12\n"+type+"Collider:\n"+binding+
    "  m_GameObject: {fileID: 10}\n  m_IsTrigger: 0\n  m_Enabled: 1\n  serializedVersion: 3\n"+
    "  m_Center: {x: "+center+", y: 0, z: 0}\n"+
    (type==="Box"?"  m_Size: {x: "+extent+", y: 2, z: 3}":"  m_Radius: "+extent)+"\n";
  return sceneGraphText([actor,collider],["11"]);
}

// Direct native Prefab source; a SceneRoots document is not part of the asset.
export const colliderPrefab = type => colliderScene(type).split("--- !u!1660057539")[0];

export function pointLightScene(enabled="1", intensity="1.5") {
  const binding=["m_CorrespondingSourceObject","m_PrefabInstance","m_PrefabAsset"]
    .map(key=>"  "+key+": {fileID: 0}\n").join("");
  const actor=objectText("10","11","Lamp",{components:["12"]})
    .replace("GameObject:\n","GameObject:\n"+binding);
  const light="--- !u!108 &12\nLight:\n"+binding+
    "  m_GameObject: {fileID: 10}\n  m_Enabled: "+enabled+"\n  serializedVersion: 11\n"+
    "  m_Type: 2\n  m_Intensity: "+intensity+"\n  m_Range: 10\n";
  return sceneGraphText([actor,light],["11"]);
}

// Native Camera serializes projection settings with legacy spaced root keys.
export function withSpectatorCamera(scene) {
  const actor=objectText("20","21","Main Camera",{components:["22"]});
  const camera="--- !u!20 &22\nCamera:\n  m_GameObject: {fileID: 20}\n  near clip plane: 0.3\n  far clip plane: 1000\n  field of view: 60\n  orthographic size: 5\n";
  return scene.replace("--- !u!1660057539",actor+camera+"--- !u!1660057539")
    .replace("  m_Roots:\n","  m_Roots:\n  - {fileID: 21}\n");
}

// Same-name ordinary scene cameras with different stable component IDs.
export function orthoCameraScene(enabled="1",size="5") {
  const binding=["m_CorrespondingSourceObject","m_PrefabInstance","m_PrefabAsset"]
    .map(k=>"  "+k+": {fileID: 0}\n").join("");
  const camera=(go,tr,id,on,zoom)=>objectText(go,tr,"View",{components:[id]})
    .replace("GameObject:\n","GameObject:\n"+binding)+
    "--- !u!20 &"+id+"\nCamera:\n"+binding+"  m_GameObject: {fileID: "+go+"}\n"+
    "  m_Enabled: "+on+"\n  serializedVersion: 2\n  near clip plane: 0.3\n  far clip plane: 1000\n"+
    "  field of view: 60\n  orthographic: 1\n  orthographic size: "+zoom+"\n";
  return sceneGraphText([camera("20","21","22",enabled,size),camera("30","31","32","1","5")],["21","31"]);
}
