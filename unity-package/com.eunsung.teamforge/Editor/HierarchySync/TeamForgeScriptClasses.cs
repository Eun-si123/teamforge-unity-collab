using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Someone gives the class of a script another name during the Session, which has the values of its
    // Components and assets under the name as it was (#1143). The script stays the same file, so
    // every Editor that had it before knows which class it is now.
    internal static class TeamForgeScriptClasses
    {
        private const string KnownKey = "TeamForge.ScriptClasses.Known";
        private const string RenamedKey = "TeamForge.ScriptClasses.Renamed";

        // The type name a class has now, by each it had before. Kept until Unity is closed, as compiling forgets it.
        private static readonly Dictionary<string, string> Renamed = Read(RenamedKey);

        // At the start of each connection, and so after each compile.
        internal static void Look()
        {
            var now = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
                if (script != null && AssetDatabase.GetAssetPath(script) is { } path && path.StartsWith("Assets/", StringComparison.Ordinal) && script.GetClass() is { } type &&
                    (typeof(MonoBehaviour).IsAssignableFrom(type) || typeof(ScriptableObject).IsAssignableFrom(type)))
                    now[AssetDatabase.AssetPathToGUID(path)] = TeamForgeComponentProperties.TypeNameOf(type);
            Note(Read(KnownKey), now);
            Write(KnownKey, now);
            Write(RenamedKey, Renamed);
        }

        // By the GUID of each script.
        internal static void Note(Dictionary<string, string> before, Dictionary<string, string> now)
        {
            foreach (var pair in before)
            {
                if (!now.TryGetValue(pair.Key, out var called) || called == pair.Value || Type.GetType(pair.Value, throwOnError: false) != null) continue;
                foreach (var former in new List<string>(Renamed.Keys)) if (Renamed[former] == pair.Value) Renamed[former] = called;
                Renamed[pair.Value] = called;
                Renamed.Remove(called);
            }
        }

        internal static string NowCalled(string type) => Renamed.TryGetValue(type, out var called) ? called : type;

        internal static TeamForgeComponentEditDto[] NowCalled(TeamForgeComponentEditDto[] edits)
        {
            if (Renamed.Count == 0 || !Array.Exists(edits, edit => Renamed.ContainsKey(edit.type))) return edits;
            var all = new List<TeamForgeComponentEditDto>(Array.FindAll(edits, edit => !Renamed.ContainsKey(edit.type)));
            var isWhole = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edit in all) if (edit.whole) isWhole.Add(edit.type);
            foreach (var edit in edits)
            {
                if (!Renamed.TryGetValue(edit.type, out var called) || isWhole.Contains(called)) continue;
                // What has the new name was said later.
                var at = all.FindIndex(other => other.type == called && other.index == edit.index);
                var values = new List<TeamForgeComponentValueDto>(edit.values);
                if (at >= 0)
                {
                    values.RemoveAll(value => Array.Exists(all[at].values, later => later.path == value.path));
                    values.AddRange(all[at].values);
                }
                var both = new TeamForgeComponentEditDto { type = called, index = edit.index, count = at >= 0 ? all[at].count : edit.count, whole = edit.whole, values = values.ToArray() };
                if (at >= 0) all[at] = both;
                else all.Add(both);
            }
            return all.ToArray();
        }

        private static Dictionary<string, string> Read(string key)
        {
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            var lines = SessionState.GetString(key, string.Empty).Split('\n');
            for (var index = 0; index + 1 < lines.Length; index += 2) pairs[lines[index]] = lines[index + 1];
            return pairs;
        }

        private static void Write(string key, Dictionary<string, string> pairs)
        {
            var lines = new List<string>();
            foreach (var pair in pairs)
            {
                lines.Add(pair.Key);
                lines.Add(pair.Value);
            }
            SessionState.SetString(key, string.Join("\n", lines));
        }
    }
}
