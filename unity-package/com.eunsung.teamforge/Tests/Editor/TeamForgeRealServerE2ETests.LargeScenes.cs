using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    // How long it takes to share what one paste makes in a Scene with a lot in it (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ALargePasteInALargeSceneIsSharedSoon()
        {
            const int existing = 2000;
            const int plain = 100;
            const int pasted = plain + 20;
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                for (var group = 0; group < existing / 20; group++)
                {
                    var parent = new GameObject("Group " + group);
                    for (var index = 1; index < 20; index++) new GameObject("Item " + index).transform.SetParent(parent.transform);
                }
                var hut = new GameObject("Hut");
                asset = PrefabUtility.SaveAsPrefabAsset(hut, $"{TemporaryFolder}/LargeHut.prefab");
                UnityEngine.Object.DestroyImmediate(hut);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-large");
                yield return Until(() => teammate.Rows.Count == existing && SharedRow(GameObject.Find("Group 0")) != null, "the saved Scene to be shared");

                var capture = typeof(TeamForgeHierarchySyncService).GetMethod("TryCaptureAllLoadedScenes", BindingFlags.Static | BindingFlags.NonPublic);
                var watch = Stopwatch.StartNew();
                for (var count = 0; count < 5; count++) capture.Invoke(null, new object[] { false, null, null, null });
                Debug.Log($"[Measured] One look at {existing} objects: {watch.Elapsed.TotalMilliseconds / 5:F1} ms.");

                var room = new GameObject("Room");
                for (var index = 1; index < plain; index++) new GameObject("Chair " + index, typeof(MeshRenderer)).transform.SetParent(room.transform);
                Undo.RegisterCreatedObjectUndo(room, "Paste");
                for (var index = plain; index < pasted; index++) Undo.RegisterCreatedObjectUndo(PrefabUtility.InstantiatePrefab(asset), "Paste");
                var looks = typeof(TeamForgeHierarchySyncService).GetNestedType("LastLook", BindingFlags.NonPublic).GetField("Count", BindingFlags.Static | BindingFlags.NonPublic);
                var before = (int)looks.GetValue(null);
                watch.Restart();
                // Moved while the others are on their way.
                yield return Until(() => teammate.Rows.Count > existing + 2, "the first of them");
                var last = room.transform.GetChild(plain - 2);
                last.localPosition = new Vector3(7f, 8f, 9f);
                for (var deadline = EditorApplication.timeSinceStartup + 120.0; teammate.Rows.Count < existing + pasted && EditorApplication.timeSinceStartup < deadline;) yield return null;
                Debug.Log($"[Measured] {teammate.Rows.Count - existing} of {pasted} pasted objects arrived after {watch.Elapsed.TotalSeconds:F1} s and {(int)looks.GetValue(null) - before} looks.");
                Assert.That(teammate.Rows, Has.Count.EqualTo(existing + pasted));
                Assert.That((int)looks.GetValue(null) - before, Is.LessThan(pasted / 2));
                // The teammate can have it before the answer is handled here.
                yield return Until(() => SharedRow(last.gameObject) is { } moved && teammate.Rows[moved.ObjectId].localPosition.x == 7f, "where the last of them is now");

                // And the other way. Not timed: this teammate hears an answer only once in an Editor frame.
                watch.Restart();
                TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                Debug.Log($"[Measured] Looking up every new object: {watch.Elapsed.TotalMilliseconds:F1} ms.");
                before = (int)looks.GetValue(null);
                for (var index = 0; index < 50; index++)
                {
                    teammate.SceneId = SharedRow(room).SceneId;
                    teammate.Create("Theirs " + index, string.Empty);
                    yield return Until(() => teammate.IsAnswered, "the answer");
                }
                yield return Until(() => GameObject.Find("Theirs 49") != null, "the teammate's objects");
                Debug.Log($"[Measured] 50 objects of a teammate arrived after {(int)looks.GetValue(null) - before} looks.");
                // Every few seconds, however many come.
                Assert.That((int)looks.GetValue(null) - before, Is.LessThan(10));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }
    }
}
