using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Everything that one paste makes is on its way at once, instead of each object waiting for the one before it (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const int PastedFloors = 4;
        private const int PastedObjects = 1 + PastedFloors * 12;

        // A house with things of every kind in it, and a Prefab on every floor.
        private static GameObject PasteHouse(GameObject hut)
        {
            var house = new GameObject("House");
            for (var floor = 0; floor < PastedFloors; floor++)
            {
                var room = new GameObject("Floor " + floor).transform;
                room.SetParent(house.transform);
                for (var index = 0; index < 9; index++)
                {
                    var item = index % 3 == 0 ? new GameObject("Chair", typeof(MeshFilter), typeof(MeshRenderer), typeof(BoxCollider)) :
                        index % 3 == 1 ? new GameObject("Lamp", typeof(Light)) : new GameObject("Spot");
                    item.name += $" {floor} {index}";
                    item.transform.SetParent(room);
                    item.transform.localPosition = new Vector3(index, floor, 0f);
                }
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(hut, room);
                placed.transform.SetSiblingIndex(4);
            }
            Undo.RegisterCreatedObjectUndo(house, "Paste");
            return house;
        }

        private static GameObject NewHut()
        {
            var hut = new GameObject("Hut");
            new GameObject("Door").transform.SetParent(hut.transform);
            var asset = PrefabUtility.SaveAsPrefabAsset(hut, $"{TemporaryFolder}/PastedHut.prefab");
            Object.DestroyImmediate(hut);
            return asset;
        }

        [UnityTest]
        public IEnumerator RealServer_WhatIsPastedTogetherIsSentTogether()
        {
            GameObject hut = null;
            using (var live = new SavedSceneSession(() =>
            {
                hut = NewHut();
                foreach (var name in new[] { "Ground", "Rock" }) new GameObject(name);
            }, delayMilliseconds: 100))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-paste");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null && TeamForgeAssetEditService.IsReady, "the saved Scene to be shared");
                var before = teammate.Rows.Count;
                var sent = TeamForgeConnectionService.MessagesSent;
                var house = PasteHouse(hut);
                // A teammate makes something beside it at the same moment.
                teammate.SceneId = SharedRow(GameObject.Find("Rock")).SceneId;
                teammate.Create("Theirs", string.Empty);
                yield return Until(() => teammate.Rows.Count == before + PastedObjects + 1, "the whole house");
                Assert.That(TeamForgeConnectionService.MessagesSent - sent, Is.LessThan(PastedObjects), "Its objects are not sent one by one.");
                yield return live.UntilSameAsServer(house.scene);

                Undo.PerformUndo();
                yield return Until(() => teammate.Rows.Count == before + 1, "the paste to be undone");
                Undo.PerformRedo();
                yield return Until(() => teammate.Rows.Count == before + PastedObjects + 1, "the paste to be done again");
                yield return live.UntilSameAsServer(GameObject.Find("House").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(hut));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_APasteWhoseAnswersWereLostIsNotSharedTwice()
        {
            GameObject hut = null;
            using (var live = new SavedSceneSession(() =>
            {
                hut = NewHut();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-paste-lost");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null && TeamForgeAssetEditService.IsReady, "the saved Scene to be shared");
                var before = teammate.Rows.Count;
                live.LosesAnswers = true;
                var house = PasteHouse(hut);
                yield return Until(() => teammate.Rows.Count > before + 10, "the first of them");
                yield return live.Drop();
                live.LosesAnswers = false;

                // One that everyone else has already, and one that nobody else has.
                bool IsShared(Transform item) => teammate.Rows.Values.Any(row => row.name == item.name);
                var spots = house.GetComponentsInChildren<Transform>().Where(item => item.name.StartsWith("Spot")).ToArray();
                Undo.DestroyObjectImmediate(spots.First(IsShared).gameObject);
                spots.Last(item => item != null && !IsShared(item)).name = "Named meanwhile";
                yield return live.Connect("ci-paste-lost");
                yield return Until(() => teammate.Rows.Count == before + PastedObjects - 1, "the rest of them");
                yield return live.UntilSameAsServer(house.scene);
                Assert.That(teammate.Rows.Values.Count(row => row.name == "House"), Is.EqualTo(1));
                Assert.That(teammate.Rows.Values.Count(row => row.name == "Named meanwhile"), Is.EqualTo(1));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(hut));
            }
        }
    }
}
