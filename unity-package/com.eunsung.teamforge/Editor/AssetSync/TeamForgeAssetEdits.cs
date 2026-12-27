using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The values of a Project asset that everyone already has, as text (#1143).
    // Mirrors server/src/asset-edits.mjs.
    internal static class TeamForgeAssetEdits
    {
        // A property that is there no more, such as an override a Material Variant dropped.
        internal const string Gone = "gone";
        internal const int MaximumAssetBytes = 524288;

        private static readonly HashSet<string> OtherTypes = new HashSet<string>(StringComparer.Ordinal)
            { "UnityEngine.PhysicsMaterial", "UnityEngine.PhysicsMaterial2D", "UnityEngine.TerrainLayer", "UnityEngine.LightingSettings" };

        // Made and edited in Unity itself. What an importer builds changes with its source file.
        internal static bool IsShareable(Object asset) =>
            asset is RenderSettings ||
            asset != null && (asset is Material || asset is ScriptableObject || OtherTypes.Contains(asset.GetType().FullName)) &&
            EditorUtility.IsPersistent(asset) && (asset.hideFlags & (HideFlags.NotEditable | HideFlags.DontSaveInEditor)) == 0 &&
            AssetDatabase.GetAssetPath(asset) is { } path && path.StartsWith("Assets/", StringComparison.Ordinal) && !AssetDatabase.IsForeignAsset(asset) &&
            // A Timeline, or a script in an Animator Controller, changes with its file.
            !TeamForgeNewAssets.IsWhole(path);

        // Null when it has more values than can be shared.
        internal static Dictionary<string, TeamForgePropertyValue> Read(Object asset) =>
            asset is Material material ? TeamForgeMaterialValues.Read(material)
            : TeamForgeLayerNames.Is(asset) ? TeamForgeLayerNames.Read()
            : TeamForgeProjectSettings.Is(asset) ? TeamForgeProjectSettings.Read(asset)
            : asset is RenderSettings ? TeamForgeSceneEnvironment.Read(asset) : TeamForgeComponentProperties.ReadAsset(asset);

        // What cannot be written here stays as it is and is returned by path with the reason.
        internal static Dictionary<string, string> Write(Object asset, IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = asset is Material material
                ? TeamForgeMaterialValues.Write(material, values)
                : TeamForgeLayerNames.Is(asset) ? TeamForgeLayerNames.Write(asset, values)
                : TeamForgeProjectSettings.Is(asset) ? TeamForgeProjectSettings.Write(asset, values) : TeamForgeComponentProperties.Write(asset, values, null);
            if (refused.Count == values.Count) return refused;
            if (asset is RenderSettings) TeamForgeSceneEnvironment.AfterWrite();
            else EditorUtility.SetDirty(asset);
            return refused;
        }

        // Checked again although the Coordinator did: these values are written into the user's own Project.
        internal static bool AreValid(TeamForgeAssetEditDto edit)
        {
            if (string.IsNullOrEmpty(edit?.asset) || !TeamForgeAssetReference.IsValidOrEmpty(edit.asset) ||
                edit.assetType == null || !TeamForgeComponentEdits.TypeName.IsMatch(edit.assetType) || edit.values == null || edit.values.Length == 0) return false;
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in edit.values)
                if (string.IsNullOrEmpty(value?.path) || value.path.Length > TeamForgeComponentEdits.MaximumPathLength || value.value == null ||
                    value.value.Length > TeamForgeComponentEdits.MaximumValueLength || !paths.Add(value.path) ||
                    !(value.kind == Gone ? value.value.Length == 0 : TeamForgeComponentEdits.IsKind(value.kind))) return false;
            return true;
        }
    }
}
