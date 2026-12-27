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
    // Component has to be the same in both. Above 2000 they change files too.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string SecondArgument = "-teamforgeSecondEditor";
        private const int StepsOfTwo = 50;
        private static SecondEditor _second;
        private static bool _isSecondEditor;

        [Serializable]
        private sealed class Round
        {
            public string scene, prefab, folder, project, session;
            public int seed;
            internal int Work => seed % 2000;
        }

        [OneTimeTearDown]
        public void CloseSecondEditor()
        {
            _second?.Dispose();
            _second = null;
        }

        [UnityTest, Timeout(900000)]
        [Category("Trial")] public IEnumerator RealServer_TwoEditorsAtWorkEndWithTheSameProject([Values(5, 103, 202, 1001, 2005)] int seed)
        {
            GameObject tower = null;
            var folder = string.Empty;
            using (var live = new SavedSceneSession(() =>
            {
                BuildSceneOfTwo();
                if (seed > 2000)
                {
                    folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Work"));
                    for (var index = 0; index < 2; index++)
                        foreach (var kind in new[] { ".mat", ".asset", ".txt", ".anim" }) NewWorkFile($"{folder}/First {index}{kind}", index);
                    AssetDatabase.SaveAssets();
                }
                if (seed % 2000 <= 200) return;
                tower = SaveTower();
                PrefabUtility.InstantiatePrefab(tower).name = "Tower 0";
            }, delayMilliseconds: 60))
            {
                var scene = SceneManager.GetActiveScene();
                var round = new Round { scene = scene.path, prefab = tower == null ? string.Empty : AssetDatabase.GetAssetPath(tower), folder = folder, project = live.ProjectId, session = live.SessionId, seed = seed };
                _second ??= new SecondEditor();
                _second.Begin(round);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-first");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Lamp 0")) != null && live.Teammate.Rows.Count == (tower == null ? 9 : 15), "the saved Scene to be shared");
                _second.Say("begin");
                yield return _second.Reach("ready", 600);
                _second.Say("go");
                yield return WorkOfOne(round, scene, live.Drop, () => live.Connect("ci-first"));
                yield return _second.Reach("worked", 120);
                _second.Say("settle");
                yield return UseTheirPlaces(scene);
                Debug.Log($"~ {seed}: both are done.");

                var (mine, theirs) = (string.Empty, string.Empty);
                var since = EditorApplication.timeSinceStartup;
                for (var end = since + 60; EditorApplication.timeSinceStartup < end && EditorApplication.timeSinceStartup < since + 2;)
                {
                    for (var next = EditorApplication.timeSinceStartup + 0.25; EditorApplication.timeSinceStartup < next;) yield return null;
                    (mine, theirs) = (PictureOf(scene, round), _second.Read("picture"));
                    if (mine != theirs) since = EditorApplication.timeSinceStartup;
                }
                if (mine != theirs) Debug.Log($"DIFFERENT\n{mine}\nTHEIRS\n{theirs}\n{_second.Log()}");
                Assert.That(DifferenceOf(mine, theirs), Is.Null, $"{seed}: the first lines that are not the same");
                yield return live.UntilSameAsServer(scene);
                _second.Say("end");
                yield return _second.Reach("left", 60);
                if (tower != null) AssetDatabase.DeleteAsset(round.prefab);
                if (folder.Length != 0) AssetDatabase.DeleteAsset(folder);
            }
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

        private static IEnumerator WorkOfOne(Round round, Scene scene, Func<IEnumerator> drop, Func<IEnumerator> connect)
        {
            Undo.ClearAll();
            var random = new System.Random(_isSecondEditor ? round.seed * 31 + 7 : round.seed);
            var tower = round.prefab.Length == 0 ? null : AssetDatabase.LoadAssetAtPath<GameObject>(round.prefab);
            var (done, away) = (0, 0);
            for (var step = 0; step < StepsOfTwo; step++)
            {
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
                Undo.IncrementCurrentGroup();
                // Names tell who made what.
                var number = _isSecondEditor ? 1000 + step : step;
                var isFile = round.folder.Length != 0 && random.Next(2) == 0;
                // What Undo takes back can be either kind of work, so neither counts on it.
                if (isFile) done = 0;
                var what = isFile ? WorkOnAssetsHere(round.folder, random, number) : WorkHere(scene, random, number, round.Work, tower, ref done);
                Undo.FlushUndoRecordObjects();
                // Unity tells of a changed file at the end of the frame.
                if (isFile) yield return null;
                Debug.Log($"~ {round.seed}.{step}: {(_isSecondEditor ? "they" : "I")} {what}");
                for (var end = EditorApplication.timeSinceStartup + random.Next(5) * 0.06; EditorApplication.timeSinceStartup < end;) yield return null;
            }
            Selection.activeObject = null;
            if (away > 0) yield return connect();
        }

        // What -executeMethod starts in the second Unity.
        public static void RunSecondEditor()
        {
            _isSecondEditor = true;
            var arguments = Environment.GetCommandLineArgs();
            var folder = arguments[Array.IndexOf(arguments, SecondArgument) + 1];
            var running = new Stack<IEnumerator>();
            running.Push(RoundsOfSecondEditor(folder));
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

        private static IEnumerator RoundsOfSecondEditor(string folder)
        {
            WriteWhole(Path.Combine(folder, "started"), string.Empty);
            for (var number = 1; ; number++)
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
                AssetDatabase.Refresh();
                TeamForgeProjectService.ReloadDescriptor();
                var scene = EditorSceneManager.OpenScene(round.scene, OpenSceneMode.Single);
                using (var link = new SlowLink(60))
                {
                    IEnumerator Connect() => SavedSceneSession.ConnectTo(link.Address, round.project, round.session, "ci-second");
                    IEnumerator Drop()
                    {
                        link.Break();
                        yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to be gone");
                    }

                    // The first one shares the Scene.
                    yield return Hear("begin");
                    yield return Connect();
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Lamp 0")) != null, "the Session");
                    Say("ready");
                    yield return Hear("go");
                    yield return WorkOfOne(round, scene, Drop, Connect);
                    Say("worked");
                    yield return Hear("settle");
                    yield return UseTheirPlaces(scene);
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
            if (TeamForgeSharedDeletes.Offers.Count != 0)
            {
                // One with unsaved changes stays.
                AssetDatabase.SaveAssets();
                TeamForgeSharedDeletes.DeleteHere(TeamForgeSharedDeletes.Offers.ToArray(), isToTrash: false);
            }
            var text = new StringBuilder();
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
                    if (!TeamForgeNewAssets.IsCopy(guid)) text.Append($"{path} {guid} {(path.EndsWith(".txt") ? File.ReadAllText(path) : ValuesOf(AssetDatabase.LoadMainAssetAtPath(path)))}\n");
                }
            return text.ToString();
        }

        private static readonly HashSet<string> OfOneEditor = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Father", "m_Children", "m_RootOrder",
            "m_LocalEulerAnglesHint", "m_EditorHideFlags", "m_EditorClassIdentifier",
        };

        private static string ValuesOf(UnityEngine.Object component)
        {
            if (component == null) return "missing";
            var text = new StringBuilder(component.GetType().Name);
            using (var serialized = new SerializedObject(component))
            {
                var value = serialized.GetIterator();
                for (var enter = true; value.Next(enter);)
                {
                    enter = false;
                    if (value.depth == 0 && OfOneEditor.Contains(value.name)) continue;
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
                            shown = value.objectReferenceValue is { } other && other != null ? $"{other.GetType().Name} '{other.name}' {AssetDatabase.GetAssetPath(other)}" : "none";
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

            private string LogPath => Path.Combine(_folder, "Editor.log");

            internal void Begin(Round round)
            {
                AssetDatabase.SaveAssets();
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
                Directory.CreateDirectory(_project);
                // What this Editor knows of its own Sessions stays here.
                Run("bash", "-c \"tar --exclude=./Temp --exclude=./Logs --exclude=./UserSettings --exclude='./Library/TeamForge*' -cf - . | tar -xf - -C '" + _project + "'\"");
                var arguments = new List<string> { "-batchmode", "-nographics", "-projectPath", $"\"{_project}\"", "-logFile", $"\"{LogPath}\"",
                    "-executeMethod", typeof(TeamForgeRealServerE2ETests).FullName + "." + nameof(RunSecondEditor), "-teamforgeCiE2E", SecondArgument, $"\"{_folder}\"" };
                if (IsPackagedHost) arguments.Add("-teamforgePackagedHostE2E");
                _process = Process.Start(new ProcessStartInfo(EditorApplication.applicationPath, string.Join(" ", arguments)) { UseShellExecute = false });
                Debug.Log($"~ The second Unity starts {watch.Elapsed.TotalSeconds:0} s after its Project was to be copied.");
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
                for (var end = EditorApplication.timeSinceStartup + seconds; !File.Exists(path) && !_process.HasExited && EditorApplication.timeSinceStartup < end;) yield return null;
                if (File.Exists(path)) yield break;
                var failure = Path.Combine(_folder, "failed");
                Debug.Log(Log());
                Assert.Fail($"The second Unity did not get to '{word}'. " + (File.Exists(failure) ? File.ReadAllText(failure) : _process.HasExited ? "It ended with " + _process.ExitCode : "It still runs."));
            }

            // What it did and what TeamForge said, without all that Unity writes.
            internal string Log()
            {
                if (!File.Exists(LogPath)) return "The second Unity wrote no log.";
                string[] lines;
                using (var reader = new StreamReader(new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) lines = reader.ReadToEnd().Split('\n');
                var told = lines.Where(line => line.StartsWith("~ ") || line.StartsWith("[TeamForge]") || line.Contains("Exception") || line.Contains("error CS")).ToArray();
                return "SECOND\n" + string.Join("\n", told.Skip(told.Length - 150)) + "\nIts last lines\n" + string.Join("\n", lines.Skip(lines.Length - 40));
            }

            public void Dispose()
            {
                if (_process != null && !_process.HasExited) _process.Kill();
                _process?.Dispose();
            }
        }
    }
}
