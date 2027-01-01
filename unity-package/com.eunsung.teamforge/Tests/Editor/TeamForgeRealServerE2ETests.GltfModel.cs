using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With Unity's real glTFast package, which one of the test Editors has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_AGltfModelIsThereWithWhatUsesIt()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-gltf");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var bytes = GlbFile();
                var path = NewFile("Sail.glb", bytes);
                if (AssetImporter.GetAtPath(path) is not UnityEditor.AssetImporters.ScriptedImporter) Assert.Ignore("This Project does not have the package.");
                var guid = AssetDatabase.AssetPathToGUID(path);
                yield return Until(() => teammate.ContentsOf(guid) != null, "the file to be shared: " + TeamForgeMediaFiles.ReadMeta(path));
                Assert.That(teammate.ContentsOf(guid), Is.EqualTo(bytes));

                var placed = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
                placed.name = "Boat";
                Undo.RegisterCreatedObjectUndo(placed, "Place");
                yield return Until(() => SharedRow(placed)?.PrefabAssetGuid == guid, "the instance");
                Undo.RecordObject(placed.transform, "Move");
                placed.transform.position = new Vector3(3f, 0f, 1f);
                yield return Until(() => SharedRow(placed)?.Transform.LocalPosition == new Vector3(3f, 0f, 1f), "where it is put");

                yield return live.LeaveAndReopen();
                AssetDatabase.DeleteAsset(path);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-gltf-late");
                yield return Until(() => GameObject.Find("Boat") is { } boat && boat != null && boat.GetComponentInChildren<MeshFilter>()?.sharedMesh is { } mesh && mesh != null && mesh.vertexCount == 3,
                    "the model again");
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                yield return live.UntilSameAsServer(GameObject.Find("Ground").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // With any other meta the file would be one of no kind here, and that would go to everyone later.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AModelWaitsForThePackageThatReadsIt()
        {
            const string script = "715df9372183c47e389bb6e19fbc3b52";
            if (AssetDatabase.GUIDToAssetPath(script).Length != 0) Assert.Ignore("This Project has the package.");
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-gltf-package");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var ground = GameObject.Find("Ground");
                teammate.SceneId = SharedRow(ground).SceneId;
                var guid = System.Guid.NewGuid().ToString("N");
                var path = $"{TemporaryFolder}/Sail{guid.Substring(0, 8)}.glb";
                teammate.MakeMedia(guid, path, GlbFile(), $"fileFormatVersion: 2\nguid: {guid}\nScriptedImporter:\n  userData: \n  script: {{fileID: 11500000, guid: {script}, type: 3}}\n");
                yield return Until(() => TeamForgeDifferences.Items.Any(item => item.key == guid), "the window to say what is missing");
                Assert.That(TeamForgeDifferences.Items.First(item => item.key == guid).korean, Does.Contain(path).And.Contain("패키지"));
                Assert.That(File.Exists(path) || File.Exists(path + ".meta"), Is.False);

                // Other files go on, and an instance of it says what is missing.
                teammate.Rename(SharedRow(ground).ObjectId, "Their ground");
                yield return Until(() => ground.name == "Their ground", "the other work");
                teammate.Create("Boat", string.Empty, (message, _) => message.prefabAssetGuid = guid);
                yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that it cannot place it");
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("'Boat'").And.Contain(path).And.Contain("나도 맞추기"));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // One triangle with one Material.
        private static byte[] GlbFile()
        {
            var points = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            var json = "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}],\"nodes\":[{\"name\":\"Sail\",\"mesh\":0}]," +
                "\"meshes\":[{\"name\":\"Sail\",\"primitives\":[{\"attributes\":{\"POSITION\":0},\"material\":0}]}]," +
                "\"materials\":[{\"name\":\"Cloth\",\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,0,0,1]}}]," +
                "\"accessors\":[{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\",\"min\":[0,0,0],\"max\":[1,1,0]}]," +
                $"\"bufferViews\":[{{\"buffer\":0,\"byteLength\":{points.Length * 4}}}],\"buffers\":[{{\"byteLength\":{points.Length * 4}}}]}}";
            json = json.PadRight((json.Length + 3) / 4 * 4);
            using (var stream = new MemoryStream())
            using (var file = new BinaryWriter(stream))
            {
                file.Write(Encoding.ASCII.GetBytes("glTF"));
                file.Write(2);
                file.Write(12 + 8 + json.Length + 8 + points.Length * 4);
                file.Write(json.Length);
                file.Write(Encoding.ASCII.GetBytes("JSON"));
                file.Write(Encoding.ASCII.GetBytes(json));
                file.Write(points.Length * 4);
                file.Write(Encoding.ASCII.GetBytes("BIN\0"));
                foreach (var point in points) file.Write(point);
                file.Flush();
                return stream.ToArray();
            }
        }
    }
}
