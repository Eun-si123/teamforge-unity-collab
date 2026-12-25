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
        public IEnumerator RealServer_ALargePasteInALargeSceneIsSharedSoon()
        {
            const int existing = 2000;
            const int pasted = 100;
            using (var live = new SavedSceneSession(() =>
            {
                for (var group = 0; group < existing / 20; group++)
                {
                    var parent = new GameObject("Group " + group);
                    for (var index = 1; index < 20; index++) new GameObject("Item " + index).transform.SetParent(parent.transform);
                }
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
                for (var index = 1; index < pasted; index++) new GameObject("Chair " + index, typeof(MeshRenderer)).transform.SetParent(room.transform);
                Undo.RegisterCreatedObjectUndo(room, "Paste");
                watch.Restart();
                for (var deadline = EditorApplication.timeSinceStartup + 120.0; teammate.Rows.Count < existing + pasted && EditorApplication.timeSinceStartup < deadline;) yield return null;
                Debug.Log($"[Measured] {teammate.Rows.Count - existing} of {pasted} pasted objects arrived after {watch.Elapsed.TotalSeconds:F1} s.");
                Assert.That(teammate.Rows, Has.Count.EqualTo(existing + pasted));

                // And the other way.
                watch.Restart();
                for (var index = 0; index < 50; index++)
                {
                    teammate.SceneId = SharedRow(room).SceneId;
                    teammate.Create("Theirs " + index, string.Empty);
                    yield return Until(() => teammate.IsAnswered, "the answer");
                }
                yield return Until(() => GameObject.Find("Theirs 49") != null, "the teammate's objects");
                Debug.Log($"[Measured] 50 objects of a teammate arrived after {watch.Elapsed.TotalSeconds:F1} s.");
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
