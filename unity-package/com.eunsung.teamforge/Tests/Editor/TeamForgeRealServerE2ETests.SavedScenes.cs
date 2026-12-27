using System;
using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Work that is only in the Scene file (#1143): done without a connection,
    // or not shared yet, and then Unity or the Scene was closed.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_WhatWasSavedWithoutAConnectionIsSharedAfterTheSceneWasClosed()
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
        public IEnumerator RealServer_WhatWaitedForATeammateIsSharedAfterTheSceneWasClosed()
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
    }
}
