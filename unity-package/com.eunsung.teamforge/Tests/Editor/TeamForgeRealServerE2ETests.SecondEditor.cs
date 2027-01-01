using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    // The other tests play the teammate. Here the teammate is a second Unity with its
    // own copy of the Project, so what one of them sends has to work in the other. Both do
    // one thing after another at random, and in the end every value of every
    // Component has to be the same in both. Above 2000 they change files too,
    // and above 4000 whatever Components have to set. Above 100000 there are two Scenes, which
    // they close and open again, with objects that go from one to the other. Above 1000000 the second
    // Unity also loads its scripts again, as after each change of one, and enters Play Mode.
    // Above 2000000 it is closed and started again too. Above 100000000 someone joins when both are
    // done, with the Project as it was published.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string SecondArgument = "-teamforgeSecondEditor";
        private const string ReloadedKey = "EunSung.TeamForge.Tests.SecondEditor";
        private const int StepsOfTwo = 50;
        private static SecondEditor _second;
        private static bool _isSecondEditor;

        [Serializable]
        private sealed class Round
        {
            public string scene, cave = string.Empty, prefab, folder, project, session;
            public int seed;
            // With no work of its own.
            public bool isLate;
            internal int Work => seed % 2000;
            internal bool HasFiles => seed / 2000 % 2 != 0 || HasMore;
            internal bool HasComponents => seed % 100000 >= 4000;
            internal bool HasTwoScenes => seed % 1000000 >= 100000;
            // And one of them is renamed and put into other folders.
            internal bool MovesScenes => seed % 1000000 >= 200000;
            internal bool Reloads => seed % 10000000 >= 1000000;
            internal bool Restarts => seed % 10000000 >= 2000000;
            // Something does not fit together now and then, and each joins again by itself.
            internal bool HasStops => seed / 10000000 % 2 != 0;
            // Prefabs of their own, Tags, fog and folders.
            internal bool HasMore => seed % 1000000000 >= 20000000;
            // The file of a Prefab in use is in the trash for a while.
            internal bool LosesPrefabs => seed / 10000000 % 10 >= 4 && !Reloads;
            internal bool HasLate => seed % 1000000000 >= 100000000;
            // A Canvas, and what people do with what is in it.
            internal bool HasUi => seed >= 1000000000;
            // Where it is now.
            internal string Cave => AssetDatabase.GUIDToAssetPath(cave);
        }

        // Where the second Unity goes on once its scripts are loaded again.
        [Serializable]
        private sealed class Reloaded
        {
            public string folder;
            public int number, step, done;
            public bool isRestarted, hadCave;
        }

        private const string RestartFile = "restart";

        [OneTimeTearDown]
        public void CloseSecondEditor()
        {
            // Then a test failed, and this tells what the other one did.
            if (_second?.IsWaiting == false) Debug.Log(_second.Log());
            _second?.Dispose();
            _second = null;
        }

        [UnityTest, Timeout(1200000)]
        [Category("Trial")] public IEnumerator RealServer_TwoEditorsAtWorkEndWithTheSameProject([Values(40001106, 40001106, 40001106, 40001106, 40001106, 40001115, 40001115, 50107109)] int seed)
        {
            // The plain Coordinator has no Session that is still the same one after that.
            if (!IsPackagedHost && seed % 10000000 >= 1000000) Assert.Ignore("Loading the scripts again needs the packaged Host.");
#if UNITY_6000_6_OR_NEWER
            // Each Editor takes 1 GiB of it, though not all at its start. CI gives its container enough for two.
            if (new DriveInfo("/dev/shm").TotalSize < 2L << 30) Assert.Ignore("There is not enough shared memory for a second Editor.");
#endif
            GameObject tower = null;
            var folder = string.Empty;
            using (var live = new SavedSceneSession(() =>
            {
                BuildSceneOfTwo();
                if (new Round { seed = seed }.HasFiles)
                {
                    folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Work"));
                    for (var index = 0; index < 2; index++)
                        foreach (var kind in new[] { ".mat", ".asset", ".txt", ".anim" }) NewWorkFile($"{folder}/First {index}{kind}", index);
                    AssetDatabase.SaveAssets();
                }
                if (seed % 2000 <= 200) return;
                tower = SaveTower();
                PrefabUtility.InstantiatePrefab(tower).name = "Tower 0";
            }, delayMilliseconds: 100))
            {
                var scene = SceneManager.GetActiveScene();
                var cave = new Round { seed = seed }.HasTwoScenes ? BuildCaveOfTwo(scene, live.Folder + "/Cave.unity") : string.Empty;
                var round = new Round { scene = scene.path, cave = cave, prefab = tower == null ? string.Empty : AssetDatabase.GetAssetPath(tower), folder = folder, project = live.ProjectId, session = live.SessionId, seed = seed };
                // Unity says so when a Component cannot be added or gets a value it does not take.
                LogAssert.ignoreFailingMessages = round.HasComponents || round.HasMore || round.HasUi;
                // One that a failed test left in the middle of its round never gets to this one.
                if (_second?.IsWaiting == false) CloseSecondEditor();
                _second ??= new SecondEditor();
                _second.Begin(round);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-first");
                yield return Until(() => TeamForgeAssetEditService.IsReady && TeamForgeNewAssets.HasReadAll && SharedRow(GameObject.Find("Lamp 0")) != null && live.Teammate.Rows.Count == (tower == null ? 9 : 15) + (round.HasTwoScenes ? 6 : 0), "the saved Scene to be shared");
                _second.Say("begin");
                yield return _second.Reach("ready", 600);
                _second.Say("go");
                yield return WorkOfOne(round, scene, live.Drop, () => live.Connect("ci-first"));
                yield return _second.Reach("worked", round.Restarts ? 600 : round.Reloads ? 360 : 120);
                _second.Say("settle");
                yield return UseTheirPlaces(scene);
                if (round.HasTwoScenes) yield return UseTheirPlaces(CaveOf(round));
                yield return UntilBothAreTheSame(round, scene, live, "both are done");
                if (round.HasLate)
                {
                    _second.BeginLate(round);
                    _second.Say("begin");
                    yield return _second.Reach("ready", 600);
                    _second.Say("go");
                    _second.Say("settle");
                    yield return UntilBothAreTheSame(round, scene, live, "someone joined late");
                }
                if (tower != null) AssetDatabase.DeleteAsset(round.prefab);
                if (folder.Length != 0) AssetDatabase.DeleteAsset(folder);
                if (!round.HasTwoScenes) yield break;
                EditorSceneManager.CloseScene(CaveOf(round), true);
                AssetDatabase.DeleteAsset(round.Cave);
                AssetDatabase.DeleteAsset(live.Folder + "/Levels");
            }
        }

        private static IEnumerator UntilBothAreTheSame(Round round, Scene scene, SavedSceneSession live, string what)
        {
            yield return _second.Reach("picture", 120);
            Debug.Log($"~ {round.seed}: {what}.");
            var (mine, theirs) = (string.Empty, string.Empty);
            var since = EditorApplication.timeSinceStartup;
            for (var end = since + 60; EditorApplication.timeSinceStartup < end && EditorApplication.timeSinceStartup < since + 2;)
            {
                for (var next = EditorApplication.timeSinceStartup + 0.25; EditorApplication.timeSinceStartup < next;) yield return null;
                (mine, theirs) = (PictureOf(scene, round), _second.Read("picture"));
                if (mine != theirs) since = EditorApplication.timeSinceStartup;
            }
            if (mine != theirs) Debug.Log($"DIFFERENT\n{mine}\nTHEIRS\n{theirs}\nSECOND\nSERVER\n{string.Join("\n", live.Teammate.Rows.Values.Select(row => JsonUtility.ToJson(row)))}");
            Assert.That(DifferenceOf(mine, theirs), Is.Null, $"{round.seed}: {what}, and these are the first lines that are not the same");
            yield return live.UntilSameAsServer(scene);
            if (round.HasTwoScenes) yield return live.UntilSameAsServer(CaveOf(round));
            _second.Say("end");
            yield return _second.Reach("left", 60);
        }

        private static void BuildSceneOfTwo()
        {
            for (var index = 0; index < 3; index++)
            {
                var group = new GameObject("Group " + index).transform;
                new GameObject("Child " + index).transform.SetParent(group, false);
                new GameObject("Lamp " + index, typeof(TeamForgeComponentEditProbe));
            }
        }

        private static string BuildCaveOfTwo(Scene scene, string path)
        {
            var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(cave);
            for (var index = 0; index < 3; index++)
                new GameObject("Bat " + index, typeof(TeamForgeComponentEditProbe)).transform.SetParent(new GameObject("Stone " + index).transform, false);
            SceneManager.SetActiveScene(scene);
            Assert.That(EditorSceneManager.SaveScene(cave, path), Is.True);
            return AssetDatabase.AssetPathToGUID(path);
        }

        private static Scene CaveOf(Round round) => SceneManager.GetSceneByPath(round.Cave);

        private static GameObject[] AllIn(Scene scene) => scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true))
            .Where(item => item.gameObject.hideFlags != HideFlags.DontSave).Select(item => item.gameObject).ToArray();

        private const string OpenedScene = "open the other Scene";

        private static string WorkOnScenesHere(Scene scene, System.Random random, Round round, ref int done)
        {
            var cave = CaveOf(round);
            if (round.MovesScenes && random.Next(3) == 0)
            {
                var folder = round.scene.Substring(0, round.scene.LastIndexOf('/'));
                if (random.Next(2) == 0) TeamForgeNewAssets.EnsureFolder(folder += "/Levels");
                var place = $"{folder}/Cave {random.Next(1000)}.unity";
                Assert.That(AssetDatabase.MoveAsset(round.Cave, place), Is.Empty);
                return $"move the other Scene to '{place}'";
            }
            var kind = random.Next(8);
            if (!cave.isLoaded || kind > 5)
            {
                done = 0;
                // What was taken back would be of a Scene that is no longer there.
                Undo.ClearAll();
                if (!cave.isLoaded)
                {
                    EditorSceneManager.OpenScene(round.Cave, OpenSceneMode.Additive);
                    return OpenedScene;
                }
                SceneManager.SetActiveScene(scene);
                var isSaved = random.Next(2) == 0;
                if (isSaved) Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                EditorSceneManager.CloseScene(cave, true);
                return isSaved ? "save and close the other Scene" : "close the other Scene";
            }
            var (from, to) = random.Next(2) == 0 ? (scene, cave) : (cave, scene);
            if (kind == 5)
            {
                SceneManager.SetActiveScene(to);
                return $"go on in '{to.name}'";
            }
            var target = AllIn(from).Where(item => !IsPart(item)).OrderBy(_ => random.Next()).FirstOrDefault();
            if (target == null) return "nothing";
            done++;
            var above = kind < 2 ? AllIn(to).OrderBy(_ => random.Next()).FirstOrDefault() : null;
            if (above != null) Undo.SetTransformParent(target.transform, above.transform, "Move");
            else
            {
                if (target.transform.parent != null) Undo.SetTransformParent(target.transform, null, "Move");
                Undo.MoveGameObjectToScene(target, to, "Move");
            }
            return $"put '{target.name}' of '{from.name}' in '{above?.name}' of '{to.name}'";
        }

        private static void Diag(Scene scene, string what)
        {
            var roots = scene.GetRootGameObjects();
            var (undo, redo) = (new System.Collections.Generic.List<string>(), new System.Collections.Generic.List<string>());
            try { typeof(Undo).GetMethod("GetRecords", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, null, new[] { undo.GetType(), redo.GetType() }, null)?.Invoke(null, new object[] { undo, redo }); } catch (Exception problem) { undo.Add(problem.Message); }
            var text = "DIAG after " + what + ": undo " + undo.Count + " " + string.Join(" | ", undo.Skip(undo.Count - 4)) + " redo " + redo.Count;
            if (roots.Any(root => root == null) || Resources.FindObjectsOfTypeAll<GameObject>().Any(one => one.scene == scene && one.transform == null))
                text += " BROKEN " + string.Join(", ", roots.Select(root => root == null ? "null" : root.name)) + " all " + string.Join(", ", Resources.FindObjectsOfTypeAll<GameObject>().Where(one => one.scene == scene || !one.scene.IsValid() && one.hideFlags == 0).Select(one => one.name + (one.transform == null ? " NONE" : " " + one.transform.GetType().Name + " in " + one.transform.parent?.name)));
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", text.Replace("\n", " "));
        }

        private static IEnumerator WorkOfOne(Round round, Scene scene, Func<IEnumerator> drop, Func<IEnumerator> connect, Reloaded reloaded = null)
        {
            if (reloaded == null) Undo.ClearAll();
            // Half of them as in a large Scene, where the whole of it is not looked at as often.
            TeamForgeHierarchySyncService.LargeSceneObjects = round.seed % 2 == 0 ? 500 : 0;
            var random = new System.Random((_isSecondEditor ? round.seed * 31 + 7 : round.seed) + (reloaded?.step ?? 0) * 977);
            var (done, away, stops) = (0, 0, 0);
            if (reloaded != null) (done, away) = (reloaded.done, 1 + random.Next(6));
            Action bringBack = null;
            var lostFor = 0;
            for (var step = reloaded?.step ?? 0; step < StepsOfTwo; step++)
            {
                if (_isSecondEditor && round.Reloads && random.Next(12) == 0)
                {
                    var plays = random.Next(2) == 0;
                    var state = JsonUtility.FromJson<Reloaded>(SessionState.GetString(ReloadedKey, string.Empty));
                    (state.step, state.done) = (step + 1, done);
                    if (round.Restarts && random.Next(2) == 0)
                    {
                        // As someone answers "Save" or "Don't Save".
                        var isSaved = random.Next(3) != 0;
                        if (isSaved) Assert.That(EditorSceneManager.SaveOpenScenes(), Is.True);
                        (state.done, state.isRestarted, state.hadCave) = (0, true, round.HasTwoScenes && CaveOf(round).isLoaded);
                        Debug.Log($"~ {round.seed}.{step}: they {(isSaved ? "save and " : "")}close Unity");
                        WriteWhole(Path.Combine(state.folder, RestartFile), JsonUtility.ToJson(state));
                        EditorApplication.Exit(0);
                        while (true) yield return null;
                    }
                    Debug.Log($"~ {round.seed}.{step}: they {(plays ? "enter Play Mode" : "load the scripts again")}");
                    SessionState.SetString(ReloadedKey, JsonUtility.ToJson(state));
                    if (plays) EditorApplication.EnterPlaymode();
                    else EditorUtility.RequestScriptReload();
                    // Nothing after this is run.
                    for (var end = EditorApplication.timeSinceStartup + 120; EditorApplication.timeSinceStartup < end;) yield return null;
                    throw new TimeoutException("The scripts were not loaded again.");
                }
                if (round.HasStops && away == 0 && stops < 2 && TeamForgeHierarchySyncService.SnapshotReady && random.Next(12) == 0)
                {
                    Debug.Log($"~ {round.seed}.{step}: the Hierarchy stops");
                    Pause.Invoke(null, new object[] { "This is a test.", true });
                    stops++;
                }
                if (away == 0 && random.Next(25) == 0)
                {
                    Debug.Log($"~ {round.seed}.{step}: connection lost");
                    yield return drop();
                    away = 1 + random.Next(6);
                }
                else if (away > 0 && --away == 0)
                {
                    Debug.Log($"~ {round.seed}.{step}: connected again");
                    yield return connect();
                }
                if (bringBack != null && --lostFor <= 0)
                {
                    Debug.Log($"~ {round.seed}.{step}: the Prefab is out of the trash");
                    bringBack();
                    bringBack = null;
                }
                else if (bringBack == null && round.LosesPrefabs && random.Next(10) == 0 &&
                    AllIn(scene).Where(PrefabUtility.IsOutermostPrefabInstanceRoot).Select(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot)
                        .FirstOrDefault(path => path.EndsWith(".prefab") && File.Exists(path)) is { } inUse)
                {
                    Debug.Log($"~ {round.seed}.{step}: {(_isSecondEditor ? "they" : "I")} put '{inUse}' in the trash");
                    bringBack = PutInTrash(inUse);
                    (lostFor, done) = (2 + random.Next(10), 0);
                }
                var given = bringBack == null && round.prefab.Length != 0 ? AssetDatabase.LoadAssetAtPath<GameObject>(round.prefab) : null;
                Undo.IncrementCurrentGroup();
                // Names tell who made what.
                var number = _isSecondEditor ? 1000 + step : step;
                var isFile = round.folder.Length != 0 && random.Next(2) == 0;
                // What Undo takes back can be either kind of work, so neither counts on it.
                if (isFile) done = 0;
                var isCave = round.HasTwoScenes && random.Next(2) == 0 && CaveOf(round).isLoaded;
                var place = isCave ? CaveOf(round) : scene;
                var what = isFile ? WorkOnAssetsHere(round.folder, random, number)
                    : round.HasUi && random.Next(5) < 3 ? WorkOnUiHere(place, random, number, ref done)
                    : round.HasMore && bringBack == null && random.Next(5) < 2 ? WorkOnMoreHere(place, random, number, round, given, ref done)
                    : round.HasTwoScenes && random.Next(5) == 0 ? WorkOnScenesHere(scene, random, round, ref done)
                    : round.HasComponents && random.Next(2) == 0 ? WorkOnComponentsHere(place, random, number, round, ref done)
                    : WorkHere(place, random, number, round.Work, given != null && round.HasMore && random.Next(2) == 0 ? AnyMadePrefab(round, random) ?? given : given, ref done);
                if (isCave) what += " in the other Scene";
                // Unity works out where a moved UI object is anchored when that is read, or later in
                // the frame. Until then it sees no change to it.
                for (var index = 0; index < SceneManager.sceneCount; index++)
                    if (SceneManager.GetSceneAt(index) is { isLoaded: true } open)
                        foreach (var root in open.GetRootGameObjects())
                            foreach (var rect in root.GetComponentsInChildren<RectTransform>(true)) _ = rect.anchoredPosition;
                Undo.FlushUndoRecordObjects();
                Diag(scene, what);
                // Unity tells of a changed file at the end of the frame.
                if (isFile) yield return null;
                Debug.Log($"~ {round.seed}.{step}: {(_isSecondEditor ? "they" : "I")} {what}");
                if (round.HasMore) LookForBroken(round, "after own step");
                // Nobody sees and changes a Scene in the moment that it opens.
                if (what == OpenedScene && away == 0) yield return Until(() => TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile == 0, "the Scene as it is now");
                for (var end = EditorApplication.timeSinceStartup + random.Next(5) * 0.06; EditorApplication.timeSinceStartup < end;)
                {
                    yield return null;
                    if (round.HasMore) LookForBroken(round, "after a frame");
                }
            }
            Selection.activeObject = null;
            bringBack?.Invoke();
            if (round.HasTwoScenes && !CaveOf(round).isLoaded) EditorSceneManager.OpenScene(round.Cave, OpenSceneMode.Additive);
            if (round.HasMore) SceneManager.SetActiveScene(scene);
            if (away > 0) yield return connect();
            if (round.HasStops || round.LosesPrefabs) yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "to be back after a stop");
        }

        // Without what 2D physics has: Unity allows it and that of 3D on one object only when
        // two people add them at once, and then both can only keep their own.
        private static readonly string[] AddedTypes =
        {
            "UnityEngine.BoxCollider, UnityEngine.PhysicsModule", "UnityEngine.CapsuleCollider, UnityEngine.PhysicsModule", "UnityEngine.Rigidbody, UnityEngine.PhysicsModule",
            "UnityEngine.HingeJoint, UnityEngine.PhysicsModule", "UnityEngine.Light, UnityEngine.CoreModule", "UnityEngine.Camera, UnityEngine.CoreModule",
            "UnityEngine.LineRenderer, UnityEngine.CoreModule", "UnityEngine.MeshRenderer, UnityEngine.CoreModule", "UnityEngine.LODGroup, UnityEngine.CoreModule",
            "UnityEngine.ReflectionProbe, UnityEngine.CoreModule", "UnityEngine.AudioSource, UnityEngine.AudioModule", "UnityEngine.AudioReverbZone, UnityEngine.AudioModule",
            "UnityEngine.Animator, UnityEngine.AnimationModule", "UnityEngine.ParticleSystem, UnityEngine.ParticleSystemModule", "UnityEngine.Canvas, UnityEngine.UIModule",
            "UnityEngine.CanvasGroup, UnityEngine.UIModule", "UnityEngine.UI.Image, UnityEngine.UI", "UnityEngine.UI.Button, UnityEngine.UI", "UnityEngine.UI.VerticalLayoutGroup, UnityEngine.UI",
            "UnityEngine.SpriteRenderer, UnityEngine.CoreModule", "UnityEngine.TrailRenderer, UnityEngine.CoreModule", "UnityEngine.SkinnedMeshRenderer, UnityEngine.CoreModule",
            "UnityEngine.Grid, UnityEngine.GridModule", "UnityEngine.Rendering.SortingGroup, UnityEngine.CoreModule",
            "UnityEngine.TextMesh, UnityEngine.TextRenderingModule", "UnityEngine.WindZone, UnityEngine.WindModule", "UnityEngine.Playables.PlayableDirector, UnityEngine.DirectorModule",
            "UnityEngine.AI.NavMeshAgent, UnityEngine.AIModule", "UnityEngine.Video.VideoPlayer, UnityEngine.VideoModule", "UnityEngine.UI.Text, UnityEngine.UI",
            "UnityEngine.UI.ScrollRect, UnityEngine.UI", "UnityEngine.EventSystems.EventTrigger, UnityEngine.UI", "UnityEngine.ConfigurableJoint, UnityEngine.PhysicsModule",
        };

        // The Inspector does this by itself. Without it Unity does not count the change as one of the
        // instance and drops it when the Scene is saved.
        private static void KeepOnInstance(UnityEngine.Object changed)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(changed)) PrefabUtility.RecordPrefabInstancePropertyModifications(changed);
        }

        // As in the Inspector: any Component, and any value that it shows.
        private static string WorkOnComponentsHere(Scene scene, System.Random random, int number, Round round, ref int done)
        {
            var all = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).Select(item => item.gameObject).ToArray();
            if (all.Length == 0) return "nothing";
            var target = all[random.Next(all.Length)];
            var components = target.GetComponents<Component>().Where(one => one != null).ToArray();
            done++;
            switch (random.Next(8))
            {
                case 0:
                case 1:
                    // A module that this Project is without has none of its types.
                    var type = Type.GetType(AddedTypes[random.Next(AddedTypes.Length)]);
                    if (type == null || (target.GetComponent(type) != null && random.Next(2) == 0)) break;
                    var isUi = target.transform is RectTransform;
                    var added = Undo.AddComponent(target, type);
                    // Undoing the first UI Component of an object that was put somewhere else just
                    // before breaks the Scene in Unity itself (6000.6), and can close Unity.
                    if (!isUi && target.transform is RectTransform)
                    {
                        Undo.ClearAll();
                        done = 0;
                    }
                    return $"add {type.Name} to '{target.name}'{(added == null ? ", which Unity refuses" : "")}";
                case 2:
                    var last = components[components.Length - 1];
                    // The Inspector shows no such Component apart from its Particle System.
                    if (last is Transform || last is ParticleSystemRenderer || components.Any(one => one != last && RequiredBy(one).Any(required => required.IsInstanceOfType(last)))) break;
                    var removed = last.GetType().Name;
                    Undo.DestroyObjectImmediate(last);
                    return $"take {removed} from '{target.name}'";
                case 3:
                    Undo.RecordObject(target.transform, "Turn");
                    target.transform.localRotation = Quaternion.Euler(random.Next(360), random.Next(360), 0f);
                    target.transform.localScale = new Vector3(1f + random.Next(5), 1f, 0.5f);
                    KeepOnInstance(target.transform);
                    return $"turn '{target.name}'";
            }
            var component = components[random.Next(components.Length)];
            if (component is Transform && !(component is RectTransform))
            {
                done--;
                return "nothing";
            }
            using (var serialized = new SerializedObject(component))
            {
                var paths = new List<string>();
                var value = serialized.GetIterator();
                for (var enter = true; value.NextVisible(enter) && paths.Count < 400; enter = value.propertyType == SerializedPropertyType.Generic)
                    if (value.name != "m_Script" && value.editable && !value.propertyPath.Contains("m_CullingMatrixOverride")) paths.Add(value.propertyPath);
                if (paths.Count == 0) return $"nothing on {component.GetType().Name}";
                var chosen = serialized.FindProperty(paths[random.Next(paths.Count)]);
                switch (chosen.propertyType)
                {
                    case SerializedPropertyType.Float:
                        chosen.floatValue = random.Next(1, 40) / 8f;
                        break;
                    case SerializedPropertyType.Integer:
                    case SerializedPropertyType.LayerMask:
                        chosen.intValue = random.Next(4);
                        break;
                    case SerializedPropertyType.Boolean:
                        chosen.boolValue = !chosen.boolValue;
                        break;
                    case SerializedPropertyType.String:
                        chosen.stringValue = "text " + number;
                        break;
                    case SerializedPropertyType.Color:
                        chosen.colorValue = new Color(random.Next(5) / 4f, random.Next(5) / 4f, random.Next(5) / 4f, 1f);
                        break;
                    case SerializedPropertyType.Vector2:
                        chosen.vector2Value = new Vector2(random.Next(9), random.Next(9));
                        break;
                    case SerializedPropertyType.Vector3:
                        chosen.vector3Value = new Vector3(random.Next(9), random.Next(9), random.Next(9));
                        break;
                    case SerializedPropertyType.Vector4:
                        chosen.vector4Value = new Vector4(random.Next(9), random.Next(9), random.Next(9), 1f);
                        break;
                    case SerializedPropertyType.Vector2Int:
                        chosen.vector2IntValue = new Vector2Int(random.Next(9), random.Next(9));
                        break;
                    case SerializedPropertyType.Vector3Int:
                        chosen.vector3IntValue = new Vector3Int(random.Next(9), random.Next(9), random.Next(9));
                        break;
                    case SerializedPropertyType.Quaternion:
                        chosen.quaternionValue = Quaternion.Euler(random.Next(360), 0f, 0f);
                        break;
                    case SerializedPropertyType.Rect:
                        chosen.rectValue = new Rect(random.Next(3) / 4f, 0f, 0.5f, 1f / (1 + random.Next(3)));
                        break;
                    case SerializedPropertyType.Bounds:
                        chosen.boundsValue = new Bounds(new Vector3(random.Next(9), 0f, 0f), Vector3.one * (1 + random.Next(4)));
                        break;
                    case SerializedPropertyType.Gradient:
                        chosen.gradientValue = new Gradient
                        {
                            colorKeys = new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.blue, random.Next(1, 5) / 4f) },
                            alphaKeys = new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(random.Next(5) / 4f, 1f) },
                        };
                        break;
                    case SerializedPropertyType.Enum when chosen.enumNames.Length != 0:
                        chosen.enumValueIndex = random.Next(chosen.enumNames.Length);
                        break;
                    case SerializedPropertyType.ArraySize:
                        chosen.intValue = random.Next(4);
                        break;
                    case SerializedPropertyType.AnimationCurve:
                        chosen.animationCurveValue = AnimationCurve.Linear(0f, 0f, 1f, 1f + random.Next(4));
                        break;
                    case SerializedPropertyType.ObjectReference when chosen.type == "PPtr<$GameObject>" || chosen.type == "PPtr<GameObject>":
                        chosen.objectReferenceValue = all[random.Next(all.Length)];
                        break;
                    case SerializedPropertyType.ObjectReference when chosen.type == "PPtr<$Transform>" || chosen.type == "PPtr<Transform>":
                        chosen.objectReferenceValue = all[random.Next(all.Length)].transform;
                        break;
                    case SerializedPropertyType.ObjectReference when round.folder.Length != 0 && chosen.type.Contains("Material"):
                        chosen.objectReferenceValue = WorkFiles(round.folder).Where(path => path.EndsWith(".mat")).Select(AssetDatabase.LoadAssetAtPath<Material>).FirstOrDefault();
                        break;
                    default:
                        done--;
                        return $"nothing with {chosen.propertyPath} of {component.GetType().Name}";
                }
                var what = $"set {chosen.propertyPath} of the {component.GetType().Name} of '{target.name}'";
                if (serialized.ApplyModifiedProperties()) return what;
                done--;
                return what + " to what it is";
            }
        }

        private static IEnumerable<Type> RequiredBy(Component component) => component.GetType().GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>()
            .SelectMany(one => new[] { one.m_Type0, one.m_Type1, one.m_Type2 }).Where(type => type != null);

        // What -executeMethod starts in the second Unity.
        public static void RunSecondEditor()
        {
            var arguments = Environment.GetCommandLineArgs();
            var folder = arguments[Array.IndexOf(arguments, SecondArgument) + 1];
            var restart = Path.Combine(folder, RestartFile);
            if (!File.Exists(restart))
            {
                RunSecondEditor(folder, null);
                return;
            }
            var restarted = JsonUtility.FromJson<Reloaded>(File.ReadAllText(restart));
            File.Delete(restart);
            RunSecondEditor(folder, restarted);
        }

        [InitializeOnLoadMethod]
        private static void GoOnAfterReload()
        {
            var reloaded = JsonUtility.FromJson<Reloaded>(SessionState.GetString(ReloadedKey, string.Empty));
            if (reloaded?.step > 0) RunSecondEditor(reloaded.folder, reloaded);
        }

        private static void RunSecondEditor(string folder, Reloaded reloaded)
        {
            _isSecondEditor = true;
            var running = new Stack<IEnumerator>();
            running.Push(RoundsOfSecondEditor(folder, reloaded));
            EditorApplication.update += () =>
            {
                try
                {
                    while (running.Count != 0)
                    {
                        if (!running.Peek().MoveNext()) running.Pop();
                        else if (running.Peek().Current is IEnumerator inner) running.Push(inner);
                        else return;
                    }
                    EditorApplication.Exit(0);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                    WriteWhole(Path.Combine(folder, "failed"), exception.ToString());
                    EditorApplication.Exit(1);
                }
            };
        }

        private static IEnumerator RoundsOfSecondEditor(string folder, Reloaded reloaded)
        {
            WriteWhole(Path.Combine(folder, "started"), string.Empty);
            var first = 1;
            while (File.Exists(Path.Combine(folder, $"{first}-left"))) first++;
            for (var number = reloaded?.number ?? first; ; number++)
            {
                bool Heard(string word) => File.Exists(Path.Combine(folder, $"{number}-{word}"));
                void Say(string word, string text = "") => WriteWhole(Path.Combine(folder, $"{number}-{word}"), text);
                IEnumerator Hear(string word)
                {
                    for (var end = EditorApplication.timeSinceStartup + 600; !Heard(word);)
                    {
                        if (EditorApplication.timeSinceStartup > end) throw new TimeoutException($"Nobody said '{word}'.");
                        yield return null;
                    }
                }

                yield return Hear("round");
                var round = JsonUtility.FromJson<Round>(File.ReadAllText(Path.Combine(folder, $"{number}-round")));
                Scene scene;
                if (reloaded == null || reloaded.isRestarted)
                {
                    AssetDatabase.Refresh();
                    TeamForgeProjectService.ReloadDescriptor();
                    scene = EditorSceneManager.OpenScene(round.scene, OpenSceneMode.Single);
                    if (reloaded?.hadCave ?? round.HasTwoScenes) EditorSceneManager.OpenScene(round.Cave, OpenSceneMode.Additive);
                }
                else
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        while (!EditorApplication.isPlaying) yield return null;
                        // Nothing that happens in Play Mode is of the Scene.
                        new GameObject("Only in Play Mode");
                        foreach (var item in AllIn(SceneManager.GetActiveScene()).Take(3)) item.name += " in Play Mode";
                        yield return null;
                        EditorApplication.ExitPlaymode();
                        while (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode) yield return null;
                    }
                    scene = SceneManager.GetSceneByPath(round.scene);
                }
                SessionState.SetString(ReloadedKey, JsonUtility.ToJson(new Reloaded { folder = folder, number = number }));
                using (var link = new SlowLink(60))
                {
                    // After TeamForge's own, which is there since the scripts were loaded.
                    AssemblyReloadEvents.beforeAssemblyReload += link.Dispose;
                    IEnumerator Connect() => SavedSceneSession.ConnectTo(link.Address, round.project, round.session, round.isLate ? "ci-late" : "ci-second");
                    IEnumerator Drop()
                    {
                        link.Break();
                        yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to be gone");
                    }

                    // The first one shares the Scene.
                    if (reloaded == null)
                    {
                        yield return Hear("begin");
                        yield return Connect();
                        yield return Until(() => TeamForgeAssetEditService.IsReady && TeamForgeNewAssets.HasReadAll &&
                            (round.isLate ? TeamForgeHierarchySyncService.SnapshotReady : SharedRow(GameObject.Find("Lamp 0")) != null), "the Session");
                        Say("ready");
                        yield return Hear("go");
                    }
                    if (!round.isLate) yield return WorkOfOne(round, scene, Drop, Connect, reloaded);
                    reloaded = null;
                    Say("worked");
                    yield return Hear("settle");
                    yield return UseTheirPlaces(scene);
                    if (round.HasTwoScenes) yield return UseTheirPlaces(CaveOf(round));
                    while (!Heard("end"))
                    {
                        Say("picture", PictureOf(scene, round));
                        for (var next = EditorApplication.timeSinceStartup + 0.25; EditorApplication.timeSinceStartup < next;) yield return null;
                    }
                    TeamForgeConnectionService.Disconnect();
                    yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "this Editor to leave");
                }
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Say("left");
            }
        }

        private static void WriteWhole(string path, string text)
        {
            File.WriteAllText(path + ".new", text);
            if (File.Exists(path)) File.Delete(path);
            File.Move(path + ".new", path);
        }

        private static string DifferenceOf(string mine, string theirs)
        {
            if (mine == theirs) return null;
            var (here, there) = (mine.Split('\n'), theirs.Split('\n'));
            var first = 0;
            while (first < here.Length && first < there.Length && here[first] == there[first]) first++;
            return $"here:\n{string.Join("\n", here.Skip(first).Take(4))}\nthere:\n{string.Join("\n", there.Skip(first).Take(4))}";
        }

        // Everything that the Inspector or the file of the Scene would show, one Component to a line.
        private static string PictureOf(Scene scene, Round round)
        {
            // Each is asked before a file goes that a teammate deleted. Here both agree.
            // A Prefab was only in the trash for a while, and is on its way back.
            if (TeamForgeSharedDeletes.Offers.Where(offer => !round.LosesPrefabs || !offer.Path.EndsWith(".prefab")).ToArray() is { Length: > 0 } offers)
            {
                // One with unsaved changes stays.
                AssetDatabase.SaveAssets();
                TeamForgeSharedDeletes.DeleteHere(offers, isToTrash: false);
            }
            if (round.HasUi) LayOutAgain(round.HasTwoScenes ? AllIn(scene).Concat(AllIn(CaveOf(round))) : AllIn(scene));
            var text = new StringBuilder();
            // It heals, but something did not fit together, and never should.
            if (TeamForgeHierarchySyncService.PausedLately != 0 && !round.HasStops && !round.LosesPrefabs) text.AppendLine($"The Hierarchy stopped {TeamForgeHierarchySyncService.PausedLately} times, last with process {System.Diagnostics.Process.GetCurrentProcess().Id}.");
            void Add(Transform item, string indent)
            {
                var target = item.gameObject;
                if ((target.hideFlags & HideFlags.DontSaveInEditor) != 0) return;
                text.Append($"{indent}'{target.name}' {(target.activeSelf ? "on" : "off")} {target.tag} {target.layer} {(int)GameObjectUtility.GetStaticEditorFlags(target)} " +
                    $"{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(target)}{(PrefabUtility.IsAnyPrefabInstanceRoot(target) ? " root" : "")}\n");
                // Their order is not shared.
                foreach (var line in target.GetComponents<Component>().Select(ValuesOf).OrderBy(line => line, StringComparer.Ordinal)) text.Append($"{indent}  - {line}\n");
                foreach (Transform child in item) Add(child, indent + "    ");
            }

            foreach (var root in scene.GetRootGameObjects()) Add(root.transform, string.Empty);
            if (round.HasTwoScenes)
            {
                text.Append($"Cave {round.Cave}\n");
                foreach (var root in CaveOf(round).GetRootGameObjects()) Add(root.transform, "    ");
            }
            if (round.prefab.Length != 0 && AssetDatabase.LoadAssetAtPath<GameObject>(round.prefab) is { } asset)
            {
                text.Append("Prefab\n");
                Add(asset.transform, "    ");
            }
            if (round.folder.Length != 0 && AssetDatabase.IsValidFolder(round.folder))
                foreach (var path in WorkFiles(round.folder))
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    // One that was set aside for whoever changed the same file.
                    if (!TeamForgeNewAssets.IsCopy(guid)) text.Append($"{path} {guid} {(path.EndsWith(".txt") ? File.ReadAllText(path).Replace('\n', '|') : ValuesOf(AssetDatabase.LoadMainAssetAtPath(path)))}\n");
                }
            if (round.HasMore) AddMore(text, round, Add);
            return text.ToString();
        }

        private static readonly HashSet<string> OfOneEditor = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Father", "m_Children", "m_RootOrder",
            "m_LocalEulerAnglesHint", "m_EditorHideFlags", "m_EditorClassIdentifier",
            // The chain beside the scale, which is how one person likes to type.
            "m_ConstrainProportionsScale",
        };

        private static bool IsInAnotherScene(UnityEngine.Object component, UnityEngine.Object other)
        {
            var (here, there) = (SceneOf(component), SceneOf(other));
            return here.IsValid() && there.IsValid() && here != there;
        }

        private static Scene SceneOf(UnityEngine.Object item) => item is Component part ? part.gameObject.scene : item is GameObject target ? target.scene : default;

        private static string ValuesOf(UnityEngine.Object component)
        {
            if (component == null) return "missing";
            var isPlaced = component is RectTransform rect && TeamForgeTransformState.Capture(rect) is { } pose && pose.SameAuthoredLayout(pose.WithNewLayout());
            var text = new StringBuilder(isPlaced ? "Transform" : component.GetType().Name);
            using (var serialized = new SerializedObject(component))
            {
                var value = serialized.GetIterator();
                for (var enter = true; value.Next(enter);)
                {
                    enter = false;
                    if (value.depth == 0 && OfOneEditor.Contains(value.name)) continue;
                    // The layout Unity gives an object with its first UI Component is no news to anyone
                    // whose object is not UI, as when that Component went before it was shared.
                    if (isPlaced && value.depth == 0 && value.name is "m_AnchorMin" or "m_AnchorMax" or "m_AnchoredPosition" or "m_SizeDelta" or "m_Pivot") continue;
                    // Only a script can set it, and the Inspector does not show it.
                    if (value.name == "m_CullingMatrixOverride") continue;
                    // What baking left on a Light of this Editor.
                    if (value.name == "m_BakingOutput") continue;
                    string shown = null;
                    switch (value.propertyType)
                    {
                        case SerializedPropertyType.Integer:
                        case SerializedPropertyType.LayerMask:
                        case SerializedPropertyType.ArraySize:
                        case SerializedPropertyType.Character:
                            shown = value.longValue.ToString(CultureInfo.InvariantCulture);
                            break;
                        case SerializedPropertyType.Enum:
                            shown = value.intValue.ToString(CultureInfo.InvariantCulture);
                            break;
                        case SerializedPropertyType.Boolean:
                            shown = value.boolValue ? "yes" : "no";
                            break;
                        case SerializedPropertyType.Float:
                            shown = (Math.Round(value.doubleValue, 3) + 0.0).ToString(CultureInfo.InvariantCulture);
                            break;
                        case SerializedPropertyType.String:
                            shown = value.stringValue;
                            break;
                        case SerializedPropertyType.ObjectReference:
                            // No file of a Scene can refer to an object in another Scene.
                            shown = value.objectReferenceValue is { } other && other != null && !IsInAnotherScene(component, other) ? $"{other.GetType().Name} '{other.name}' {AssetDatabase.GetAssetPath(other)}" : "none";
                            break;
                        default:
                            enter = true;
                            break;
                    }
                    if (shown != null) text.Append($" {value.propertyPath}={shown}");
                }
            }
            return text.ToString();
        }

        // The second Unity as the first one sees it: a process, and a folder with a
        // file for each thing that one tells the other.
        private sealed class SecondEditor : IDisposable
        {
            private readonly string _project = Path.GetFullPath(Path.Combine("..", "unity-project-second"));
            private readonly string _folder = Path.Combine(Path.GetTempPath(), "teamforge-second-" + Guid.NewGuid().ToString("N"));
            private Process _process;
            private int _round;

            private readonly List<string> _logs = new List<string>();
            private string _arguments;

            internal SecondEditor() => EditorApplication.update += StartAgain;

            internal bool IsWaiting => File.Exists(Path.Combine(_folder, $"{_round}-left"));

            private string Published => _folder + "/published";

            // Another computer, which has nothing but the Project that the Host published.
            internal void BeginLate(Round round)
            {
                Stop();
                foreach (var path in new[] { $"{_project}/{TemporaryFolder}", _project + "/UserSettings" }.Concat(Directory.GetDirectories(_project + "/Library", "TeamForge*")))
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                foreach (var path in Directory.GetFiles(_project + "/Library", "TeamForge*")) File.Delete(path);
                Run("cp", $"-a \"{Published}/Assets\" \"{_project}/{TemporaryFolder}\"");
                Run("cp", $"-a \"{Published}/ProjectSettings/.\" \"{_project}/ProjectSettings/\"");
                Start();
                _round++;
                round = JsonUtility.FromJson<Round>(JsonUtility.ToJson(round));
                round.isLate = true;
                Say("round", JsonUtility.ToJson(round));
            }

            internal void Begin(Round round)
            {
                AssetDatabase.SaveAssets();
                if (round.HasLate)
                {
                    if (Directory.Exists(Published)) Directory.Delete(Published, true);
                    Directory.CreateDirectory(Published);
                    Run("cp", $"-a \"{TemporaryFolder}\" \"{Published}/Assets\"");
                    Run("cp", $"-a ProjectSettings \"{Published}/ProjectSettings\"");
                }
                if (_process == null) Open();
                else
                {
                    if (Directory.Exists($"{_project}/{TemporaryFolder}")) Directory.Delete($"{_project}/{TemporaryFolder}", true);
                    Run("cp", $"-a \"{TemporaryFolder}\" \"{_project}/{TemporaryFolder}\"");
                    Run("cp", $"-a ProjectSettings/. \"{_project}/ProjectSettings/\"");
                }
                _round++;
                Say("round", JsonUtility.ToJson(round));
            }

            private void Open()
            {
                var watch = Stopwatch.StartNew();
                Directory.CreateDirectory(_folder);
                if (Directory.Exists(_project)) Directory.Delete(_project, true);
                Directory.CreateDirectory(_project);
                // What this Editor knows of its own Sessions stays here.
                Run("bash", "-c \"tar --exclude=./Temp --exclude=./Logs --exclude=./UserSettings --exclude='./Library/TeamForge*' -cf - . | tar -xf - -C '" + _project + "'\"");
                var arguments = new List<string> { "-batchmode", "-nographics", "-projectPath", $"\"{_project}\"",
                    "-executeMethod", typeof(TeamForgeRealServerE2ETests).FullName + "." + nameof(RunSecondEditor), "-teamforgeCiE2E", SecondArgument, $"\"{_folder}\"" };
                if (IsPackagedHost) arguments.Add("-teamforgePackagedHostE2E");
                _arguments = string.Join(" ", arguments);
                Start();
                Debug.Log($"~ The second Unity starts {watch.Elapsed.TotalSeconds:0} s after its Project was to be copied.");
            }

            private void Start()
            {
                _logs.Add(Path.Combine(_folder, $"Editor {_logs.Count}.log"));
                _process = Process.Start(new ProcessStartInfo(EditorApplication.applicationPath, $"{_arguments} -logFile \"{_logs[_logs.Count - 1]}\"") { UseShellExecute = false });
            }

            private bool IsClosedToStartAgain => _process?.HasExited == true && File.Exists(Path.Combine(_folder, RestartFile));

            private void StartAgain()
            {
                if (!IsClosedToStartAgain) return;
                _process.Dispose();
                Start();
            }

            private static void Run(string program, string arguments)
            {
                using (var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false }))
                    Assert.That(process.WaitForExit(240000), Is.True, program);
            }

            internal void Say(string word, string text = "") => WriteWhole(Path.Combine(_folder, $"{_round}-{word}"), text);

            internal string Read(string word)
            {
                try { return File.ReadAllText(Path.Combine(_folder, $"{_round}-{word}")); }
                catch (IOException) { return string.Empty; }
            }

            internal IEnumerator Reach(string word, double seconds)
            {
                var path = Path.Combine(_folder, $"{_round}-{word}");
                for (var end = EditorApplication.timeSinceStartup + seconds; !File.Exists(path) && (!_process.HasExited || IsClosedToStartAgain) && EditorApplication.timeSinceStartup < end;) yield return null;
                if (File.Exists(path)) yield break;
                var failure = Path.Combine(_folder, "failed");
                Assert.Fail($"The second Unity did not get to '{word}'. " + (File.Exists(failure) ? File.ReadAllText(failure) : _process.HasExited ? "It ended with " + _process.ExitCode : "It still runs."));
            }

            // What it did and what TeamForge said, without all that Unity writes.
            internal string Log()
            {
                var lines = Array.Empty<string>();
                foreach (var path in _logs.Where(File.Exists))
                    using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) lines = lines.Concat(reader.ReadToEnd().Split('\n')).ToArray();
                var told = lines.Where(line => line.StartsWith("~ ") || line.StartsWith("[TeamForge]") || line.StartsWith("DIAG") || line.Contains("Exception") || line.Contains("error CS")).ToArray();
                return "SECOND\n" + string.Join("\n", told.Skip(told.Length - 1500)) + "\nIts last lines\n" + string.Join("\n", lines.Skip(lines.Length - 40));
            }

            public void Dispose()
            {
                EditorApplication.update -= StartAgain;
                Stop();
            }

            private void Stop()
            {
                if (_process != null && !_process.HasExited)
                {
                    _process.Kill();
                    _process.WaitForExit(10000);
                }
                _process?.Dispose();
                // Unity can still call what was taken from its update just now.
                _process = null;
            }
        }
    }
}
