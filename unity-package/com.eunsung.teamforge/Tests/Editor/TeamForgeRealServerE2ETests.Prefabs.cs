using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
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
                yield return Until(() => SharedRow(placed)?.PrefabRemoved.Length == 1 && SharedRow(Inside("Placed", "Middle"))?.Rigidbody != null &&
                    SharedRow(Inside("Placed", "Middle")).ComponentEdits != null && SharedRow(Inside("Placed", "Middle/Lamp"))?.ComponentEdits != null,
                    "the changed instance");
                Assert.That(teammate.Rows[SharedRow(placed).ObjectId].prefabRemoved, Is.EqualTo(new[] { "1/0" }));

                // Both take something out of either instance.
                Undo.DestroyObjectImmediate(Inside("Placed", "Roof"));
                Undo.DestroyObjectImmediate(Inside("Saved", "Middle"));
                yield return Until(() => SharedRow(placed).PrefabRemoved.Length == 2 && teammate.Rows.Count == 6, "both deletions");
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
    }
}
