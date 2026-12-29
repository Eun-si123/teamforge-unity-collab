using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;

namespace EunSung.TeamForge
{
    // Tells a Material or ScriptableObject that another program wrote from one
    // that Unity saved (#1143). What the user edits in Unity is noticed as it is
    // edited, and this is for the rest: version control, a script or an AI agent
    // that writes the file itself.
    internal static class TeamForgeDiskEdits
    {
        private const double SaveMinutes = 1.0;

        // By GUID: when Unity or TeamForge was about to write it.
        private static readonly Dictionary<string, DateTime> Written = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // By GUID: the time of the file that is known.
        private static readonly Dictionary<string, DateTime> Seen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // Scripts were compiled, and what was written before that was looked at then.
        private static readonly DateTime LoadedUtc = DateTime.UtcNow;

        internal static void Clear()
        {
            Written.Clear();
            Seen.Clear();
        }

        internal static void NoteWritten(string guid) => Written[guid] = DateTime.UtcNow;

        // For each import of it. Unity also imports a file again that nobody wrote.
        internal static bool IsOutside(string guid, string path, DateTime startedUtc)
        {
            var time = File.GetLastWriteTimeUtc(path);
            if (time <= startedUtc || time <= LoadedUtc || (Seen.TryGetValue(guid, out var seen) && seen == time)) return false;
            Seen[guid] = time;
            return !(Written.Remove(guid, out var written) && time < written.AddMinutes(SaveMinutes));
        }

        private sealed class Saves : AssetModificationProcessor
        {
            private static string[] OnWillSaveAssets(string[] paths)
            {
                if (TeamForgeNewAssets.IsFollowing) foreach (var path in paths) NoteWritten(AssetDatabase.AssetPathToGUID(path));
                return paths;
            }
        }
    }
}
