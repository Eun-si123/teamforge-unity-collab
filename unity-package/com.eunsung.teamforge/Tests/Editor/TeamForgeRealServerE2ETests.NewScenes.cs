using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Scenes made while others are there (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ASceneMadeInTheSessionIsOpenToEveryone()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-scene");
                var ground = GameObject.Find("Ground");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(ground) != null, "the Session");

                // Its Prefab is new as well, and goes first.
                var hutPath = $"{live.Folder}/Hut.prefab";
                var template = new GameObject("Hut");
                var hut = PrefabUtility.SaveAsPrefabAsset(template, hutPath);
                UnityEngine.Object.DestroyImmediate(template);
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var rock = new GameObject("Rock", typeof(MeshRenderer), typeof(BoxCollider));
                SceneManager.MoveGameObjectToScene(rock, cave);
                var moss = new GameObject("Moss");
                moss.transform.SetParent(rock.transform, false);
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(hut, cave);
                // As many as a level can have.
                const int pebbles = 600;
                for (var index = 0; index < pebbles; index++)
                {
                    var pebble = new GameObject($"Pebble {index}", typeof(MeshFilter), typeof(MeshRenderer), typeof(BoxCollider));
                    SceneManager.MoveGameObjectToScene(pebble, cave);
                    pebble.transform.position = new Vector3(index * 1.37f, index % 7 * 0.61f, index % 31 * 2.03f);
                }
                yield return null;
                var cavePath = $"{live.Folder}/Cave.unity";
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                var caveId = AssetDatabase.AssetPathToGUID(cavePath);
                var saved = File.ReadAllText(cavePath);
                yield return Until(() => teammate.Files.Exists(file => file.path == cavePath) && SharedRow(moss) != null, "the new Scene to be shared");
                Assert.That(teammate.Files[0].path, Is.EqualTo(hutPath));
                Assert.That(teammate.Files, Has.Count.EqualTo(2));
                Assert.That(teammate.Files[1].asset, Is.EqualTo(caveId + ":102900000"));
                Assert.That(TeamForgeNewAssets.Unpack(teammate.Files[1].data), Is.EqualTo(saved));
                Assert.That(teammate.Files[1].data.Length, Is.GreaterThan(49152), "more than a Material may have");
                Assert.That(SharedRow(placed), Is.Not.Null);
                var (rockId, mossId, groundId) = (SharedRow(rock).ObjectId, SharedRow(moss).ObjectId, SharedRow(ground).ObjectId);
                Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId(rockId), Is.False, "Everyone finds it in the file.");

                // Both go on in it, and in the one from before.
                teammate.SceneId = caveId;
                teammate.Rename(rockId, "Boulder");
                moss.name = "Fern";
                ground.name = "Soil";
                yield return Until(() => rock.name == "Boulder" && teammate.Rows[mossId].name == "Fern" && teammate.Rows[groundId].name == "Soil", "what each did");

                // The Colliders of every Scene, with all their values, and also when they are new.
                Selection.activeGameObject = ground;
                yield return Until(() => IsLocked(ground), "the lock on it");
                var ball = Undo.AddComponent<SphereCollider>(ground);
                Edit(ball, "m_Enabled", property => property.boolValue = false);
                yield return Until(() => HasShared(SharedRow(ground).SceneId, groundId, "m_Enabled", "0"), "a Collider added in the first Scene");
                Undo.DestroyObjectImmediate(ball);
                yield return Until(() => !HasShared(SharedRow(ground).SceneId, groundId, "m_Enabled", "0"), "that it was removed");
                Selection.activeGameObject = rock;
                for (var frame = 0; frame < 10; frame++) yield return null;
                var box = rock.GetComponent<BoxCollider>();
                Edit(box, "m_Size.x", property => property.floatValue = 2.5f);
                yield return Until(() => HasShared(caveId, rockId, "m_Size.x", "2.5"), "the size of its Collider");
                Selection.activeObject = null;
                yield return Until(() => !IsLocked(rock), "the lock on it to end");
                teammate.SetText(rockId, typeof(BoxCollider), "m_IsTrigger", "1", TeamForgeComponentEdits.Boolean);
                yield return Until(() => box.isTrigger, "what the teammate changed in it");
                Assert.That(box.size.x, Is.EqualTo(2.5f));
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(rock, caveId, rockId), Is.Not.EqualTo("-"), "Compare Edits covers it.");

                // Someone shares another Scene while something is on its way.
                using (var third = new ProtocolTeammate("ci-third"))
                {
                    yield return live.Join(third);
                    ground.name = "Sand";
                    yield return null;
                    third.ShareScene(Guid.NewGuid().ToString("N"), "Far away");
                    yield return Until(() => third.IsAnswered, "the other Scene to be shared");
                    Assert.That(third.Refusals, Is.Empty);
                }
                yield return Until(() => teammate.Rows.TryGetValue(groundId, out var row) && row.name == "Sand", "the name from before");
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(ground.name, Is.EqualTo("Sand"));

                // Back in the first one, which was not saved since.
                EditorSceneManager.CloseScene(cave, true);
                foreach (var name in new[] { "Dust", "Sand" })
                {
                    ground.name = name;
                    yield return Until(() => teammate.Rows[groundId].name == name, "an edit in the first Scene again");
                }

                // Who joins later has neither file.
                yield return live.LeaveAndReopen();
                AssetDatabase.DeleteAsset(cavePath);
                AssetDatabase.DeleteAsset(hutPath);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-new-scene-late");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && File.Exists(cavePath) && File.Exists(hutPath), "the new files");
                Assert.That(AssetDatabase.AssetPathToGUID(cavePath), Is.EqualTo(caveId));
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => GameObject.Find("Boulder") != null && GameObject.Find("Boulder/Fern") != null, "the Scene as it is now");
                yield return Until(() => !TeamForgeHierarchySyncService.HasPendingOperation, "nothing more to send");
                Assert.That(cave.rootCount, Is.EqualTo(2 + pebbles));
                box = GameObject.Find("Boulder").GetComponent<BoxCollider>();
                // Component values come after everything else of the Hierarchy.
                yield return Until(() => box.size.x == 2.5f && box.isTrigger, "the values of its Collider");
                Assert.That(SharedRow(GameObject.Find("Boulder"))?.ObjectId, Is.EqualTo(rockId));
                Assert.That(PrefabUtility.IsAnyPrefabInstanceRoot(cave.GetRootGameObjects()[1]), Is.True);
                Assert.That(teammate.Files, Has.Count.EqualTo(2), "Nobody sends it again.");

                // Save As goes on in a new one, too.
                EditorSceneManager.CloseScene(cave, true);
                var home = SceneManager.GetActiveScene();
                ground = home.GetRootGameObjects()[0];
                yield return Until(() => ground.name == "Sand", "the first Scene as it is now");
                var copyPath = $"{live.Folder}/Copy.unity";
                Assert.That(EditorSceneManager.SaveScene(home, copyPath), Is.True);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("your teammates get it too"));
                yield return Until(() => teammate.Files.Count == 3 && SharedRow(ground) != null, "the copy to be shared");
                var copyId = SharedRow(ground).ObjectId;
                Assert.That(copyId, Is.Not.EqualTo(groundId));
                ground.name = "Copied";
                yield return Until(() => teammate.Rows[copyId].name == "Copied", "an edit in the copy");
                Assert.That(teammate.Rows[groundId].name, Is.EqualTo("Sand"));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var path in new[] { cavePath, hutPath, copyPath }) AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_RejoinRestoresTheSceneBehindTheSharedHierarchy()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground")))
            {
                var peer = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-scene-return");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var path = $"{live.Folder}/{Guid.NewGuid():N}.unity";
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var rock = new GameObject("Rock");
                SceneManager.MoveGameObjectToScene(rock, scene);
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                var guid = AssetDatabase.AssetPathToGUID(path);
                var saved = File.ReadAllText(path);
                yield return Until(() => peer.Files.Exists(file => file.path == path) && SharedRow(rock) != null &&
                    !TeamForgeNewAssets.HasUnsent, "the Scene and its objects to be accepted");
                var id = SharedRow(rock).ObjectId;
                peer.SceneId = guid;
                peer.Rename(id, "Boulder");
                yield return Until(() => rock.name == "Boulder", "an edit beyond the saved Scene");
                Assert.That(EditorSceneManager.CloseScene(scene, true), Is.True);

                // Delete only this Editor's copy while still connected. Do not race the withdrawal with disconnect.
                string outcome = null;
                void Observe(string type, string json)
                {
                    if (type != "asset_file_applied") return;
                    var reply = TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json);
                    if (reply.asset == guid + ":102900000" && reply.data == "" &&
                        reply.connectionId == TeamForgeConnectionService.ConnectionId) outcome = reply.outcome;
                }
                TeamForgeConnectionService.AssetMessageReceived += Observe;
                try
                {
                    Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                    yield return Until(() => outcome != null, "the reply to local removal");
                    Assert.That(outcome, Is.EqualTo("kept"));
                    Assert.That(File.Exists(path), Is.False);
                }
                finally { TeamForgeConnectionService.AssetMessageReceived -= Observe; }

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-scene-return");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && File.Exists(path), "the original Scene on rejoin");
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                Assert.That(File.ReadAllText(path), Is.EqualTo(saved));
                scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                rock = scene.GetRootGameObjects()[0];
                yield return Until(() => rock.name == "Boulder" && SharedRow(rock)?.ObjectId == id, "the same edited object");
                rock.name = "Cliff";
                yield return Until(() => peer.Rows[id].name == "Cliff" && !TeamForgeHierarchySyncService.HasPendingOperation, "an accepted edit after rejoin");
                Assert.That(peer.Refusals, Is.Empty);
                Assert.That(peer.Files.FindAll(file => file.path == path), Has.Count.EqualTo(1));
                EditorSceneManager.CloseScene(scene, true);
                AssetDatabase.DeleteAsset(path);
            }
        }
    }
}
