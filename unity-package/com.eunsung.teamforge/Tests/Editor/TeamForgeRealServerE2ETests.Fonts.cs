using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // From the package file that its importer window opens: a tar with "<GUID>/pathname" and "<GUID>/asset".
        private static IEnumerable<(string Name, byte[] Bytes)> EssentialsOfTextMeshPro(params string[] names)
        {
            var (assets, places) = (new Dictionary<string, byte[]>(), new Dictionary<string, string>());
            using (var file = File.OpenRead(Path.GetFullPath("Packages/com.unity.ugui/Package Resources/TMP Essential Resources.unitypackage")))
            using (var unpacked = new MemoryStream())
            {
                using (var zip = new GZipStream(file, CompressionMode.Decompress)) zip.CopyTo(unpacked);
                var tar = unpacked.ToArray();
                for (var at = 0; at + 512 <= tar.Length && tar[at] != 0;)
                {
                    var entry = Encoding.ASCII.GetString(tar, at, 100).TrimEnd('\0').Split('/');
                    var size = Convert.ToInt32(Encoding.ASCII.GetString(tar, at + 124, 12).Trim('\0', ' '), 8);
                    var bytes = new ArraySegment<byte>(tar, at + 512, size).ToArray();
                    at += 512 + (size + 511) / 512 * 512;
                    if (entry.Length < 2) continue;
                    if (entry[entry.Length - 1] == "asset") assets[entry[entry.Length - 2]] = bytes;
                    if (entry[entry.Length - 1] == "pathname") places[Path.GetFileName(Encoding.UTF8.GetString(bytes).Split('\n')[0].Trim())] = entry[entry.Length - 2];
                }
            }
            return names.Select(name => (name, assets[places[name]])).ToList();
        }

        // A dynamic font of TextMesh Pro draws each letter into its atlas once some text needs it, in every Editor
        // its own (#1143). Where a letter is in that picture is nothing for others, who have another picture.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_TheLettersThatAFontAddsToItselfStayInThisEditor()
        {
            var type = Type.GetType("TMPro.TMP_FontAsset, Unity.TextMeshPro", true);
            string path = null;
            // It asks for its resources.
            LogAssert.ignoreFailingMessages = true;
            // Its settings are one of these.
            var settings = Type.GetType("TMPro.TMP_Settings, Unity.TextMeshPro", true);
            var current = settings.GetField("s_Instance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var ownSettings = ScriptableObject.CreateInstance(settings);
            // A new Scene would take it.
            ownSettings.hideFlags = HideFlags.HideAndDontSave;
            Assert.That(current, Is.Not.Null);
            current.SetValue(null, ownSettings);
            try
            {
                using (var live = new SavedSceneSession(() =>
                {
                    // Without the shader the package makes no font asset.
                    foreach (var (name, bytes) in EssentialsOfTextMeshPro("TMPro_Properties.cginc", "TMP_SDF-Mobile.shader", "LiberationSans.ttf"))
                    {
                        File.WriteAllBytes($"{TemporaryFolder}/{name}", bytes);
                        AssetDatabase.ImportAsset($"{TemporaryFolder}/{name}");
                    }
                    var letters = AssetDatabase.LoadAssetAtPath<Font>($"{TemporaryFolder}/LiberationSans.ttf");
                    var made = (ScriptableObject)type.GetMethod("CreateFontAsset", new[] { typeof(Font) }).Invoke(null, new object[] { letters });
                    Assert.That(made != null, Is.True, "a font asset of " + letters);
                    path = AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/Letters.asset");
                    var (atlas, look) = ((Texture2D)type.GetProperty("atlasTexture").GetValue(made), (Material)type.BaseType.GetField("m_Material", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(made));
                    AssetDatabase.CreateAsset(made, path);
                    atlas.name = "Letters Atlas";
                    look.name = "Letters Material";
                    AssetDatabase.AddObjectToAsset(atlas, made);
                    AssetDatabase.AddObjectToAsset(look, made);
                    AssetDatabase.SaveAssets();
                    new GameObject("Rock");
                }, delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-font");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    var font = (ScriptableObject)AssetDatabase.LoadMainAssetAtPath(path);
                    var id = TeamForgeAssetReference.Of(font);
                    int Count(string list)
                    {
                        using (var serialized = new SerializedObject(font)) return serialized.FindProperty(list).arraySize;
                    }
                    string Shared() => string.Join(", ", teammate.Assets.SelectMany(asset => asset.Value.Keys.Select(value => value.Split('.')[0])).Distinct());

                    // As a text does that shows these. The font was selected before, so TeamForge knows what it had.
                    Selection.activeObject = font;
                    yield return null;
                    yield return null;
                    var add = type.GetMethod("TryAddCharacters", new[] { typeof(string), typeof(bool) });
                    Assert.That(add.Invoke(font, new object[] { "TeamForge", false }), Is.True);
                    EditorUtility.SetDirty(font);
                    Assert.That(Count("m_CharacterTable"), Is.EqualTo(8), "One for each letter.");
                    AssetDatabase.SaveAssets();
                    for (var end = EditorApplication.timeSinceStartup + 3.0; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(Shared(), Does.Not.Contain("Table").And.Not.Contain("Glyph").And.Not.Contain("m_AtlasTexture"));

                    // What a person sets in it is for everyone, and leaves the letters here as they are.
                    Edit(font, "m_AtlasPadding", property => property.intValue = 7);
                    yield return Until(() => teammate.AssetValue(id, "m_AtlasPadding") == "7", "a setting of the font");
                    Debug.Log($"~ font shared with a setting: {Shared()}");
                    Assert.That(Shared(), Does.Not.Contain("Table").And.Not.Contain("Glyph").And.Not.Contain("m_AtlasTexture"));
                    teammate.EditAsset(id, type, ("m_AtlasPadding", TeamForgeComponentEdits.Integer, "6"));
                    int Number(string value)
                    {
                        using (var serialized = new SerializedObject(font)) return serialized.FindProperty(value).intValue;
                    }
                    yield return Until(() => Number("m_AtlasPadding") == 6, "the teammate's setting");
                    Assert.That(Count("m_CharacterTable"), Is.EqualTo(0), "Those that were drawn another way are of no use.");
                    Assert.That(add.Invoke(font, new object[] { "Team", false }), Is.True);
                    EditorUtility.SetDirty(font);
                    AssetDatabase.SaveAssets();
                    Assert.That(Shared(), Does.Not.Contain("Table").And.Not.Contain("Glyph"));

                    // A teammate bakes it. This font has new letters again that are not saved.
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    var baked = File.ReadAllText(path).Replace("m_AtlasPopulationMode: 1", "m_AtlasPopulationMode: 0");
                    Assert.That(baked, Does.Contain("m_AtlasPopulationMode: 0"));
                    Assert.That(add.Invoke(font, new object[] { "Forge", false }), Is.True);
                    EditorUtility.SetDirty(font);
                    teammate.MakeMedia(guid, path, Encoding.UTF8.GetBytes(baked), File.ReadAllText(path + ".meta"));
                    yield return Until(() =>
                    {
                        font = (ScriptableObject)AssetDatabase.LoadMainAssetAtPath(path);
                        return Number("m_AtlasPopulationMode") == 0;
                    }, "the baked font");
                    Assert.That(Count("m_CharacterTable"), Is.EqualTo(4), "Those of the teammate.");
                    Assert.That(AssetDatabase.FindAssets("Letters", new[] { TemporaryFolder }).Length, Is.EqualTo(1), "Nothing of this user's was in the one before.");

                    // From here it goes the same way, with its picture.
                    Edit(font, "m_AtlasPadding", property => property.intValue = 5);
                    AssetDatabase.SaveAssets();
                    yield return Until(() => teammate.ContentsOf(guid) is { } sent && Encoding.UTF8.GetString(sent).Contains("m_AtlasPadding: 5"), "the font baked here");
                    Assert.That(teammate.AssetValue(id, "m_AtlasPadding"), Is.EqualTo("6"), "Only in the file.");
                    Assert.That(teammate.Refusals, Is.Empty);
                    foreach (var made in new[] { path, $"{TemporaryFolder}/LiberationSans.ttf", $"{TemporaryFolder}/TMP_SDF-Mobile.shader", $"{TemporaryFolder}/TMPro_Properties.cginc" })
                        AssetDatabase.DeleteAsset(made);
                }
            }
            finally
            {
                current.SetValue(null, null);
                UnityEngine.Object.DestroyImmediate(ownSettings);
                LogAssert.ignoreFailingMessages = false;
            }
        }
    }
}
