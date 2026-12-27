using System;
using System.Collections.Generic;
using System.Text;

namespace EunSung.TeamForge
{
    // A list in the settings of the Project, such as the Sorting Layers, whose
    // order matters and that two people can add to at once (#1143). It is one
    // value with a line "<key> <what it is>" for each element, and what each
    // person did to it counts, whoever was later.
    internal static class TeamForgeSharedList
    {
        internal sealed class Line
        {
            internal string Key;
            internal string Rest;
        }

        // Beside the first change of a list in a Session, what it was until
        // then: without that, nobody could tell what was taken out of it.
        private const string Before = ".before";

        // The last list the Session gave, by its path.
        private static readonly Dictionary<string, string> FromSession = new Dictionary<string, string>(StringComparer.Ordinal);

        internal static void Clear() => FromSession.Clear();

        // Null for a value that is not such a list. It gives null for a text that is not one.
        private static Func<string, List<Line>> SplitterOf(string reference, string path) =>
            reference == TeamForgeLayerNames.Reference && path == TeamForgeSortingLayers.Path ? TeamForgeSortingLayers.Split
            : reference == TeamForgeBuildScenes.Reference && path == TeamForgeBuildScenes.Path ? TeamForgeBuildScenes.Split : (Func<string, List<Line>>)null;

        internal static bool Is(string reference, string path) => SplitterOf(reference, path) != null;

        internal static bool IsBefore(string reference, string path) =>
            path.EndsWith(Before, StringComparison.Ordinal) && Is(reference, path.Substring(0, path.Length - Before.Length));

        internal static string WhyNotShared(string path) => path == TeamForgeSortingLayers.Path
            ? "The Sorting Layers of your Project are not shared, because one has a name that cannot be, such as one that ends with a space. Your list was kept."
            : "The Scenes in your Build Settings are not shared, because there are too many of them. Your list was kept.";

        internal static void AddBefore(string reference, List<TeamForgeComponentValueDto> values, Dictionary<string, TeamForgePropertyValue> shared)
        {
            foreach (var value in values.ToArray())
                if (Is(reference, value.path) && !FromSession.ContainsKey(value.path) && shared.TryGetValue(value.path, out var was))
                    values.Add(new TeamForgeComponentValueDto { path = value.path + Before, kind = was.Kind, value = was.Text });
        }

        internal static void NoteShared(string reference, IEnumerable<TeamForgeComponentValueDto> values)
        {
            foreach (var value in values)
                if (Is(reference, value.path)) FromSession[value.path] = value.value;
        }

        // Of the list in an edit and the one here.
        internal static string Merge(TeamForgeAssetEditDto edit, TeamForgeComponentValueDto theirs, string mine)
        {
            if (!FromSession.TryGetValue(theirs.path, out var before))
                before = Array.Find(edit.values, value => value.path == theirs.path + Before)?.value;
            return Merge(before, mine, theirs.value, SplitterOf(edit.asset, theirs.path));
        }

        // What two people made of the list that both had, `before`, or null when
        // that is not known. An element that either of them added is there, one that
        // either deleted is not, and the order is theirs unless only this one changed it.
        internal static string Merge(string before, string mine, string theirs, Func<string, List<Line>> split)
        {
            if (!(split(theirs) is { } there) || !(split(mine) is { } here)) return theirs;
            var was = (before == null ? null : split(before)) ?? new List<Line>();
            foreach (var line in here)
                if (Find(there, line.Key) is { } same)
                {
                    if (Find(was, line.Key) is { } old && old.Rest != line.Rest) same.Rest = line.Rest;
                    else line.Rest = same.Rest;
                }
            var isOnlyMine = IsInOrderOf(was, there) && !IsInOrderOf(was, here);
            return Join(isOnlyMine ? Combine(was, here, there) : Combine(was, there, here));
        }

        // The first list with what the second one added and deleted.
        private static List<Line> Combine(List<Line> was, List<Line> first, List<Line> second)
        {
            first.RemoveAll(line => Find(was, line.Key) != null && Find(second, line.Key) == null);
            // Each new one stays next to the one behind it.
            var next = 0;
            foreach (var line in second)
            {
                var place = first.FindIndex(other => other.Key == line.Key);
                if (place < 0 && Find(was, line.Key) != null) continue;
                if (place < 0) first.Insert(place = next, line);
                next = place + 1;
            }
            return first;
        }

        private static bool IsInOrderOf(List<Line> was, List<Line> lines)
        {
            var last = -1;
            foreach (var line in lines)
            {
                var place = was.FindIndex(other => other.Key == line.Key);
                if (place < 0) continue;
                if (place < last) return false;
                last = place;
            }
            return true;
        }

        private static Line Find(List<Line> lines, string key) => lines.Find(line => line.Key == key);

        internal static string Join(List<Line> lines)
        {
            var text = new StringBuilder();
            foreach (var line in lines) text.Append(text.Length == 0 ? string.Empty : "\n").Append(line.Key).Append(' ').Append(line.Rest);
            return text.ToString();
        }

        // Null when a line has no key, or one that another has.
        internal static List<Line> Split(string text)
        {
            var lines = new List<Line>();
            if (text.Length == 0) return lines;
            foreach (var line in text.Split('\n'))
            {
                var end = line.IndexOf(' ');
                if (end <= 0 || Find(lines, line.Substring(0, end)) != null) return null;
                lines.Add(new Line { Key = line.Substring(0, end), Rest = line.Substring(end + 1) });
            }
            return lines;
        }
    }
}
