using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The font assets of TextMesh Pro and UI Toolkit (#1143). A dynamic one draws a letter into its picture
    // once some text needs it, and writes down where that is, so each Editor has a picture and a table of its
    // own that fit each other. Only what a person sets in it is shared. One that was baked with all its
    // letters goes to teammates as a file, with picture and table.
    internal static class TeamForgeFontAssets
    {
        // By name: a Project can be without the package.
        private static readonly HashSet<string> Types = new HashSet<string>(StringComparer.Ordinal) { "TMPro.TMP_FontAsset", "UnityEngine.TextCore.Text.FontAsset" };

        internal static bool Is(Object asset) => false && asset != null && Types.Contains(asset.GetType().FullName);

        internal static bool IsDerived(string root) => root is "m_GlyphTable" or "m_CharacterTable" or "m_AtlasTextures" or "m_AtlasTextureIndex" or
            "m_UsedGlyphRects" or "m_FreeGlyphRects" or "m_FontFeatureTable";

        internal static bool IsBaked(Object asset) => Is(asset) &&
            asset.GetType().GetProperty("atlasPopulationMode")?.GetValue(asset) is { } mode && Convert.ToInt32(mode) == 0;

        // Settings that say how letters are drawn. With others the ones that are there are no use.
        private static readonly string[] Drawing = { "m_AtlasWidth", "m_AtlasHeight", "m_AtlasPadding", "m_AtlasRenderMode", "m_FaceInfo.m_PointSize", "m_SourceFontFile" };

        internal static string DrawingOf(Object asset)
        {
            using (var serialized = new SerializedObject(asset))
                return string.Join(" ", Array.ConvertAll(Drawing, path => serialized.FindProperty(path) is { } value ? value.contentHash.ToString() : string.Empty));
        }

        // As their own Inspector does after such a change. The letters come back as texts need them.
        internal static void DrawAgain(Object asset, string before)
        {
            if (IsBaked(asset) || DrawingOf(asset) == before) return;
            try { asset.GetType().GetMethod("ClearFontAssetData", new[] { typeof(bool) })?.Invoke(asset, new object[] { false }); }
            catch (TargetInvocationException problem)
            {
                TeamForgeDiagnostics.Warning($"The letters of '{asset.name}' could not be cleared: {problem.InnerException?.Message}");
            }
        }

        internal static bool IsBaked(string path) => AssetDatabase.GetMainAssetTypeAtPath(path) is { } type && Types.Contains(type.FullName) &&
            IsBaked(AssetDatabase.LoadMainAssetAtPath(path));
    }
}
