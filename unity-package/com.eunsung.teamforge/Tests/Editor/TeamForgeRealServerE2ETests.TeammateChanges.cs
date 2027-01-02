using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Kind = EunSung.TeamForge.TeamForgeTeammateChanges.Kind;
using TakeBackResult = EunSung.TeamForge.TeamForgeHierarchySyncService.TakeBackResult;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static TeamForgeTeammateChanges.Change LastChange(Kind kind) => TeamForgeTeammateChanges.Changes.LastOrDefault(change => change.Kind == kind);

        private static void TakeBackLast(Kind kind)
        {
            var change = LastChange(kind);
            Assert.That(change, Is.Not.Null, kind.ToString());
            Assert.That(TeamForgeHierarchySyncService.TakeBack(change, false), Is.EqualTo(TakeBackResult.Done), kind.ToString());
            Assert.That(change.IsTakenBack, Is.True);
        }

        // Each is listed with who did it, and taking it back is an edit that everyone gets.
        [UnityTest]
        public IEnumerator RealServer_WhatATeammateChangedIsListedAndCanBeTakenBack()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Room");
                var box = new GameObject("Box", typeof(TeamForgeComponentEditProbe), typeof(BoxCollider));
                box.transform.localPosition = new Vector3(1f, 2f, 3f);
                box.GetComponent<TeamForgeComponentEditProbe>().title = "before";
                box.GetComponent<BoxCollider>().size = new Vector3(2f, 2f, 2f);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-changes");
                var (room, box) = (GameObject.Find("Room"), GameObject.Find("Box"));
                var probe = box.GetComponent<TeamForgeComponentEditProbe>();
                var scene = box.scene;
                yield return Until(() => SharedRow(box) != null, "the saved Scene to be shared");
                Assert.That(TeamForgeTeammateChanges.Changes, Is.Empty, "Nobody changed anything in this Session yet.");
                var id = SharedRow(box).ObjectId;

                teammate.Rename(id, "Crate");
                yield return Until(() => box.name == "Crate", "the new name");
                teammate.SetActive(id, TeamForgeHierarchyState.Inactive);
                yield return Until(() => !box.activeSelf, "it to be off");
                teammate.Reparent(id, SharedRow(room).ObjectId);
                yield return Until(() => box.transform.parent == room.transform, "its new place");
                teammate.Move(id, new Vector3(9f, 2f, 3f));
                yield return Until(() => box.transform.localPosition.x == 9f, "its new position");
                // Two in a row are one change.
                teammate.SetText(id, typeof(TeamForgeComponentEditProbe), "title", "almost");
                yield return Until(() => probe.title == "almost", "the first title");
                teammate.SetText(id, typeof(TeamForgeComponentEditProbe), "title", "after");
                yield return Until(() => probe.title == "after", "the second title");
                teammate.RemoveComponent(id, typeof(BoxCollider));
                yield return Until(() => box.GetComponent<BoxCollider>() == null, "the Collider to go");

                var kinds = TeamForgeTeammateChanges.Changes.Select(change => change.Kind).ToArray();
                Assert.That(kinds, Is.EqualTo(new[] { Kind.Renamed, Kind.Switched, Kind.Placed, Kind.Posed, Kind.Values, Kind.ComponentRemoved }), string.Join(" / ",
                    TeamForgeTeammateChanges.Changes.Select(change => TeamForgeTeammateChanges.Describe(change, false))));
                foreach (var change in TeamForgeTeammateChanges.Changes)
                {
                    Assert.That(change.By, Is.Not.Empty);
                    Debug.Log($"CHANGE {change.By}: {TeamForgeTeammateChanges.Describe(change, true)} | {TeamForgeTeammateChanges.Describe(change, false)}");
                }

                // While the teammate is at it, nobody else can.
                teammate.Select(id);
                yield return Until(() => IsLocked(box), "the teammate to have it selected");
                Assert.That(TeamForgeHierarchySyncService.TakeBack(LastChange(Kind.Renamed), false), Is.EqualTo(TakeBackResult.InUse));
                teammate.Deselect(id);
                yield return Until(() => !IsLocked(box), "the teammate to leave it");

                foreach (var kind in new[] { Kind.ComponentRemoved, Kind.Values, Kind.Posed, Kind.Placed, Kind.Switched, Kind.Renamed })
                {
                    TakeBackLast(kind);
                    for (var frame = 0; frame < 5; frame++) yield return null;
                }
                Assert.That((box.name, box.activeSelf, box.transform.parent == null, box.transform.localPosition, probe.title),
                    Is.EqualTo(("Box", true, true, new Vector3(1f, 2f, 3f), "before")));
                Assert.That(box.GetComponent<BoxCollider>()?.size, Is.EqualTo(new Vector3(2f, 2f, 2f)));
                Selection.activeObject = null;
                yield return live.UntilSameAsServer(scene);
                var row = teammate.Rows[id];
                Assert.That((row.name, row.activeState, row.parentObjectId, row.localPosition.x), Is.EqualTo(("Box", TeamForgeHierarchyState.Active, string.Empty, 1f)));
                Assert.That(HasShared(row.sceneId, id, "title", "before"), Is.True);

                // Changed here since: only when the user says so.
                teammate.SetText(id, typeof(TeamForgeComponentEditProbe), "speed", "5", TeamForgeComponentEdits.Number);
                yield return Until(() => probe.speed == 5f, "the teammate's speed");
                Edit(probe, "speed", property => property.floatValue = 6f);
                Assert.That(TeamForgeHierarchySyncService.TakeBack(LastChange(Kind.Values), false), Is.EqualTo(TakeBackResult.ChangedSince));
                Assert.That(probe.speed, Is.EqualTo(6f));
                Assert.That(TeamForgeHierarchySyncService.TakeBack(LastChange(Kind.Values), true), Is.EqualTo(TakeBackResult.Done));
                Assert.That(probe.speed, Is.EqualTo(1f));
                Undo.PerformUndo();
                Assert.That(probe.speed, Is.EqualTo(6f), "Undo is for this too.");
                Assert.That(LastChange(Kind.Values).IsTakenBack, Is.False);
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // So is what they change in a Material, in an asset with settings and in the Scene's own.
        [UnityTest]
        public IEnumerator RealServer_WhatATeammateChangedInAnAssetCanBeTakenBack()
        {
            Material paint = null;
            TeamForgeAssetEditProbe tuning = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                tuning = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Tuning.asset");
                tuning.numbers = new[] { 1, 2, 3 };
                EditorUtility.SetDirty(tuning);
                AssetDatabase.SaveAssetIfDirty(tuning);
                RenderSettings.fogDensity = 0.5f;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-changed-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                var (paintId, tuningId) = (TeamForgeAssetReference.Of(paint), TeamForgeAssetReference.Of(tuning));
                TeamForgeSceneEnvironment.Current(TeamForgeSceneEnvironment.LocalFileIds[0], out var fogId);

                teammate.EditAsset(paintId, typeof(Material), ("float:_Metallic", TeamForgeComponentEdits.Number, "0.75"), ("float:_TeamForgeNew", TeamForgeComponentEdits.Number, "4"));
                yield return Until(() => teammate.IsAnswered && paint.GetFloat("_Metallic") == 0.75f, "the teammate's Material");
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("title", TeamForgeComponentEdits.Text, "theirs"), ("numbers.Array.size", TeamForgeComponentEdits.Integer, "1"));
                yield return Until(() => teammate.IsAnswered && tuning.title == "theirs", "the teammate's settings");
                teammate.EditAsset(fogId, typeof(RenderSettings), ("m_FogDensity", TeamForgeComponentEdits.Number, "0.75"));
                yield return Until(() => teammate.IsAnswered && RenderSettings.fogDensity == 0.75f, "the teammate's fog");
                var changes = TeamForgeTeammateChanges.Changes.Where(change => change.Kind == Kind.Asset).ToArray();
                foreach (var change in changes) Debug.Log($"CHANGE {change.By}: {TeamForgeTeammateChanges.Describe(change, true)} | {TeamForgeTeammateChanges.Describe(change, false)}");
                Assert.That(changes.Select(change => (change.Name, change.By.Length != 0)), Is.EqualTo(new[] { ("Paint", true), ("Tuning", true), (string.Empty, true) }));

                foreach (var change in changes) Assert.That(TeamForgeHierarchySyncService.TakeBack(change, false), Is.EqualTo(TakeBackResult.Done), change.Name);
                Assert.That((paint.GetFloat("_Metallic"), TeamForgeMaterialValues.Read(paint).ContainsKey("float:_TeamForgeNew"), RenderSettings.fogDensity), Is.EqualTo((0f, false, 0.5f)));
                Assert.That((tuning.title, string.Join(" ", tuning.numbers)), Is.EqualTo((ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>().title, "1 2 3")));
                yield return Until(() => teammate.AssetValue(paintId, "float:_Metallic") == "0" && teammate.AssetValue(tuningId, "numbers.Array.data[2]") == "3" &&
                    teammate.AssetValue(fogId, "m_FogDensity") == "0.5", "everyone to have what was there before");

                Undo.PerformUndo();
                Assert.That(RenderSettings.fogDensity, Is.EqualTo(0.75f));
                Assert.That(changes[2].IsTakenBack, Is.False);
                yield return Until(() => teammate.AssetValue(fogId, "m_FogDensity") == "0.75", "the Undo to be shared");
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // A Prefab or an animation as a whole, with its name of now.
        [UnityTest]
        public IEnumerator RealServer_AFileThatATeammateChangedCanBePutBack()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-changed-files");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var clip = NewAsset(new AnimationClip { frameRate = 60f }, "Walk.anim");
                var path = AssetDatabase.GetAssetPath(clip);
                var id = TeamForgeAssetReference.Of(clip);
                string Latest() => teammate.Files.FindLast(file => file.asset == id) is { } last ? TeamForgeNewAssets.Unpack(last.data) : string.Empty;
                float Rate() => AssetDatabase.LoadAssetAtPath<AnimationClip>(path).frameRate;
                yield return Until(() => Latest().Contains("m_SampleRate: 60"), "the new file");
                var mine = Latest();
                var (first, second) = (mine.Replace("m_SampleRate: 60", "m_SampleRate: 30"), mine.Replace("m_SampleRate: 60", "m_SampleRate: 12"));
                teammate.MakeAsset(id, path, first, TeamForgeNewAssets.HashOf(mine));
                yield return Until(() => teammate.IsAnswered && Rate() == 30f, "the teammate's change");
                teammate.MakeAsset(id, path, second, TeamForgeNewAssets.HashOf(first));
                yield return Until(() => teammate.IsAnswered && Rate() == 12f, "the one after it");
                var change = TeamForgeTeammateChanges.Changes.Single();
                Assert.That((change.Kind, change.Name, change.By.Length != 0), Is.EqualTo((Kind.File, "Walk.anim", true)));

                clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                clip.frameRate = 24f;
                EditorUtility.SetDirty(clip);
                Assert.That(TeamForgeHierarchySyncService.TakeBack(change, false), Is.EqualTo(TakeBackResult.Unsaved));
                AssetDatabase.SaveAssets();
                yield return Until(() => Latest().Contains("m_SampleRate: 24"), "the user's own change");
                Assert.That(TeamForgeHierarchySyncService.TakeBack(change, false), Is.EqualTo(TakeBackResult.ChangedSince));
                Assert.That(TeamForgeHierarchySyncService.TakeBack(change, true), Is.EqualTo(TakeBackResult.Done));
                Assert.That(Rate(), Is.EqualTo(60f));
                yield return Until(() => Latest().Contains("m_SampleRate: 60"), "everyone to have the first one again");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // With everything in it, as the Prefab instance that it was, and with what referred to it.
        [UnityTest]
        public IEnumerator RealServer_WhatATeammateDeletedCanBeBroughtBack()
        {
            GameObject rock = null;
            using (var live = new SavedSceneSession(() =>
            {
                var model = new GameObject("Rock", typeof(TeamForgeComponentEditProbe));
                new GameObject("Moss").transform.SetParent(model.transform, false);
                rock = PrefabUtility.SaveAsPrefabAsset(model, TemporaryFolder + "/Rock.prefab");
                Object.DestroyImmediate(model);
                var room = new GameObject("Room");
                var lamp = new GameObject("Lamp", typeof(Light));
                lamp.transform.SetParent(room.transform, false);
                lamp.transform.localPosition = new Vector3(0f, 3f, 0f);
                lamp.GetComponent<Light>().intensity = 4f;
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(rock);
                placed.transform.SetParent(room.transform, false);
                placed.GetComponent<TeamForgeComponentEditProbe>().title = "mine";
                PrefabUtility.RecordPrefabInstancePropertyModifications(placed.GetComponent<TeamForgeComponentEditProbe>());
                new GameObject("Door", typeof(TeamForgeComponentEditProbe)).GetComponent<TeamForgeComponentEditProbe>().target = lamp;
                new GameObject("Hall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-deleted");
                var door = GameObject.Find("Door").GetComponent<TeamForgeComponentEditProbe>();
                var scene = door.gameObject.scene;
                yield return Until(() => SharedRow(GameObject.Find("Hall")) != null, "the saved Scene to be shared");
                GameObject Root(string name) => scene.GetRootGameObjects().FirstOrDefault(target => target.name == name);

                // Turned off first, so it has to come back turned off.
                Root("Room").SetActive(false);
                yield return Until(() => SharedRow(Root("Room")).ActiveState == TeamForgeHierarchyState.Inactive, "the Room to be off for everyone");
                var count = scene.rootCount;
                teammate.Delete(SharedRow(Root("Room")).ObjectId);
                yield return Until(() => Root("Room") == null, "the Room to go");
                Assert.That(scene.rootCount, Is.EqualTo(count - 1), "The copy is in no Scene that is open.");
                Assert.That(door.target == null, Is.True);
                var deleted = LastChange(Kind.Deleted);
                Assert.That((deleted.Name, deleted.Objects, deleted.By.Length != 0), Is.EqualTo(("Room", 4, true)));
                Debug.Log("CHANGE " + TeamForgeTeammateChanges.Describe(deleted, true) + " | " + TeamForgeTeammateChanges.Describe(deleted, false));
                // It is listed, and nothing of it reaches the Session.
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Values.Any(row => row.name == "Room"), Is.False);

                TakeBackLast(Kind.Deleted);
                var room = Root("Room");
                Assert.That((room.activeSelf, room.transform.GetSiblingIndex(), room.hideFlags), Is.EqualTo((false, 0, HideFlags.None)));
                var lamp = room.transform.Find("Lamp");
                Assert.That((lamp.localPosition, lamp.GetComponent<Light>().intensity), Is.EqualTo((new Vector3(0f, 3f, 0f), 4f)));
                var placed = room.transform.Find("Rock").gameObject;
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(placed), Is.EqualTo(rock));
                Assert.That(placed.GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("mine"));
                Assert.That(door.target, Is.EqualTo(lamp.gameObject), "What referred to the Lamp does again.");
                yield return live.UntilSameAsServer(scene);
                var back = teammate.Rows.Values.Single(row => row.name == "Room");
                Assert.That(teammate.Rows.Values.Count(row => row.parentObjectId == back.objectId), Is.EqualTo(2));
                Assert.That(HasShared(back.sceneId, SharedRow(door.gameObject).ObjectId, "target", "object:" + SharedRow(lamp.gameObject).ObjectId), Is.True);

                // Undo takes it away again, for everyone.
                Undo.PerformUndo();
                yield return Until(() => Root("Room") == null, "Undo");
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Values.Any(row => row.name == "Room"), Is.False);
                // And once more.
                TakeBackLast(Kind.Deleted);
                Assert.That((Root("Room").transform.childCount, door.target), Is.EqualTo((2, Root("Room").transform.Find("Lamp").gameObject)));
                yield return live.UntilSameAsServer(scene);

                // Made anew in the same place, as Undo and a changed Prefab do: nothing is gone.
                var listed = TeamForgeTeammateChanges.Changes.Count;
                teammate.Delete(SharedRow(Root("Hall")).ObjectId);
                yield return Until(() => Root("Hall") == null, "the Hall to go");
                Assert.That(TeamForgeTeammateChanges.Changes.Count, Is.EqualTo(listed + 1));
                teammate.Create("Hall", string.Empty);
                yield return Until(() => Root("Hall") != null, "the Hall to be back");
                Assert.That(TeamForgeTeammateChanges.Changes.Count, Is.EqualTo(listed));

                // Made and deleted again is nothing either.
                var id = teammate.Create("Passing", string.Empty);
                yield return Until(() => LastChange(Kind.Made)?.Name == "Passing", "a new object to be listed");
                teammate.Delete(id);
                yield return Until(() => Root("Passing") == null, "it to go");
                Assert.That(TeamForgeTeammateChanges.Changes.Count, Is.EqualTo(listed));
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
