using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // A dynamic font of TextMesh Pro draws each letter into its atlas once some text needs it, in every Editor
        // its own (#1143). Where a letter is in that picture is nothing for others, who have another picture.
        [UnityTest]
        public IEnumerator RealServer_TheLettersThatAFontAddsToItselfStayInThisEditor()
        {
            var type = Type.GetType("TMPro.TMP_FontAsset, Unity.TextMeshPro", true);
            string path = null;
            // It asks for its resources.
            LogAssert.ignoreFailingMessages = true;
            using (var live = new SavedSceneSession(() =>
            {
                var made = (ScriptableObject)type.GetMethod("CreateFontAsset", new[] { typeof(Font) }).Invoke(null, new object[] { Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") });
                Assert.That(made != null, Is.True, "Unity makes a font asset of its own font.");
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
                Debug.Log($"~ font shared after letters: {Shared()}; file {new System.IO.FileInfo(path).Length}; notices {TeamForgeAssetEditService.Pending}");
                Assert.That(Shared(), Does.Not.Contain("Table").And.Not.Contain("Glyph").And.Not.Contain("m_Atlas"));

                // What a person sets in it is for everyone, and leaves the letters here as they are.
                Edit(font, "m_AtlasPadding", property => property.intValue = 7);
                yield return Until(() => teammate.AssetValue(id, "m_AtlasPadding") == "7", "a setting of the font");
                teammate.EditAsset(id, type, ("m_AtlasPadding", TeamForgeComponentEdits.Integer, "6"));
                yield return Until(() => { using (var serialized = new SerializedObject(font)) return serialized.FindProperty("m_AtlasPadding").intValue == 6; }, "the teammate's setting");
                Assert.That(Count("m_CharacterTable"), Is.EqualTo(8));
                Assert.That(Shared(), Does.Not.Contain("Table").And.Not.Contain("Glyph"));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
            LogAssert.ignoreFailingMessages = false;
        }
    }
}
