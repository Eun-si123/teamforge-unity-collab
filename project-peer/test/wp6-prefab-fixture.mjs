const sceneGuid = "a".repeat(32), guid = "b".repeat(32);
const scenePath = "Assets/Stage.unity", source = "Assets/기둥.prefab";
const meta = g => "fileFormatVersion: 2\nguid: " + g + "\n";
const preamble = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";
const zero = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";
function ordinary(go, tr, parent, children = []) {
  return "--- !u!1 &" + go + "\nGameObject:\n" + zero +
    "  m_Component:\n  - component: {fileID: " + tr + "}\n" +
    "--- !u!4 &" + tr + "\nTransform:\n" + zero + "  m_GameObject: {fileID: " + go + "}\n" +
    "  m_Children:" + (children.length ? "\n" + children.map(k => "  - {fileID: " + k + "}\n").join("") : " []\n") +
    "  m_Father: {fileID: " + parent + "}\n";
}
function instance(n, alias) {
  return "--- !u!1001 &" + n + "\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 2}\n" +
    "  m_SourcePrefab: {fileID: 100100000, guid: " + guid + ", type: 3}\n" +
    "--- !u!4 &" + alias + " stripped\nTransform:\n  m_CorrespondingSourceObject: {fileID: 6, guid: " +
    guid + ", type: 3}\n  m_PrefabInstance: {fileID: " + n + "}\n  m_PrefabAsset: {fileID: 0}\n";
}
const a = "-9007199254740992", b = "-9007199254740993";
const stage = preamble + ordinary(1, 2, 0, [11, 4, 10]) + instance(a, 10) + ordinary(3, 4, 2) + instance(b, 11);
const prefab = preamble + ordinary(5, 6, 0);
const assets = { [scenePath]: stage, [scenePath + ".meta"]: meta(sceneGuid), [source]: prefab,
  [source + ".meta"]: meta(guid) };
export { sceneGuid, guid, scenePath, source, meta, preamble, ordinary, instance, a, b, stage, prefab, assets };
