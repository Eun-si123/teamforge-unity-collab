using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With the real Universal Render Pipeline package, which one of the test Editors has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // By name, so a Project without the package can still build these tests.
        private static Type Urp(string name, string assembly = "Unity.RenderPipelines.Universal.Runtime")
        {
            var type = Type.GetType("UnityEngine.Rendering." + name + ", " + assembly);
            if (type == null) Assert.Ignore("This Project does not have the Universal Render Pipeline.");
            return type;
        }

        // As the Inspector of a Volume Profile or a Renderer does.
        private static ScriptableObject AddUrpPart(ScriptableObject asset, Type type, string list, string map = null)
        {
            var part = ScriptableObject.CreateInstance(type);
            part.name = type.Name;
            part.hideFlags = HideFlags.HideInInspector | HideFlags.HideInHierarchy;
            Undo.RegisterCreatedObjectUndo(part, "Add " + type.Name);
            AssetDatabase.AddObjectToAsset(part, asset);
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(part, out string _, out long id), Is.True);
            Edit(asset, list, property =>
            {
                property.arraySize++;
                property.GetArrayElementAtIndex(property.arraySize - 1).objectReferenceValue = part;
                if (map == null) return;
                var ids = property.serializedObject.FindProperty(map);
                ids.arraySize++;
                ids.GetArrayElementAtIndex(ids.arraySize - 1).longValue = id;
            });
            AssetDatabase.SaveAssetIfDirty(asset);
            return part;
        }

        private static string ShownBy(ScriptableObject asset, string path)
        {
            using (var serialized = new SerializedObject(asset))
            {
                var property = serialized.FindProperty(path);
                return property == null ? "nothing" : property.propertyType == SerializedPropertyType.ObjectReference ? property.objectReferenceValue?.GetType().Name
                    : property.propertyType == SerializedPropertyType.Float ? property.floatValue.ToString(System.Globalization.CultureInfo.InvariantCulture) : property.intValue.ToString();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AVolumeProfileAndARendererOfTheRealPipelineAreTheSameForEveryone()
        {
            var (bloomType, vignetteType) = (Urp("Universal.Bloom"), Urp("Universal.Vignette"));
            var featureType = Urp("Universal.FullScreenPassRendererFeature");
            ScriptableObject profile = null, renderer = null;
            using (var live = new SavedSceneSession(() =>
            {
                profile = NewAsset(ScriptableObject.CreateInstance(Urp("VolumeProfile", "Unity.RenderPipelines.Core.Runtime")), "Volume.asset");
                renderer = NewAsset(ScriptableObject.CreateInstance(Urp("Universal.UniversalRendererData")), "Renderer.asset");
                AssetDatabase.SaveAssets();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-universal");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var profileId = TeamForgeAssetReference.Of(profile);
                var rendererId = TeamForgeAssetReference.Of(renderer);

                // I add Bloom and turn it up.
                yield return Select(profile);
                var bloom = AddUrpPart(profile, bloomType, "components");
                var bloomId = TeamForgeAssetReference.Of(bloom);
                yield return Until(() => teammate.AssetValue(bloomId, TeamForgeSharedParts.Made) == TeamForgeComponentProperties.TypeNameOf(bloomType) &&
                    teammate.AssetValue(profileId, "components.Array.data[0]") == "asset:" + bloomId, "Bloom to be shared");
                Edit(bloom, "intensity.m_Value", property => property.floatValue = 2f);
                Edit(bloom, "intensity.m_OverrideState", property => property.boolValue = true);
                yield return Until(() => teammate.AssetValue(bloomId, "intensity.m_Value") == "2" && teammate.AssetValue(bloomId, "intensity.m_OverrideState") == "1", "its strength");

                // A teammate adds a Vignette.
                var vignetteId = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(profile)) + ":-2234567890123";
                teammate.EditAsset(vignetteId, vignetteType, (TeamForgeSharedParts.Made, Text, TeamForgeComponentProperties.TypeNameOf(vignetteType)), ("m_Name", Text, "Vignette"),
                    ("m_ObjectHideFlags", Integer, "3"), ("intensity.m_Value", Number, "0.5"), ("intensity.m_OverrideState", TeamForgeComponentEdits.Boolean, "1"));
                teammate.EditAsset(profileId, profile.GetType(), ("components.Array.size", Integer, "2"), ("components.Array.data[1]", TeamForgeComponentEdits.Reference, "asset:" + vignetteId));
                yield return Until(() => ShownBy(profile, "components.Array.data[1]") == "Vignette", "the teammate's Vignette");
                var vignette = (ScriptableObject)((IList)profile.GetType().GetField("components").GetValue(profile))[1];
                Assert.That(ShownBy(vignette, "intensity.m_Value"), Is.EqualTo("0.5"));
                Assert.That(ShownBy(bloom, "intensity.m_Value"), Is.EqualTo("2"));

                // A Renderer Feature, which the Renderer lists twice: the object and its number in the file.
                yield return Select(renderer);
                var feature = AddUrpPart(renderer, featureType, "m_RendererFeatures", "m_RendererFeatureMap");
                var featureId = TeamForgeAssetReference.Of(feature);
                yield return Until(() => teammate.AssetValue(featureId, TeamForgeSharedParts.Made) != null &&
                    teammate.AssetValue(rendererId, "m_RendererFeatures.Array.data[0]") == "asset:" + featureId &&
                    teammate.AssetValue(rendererId, "m_RendererFeatureMap.Array.data[0]") == featureId.Substring(33), "the Renderer Feature to be shared");
                yield return UntilAssetsAgree(teammate, profileId, profile);
                yield return UntilAssetsAgree(teammate, rendererId, renderer);
                Assert.That(teammate.Refusals, Is.Empty);
                Selection.activeObject = null;
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(profile));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(renderer));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ATeammateWhoSwitchesToTheRealPipelineSwitchesEveryone()
        {
            const string pipeline = "m_CustomRenderPipeline";
            var graphics = SettingsNamed("m_TransparencySortAxis.y");
            var rendererType = Urp("Universal.UniversalRendererData");
            var create = Urp("Universal.UniversalRenderPipelineAsset").GetMethod("Create", new[] { Urp("Universal.ScriptableRendererData") });
            Assert.That(create, Is.Not.Null);
            Assert.That(GraphicsSettings.defaultRenderPipeline == null, Is.True, "These tests start with the built-in one.");
            var made = new List<UnityEngine.Object>();
            try
            {
                using (var live = new SavedSceneSession(() =>
                {
                    made.Add(NewAsset(ScriptableObject.CreateInstance(rendererType), "Renderer.asset"));
                    made.Add(NewAsset((RenderPipelineAsset)create.Invoke(null, new object[] { made[0] }), "Pipeline.asset"));
                    AssetDatabase.SaveAssets();
                    new GameObject("Rock");
                }, delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-switch");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    var id = "asset:" + TeamForgeAssetReference.Of(made[1]);
                    teammate.EditAsset(graphics, TeamForgeProjectSettings.Of(graphics).GetType(), (pipeline, TeamForgeComponentEdits.Reference, id));
                    yield return Until(() => GraphicsSettings.defaultRenderPipeline == made[1], "the teammate's pipeline");
                    Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(made[1]));
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(graphics, pipeline), Is.EqualTo(id), "Nothing is sent back.");

                    GraphicsSettings.defaultRenderPipeline = null;
                    yield return Until(() => teammate.AssetValue(graphics, pipeline) == string.Empty, "my way back");
                    GraphicsSettings.defaultRenderPipeline = (RenderPipelineAsset)made[1];
                    yield return Until(() => teammate.AssetValue(graphics, pipeline) == id, "and there again");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                GraphicsSettings.defaultRenderPipeline = null;
                for (var index = made.Count - 1; index >= 0; index--) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(made[index]));
            }
            // Unity can compile again after that. No file of a teammate is written until it has loaded the
            // result, which it does not do by itself between two tests.
            yield return null;
            if (EditorApplication.isCompiling) yield return new WaitForDomainReload();
        }
    }
}
