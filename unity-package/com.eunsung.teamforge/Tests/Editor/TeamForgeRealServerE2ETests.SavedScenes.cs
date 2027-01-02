using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Work that is only in the Scene file (#1143): done without a connection,
    // or not shared yet, and then Unity or the Scene was closed.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatWasSavedWithoutAConnectionIsSharedAfterTheSceneWasClosed()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Shelf", "Crate", "Box", "Old", "Door" }) new GameObject(name);
                new GameObject("Lamp", typeof(TeamForgeComponentEditProbe));
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-saved");
                yield return Until(() => SharedRow(GameObject.Find("Lamp")) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Lamp")).SceneId;
                string IdOf(string name) => teammate.Rows.Values.Single(row => row.name == name).objectId;
                var (shelfId, crateId, lampId, doorId, oldId) = (IdOf("Shelf"), IdOf("Crate"), IdOf("Lamp"), IdOf("Door"), IdOf("Old"));
                Undo.RegisterCreatedObjectUndo(new GameObject("Made"), "Create");
                yield return Until(() => teammate.Rows.Count == 7 && teammate.IsAnswered, "a new object to be shared");
                var madeId = IdOf("Made");
                Assert.That(EditorSceneManager.SaveScene(GameObject.Find("Lamp").scene), Is.True);
                teammate.Rename(shelfId, "Tall shelf");
                yield return Until(() => GameObject.Find("Tall shelf") != null, "the teammate's name");

                // The file is older than the Session now, which is not an edit of this user.
                yield return live.LeaveAndReopen();
                Assert.That(GameObject.Find("Shelf"), Is.Not.Null);
                GameObject.Find("Crate").name = "Crate of mine";
                Undo.AddComponent<SpriteRenderer>(GameObject.Find("Crate of mine"));
                GameObject.Find("Door").transform.localPosition = new Vector3(3f, 1f, 0f);
                Undo.DestroyObjectImmediate(GameObject.Find("Box"));
                var mine = new GameObject("Mine");
                Undo.RegisterCreatedObjectUndo(mine, "Create");
                mine.transform.SetParent(GameObject.Find("Made").transform, false);
                var lamp = GameObject.Find("Lamp");
                Selection.activeGameObject = lamp;
                for (var end = EditorApplication.timeSinceStartup + 0.3; EditorApplication.timeSinceStartup < end;) yield return null;
                Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 7f);
                yield return null;
                Assert.That(EditorSceneManager.SaveScene(lamp.scene), Is.True);
                teammate.Delete(oldId);
                teammate.Create("Theirs", madeId);
                yield return Until(() => teammate.IsAnswered, "the teammate's edits");

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-saved");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Mine"), "what I made to be shared");
                yield return live.UntilSameAsServer(GameObject.Find("Lamp").scene);
                Assert.That(teammate.Rows[crateId].name, Is.EqualTo("Crate of mine"));
                Assert.That(teammate.Rows[crateId].componentEdits.Any(edit => edit.type.StartsWith("UnityEngine.SpriteRenderer,")), Is.True);
                Assert.That(TeamForgeHierarchySyncService.RecoveryRenameRows().Any(row => row.sceneId == teammate.SceneId), Is.False, "Nothing is left to review.");
                Assert.That(teammate.Rows[shelfId].name, Is.EqualTo("Tall shelf"));
                Assert.That(PositionOf(teammate.Rows[doorId]), Is.EqualTo(new Vector3(3f, 1f, 0f)));
                Assert.That(teammate.Rows.Values.Any(row => row.name == "Box"), Is.False);
                Assert.That(teammate.Rows[IdOf("Mine")].parentObjectId, Is.EqualTo(madeId));
                Assert.That(teammate.Rows[lampId].componentEdits.SelectMany(edit => edit.values).Any(value => value.path == "speed" && value.value == "7"), Is.True);
                Assert.That(GameObject.Find("Old") == null && GameObject.Find("Theirs") != null, Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // A teammate has its parent selected, so it waited here.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatWaitedForATeammateIsSharedAfterTheSceneWasClosed()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Group")))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-waited");
                var group = GameObject.Find("Group");
                yield return Until(() => SharedRow(group) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(group).SceneId;
                var groupId = SharedRow(group).ObjectId;
                teammate.Select(groupId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");
                var mine = new GameObject("Mine");
                mine.transform.SetParent(group.transform, false);
                Undo.RegisterCreatedObjectUndo(mine, "Create");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows.Count, Is.EqualTo(1));
                Assert.That(EditorSceneManager.SaveScene(group.scene), Is.True);

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-waited");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                Assert.That(GameObject.Find("Mine"), Is.Not.Null);
                teammate.Deselect(groupId);
                yield return Until(() => teammate.Rows.Count == 2, "what I made to be shared");
                yield return live.UntilSameAsServer(GameObject.Find("Mine").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Found by two Editors at work: every attempt to connect again was refused.
        [UnityTest]
        public IEnumerator RealServer_WhatWasDraggedToAnotherSceneStaysThereWhenATeammateDeletedItMeanwhile()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-dragged-and-deleted");
                var home = GameObject.Find("Ground").scene;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Shelf"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, $"{live.Folder}/Cave.unity"), Is.True);
                var rock = new GameObject("Rock");
                SceneManager.MoveGameObjectToScene(rock, home);
                new GameObject("Moss").transform.SetParent(rock.transform, false);
                Undo.RegisterCreatedObjectUndo(rock, "Create");
                yield return Until(() => SharedRow(GameObject.Find("Shelf")) != null && SharedRow(GameObject.Find("Rock/Moss")) != null && teammate.IsAnswered, "both Scenes to be shared");
                var (caveId, rockId) = (SharedRow(GameObject.Find("Shelf")).SceneId, SharedRow(rock).ObjectId);
                teammate.SceneId = SharedRow(rock).SceneId;

                yield return live.Drop();
                teammate.Delete(rockId);
                yield return Until(() => teammate.IsAnswered && !teammate.Rows.ContainsKey(rockId), "the teammate's deletion");
                Undo.MoveGameObjectToScene(rock, cave, "Move");
                yield return live.Connect("ci-dragged-and-deleted");
                yield return Until(() => teammate.Rows.Values.Count(row => row.sceneId == caveId && (row.name == "Rock" || row.name == "Moss")) == 2, "it to be shared where it is now");
                Assert.That(rock != null && rock.scene == cave && rock.transform.Find("Moss") != null, Is.True);
                yield return live.UntilSameAsServer(home);
                yield return live.UntilSameAsServer(cave);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset($"{live.Folder}/Cave.unity");
            }
        }

        // Found by two Editors at work, with the same refusals. The file is from before the
        // Rock was made, so nothing there says that it was in that Scene.
        [UnityTest]
        public IEnumerator RealServer_WhatWasDraggedOutOfASceneThatIsOpenedAgainStaysWhereItIs([Values] bool isShape, [Values] bool isNoticedBefore)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-dragged-and-opened");
                var home = GameObject.Find("Ground").scene;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Shelf"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, $"{live.Folder}/Cave.unity"), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Shelf")) != null, "the other Scene to be shared");
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                var rock = isShape ? GameObject.CreatePrimitive(PrimitiveType.Cube) : new GameObject("Rock");
                rock.name = "Rock";
                SceneManager.MoveGameObjectToScene(rock, cave);
                Undo.RegisterCreatedObjectUndo(rock, "Create");
                yield return Until(() => SharedRow(rock) != null && teammate.IsAnswered, "the Rock to be shared");
                var (caveId, homeId) = (SharedRow(rock).SceneId, SharedRow(GameObject.Find("Ground")).SceneId);

                yield return live.Drop();
                Undo.MoveGameObjectToScene(rock, home, "Move");
                if (isNoticedBefore)
                    typeof(TeamForgeHierarchySyncService).GetMethod("FollowObjectsDraggedOffline", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
                EditorSceneManager.CloseScene(cave, true);
                cave = EditorSceneManager.OpenScene($"{live.Folder}/Cave.unity", OpenSceneMode.Additive);
                yield return live.Connect("ci-dragged-and-opened");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.Rows.Values.Any(row => row.sceneId == homeId && row.name == "Rock"), "it to be shared where it is now");
                yield return live.UntilSameAsServer(home);
                yield return live.UntilSameAsServer(cave);
                Assert.That(rock != null && rock.scene == home, Is.True);
                // A shared shape is only deleted from TeamForge's own menu.
                if (!isShape) Assert.That(teammate.Rows.Values.Any(row => row.sceneId == caveId && row.name == "Rock"), Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset($"{live.Folder}/Cave.unity");
            }
        }

        // As in a duplicated Scene. Unity gives one of the two another number when the Scene is saved,
        // and that is the one that was there before.
        [UnityTest]
        public IEnumerator RealServer_AnObjectFromACopyOfTheSceneTakesNothingFromTheOneItWasCopiedFrom(
            [Values("connected", "disconnected", "opened without a connection")] string when, [Values] bool isSaved, [Values] bool isPrefab)
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Shelf", "Crate" }) new GameObject("Leaf").transform.SetParent(new GameObject(name).transform, false);
                if (isPrefab)
                    PrefabUtility.SaveAsPrefabAssetAndConnect(GameObject.Find("Crate"), $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab", InteractionMode.AutomatedAction);
            }, delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-same-numbers");
                var home = GameObject.Find("Crate").scene;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Crate/Leaf")) != null && teammate.Rows.Count == 4, "the Session");
                var cavePath = $"{live.Folder}/Cave.unity";
                Assert.That(AssetDatabase.CopyAsset(home.path, cavePath), Is.True);
                var cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                var moved = cave.GetRootGameObjects().First(root => root.name == "Crate");
                moved.name = "Crate of the copy";
                yield return Until(() => SharedRow(moved) != null && teammate.Rows.Count == 8 && teammate.IsAnswered, "both Scenes to be shared");
                var crate = home.GetRootGameObjects().First(root => root.name == "Crate");
                teammate.SceneId = SharedRow(crate).SceneId;

                var isConnected = when == "connected";
                if (!isConnected) yield return live.Drop();
                if (when == "opened without a connection")
                {
                    Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                    Assert.That(EditorSceneManager.SaveScene(home), Is.True);
                    home = EditorSceneManager.OpenScene(home.path, OpenSceneMode.Single);
                    cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                    crate = home.GetRootGameObjects().First(root => root.name == "Crate");
                    moved = cave.GetRootGameObjects().First(root => root.name == "Crate of the copy");
                }
                Undo.MoveGameObjectToScene(moved, home, "Move");
                crate.transform.localPosition = new Vector3(4f, 0f, 0f);
                if (isConnected) yield return Until(() => teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId) == 6, "what was dragged to be shared");
                if (isSaved) Assert.That(EditorSceneManager.SaveScene(home), Is.True);
                if (isConnected) yield return live.Drop();
                yield return live.Connect("ci-same-numbers");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.IsAnswered && teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId) == 6, "all of it to be shared");
                yield return live.UntilSameAsServer(home);
                yield return live.UntilSameAsServer(cave);
                Assert.That(crate != null && moved != null && crate.scene == home && moved.scene == home, Is.True);
                Assert.That(home.GetRootGameObjects().Select(root => root.name + root.transform.childCount), Is.EquivalentTo(new[] { "Shelf1", "Crate1", "Crate of the copy1" }));
                Assert.That(crate.transform.localPosition.x, Is.EqualTo(4f));

                // Each is changed as itself.
                teammate.Move(SharedRow(crate).ObjectId, new Vector3(7f, 0f, 0f));
                teammate.Move(SharedRow(moved).ObjectId, new Vector3(9f, 0f, 0f));
                yield return Until(() => crate.transform.localPosition.x == 7f && moved.transform.localPosition.x == 9f, "the teammate's moves");
                Assert.That(EditorSceneManager.SaveScene(home), Is.True);
                yield return live.Drop();
                EditorSceneManager.CloseScene(cave, true);
                EditorSceneManager.OpenScene(home.path, OpenSceneMode.Single);
                yield return live.Connect("ci-same-numbers");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.IsAnswered, "the Session again");
                yield return live.UntilSameAsServer(GameObject.Find("Crate").scene);
                Assert.That(teammate.Rows.Values.Where(row => row.sceneId == teammate.SceneId).Select(row => row.name + row.localPosition.x),
                    Is.EquivalentTo(new[] { "Shelf0", "Leaf0", "Crate7", "Leaf0", "Crate of the copy9", "Leaf0" }));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // Unity can give what is new the number of what was deleted. That one is still there
        // for the teammate who has it selected, and the new one was taken for it.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatIsNewStaysWhatItIsWhileADeletionWaits([Values] bool isSavedBefore)
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                for (var index = 0; index < 3; index++) new GameObject("Lamp " + index);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-number-of-another");
                var scene = GameObject.Find("Rock").scene;
                yield return Until(() => SharedRow(GameObject.Find("Lamp 2")) != null && teammate.Rows.Count == 4, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Rock")).SceneId;
                var lamps = Enumerable.Range(0, 3).Select(index => SharedRow(GameObject.Find("Lamp " + index)).ObjectId).ToArray();
                for (var index = 0; index < 3; index++)
                {
                    var (lampId, theirs, mine) = (lamps[index], "Theirs " + index, "Mine " + index);
                    teammate.Select(lampId);
                    yield return Until(() => teammate.IsAnswered, "the teammate's selection");
                    Undo.DestroyObjectImmediate(GameObject.Find("Lamp " + index));
                    if (isSavedBefore) Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    yield return null;
                    teammate.Create(theirs, string.Empty);
                    Undo.RegisterCreatedObjectUndo(new GameObject(mine), "Create");
                    yield return Until(() => SharedRow(GameObject.Find(theirs)) != null && teammate.Rows.Values.Any(row => row.name == mine), "the new objects");
                    var ids = new[] { theirs, mine }.Select(name => teammate.Rows.Values.Single(row => row.name == name).objectId).ToArray();
                    Debug.Log("Numbers: " + string.Join(", ", new[] { theirs, mine }.Select(name => GlobalObjectId.GetGlobalObjectIdSlow(GameObject.Find(name)))) + " after " + lampId);
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                    teammate.Rename(ids[0], "Renamed " + index);
                    yield return Until(() => teammate.IsAnswered && GameObject.Find("Renamed " + index) != null, "the teammate's name");
                    Assert.That(teammate.Rows[lampId].name, Is.EqualTo("Lamp " + index));
                    Assert.That(SharedRow(GameObject.Find("Renamed " + index)).ObjectId, Is.EqualTo(ids[0]));
                    Assert.That(SharedRow(GameObject.Find(mine)).ObjectId, Is.EqualTo(ids[1]));
                    teammate.Deselect(lampId);
                    yield return Until(() => !teammate.Rows.ContainsKey(lampId), "the deletion to be shared");
                    Assert.That(ids.All(teammate.Rows.ContainsKey), Is.True);
                    yield return live.UntilSameAsServer(scene);
                }
                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-number-of-another");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return live.UntilSameAsServer(GameObject.Find("Rock").scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(7));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // The file says that this was changed while disconnected. It was shared since.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatWasSharedAfterItWasSavedIsNotSharedAgainEachTimeTheSceneIsOpened([Values] bool isDirty)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Jar", typeof(SpriteRenderer)), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-shared-once");
                var jar = GameObject.Find("Jar");
                var path = jar.scene.path;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(jar) != null && teammate.Rows.Count == 1, "the Session");
                var id = SharedRow(jar).ObjectId;
                teammate.SceneId = SharedRow(jar).SceneId;
                string Flipped(string axis) => teammate.Rows[id].componentEdits?.SelectMany(edit => edit.values).FirstOrDefault(value => value.path == "m_Flip" + axis)?.value;
                Selection.activeGameObject = jar;
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;

                yield return live.Drop();
                Undo.RecordObject(jar.GetComponent<SpriteRenderer>(), "Flip");
                jar.GetComponent<SpriteRenderer>().flipX = true;
                Undo.RecordObject(jar.transform, "Move");
                jar.transform.localPosition = new Vector3(2f, 0f, 0f);
                Undo.FlushUndoRecordObjects();
                Assert.That(EditorSceneManager.SaveScene(jar.scene), Is.True);
                yield return live.Connect("ci-shared-once");
                Selection.activeGameObject = null;
                yield return Until(() => Flipped("X") == "1" && teammate.Rows[id].localPosition.x == 2f && teammate.IsAnswered, "both changes to be shared");
                // Else what the teammate does marks the Scene as changed before its file is known to be shared.
                for (var end = EditorApplication.timeSinceStartup + (isDirty ? 0 : 2); EditorApplication.timeSinceStartup < end;) yield return null;
                yield return Until(() =>
                {
                    // Refused while this Editor still holds the lock that its move was sent with.
                    if (teammate.IsAnswered && Flipped("X") == "1") teammate.SetText(id, typeof(SpriteRenderer), "m_FlipX", "0", TeamForgeComponentEdits.Boolean);
                    return !jar.GetComponent<SpriteRenderer>().flipX && teammate.IsAnswered;
                }, "the teammate's change");

                for (var time = 0; time < 2; time++)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    yield return Until(() => GameObject.Find("Jar") is { } back && SharedRow(back) != null && !back.GetComponent<SpriteRenderer>().flipX, "the Scene as everyone has it");
                    for (var end = EditorApplication.timeSinceStartup + 1; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(Flipped("X"), Is.EqualTo("0"));
                    Assert.That(GameObject.Find("Jar").GetComponent<SpriteRenderer>().flipX, Is.False);
                }
                yield return live.UntilSameAsServer(GameObject.Find("Jar").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // The Scene shows what the teammate did since, so the file stays as it was saved. Its values are
        // only older, and what this user does in it after that is still an edit.
        // The Launcher opened a received Project, a layout group marked its Scene as changed, and
        // teammates had gone on meanwhile. Nobody has done anything here yet.
        [UnityTest]
        public IEnumerator RealServer_ASceneThatChangesItselfWhenOpenedIsNoReasonToRefuseAFirstJoin()
        {
            var (opened, edited) = (TeamForgeSceneEdits.OpenedByLauncher, TeamForgeSceneEdits.SomethingEdited);
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Crate", "Door" }) new GameObject(name);
            }))
            {
                if (IsPackagedHost) Assert.Ignore("Needs a second Session, to have forgotten the first.");
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-first-host");
                yield return Until(() => SharedRow(GameObject.Find("Door")) != null && teammate.Rows.Count == 2, "the Session");
                var (crateId, doorId) = (SharedRow(GameObject.Find("Crate")).ObjectId, SharedRow(GameObject.Find("Door")).ObjectId);
                teammate.SceneId = SharedRow(GameObject.Find("Door")).SceneId;
                yield return live.LeaveAndReopen();
                yield return SavedSceneSession.ConnectTo("http://127.0.0.1:" + EditorPort, live.ProjectId, live.SessionId + "-other", "ci-first-other");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "another Session");
                yield return live.LeaveAndReopen();

                teammate.Rename(doorId, "Door of theirs");
                teammate.Move(crateId, new Vector3(5f, 0f, 0f));
                yield return Until(() => teammate.IsAnswered, "what the teammate did");
                try
                {
                    (TeamForgeSceneEdits.OpenedByLauncher, TeamForgeSceneEdits.SomethingEdited) = (true, false);
                    EditorSceneManager.MarkSceneDirty(GameObject.Find("Door").scene);
                    yield return live.Connect("ci-first-guest");
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && GameObject.Find("Door of theirs") != null &&
                        GameObject.Find("Crate").transform.localPosition.x == 5f, "the Session's Scene");
                }
                finally { (TeamForgeSceneEdits.OpenedByLauncher, TeamForgeSceneEdits.SomethingEdited) = (opened, edited); }
                yield return live.UntilSameAsServer(GameObject.Find("Crate").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatTeammatesChangedSinceItWasSavedStaysWhenUnityStartsAgain()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Crate", "Door" }) new GameObject(name);
            }, delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-older-file");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Door")) != null && teammate.Rows.Count == 2, "the Session");
                var (crateId, doorId) = (SharedRow(GameObject.Find("Crate")).ObjectId, SharedRow(GameObject.Find("Door")).ObjectId);
                teammate.SceneId = SharedRow(GameObject.Find("Door")).SceneId;

                yield return live.Drop();
                Undo.RegisterCreatedObjectUndo(new GameObject("Mine"), "Create");
                GameObject.Find("Crate").SetActive(false);
                GameObject.Find("Door").name = "Door of mine";
                Assert.That(EditorSceneManager.SaveScene(GameObject.Find("Mine").scene), Is.True);
                yield return live.Connect("ci-older-file");
                yield return Until(() => teammate.Rows.Count == 3 && teammate.Rows[crateId].activeState == "inactive" && teammate.Rows[doorId].name == "Door of mine" && teammate.IsAnswered,
                    "what I did to be shared");
                var mineId = teammate.Rows.Values.Single(row => row.name == "Mine").objectId;
                teammate.Move(mineId, new Vector3(5f, 0f, 0f));
                teammate.SetActive(crateId, "active");
                teammate.Rename(doorId, "Door of theirs");
                yield return Until(() => GameObject.Find("Crate") != null && GameObject.Find("Door of theirs") != null && GameObject.Find("Mine").transform.localPosition.x == 5f && teammate.IsAnswered,
                    "what the teammate did");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;

                yield return live.LeaveAndReopen();
                Assert.That(GameObject.Find("Crate"), Is.Null);
                GameObject.Find("Door of mine").transform.localPosition = new Vector3(3f, 0f, 0f);
                yield return live.Connect("ci-older-file");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && PositionOf(teammate.Rows[doorId]).x == 3f && teammate.IsAnswered, "what I did in the file to be shared");
                yield return live.UntilSameAsServer(GameObject.Find("Mine").scene);
                Assert.That(teammate.Rows[crateId].activeState, Is.EqualTo("active"));
                Assert.That(teammate.Rows[doorId].name, Is.EqualTo("Door of theirs"));
                Assert.That(teammate.Rows.Count, Is.EqualTo(3));
                Assert.That(PositionOf(teammate.Rows[mineId]).x, Is.EqualTo(5f));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Teammates cannot open that Scene, so for them nothing may be deleted.
        [UnityTest]
        public IEnumerator RealServer_WhatIsDraggedToASceneOfMyOwnWithoutAConnectionStaysForTeammates()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Ground");
                new GameObject("Moss").transform.SetParent(new GameObject("Rock").transform, false);
            }, delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-dragged-away");
                var rock = GameObject.Find("Rock");
                var home = rock.scene;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(rock) != null && teammate.Rows.Count == 3, "the Session");
                var rockId = SharedRow(rock).ObjectId;
                var groundId = SharedRow(GameObject.Find("Ground")).ObjectId;
                var own = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);

                yield return live.Drop();
                Undo.MoveGameObjectToScene(rock, own, "Move");
                GameObject.Find("Ground").name = "Ground of mine";
                yield return live.Connect("ci-dragged-away");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.Rows[groundId].name == "Ground of mine" && teammate.IsAnswered, "the rest to be shared");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows.Values.Select(row => row.name), Is.EquivalentTo(new[] { "Ground of mine", "Rock", "Moss" }));
                Assert.That(rock != null && rock.scene == own, Is.True);

                Undo.MoveGameObjectToScene(rock, home, "Move");
                yield return Until(() => SharedRow(rock)?.ObjectId == rockId && teammate.IsAnswered, "it to be back");
                yield return live.UntilSameAsServer(home);
                Assert.That(teammate.Rows.Count, Is.EqualTo(3));
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(own, true);
            }
        }

        // The first attempt to come back fails before the shared Scene is here, and then Unity is closed.
        [UnityTest]
        public IEnumerator RealServer_WhatWasNotSentIsKeptWhenAConnectionFailsAtItsStart()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Jar", typeof(SpriteRenderer)), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-failed-start");
                var jar = GameObject.Find("Jar");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(jar) != null && teammate.Rows.Count == 1, "the Session");
                var id = SharedRow(jar).ObjectId;
                Selection.activeGameObject = jar;
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;

                yield return live.Drop();
                Undo.RecordObject(jar.GetComponent<SpriteRenderer>(), "Flip");
                jar.GetComponent<SpriteRenderer>().flipX = true;
                Undo.FlushUndoRecordObjects();
                yield return null;
                live.BreaksBefore = "hierarchy_snapshot";
                yield return live.Connect("ci-failed-start");
                yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to fail");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                live.BreaksBefore = null;
                Undo.AddComponent<BoxCollider2D>(jar);
                yield return null;
                Assert.That(EditorSceneManager.SaveScene(jar.scene), Is.True);

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-failed-start");
                yield return Until(() => teammate.Rows[id].componentEdits?.SelectMany(edit => edit.values).Any(value => value.path == "m_FlipX" && value.value == "1") == true &&
                    teammate.Rows[id].componentEdits.Any(edit => edit.type.StartsWith("UnityEngine.BoxCollider2D,")) && teammate.IsAnswered, "both changes to be shared");
                yield return live.UntilSameAsServer(GameObject.Find("Jar").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // The Session has the instance, and the file does not say so.
        [UnityTest]
        public IEnumerator RealServer_WhatIsTakenOutOfAPrefabThatWasSharedAsItsSceneClosedIsDeletedForEveryone()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-taken-out");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var tower = new GameObject("Tower");
                foreach (var name in new[] { "Base", "Top" }) new GameObject(name).transform.SetParent(tower.transform, false);
                new GameObject("Flag").transform.SetParent(tower.transform.Find("Top"), false);
                var asset = PrefabUtility.SaveAsPrefabAsset(tower, $"{live.Folder}/{Guid.NewGuid():N}.prefab");
                UnityEngine.Object.DestroyImmediate(tower);
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Jar"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Jar")) != null && teammate.IsAnswered, "the second Scene to be shared");
                var record = $"Library/TeamForge/saved-scenes/{SharedRow(GameObject.Find("Jar")).SceneId}.json";
                teammate.SceneId = SharedRow(GameObject.Find("Jar")).SceneId;

                var placed = (GameObject)PrefabUtility.InstantiatePrefab(asset, cave);
                Undo.RegisterCreatedObjectUndo(placed, "Place");
                TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(placed);
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                var asItWasSaved = File.ReadAllText(record);
                yield return Until(() => teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId) == 5 && teammate.IsAnswered, "the instance to be shared");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.Drop();
                EditorSceneManager.CloseScene(cave, true);
                File.WriteAllText(record, asItWasSaved);
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                Undo.DestroyObjectImmediate(cave.GetRootGameObjects().First(PrefabUtility.IsAnyPrefabInstanceRoot).transform.Find("Top").gameObject);
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);

                yield return live.Connect("ci-taken-out");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId) == 3 && teammate.IsAnswered,
                    "it to be gone for everyone");
                yield return live.UntilSameAsServer(cave);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // How its instance there changes is not known without the Scene, so the Prefab waits for it.
        [UnityTest]
        public IEnumerator RealServer_APrefabEditedWhileItsSceneWasClosedIsSharedOnceItIsOpened()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-closed-prefab");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var tower = new GameObject("Tower");
                new GameObject("Base").transform.SetParent(tower.transform, false);
                var path = $"{live.Folder}/{Guid.NewGuid():N}.prefab";
                var asset = PrefabUtility.SaveAsPrefabAsset(tower, path);
                UnityEngine.Object.DestroyImmediate(tower);
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Jar"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Jar")) != null && teammate.IsAnswered, "the second Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Jar")).SceneId;
                int InCave() => teammate.Rows.Values.Count(row => row.sceneId == teammate.SceneId);
                Undo.RegisterCreatedObjectUndo((GameObject)PrefabUtility.InstantiatePrefab(asset, cave), "Place");
                yield return Until(() => InCave() == 3 && teammate.IsAnswered, "the instance to be shared");
                yield return live.UntilSameAsServer(cave);
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                EditorSceneManager.CloseScene(cave, true);

                using (var edited = new PrefabUtility.EditPrefabContentsScope(path))
                    new GameObject("Middle").transform.SetParent(edited.prefabContentsRoot.transform, false);
                AssetDatabase.SaveAssets();
                for (var end = EditorApplication.timeSinceStartup + 2.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(InCave(), Is.EqualTo(3));
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => InCave() == 4 && teammate.Rows.Values.Any(row => row.name == "Middle") && teammate.IsAnswered, "the new part to be shared");
                yield return live.UntilSameAsServer(cave);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // Neither the new Component nor those of the new object are sent yet when the Scene closes.
        [UnityTest]
        public IEnumerator RealServer_ComponentsOfASceneThatIsSavedAndClosedAtOnceAreSharedOnceItIsOpenedAgain()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-closed-at-once");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Jar"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Jar")) != null && teammate.IsAnswered, "the second Scene to be shared");
                var caveId = SharedRow(GameObject.Find("Jar")).SceneId;
                File.Delete($"Library/TeamForge/saved-scenes/{caveId}.json");
                EditorSceneManager.CloseScene(cave, true);

                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => SharedRow(GameObject.Find("Jar")) != null, "the Scene to be back");
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(cube, cave);
                Undo.RegisterCreatedObjectUndo(cube, "Create");
                yield return Until(() => SharedRow(cube) != null, "the Cube to be shared");
                Undo.AddComponent<SpriteRenderer>(GameObject.Find("Jar"));
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                Assert.That(EditorSceneManager.CloseScene(cave, true), Is.True);
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;

                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                var renderer = GameObject.Find("Jar").GetComponent<SpriteRenderer>();
                Undo.RecordObject(renderer, "Flip");
                renderer.flipX = true;
                TeamForgeComponentEditDto Shared(string name, string type) =>
                    teammate.Rows.Values.First(row => row.name == name).componentEdits?.FirstOrDefault(edit => edit.type.StartsWith($"UnityEngine.{type},"));
                yield return Until(() => Shared("Jar", "SpriteRenderer") != null && Shared("Cube", "MeshRenderer") != null && teammate.IsAnswered, "the Components to be shared");
                Assert.That(Shared("Cube", "MeshRenderer").values.Any(value => value.path == "m_Materials.Array.data[0]"), Is.True);
                yield return Until(() => Shared("Jar", "SpriteRenderer").values.Any(value => value.path == "m_FlipX" && value.value == "1") && teammate.IsAnswered,
                    "what was changed as it was opened");
                Assert.That(renderer != null && renderer.flipX, Is.True);

                // Also when it was shared before.
                yield return live.UntilSameAsServer(cave);
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                EditorSceneManager.CloseScene(cave, true);
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                renderer = GameObject.Find("Jar").GetComponent<SpriteRenderer>();
                Undo.RecordObject(renderer, "Flip");
                renderer.flipY = true;
                yield return Until(() => Shared("Jar", "SpriteRenderer").values.Any(value => value.path == "m_FlipY" && value.value == "1") && teammate.IsAnswered,
                    "what was changed as it was opened again");
                yield return live.UntilSameAsServer(cave);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // It was turned as the connection ended, and the Scene is closed before that could be sent.
        [UnityTest]
        public IEnumerator RealServer_ATurnJustBeforeADropIsSharedWhenItsSceneIsClosedRightAfter()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-turned-at-drop");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Jar"), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Jar")) != null && teammate.IsAnswered, "the second Scene to be shared");
                var id = SharedRow(GameObject.Find("Jar")).ObjectId;
                var turn = 0;
                foreach (var isAnswered in new[] { true, false })
                    // At -1 the next connection ends too, when it has told where everything is and not yet what there is.
                    // At -2 the Scene stays open.
                    foreach (var frames in new[] { 0, 2, 8, 30, -1, -2 })
                    {
                        var what = $"{(isAnswered ? "answered" : "unanswered")}, closed after {frames} frames";
                        turn++;
                        var jar = GameObject.Find("Jar").transform;
                        Undo.RecordObject(jar, "Move");
                        jar.localPosition = new Vector3(0f, 0f, turn);
                        Undo.FlushUndoRecordObjects();
                        yield return Until(() => Mathf.Abs(teammate.Rows[id].localPosition.z - turn) < 0.01f, "the move, " + what);
                        // The teammate has it at once, and the answer to this Editor takes its time.
                        if (isAnswered) yield return Until(() => !TeamForgeTransformSyncService.HasMovesToSend, "the answer, " + what);
                        Undo.RecordObject(jar, "Turn");
                        jar.localRotation = Quaternion.Euler(0f, turn * 20f, 0f);
                        Undo.FlushUndoRecordObjects();
                        yield return null;
                        Assert.That(TeamForgeTransformSyncService.HasMovesToSend, Is.True, what);
                        yield return live.Drop();
                        if (frames < 0) live.BreaksBefore = "hierarchy_snapshot";
                        yield return live.Connect("ci-turned-at-drop");
                        for (var frame = 0; frame < frames; frame++) yield return null;
                        if (frames < 0) yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the second drop, " + what);
                        if (frames != -2)
                        {
                            Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                            Assert.That(EditorSceneManager.CloseScene(cave, true), Is.True);
                            for (var end = EditorApplication.timeSinceStartup + 0.3; EditorApplication.timeSinceStartup < end;) yield return null;
                            cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                        }
                        live.BreaksBefore = null;
                        if (frames < 0 && TeamForgeConnectionService.State != TeamForgeConnectionState.Connected) yield return live.Connect("ci-turned-at-drop");
                        yield return Until(() => teammate.Rows[id].localRotation is var now &&
                            Quaternion.Angle(new Quaternion(now.x, now.y, now.z, now.w), Quaternion.Euler(0f, turn * 20f, 0f)) < 0.1f, "the turn, " + what);
                        yield return Until(() => !TeamForgeTransformSyncService.HasMovesToSend && teammate.IsAnswered, "everything to be sent, " + what);
                        Assert.That(Quaternion.Angle(GameObject.Find("Jar").transform.localRotation, Quaternion.Euler(0f, turn * 20f, 0f)), Is.LessThan(0.1f), what);
                    }
                yield return live.UntilSameAsServer(cave);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // The other Scene stays open and connected all the time.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatWaitedInASceneGoesOnWhenItIsOpenedAgainWhileConnected()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground")))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-waited-in-cave");
                var home = GameObject.Find("Ground").scene;
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var shelf = new GameObject("Shelf");
                SceneManager.MoveGameObjectToScene(shelf, cave);
                foreach (var name in new[] { "Jar", "Rock" }) new GameObject(name).transform.SetParent(shelf.transform, false);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                var rock = GameObject.Find("Shelf/Rock");
                yield return Until(() => SharedRow(rock) != null, "the second Scene to be shared");
                var (caveId, shelfId, rockId) = (SharedRow(shelf).SceneId, SharedRow(shelf).ObjectId, SharedRow(rock).ObjectId);
                teammate.SceneId = caveId;
                teammate.Select(shelfId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");

                // Neither can leave or enter what the teammate has selected.
                Undo.SetTransformParent(rock.transform, null, "Move");
                Undo.MoveGameObjectToScene(rock, home, "Move");
                var leaf = new GameObject("Leaf");
                leaf.transform.SetParent(shelf.transform, false);
                Undo.RegisterCreatedObjectUndo(leaf, "Create");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows.ContainsKey(rockId), Is.True);
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                Assert.That(EditorSceneManager.CloseScene(cave, true), Is.True);
                teammate.Deselect(shelfId);
                teammate.Rename(shelfId, "Rack");
                yield return Until(() => teammate.IsAnswered, "the teammate's name for it");

                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => !teammate.Rows.ContainsKey(rockId) && teammate.Rows.Values.Any(row => row.name == "Leaf" && row.sceneId == caveId),
                    "what waited to be shared");
                yield return live.UntilSameAsServer(cave);
                yield return live.UntilSameAsServer(home);
                Assert.That(GameObject.Find("Rack/Jar"), Is.Not.Null);
                Assert.That(teammate.Rows.Values.Count(row => row.name == "Rock"), Is.EqualTo(1));
                Assert.That(rock != null && rock.scene == home, Is.True);

                // The file still says that they wait.
                Assert.That(EditorSceneManager.CloseScene(cave, true), Is.True);
                cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile == 0, "the Scene to be back");
                yield return live.UntilSameAsServer(cave);
                yield return live.UntilSameAsServer(home);
                foreach (var name in new[] { "Leaf", "Rock", "Jar" }) Assert.That(teammate.Rows.Values.Count(row => row.name == name), Is.EqualTo(1), name);
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // It was closed before there was a connection again, and what it has came with its file alone.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatWasSavedWithoutAConnectionInASceneOpenedLaterIsShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground")))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-opened-later");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var cavePath = $"{live.Folder}/Cave.unity";
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject("Jar", typeof(TeamForgeComponentEditProbe)), cave);
                foreach (var name in new[] { "Rock", "Old" }) SceneManager.MoveGameObjectToScene(new GameObject(name), cave);
                Assert.That(EditorSceneManager.SaveScene(cave, cavePath), Is.True);
                yield return Until(() => SharedRow(GameObject.Find("Old")) != null && teammate.IsAnswered, "the second Scene to be shared");
                var (caveId, jarId, rockId, oldId) = (SharedRow(GameObject.Find("Jar")).SceneId, SharedRow(GameObject.Find("Jar")).ObjectId,
                    SharedRow(GameObject.Find("Rock")).ObjectId, SharedRow(GameObject.Find("Old")).ObjectId);
                teammate.SceneId = caveId;

                foreach (var isDeleted in new[] { false, true })
                {
                    yield return live.Leave();
                    cave = SceneManager.GetSceneByPath(cavePath);
                    if (!isDeleted)
                    {
                        // Only this, as nothing else says that there is something to share.
                        Undo.RecordObject(GameObject.Find("Rock"), "Hide");
                        GameObject.Find("Rock").SetActive(false);
                    }
                    else
                    {
                        Edit(GameObject.Find("Jar").GetComponent<TeamForgeComponentEditProbe>(), "title", property => property.stringValue = "Honey");
                        Undo.AddComponent<Rigidbody>(GameObject.Find("Jar"));
                        Undo.DestroyObjectImmediate(GameObject.Find("Old"));
                    }
                    Undo.FlushUndoRecordObjects();
                    yield return null;
                    Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                    EditorSceneManager.CloseScene(cave, true);
                    yield return live.Connect("ci-opened-later");
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Session again");
                    teammate.Move(jarId, new Vector3(0f, isDeleted ? 2f : 1f, 0f));
                    yield return Until(() => teammate.IsAnswered, "the teammate's move");
                    cave = EditorSceneManager.OpenScene(cavePath, OpenSceneMode.Additive);
                    if (!isDeleted) yield return Until(() => teammate.Rows[rockId].activeState == TeamForgeHierarchyState.Inactive, "the hidden object");
                    else
                        yield return Until(() => !teammate.Rows.ContainsKey(oldId) && HasShared(caveId, jarId, "title", "Honey") &&
                            SharedRow(GameObject.Find("Jar")).ComponentEdits.Any(edit => edit.type.StartsWith("UnityEngine.Rigidbody,")), "what was changed in it");
                    yield return live.UntilSameAsServer(cave);
                    Assert.That(GameObject.Find("Jar").transform.localPosition.y, Is.EqualTo(isDeleted ? 2f : 1f));
                }
                Assert.That(teammate.Refusals, Is.Empty);
                EditorSceneManager.CloseScene(cave, true);
                AssetDatabase.DeleteAsset(cavePath);
            }
        }

        // Such as version control. What was known is of the file before that.
        [UnityTest]
        public IEnumerator RealServer_ASceneFileThatSomethingElseWroteFollowsTheSession()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate")))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-other-file");
                var crate = GameObject.Find("Crate");
                yield return Until(() => SharedRow(crate) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                Assert.That(EditorSceneManager.SaveScene(crate.scene), Is.True);
                var path = crate.scene.path;
                yield return live.Leave();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                File.WriteAllText(path, File.ReadAllText(path).Replace("m_Name: Crate", "m_Name: Older crate"));
                AssetDatabase.ImportAsset(path);
                EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                Assert.That(GameObject.Find("Older crate"), Is.Not.Null);
                yield return live.Connect("ci-other-file");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return Until(() => GameObject.Find("Crate") != null, "the Session's name");
                yield return live.UntilSameAsServer(GameObject.Find("Crate").scene);
                Assert.That(teammate.Rows.Values.Single().name, Is.EqualTo("Crate"));
            }
        }

        // "Discard changes" in the menu of a Scene. What everyone has deleted stays deleted.
        [UnityTest]
        public IEnumerator RealServer_DiscardingTheChangesOfASceneMakesNothingTwice([Values] bool isShared, [Values] bool deletesAll)
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp");
                new GameObject("Rock");
                new GameObject("Leaf");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-discard");
                yield return Until(() => teammate.Rows.Count == 3 && SharedRow(GameObject.Find("Rock")) != null, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Rock")).SceneId;
                Undo.DestroyObjectImmediate(GameObject.Find("Lamp"));
                if (deletesAll)
                {
                    Undo.DestroyObjectImmediate(GameObject.Find("Rock"));
                    Undo.DestroyObjectImmediate(GameObject.Find("Leaf"));
                }
                var left = deletesAll ? 0 : 2;
                if (isShared) yield return Until(() => teammate.Rows.Count == left, "the deletion");
                // The menu has no other name for scripts.
                var discard = typeof(EditorSceneManager).GetMethod("ReloadScene", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Scene) }, null);
                discard.Invoke(null, new object[] { SceneManager.GetActiveScene() });
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.UntilSameAsServer(SceneManager.GetActiveScene());
                // A deletion that was not shared yet may still have gone out as the Scene closed. Then it holds for both.
                Assert.That(teammate.Rows.Count, isShared ? Is.EqualTo(left) : Is.EqualTo(left).Or.EqualTo(3));
                Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(teammate.Rows.Count));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
