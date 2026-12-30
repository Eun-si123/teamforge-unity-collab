using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Someone gives the class of a script another name during the Session, which has the values of its
    // Components and assets under the name as it was (#1143). The script stays the same file, so
    // every Editor that had it before knows which class it is now.
    internal static class TeamForgeScriptClasses
    {
        // A Session can go on tomorrow, and a class can get its new name while Unity is closed.
        private static string MemoryPath => Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "ScriptClasses-v1.json");

        [Serializable]
        private sealed class Memory
        {
            // In pairs: the GUID of a script and its class, and an earlier class and what it is now.
            public string[] known = Array.Empty<string>();
            public string[] renamed = Array.Empty<string>();
        }

        private static Memory _memory = Recall(MemoryPath);

        // The type name a class has now, by each it had before.
        private static readonly Dictionary<string, string> Renamed = Pairs(_memory.renamed);

        // At the start of each connection, and so after each compile.
        internal static void Look()
        {
            var now = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
                if (script != null && AssetDatabase.GetAssetPath(script) is { } path && path.StartsWith("Assets/", StringComparison.Ordinal) && script.GetClass() is { } type &&
                    (typeof(MonoBehaviour).IsAssignableFrom(type) || typeof(ScriptableObject).IsAssignableFrom(type)))
                    now[AssetDatabase.AssetPathToGUID(path)] = TeamForgeComponentProperties.TypeNameOf(type);
            var before = Pairs(_memory.known);
            Note(before, now);
            // One that has no class at the moment, as while its file and its class have different names, can have one again.
            foreach (var pair in before)
                if (!now.ContainsKey(pair.Key) && File.Exists(AssetDatabase.GUIDToAssetPath(pair.Key))) now[pair.Key] = pair.Value;
            Remember(MemoryPath, now, Renamed);
        }

        // By the GUID of each script.
        internal static void Note(Dictionary<string, string> before, Dictionary<string, string> now)
        {
            foreach (var pair in before)
            {
                if (!now.TryGetValue(pair.Key, out var called) || called == pair.Value || Type.GetType(pair.Value, throwOnError: false) != null) continue;
                foreach (var former in new List<string>(Renamed.Keys)) if (Renamed[former] == pair.Value) Renamed[former] = called;
                Renamed[pair.Value] = called;
            }
            // A class of its own again, as when a new script is given the name that another had.
            foreach (var called in now.Values) Renamed.Remove(called);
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

        private static Memory Recall(string path)
        {
            try
            {
                if (File.Exists(path) && JsonUtility.FromJson<Memory>(File.ReadAllText(path)) is { known: { }, renamed: { } } memory) return memory;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException) { }
            // Then it is as in a Project that is new here.
            return new Memory();
        }

        private static void Remember(string path, Dictionary<string, string> known, Dictionary<string, string> renamed)
        {
            var before = JsonUtility.ToJson(_memory);
            _memory = new Memory { known = Lines(known), renamed = Lines(renamed) };
            var text = JsonUtility.ToJson(_memory);
            if (text == before) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, text);
            }
            // It is still known until Unity compiles or is closed.
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        private static Dictionary<string, string> Pairs(string[] lines)
        {
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; index + 1 < lines.Length; index += 2) pairs[lines[index]] = lines[index + 1];
            return pairs;
        }

        private static string[] Lines(Dictionary<string, string> pairs)
        {
            var lines = new List<string>();
            var keys = new List<string>(pairs.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                lines.Add(key);
                lines.Add(pairs[key]);
            }
            return lines.ToArray();
        }
    }
}
