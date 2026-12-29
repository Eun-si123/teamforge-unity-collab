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
        // Beside a list of files, where each is: for those that are not here yet.
        internal const string Places = ".places";

        // The last list the Session gave, by its path.
        private static readonly Dictionary<string, string> FromSession = new Dictionary<string, string>(StringComparer.Ordinal);

        internal static void Clear() => FromSession.Clear();

        // For after scripts have compiled.
        internal static List<TeamForgeComponentValueDto> Keep()
        {
            var kept = new List<TeamForgeComponentValueDto>();
            foreach (var pair in FromSession) kept.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = TeamForgeComponentEdits.Text, value = pair.Value });
            return kept;
        }

        internal static void Restore(List<TeamForgeComponentValueDto> kept)
        {
            foreach (var value in kept) FromSession[value.path] = value.value;
        }

        // Null for a value that is not such a list. It gives null for a text that is not one.
        private static Func<string, List<Line>> SplitterOf(string reference, string path) =>
            reference == TeamForgeLayerNames.Reference && path == TeamForgeSortingLayers.Path ? TeamForgeSortingLayers.Split
            : reference == TeamForgeBuildScenes.Reference && path == TeamForgeBuildScenes.Path ? TeamForgeBuildScenes.Split : (Func<string, List<Line>>)null;

        internal static bool Is(string reference, string path) => SplitterOf(reference, path) != null;

        // It says something about a list, and is no value of its own.
        internal static bool IsBeside(string reference, string path) => path.LastIndexOf('.') is > 0 and var end &&
            path.Substring(end) is Before or Places && Is(reference, path.Substring(0, end));

        internal static string WhyNotShared(string path, bool isKorean) => path == TeamForgeSortingLayers.Path
            ? isKorean ? "내 프로젝트의 Sorting Layer는 공유되지 않습니다. 공백으로 끝나는 이름처럼 공유할 수 없는 이름이 있습니다. 내 목록은 그대로 뒀습니다."
            : "The Sorting Layers of your Project are not shared, because one has a name that cannot be, such as one that ends with a space. Your list was kept."
            : isKorean ? "Build Settings의 Scene 목록은 공유되지 않습니다. Scene이 너무 많습니다. 내 목록은 그대로 뒀습니다."
            : "The Scenes in your Build Settings are not shared, because there are too many of them. Your list was kept.";

        internal static void AddBeside(string reference, List<TeamForgeComponentValueDto> values, Dictionary<string, TeamForgePropertyValue> shared)
        {
            foreach (var value in values.ToArray())
            {
                if (!Is(reference, value.path)) continue;
                if (!FromSession.ContainsKey(value.path) && shared.TryGetValue(value.path, out var was))
                    values.Add(new TeamForgeComponentValueDto { path = value.path + Before, kind = was.Kind, value = was.Text });
                if (reference == TeamForgeBuildScenes.Reference && TeamForgeBuildScenes.PlacesNow() is { Length: <= TeamForgeComponentEdits.MaximumValueLength } places)
                    values.Add(new TeamForgeComponentValueDto { path = value.path + Places, kind = TeamForgeComponentEdits.Text, value = places });
            }
        }

        internal static void NoteShared(string reference, IEnumerable<TeamForgeComponentValueDto> values)
        {
            foreach (var value in values)
                if (Is(reference, value.path)) FromSession[value.path] = value.value;
        }

        // Of the list in an edit and the one here, which was `known` before the user changed it.
        internal static string Merge(TeamForgeAssetEditDto edit, TeamForgeComponentValueDto theirs, string mine, string known)
        {
            var split = SplitterOf(edit.asset, theirs.path);
            return Merge(FromSession.TryGetValue(theirs.path, out var before) ? before
                : HadToo(Array.Find(edit.values, value => value.path == theirs.path + Before)?.value, mine, known, split), mine, theirs.value, split);
        }

        // What the sender had, without what this Project never did: nobody here deleted that.
        internal static string HadToo(string before, string mine, string known, Func<string, List<Line>> split)
        {
            if (before == null || !(split(before) is { } was)) return null;
            var here = split(mine) ?? new List<Line>();
            var earlier = (known == null ? null : split(known)) ?? new List<Line>();
            was.RemoveAll(line => Find(here, line.Key) == null && Find(earlier, line.Key) == null);
            return Join(was);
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
