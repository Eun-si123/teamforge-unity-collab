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

        internal static void Clear()
        {
            Written.Clear();
            Seen.Clear();
        }

        // For after scripts have compiled. What was written together with one is imported only then.
        [Serializable]
        internal sealed class Kept
        {
            public List<string> written = new List<string>();
            public List<long> writtenTicks = new List<long>();
            public List<string> seen = new List<string>();
            public List<long> seenTicks = new List<long>();
        }

        internal static Kept Keep()
        {
            var kept = new Kept();
            foreach (var pair in Written) { kept.written.Add(pair.Key); kept.writtenTicks.Add(pair.Value.Ticks); }
            foreach (var pair in Seen) { kept.seen.Add(pair.Key); kept.seenTicks.Add(pair.Value.Ticks); }
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            if (kept == null) return;
            for (var index = 0; index < kept.written.Count; index++) Written[kept.written[index]] = new DateTime(kept.writtenTicks[index], DateTimeKind.Utc);
            for (var index = 0; index < kept.seen.Count; index++) Seen[kept.seen[index]] = new DateTime(kept.seenTicks[index], DateTimeKind.Utc);
        }

        // Unity can write the new name into it, and nothing else.
        internal static void NoteMoved(string guid) => Written[guid] = DateTime.UtcNow;

        internal static void NoteWritten(string guid)
        {
            // A new Scene has none yet.
            if (guid.Length != 32) return;
            Written[guid] = DateTime.UtcNow;
            TeamForgeAssetEditService.NoteSaved(guid);
        }

        // For each import of it. Unity also imports a file again that nobody wrote.
        internal static bool IsOutside(string guid, string path, DateTime startedUtc)
        {
            var time = File.GetLastWriteTimeUtc(path);
            var isOwn = Written.Remove(guid, out var written) && time < written.AddMinutes(SaveMinutes);
            if (time <= startedUtc || (Seen.TryGetValue(guid, out var seen) && seen == time)) return false;
            Seen[guid] = time;
            return !isOwn;
        }

        private sealed class Saves : AssetModificationProcessor
        {
            private static string[] OnWillSaveAssets(string[] paths)
            {
                if (TeamForgeNewAssets.IsFollowing)
                    foreach (var path in paths)
                    {
                        var guid = AssetDatabase.AssetPathToGUID(path);
                        NoteWritten(guid);
                        if (path.StartsWith("Assets/", StringComparison.Ordinal)) TeamForgeNewAssets.ReadBeforeSave(guid, path);
                    }
                return paths;
            }
        }
    }
}
