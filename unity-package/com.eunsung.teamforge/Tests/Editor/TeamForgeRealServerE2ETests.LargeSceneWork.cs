using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    // How long everyday work holds up the Editor in a Scene with a lot in it (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest, Timeout(900000), Category("Trial")]
        public IEnumerator RealServer_EverydayWorkInALargeSceneTakes([Values(5000, 12000)] int existing)
        {
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] ==== {0} objects", existing);
            const int made = 300;
            using (var live = new SavedSceneSession(() =>
            {
                for (var group = 0; group < existing / 20; group++)
                {
                    var parent = new GameObject("Group " + group);
                    for (var index = 1; index < 20; index++)
                    {
                        var item = index % 3 == 0 ? new GameObject("Item " + group + " " + index, typeof(MeshFilter), typeof(MeshRenderer), typeof(BoxCollider)) :
                            index % 7 == 0 ? new GameObject("Item " + group + " " + index, typeof(Light)) : new GameObject("Item " + group + " " + index);
                        item.transform.SetParent(parent.transform);
                    }
                }
            }))
            {
                var teammate = live.Teammate;
                Clock("Saving before joining", () => SaveNow());
                yield return live.JoinTeammate();
                var watch = Stopwatch.StartNew();
                var longest = 0.0;
                yield return live.Connect("ci-large");
                yield return Until(() => { longest = Math.Max(longest, watch.Elapsed.TotalMilliseconds); watch.Restart(); return teammate.Rows.Count == existing && SharedRow(GameObject.Find("Group 0")) != null; }, "the saved Scene to be shared");
                Note("Joining, longest frame", longest);
                yield return Settle();
                yield return Frames("Nothing", 60, null);

                Clock("One look", () => Call("TryCaptureAllLoadedScenes", false, null, null, null));
                Clock("One comparison of all objects", () => Call("LocalObjectFlagsDiffer"));
                LookParts();
                Clock("Keeping the Transform baseline", () => typeof(TeamForgeTransformSyncService).GetMethod("PersistBaseline", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null));

                var room = new GameObject("Room");
                for (var index = 1; index < made; index++) new GameObject("Chair " + index, typeof(MeshRenderer)).transform.SetParent(room.transform);
                Undo.RegisterCreatedObjectUndo(room, "Paste");
                var pasted = room.GetComponentsInChildren<Transform>().Select(one => one.gameObject).ToArray();
                var pastedIds = new List<string>();
                Clock(" of it, their file ids", () => { foreach (var one in pasted) if (TeamForgeObjectIdentity.TryGetFileObjectId(one, out var id)) pastedIds.Add(id); });
                Clock(" of it, their file ids again", () => { foreach (var one in pasted) TeamForgeObjectIdentity.TryGetFileObjectId(one, out _); });
                Clock(" of it, looking for " + pastedIds.Count + " together", () => TeamForgeObjectIdentity.LookForAll(pastedIds, true).Dispose());
                {
                    var few = pastedIds.Take(5).Select(id => { GlobalObjectId.TryParse(id, out var one); return one; }).ToArray();
                    var together = new UnityEngine.Object[few.Length];
                    GlobalObjectId.GlobalObjectIdentifiersToObjectsSlow(few, together);
                    Clock(" of it, Unity looking for 5", () => Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] found together {0}, alone {1}, first {2}", together.Count(one => one != null),
                        few.Count(one => GlobalObjectId.GlobalObjectIdentifierToObjectSlow(one) != null), pastedIds[0]));
                }
                Clock(" of it, looking for 20 one by one", () => { foreach (var id in pastedIds.Take(20)) TeamForgeObjectIdentity.TryResolveGameObject(id, out _); });
                Clock(" of it, one look", () => Call("TryCaptureAllLoadedScenes", false, null, null, null));
                Clock(" of it, one more look", () => Call("TryCaptureAllLoadedScenes", false, null, null, null));
                watch.Restart();
                yield return Longest("Sharing " + made + " pasted objects", () => teammate.Rows.Count == existing + made && IsSettled, 240);
                yield return Settle();

                for (var time = 0; time < 2; time++)
                {
                    var kind = time == 0 ? "Saving with new objects" : "Saving again";
                    GameObject.Find("Group 1").transform.localPosition += Vector3.up;
                    EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
                    Clock(kind, () => SaveNow());
                    yield return Longest(kind + ", after it", () => IsSettled, 30);
                }
                var scene = EditorSceneManager.GetActiveScene();
                Clock(" of it, reused identities", () => Call("NoteReusedIdentities", new[] { scene.GetType() }, scene));
                Clock(" of it, aliases", () => TeamForgeHierarchyIdentityRegistry.RefreshSavedSceneAliases(scene));
                Clock(" of it, renames", () => Call("PreserveSavedRenames", new[] { scene.GetType() }, scene));
                Clock(" of it, the record", () => Call("KeepSavedScene", new[] { scene.GetType() }, scene));
                RecordParts(scene);

                var renderer = GameObject.Find("Item 5 3").GetComponent<MeshRenderer>();
                Selection.activeGameObject = renderer.gameObject;
                yield return Settle();
                yield return Frames("Dragging a Component value", 60, index =>
                {
                    Undo.RecordObject(renderer, "Drag");
                    renderer.sortingOrder = index;
                });
                yield return Settle();
                var moved = renderer.transform;
                yield return Frames("Dragging a Transform", 60, index =>
                {
                    Undo.RecordObject(moved, "Drag");
                    moved.localPosition = new Vector3(index * 0.1f, 0f, 0f);
                });
                Selection.activeObject = null;
                yield return Settle();

                // What is selected together is moved together.
                foreach (var selected in new[] { room.GetComponentsInChildren<Transform>().Skip(1).ToArray(), UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsSortMode.None) })
                {
                    var one = selected.Length + " selected objects";
                    Clock("Selecting " + one, () => Selection.objects = selected.Select(item => (UnityEngine.Object)item.gameObject).ToArray());
                    yield return Frames("Nothing with " + one, 30, null);
                    var tops = Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable);
                    yield return Frames("Dragging " + one + ", " + tops.Length + " at the top", 60, index =>
                    {
                        Undo.RecordObjects(tops, "Drag");
                        foreach (var top in tops) top.localPosition += Vector3.right * 0.1f;
                    });
                    watch.Restart();
                    var poses = tops.Select(top => (Id: SharedRow(top.gameObject)?.ObjectId, X: top.localPosition.x)).Where(top => top.Id != null).ToArray();
                    Clock("Selecting nothing after it", () => Selection.activeObject = null);
                    yield return Longest("Sharing where " + one + " went", () => poses.All(top => teammate.Rows.TryGetValue(top.Id, out var pose) && Mathf.Abs(pose.localPosition.x - top.X) < 0.01f) && IsSettled, 60);
                    var late = poses.Where(top => !teammate.Rows.TryGetValue(top.Id, out var pose) || Mathf.Abs(pose.localPosition.x - top.X) >= 0.01f).ToArray();
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] {0} of {1} are not there for the teammate, state {2}", late.Length, poses.Length, TeamForgeConnectionService.State);
                    yield return Settle();
                }

                var many = Enumerable.Range(10, 20).Select(index => GameObject.Find("Group " + index)).ToArray();
                Undo.RecordObjects(many, "Rename");
                for (var index = 0; index < many.Length; index++) many[index].name = "Renamed " + index;
                yield return Longest("Renaming 20 objects", () => teammate.Rows.Values.Count(row => row.name.StartsWith("Renamed ", StringComparison.Ordinal)) == 20, 60);
                yield return Settle();
                Undo.RecordObjects(many, "Hide");
                foreach (var one in many) one.SetActive(false);
                yield return Longest("Hiding 20 objects", () => teammate.Rows.Values.Count(row => row.activeState == TeamForgeHierarchyState.Inactive) >= 20, 60);
                yield return Settle();
                foreach (var one in many) Undo.SetTransformParent(one.transform, room.transform, "Move");
                yield return Longest("Moving 20 objects into another", () => many.All(one => SharedRow(one)?.ParentObjectId == SharedRow(room).ObjectId), 60);
                yield return Settle();

                teammate.SceneId = SharedRow(room).SceneId;
                var theirs = many.Select(one => SharedRow(one).ObjectId).ToArray();
                for (var index = 0; index < 10; index++)
                {
                    teammate.Rename(theirs[index], "Theirs " + index);
                    yield return Until(() => teammate.IsAnswered, "the answer");
                }
                yield return Longest("A teammate renames 10", () => many.Take(10).All(one => one.name.StartsWith("Theirs ", StringComparison.Ordinal)), 30);
                yield return Longest("A teammate renames 10, after it", () => IsSettled, 30);

                teammate.Create("Their room", string.Empty);
                yield return Until(() => teammate.IsAnswered && GameObject.Find("Their room") != null, "their room");
                var theirRoom = SharedRow(GameObject.Find("Their room")).ObjectId;
                yield return Settle();
                var sent = 0;
                yield return Longest("A teammate makes " + made, () =>
                {
                    for (var end = teammate.IsAnswered ? Math.Min(made, sent + 1) : sent; sent < end; sent++)
                    {
                        var index = sent;
                        teammate.Create("Their chair " + index, theirRoom, (message, _) => message.siblingIndex = index);
                    }
                    return GameObject.Find("Their room").transform.childCount == made && IsSettled;
                }, 150);
                yield return Settle();
                var roots = EditorSceneManager.GetActiveScene().rootCount;
                sent = 0;
                yield return Longest("A teammate makes 20 beside " + existing / 20, () =>
                {
                    for (var end = teammate.IsAnswered ? Math.Min(20, sent + 1) : sent; sent < end; sent++)
                    {
                        var index = sent;
                        teammate.Create("Their root " + index, string.Empty, (message, _) => message.siblingIndex = roots + index);
                    }
                    return sent == 20 && EditorSceneManager.GetActiveScene().rootCount == roots + 20 && IsSettled;
                }, 60);
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] refused to the teammate: {0}", string.Join("; ", teammate.Refusals.Distinct().Take(3)));
                yield return Settle();
                teammate.Delete(theirRoom);
                yield return Longest("A teammate deletes " + (made + 1), () => GameObject.Find("Their room") == null && IsSettled, 60);
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] refused after the delete: {0}", string.Join("; ", teammate.Refusals.Distinct().Take(3)));
                yield return Settle();
                existing += 20;

                watch.Restart();
                var paint = new Material(Shader.Find("Standard"));
                AssetDatabase.CreateAsset(paint, live.Folder + "/Paint.mat");
                Note("Making a Material", watch.Elapsed.TotalMilliseconds);
                yield return Longest("Making a Material, after it", () => !TeamForgeNewAssets.HasUnsent && IsSettled, 30);

                var going = room.GetComponentsInChildren<Transform>(true).Select(one => SharedRow(one.gameObject)?.ObjectId).Where(id => id != null).ToArray();
                Clock("Destroying " + going.Length + " objects", () => Undo.DestroyObjectImmediate(room));
                Clock("Looking for 50 that are gone", () => { foreach (var id in going.Take(50)) TeamForgeObjectIdentity.TryResolveGameObject(id, out _); });
                yield return Longest("Deleting " + (made + 400) + " objects", () => teammate.Rows.Count == existing - 400, 60);
                yield return Settle();
                TeamForgeConnectionService.Disconnect();
                yield return Longest("Leaving", () => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, 10);
                Clock("Saving without a connection", () => { EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene()); SaveNow(); });
                yield return live.Connect("ci-large");
                yield return Longest("Joining again", () => TeamForgeHierarchySyncService.SnapshotReady && IsSettled, 60);
            }
        }

        private static void LookParts()
        {
            const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var service = typeof(TeamForgeHierarchySyncService);
            var scene = EditorSceneManager.GetActiveScene();
            var sceneId = SharedRow(GameObject.Find("Group 0")).SceneId;
            MethodInfo Find(string name, int parameters) => service.GetMethods(Hidden | BindingFlags.Public).First(one => one.Name == name && one.GetParameters().Length == parameters);
            T As<T>(string name, int parameters) where T : Delegate => (T)Delegate.CreateDelegate(typeof(T), Find(name, parameters));
            List<GameObject> objects = null;
            Clock("  its objects", () => objects = As<Func<UnityEngine.SceneManagement.Scene, List<GameObject>>>("ObjectsIn", 1)(scene));
            var ids = new List<string>();
            Clock("  global ids", () => { foreach (var one in objects) { TeamForgeObjectIdentity.TryGetGlobalObjectId(one, out var id); ids.Add(id); } });
            GlobalObjectId[] raw = new GlobalObjectId[objects.Count];
            Clock("   ids one by one", () => { for (var index = 0; index < raw.Length; index++) raw[index] = GlobalObjectId.GetGlobalObjectIdSlow(objects[index]); });
            var array = objects.ToArray();
            Clock("   ids in one call", () => GlobalObjectId.GetGlobalObjectIdsSlow(array, raw));
            Clock("   ids as text", () => { foreach (var one in raw) _ = one.ToString(); });
            Clock("   entity ids", () => { foreach (var one in objects) _ = one.GetEntityId(); });
            Clock("   Scene of each", () => { foreach (var one in objects) _ = one.scene.isLoaded; });
            Clock("   Prefab stage of each", () => { foreach (var one in objects) _ = UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(one); });
            Clock("   Transforms", () => { foreach (var root in scene.GetRootGameObjects()) foreach (var one in root.GetComponentsInChildren<Transform>(true)) _ = one.gameObject; });
            Clock("  logical ids", () => { foreach (var one in objects) TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(one, out _); });
            var key = As<Func<string, string, string>>("Key", 2);
            Clock("  a key for each", () => { foreach (var id in ids) key(sceneId, id); });
            Clock("  names", () => { foreach (var one in objects) _ = one.name; });
            var place = As<Func<Transform, int>>("SiblingIndexOf", 1);
            Clock("  places", () => { foreach (var one in objects) place(one.transform); });
            var states = objects.Select(_ => new TeamForgeHierarchyState { SceneId = sceneId }).ToList();
            var rows = ids.Select(id => SharedRows.TryGet(sceneId, id, out var row) ? row : null).ToList();
            var pose = As<Func<GameObject, TeamForgeHierarchyState, TeamForgeTransformState>>("OwnPose", 2);
            Clock("  poses", () => { for (var index = 0; index < objects.Count; index++) pose(objects[index], rows[index]); });
            Clock("  settings", () => { for (var index = 0; index < objects.Count; index++) states[index].CaptureObjectSettings(objects[index]); });
            var values = As<Action<TeamForgeHierarchyState, GameObject, TeamForgeHierarchyState>>("CaptureComponentValues", 3);
            Clock("  component values", () => { for (var index = 0; index < objects.Count; index++) values(states[index], objects[index], rows[index]); });
            Clock("  whether a Prefab places them", () => { foreach (var one in objects) TeamForgeHierarchySyncService.HasPrefabDefinedPlacement(one); });
            var arguments = new object[] { false, null, null, null };
            Clock("  the whole look", () => Find("TryCaptureAllLoadedScenes", 4).Invoke(null, arguments));
            var current = ((Dictionary<string, List<TeamForgeHierarchyState>>)arguments[1])[sceneId];
            Clock("  sorting", () => { var copy = current.OrderBy(one => one.ObjectId, StringComparer.Ordinal).ToList(); copy.Sort(As<Comparison<TeamForgeHierarchyState>>("CompareHierarchyStates", 2)); });
            List<TeamForgeHierarchyState> previous = null;
            Clock("  the shared rows of the Scene", () => previous = SharedRows.SceneSnapshot(sceneId));
            var dictionary = As<Func<IEnumerable<TeamForgeHierarchyState>, Dictionary<string, TeamForgeHierarchyState>>>("ToDictionary", 1);
            Dictionary<string, TeamForgeHierarchyState> previousById = null, currentById = null;
            Clock("  two dictionaries", () => (previousById, currentById) = (dictionary(previous), dictionary(current)));
            Clock("  what is held", () => Find("HoldChanges", 6).Invoke(null, new object[] { sceneId, previous, previousById, currentById, arguments[2], current }));
            Clock("  the orders", () => Find("NoteSharedOrders", 3).Invoke(null, new object[] { sceneId, previousById, current }));
            var type = service.GetNestedType("SceneDifference", BindingFlags.NonPublic);
            object difference = null;
            Clock("  the difference", () => difference = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)[0].Invoke(new object[] { sceneId, previous, previousById, current, currentById, arguments[2], false }));
            foreach (var step in new[] { "FindMissing", "RefusesDeletion", "SendOne" })
                Clock("   " + step, () => type.GetMethod(step, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(difference, null));
        }

        private static void RecordParts(UnityEngine.SceneManagement.Scene scene)
        {
            const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var service = typeof(TeamForgeHierarchySyncService);
            var sceneId = SharedRow(GameObject.Find("Group 0")).SceneId;
            Clock("  the shared rows", () => Call("NoteLastShared"));
            var arguments = new object[] { sceneId, scene, 0, null };
            object kept = null;
            Clock("  the kept Scene", () => kept = service.GetMethod("CaptureKeptScene", Hidden).Invoke(null, arguments));
            var objects = (List<GameObject>)arguments[3];
            Clock("  the identities in the file", () => { foreach (var one in objects) TeamForgeObjectIdentity.TryGetFileObjectId(one, out _); });
            Clock("  what differs", () => service.GetMethod("DiffersFromRows", Hidden).Invoke(null, new[] { kept, objects }));
            var edits = Activator.CreateInstance(service.GetNestedType("KeptEdits", BindingFlags.NonPublic), true);
            var byKey = (Dictionary<string, GameObject>)service.GetField("LocalObjectByKey", Hidden).GetValue(null);
            var keep = service.GetMethod("KeepObject", Hidden);
            Clock("  the unsent values", () => { foreach (var pair in byKey) keep.Invoke(null, new[] { edits, pair.Key, pair.Value }); });
            Clock("  hash of the file", () => service.GetMethod("HashOfScene", Hidden).Invoke(null, new object[] { scene }));
            Clock("  as text", () => JsonUtility.ToJson(kept));
        }

        private static void SaveNow() => Assert.That(EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene()), Is.True);

        private static void Note(string what, double milliseconds) =>
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] {0}: {1:F1} ms", what, milliseconds);

        private static void Clock(string what, Action act)
        {
            var watch = Stopwatch.StartNew();
            act();
            Note(what, watch.Elapsed.TotalMilliseconds);
        }

        private static object Call(string name, params object[] arguments) =>
            typeof(TeamForgeHierarchySyncService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, arguments);

        private static object Call(string name, Type[] types, params object[] arguments) =>
            typeof(TeamForgeHierarchySyncService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic, null, types, null).Invoke(null, arguments);

        private static bool Flag(string name) => typeof(TeamForgeHierarchySyncService).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) is object value &&
            (value is not bool isOn || isOn);

        private static bool IsSettled => !Flag("_scanScheduled") && !Flag("_pendingOperation");

        private static IEnumerator Settle()
        {
            var quiet = 0;
            yield return Until(() => (quiet = IsSettled ? quiet + 1 : 0) > 20, "nothing left to do");
        }

        // Its longest frame, and all of them together.
        private static IEnumerator Longest(string what, Func<bool> isDone, double seconds)
        {
            var end = EditorApplication.timeSinceStartup + seconds;
            var all = Stopwatch.StartNew();
            var frame = Stopwatch.StartNew();
            var (longest, count, slow) = (0.0, 0, 0);
            var next = 0.0;
            while (!isDone() && EditorApplication.timeSinceStartup < end)
            {
                yield return null;
                var took = frame.Elapsed.TotalMilliseconds;
                frame.Restart();
                longest = Math.Max(longest, took);
                count++;
                if (took > 50) slow++;
                if (took > 50 || all.Elapsed.TotalSeconds > next)
                {
                    if (all.Elapsed.TotalSeconds > next) next = all.Elapsed.TotalSeconds + 0.5;
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Along] {0} at {1:F0}: frame {2:F0}, looks {3}, {4}", what, all.Elapsed.TotalMilliseconds, took,
                        typeof(TeamForgeHierarchySyncService).GetNestedType("LastLook", BindingFlags.NonPublic).GetField("Count", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null), TeamForgeHierarchySyncService.Waiting);
                }
            }
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] {0}: {1:F0} ms in {2} frames, longest {3:F1} ms, {4} above 50 ms{5}", what, all.Elapsed.TotalMilliseconds, count, longest, slow, isDone() ? "" : ", NOT DONE");
        }

        private static IEnumerator Frames(string what, int count, Action<int> act)
        {
            var took = new List<double>();
            for (var index = 0; index < count; index++)
            {
                var frame = Stopwatch.StartNew();
                act?.Invoke(index);
                yield return null;
                took.Add(frame.Elapsed.TotalMilliseconds);
            }
            took.Sort();
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[Measured] {0}: a frame takes {1:F1} ms, the longest {2:F1} ms", what, took[count / 2], took[count - 1]);
        }
    }
}
