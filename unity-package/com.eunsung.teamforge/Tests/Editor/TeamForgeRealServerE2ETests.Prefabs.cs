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
    }
}
