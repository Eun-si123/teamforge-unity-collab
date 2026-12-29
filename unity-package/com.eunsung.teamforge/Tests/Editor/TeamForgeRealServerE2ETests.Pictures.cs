using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    // Trial only: what the windows are made of, drawn into a texture. No window can be shown in batch mode.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        [UnityTest, Timeout(1500000), Category("Trial")]
        public IEnumerator RealServer_PicturesOfTheWindows()
        {
            LogAssert.ignoreFailingMessages = true;
            Debug.Log("PICTURES device " + SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName);
            var taken = 0;
            Material paint = null;
            IEnumerator Take<T>(string name, string language, int width = 460, int height = 1000, bool isOpen = false, T made = null) where T : EditorWindow
            {
                EditorPrefs.SetString(TeamForgeEditorLanguage.PreferenceKey, language);
                var window = made != null ? made : ScriptableObject.CreateInstance<T>();
                var settings = ScriptableObject.CreateInstance<PanelSettings>();
                settings.themeStyleSheet = ScriptableObject.CreateInstance<ThemeStyleSheet>();
                var target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
                settings.targetTexture = target;
                settings.clearColor = true;
                settings.colorClearValue = new Color(0.22f, 0.22f, 0.22f);
                var holder = new GameObject("Picture") { hideFlags = HideFlags.HideAndDontSave };
                var document = holder.AddComponent<UIDocument>();
                document.panelSettings = settings;
                try
                {
                    if (window.rootVisualElement.childCount == 0) typeof(T).GetMethod("CreateGUI", AnyMember)?.Invoke(window, null);
                    typeof(T).GetMethod("Refresh", AnyMember, null, Type.EmptyTypes, null)?.Invoke(window, null);
                }
                catch (Exception exception) { Debug.LogException(exception); }
                var root = document.rootVisualElement;
                if (root == null) Debug.Log("PICTURES no root for " + name);
                else
                {
                    foreach (var path in new[] { "StyleSheets/Generated/DefaultCommonDark_inter.uss.asset", "StyleSheets/Generated/DefaultCommonDark.uss.asset" })
                        if (EditorGUIUtility.Load(path) is StyleSheet sheet)
                        {
                            root.styleSheets.Add(sheet);
                            break;
                        }
                    root.style.width = width;
                    root.style.height = height;
                    root.style.paddingLeft = root.style.paddingRight = 12;
                    root.style.paddingTop = 10;
                    root.style.color = new Color(0.82f, 0.82f, 0.82f);
                    root.style.fontSize = 12;
                    foreach (var child in window.rootVisualElement.Children().ToArray()) root.Add(child);
                    if (isOpen) root.Query<Foldout>().ForEach(foldout => foldout.value = true);
                    for (var frame = 0; frame < 20; frame++)
                    {
                        EditorApplication.QueuePlayerLoopUpdate();
                        yield return null;
                    }
                    try
                    {
                        var runtime = typeof(UIDocument).Assembly.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");
                        foreach (var method in new[] { "UpdatePanels", "UpdateRuntimePanels", "RepaintPanels", "RenderOffscreenPanels" })
                            foreach (var found in runtime.GetMethods(AnyMember).Where(one => one.Name == method && one.GetParameters().All(part => part.ParameterType == typeof(bool))))
                                found.Invoke(null, found.GetParameters().Select(_ => (object)true).ToArray());
                        if (taken == 0) Debug.Log("PICTURES can " + string.Join(", ", runtime.GetMethods(AnyMember).Select(one => one.Name).Distinct()));
                    }
                    catch (Exception exception) { Debug.LogException(exception); }
                    RenderTexture.active = target;
                    var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
                    picture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                    picture.Apply();
                    RenderTexture.active = null;
                    var text = Convert.ToBase64String(picture.EncodeToPNG());
                    for (var index = 0; index < text.Length; index += 6000)
                        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", $"PICTURE {name.Replace(' ', '_')} {index} {text.Substring(index, Math.Min(6000, text.Length - index))}");
                    foreach (var label in root.Query<TextElement>().ToList())
                        if (label.resolvedStyle.display != DisplayStyle.None && label.worldBound.width > 0 && !string.IsNullOrEmpty(label.text) && label.worldBound.xMax > width + 1)
                            Debug.Log($"PICTURES wide in {name}: '{label.text}' to {label.worldBound.xMax:0} of {width}");
                    taken++;
                }
                UnityEngine.Object.DestroyImmediate(holder);
                UnityEngine.Object.DestroyImmediate(window);
                target.Release();
            }
            yield return Take<TeamForgeHomeWindow>("1 home first", "English");
            yield return Take<TeamForgeHomeWindow>("1 home first ko", "Korean");
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Old paint.mat");
                foreach (var name in new[] { "Player", "Ground", "Lamp" }) GameObject.CreatePrimitive(PrimitiveType.Cube).name = name;
            }, delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-host");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Lamp")) != null, "the Session");
                yield return Take<TeamForgeHomeWindow>("2 home connected", "English");
                foreach (var name in new[] { "PlayerMovement", "Enemy" })
                {
                    var guid = Guid.NewGuid().ToString("N");
                    teammate.MakeMedia(guid, $"{TemporaryFolder}/Scripts/{name}.cs",
                        Encoding.ASCII.GetBytes($"using UnityEngine;\n\npublic class {name} : MonoBehaviour\n{{\n    public float speed = 4f;\n}}\n"), $"fileFormatVersion: 2\nguid: {guid}\n");
                    yield return Until(() => teammate.IsAnswered, "its script to be taken");
                }
                teammate.ChangePackages(("com.unity.cinemachine", "3.1.4"));
                var path = AssetDatabase.GetAssetPath(paint);
                teammate.DeleteAssets((AssetDatabase.AssetPathToGUID(path), path));
                for (var end = EditorApplication.timeSinceStartup + 5; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return Take<TeamForgeHomeWindow>("3 home offers", "English", height: 1300);
                yield return Take<TeamForgeHomeWindow>("3 home offers ko", "Korean", height: 1300);
                yield return Take<TeamForgeHomeWindow>("4 home all open", "English", 520, 2300, true);
                yield return Take<TeamForgeHomeWindow>("4 home all open ko", "Korean", 520, 2300, true);
                yield return Take<TeamForgeWindow>("5 advanced", "English", 520, 1600);
                TeamForgeDifferences.Add("a", TeamForgeNewAssets.OtherKind("Assets/Plugins/DOTween/DOTween.dll", false), TeamForgeNewAssets.OtherKind("Assets/Plugins/DOTween/DOTween.dll", true));
                TeamForgeNewAssets.NotShared("Assets/Textures/Sky.png", ("it is larger than 64 MB", "64 MB보다 큽니다"));
                yield return Take<TeamForgeHomeWindow>("7 home differences", "English", height: 1300);
                yield return Take<TeamForgeHomeWindow>("7 home differences ko", "Korean", 380, 1300);
                Pause.Invoke(null, new object[] { "This is a test.", false });
                yield return Take<TeamForgeHomeWindow>("8 home stopped", "English", height: 1300);
                yield return Take<TeamForgeHomeWindow>("8 home stopped ko", "Korean", 380, 1300);
            }
            yield return Take<TeamForgeHomeWindow>("6 home left", "Korean");
            EditorPrefs.DeleteKey(TeamForgeEditorLanguage.PreferenceKey);
            Assert.That(taken, Is.Not.Zero);
        }
    }
}
