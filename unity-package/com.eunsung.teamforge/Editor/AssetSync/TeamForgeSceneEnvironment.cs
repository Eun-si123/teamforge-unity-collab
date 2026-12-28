using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The Environment settings of a Scene, such as its skybox, ambient light
    // and fog, and what its lights and its occlusion culling were baked to, shared like the
    // values of an asset (#1143). Unity keeps them in the Scene file under the same local file
    // ids in every Scene, and lets an Editor change those of the active Scene.
    internal static class TeamForgeSceneEnvironment
    {
        private const string OcclusionId = ":1";
        private const string EnvironmentId = ":2";
        private const string LightingId = ":3";
        internal static readonly string[] LocalFileIds = { EnvironmentId, LightingId, OcclusionId };
        // What a person sets. Unity computes the rest from it in every Editor.
        private static readonly HashSet<string> Settings = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_Fog", "m_FogColor", "m_FogMode", "m_FogDensity", "m_LinearFogStart", "m_LinearFogEnd", "m_AmbientSkyColor", "m_AmbientEquatorColor",
            "m_AmbientGroundColor", "m_AmbientIntensity", "m_AmbientMode", "m_SubtractiveShadowColor", "m_SkyboxMaterial", "m_HaloStrength", "m_FlareStrength",
            "m_FlareFadeSpeed", "m_HaloTexture", "m_SpotCookie", "m_DefaultReflectionMode", "m_DefaultReflectionResolution", "m_ReflectionBounces",
            "m_ReflectionIntensity", "m_CustomReflection",
            // Of its occlusion culling, all.
            "m_OcclusionBakeSettings", "m_SceneGUID", "m_OcclusionCullingData",
        };
        private const string BakedData = "m_LightingDataAsset";
        private const string BakeSettings = "m_LightingSettings";
        // What Unity's own Lighting window edits.
        private static readonly MethodInfo OfActiveScene =
            typeof(RenderSettings).GetMethod("GetRenderSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo LightingOfActiveScene =
            typeof(LightmapEditorSettings).GetMethod("GetLightmapSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly MethodInfo OcclusionOfActiveScene = typeof(StaticOcclusionCulling)
            .GetProperty("occlusionCullingSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(true);

        // Unity has no class for the last one.
        internal static bool Is(Object asset) => asset is RenderSettings || asset is LightmapSettings ||
            asset != null && asset.GetType() == typeof(Object) && !EditorUtility.IsPersistent(asset);

        internal static bool IsReference(string asset) => !TeamForgeProjectSettings.IsReference(asset) && asset != TeamForgeLayerNames.Reference &&
            Array.Exists(LocalFileIds, id => asset.EndsWith(id, StringComparison.Ordinal));

        // Null where the active Scene has no file, or a Prefab is open instead.
        internal static Object Current(string localFileId, out string reference)
        {
            reference = null;
            var ofActiveScene = localFileId == LightingId ? LightingOfActiveScene : localFileId == OcclusionId ? OcclusionOfActiveScene : OfActiveScene;
            var scene = SceneManager.GetActiveScene();
            if (ofActiveScene == null || !scene.isLoaded || !scene.path.StartsWith("Assets/", StringComparison.Ordinal) ||
                PrefabStageUtility.GetCurrentPrefabStage() != null) return null;
            reference = AssetDatabase.AssetPathToGUID(scene.path) + localFileId;
            return TeamForgeAssetReference.IsValidOrEmpty(reference) ? ofActiveScene.Invoke(null, null) as Object : null;
        }

        internal static Dictionary<string, TeamForgePropertyValue> Read(Object settings)
        {
            var values = TeamForgeComponentProperties.ReadAsset(settings);
            if (values != null)
                foreach (var path in new List<string>(values.Keys))
                    if (settings is LightmapSettings ? path != BakedData && path != BakeSettings : !Settings.Contains(path.Split('.')[0])) values.Remove(path);
            return values;
        }

        // The light on the objects only changes when Unity is told. What a teammate baked
        // can still be on its way.
        internal static Dictionary<string, string> WriteLighting(IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                var reference = value.value.StartsWith("asset:", StringComparison.Ordinal) ? value.value.Substring(6) : value.value;
                if (value.path == BakedData && TeamForgeAssetReference.TryLoad(reference, out LightingDataAsset baked)) Lightmapping.lightingDataAsset = baked;
                else if (value.path == BakeSettings && TeamForgeAssetReference.TryLoad(reference, out UnityEngine.LightingSettings settings)) Lightmapping.lightingSettings = settings;
                else refused[value.path] = "uses an asset that is not in this Project";
            }
            return refused;
        }

        // A Scene has what it was baked to from the files as they were when it was opened.
        // Baking it again writes the same files, which are in one folder.
        internal static void ShowBakedAgain(IReadOnlyList<string> imported)
        {
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.isLoaded || Lightmapping.GetLightingDataAssetForScene(scene) is not { } baked || baked == null ||
                    !(AssetDatabase.GetAssetPath(baked) is { } path && path.LastIndexOf('/') is var end && end > 0)) continue;
                var folder = path.Substring(0, end + 1);
                if (!imported.Any(one => one.StartsWith(folder, StringComparison.Ordinal))) continue;
                Lightmapping.SetLightingDataAssetForScene(scene, null);
                Lightmapping.SetLightingDataAssetForScene(scene, baked);
            }
        }

        internal static void AfterWrite()
        {
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            DynamicGI.UpdateEnvironment();
        }
    }
}
