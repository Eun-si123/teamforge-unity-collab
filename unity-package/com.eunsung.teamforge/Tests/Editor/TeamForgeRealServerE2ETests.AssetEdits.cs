using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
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
    // Values of Project assets, edited while a teammate edits them too (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string Number = TeamForgeComponentEdits.Number;
        private const string Integer = TeamForgeComponentEdits.Integer;
        private const string Text = TeamForgeComponentEdits.Text;

        [UnityTest]
        public IEnumerator RealServer_WhatAnotherProgramWritesIntoAMaterialIsShared()
        {
            Material paint = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                new GameObject("Wall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-written-outside");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var (path, id) = (AssetDatabase.GetAssetPath(paint), TeamForgeAssetReference.Of(paint));
                var text = File.ReadAllText(path);
                Assert.That(text, Does.Contain("m_CustomRenderQueue: -1"));
                // Nobody selected it, and nothing in Unity changed it.
                File.WriteAllText(path, text.Replace("m_CustomRenderQueue: -1", "m_CustomRenderQueue: 2450"));
                AssetDatabase.ImportAsset(path);
                yield return Until(() => teammate.AssetValue(id, "m_CustomRenderQueue") == "2450" && !TeamForgeAssetEditService.HasUnsent, "what was written into it");

                // What Unity saves was noticed as it was edited, so saving a teammate's value is no edit of mine.
                teammate.EditAsset(id, typeof(Material), ("float:_Metallic", Number, "0.75"));
                yield return Until(() => paint.GetFloat("_Metallic") == 0.75f, "the teammate's value");
                // That one is not in the file yet, so what is written into it does not take it back for anyone.
                File.WriteAllText(path, File.ReadAllText(path).Replace("m_CustomRenderQueue: 2450", "m_CustomRenderQueue: 2000"));
                AssetDatabase.ImportAsset(path);
                yield return Until(() => teammate.AssetValue(id, "m_CustomRenderQueue") == "2000" && !TeamForgeAssetEditService.HasUnsent, "what was written next");
                Assert.That(paint.GetFloat("_Metallic"), Is.EqualTo(0.75f));
                Assert.That(teammate.AssetValue(id, "float:_Metallic"), Is.EqualTo("0.75"));
                AssetDatabase.SaveAssets();
                teammate.EditAsset(id, typeof(Material), ("float:_Metallic", Number, "0.5"));
                yield return UntilAssetsAgree(teammate, id, paint);
                Assert.That(paint.GetFloat("_Metallic"), Is.EqualTo(0.5f));

                // A teammate's new file at a place that is taken here gets another name, and the user hears of it.
                var other = Guid.NewGuid().ToString("N");
                teammate.MakeAsset(other + ":2100000", path, text);
                yield return Until(() => TeamForgeNewAssets.IsHere(other), "the other Material");
                var otherPath = AssetDatabase.GUIDToAssetPath(other);
                Assert.That(otherPath, Is.Not.EqualTo(path));
                Assert.That(new List<TeamForgeDifferences.Item>(TeamForgeDifferences.Items).Find(item => item.key == other)?.korean, Does.Contain(otherPath));
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var made in new[] { path, otherPath }) AssetDatabase.DeleteAsset(made);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ValuesOfAMaterialAndASettingsAssetAreShared()
        {
            Material paint = null;
            TeamForgeAssetEditProbe tuning = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                tuning = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Tuning.asset");
                new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = paint;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                var paintId = TeamForgeAssetReference.Of(paint);
                var tuningId = TeamForgeAssetReference.Of(tuning);

                // As the Inspector of the Wall does.
                yield return Select(GameObject.Find("Wall"));
                Undo.RecordObject(paint, "Color");
                paint.color = new Color(0.25f, 1f, 1f, 1f);
                yield return Until(() => teammate.AssetValue(paintId, "color:_Color.r") == "0.25", "the new color to be shared");
                Assert.That(teammate.Assets[paintId].Keys, Is.EqualTo(new[] { "color:_Color.r" }), "Only what changed is sent.");
                Undo.PerformUndo();
                yield return Until(() => teammate.AssetValue(paintId, "color:_Color.r") == "1", "the undone color to be shared");

                yield return Select(tuning);
                Edit(tuning, "speed", property => property.floatValue = 2.5f);
                Edit(tuning, "material", property => property.objectReferenceValue = paint);
                yield return Until(() => teammate.AssetValue(tuningId, "material") == "asset:" + paintId, "the settings to be shared");
                Assert.That(teammate.AssetValue(tuningId, "speed"), Is.EqualTo("2.5"));
                Assert.That(teammate.Assets[tuningId], Has.Count.EqualTo(2));

                teammate.EditAsset(paintId, typeof(Material), ("float:_Metallic", Number, "0.75"), ("texture:_MainTex.scale.x", Number, "3"),
                    ("float:_TeamForgeNew", Number, "4"), ("keywords", Text, "_EMISSION"), ("m_CustomRenderQueue", Integer, "2450"));
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("title", Text, "fast"), ("numbers.Array.size", Integer, "2"),
                    ("numbers.Array.data[0]", Integer, "7"), ("numbers.Array.data[1]", Integer, "9"));
                yield return Until(() => tuning.title == "fast" && teammate.IsAnswered, "the teammate's values");
                Assert.That(paint.GetFloat("_Metallic"), Is.EqualTo(0.75f));
                Assert.That(paint.mainTextureScale, Is.EqualTo(new Vector2(3f, 1f)));
                Assert.That(paint.IsKeywordEnabled("_EMISSION"), Is.True);
                Assert.That(paint.renderQueue, Is.EqualTo(2450));
                Assert.That(TeamForgeMaterialValues.Read(paint)["float:_TeamForgeNew"].Text, Is.EqualTo("4"));
                Assert.That(tuning.numbers, Is.EqualTo(new[] { 7, 9 }));
                Assert.That(tuning.speed, Is.EqualTo(2.5f));
                Assert.That(EditorUtility.IsDirty(paint) && EditorUtility.IsDirty(tuning), Is.True, "Saving the Project writes them.");

                // The object of a [SerializeReference] field, then another one in its place.
                string RuleName(Type type) => type.FullName + ", " + type.Assembly.GetName().Name;
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("rule.@type", Text, RuleName(typeof(TeamForgeAssetEditProbe.Burn))),
                    ("rule.power", Integer, "5"), ("rule.seconds", Integer, "8"));
                yield return Until(() => tuning.rule is TeamForgeAssetEditProbe.Burn { power: 5, seconds: 8 } && teammate.IsAnswered, "the teammate's rule");
                Edit(tuning, "rule", property => property.managedReferenceValue = new TeamForgeAssetEditProbe.Push { power = 5 });
                yield return Until(() => teammate.AssetValue(tuningId, "rule.@type") == RuleName(typeof(TeamForgeAssetEditProbe.Push)), "the other rule to be shared");
                Assert.That(teammate.AssetValue(tuningId, "rule.power"), Is.EqualTo("5"));
                Assert.That(teammate.AssetValue(tuningId, "rule.direction"), Is.EqualTo("up"));

                // Both change the same value: everyone keeps the last one the Coordinator got.
                for (var round = 0; round < 8; round++)
                {
                    Edit(tuning, "speed", property => property.floatValue = 10f + round);
                    teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("speed", Number, (20 + round).ToString()), ("title", Text, "round " + round));
                    for (var end = EditorApplication.timeSinceStartup + 0.07; EditorApplication.timeSinceStartup < end;) yield return null;
                }
                yield return UntilAssetsAgree(teammate, tuningId, tuning);
                Assert.That(tuning.title, Is.EqualTo("round 7"));

                // Away for a while, both go on.
                yield return live.Drop();
                Edit(tuning, "speed", property => property.floatValue = 100f);
                Edit(tuning, "numbers.Array.data[0]", property => property.intValue = 70);
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("title", Text, "meanwhile"), ("numbers.Array.data[0]", Integer, "71"));
                yield return Until(() => teammate.IsAnswered, "the teammate's change");
                yield return live.Connect("ci-assets");
                yield return Until(() => teammate.AssetValue(tuningId, "speed") == "100", "the change made without a connection");
                yield return UntilAssetsAgree(teammate, tuningId, tuning);
                Assert.That(tuning.title, Is.EqualTo("meanwhile"));
                Assert.That(tuning.numbers[0], Is.EqualTo(71), "The teammate's change of the same value was shared first.");

                // Undo does not bring back what a teammate replaced.
                Undo.ClearAll();
                Edit(tuning, "title", property => property.stringValue = "mine");
                yield return Until(() => teammate.AssetValue(tuningId, "title") == "mine", "the new title to be shared");
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("title", Text, "theirs"));
                yield return Until(() => tuning.title == "theirs", "the teammate's title");
                Undo.PerformUndo();
                yield return UntilAssetsAgree(teammate, tuningId, tuning);
                Assert.That(tuning.title, Is.EqualTo("theirs"));

                // An asset that gets here only after its change did.
                var late = $"{live.Folder}/Late.mat";
                var guid = Guid.NewGuid().ToString("N");
                teammate.EditAsset(guid + ":2100000", typeof(Material), ("float:_Glossiness", Number, "0.125"));
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("material", TeamForgeComponentEdits.Reference, $"asset:{guid}:2100000"),
                    ("title", Text, "waits"));
                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("could not be applied: material"));
                yield return Until(() => tuning.title == "waits", "the rest of the change");
                Assert.That(tuning.material, Is.EqualTo(paint));
                AssetDatabase.SaveAssets();
                var source = AssetDatabase.GetAssetPath(paint);
                File.WriteAllText(late + ".meta", File.ReadAllText(source + ".meta").Replace(AssetDatabase.AssetPathToGUID(source), guid));
                File.WriteAllText(late, File.ReadAllText(source).Replace("m_Name: " + paint.name, "m_Name: Late"));
                AssetDatabase.ImportAsset(late);
                yield return Until(() => tuning.material != null && AssetDatabase.GetAssetPath(tuning.material) == late, "the new Material to be used");
                Assert.That(tuning.material.GetFloat("_Glossiness"), Is.EqualTo(0.125f));
                Assert.That(teammate.Refusals, Is.Empty);
                Selection.activeObject = null;
                foreach (var path in new[] { late, source, AssetDatabase.GetAssetPath(tuning) }) AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_TheEnvironmentOfASceneIsSharedAndStaysWhenItIsOpenedAgain()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-environment");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                var id = AssetDatabase.AssetPathToGUID(SceneManager.GetActiveScene().path) + ":2";
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");

                RenderSettings.fog = true;
                RenderSettings.fogColor = new Color(0.25f, RenderSettings.fogColor.g, RenderSettings.fogColor.b);
                yield return Until(() => teammate.AssetValue(id, "m_Fog") == "1" && teammate.AssetValue(id, "m_FogColor.r") == "0.25", "the fog to be shared");
                teammate.EditAsset(id, typeof(RenderSettings), ("m_FogDensity", Number, "0.25"), ("m_AmbientMode", Integer, "3"));
                yield return Until(() => RenderSettings.fogDensity == 0.25f, "the teammate's fog");
                Assert.That(RenderSettings.ambientMode, Is.EqualTo(UnityEngine.Rendering.AmbientMode.Flat));
                Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

                // The file still has what it had at first.
                yield return live.LeaveAndReopen();
                Assert.That(RenderSettings.fog, Is.False);
                teammate.EditAsset(id, typeof(RenderSettings), ("m_FogDensity", Number, "0.75"));
                yield return Until(() => teammate.IsAnswered, "the teammate's change");
                yield return live.Connect("ci-environment");
                yield return Until(() => RenderSettings.fog && RenderSettings.fogDensity == 0.75f, "the shared Environment");
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.AssetValue(id, "m_Fog"), Is.EqualTo("1"), "Opening the Scene again undoes nothing.");
                Assert.That(teammate.AssetValue(id, "m_FogDensity"), Is.EqualTo("0.75"));
                Assert.That(SharedRow(GameObject.Find("Rock")), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatTheLightsOfASceneWereBakedToIsShared()
        {
            LightingSettings fast = null, fine = null;
            using (var live = new SavedSceneSession(() =>
            {
                fast = NewAsset(new LightingSettings { lightmapResolution = 1f, lightmapper = LightingSettings.Lightmapper.ProgressiveCPU }, "Fast.lighting");
                fine = NewAsset(new LightingSettings { lightmapResolution = 2f, lightmapper = LightingSettings.Lightmapper.ProgressiveCPU }, "Fine.lighting");
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-baked");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                var id = AssetDatabase.AssetPathToGUID(SceneManager.GetActiveScene().path) + ":3";
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");

                Lightmapping.lightingSettings = fast;
                yield return Until(() => teammate.AssetValue(id, "m_LightingSettings") == "asset:" + TeamForgeAssetReference.Of(fast), "the settings");
                teammate.EditAsset(id, typeof(LightmapSettings), ("m_LightingSettings", TeamForgeComponentEdits.Reference, "asset:" + TeamForgeAssetReference.Of(fine)));
                yield return Until(() => Lightmapping.TryGetLightingSettings(out var used) && used == fine, "the teammate's settings");

                Assert.That(Lightmapping.Bake(), Is.True);
                var baked = Lightmapping.lightingDataAsset;
                Assert.That(baked != null, Is.True, "the baked data");
                var reference = TeamForgeAssetReference.Of(baked);
                yield return Until(() => teammate.AssetValue(id, "m_LightingDataAsset") == "asset:" + reference &&
                    teammate.ContentsOf(reference.Substring(0, 32)) != null, "what was baked");
                teammate.EditAsset(id, typeof(LightmapSettings), ("m_LightingDataAsset", TeamForgeComponentEdits.Reference, string.Empty));
                yield return Until(() => Lightmapping.lightingDataAsset == null, "the teammate to clear it");
                teammate.EditAsset(id, typeof(LightmapSettings), ("m_LightingDataAsset", TeamForgeComponentEdits.Reference, "asset:" + reference));
                yield return Until(() => Lightmapping.lightingDataAsset == baked, "the teammate to bring it back");
                Assert.That(teammate.Refusals, Is.Empty);
                var folder = AssetDatabase.GetAssetPath(baked);
                AssetDatabase.DeleteAsset(folder.Substring(0, folder.LastIndexOf('/')));
                foreach (var made in new[] { fast, fine }) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(made));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatIsBakedAgainShowsInTheOpenScene()
        {
            LightingSettings few = null, many = null;
            using (var live = new SavedSceneSession(() =>
            {
                few = NewAsset(new LightingSettings { lightmapResolution = 1f, lightmapMaxSize = 64, lightmapper = LightingSettings.Lightmapper.ProgressiveCPU }, "Few.lighting");
                many = NewAsset(new LightingSettings { lightmapResolution = 6f, lightmapMaxSize = 64, lightmapper = LightingSettings.Lightmapper.ProgressiveCPU }, "Many.lighting");
                for (var index = 0; index < 3; index++)
                {
                    var wall = GameObject.CreatePrimitive(PrimitiveType.Plane);
                    wall.name = "Wall " + index;
                    wall.transform.position = Vector3.right * index * 20f;
                    wall.transform.localScale = Vector3.one * (1 + index);
                    GameObjectUtility.SetStaticEditorFlags(wall, StaticEditorFlags.ContributeGI | StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic);
                }
                new GameObject("Sun", typeof(Light)).GetComponent<Light>().lightmapBakeType = LightmapBakeType.Baked;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-baked-again");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall 0")) != null, "the Session");
                var sceneGuid = AssetDatabase.AssetPathToGUID(SceneManager.GetActiveScene().path);
                Vector4 PlaceOf(string name) => GameObject.Find(name).GetComponent<MeshRenderer>().lightmapScaleOffset;

                Lightmapping.lightingSettings = few;
                Assert.That(Lightmapping.Bake(), Is.True);
                var reference = TeamForgeAssetReference.Of(Lightmapping.lightingDataAsset);
                var guid = reference.Substring(0, 32);
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var first = File.ReadAllBytes(path);
                var (firstHash, place) = (TeamForgeMediaFiles.Read(path).Hash, PlaceOf("Wall 0"));
                yield return Until(() => teammate.ContentsOf(guid) != null, "what was baked");
                Lightmapping.lightingSettings = many;
                Assert.That(Lightmapping.Bake(), Is.True);
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                Assert.That(PlaceOf("Wall 0"), Is.Not.EqualTo(place), "The other size has another place for it.");
                yield return Until(() => teammate.ContentsOf(guid)?.SequenceEqual(first) == false, "what was baked again");
                teammate.MakeMedia(guid, path, first, TeamForgeMediaFiles.ReadMeta(path), TeamForgeMediaFiles.Read(path).Hash);
                yield return Until(() => TeamForgeMediaFiles.Read(path)?.Hash == firstHash && PlaceOf("Wall 0") == place, "what the teammate baked to show");

                // Unity computes this in a process of its own.
                var id = sceneGuid + ":1";
                Assert.That(StaticOcclusionCulling.Compute(), Is.True);
                yield return Until(() => teammate.AssetValue(id, "m_OcclusionCullingData")?.StartsWith("asset:") == true, "the occlusion culling: " +
                    string.Join(", ", TeamForgeSceneEnvironment.Read(TeamForgeSceneEnvironment.Current(":1", out _)).Select(pair => $"{pair.Key} {pair.Value.Kind} {pair.Value.Text}")));
                var culling = teammate.AssetValue(id, "m_OcclusionCullingData");
                var cullingGuid = culling.Substring(6, 32);
                yield return Until(() => teammate.ContentsOf(cullingGuid) != null, "its data, a " + AssetDatabase.GetMainAssetTypeAtPath(AssetDatabase.GUIDToAssetPath(cullingGuid)));
                teammate.EditAsset(id, typeof(UnityEngine.Object), ("m_OcclusionCullingData", TeamForgeComponentEdits.Reference, string.Empty));
                yield return Until(() => TeamForgeSceneEnvironment.Read(TeamForgeSceneEnvironment.Current(":1", out _))["m_OcclusionCullingData"].Text.Length == 0, "the teammate to clear it");
                teammate.EditAsset(id, typeof(UnityEngine.Object), ("m_OcclusionCullingData", TeamForgeComponentEdits.Reference, culling));
                yield return Until(() => TeamForgeSceneEnvironment.Read(TeamForgeSceneEnvironment.Current(":1", out _))["m_OcclusionCullingData"].Text == culling, "the teammate to bring it back");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path.Substring(0, path.LastIndexOf('/')));
                AssetDatabase.DeleteAsset(AssetDatabase.GUIDToAssetPath(cullingGuid));
                foreach (var made in new[] { few, many }) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(made));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_TheNameOfANewLayerIsShared()
        {
            using (var layers = new EmptyLayers())
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                layers.Name(2, "TeamForge Own");
                yield return live.JoinTeammate();
                yield return live.Connect("ci-layers");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Assets, Is.Empty, "Nobody named one yet.");

                const string id = TeamForgeLayerNames.Reference;
                var type = TeamForgeLayerNames.Asset.GetType();
                layers.Name(0, "TeamForge Enemies");
                yield return Until(() => teammate.AssetValue(id, layers.Path(0)) == "TeamForge Enemies", "the name to be shared");
                Assert.That(teammate.Assets[id].Keys, Is.EqualTo(new[] { layers.Path(0) }));

                teammate.EditAsset(id, type, (layers.Path(1), Text, "TeamForge Allys"));
                yield return Until(() => layers.NameOf(1) == "TeamForge Allys", "the teammate's name");
                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("is 'TeamForge Own' in your Project"));
                teammate.EditAsset(id, type, (layers.Path(2), Text, "TeamForge Theirs"), (layers.Path(1), Text, "TeamForge Allies"));
                yield return Until(() => layers.NameOf(1) == "TeamForge Allies", "a name from this Session to change again");
                Assert.That(layers.NameOf(2), Is.EqualTo("TeamForge Own"));
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.AssetValue(id, layers.Path(2)), Is.EqualTo("TeamForge Theirs"), "Mine is not sent over it.");

                // Of Rendering Layers there are as many as someone added.
                var next = RenderingLayerMask.GetRenderingLayerCount();
                teammate.EditAsset(id, type, (TeamForgeLayerNames.PathOf(next, true), Text, "TeamForge Lit"));
                yield return Until(() => RenderingLayerMask.NameToRenderingLayer("TeamForge Lit") == next, "the teammate's Rendering Layer");
                Assert.That(UnityEditor.Rendering.RenderPipelineEditorUtility.TryAddRenderingLayerName("TeamForge Dark"), Is.True);
                yield return Until(() => teammate.AssetValue(id, TeamForgeLayerNames.PathOf(next + 1, true)) == "TeamForge Dark", "mine to be shared");
                Assert.That(UnityEditor.Rendering.RenderPipelineEditorUtility.TryRemoveLastRenderingLayerName() && UnityEditor.Rendering.RenderPipelineEditorUtility.TryRemoveLastRenderingLayerName(), Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ATerrainGoesToEveryoneEachTimeItIsSaved()
        {
            // By name: a Project can be without Unity's Terrain module.
            var type = Type.GetType("UnityEngine.TerrainData, UnityEngine.TerrainModule");
            if (type == null) Assert.Ignore("This Editor has no Terrain module.");
            string path = null;
            using (var live = new SavedSceneSession(() =>
            {
                path = AssetDatabase.GetAssetPath(NewAsset((UnityEngine.Object)Activator.CreateInstance(type), "Hills.asset"));
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-terrain");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                // The file is read before anyone would start to paint.
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var guid = AssetDatabase.AssetPathToGUID(path);
                float WidthAt(string place) => ((Vector3)type.GetProperty("size").GetValue(AssetDatabase.LoadMainAssetAtPath(place))).x;
                void Paint(float width)
                {
                    var hills = AssetDatabase.LoadMainAssetAtPath(path);
                    type.GetProperty("size").SetValue(hills, new Vector3(width, 50f, 100f));
                    EditorUtility.SetDirty(hills);
                }
                bool HasMine() => teammate.ContentsOf(guid) is { } bytes && TeamForgeMediaFiles.Sha256Of(new MemoryStream(bytes)) == TeamForgeMediaFiles.Read(path).Sha256;

                Paint(100f);
                AssetDatabase.SaveAssets();
                yield return Until(HasMine, "the Terrain to be shared");
                var first = File.ReadAllBytes(path);
                var firstHash = TeamForgeMediaFiles.Read(path).Hash;
                Paint(200f);
                AssetDatabase.SaveAssets();
                yield return Until(() => HasMine() && teammate.ContentsOf(guid).Length != 0 && TeamForgeMediaFiles.Read(path).Hash != firstHash, "the next version");
                var second = File.ReadAllBytes(path);

                // A teammate saves another version, and once more while this one is being painted.
                var meta = TeamForgeMediaFiles.ReadMeta(path);
                teammate.MakeMedia(guid, path, first, meta, TeamForgeMediaFiles.Read(path).Hash);
                yield return Until(() => WidthAt(path) == 100f, "the teammate's Terrain");
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(first));
                Paint(300f);
                teammate.MakeMedia(guid, path, second, meta, firstHash);
                for (var end = EditorApplication.timeSinceStartup + 2.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(WidthAt(path), Is.EqualTo(300f), "It waits until this one is saved.");
                AssetDatabase.SaveAssets();
                yield return Until(() => WidthAt(path) == 200f, "the teammate's next version");
                var copy = path.Insert(path.LastIndexOf('.'), " (mine)");
                Assert.That(WidthAt(copy), Is.EqualTo(300f), "Nothing is lost.");

                // A new one, as making a Terrain in the Scene does.
                var made = AssetDatabase.GetAssetPath(NewAsset((UnityEngine.Object)Activator.CreateInstance(type), "Valley.asset"));
                yield return Until(() => teammate.ContentsOf(AssetDatabase.AssetPathToGUID(made)) != null, "the new Terrain to be shared");

                // Settings with too much in them for a message, both ways.
                var noise = new byte[90000];
                new System.Random(7).NextBytes(noise);
                var large = ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>();
                large.title = Convert.ToBase64String(noise);
                var largePath = AssetDatabase.GetAssetPath(NewAsset(large, "Large.asset"));
                var largeGuid = AssetDatabase.AssetPathToGUID(largePath);
                yield return Until(() => teammate.ContentsOf(largeGuid) != null, "the large settings to be shared");
                var theirGuid = Guid.NewGuid().ToString("N");
                var theirPath = largePath.Insert(largePath.LastIndexOf('.'), " of theirs");
                teammate.MakeMedia(theirGuid, theirPath, teammate.ContentsOf(largeGuid), TeamForgeMediaFiles.ReadMeta(largePath).Replace(largeGuid, theirGuid));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(theirPath) != null, "the teammate's settings");
                Assert.That(AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(theirPath).title, Is.EqualTo(large.title));
                Assert.That(teammate.Files, Is.Empty);
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var place in new[] { path, copy, made, largePath, theirPath }) AssetDatabase.DeleteAsset(place);
            }
        }

#if TEAMFORGE_TERRAIN
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ATerrainThatTwoPeoplePaintedHasTheWorkOfBoth([Values] bool wasTheSameBefore)
        {
            string path = null, layer = null;
            byte[] theirs = null;
            using (var live = new SavedSceneSession(() =>
            {
                var grass = new TerrainLayer();
                layer = AssetDatabase.GetAssetPath(NewAsset(grass, "Grass.terrainlayer"));
                var terrain = new TerrainData { heightmapResolution = 33, alphamapResolution = 16 };
                path = AssetDatabase.GetAssetPath(NewAsset(terrain, "Dunes.asset"));
                terrain.terrainLayers = new[] { grass };
                AssetDatabase.SaveAssets();
                // What the teammate makes of it.
                var before = File.ReadAllBytes(path);
                terrain.SetHeights(20, 21, new[,] { { 0.25f } });
                EditorUtility.SetDirty(terrain);
                AssetDatabase.SaveAssets();
                theirs = File.ReadAllBytes(path);
                File.WriteAllBytes(path, before);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-terrain-of-both");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var guid = AssetDatabase.AssetPathToGUID(path);
                float HeightAt(int x, int y) => AssetDatabase.LoadAssetAtPath<TerrainData>(path).GetHeights(x, y, 1, 1)[0, 0];
                void Raise(int x, int y)
                {
                    var terrain = AssetDatabase.LoadAssetAtPath<TerrainData>(path);
                    terrain.SetHeights(x, y, new[,] { { 0.5f } });
                    EditorUtility.SetDirty(terrain);
                }
                bool HasMine() => teammate.ContentsOf(guid) is { } bytes && TeamForgeMediaFiles.Sha256Of(new MemoryStream(bytes)) == TeamForgeMediaFiles.Read(path).Sha256;
                Assert.That(HeightAt(20, 21), Is.Zero);

                // Theirs is shared while mine is not saved yet.
                Raise(3, 4);
                teammate.MakeMedia(guid, path, theirs, TeamForgeMediaFiles.ReadMeta(path),
                    wasTheSameBefore ? TeamForgeMediaFiles.Read(path).Hash : TeamForgeNewAssets.HashOf("another"));
                for (var end = EditorApplication.timeSinceStartup + 2.5; EditorApplication.timeSinceStartup < end;) yield return null;
                AssetDatabase.SaveAssets();
                if (!wasTheSameBefore)
                {
                    // Nobody can tell what else was different here.
                    var copy = path.Insert(path.LastIndexOf('.'), " (mine)");
                    yield return Until(() => HeightAt(20, 21) > 0.2f && AssetDatabase.LoadAssetAtPath<TerrainData>(copy) != null, "both versions");
                    Assert.That(AssetDatabase.LoadAssetAtPath<TerrainData>(copy).GetHeights(3, 4, 1, 1)[0, 0], Is.GreaterThan(0.4f));
                    Assert.That(HeightAt(3, 4), Is.Zero);
                    foreach (var place in new[] { path, copy, layer }) AssetDatabase.DeleteAsset(place);
                    yield break;
                }
                yield return Until(() => HeightAt(20, 21) > 0.2f && HeightAt(3, 4) > 0.4f && HasMine(), "the work of both");
                Assert.That(File.Exists(path.Insert(path.LastIndexOf('.'), " (mine)")), Is.False, "Nothing of mine is missing.");

                // And from there on as before.
                Raise(6, 7);
                AssetDatabase.SaveAssets();
                yield return Until(() => HasMine() && HeightAt(6, 7) > 0.4f, "the next version");
                Assert.That(HeightAt(20, 21), Is.GreaterThan(0.2f));

                // What is not sent yet stays when a teammate gives the Terrain another name.
                Raise(8, 9);
                var renamed = path.Replace("Dunes", "Hills");
                teammate.MoveAssets((guid, renamed));
                yield return Until(() => AssetDatabase.GUIDToAssetPath(guid) == renamed, "the new name");
                path = renamed;
                yield return Until(() => HasMine() && !TeamForgeNewAssets.HasUnsent, "what was painted before");
                Assert.That(HeightAt(8, 9), Is.GreaterThan(0.4f));

                // Undoing a stroke from before a teammate's version came would undo theirs as well.
                var saved = AssetDatabase.LoadAssetAtPath<TerrainData>(path);
                Undo.RegisterCompleteObjectUndo(saved, "Paint");
                Raise(10, 11);
                AssetDatabase.SaveAssets();
                yield return Until(() => HasMine() && !TeamForgeNewAssets.HasUnsent, "one more stroke");
                var latin = System.Text.Encoding.GetEncoding("ISO-8859-1");
                teammate.MakeMedia(guid, path, latin.GetBytes(latin.GetString(theirs).Replace("Dunes", "Hills")), TeamForgeMediaFiles.ReadMeta(path), TeamForgeMediaFiles.Read(path).Hash);
                yield return Until(() => HeightAt(10, 11) == 0f && HeightAt(20, 21) > 0.2f, "the teammate's version");
                Undo.PerformUndo();
                Assert.That((HeightAt(10, 11), HeightAt(8, 9)), Is.EqualTo((0f, 0f)));
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var place in new[] { path, layer }) AssetDatabase.DeleteAsset(place);
            }
        }
#endif

        [TestCase(null, "0 Default\n5 Own", "0 Default\n7 Sky", ExpectedResult = "0 Default\n5 Own\n7 Sky")]
        [TestCase("0 Default", "0 Default\n5 Own", "7 Sky\n0 Default\n8 Top", ExpectedResult = "7 Sky\n0 Default\n5 Own\n8 Top")]
        [TestCase("0 Default\n5 A\n6 B", "0 Default\n5 A\n6 B", "6 B\n0 Default", ExpectedResult = "6 B\n0 Default")]
        [TestCase("0 Default\n5 A\n6 B", "6 Mine\n0 Default", "0 Default\n6 Theirs\n5 A", ExpectedResult = "0 Default\n6 Mine")]
        [TestCase("0 Default", "5 First\n0 Default", "0 Default", ExpectedResult = "5 First\n0 Default")]
        [TestCase("0 Default\n5 A\n6 B", "6 B\n0 Default\n5 A", "0 Default\n5 A\n6 B\n7 New", ExpectedResult = "6 B\n7 New\n0 Default\n5 A")]
        public string SortingLayersOfTwoPeopleAreMerged(string before, string mine, string theirs) => TeamForgeSharedList.Merge(before, mine, theirs, TeamForgeSortingLayers.Split);

        [UnityTest]
        public IEnumerator RealServer_NewSortingLayersOfBothAreInEveryList()
        {
            var original = SortingLayersNow();
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Rock", typeof(SpriteRenderer)), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-sorting-layers");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody made one yet.");

                    // Both make one before either has the other's.
                    const string id = TeamForgeLayerNames.Reference;
                    teammate.EditAsset(id, TeamForgeLayerNames.Asset.GetType(), (TeamForgeSortingLayers.Path, Text, original + "\n4000000001 TeamForge Sky"));
                    SetSortingLayers(original + "\n77 TeamForge Player");
                    bool HasBoth(string list) => list != null && list.Contains("\n4000000001 TeamForge Sky") && list.Contains("\n77 TeamForge Player");
                    yield return Until(() => HasBoth(SortingLayersNow()) && teammate.AssetValue(id, TeamForgeSortingLayers.Path) == SortingLayersNow(), "both Sorting Layers");
                    Assert.That(Array.ConvertAll(SortingLayer.layers, layer => layer.name), Has.Member("TeamForge Sky").And.Member("TeamForge Player"));
                    GameObject.Find("Rock").GetComponent<SpriteRenderer>().sortingLayerName = "TeamForge Sky";
                    Assert.That(unchecked((uint)GameObject.Find("Rock").GetComponent<SpriteRenderer>().sortingLayerID), Is.EqualTo(4000000001u));

                    // Deleted by the teammate.
                    teammate.EditAsset(id, TeamForgeLayerNames.Asset.GetType(), (TeamForgeSortingLayers.Path, Text, original));
                    yield return Until(() => SortingLayersNow() == original, "the deletion");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally { SetSortingLayers(original); }
        }

        // One that this Project had all along, and that nobody deleted.
        [UnityTest]
        public IEnumerator RealServer_ASortingLayerOnlyThisProjectHasStays()
        {
            var original = SortingLayersNow();
            try
            {
                SetSortingLayers(original + "\n77 TeamForge Own");
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-own-sorting-layer");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    foreach (var name in new[] { "TeamForge Sky", "TeamForge Air" })
                    {
                        teammate.EditAsset(TeamForgeLayerNames.Reference, TeamForgeLayerNames.Asset.GetType(), (TeamForgeSortingLayers.Path, Text, original + "\n78 " + name));
                        yield return Until(() => SortingLayersNow().Contains("\n78 " + name), "the teammate's Sorting Layer");
                        Assert.That(SortingLayersNow(), Does.Contain("\n77 TeamForge Own"));
                    }
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(TeamForgeLayerNames.Reference, TeamForgeSortingLayers.Path), Is.EqualTo(original + "\n78 TeamForge Air"), "Nobody changed the list here.");
                }
            }
            finally { SetSortingLayers(original); }
        }

        [UnityTest]
        public IEnumerator RealServer_WhichLayersCollideIsTheSameForEveryone()
        {
            var gravity = Physics.gravity;
            var isIgnored = Physics.GetIgnoreLayerCollision(29, 30);
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-physics");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");

                    var id = System.Linq.Enumerable.First(TeamForgeProjectSettings.References);
                    var settings = TeamForgeProjectSettings.Of(id);
                    var before = TeamForgeAssetEdits.Read(settings);
                    Physics.IgnoreLayerCollision(29, 30, !isIgnored);
                    yield return Until(() => teammate.Assets.ContainsKey(id), "the collisions to be shared");
                    Assert.That(teammate.Assets[id].Keys, Has.Count.EqualTo(2).And.All.StartsWith("m_LayerCollisionMatrix"));

                    // The teammate undoes that, and changes something else.
                    var undone = new List<(string, string, string)> { ("m_Gravity.y", Number, "-4") };
                    foreach (var path in teammate.Assets[id].Keys) undone.Add((path, before[path].Kind, before[path].Text));
                    teammate.EditAsset(id, settings.GetType(), undone.ToArray());
                    yield return Until(() => Physics.gravity.y == -4f, "the teammate's gravity");
                    Assert.That(Physics.GetIgnoreLayerCollision(29, 30), Is.EqualTo(isIgnored));
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                Physics.gravity = gravity;
                Physics.IgnoreLayerCollision(29, 30, isIgnored);
            }
        }

        private static string SortingLayersNow() => TeamForgeLayerNames.Read()[TeamForgeSortingLayers.Path].Text;

        private static void SetSortingLayers(string list)
        {
            using (var serialized = new SerializedObject(TeamForgeLayerNames.Asset))
            {
                Assert.That(TeamForgeSortingLayers.TryWrite(serialized, new TeamForgeComponentValueDto { path = TeamForgeSortingLayers.Path, kind = Text, value = list }), Is.True);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        // Three user Layers without a name, which they have again afterwards.
        private sealed class EmptyLayers : IDisposable
        {
            private readonly List<int> _layers = new List<int>();

            internal EmptyLayers()
            {
                for (var layer = 31; layer >= 6 && _layers.Count < 3; layer--)
                    if (LayerMask.LayerToName(layer).Length == 0) _layers.Add(layer);
                Assert.That(_layers, Has.Count.EqualTo(3));
            }

            internal string Path(int index) => TeamForgeLayerNames.PathOf(_layers[index]);
            internal string NameOf(int index) => LayerMask.LayerToName(_layers[index]);

            internal void Name(int index, string name)
            {
                using (var serialized = new SerializedObject(TeamForgeLayerNames.Asset))
                {
                    serialized.FindProperty(Path(index)).stringValue = name;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                Assert.That(NameOf(index), Is.EqualTo(name));
            }

            public void Dispose()
            {
                for (var index = 0; index < _layers.Count; index++) Name(index, string.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AnAssetMadeInTheSessionIsMadeForEveryone()
        {
            TeamForgeAssetEditProbe template = null;
            using (var live = new SavedSceneSession(() =>
            {
                template = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Template.asset");
                new GameObject("Wall", typeof(MeshRenderer));
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");

                var fresh = NewAsset(new Material(Shader.Find("Standard")), "Fresh.mat");
                var freshPath = AssetDatabase.GetAssetPath(fresh);
                var freshId = TeamForgeAssetReference.Of(fresh);
                yield return Until(() => teammate.Files.Count == 1, "the new Material to be shared");
                Assert.That(teammate.Files[0].asset, Is.EqualTo(freshId));
                Assert.That(teammate.Files[0].path, Is.EqualTo(freshPath));
                Assert.That(TeamForgeNewAssets.Unpack(teammate.Files[0].data), Is.EqualTo(File.ReadAllText(freshPath)));

                var guid = Guid.NewGuid().ToString("N");
                var path = $"{live.Folder}/Team {guid.Substring(0, 6)}/Theirs.asset";
                var id = guid + TeamForgeAssetReference.Of(template).Substring(32);
                // Its values can be here first.
                teammate.EditAsset(id, typeof(TeamForgeAssetEditProbe), ("speed", Number, "5"), ("material", TeamForgeComponentEdits.Reference, "asset:" + freshId));
                teammate.MakeAsset(id, path, File.ReadAllText(AssetDatabase.GetAssetPath(template)).Replace("m_Name: Template", "m_Name: Theirs"));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(path) is { } made && made.speed == 5f, "the teammate's asset");
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                Assert.That(AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(path).material, Is.EqualTo(fresh));
                Assert.That(teammate.Files, Has.Count.EqualTo(1), "What a teammate made is not sent back.");

                // One I delete does not come back when I join again.
                AssetDatabase.SaveAssets();
                AssetDatabase.DeleteAsset(freshPath);
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-new-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the Session again");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(File.Exists(freshPath), Is.False);
                Assert.That(AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(path), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(Path.GetDirectoryName(path).Replace('\\', '/'));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(template));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_LateEditorGetsMaterialReferencedByATeammateAfterLocalWithdrawal()
        {
            TeamForgeAssetEditProbe tuning = null;
            var cleanup = new List<string>();
            try
            {
                using (var live = new SavedSceneSession(() =>
                {
                    tuning = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "RetentionSettings.asset");
                    cleanup.Add(AssetDatabase.GetAssetPath(tuning));
                    new GameObject("Ground");
                }, delayMilliseconds: 60))
                {
                    var peer = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-retention-author");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    var tuningPath = AssetDatabase.GetAssetPath(tuning);
                    var tuningId = TeamForgeAssetReference.Of(tuning);
                    var baselineSettings = File.ReadAllText(tuningPath);
                    var paint = NewAsset(new Material(Shader.Find("Standard")), "RetentionPaint.mat");
                    var paintPath = AssetDatabase.GetAssetPath(paint);
                    cleanup.Add(paintPath);
                    var spare = NewAsset(new Material(Shader.Find("Standard")), "RetentionSpare.mat");
                    var sparePath = AssetDatabase.GetAssetPath(spare);
                    cleanup.Add(sparePath);
                    var paintId = TeamForgeAssetReference.Of(paint);
                    var spareId = TeamForgeAssetReference.Of(spare);
                    var reference = "asset:" + paintId;
                    var original = File.ReadAllText(paintPath);
                    yield return Until(() => peer.Files.Exists(file => file.asset == paintId) &&
                        peer.Files.Exists(file => file.asset == spareId) && !TeamForgeNewAssets.HasUnsent, "both new files");
                    peer.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe),
                        ("material", TeamForgeComponentEdits.Reference, reference));
                    yield return Until(() => tuning.material == paint && peer.IsAnswered, "the teammate's Material reference");

                    // Ordinary deletion of these local copies, not deletion of the teammate's edit.
                    string kept = null, removed = null;
                    void Observe(string type, string json)
                    {
                        if (type != "asset_file_applied") return;
                        var reply = TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json);
                        if (reply.connectionId != TeamForgeConnectionService.ConnectionId || reply.data != "") return;
                        if (reply.asset == paintId) kept = reply.outcome;
                        if (reply.asset == spareId) removed = reply.outcome;
                    }
                    TeamForgeConnectionService.AssetMessageReceived += Observe;
                    try
                    {
                        Assert.That(AssetDatabase.DeleteAsset(paintPath), Is.True);
                        Assert.That(AssetDatabase.DeleteAsset(sparePath), Is.True);
                        yield return Until(() => kept != null && removed != null, "both withdrawal receipts");
                        Assert.That(kept, Is.EqualTo("kept"));
                        Assert.That(removed, Is.EqualTo("removed"));
                        Assert.That(File.Exists(paintPath) || File.Exists(sparePath), Is.False);
                        Assert.That(peer.AssetValue(tuningId, "material"), Is.EqualTo(reference));
                    }
                    finally { TeamForgeConnectionService.AssetMessageReceived -= Observe; }

                    // Reuse the test Editor with a clean baseline and a different participant identity.
                    yield return live.LeaveAndReopen();
                    // Nothing is known of the Session there. By its address alone it is the same one where the Host keeps Sessions.
                    typeof(TeamForgeAssetEditService).GetField("_session", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, string.Empty);
                    // Reset the serialized settings to the same bytes a clean Project would have.
                    EditorUtility.ClearDirty(tuning);
                    File.WriteAllText(tuningPath, baselineSettings);
                    AssetDatabase.ImportAsset(tuningPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    Assert.That(AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(tuningPath).material == null, Is.True);
                    var files = new List<string>();
                    bool receivedReference = false, receivedFinalEdits = false;
                    void ObserveSnapshot(string type, string json)
                    {
                        if (type == "asset_files_snapshot")
                            foreach (var file in TeamForgeProtocol.Deserialize<AssetFilesSnapshotMessage>(json).files) files.Add(file.asset);
                        else if (type == "asset_edits_snapshot")
                        {
                            var snapshot = TeamForgeProtocol.Deserialize<AssetEditsSnapshotMessage>(json);
                            foreach (var edit in snapshot.assets)
                                if (edit.asset == tuningId && Array.Exists(edit.values, value => value.path == "material" &&
                                    value.kind == TeamForgeComponentEdits.Reference && value.value == reference)) receivedReference = true;
                            if (!snapshot.more) receivedFinalEdits = true;
                        }
                    }
                    using (var lateLink = new SlowLink(60))
                    {
                        TeamForgeConnectionService.AssetMessageReceived += ObserveSnapshot;
                        try
                        {
                            yield return live.Connect("ci-retention-late", lateLink.Address);
                            yield return Until(() => receivedFinalEdits && receivedReference && files.Contains(paintId) &&
                                TeamForgeAssetEditService.IsReady && AssetDatabase.LoadAssetAtPath<Material>(paintPath) != null &&
                                AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(tuningPath).material != null,
                                "the retained snapshot file and its actual Unity reference");
                            Assert.That(files, Does.Not.Contain(spareId));
                            Assert.That(peer.AssetValue(tuningId, "material"), Is.EqualTo(reference));
                            yield return live.Leave();
                        }
                        finally { TeamForgeConnectionService.AssetMessageReceived -= ObserveSnapshot; }
                    }
                    var restored = AssetDatabase.LoadAssetAtPath<Material>(paintPath);
                    Assert.That(TeamForgeAssetReference.Of(restored), Is.EqualTo(paintId));
                    Assert.That(File.ReadAllText(paintPath).Replace("\r\n", "\n"), Is.EqualTo(original.Replace("\r\n", "\n")));
                    Assert.That(AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(tuningPath).material, Is.EqualTo(restored));
                    Assert.That(File.Exists(sparePath), Is.False);
                    Assert.That(peer.Refusals, Is.Empty);
                }
            }
            finally
            {
                foreach (var path in cleanup) AssetDatabase.DeleteAsset(path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AnimationFilesChangeInEveryProject()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-animation");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var clip = NewAsset(new AnimationClip { frameRate = 60f }, "Walk.anim");
                var clipPath = AssetDatabase.GetAssetPath(clip);
                var clipId = TeamForgeAssetReference.Of(clip);
                var controllerPath = $"{live.Folder}/Walker.controller";
                var controller = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
                var controllerId = TeamForgeAssetReference.Of(controller);
                string TeammatesText(string id) => teammate.Files.FindLast(file => file.asset == id) is { } last ? TeamForgeNewAssets.Unpack(last.data) : string.Empty;
                yield return Until(() => TeammatesText(clipId).Contains("m_SampleRate: 60") && TeammatesText(controllerId).Length != 0, "both new files");

                // Edited in its window, and saved.
                controller.AddMotion(clip);
                AssetDatabase.SaveAssets();
                yield return Until(() => TeammatesText(controllerId).Contains(clipId.Substring(0, 32)), "the state with the clip");

                // A teammate changes the clip, then once more while it has unsaved changes here.
                var shared = TeammatesText(clipId);
                var theirs = shared.Replace("m_SampleRate: 60", "m_SampleRate: 30");
                teammate.MakeAsset(clipId, clipPath, theirs, TeamForgeNewAssets.HashOf(shared));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath).frameRate == 30f, "the teammate's change");
                Assert.That(File.ReadAllText(clipPath), Is.EqualTo(theirs));
                clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                clip.frameRate = 24f;
                EditorUtility.SetDirty(clip);
                teammate.MakeAsset(clipId, clipPath, theirs.Replace("m_SampleRate: 30", "m_SampleRate: 12"), TeamForgeNewAssets.HashOf(theirs));
                yield return Until(() => teammate.IsAnswered, "the teammate's answer");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(clip.frameRate, Is.EqualTo(24f), "Unsaved changes stay.");
                AssetDatabase.SaveAssets();
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath).frameRate, Is.EqualTo(12f), "Everyone has the same.");
                var copyPath = clipPath.Insert(clipPath.LastIndexOf('.'), " (mine)");
                Assert.That(AssetDatabase.LoadAssetAtPath<AnimationClip>(copyPath).frameRate, Is.EqualTo(24f), "Nothing is lost.");
                Assert.That(File.ReadAllText(copyPath), Does.Contain(" (mine)"), "Its name in the file is its own.");
                Assert.That(teammate.Files.Exists(file => file.path == copyPath), Is.False);
                // One that this user goes on with is an asset like any other.
                var goesOn = AssetDatabase.LoadAssetAtPath<AnimationClip>(copyPath);
                goesOn.frameRate = 25f;
                EditorUtility.SetDirty(goesOn);
                AssetDatabase.SaveAssets();
                yield return Until(() => teammate.Files.Exists(file => file.path == copyPath), "the copy that was changed since");
                Assert.That(TeammatesText(clipId), Is.EqualTo(shared), "What the teammate did is not replaced unseen.");
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var path in new[] { controllerPath, clipPath, copyPath }) AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ANewPrefabIsThereBeforeItsInstances()
        {
            GameObject hut = null;
            using (var live = new SavedSceneSession(() =>
            {
                hut = SaveTower();
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-prefab");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;

                // A new Prefab with a new Material, placed at once.
                var paint = NewAsset(new Material(Shader.Find("Standard")), "Fresh.mat");
                var tower = SaveTower();
                var towerPath = AssetDatabase.GetAssetPath(tower);
                var towerGuid = AssetDatabase.AssetPathToGUID(towerPath);
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                placed.name = "Mine";
                Undo.RegisterCreatedObjectUndo(placed, "Place");
                yield return Until(() => SharedRow(placed)?.PrefabAssetGuid == towerGuid && teammate.Rows.Count == 7, "the instance of the new Prefab");
                Assert.That(teammate.Prefabs, Is.EqualTo(new[] { "file " + towerGuid, "instance " + towerGuid }));
                Assert.That(teammate.Files, Has.Count.EqualTo(2));

                // A teammate does the same. This Editor never had the asset.
                var hutPath = AssetDatabase.GetAssetPath(hut);
                var hutGuid = AssetDatabase.AssetPathToGUID(hutPath);
                teammate.MakeAsset(TeamForgeAssetReference.Of(hut), hutPath, File.ReadAllText(hutPath));
                teammate.Place("Theirs", hut);
                AssetDatabase.DeleteAsset(hutPath);
                Assert.That(File.Exists(hutPath), Is.False);
                yield return Until(() => GameObject.Find("Theirs") != null, "the teammate's instance");
                Assert.That(AssetDatabase.AssetPathToGUID(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(GameObject.Find("Theirs"))), Is.EqualTo(hutGuid));
                yield return live.UntilSameAsServer(GameObject.Find("Ground").scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(13));

                // Changed in a way that is not shared: teammates could not build the same instance.
                var placedBefore = teammate.Prefabs.Count;
                using (var edit = new PrefabUtility.EditPrefabContentsScope(towerPath))
                {
                    var large = new byte[600000];
                    new System.Random(1).NextBytes(large);
                    var chimney = new GameObject("Chimney", typeof(TeamForgeComponentEditProbe));
                    chimney.GetComponent<TeamForgeComponentEditProbe>().title = Convert.ToBase64String(large);
                    chimney.transform.SetParent(edit.prefabContentsRoot.transform);
                }
                Assert.That(placed.transform.Find("Chimney"), Is.Not.Null);
                var changed = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(towerPath));
                changed.name = "Changed";
                Undo.RegisterCreatedObjectUndo(changed, "Place");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(SharedRow(changed), Is.Null);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, "Everything else is still shared.");
                Assert.That(teammate.Prefabs, Has.Count.EqualTo(placedBefore));
                Undo.DestroyObjectImmediate(changed);
                placed.transform.Find("Base").name = "Cellar";
                yield return Until(() => SharedRow(placed.transform.Find("Cellar").gameObject)?.Name == "Cellar", "an edit next to the new part");
                using (var edit = new PrefabUtility.EditPrefabContentsScope(towerPath)) UnityEngine.Object.DestroyImmediate(edit.prefabContentsRoot.transform.Find("Top").gameObject);
                Assert.That(placed.transform.Find("Top"), Is.Null);
                var after = new GameObject("After");
                Undo.RegisterCreatedObjectUndo(after, "Create");
                yield return Until(() => SharedRow(after) != null && teammate.Rows.Count == 14, "a new object after a part is gone");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, "Everything else is still shared.");

                // Someone else joins later, without either asset.
                yield return live.LeaveAndReopen();
                foreach (var path in new[] { towerPath, hutPath, AssetDatabase.GetAssetPath(paint) }) AssetDatabase.DeleteAsset(path);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-new-prefab-late");
                yield return Until(() => GameObject.Find("Mine") != null && GameObject.Find("Theirs") != null, "both instances");
                yield return live.UntilSameAsServer(GameObject.Find("Ground").scene);
                Assert.That(AssetDatabase.AssetPathToGUID(towerPath), Is.EqualTo(towerGuid));
                Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(GameObject.Find("Mine")), Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var path in new[] { towerPath, hutPath, $"{live.Folder}/Fresh.mat" }) AssetDatabase.DeleteAsset(path);
            }
        }

        // Two people see that they are about to change the same Prefab.
        [UnityTest]
        public IEnumerator RealServer_WhoHasAFileOpenIsSeenByOthers()
        {
            using (var live = new SavedSceneSession(() =>
            {
                var rock = new GameObject("Rock");
                PrefabUtility.SaveAsPrefabAsset(rock, $"{TemporaryFolder}/Open.prefab");
            }, delayMilliseconds: 60))
            {
                var (teammate, path) = (live.Teammate, $"{TemporaryFolder}/Open.prefab");
                var guid = AssetDatabase.AssetPathToGUID(path);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-open");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null, "the Session");
                Selection.activeObject = AssetDatabase.LoadMainAssetAtPath(path);
                yield return Until(() => teammate.OpenAsset == guid, "a selected file");
                Selection.activeObject = GameObject.Find("Rock");
                yield return Until(() => string.IsNullOrEmpty(teammate.OpenAsset), "no file");
                PrefabStageUtility.OpenPrefab(path);
                yield return Until(() => teammate.OpenAsset == guid, "a Prefab in Prefab Mode");
                StageUtility.GoToMainStage();
                teammate.Open(guid);
                yield return Until(() => TeamForgeProjectMarks.Find(TeamForgePresenceService.RemoteMembers()).TryGetValue(guid, out var mark) && mark.IsEdited, "the teammate's mark");
                teammate.Open(string.Empty);
                yield return Until(() => TeamForgeProjectMarks.Find(TeamForgePresenceService.RemoteMembers()).Count == 0, "no mark");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AnAssetPackIsSharedWhole()
        {
            const int materials = 60;
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-asset-pack");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                // Unity imports them together, as it does with a package.
                var folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(live.Folder, "Pack"));
                AssetDatabase.StartAssetEditing();
                try
                {
                    for (var index = 0; index < materials; index++)
                        AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")) { color = new Color(index / 100f, 0f, 0f) }, $"{folder}/Paint {index}.mat");
                }
                finally { AssetDatabase.StopAssetEditing(); }
                yield return Until(() => teammate.Files.Count == materials && !TeamForgeNewAssets.HasUnsent, "every Material of the pack");
                for (var index = 0; index < materials; index++)
                    Assert.That(teammate.Files.Exists(file => file.path == $"{folder}/Paint {index}.mat"), Is.True, $"Paint {index}");
                Assert.That(teammate.Refusals, Is.Empty);

                // Who joins later gets all of them, too.
                yield return live.LeaveAndReopen();
                AssetDatabase.DeleteAsset(folder);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-asset-pack-late");
                yield return Until(() => AssetDatabase.IsValidFolder(folder) && AssetDatabase.FindAssets("t:Material", new[] { folder }).Length == materials, "the pack");
                Assert.That(AssetDatabase.LoadAssetAtPath<Material>($"{folder}/Paint 59.mat").color.r, Is.EqualTo(0.59f).Within(0.001f));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void TooManyFilesAtOnceSaysWhatToDo()
        {
            Assert.That(TeamForgeNewAssets.TooMany(812, true), Does.StartWith("파일 812개").And.Contain("500개 이하"));
            Assert.That(TeamForgeNewAssets.TooMany(812, false), Does.StartWith("812 files").And.Contain("500 or fewer"));
        }

        // The Coordinator checks the same.
        [TestCase("Assets/A.mat", ExpectedResult = true)]
        [TestCase("Assets/Lamp.prefab", ExpectedResult = true)]
        [TestCase("Assets/\uC7AC\uC9C8/Red (1).mat", ExpectedResult = true)]
        [TestCase("Assets/_x/y.z.asset", ExpectedResult = true)]
        [TestCase("Assets/Cave.unity", ExpectedResult = true)]
        [TestCase("Assets/../A.mat", ExpectedResult = false)]
        [TestCase("Assets//A.mat", ExpectedResult = false)]
        [TestCase("Assets/.git/A.mat", ExpectedResult = false)]
        [TestCase("Assets/A.cs", ExpectedResult = false)]
        [TestCase("Assets/A.mat.meta", ExpectedResult = false)]
        [TestCase("Assets/Hidden~/A.mat", ExpectedResult = false)]
        [TestCase("Assets/C:/A.mat", ExpectedResult = false)]
        [TestCase("Assets/A\\..\\B.mat", ExpectedResult = false)]
        [TestCase("Assets/nul.mat", ExpectedResult = false)]
        [TestCase("Assets/dir /A.mat", ExpectedResult = false)]
        [TestCase("Packages/x/A.mat", ExpectedResult = false)]
        public bool ANewAssetGoesOnlyWhereOneCanBe(string path) => TeamForgeNewAssets.IsNewAssetPath(path);

        [Test]
        public void WhatTeammatesDoNotHaveIsStillKnownAfterScriptsCompiled()
        {
            string path = null, second = null;
            try
            {
                if (!AssetDatabase.IsValidFolder(TemporaryFolder)) AssetDatabase.CreateFolder("Assets", TemporaryFolder.Substring("Assets/".Length));
                TeamForgeNewAssets.Clear();
                TeamForgeNewAssets.Start();
                path = AssetDatabase.GetAssetPath(SaveTower());
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(path), Is.True);
                var kept = JsonUtility.FromJson<TeamForgeNewAssets.Kept>(JsonUtility.ToJson(TeamForgeNewAssets.Keep()));
                TeamForgeNewAssets.Clear();
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(path), Is.False);
                TeamForgeNewAssets.Restore(kept);
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(path), Is.True);
                // Made before the connection is back.
                second = AssetDatabase.GetAssetPath(SaveTower());
                TeamForgeNewAssets.Start();
                Assert.That(TeamForgeNewAssets.IsPrefabOnlyHere(second), Is.True);
            }
            finally
            {
                TeamForgeNewAssets.Clear();
                if (path != null) AssetDatabase.DeleteAsset(path);
                if (second != null) AssetDatabase.DeleteAsset(second);
            }
        }

        // An Inspector shows it a moment before anyone can edit it.
        private static IEnumerator Select(UnityEngine.Object target)
        {
            Selection.activeObject = target;
            for (var end = EditorApplication.timeSinceStartup + 0.2; EditorApplication.timeSinceStartup < end;) yield return null;
        }

        private static T NewAsset<T>(T asset, string name) where T : UnityEngine.Object
        {
            var path = AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/{name}");
            AssetDatabase.CreateAsset(asset, path);
            return asset;
        }

        private static IEnumerator UntilAssetsAgree(ProtocolTeammate teammate, string id, UnityEngine.Object asset)
        {
            string Difference()
            {
                if (TeamForgeAssetEditService.HasUnsent || !teammate.IsAnswered) return "something on its way";
                var here = TeamForgeAssetEdits.Read(asset);
                foreach (var pair in teammate.Assets[id])
                    if (!here.TryGetValue(pair.Key, out var value) || value.Text != pair.Value) return $"{pair.Key}: {pair.Value} there, {value.Text} here";
                return null;
            }
            // Longer than a message takes over the slow connection.
            for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
            var deadline = EditorApplication.timeSinceStartup + 20.0;
            while (Difference() != null && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Difference(), Is.Null);
        }
    }
}
