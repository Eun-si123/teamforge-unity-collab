using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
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
            TeamForgeSceneEnvironment.Is(asset) ||
            asset != null && (asset is Material || asset is ScriptableObject || OtherTypes.Contains(asset.GetType().FullName)) &&
            EditorUtility.IsPersistent(asset) && (asset.hideFlags & (HideFlags.NotEditable | HideFlags.DontSaveInEditor)) == 0 &&
            AssetDatabase.GetAssetPath(asset) is { } path && path.StartsWith("Assets/", StringComparison.Ordinal) && !AssetDatabase.IsForeignAsset(asset) &&
            // A Timeline, or a script in an Animator Controller, changes with its file.
            !TeamForgeNewAssets.IsWhole(path) && !TeamForgeFontAssets.IsBaked(asset);

        // Null when it has more values than can be shared.
        internal static Dictionary<string, TeamForgePropertyValue> Read(Object asset) =>
            asset is Material material ? TeamForgeMaterialValues.Read(material)
            : TeamForgeLayerNames.Is(asset) ? TeamForgeLayerNames.Read()
            : TeamForgeProjectSettings.Is(asset) ? TeamForgeProjectSettings.Read(asset)
            : TeamForgeSceneEnvironment.Is(asset) ? TeamForgeSceneEnvironment.Read(asset) : TeamForgeComponentProperties.ReadAsset(asset);

        // As its file still has it while a change is not saved. Null when that cannot be told.
        internal static Dictionary<string, TeamForgePropertyValue> ReadSaved(Object asset)
        {
            if (!AssetDatabase.IsMainAsset(asset) || !EditorUtility.IsDirty(asset)) return null;
            var saved = InternalEditorUtility.LoadSerializedFileAndForget(AssetDatabase.GetAssetPath(asset));
            try
            {
                var same = Array.FindAll(saved, one => one != null && one.GetType() == asset.GetType() && one.name == asset.name);
                return same.Length == 1 ? Read(same[0]) : null;
            }
            finally { foreach (var one in saved) if (one != null) Object.DestroyImmediate(one); }
        }

        // What cannot be written here stays as it is and is returned by path with the reason.
        internal static Dictionary<string, string> Write(Object asset, IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var drawing = TeamForgeFontAssets.Is(asset) ? TeamForgeFontAssets.DrawingOf(asset) : null;
            var refused = asset is Material material
                ? TeamForgeMaterialValues.Write(material, values)
                : TeamForgeLayerNames.Is(asset) ? TeamForgeLayerNames.Write(asset, values)
                : TeamForgeProjectSettings.Is(asset) ? TeamForgeProjectSettings.Write(asset, values)
                : asset is LightmapSettings ? TeamForgeSceneEnvironment.WriteLighting(values) : TeamForgeComponentProperties.Write(asset, values, null);
            if (refused.Count == values.Count) return refused;
            if (drawing != null) TeamForgeFontAssets.DrawAgain(asset, drawing);
            if (TeamForgeSceneEnvironment.Is(asset)) TeamForgeSceneEnvironment.AfterWrite();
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
