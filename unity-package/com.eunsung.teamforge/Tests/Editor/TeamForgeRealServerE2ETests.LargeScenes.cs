using System;
using System.Collections;
using System.Collections.Generic;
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
        public IEnumerator RealServer_ALargePasteInALargeSceneIsSharedSoon()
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
                Assert.That(teammate.Rows[SharedRow(last.gameObject).ObjectId].localPosition.x, Is.EqualTo(7f));

                // And the other way.
                watch.Restart();
                TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                Debug.Log($"[Measured] Looking up every new object: {watch.Elapsed.TotalMilliseconds:F1} ms.");
                watch.Restart();
                for (var idle = 0; idle < 20; idle++) yield return null;
                Debug.Log($"[Measured] A frame without work: {watch.Elapsed.TotalMilliseconds / 20:F1} ms.");
                var frame = Time.frameCount;
                before = (int)looks.GetValue(null);
                var spent = new Dictionary<string, double>();
                var endMeasuring = MeasureWork(spent);
                watch.Restart();
                for (var index = 0; index < 50; index++)
                {
                    teammate.SceneId = SharedRow(room).SceneId;
                    teammate.Create("Theirs " + index, string.Empty);
                    yield return Until(() => teammate.IsAnswered, "the answer");
                }
                yield return Until(() => GameObject.Find("Theirs 49") != null, "the teammate's objects");
                Debug.Log($"[Measured] 50 objects of a teammate arrived after {watch.Elapsed.TotalSeconds:F1} s, {Time.frameCount - frame} frames and {(int)looks.GetValue(null) - before} looks.");
                endMeasuring();
                foreach (var pair in spent) if (pair.Value >= 20.0) Debug.Log($"[Measured] {pair.Key}: {pair.Value:F0} ms.");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // Whose work the time went to: every update, and what each message does.
        private static Action MeasureWork(Dictionary<string, double> spent)
        {
            void Timed(string name, Action work)
            {
                var watch = Stopwatch.StartNew();
                work();
                spent.TryGetValue(name, out var before);
                spent[name] = before + watch.Elapsed.TotalMilliseconds;
            }
            var updates = EditorApplication.update;
            EditorApplication.update = null;
            foreach (EditorApplication.CallbackFunction update in updates.GetInvocationList())
                EditorApplication.update += () => Timed(update.Method.DeclaringType?.Name + "." + update.Method.Name, () => update());
            var field = typeof(TeamForgeConnectionService).GetField("HierarchyMessageReceived", BindingFlags.Static | BindingFlags.NonPublic);
            var received = (Action<string, string>)field.GetValue(null);
            field.SetValue(null, (Action<string, string>)((type, json) => Timed(type, () => received(type, json))));
            return () =>
            {
                EditorApplication.update = updates;
                field.SetValue(null, received);
            };
        }
    }
}
