using System.Collections;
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
    // "Discard changes" in the menu of the Scene reads its file again.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest, Category("Trial")]
        [Category("Trial")] public IEnumerator RealServer_DiscardingTheChangesOfASceneMakesNothingTwice([Values] bool isShared, [Values] bool deletesAll)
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
                var rock = GameObject.Find("Rock");
                var scene = rock.scene;
                teammate.SceneId = SharedRow(rock).SceneId;
                Undo.RecordObject(rock, "Rename");
                rock.name = "Stone";
                Undo.FlushUndoRecordObjects();
                Undo.DestroyObjectImmediate(GameObject.Find("Lamp"));
                if (deletesAll) { Undo.DestroyObjectImmediate(rock); Undo.DestroyObjectImmediate(GameObject.Find("Leaf")); }
                if (isShared) yield return Until(() => teammate.Rows.Count == (deletesAll ? 0 : 2), "the deletion");
                var said = "";
                void Opened(Scene one, OpenSceneMode mode) => said += $" opened {one.name} {mode}";
                void Closing(Scene one, bool removing) => said += $" closing {one.name} {removing}";
                void Hierarchy() => said += " hierarchyChanged";
                void Changes(ref ObjectChangeEventStream stream) { for (var index = 0; index < stream.length; index++) said += " " + stream.GetEventType(index); }
                EditorSceneManager.sceneOpened += Opened;
                EditorSceneManager.sceneClosing += Closing;
                EditorApplication.hierarchyChanged += Hierarchy;
                ObjectChangeEvents.changesPublished += Changes;
                var reload = typeof(EditorSceneManager).GetMethod("ReloadScene", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Scene) }, null);
                said += $" before {scene.handle} dirty {scene.isDirty}; reload {reload != null}";
                reload?.Invoke(null, new object[] { scene });
                scene = SceneManager.GetActiveScene();
                said += $"; after {scene.handle} dirty {scene.isDirty}, {string.Join(",", scene.GetRootGameObjects().Select(one => one.name))};";
                for (var end = EditorApplication.timeSinceStartup + 3.0; EditorApplication.timeSinceStartup < end;) yield return null;
                EditorSceneManager.sceneOpened -= Opened;
                EditorSceneManager.sceneClosing -= Closing;
                EditorApplication.hierarchyChanged -= Hierarchy;
                ObjectChangeEvents.changesPublished -= Changes;
                Debug.Log($"DISCARD {isShared} {deletesAll}:{said}\n  here {string.Join(", ", scene.GetRootGameObjects().Select(one => one.name + " " + SharedRow(one)?.ObjectId))}" +
                    $"\n  there {string.Join(", ", teammate.Rows.Values.Select(row => row.name + " " + row.objectId))}\n  {TeamForgeHierarchySyncService.Status}");
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Count, Is.LessThanOrEqualTo(3));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
