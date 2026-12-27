using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The Environment settings of a Scene, such as its skybox, ambient light
    // and fog, and what its lights were baked to, shared like the values of an
    // asset (#1143). Unity keeps them in the Scene file under the same local file
    // ids in every Scene, and lets an Editor change those of the active Scene.
    internal static class TeamForgeSceneEnvironment
    {
        private const string EnvironmentId = ":2";
        private const string LightingId = ":3";
        internal static readonly string[] LocalFileIds = { EnvironmentId, LightingId };
        // What a person sets. Unity computes the rest from it in every Editor.
        private static readonly HashSet<string> Settings = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_Fog", "m_FogColor", "m_FogMode", "m_FogDensity", "m_LinearFogStart", "m_LinearFogEnd", "m_AmbientSkyColor", "m_AmbientEquatorColor",
            "m_AmbientGroundColor", "m_AmbientIntensity", "m_AmbientMode", "m_SubtractiveShadowColor", "m_SkyboxMaterial", "m_HaloStrength", "m_FlareStrength",
            "m_FlareFadeSpeed", "m_HaloTexture", "m_SpotCookie", "m_DefaultReflectionMode", "m_DefaultReflectionResolution", "m_ReflectionBounces",
            "m_ReflectionIntensity", "m_CustomReflection",
        };
        private const string BakedData = "m_LightingDataAsset";
        private const string BakeSettings = "m_LightingSettings";
        // What Unity's own Lighting window edits.
        private static readonly MethodInfo OfActiveScene =
            typeof(RenderSettings).GetMethod("GetRenderSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo LightingOfActiveScene =
            typeof(LightmapEditorSettings).GetMethod("GetLightmapSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        internal static bool Is(Object asset) => asset is RenderSettings || asset is LightmapSettings;

        internal static bool IsReference(string asset) => !TeamForgeProjectSettings.IsReference(asset) &&
            Array.Exists(LocalFileIds, id => asset.EndsWith(id, StringComparison.Ordinal));

        // Null where the active Scene has no file, or a Prefab is open instead.
        internal static Object Current(string localFileId, out string reference)
        {
            reference = null;
            var ofActiveScene = localFileId == LightingId ? LightingOfActiveScene : OfActiveScene;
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

        internal static void AfterWrite()
        {
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            DynamicGI.UpdateEnvironment();
        }
    }
}
