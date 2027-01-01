using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Prefab instances that lack something their asset has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // Base, Middle with a Flag and a Lamp, and Top.
        private static GameObject SaveTower()
        {
            var tower = new GameObject("Tower");
            GameObject Add(string name, GameObject parent, params Type[] components)
            {
                var part = new GameObject(name, components);
                part.transform.SetParent(parent.transform);
                return part;
            }
            Add("Base", tower, typeof(BoxCollider));
            var middle = Add("Middle", tower, typeof(TeamForgeComponentEditProbe), typeof(Rigidbody));
            Add("Flag", middle);
            Add("Lamp", middle, typeof(Light));
            Add("Top", tower);
            var asset = PrefabUtility.SaveAsPrefabAsset(tower, $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab");
            UnityEngine.Object.DestroyImmediate(tower);
            return asset;
        }

        // The same object for Unity, with another origin.
        [UnityTest]
        public IEnumerator RealServer_MakingAPrefabFromAnObjectAndUnpackingItReachesEveryone()
        {
            using (var live = new SavedSceneSession(() =>
            {
                var player = new GameObject("Player", typeof(TeamForgeComponentEditProbe));
                player.GetComponent<TeamForgeComponentEditProbe>().title = "one";
                new GameObject("Arm", typeof(Light)).transform.SetParent(player.transform);
                new GameObject("Manager", typeof(TeamForgeComponentEditProbe)).GetComponent<TeamForgeComponentEditProbe>().target = player;
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-convert");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Manager")) != null && teammate.Rows.Count == 4,
                    "the saved Scene to be shared");
                var player = GameObject.Find("Player");
                var arm = player.transform.Find("Arm").gameObject;
                var managerRow = SharedRow(GameObject.Find("Manager"));
                bool ManagerKnows(GameObject target) => SharedRow(target) is { } row &&
                    HasShared(managerRow.SceneId, managerRow.ObjectId, "target", "object:" + row.ObjectId);
                var scene = player.scene;
                var first = SharedRow(player).ObjectId;
                TeamForgeObjectIdentity.TryGetGlobalObjectId(player, out var before);

                var path = $"{live.Folder}/{Guid.NewGuid():N}.prefab";
                PrefabUtility.SaveAsPrefabAssetAndConnect(player, path, InteractionMode.UserAction);
                TeamForgeObjectIdentity.TryGetGlobalObjectId(player, out var after);
                Debug.Log($"GlobalObjectId when a Prefab is made: {before} then {after}");
                var guid = AssetDatabase.AssetPathToGUID(path);
                yield return Until(() => SharedRow(player)?.PrefabAssetGuid == guid && SharedRow(arm) != null && teammate.Rows.Count == 4, "the Prefab instance");
                Assert.That(teammate.Prefabs, Is.EqualTo(new[] { "file " + guid, "instance " + guid }));
                Assert.That(teammate.Rows.ContainsKey(first), Is.False);
                yield return Until(() => ManagerKnows(player), "the reference to the instance");
                yield return live.UntilSameAsServer(scene);

                // One edit of the instance, then plain objects again.
                Edit(player.GetComponent<TeamForgeComponentEditProbe>(), "title", property => property.stringValue = "two");
                yield return Until(() => HasShared(managerRow.SceneId, SharedRow(player).ObjectId, "title", "two"), "an edit of the instance");
                PrefabUtility.UnpackPrefabInstance(player, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction);
                yield return Until(() => SharedRow(player) is { } row && string.IsNullOrEmpty(row.PrefabAssetGuid) && SharedRow(arm) is { } part && !part.PrefabPart &&
                    teammate.Rows.Count == 4, "the plain objects");
                yield return Until(() => ManagerKnows(player) && HasShared(managerRow.SceneId, SharedRow(player).ObjectId, "title", "two"), "their values");
                Undo.SetTransformParent(arm.transform, GameObject.Find("Ground").transform, "Move");
                yield return Until(() => SharedRow(arm)?.ParentObjectId == SharedRow(GameObject.Find("Ground")).ObjectId, "a move that an instance does not allow");
                yield return live.UntilSameAsServer(scene);

                // What a deletion broke for teammates comes back with its undo.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(player);
                yield return Until(() => teammate.Rows.Count == 3, "the deletion");
                Undo.PerformUndo();
                yield return Until(() => GameObject.Find("Player") is { } back && ManagerKnows(back), "the reference to what came back");

                Assert.That(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene), Is.True);
                yield return live.Drop();
                yield return live.Connect("ci-convert");
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // Before this Editor has looked at its own copy of it even once.
        [UnityTest]
        public IEnumerator RealServer_APrefabMadeOfWhatATeammateJustMadeReachesEveryone([Values] bool isAway)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-prefab");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 1, "the Session");
                var scene = GameObject.Find("Ground").scene;
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;
                var id = teammate.Create("Lantern", string.Empty);
                yield return Until(() => GameObject.Find("Lantern") != null, "the teammate's object");
                var lantern = GameObject.Find("Lantern");
                if (isAway) yield return live.Drop();
                var path = $"{live.Folder}/{Guid.NewGuid():N}.prefab";
                PrefabUtility.SaveAsPrefabAssetAndConnect(lantern, path, InteractionMode.UserAction);
                if (isAway) yield return live.Connect("ci-new-prefab");
                var guid = AssetDatabase.AssetPathToGUID(path);
                yield return Until(() => SharedRow(lantern)?.PrefabAssetGuid == guid && teammate.Rows.Count == 2 && !teammate.Rows.ContainsKey(id), "the instance");
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AnInstanceUnpackedAndPackedAgainAtOnceIsOneForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                var tower = new GameObject("Tower");
                new GameObject("Top").transform.SetParent(tower.transform);
                asset = PrefabUtility.SaveAsPrefabAsset(tower, $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab");
                UnityEngine.Object.DestroyImmediate(tower);
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-unpack");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset));
                var tower = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                Undo.RegisterCreatedObjectUndo(tower, "Place");
                yield return Until(() => SharedRow(tower)?.PrefabAssetGuid == guid && teammate.Rows.Count == 3, "the instance");
                var first = SharedRow(tower).ObjectId;
                Undo.IncrementCurrentGroup();
                PrefabUtility.UnpackPrefabInstance(tower, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction);
                yield return Until(() => !teammate.Rows.ContainsKey(first) && TeamForgeHierarchySyncService.HasPendingOperation, "the plain object to be on its way");
                Undo.PerformUndo();
                Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(tower), Is.True);
                yield return Until(() => SharedRow(tower)?.PrefabAssetGuid == guid && teammate.Rows.Count == 3, "the instance again");
                yield return live.UntilSameAsServer(tower.scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ChangingAPrefabChangesItInEveryProject()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                var path = AssetDatabase.GetAssetPath(asset);
                var guid = AssetDatabase.AssetPathToGUID(path);
                var reference = TeamForgeAssetReference.Of(asset);
                var baseline = File.ReadAllText(path);
                string TeammatesText() => teammate.Files.FindLast(file => file.asset == reference) is { } last ? TeamForgeNewAssets.Unpack(last.data) : null;
                bool TeammateHasThis() => TeammatesText() is { } text && text == File.ReadAllText(path).Replace("\r\n", "\n");
                TeamForgeComponentEditProbe Probe() => GameObject.Find("Saved").transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>();
                IEnumerator Change(Action<Transform> change)
                {
                    using (var edit = new PrefabUtility.EditPrefabContentsScope(path)) change(edit.prefabContentsRoot.transform);
                    yield return Until(TeammateHasThis, "the changed Prefab");
                }
                yield return live.JoinTeammate();
                yield return live.Connect("ci-change-prefab");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 7, "the saved Scene");
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;
                var saved = GameObject.Find("Saved");
                var scene = saved.scene;
                var first = SharedRow(saved).ObjectId;
                // It reads what the Prefabs are like now.
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                // A value of a Component needs nothing but the file.
                yield return Change(root => root.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title = "one");
                Assert.That(Probe().title, Is.EqualTo("one"));
                yield return live.UntilSameAsServer(scene);
                Assert.That(SharedRow(saved).ObjectId, Is.EqualTo(first));

                // Other parts: teammates get the instance again, with each part shared.
                yield return Change(root =>
                {
                    new GameObject("Chimney").transform.SetParent(root);
                    root.Find("Base").name = "Cellar";
                    root.Find("Middle").localPosition = new Vector3(0f, 2f, 0f);
                    UnityEngine.Object.DestroyImmediate(root.Find("Top").gameObject);
                });
                yield return Until(() => SharedRow(saved)?.PrefabAssetGuid == guid && SharedRow(saved.transform.Find("Chimney").gameObject) != null &&
                    teammate.Rows.Count == 7, "the instance with its new part");
                Assert.That(teammate.Rows.ContainsKey(first), Is.False);
                yield return live.UntilSameAsServer(scene);
                var chimney = saved.transform.Find("Chimney").gameObject;
                Undo.RecordObject(chimney, "Disable");
                chimney.SetActive(false);
                yield return Until(() => SharedRow(chimney)?.ActiveState == TeamForgeHierarchyState.Inactive, "an edit of the new part");
                yield return live.UntilSameAsServer(scene);

                // A teammate changes it, first a value and then a part. Their
                // Editor does not have this Scene open, so this one renews it.
                var shared = TeammatesText();
                teammate.MakeAsset(reference, path, shared.Replace("title: one", "title: two"), TeamForgeNewAssets.HashOf(shared));
                yield return Until(() => Probe().title == "two", "the teammate's value");
                var renewed = SharedRow(saved).ObjectId;
                yield return live.UntilSameAsServer(scene);
                Assert.That(SharedRow(saved).ObjectId, Is.EqualTo(renewed));
                shared = shared.Replace("title: one", "title: two");
                teammate.MakeAsset(reference, path, shared.Replace("m_Name: Chimney", "m_Name: Antenna"), TeamForgeNewAssets.HashOf(shared));
                yield return Until(() => saved.transform.Find("Antenna") != null, "the teammate's part");
                yield return Until(() => SharedRow(saved) is { } row && row.ObjectId != renewed &&
                    SharedRow(saved.transform.Find("Antenna").gameObject)?.Name == "Antenna", "the renewed instance");
                yield return live.UntilSameAsServer(scene);

                // Both at once: the first one counts, and the later one is kept beside it.
                shared = shared.Replace("m_Name: Chimney", "m_Name: Antenna");
                teammate.MakeAsset(reference, path, shared.Replace("title: two", "title: theirs"), TeamForgeNewAssets.HashOf(shared));
                using (var edit = new PrefabUtility.EditPrefabContentsScope(path))
                    edit.prefabContentsRoot.transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title = "mine";
                yield return Until(() => teammate.IsAnswered && !TeamForgeNewAssets.HasUnsent && Probe().title == "theirs", "the teammate's version");
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(path), Is.False);
                var copy = path.Replace(".prefab", " (mine).prefab");
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(copy).transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("mine"));
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(copy), Is.True);
                AssetDatabase.DeleteAsset(copy);
                yield return Change(root => root.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title = "mine again");
                yield return live.UntilSameAsServer(scene);

                // Saved while the connection was gone.
                yield return live.Drop();
                using (var edit = new PrefabUtility.EditPrefabContentsScope(path))
                    edit.prefabContentsRoot.transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title = "offline";
                yield return live.Connect("ci-change-prefab");
                yield return Until(TeammateHasThis, "the Prefab saved without a connection");
                Assert.That(Probe().title, Is.EqualTo("offline"));
                yield return live.UntilSameAsServer(scene);

                // Someone else joins later, with the Project Baseline's Prefab.
                yield return live.LeaveAndReopen();
                File.WriteAllText(path, baseline);
                AssetDatabase.ImportAsset(path);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-change-prefab-late");
                yield return Until(() => GameObject.Find("Saved") is { } back && back.transform.Find("Antenna") != null && Probe().title == "offline", "the changed Prefab");
                yield return live.UntilSameAsServer(scene = GameObject.Find("Ground").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_APrefabThatTwoPeopleChangedHasTheWorkOfBoth()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                var path = AssetDatabase.GetAssetPath(asset);
                var reference = TeamForgeAssetReference.Of(asset);
                string Mine() => File.ReadAllText(path).Replace("\r\n", "\n");
                bool TeammateHasThis() => teammate.Files.FindLast(file => file.asset == reference) is { } last && TeamForgeNewAssets.Unpack(last.data) == Mine();
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-of-both");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 7, "the saved Scene");
                // It reads what the Prefabs are like now.
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                // The teammate gives one object another name, and this user moves another one and adds a third.
                var shared = Mine();
                Assert.That(shared, Does.Contain("m_Name: Base\n"));
                teammate.MakeAsset(reference, path, shared.Replace("m_Name: Base\n", "m_Name: Cellar\n"), TeamForgeNewAssets.HashOf(shared));
                using (var edit = new PrefabUtility.EditPrefabContentsScope(path))
                {
                    var root = edit.prefabContentsRoot.transform;
                    root.Find("Middle").localPosition = new Vector3(0f, 3f, 0f);
                    new GameObject("Chimney").transform.SetParent(root, false);
                }
                yield return Until(() => AssetDatabase.LoadAssetAtPath<GameObject>(path).transform is var tower && tower.Find("Cellar") != null && tower.Find("Chimney") != null &&
                    TeammateHasThis(), "the work of both");
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Middle").localPosition.y, Is.EqualTo(3f));
                Assert.That(File.Exists(path.Replace(".prefab", " (mine).prefab")), Is.False, "Nothing of mine is missing.");

                // The instance in the Scene has it too, and the Session goes on.
                var saved = GameObject.Find("Saved");
                yield return Until(() => saved.transform.Find("Chimney") is { } chimney && SharedRow(chimney.gameObject) != null &&
                    SharedRow(saved.transform.Find("Cellar").gameObject)?.Name == "Cellar", "the renewed instance");
                yield return live.UntilSameAsServer(saved.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // This user's Prefab was another one before the Session began, which only a copy keeps.
        [UnityTest]
        public IEnumerator RealServer_APrefabThatWasDifferentBeforeTheSessionIsKeptAsACopy()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                var path = AssetDatabase.GetAssetPath(asset);
                var copy = path.Replace(".prefab", " (mine).prefab");
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-from-before");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                // Everyone else has no Lamp, and calls the Base another name now.
                var mine = File.ReadAllText(path).Replace("\r\n", "\n");
                teammate.MakeAsset(TeamForgeAssetReference.Of(asset), path, mine.Replace("m_Name: Base\n", "m_Name: Cellar\n").Replace("m_Name: Lamp\n", "m_Name: Theirs\n"),
                    TeamForgeNewAssets.HashOf(mine.Replace("m_Name: Lamp\n", "m_Name: Theirs\n")));
                using (var edit = new PrefabUtility.EditPrefabContentsScope(path)) edit.prefabContentsRoot.transform.Find("Middle").localPosition = new Vector3(0f, 3f, 0f);
                yield return Until(() => AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Cellar") != null && AssetDatabase.LoadAssetAtPath<GameObject>(copy) != null, "both versions");
                var kept = AssetDatabase.LoadAssetAtPath<GameObject>(copy).transform;
                Assert.That(kept.Find("Middle/Lamp") != null && kept.Find("Middle").localPosition.y == 3f, Is.True);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Middle/Theirs") != null, Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(copy);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // An override that someone applies is none any more, for teammates either:
        // theirs would hide whatever changes in the Prefab later.
        [UnityTest]
        public IEnumerator RealServer_OverridesThatAreAppliedOrRevertedAreGoneForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                var path = AssetDatabase.GetAssetPath(asset);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-apply-prefab");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 7, "the saved Scene");
                var saved = GameObject.Find("Saved");
                var scene = saved.scene;
                var middle = Inside("Saved", "Middle");
                var probe = middle.GetComponent<TeamForgeComponentEditProbe>();
                TeamForgeComponentEditProbe InAsset() => AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>();
                string EditsOf(GameObject target) => string.Join(" ", Array.ConvertAll(SharedRow(target)?.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(),
                    edit => $"{edit.type.Split(',')[0].Split('.')[^1]}:{string.Join(",", Array.ConvertAll(edit.values, value => value.path + "=" + value.value))}"));
                // What it was for teammates, until it is another one.
                var before = string.Empty;
                void Remember() => before = SharedRow(saved).ObjectId;
                bool IsNew() => SharedRow(saved) is { } row && row.ObjectId != before && SharedRow(middle) != null && teammate.IsAnswered;
                bool TeammateHasThis() => teammate.Files.Count != 0 && TeamForgeNewAssets.Unpack(teammate.Files[^1].data) == File.ReadAllText(path).Replace("\r\n", "\n");
                // It reads what the Prefabs are like now, and an Inspector shows the object.
                Selection.activeGameObject = middle;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                Edit(probe, "title", property => property.stringValue = "applied");
                Edit(probe, "speed", property => property.floatValue = 9f);
                yield return Until(() => EditsOf(middle).Contains("title=applied") && EditsOf(middle).Contains("speed=9"), "both overrides");

                // One of the two.
                Remember();
                using (var serialized = new SerializedObject(probe))
                    PrefabUtility.ApplyPropertyOverride(serialized.FindProperty("title"), path, InteractionMode.UserAction);
                Assert.That(InAsset().title, Is.EqualTo("applied"));
                yield return Until(() => IsNew() && EditsOf(middle).Contains("speed=9"), "the instance with the override that stays");
                Assert.That(EditsOf(middle), Does.Not.Contain("title"));
                yield return live.UntilSameAsServer(scene);
                Assert.That(TeammateHasThis(), Is.True);

                // All of them, also a Component and an object that only this instance had.
                Undo.AddComponent<TeamForgeComponentEditProbe>(Inside("Saved", "Top")).title = "added";
                var hat = new GameObject("Hat");
                Undo.RegisterCreatedObjectUndo(hat, "Create Hat");
                Undo.SetTransformParent(hat.transform, middle.transform, "Move");
                yield return Until(() => EditsOf(Inside("Saved", "Top")).Contains("title=added") && SharedRow(hat) != null, "what was added");
                yield return live.UntilSameAsServer(scene);
                Remember();
                Undo.IncrementCurrentGroup();
                PrefabUtility.ApplyPrefabInstance(saved, InteractionMode.UserAction);
                Assert.That(InAsset().speed, Is.EqualTo(9f));
                yield return Until(() => IsNew() && SharedRow(Inside("Saved", "Middle/Hat"))?.PrefabPart == true, "the instance that is as its Prefab");
                yield return live.UntilSameAsServer(scene);
                foreach (var part in saved.GetComponentsInChildren<Transform>(true)) Assert.That(EditsOf(part.gameObject), Is.Empty, part.name);
                Assert.That(TeammateHasThis(), Is.True);

                // Undone, they are overrides again.
                Remember();
                Undo.PerformUndo();
                Assert.That(InAsset().speed, Is.EqualTo(1f));
                Assert.That(probe.speed, Is.EqualTo(9f));
                yield return Until(() => IsNew() && EditsOf(middle).Contains("speed=9") && EditsOf(Inside("Saved", "Top")).Contains("title=added") &&
                    SharedRow(Inside("Saved", "Middle/Hat"))?.PrefabPart == false, "the overrides again");
                yield return live.UntilSameAsServer(scene);

                Remember();
                PrefabUtility.RevertObjectOverride(probe, InteractionMode.UserAction);
                Assert.That(probe.speed, Is.EqualTo(1f));
                yield return Until(IsNew, "the instance without that override");
                yield return live.UntilSameAsServer(scene);
                Assert.That(EditsOf(middle), Is.Empty);
                Assert.That(EditsOf(Inside("Saved", "Top")), Does.Contain("title=added"));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        private static GameObject Inside(string instance, string path) => GameObject.Find(instance).transform.Find(path)?.gameObject;

        [UnityTest]
        public IEnumerator RealServer_PrefabInstancesWithoutSomeOfTheirPartsAreTheSameForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-parts-a");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;

                // As a duplicate of an instance someone has changed a lot is.
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                placed.name = "Placed";
                UnityEngine.Object.DestroyImmediate(Inside("Placed", "Middle/Flag"));
                UnityEngine.Object.DestroyImmediate(Inside("Placed", "Middle").GetComponent<TeamForgeComponentEditProbe>());
                UnityEngine.Object.DestroyImmediate(Inside("Placed", "Middle").GetComponent<Rigidbody>());
                Edit(Inside("Placed", "Middle/Lamp").GetComponent<Light>(), "m_Intensity", property => property.floatValue = 4f);
                Inside("Placed", "Middle").transform.localPosition = new Vector3(0f, 5f, 0f);
                Inside("Placed", "Top").SetActive(false);
                Inside("Placed", "Top").name = "Roof";
                Undo.RegisterCreatedObjectUndo(placed, "Duplicate");
                yield return Until(() => SharedRow(placed)?.PrefabRemoved.Length == 1 && SharedRow(Inside("Placed", "Middle"))?.ComponentEdits is { Length: 2 } &&
                    SharedRow(Inside("Placed", "Middle/Lamp"))?.ComponentEdits != null,
                    "the changed instance");
                Assert.That(teammate.Rows[SharedRow(placed).ObjectId].prefabRemoved, Is.EqualTo(new[] { "1/0" }));

                // Both take something out of either instance.
                Undo.DestroyObjectImmediate(Inside("Placed", "Roof"));
                Undo.DestroyObjectImmediate(Inside("Saved", "Middle"));
                yield return Until(() => SharedRow(placed).PrefabRemoved.Length == 2 && teammate.Rows.Count == 7, "both deletions");
                teammate.Delete(SharedRow(Inside("Placed", "Base")).ObjectId);
                teammate.Delete(SharedRow(Inside("Saved", "Top")).ObjectId);
                yield return Until(() => Inside("Placed", "Base") == null && Inside("Saved", "Top") == null, "the teammate's deletions");
                yield return live.UntilSameAsServer(placed.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(teammate.Rows[SharedRow(placed).ObjectId].prefabRemoved, Is.EqualTo(new[] { "0", "1/0", "2" }));

                yield return live.LeaveAndReopen();
                Assert.That(GameObject.Find("Saved").transform.childCount, Is.EqualTo(3));
                yield return live.Connect("ci-prefab-parts-b");
                yield return Until(() => GameObject.Find("Placed") != null && GameObject.Find("Saved").transform.childCount == 1, "the Scene to catch up");
                yield return live.UntilSameAsServer(GameObject.Find("Placed").scene);
                placed = GameObject.Find("Placed");
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(placed), Is.EqualTo(asset));
                Assert.That(PrefabUtility.GetRemovedGameObjects(placed).Count, Is.EqualTo(3));
                Assert.That(placed.transform.childCount, Is.EqualTo(1));
                var middle = Inside("Placed", "Middle");
                Assert.That(middle.transform.childCount, Is.EqualTo(1));
                Assert.That(middle.GetComponent<TeamForgeComponentEditProbe>() == null && middle.GetComponent<Rigidbody>() == null, Is.True);
                Assert.That(middle.transform.localPosition, Is.EqualTo(new Vector3(0f, 5f, 0f)));
                Assert.That(Inside("Placed", "Middle/Lamp").GetComponent<Light>().intensity, Is.EqualTo(4f));
                Assert.That(Inside("Saved", "Base"), Is.Not.Null);
                Assert.That(asset.GetComponentsInChildren<Transform>(true).Length, Is.EqualTo(6), "The asset stays as it is.");
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ObjectsPutInsidePrefabInstancesAreTheSameForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
                new GameObject("Loose");
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-additions-a");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 7, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;

                // A new instance with an object of its own between its parts, and
                // one in a part, which has a script.
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                placed.name = "Placed";
                var ladder = new GameObject("Ladder");
                ladder.transform.SetParent(placed.transform);
                ladder.transform.SetSiblingIndex(1);
                new GameObject("Bell", typeof(TeamForgeComponentEditProbe)).transform.SetParent(Inside("Placed", "Middle").transform);
                Undo.RegisterCreatedObjectUndo(placed, "Duplicate");
                yield return Until(() => SharedRow(ladder) != null && SharedRow(Inside("Placed", "Middle/Bell"))?.ComponentEdits != null, "the instance and what is in it");
                yield return live.UntilSameAsServer(placed.scene);

                // Into the saved one: something new, something that was elsewhere
                // and another Prefab instance. And the teammate into either.
                var sign = new GameObject("Sign");
                Undo.RegisterCreatedObjectUndo(sign, "Create Sign");
                Undo.SetTransformParent(sign.transform, GameObject.Find("Saved").transform, "Move");
                Undo.SetTransformParent(GameObject.Find("Loose").transform, Inside("Saved", "Middle").transform, "Move");
                var small = (GameObject)PrefabUtility.InstantiatePrefab(asset, Inside("Saved", "Top").transform);
                small.name = "Small";
                Undo.RegisterCreatedObjectUndo(small, "Place");
                teammate.Create("Theirs", SharedRow(placed).ObjectId);
                teammate.Create("Theirs too", SharedRow(Inside("Saved", "Base")).ObjectId);
                yield return live.UntilSameAsServer(placed.scene);
                Assert.That(Inside("Saved", "Top/Small/Middle/Flag"), Is.Not.Null);

                // The parts count as the asset has them, whatever is between.
                Undo.DestroyObjectImmediate(Inside("Placed", "Middle"));
                ladder.transform.SetSiblingIndex(0);
                yield return Until(() => SharedRow(placed).PrefabRemoved.Length == 1 && SharedRow(ladder).SiblingIndex == 0, "the deletion and the new order");
                Assert.That(SharedRow(placed).PrefabRemoved, Is.EqualTo(new[] { "1" }));
                ladder.transform.SetSiblingIndex(1);
                yield return live.UntilSameAsServer(placed.scene);
                Assert.That(teammate.Refusals, Is.Empty);

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-prefab-additions-b");
                yield return Until(() => GameObject.Find("Placed") != null && Inside("Saved", "Top/Small") != null, "the Scene to catch up");
                yield return live.UntilSameAsServer(GameObject.Find("Placed").scene);
                placed = GameObject.Find("Placed");
                Assert.That(Array.ConvertAll(new[] { 0, 1, 2, 3 }, index => placed.transform.GetChild(index).name),
                    Is.EqualTo(new[] { "Base", "Ladder", "Top", "Theirs" }));
                Assert.That(PrefabUtility.GetAddedGameObjects(placed).Count, Is.EqualTo(2));
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(Inside("Saved", "Top/Small")), Is.EqualTo(asset));
                Assert.That(Inside("Saved", "Middle/Loose"), Is.Not.Null);
                Assert.That(asset.GetComponentsInChildren<Transform>(true).Length, Is.EqualTo(6), "The asset stays as it is.");
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // What a teammate placed while the connection was gone is built with
        // its parts, and what was put inside an instance here is kept.
        [UnityTest]
        public IEnumerator RealServer_PrefabInstancesSurviveADrop()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 20))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-drop-a");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                var topId = SharedRow(Inside("Saved", "Top")).ObjectId;
                var flagId = SharedRow(Inside("Saved", "Middle/Flag")).ObjectId;

                yield return live.Drop();
                teammate.Place("Theirs", asset);
                teammate.Create("Rope", topId);
                teammate.Delete(flagId);
                yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 6 + 6 + 1 - 1, "the teammate's edits");
                var mine = new GameObject("Mine");
                Undo.RegisterCreatedObjectUndo(mine, "Create Mine");
                mine.transform.SetParent(GameObject.Find("Saved").transform);
                mine.transform.SetSiblingIndex(1);
                Undo.DestroyObjectImmediate(Inside("Saved", "Base"));

                yield return live.Connect("ci-prefab-drop-a");
                yield return Until(() => GameObject.Find("Theirs") != null && Inside("Saved", "Top/Rope") != null, "the Session's changes");
                yield return live.UntilSameAsServer(mine.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(Inside("Theirs", "Middle/Flag"), Is.Not.Null);
                Assert.That(Inside("Saved", "Middle/Flag") == null && Inside("Saved", "Base") == null, Is.True);
                Assert.That(mine.transform.parent, Is.EqualTo(GameObject.Find("Saved").transform));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // The rows of a teammate's instance say how the Prefab was before it was changed here.
        [UnityTest]
        public IEnumerator RealServer_APrefabChangedWhileATeammatePlacesItIsTheSameForEveryone([Values] bool isAway)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-changed");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                // It reads what the Prefabs are like now.
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                if (isAway) yield return live.Drop();
                teammate.Place("Theirs", asset);
                if (isAway) yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 12, "the teammate's instance");
                var path = AssetDatabase.GetAssetPath(asset);
                var root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    UnityEngine.Object.DestroyImmediate(root.transform.Find("Middle/Lamp").gameObject);
                    root.transform.Find("Base").name = "Floor";
                    new GameObject("Roof").transform.SetParent(root.transform);
                    PrefabUtility.SaveAsPrefabAsset(root, path);
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
                if (isAway)
                {
                    teammate.Create("Rope", teammate.Rows.Values.First(row => row.name == "Middle" && row.objectId.StartsWith("tf:")).objectId);
                    yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 13, "the teammate's Rope");
                    yield return live.Connect("ci-prefab-changed");
                }

                yield return Until(() => GameObject.Find("Theirs") != null && SharedRow(Inside("Theirs", "Roof")) != null &&
                    SharedRow(Inside("Saved", "Roof")) != null, "the instances to be renewed");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(Inside("Theirs", "Middle/Lamp") == null && Inside("Theirs", "Floor") != null, Is.True);
                Assert.That(Inside("Theirs", "Middle/Rope") != null, Is.EqualTo(isAway));
                Assert.That(teammate.Rows.Count, Is.EqualTo(isAway ? 13 : 12));
                AssetDatabase.DeleteAsset(path);
            }
        }

        // Found by two Editors at work: an instance without parts does not say of which version it is, and sharing stopped.
        [UnityTest]
        public IEnumerator RealServer_APrefabThatGetsItsFirstPartWhileATeammatePlacesItIsTheSameForEveryone([Values] bool isAway)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                var crate = new GameObject("Crate", typeof(BoxCollider));
                asset = PrefabUtility.SaveAsPrefabAsset(crate, $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab");
                UnityEngine.Object.DestroyImmediate(crate);
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-first-part");
                yield return Until(() => SharedRow(GameObject.Find("Saved")) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                // It reads what the Prefabs are like now.
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                if (isAway) yield return live.Drop();
                teammate.Place("Theirs", asset);
                if (isAway) yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 2, "the teammate's instance");
                var path = AssetDatabase.GetAssetPath(asset);
                var root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    new GameObject("Lid").transform.SetParent(root.transform);
                    PrefabUtility.SaveAsPrefabAsset(root, path);
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
                if (isAway) yield return live.Connect("ci-prefab-first-part");

                yield return Until(() => GameObject.Find("Theirs") != null && SharedRow(Inside("Theirs", "Lid")) != null && SharedRow(Inside("Saved", "Lid")) != null, "the instances to be renewed");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                AssetDatabase.DeleteAsset(path);
            }
        }

        // Deleted here while a teammate places an instance of it. A model that needs a package only
        // teammates have is the same. It goes on by itself once the file is there.
        [UnityTest]
        public IEnumerator RealServer_WhatIsMissingHereIsNamedAndSharingGoesOnOnceItIsBack([Values("placed", "placed live", "inside")] string kind)
        {
            GameObject asset = null, outer = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Ground");
                if (kind != "inside") return;
                var yard = new GameObject("Yard");
                ((GameObject)PrefabUtility.InstantiatePrefab(asset)).transform.SetParent(yard.transform);
                outer = PrefabUtility.SaveAsPrefabAsset(yard, $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab");
                UnityEngine.Object.DestroyImmediate(yard);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-missing");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var ground = GameObject.Find("Ground");
                var groundId = SharedRow(ground).ObjectId;
                teammate.SceneId = SharedRow(ground).SceneId;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                if (kind == "placed") yield return live.Drop();
                teammate.Place("Theirs", outer != null ? outer : asset);
                var restore = TakeAway(AssetDatabase.GetAssetPath(asset));
                yield return Until(() => teammate.IsAnswered && teammate.Rows.Count > 1, "the teammate's instance");
                if (kind == "placed") TeamForgeConnectionService.Connect();
                yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that something is missing");
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(false), Does.Contain("'Theirs'").And.Contain("trash"));
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("'Theirs'").And.Contain("휴지통"));
                Undo.RecordObject(ground, "Rename");
                ground.name = "Ground at last";

                restore();
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && TeamForgeHierarchySyncService.SnapshotReady &&
                    teammate.Rows[groundId].name == "Ground at last" && GameObject.Find("Theirs") is { } theirs && SharedRow(theirs)?.PrefabAssetGuid.Length == 32, "the Editor to go on by itself");
                yield return live.UntilSameAsServer(ground.scene);
                Assert.That(GameObject.Find("Theirs").GetComponentInChildren<Light>(), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
                // Without what is in it, Unity 6000.6 says that it is broken.
                if (outer != null) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(outer));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Unity leaves one broken object for each. Teammates lost their instances with that, and everything in them.
        [UnityTest]
        public IEnumerator RealServer_WhoDeletesAPrefabInUseDoesNotDeleteItsInstances([Values] bool isNested, [Values] bool isPlacedNow, [Values] bool isAway, [Values] bool isMeant)
        {
            GameObject asset = null, placedAsset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = placedAsset = SaveTower();
                if (isNested)
                {
                    var yard = new GameObject("Yard");
                    ((GameObject)PrefabUtility.InstantiatePrefab(asset)).transform.SetParent(yard.transform);
                    placedAsset = PrefabUtility.SaveAsPrefabAsset(yard, $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab");
                    UnityEngine.Object.DestroyImmediate(yard);
                }
                new GameObject("Ground");
                if (!isPlacedNow) PrefabUtility.InstantiatePrefab(placedAsset).name = "Mine";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-in-use");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var ground = GameObject.Find("Ground");
                var groundId = SharedRow(ground).ObjectId;
                teammate.SceneId = SharedRow(ground).SceneId;
                if (isPlacedNow)
                {
                    var placed = (GameObject)PrefabUtility.InstantiatePrefab(placedAsset);
                    placed.name = "Mine";
                    Undo.RegisterCreatedObjectUndo(placed, "Place");
                }
                yield return Until(() => SharedRow(GameObject.Find("Mine")) != null && teammate.Rows.Values.Any(row => row.name == "Mine"), "the instance");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var rows = teammate.Rows.Count;
                // Joining looks at the Prefabs earlier when something was deleted in the Session.
                var gone = teammate.Create("Gone", string.Empty);
                yield return Until(() => GameObject.Find("Gone") != null && teammate.IsAnswered, "the teammate's object");
                teammate.Delete(gone);
                yield return Until(() => GameObject.Find("Gone") == null && teammate.IsAnswered, "its deletion");

                if (isAway) yield return live.Drop();
                DescribeBroken(ground.scene);
                var restore = TakeAway(AssetDatabase.GetAssetPath(asset));
                DescribeBroken(ground.scene);
                if (isAway) TeamForgeConnectionService.Connect();
                // In a Scene that was not saved since, Unity leaves the objects and their IDs as they were, but not those of a nested Prefab.
                var goesOn = isPlacedNow && !isAway && !isNested;
                if (!goesOn)
                {
                    yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that something is missing");
                    Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("'Mine'").And.Contain("휴지통"));
                }
                for (var end = EditorApplication.timeSinceStartup + 2.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows.Count, Is.EqualTo(rows), "Nobody deleted it.");
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.EqualTo(!goesOn));
                Undo.RecordObject(ground, "Rename");
                ground.name = "Ground at last";

                if (isMeant)
                    foreach (var root in ground.scene.GetRootGameObjects())
                        if (root != ground) Undo.DestroyObjectImmediate(root);
                if (!isMeant) restore();
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && TeamForgeHierarchySyncService.SnapshotReady &&
                    teammate.Rows[groundId].name == "Ground at last" && teammate.Rows.Count == (isMeant ? 1 : rows), "the Editor to go on by itself");
                yield return live.UntilSameAsServer(ground.scene);
                Assert.That(GameObject.Find("Mine") != null && GameObject.Find("Mine").GetComponentInChildren<Light>() != null, Is.EqualTo(!isMeant));
                Assert.That(teammate.Refusals, Is.Empty);
                if (isNested) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(placedAsset));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Found by two Editors at work: sharing of objects stopped for good.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AnInstanceThatWasMadeIntoAVariantWhichIsGoneIsSharedOnceThatIsBack([Values] bool isSaved)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Ground");
                PrefabUtility.InstantiatePrefab(asset).name = "Mine";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-variant-gone");
                yield return Until(() => SharedRow(GameObject.Find("Mine")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var ground = GameObject.Find("Ground");
                var groundId = SharedRow(ground).ObjectId;
                var rows = teammate.Rows.Count;
                yield return live.Drop();
                var path = $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab";
                PrefabUtility.SaveAsPrefabAssetAndConnect(GameObject.Find("Mine"), path, InteractionMode.UserAction);
                if (isSaved) Assert.That(EditorSceneManager.SaveScene(ground.scene), Is.True);
                var variant = AssetDatabase.AssetPathToGUID(path);
                var restore = TakeAway(path);
                Undo.RecordObject(ground, "Rename");
                ground.name = "Ground at last";
                TeamForgeConnectionService.Connect();
                yield return Until(() => teammate.Rows[groundId].name == "Ground at last", "the rest to be shared");
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.False);

                restore();
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && TeamForgeHierarchySyncService.SnapshotReady && teammate.Rows.Count == rows &&
                    teammate.Rows.Values.Any(row => row.name == "Mine" && row.prefabAssetGuid == variant), "the instance of the Variant");
                yield return live.UntilSameAsServer(ground.scene);
                Assert.That(GameObject.Find("Mine").GetComponentInChildren<Light>(), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // The instances are found broken only when the Scene is opened again.
        [UnityTest]
        public IEnumerator RealServer_WhoDeletesAPrefabOfAClosedSceneDoesNotDeleteItsInstances()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-closed");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var asset = SaveTower();
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                PrefabUtility.InstantiatePrefab(asset, cave).name = "Mine";
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Mine")) != null && teammate.IsAnswered, "the second Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Mine")).SceneId;
                int Shared() => teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId);
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var rows = Shared();
                Assert.That(rows, Is.GreaterThan(1));
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                EditorSceneManager.CloseScene(cave, true);
                yield return null;

                var restore = TakeAway(AssetDatabase.GetAssetPath(asset));
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that something is missing");
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("휴지통"));
                Assert.That(Shared(), Is.EqualTo(rows), "Nobody deleted it.");

                restore();
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && TeamForgeHierarchySyncService.SnapshotReady && teammate.IsAnswered, "the Editor to go on by itself");
                yield return live.UntilSameAsServer(cave);
                Assert.That(Shared(), Is.EqualTo(rows));
                Assert.That(GameObject.Find("Mine").GetComponentInChildren<Light>(), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Many a Project has one in an old Scene. It is no reason to stop, also not when other instances are deleted.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AnInstanceThatWasBrokenBeforeTheSessionDisturbsNothing()
        {
            GameObject lost = null, kept = null;
            using (var live = new SavedSceneSession(() =>
            {
                (lost, kept) = (SaveTower(), SaveTower());
                foreach (var name in new[] { "Ground", "Plain" }) new GameObject(name);
                PrefabUtility.InstantiatePrefab(lost).name = "Broken";
                foreach (var name in new[] { "Whole", "Second" }) PrefabUtility.InstantiatePrefab(kept).name = name;
            }, delayMilliseconds: 60))
            {
                var path = SceneManager.GetActiveScene().path;
                TakeAway(AssetDatabase.GetAssetPath(lost));
                var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                var broken = scene.GetRootGameObjects().First(PrefabUtility.IsPrefabAssetMissing);
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-broken");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var ground = GameObject.Find("Ground");
                var groundId = SharedRow(ground).ObjectId;
                teammate.SceneId = SharedRow(ground).SceneId;
                bool Has(string name) => teammate.Rows.Values.Any(row => row.name == name);

                Undo.DestroyObjectImmediate(GameObject.Find("Whole"));
                yield return Until(() => !Has("Whole") && teammate.Rows.Values.Count(row => row.name == "Lamp") == 1 && teammate.IsAnswered, "the whole one to be deleted for everyone");
                yield return live.Drop();
                Undo.DestroyObjectImmediate(GameObject.Find("Plain"));
                Undo.RecordObject(ground, "Rename");
                ground.name = "Ground at last";
                teammate.Create("Theirs", string.Empty);
                TeamForgeConnectionService.Connect();
                yield return Until(() => teammate.Rows[groundId].name == "Ground at last" && !Has("Plain") && GameObject.Find("Theirs") != null && teammate.IsAnswered,
                    "what both did meanwhile");
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.False);

                // One that breaks now is told from it, and given up on its own.
                TakeAway(AssetDatabase.GetAssetPath(kept));
                yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that something is missing");
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(false), Does.Contain("'Second'"));
                Undo.DestroyObjectImmediate(scene.GetRootGameObjects().First(root => root != broken && PrefabUtility.IsPrefabAssetMissing(root)));
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && !Has("Second") && !Has("Lamp") && teammate.IsAnswered, "the second one to be deleted for everyone");

                Undo.DestroyObjectImmediate(broken);
                for (var end = EditorApplication.timeSinceStartup + 2.5; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Values.Select(row => row.name), Is.EquivalentTo(new[] { "Ground at last", "Theirs" }));
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
                LogAssert.ignoreFailingMessages = false;
            }
        }

        // Everyone has the broken object in the file of the Scene, and the file of the Prefab reaches them all: each shared one of their own.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ABrokenInstanceWhosePrefabIsBackIsThereOnceForEveryone([Values("here", "teammate", "both")] string first)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Ground");
                PrefabUtility.InstantiatePrefab(asset).name = "Old";
            }, delayMilliseconds: 60))
            {
                var ids = new Dictionary<string, string>();
                foreach (var part in GameObject.Find("Old").GetComponentsInChildren<Transform>(true))
                {
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(part.gameObject, out var fileId), Is.True);
                    ids.Add(part.name, TeamForgeHierarchySyncService.NameInFile(fileId));
                }
                var copy = AssetDatabase.GetAssetPath(asset);
                var path = SceneManager.GetActiveScene().path;
                var teammate = live.Teammate;
                var place = teammate.PlacementOf("Old", asset, name => ids[name]);
                var restore = TakeAway(copy);
                var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-healed");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && TeamForgeAssetEditService.IsReady, "the Session");
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;
                Assert.That(teammate.Rows.Count, Is.EqualTo(1));
                if (first == "teammate")
                {
                    place();
                    yield return Until(() => TeamForgeHierarchySyncService.IsStopped, "the Editor to say that something is missing");
                }
                restore();
                if (first == "both") place();
                yield return Until(() => !TeamForgeHierarchySyncService.IsStopped && TeamForgeHierarchySyncService.SnapshotReady && teammate.IsAnswered &&
                    teammate.Rows.Count == ids.Count + 1, "the instance");
                for (var end = EditorApplication.timeSinceStartup + 2.0; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.UntilSameAsServer(scene);
                Assert.That(ids.Values, Is.SubsetOf(teammate.Rows.Keys));
                Assert.That(scene.GetRootGameObjects().Select(root => root.name), Is.EquivalentTo(new[] { "Ground", "Old" }));
                Assert.That(GameObject.Find("Old").GetComponentInChildren<Light>(), Is.Not.Null);
                // This Editor can have been first.
                Assert.That(teammate.Refusals.FindAll(refusal => !refusal.StartsWith("object_exists")), Is.Empty);
                AssetDatabase.DeleteAsset(copy);
            }
        }

        // What it returns puts the file back, as out of the trash. Unity says what is broken without it.
        private static Action TakeAway(string path)
        {
            LogAssert.ignoreFailingMessages = true;
            var putBack = PutInTrash(path);
            return () =>
            {
                putBack();
                LogAssert.ignoreFailingMessages = false;
            };
        }

        private static void DescribeBroken(Scene scene)
        {
            foreach (var target in AllIn(scene))
            {
                var handle = PrefabUtility.GetPrefabInstanceHandle(target);
                var source = handle == null ? null : new SerializedObject(handle).FindProperty("m_SourcePrefab");
                Debug.Log($"DIAG broken '{target.name}' missing {PrefabUtility.IsPrefabAssetMissing(target)} {PrefabUtility.GetPrefabInstanceStatus(target)} id {GlobalObjectId.GetGlobalObjectIdSlow(target)} " +
                    $"source {(source == null ? "none" : "some")} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(target)}'");
            }
        }

        private static Action PutInTrash(string path)
        {
            var (bytes, meta) = (File.ReadAllBytes(path), File.ReadAllText(path + ".meta"));
            var (written, metaWritten) = (File.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(path + ".meta"));
            Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
            return () =>
            {
                // A teammate can have brought it back.
                if (File.Exists(path)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path + ".meta", meta);
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, written);
                File.SetLastWriteTimeUtc(path + ".meta", metaWritten);
                AssetDatabase.ImportAsset(path);
            };
        }

        // Found by two Editors at work: it was taken for another copy of the Prefab, and sharing stopped.
        [UnityTest]
        public IEnumerator RealServer_AnInstanceUnpackedHereMakesRoomForWhatATeammateMadeBeforeIt([Values] bool isDeleted)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-unpacked");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets");

                live.Paused = true;
                teammate.Create("Theirs", string.Empty, (message, _) => message.siblingIndex = 0);
                yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 7, "the teammate's object");
                var saved = GameObject.Find("Saved");
                if (isDeleted) Undo.DestroyObjectImmediate(saved);
                else PrefabUtility.UnpackPrefabInstance(saved, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction);
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                live.Paused = false;

                yield return Until(() => GameObject.Find("Theirs") != null && teammate.Rows.Count == (isDeleted ? 1 : 7) &&
                    teammate.Rows.Values.All(row => string.IsNullOrEmpty(row.prefabAssetGuid)), "both");
                yield return live.UntilSameAsServer(GameObject.Find("Theirs").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Found by two Editors at work: the part was not shared yet, so what is in it was missed, and sharing stopped.
        [UnityTest]
        public IEnumerator RealServer_WhatWasPutInANewPartStaysWhenATeammateDeletesTheInstance()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-new-part-deleted");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                var saved = GameObject.Find("Saved");
                var scene = saved.scene;
                teammate.SceneId = SharedRow(saved).SceneId;
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets");

                live.Paused = true;
                teammate.Delete(SharedRow(saved).ObjectId);
                yield return Until(() => teammate.IsAnswered && teammate.Rows.Count == 0, "the teammate's deletion");
                var path = AssetDatabase.GetAssetPath(asset);
                var root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    new GameObject("Roof").transform.SetParent(root.transform, false);
                    PrefabUtility.SaveAsPrefabAsset(root, path);
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
                var mine = new GameObject("Mine");
                mine.transform.SetParent(Inside("Saved", "Roof").transform, false);
                Undo.RegisterCreatedObjectUndo(mine, "Create Mine");
                live.Paused = false;

                yield return Until(() => saved == null && mine != null && SharedRow(mine) != null && teammate.Rows.Count == 1, "what is left");
                Assert.That(mine.transform.parent == null, Is.True);
                Assert.That(teammate.Rows.Values.Single().name, Is.EqualTo("Mine"));
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_APrefabChangedRightAfterItsInstanceArrivedIsTheSameForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-changed-at-once");
                yield return Until(() => SharedRow(Inside("Saved", "Base")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                teammate.Place("Theirs", asset);
                var path = AssetDatabase.GetAssetPath(asset);
                var isChanged = false;
                void Change()
                {
                    if (isChanged || GameObject.Find("Theirs") == null || SharedRow(Inside("Theirs", "Base")) == null) return;
                    isChanged = true;
                    var root = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        root.transform.Find("Base").localPosition = new Vector3(0f, 7f, 0f);
                        PrefabUtility.SaveAsPrefabAsset(root, path);
                    }
                    finally { PrefabUtility.UnloadPrefabContents(root); }
                }
                // In the very moment it is here.
                TeamForgeHierarchySyncService.Changed += Change;
                try { yield return Until(() => isChanged, "the teammate's instance"); }
                finally { TeamForgeHierarchySyncService.Changed -= Change; }

                yield return Until(() => SharedRow(Inside("Theirs", "Base"))?.Transform.LocalPosition.y == 7f && SharedRow(Inside("Saved", "Base"))?.Transform.LocalPosition.y == 7f,
                    "the new place of the part");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // As a tool does, which selects nothing before.
        [UnityTest]
        public IEnumerator RealServer_AComponentRemovedFromATeammatesNewInstanceIsRemovedForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-removed-at-once");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Rock")).SceneId;
                teammate.Place("Theirs", asset);
                yield return Until(() => GameObject.Find("Theirs") != null && SharedRow(Inside("Theirs", "Middle")) != null, "the teammate's instance");
                var middle = Inside("Theirs", "Middle");
                Undo.DestroyObjectImmediate(middle.GetComponent<TeamForgeComponentEditProbe>());
                yield return Until(() => SharedRow(middle).ComponentEdits is { } edits && Array.Exists(edits, edit => TeamForgeComponentEdits.IsRemoval(edit) &&
                    edit.type.Contains(nameof(TeamForgeComponentEditProbe))), "the removal");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Applying it makes the Rope another object for everyone. The file of the Scene has it as it was before.
        [UnityTest]
        public IEnumerator RealServer_ASceneOpenedAgainWithoutSavingHasWhatWasAppliedToAPrefabOnce()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 20))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-applied");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 6,
                    "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                teammate.Create("Rope", SharedRow(Inside("Saved", "Top")).ObjectId);
                yield return Until(() => SharedRow(Inside("Saved", "Top/Rope")) != null, "the Rope");
                var before = SharedRow(Inside("Saved", "Top/Rope")).ObjectId;
                UnityEditor.SceneManagement.EditorSceneManager.SaveScene(GameObject.Find("Saved").scene);

                PrefabUtility.ApplyPrefabInstance(GameObject.Find("Saved"), InteractionMode.UserAction);
                yield return Until(() => SharedRow(Inside("Saved", "Top/Rope")) is { } row && row.ObjectId != before && teammate.Rows.ContainsKey(row.ObjectId),
                    "the instance to be renewed");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-applied");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);
                Assert.That(Inside("Saved", "Top").transform.childCount, Is.EqualTo(1));
                Assert.That(teammate.Rows.Count, Is.EqualTo(7));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // What the teammate moves is a part of the Prefab here by then.
        [UnityTest]
        public IEnumerator RealServer_AnObjectMovedOutOfAnInstanceWhileThatIsAppliedIsTheSameForEveryone()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
                new GameObject("Box");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moved-out");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 7,
                    "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Saved")).SceneId;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                teammate.Create("Rope", SharedRow(Inside("Saved", "Top")).ObjectId);
                yield return Until(() => SharedRow(Inside("Saved", "Top/Rope")) != null, "the Rope");
                var ropeId = SharedRow(Inside("Saved", "Top/Rope")).ObjectId;
                teammate.Create("Knot", ropeId);
                yield return Until(() => SharedRow(Inside("Saved", "Top/Rope/Knot")) != null, "the Knot");

                teammate.Reparent(ropeId, SharedRow(GameObject.Find("Box")).ObjectId);
                PrefabUtility.ApplyPrefabInstance(GameObject.Find("Saved"), InteractionMode.UserAction);
                yield return Until(() => SharedRow(Inside("Box", "Rope/Knot")) != null && SharedRow(Inside("Saved", "Top/Rope/Knot")) != null,
                    "both to have a Rope");
                yield return live.UntilSameAsServer(GameObject.Find("Saved").scene);
                Assert.That(SharedRow(Inside("Box", "Rope")).ObjectId, Is.EqualTo(ropeId));
                Assert.That(teammate.Rows.Count, Is.EqualTo(11));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        private static bool HasTitle(ProtocolTeammate teammate, string id, string title) => teammate.Rows.TryGetValue(id, out var row) && row.componentEdits != null &&
            row.componentEdits.Any(edit => edit.values != null && edit.values.Any(value => value.path == "title" && value.value == title));

        // Whoever changed the Prefab makes its instances anew, as their rows say.
        [UnityTest]
        public IEnumerator RealServer_WhatIChangeInAnInstanceWhosePrefabATeammateChangedGoesOutAtOnce()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                var path = AssetDatabase.GetAssetPath(asset);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-edit-instance");
                yield return Until(() => TeamForgeAssetEditService.IsReady && teammate.Rows.Count == 6 && SharedRow(GameObject.Find("Saved")) != null, "the saved Scene");
                var saved = GameObject.Find("Saved");
                var scene = saved.scene;
                var probe = saved.transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>();
                var (first, middle) = (SharedRow(saved).ObjectId, SharedRow(probe.gameObject).ObjectId);
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                var text = File.ReadAllText(path).Replace("\r\n", "\n");
                teammate.MakeAsset(TeamForgeAssetReference.Of(asset), path, text.Replace("m_Name: Top", "m_Name: Antenna"), TeamForgeNewAssets.HashOf(text));
                yield return Until(() => saved.transform.Find("Antenna") != null, "the teammate's Prefab");
                Undo.RecordObject(probe, "Edit");
                probe.title = "mine";
                Undo.RecordObject(saved, "Rename");
                saved.name = "My tower";
                Undo.RecordObject(probe.gameObject, "Hide");
                probe.gameObject.SetActive(false);
                Undo.FlushUndoRecordObjects();
                yield return Until(() => HasTitle(teammate, middle, "mine") && teammate.Rows.TryGetValue(first, out var row) && row.name == "My tower" &&
                    teammate.Rows.TryGetValue(middle, out var part) && part.activeState == "inactive", "all changes, before the instance is made anew");
                yield return Until(() => SharedRow(saved) is { } renewed && renewed.ObjectId != first &&
                    SharedRow(saved.transform.Find("Antenna").gameObject) != null, "the renewed instance");
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Values.Count(one => one.name == "My tower"), Is.EqualTo(1));
                Assert.That(probe.title, Is.EqualTo("mine"));
                Assert.That(probe.gameObject.activeSelf, Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatATeammateChangesInInstancesThatAreMadeAnewStays()
        {
            const int Count = 24;
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                for (var index = 0; index < Count; index++) PrefabUtility.InstantiatePrefab(asset).name = "Tower " + index;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-renewed-instances");
                yield return Until(() => TeamForgeAssetEditService.IsReady && teammate.Rows.Count == Count * 6 && SharedRow(GameObject.Find("Tower 0")) != null, "the saved Scene");
                var towers = Enumerable.Range(0, Count).Select(index => GameObject.Find("Tower " + index)).ToArray();
                var roots = towers.Select(tower => SharedRow(tower).ObjectId).ToArray();
                var middles = towers.Select(tower => SharedRow(tower.transform.Find("Middle").gameObject).ObjectId).ToArray();
                teammate.SceneId = SharedRow(towers[0]).SceneId;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                using (var edit = new PrefabUtility.EditPrefabContentsScope(AssetDatabase.GetAssetPath(asset)))
                    new GameObject("Roof").transform.SetParent(edit.prefabContentsRoot.transform);
                var (named, titled) = (new HashSet<int>(), new HashSet<int>());
                void Look()
                {
                    for (var index = 0; index < Count; index++)
                    {
                        if (teammate.Rows.TryGetValue(roots[index], out var row) && row.name == "Theirs " + index) named.Add(index);
                        if (HasTitle(teammate, middles[index], "theirs " + index)) titled.Add(index);
                    }
                }
                // Last ones first, so that they meet those that are made anew.
                for (var index = Count - 1; index >= 0; index--)
                {
                    if (teammate.Rows.ContainsKey(roots[index])) teammate.Rename(roots[index], "Theirs " + index);
                    if (teammate.Rows.ContainsKey(middles[index])) teammate.SetText(middles[index], typeof(TeamForgeComponentEditProbe), "title", "theirs " + index);
                    for (var end = EditorApplication.timeSinceStartup + 0.05; EditorApplication.timeSinceStartup < end;)
                    {
                        yield return null;
                        Look();
                    }
                }
                for (var end = EditorApplication.timeSinceStartup + 60.0;
                    teammate.Rows.Values.Count(row => row.name == "Roof") != Count && EditorApplication.timeSinceStartup < end;)
                {
                    yield return null;
                    Look();
                }
                yield return live.UntilSameAsServer(towers[0].scene);
                Debug.Log($"~ accepted in time: {named.Count} names, {titled.Count} titles; refused {teammate.Refusals.Count}");
                Assert.That(named.Count + titled.Count, Is.GreaterThan(4));
                foreach (var index in named) Assert.That(towers[index].name, Is.EqualTo("Theirs " + index));
                foreach (var index in titled)
                    Assert.That(towers[index].transform.Find("Middle").GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("theirs " + index));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // As many trees or enemies as a level has, and something new in their Prefab.
        [UnityTest]
        public IEnumerator RealServer_AChangedPrefabReachesItsManyInstancesSoon()
        {
            const int Count = 60;
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                for (var index = 0; index < Count; index++) PrefabUtility.InstantiatePrefab(asset).name = "Tower " + index;
                for (var index = 0; index < 500; index++) new GameObject("Rock " + index, typeof(MeshFilter), typeof(MeshRenderer), typeof(BoxCollider));
            }, delayMilliseconds: 10))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-many-instances");
                yield return Until(() => TeamForgeAssetEditService.IsReady && teammate.Rows.Count == Count * 6 + 500, "the saved Scene to be shared");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var path = AssetDatabase.GetAssetPath(asset);
                var started = EditorApplication.timeSinceStartup;
                using (var edit = new PrefabUtility.EditPrefabContentsScope(path))
                    new GameObject("Roof").transform.SetParent(edit.prefabContentsRoot.transform);
                var (slowest, last, done) = (0.0, EditorApplication.timeSinceStartup, 0);
                while ((done = teammate.Rows.Values.Count(row => row.name == "Roof")) != Count && EditorApplication.timeSinceStartup < started + 120.0)
                {
                    yield return null;
                    slowest = Math.Max(slowest, EditorApplication.timeSinceStartup - last);
                    last = EditorApplication.timeSinceStartup;
                }
                Debug.Log($"~ {done} of {Count} instances have the new part after {EditorApplication.timeSinceStartup - started:0.0} s, slowest frame {slowest * 1000:0} ms");
                yield return live.UntilSameAsServer(GameObject.Find("Tower 0").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }
    }
}
