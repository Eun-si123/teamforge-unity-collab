using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    // Trial only: a Unity with a screen of its own opens the windows and takes pictures of them.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string PicturesArgument = "-teamforgePictures";

        [UnityTest, Timeout(1200000), Category("Trial")]
        public IEnumerator RealServer_PicturesOfTheWindows()
        {
            LogAssert.ignoreFailingMessages = true;
            Material paint = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Old paint.mat");
                foreach (var name in new[] { "Player", "Ground", "Lamp" }) GameObject.CreatePrimitive(PrimitiveType.Cube).name = name;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-host");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Lamp")) != null, "the Session");
                var project = Path.GetFullPath(Path.Combine("..", "unity-project-pictures"));
                var folder = Path.Combine(Path.GetTempPath(), "teamforge-pictures");
                foreach (var old in new[] { project, folder }) if (Directory.Exists(old)) Directory.Delete(old, true);
                Directory.CreateDirectory(project);
                Directory.CreateDirectory(folder);
                using (var copy = Process.Start(new ProcessStartInfo("bash", "-c \"tar --exclude=./Temp --exclude=./Logs --exclude=./UserSettings --exclude='./Library/TeamForge*' -cf - . | tar -xf - -C '" + project + "'\"") { UseShellExecute = false }))
                    Assert.That(copy.WaitForExit(240000), Is.True);
                File.WriteAllText(Path.Combine(folder, "round"), JsonUtility.ToJson(new Round { scene = EditorSceneManager.GetActiveScene().path, project = live.ProjectId, session = live.SessionId }));
                var log = Path.Combine(folder, "Editor.log");
                var arguments = $"-projectPath '{project}' -force-glcore -executeMethod {typeof(TeamForgeRealServerE2ETests).FullName}.{nameof(TakePictures)} -teamforgeCiE2E {PicturesArgument} '{folder}' -logFile '{log}'";
                using (var process = Process.Start(new ProcessStartInfo("bash", $"-c \"xvfb-run -a -s '-screen 0 1400x2400x24' '{EditorApplication.applicationPath}' {arguments}\"") { UseShellExecute = false }))
                {
                    bool Has(string word) => File.Exists(Path.Combine(folder, word));
                    for (var end = EditorApplication.timeSinceStartup + 400; !Has("joined") && !process.HasExited && EditorApplication.timeSinceStartup < end;) yield return null;
                    if (Has("joined"))
                    {
                        foreach (var name in new[] { "Player movement", "Enemy" })
                        {
                            var guid = Guid.NewGuid().ToString("N");
                            teammate.MakeMedia(guid, $"{TemporaryFolder}/Scripts/{name.Replace(" ", "")}.cs", Encoding.ASCII.GetBytes($"using UnityEngine;\n\npublic class {name.Replace(" ", "")} : MonoBehaviour\n{{\n    [SerializeField] private float speed = 3f;\n\n    private void Update() => transform.Translate(Vector3.forward * speed * Time.deltaTime);\n}}\n"),
                                $"fileFormatVersion: 2\nguid: {guid}\n");
                        }
                        teammate.ChangePackages(("com.unity.cinemachine", "3.1.4"));
                        var path = AssetDatabase.GetAssetPath(paint);
                        teammate.DeleteAssets((AssetDatabase.AssetPathToGUID(path), path));
                        for (var end = EditorApplication.timeSinceStartup + 5; EditorApplication.timeSinceStartup < end;) yield return null;
                        Debug.Log("~ refused to the teammate: " + string.Join(", ", teammate.Refusals));
                        File.WriteAllText(Path.Combine(folder, "offers"), string.Empty);
                    }
                    for (var end = EditorApplication.timeSinceStartup + 240; !Has("done") && !process.HasExited && EditorApplication.timeSinceStartup < end;) yield return null;
                    if (!process.HasExited) process.Kill();
                }
                var told = File.Exists(log) ? File.ReadAllLines(log) : new[] { "no log" };
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", "PICTURES LOG\n" + string.Join("\n", told.Where(line => line.StartsWith("~ ") || line.Contains("Exception") || line.Contains("error")).Take(60)) + "\nLAST\n" + string.Join("\n", told.Skip(told.Length - 60)));
                foreach (var picture in Directory.GetFiles(folder, "*.png"))
                {
                    var text = Convert.ToBase64String(File.ReadAllBytes(picture));
                    for (var index = 0; index < text.Length; index += 6000)
                        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", $"PICTURE {Path.GetFileNameWithoutExtension(picture)} {index} {text.Substring(index, Math.Min(6000, text.Length - index))}");
                }
                Assert.That(Directory.GetFiles(folder, "*.png"), Is.Not.Empty);
            }
        }

        public static void TakePictures()
        {
            var arguments = Environment.GetCommandLineArgs();
            var folder = arguments[Array.IndexOf(arguments, PicturesArgument) + 1];
            var running = new Stack<IEnumerator>();
            running.Push(TakePictures(folder));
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
                }
                catch (Exception exception) { Debug.LogException(exception); running.Clear(); }
                File.WriteAllText(Path.Combine(folder, "done"), string.Empty);
                EditorApplication.Exit(0);
            };
        }

        private static IEnumerator TakePictures(string folder)
        {
            var round = JsonUtility.FromJson<Round>(File.ReadAllText(Path.Combine(folder, "round")));
            EditorSceneManager.OpenScene(round.scene, OpenSceneMode.Single);
            IEnumerator Take(EditorWindow window, string name, int width = 460, int height = 1000)
            {
                window.position = new Rect(20, 20, width, height);
                window.Show();
                window.Focus();
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;)
                {
                    window.Repaint();
                    yield return null;
                }
                try { Save(window, Path.Combine(folder, name + ".png")); Debug.Log("~ took " + name + " " + window.position); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
            TeamForgeHomeWindow Home(string language)
            {
                EditorPrefs.SetString(TeamForgeEditorLanguage.PreferenceKey, language);
                foreach (var old in Resources.FindObjectsOfTypeAll<TeamForgeHomeWindow>()) old.Close();
                TeamForgeHomeWindow.Open();
                return EditorWindow.GetWindow<TeamForgeHomeWindow>();
            }

            yield return Take(Home("English"), "1 home first");
            yield return Take(Home("Korean"), "1 home first ko");
            yield return SavedSceneSession.ConnectTo("http://127.0.0.1:" + EditorPort, round.project, round.session, "ci-guest");
            yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Lamp")) != null, "the Session");
            File.WriteAllText(Path.Combine(folder, "joined"), string.Empty);
            yield return Take(Home("English"), "2 home connected");
            for (var end = EditorApplication.timeSinceStartup + 60; !File.Exists(Path.Combine(folder, "offers")) && EditorApplication.timeSinceStartup < end;) yield return null;
            yield return Take(Home("English"), "3 home offers", height: 1300);
            yield return Take(Home("Korean"), "3 home offers ko", height: 1300);
            yield return Take(Home("English"), "3 home offers small", 430, 560);
            if (TeamForgeSharedScripts.Offers.Count != 0)
            {
                TeamForgeScriptPreviewWindow.Open(TeamForgeSharedScripts.Offers[0]);
                yield return Take(EditorWindow.GetWindow<TeamForgeScriptPreviewWindow>(), "4 script", 640, 480);
            }
            var home = Home("English");
            yield return Take(home, "5 warm");
            home.rootVisualElement.Query<Foldout>().ForEach(foldout => foldout.value = true);
            yield return Take(home, "5 home all open", 520, 2300);
            foreach (var item in new[] { "Window/TeamForge/Advanced", "Window/TeamForge/Session Recovery", "Window/TeamForge/Collider Collaboration" })
            {
                var before = Resources.FindObjectsOfTypeAll<EditorWindow>();
                EditorApplication.ExecuteMenuItem(item);
                var opened = Resources.FindObjectsOfTypeAll<EditorWindow>().Except(before).FirstOrDefault();
                if (opened != null) yield return Take(opened, "6 " + item.Substring(item.LastIndexOf('/') + 1), 560, 1100);
            }
            TeamForgeConnectionService.Disconnect();
            yield return Take(Home("English"), "7 home left");
            EditorPrefs.DeleteKey(TeamForgeEditorLanguage.PreferenceKey);
        }

        private static void Save(EditorWindow window, string path)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var view = typeof(EditorWindow).GetField("m_Parent", any).GetValue(window);
            var (width, height) = ((int)window.position.width, (int)window.position.height);
            var target = new RenderTexture(width, height, 24);
            view.GetType().GetMethod("GrabPixels", any, null, new[] { typeof(RenderTexture), typeof(Rect) }, null).Invoke(view, new object[] { target, new Rect(0, 0, width, height) });
            RenderTexture.active = target;
            var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
            picture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            var pixels = picture.GetPixels32();
            var turned = new Color32[pixels.Length];
            for (var row = 0; row < height; row++) Array.Copy(pixels, row * width, turned, (height - 1 - row) * width, width);
            picture.SetPixels32(turned);
            picture.Apply();
            RenderTexture.active = null;
            File.WriteAllBytes(path, picture.EncodeToPNG());
        }
    }
}
