using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // What does not fit stays with its user, and nothing else stops for it (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static bool IsListed(string key) => TeamForgeDifferences.Items.Any(item => item.key.StartsWith(key));

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatAFullSessionHasNoRoomForStaysAndAllElseIsShared()
        {
            const int Limit = 16384;
            using (var live = new SavedSceneSession(() => { foreach (var name in new[] { "Rock", "Tree" }) new GameObject(name); }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-full");
                yield return Until(() => SharedRow(GameObject.Find("Tree")) != null && teammate.Rows.Count == 2, "the saved Scene");
                for (var left = Limit - 2 - 3; left > 0; left -= 2000)
                {
                    teammate.ShareScene(System.Guid.NewGuid().ToString("N"), Enumerable.Range(0, Mathf.Min(left, 2000)).Select(one => "Stone " + one).ToArray());
                    yield return Until(() => teammate.IsAnswered, "a large Scene", 60);
                }
                yield return Until(() => teammate.Rows.Count == Limit - 3, "a Session that is almost full", 60);

                // Three of these fit, and what is in one that does not goes with it.
                var house = new GameObject("House");
                for (var index = 0; index < 5; index++) new GameObject("Room " + index).transform.SetParent(house.transform);
                new GameObject("Lamp").transform.SetParent(house.transform.GetChild(4));
                Undo.RegisterCreatedObjectUndo(house, "Build");
                yield return Until(() => teammate.Rows.Count == Limit && IsListed("no room"), "what fits");
                var rock = GameObject.Find("Rock");
                Undo.RecordObject(rock, "Rename");
                rock.name = "Renamed";
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Renamed"), "an edit of another object");
                Assert.That(house.GetComponentsInChildren<Transform>().Length, Is.EqualTo(7));

                Undo.DestroyObjectImmediate(GameObject.Find("Tree"));
                yield return Until(() => teammate.Rows.Count == Limit && teammate.Rows.Values.Count(row => row.name.StartsWith("Room ")) == 3, "one more, once there is room");
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Not.Contain("paused"));
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_APrefabTooLargeForOneMessageDoesNotStopOtherEdits()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                var city = new GameObject("City");
                for (var index = 0; index < 3500; index++) new GameObject("A house in the city, number " + index).transform.SetParent(city.transform);
                asset = PrefabUtility.SaveAsPrefabAsset(city, $"{TemporaryFolder}/City.prefab");
                Object.DestroyImmediate(city);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-city");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null && TeamForgeAssetEditService.IsReady, "the saved Scene");
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                Undo.RegisterCreatedObjectUndo(placed, "Place");
                yield return Until(() => IsListed("too large"), "the user to be told", 60);
                var rock = GameObject.Find("Rock");
                Undo.RecordObject(rock, "Rename");
                rock.name = "Renamed";
                Undo.RegisterCreatedObjectUndo(new GameObject("Beside it"), "Make");
                yield return Until(() => teammate.Rows.Count == 2 && teammate.Rows.Values.Any(row => row.name == "Renamed"), "other edits", 60);
                Assert.That(placed != null && placed.transform.childCount == 3500, Is.True);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ManyObjectsDeletedAtOnceGoTogether()
        {
            const int Count = 300;
            using (var live = new SavedSceneSession(() => { for (var index = 0; index < Count + 1; index++) new GameObject("Rock " + index); }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-many-deletes");
                yield return Until(() => teammate.Rows.Count == Count + 1 && SharedRow(GameObject.Find("Rock 0")) != null, "the saved Scene");
                var scene = GameObject.Find("Rock 0").scene;
                var connection = TeamForgeConnectionService.ConnectionId;
                var sent = TeamForgeConnectionService.MessagesSent;
                for (var index = 1; index <= Count; index++) Undo.DestroyObjectImmediate(GameObject.Find("Rock " + index));
                yield return Until(() => teammate.Rows.Count == 1, "all of them to be deleted");
                Assert.That(TeamForgeConnectionService.MessagesSent - sent, Is.LessThan(Count / 2));
                Undo.PerformUndo();
                yield return Until(() => teammate.Rows.Count == Count + 1, "all of them to be back");
                yield return live.UntilSameAsServer(scene);
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AnUndoneDeletionOfManyOutlivesADroppedConnection()
        {
            const int Count = 40;
            using (var live = new SavedSceneSession(() => { for (var index = 0; index < Count; index++) new GameObject("Rock " + index); }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-undone-deletes");
                yield return Until(() => teammate.Rows.Count == Count && SharedRow(GameObject.Find("Rock 0")) != null, "the saved Scene");
                var scene = GameObject.Find("Rock 0").scene;
                live.LosesAnswers = true;
                for (var index = 1; index <= 20; index++) Undo.DestroyObjectImmediate(GameObject.Find("Rock " + index));
                yield return Until(() => teammate.Rows.Count == Count - 20, "the deletion to reach the teammate");
                Undo.PerformUndo();
                yield return live.Drop();
                live.LosesAnswers = false;
                yield return live.Connect("ci-undone-deletes");
                yield return Until(() => teammate.Rows.Count == Count, "all of them to be back");
                Assert.That(scene.rootCount, Is.EqualTo(Count));
                yield return live.UntilSameAsServer(scene);
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ASceneWithUnsavedWorkIsListedAsNotShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Rock")))
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("Mine"), "Make");
                var scene = GameObject.Find("Rock").scene;
                EditorSceneManager.MarkSceneDirty(scene);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-unsaved");
                yield return Until(() => IsListed(AssetDatabase.AssetPathToGUID(scene.path)), "the user to be told");
                Assert.That(live.Teammate.Rows, Is.Empty);
            }
        }
    }
}
