using System;
using System.Collections.Generic;
using UnityEditor;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // Settings of the Project that decide how what everyone edits works (#1143):
    // which Layers collide, gravity, the areas and agents of the NavMesh, the
    // Scenes of a build, time steps, input axes and quality levels.
    // They are shared like the values of an asset. As with the names of the
    // Layers, no Project has an asset with these references. ":2" is the
    // Environment of a Scene.
    internal static class TeamForgeProjectSettings
    {
        private const string Quality = "7eaf0e9e1a9e4a3e8d10000000001143:9";
        // Which level is looked at is each person's own.
        private const string CurrentQuality = "m_CurrentQuality";

        private const double SecondsBetweenLooks = 10.0;

        private sealed class Settings
        {
            internal string Name;
            // With hundreds of values, it is read when Unity counts a change, and
            // else only now and then: saving, or a tool, can hide one from that.
            internal bool IsLarge;
            internal Object Asset;
            internal int Changes;
            internal double NextLook;
        }

        private static readonly Dictionary<string, Settings> All = new Dictionary<string, Settings>(StringComparer.Ordinal)
        {
            { "7eaf0e9e1a9e4a3e8d10000000001143:3", new Settings { Name = "PhysicsManager" } },
            { "7eaf0e9e1a9e4a3e8d10000000001143:4", new Settings { Name = "Physics2DSettings" } },
            { "7eaf0e9e1a9e4a3e8d10000000001143:5", new Settings { Name = "NavMeshProjectSettings" } },
            { TeamForgeBuildScenes.Reference, new Settings { Name = "EditorBuildSettings" } },
            { "7eaf0e9e1a9e4a3e8d10000000001143:7", new Settings { Name = "TimeManager" } },
            { "7eaf0e9e1a9e4a3e8d10000000001143:8", new Settings { Name = "InputManager", IsLarge = true } },
            { Quality, new Settings { Name = "QualitySettings", IsLarge = true } },
        };

        internal static IEnumerable<string> References => All.Keys;

        internal static bool IsReference(string reference) => All.ContainsKey(reference);

        // Null in a Project without that module.
        internal static Object Of(string reference)
        {
            var settings = All[reference];
            if (settings.Asset == null) settings.Asset = Unsupported.GetSerializedAssetInterfaceSingleton(settings.Name);
            return settings.Asset;
        }

        internal static bool Is(Object asset) => ReferenceOf(asset) != null;

        private static string ReferenceOf(Object asset)
        {
            if (asset != null)
                foreach (var pair in All)
                    if (pair.Value.Asset == asset) return pair.Key;
            return null;
        }

        // Whether to compare its values with what everyone has.
        internal static bool IsWorthALook(string reference, Object asset)
        {
            var settings = All[reference];
            if (!settings.IsLarge) return true;
            var changes = EditorUtility.GetDirtyCount(asset);
            var now = EditorApplication.timeSinceStartup;
            if (changes == settings.Changes && now < settings.NextLook) return false;
            settings.Changes = changes;
            settings.NextLook = now + SecondsBetweenLooks;
            return true;
        }

        internal static Dictionary<string, TeamForgePropertyValue> Read(Object asset)
        {
            var reference = ReferenceOf(asset);
            if (reference == TeamForgeBuildScenes.Reference) return TeamForgeBuildScenes.Read();
            var values = TeamForgeComponentProperties.ReadAsset(asset);
            if (reference == Quality) values?.Remove(CurrentQuality);
            return values;
        }

        internal static Dictionary<string, string> Write(Object asset, IReadOnlyList<TeamForgeComponentValueDto> values) =>
            ReferenceOf(asset) == TeamForgeBuildScenes.Reference ? TeamForgeBuildScenes.Write(values) : TeamForgeComponentProperties.Write(asset, values, null);
    }
}
