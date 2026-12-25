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
    // and fog, shared like the values of an asset (#1143). Unity keeps them in
    // the Scene file under the same local file id in every Scene, and lets an
    // Editor change those of the active Scene.
    internal static class TeamForgeSceneEnvironment
    {
        private const string LocalFileId = ":2";
        // What a person sets. Unity computes the rest from it in every Editor.
        private static readonly HashSet<string> Settings = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_Fog", "m_FogColor", "m_FogMode", "m_FogDensity", "m_LinearFogStart", "m_LinearFogEnd", "m_AmbientSkyColor", "m_AmbientEquatorColor",
            "m_AmbientGroundColor", "m_AmbientIntensity", "m_AmbientMode", "m_SubtractiveShadowColor", "m_SkyboxMaterial", "m_HaloStrength", "m_FlareStrength",
            "m_FlareFadeSpeed", "m_HaloTexture", "m_SpotCookie", "m_DefaultReflectionMode", "m_DefaultReflectionResolution", "m_ReflectionBounces",
            "m_ReflectionIntensity", "m_CustomReflection",
        };
        // What Unity's own Lighting window edits.
        private static readonly MethodInfo OfActiveScene =
            typeof(RenderSettings).GetMethod("GetRenderSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        internal static bool IsReference(string asset) => asset.EndsWith(LocalFileId, StringComparison.Ordinal);

        // Null where the active Scene has no file, or a Prefab is open instead.
        internal static Object Current(out string reference)
        {
            reference = null;
            var scene = SceneManager.GetActiveScene();
            if (OfActiveScene == null || !scene.isLoaded || !scene.path.StartsWith("Assets/", StringComparison.Ordinal) ||
                PrefabStageUtility.GetCurrentPrefabStage() != null) return null;
            reference = AssetDatabase.AssetPathToGUID(scene.path) + LocalFileId;
            return TeamForgeAssetReference.IsValidOrEmpty(reference) ? OfActiveScene.Invoke(null, null) as Object : null;
        }

        internal static Dictionary<string, TeamForgePropertyValue> Read(Object settings)
        {
            var values = TeamForgeComponentProperties.ReadAsset(settings);
            if (values != null)
                foreach (var path in new List<string>(values.Keys))
                    if (!Settings.Contains(path.Split('.')[0])) values.Remove(path);
            return values;
        }

        internal static void AfterWrite()
        {
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            DynamicGI.UpdateEnvironment();
        }
    }
}
