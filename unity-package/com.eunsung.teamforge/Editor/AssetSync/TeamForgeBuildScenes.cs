using System;
using System.Collections.Generic;
using UnityEditor;

namespace EunSung.TeamForge
{
    // The Scenes that go into a build, in their order (#1143): a game loads a
    // Scene by its name or number only when it is one of them. One value for
    // teammates, with a line "<GUID> <1 when it is ticked> <path>" for each. The
    // list a Build Profile has instead of this one is in the asset of the profile.
    internal static class TeamForgeBuildScenes
    {
        internal const string Reference = "7eaf0e9e1a9e4a3e8d10000000001143:6";
        internal const string Path = "m_Scenes";
        private const string AssetPath = "ProjectSettings/EditorBuildSettings.asset";

        internal static Dictionary<string, TeamForgePropertyValue> Read()
        {
            var lines = new List<TeamForgeSharedList.Line>();
            foreach (var scene in EditorBuildSettings.globalScenes)
                if (!scene.guid.Empty() && !lines.Exists(line => line.Key == scene.guid.ToString()))
                    lines.Add(new TeamForgeSharedList.Line { Key = scene.guid.ToString(), Rest = (scene.enabled ? "1 " : "0 ") + PathOf(scene.guid.ToString(), scene.path) });
            var values = new Dictionary<string, TeamForgePropertyValue>(StringComparer.Ordinal);
            if (TeamForgeSharedList.Join(lines) is { Length: <= TeamForgeComponentEdits.MaximumValueLength } text && Split(text) != null)
                values[Path] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
            return values;
        }

        internal static Dictionary<string, string> Write(IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                if (value.path != Path || value.kind != TeamForgeComponentEdits.Text || !(Split(value.value) is { } lines))
                {
                    refused[value.path] = "is not a list of Scenes";
                    continue;
                }
                var scenes = new List<EditorBuildSettingsScene>();
                // One whose file is not here yet keeps its place.
                foreach (var line in lines)
                    scenes.Add(new EditorBuildSettingsScene { guid = new GUID(line.Key), enabled = line.Rest[0] == '1', path = PathOf(line.Key, line.Rest.Substring(2)) });
                foreach (var scene in EditorBuildSettings.globalScenes)
                    if (scene.guid.Empty()) scenes.Add(scene);
                EditorBuildSettings.globalScenes = scenes.ToArray();
                TeamForgeTagManager.TellChanged("The Scenes in the Build Settings of this Project were changed, because a teammate changed them.", AssetPath);
            }
            return refused;
        }

        // Where it is in this Project, also after someone moved it.
        private static string PathOf(string guid, string otherwise) => AssetDatabase.GUIDToAssetPath(guid) is { Length: > 0 } path ? path : otherwise ?? string.Empty;

        internal static List<TeamForgeSharedList.Line> Split(string text) =>
            TeamForgeSharedList.Split(text) is { } lines && lines.TrueForAll(line => GUID.TryParse(line.Key, out var guid) && !guid.Empty() && guid.ToString() == line.Key && IsScene(line.Rest)) ? lines : null;

        private static bool IsScene(string rest) => rest.Length >= 2 && rest[0] is '0' or '1' && rest[1] == ' ' && rest.Length <= TeamForgeComponentEdits.MaximumPathLength &&
            !Array.Exists(rest.ToCharArray(), char.IsControl);
    }
}
