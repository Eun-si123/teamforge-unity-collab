using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Scenes that go into a build, in their order (#1143): a game loads a
    // Scene by its name or number only when it is one of them. One value for
    // teammates, with a line "<GUID> <1 when it is ticked>" for each. Where a
    // Scene is goes beside it, because that can differ between Projects. The
    // list a Build Profile has instead of this one is in the asset of the profile.
    internal static class TeamForgeBuildScenes
    {
        internal const string Reference = "7eaf0e9e1a9e4a3e8d10000000001143:6";
        internal const string Path = "m_Scenes";
        private const string AssetPath = "ProjectSettings/EditorBuildSettings.asset";
        private const int MaximumPlaceLength = 400;

        internal static Dictionary<string, TeamForgePropertyValue> Read()
        {
            var values = new Dictionary<string, TeamForgePropertyValue>(StringComparer.Ordinal);
            if (LinesNow(scene => scene.enabled ? "1" : "0") is { Length: <= TeamForgeComponentEdits.MaximumValueLength } text)
                values[Path] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
            return values;
        }

        internal static string PlacesNow() => LinesNow(scene => AssetDatabase.GUIDToAssetPath(scene.guid) is { Length: > 0 } path ? path : scene.path);

        private static string LinesNow(Func<EditorBuildSettingsScene, string> say)
        {
            var lines = new List<TeamForgeSharedList.Line>();
            foreach (var scene in EditorBuildSettings.globalScenes)
                if (!scene.guid.Empty() && !lines.Exists(line => line.Key == scene.guid.ToString()))
                    lines.Add(new TeamForgeSharedList.Line { Key = scene.guid.ToString(), Rest = say(scene) });
            return TeamForgeSharedList.Join(lines);
        }

        internal static Dictionary<string, string> Write(IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            var places = new List<TeamForgeSharedList.Line>();
            foreach (var value in values)
                if (value.path == Path + TeamForgeSharedList.Places) places = TeamForgeSharedList.Split(value.value) ?? places;
            foreach (var value in values)
            {
                if (value.path == Path + TeamForgeSharedList.Places) continue;
                if (value.path != Path || value.kind != TeamForgeComponentEdits.Text || !(Split(value.value) is { } lines))
                {
                    refused[value.path] = "is not a list of Scenes";
                    continue;
                }
                var now = EditorBuildSettings.globalScenes;
                var scenes = new List<EditorBuildSettingsScene>();
                foreach (var line in lines)
                {
                    var guid = new GUID(line.Key);
                    // One whose file is not here yet keeps its place in the list.
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    if (path.Length == 0) path = Array.Find(now, scene => scene.guid == guid)?.path ?? string.Empty;
                    if (path.Length == 0 && places.Find(place => place.Key == line.Key) is { } known && IsPlace(known.Rest)) path = known.Rest;
                    // Unity takes one without a path out of the list, and that would go to everyone.
                    if (path.Length == 0) path = $"Assets/{line.Key}.unity";
                    scenes.Add(new EditorBuildSettingsScene { guid = guid, enabled = line.Rest == "1", path = path });
                }
                scenes.AddRange(Array.FindAll(now, scene => scene.guid.Empty()));
                EditorBuildSettings.globalScenes = scenes.ToArray();
                TeamForgeTagManager.TellChanged("The Scenes in the Build Settings of this Project were changed, because a teammate changed them.", AssetPath);
            }
            return refused;
        }

        internal static List<TeamForgeSharedList.Line> Split(string text) => TeamForgeSharedList.Split(text) is { } lines &&
            lines.TrueForAll(line => TeamForgeMediaFiles.IsGuid(line.Key) && line.Rest is "0" or "1") ? lines : null;

        private static bool IsPlace(string path) => path.Length <= MaximumPlaceLength && !Array.Exists(path.ToCharArray(), char.IsControl) &&
            path.StartsWith("Assets/", StringComparison.Ordinal) && TeamForgeNewAssets.IsScene(path) && !path.Contains("..");
    }
}
