using System;
using System.Collections.Generic;
using System.Globalization;
using Values = System.Collections.Generic.Dictionary<string, EunSung.TeamForge.TeamForgePropertyValue>;

namespace EunSung.TeamForge
{
    // Two people who each added to the end of one list, in a Session where the
    // last value of each property counts (#1143): one item would take the place
    // of the other. It happens while one of them is in Play Mode, compiles a
    // script or has no connection. Whoever still has to send theirs puts it
    // behind the teammate's.
    internal sealed class TeamForgeListAdditions
    {
        private const string ArraySize = ".Array.size";
        private const string Element = ".Array.data[";

        // What this Project needs to have both, and what teammates have until that is sent.
        internal readonly List<TeamForgeComponentValueDto> Write = new List<TeamForgeComponentValueDto>();
        private readonly List<TeamForgeComponentValueDto> _shared = new List<TeamForgeComponentValueDto>();
        // With how many elements both had.
        private readonly Dictionary<string, int> _lists = new Dictionary<string, int>(StringComparer.Ordinal);

        internal bool Any => _lists.Count != 0;

        internal bool Has(string path)
        {
            foreach (var list in _lists.Keys)
                if (path == list + ArraySize || path.StartsWith(list + Element, StringComparison.Ordinal)) return true;
            return false;
        }

        // `shared` is what both had, `mine` has what was not sent yet.
        internal static TeamForgeListAdditions Of(IReadOnlyList<TeamForgeComponentValueDto> theirs, Values mine, Values shared)
        {
            var both = new TeamForgeListAdditions();
            if (shared != null) foreach (var value in theirs)
                if (value.path.EndsWith(ArraySize, StringComparison.Ordinal) && !both.Has(value.path))
                    both.Add(value.path.Substring(0, value.path.Length - ArraySize.Length), value, theirs, mine, shared);
            return both;
        }

        private void Add(string list, TeamForgeComponentValueDto size, IReadOnlyList<TeamForgeComponentValueDto> theirs, Values mine, Values shared)
        {
            if (!shared.TryGetValue(size.path, out var was) || !mine.TryGetValue(size.path, out var here) ||
                !TryCount(was.Text, out var before) || !TryCount(here.Text, out var count) || !TryCount(size.value, out var theirCount) ||
                count <= before || theirCount <= before) return;
            // By place, what is in each element.
            var (my, their) = (new SortedDictionary<int, Values>(), new SortedDictionary<int, Values>());
            foreach (var pair in mine) if (!TryPut(my, list, pair.Key, pair.Value)) return;
            foreach (var value in theirs) if (!TryPut(their, list, value.path, new TeamForgePropertyValue(value.kind, value.value))) return;
            // Somewhere else than at the end, nothing says what belongs together.
            foreach (var elements in new[] { my, their })
                foreach (var element in elements)
                    if (element.Key < before) foreach (var pair in element.Value)
                        if (!shared.TryGetValue(PathOf(list, element.Key, pair.Key), out var known) || !known.Equals(pair.Value)) return;
            for (var index = before; index < count; index++) if (!my.ContainsKey(index)) return;
            for (var index = before; index < theirCount; index++) if (!their.ContainsKey(index)) return;
            // What arrived before the connection was lost is no other item.
            var first = before;
            while (first < count && first < theirCount && AreSame(my[first], their[first])) first++;
            if (first == count || first == theirCount) return;

            _lists.Add(list, before);
            Put(Write, list, before, theirCount, their, 0);
            Put(_shared, list, before, theirCount, their, 0);
            Put(Write, list, first, count, my, theirCount - first);
            Write.Add(new TeamForgeComponentValueDto { path = size.path, kind = size.kind, value = (theirCount + count - first).ToString(CultureInfo.InvariantCulture) });
            _shared.Add(size);
        }

        // Then what is left to send is what this user added. What could not be written here
        // is as it is in `now`, and no edit of this user.
        internal void SetShared(Values shared, Values now)
        {
            foreach (var list in _lists) ForgetFrom(shared, list.Key, list.Value);
            foreach (var value in _shared)
                shared[value.path] = !value.path.EndsWith(ArraySize, StringComparison.Ordinal) && now.TryGetValue(value.path, out var here)
                    ? here : new TeamForgePropertyValue(value.kind, value.value);
        }

        // The Coordinator forgets what is past the end of a list that got shorter.
        internal static void ForgetPastEnd(Values values, TeamForgeComponentValueDto size)
        {
            if (size.path.EndsWith(ArraySize, StringComparison.Ordinal) && TryCount(size.value, out var count))
                ForgetFrom(values, size.path.Substring(0, size.path.Length - ArraySize.Length), count);
        }

        private static void ForgetFrom(Values values, string list, int first)
        {
            foreach (var path in new List<string>(values.Keys))
                if (IndexIn(list, path, out _) >= first) values.Remove(path);
        }

        private static void Put(List<TeamForgeComponentValueDto> into, string list, int from, int to, SortedDictionary<int, Values> elements, int further)
        {
            foreach (var element in elements)
                if (element.Key >= from && element.Key < to) foreach (var pair in element.Value)
                    into.Add(new TeamForgeComponentValueDto { path = PathOf(list, element.Key + further, pair.Key), kind = pair.Value.Kind, value = pair.Value.Text });
        }

        // False for what cannot go to another place in the list.
        private static bool TryPut(SortedDictionary<int, Values> elements, string list, string path, TeamForgePropertyValue value)
        {
            var index = IndexIn(list, path, out var rest);
            if (index < 0) return true;
            if (value.IsLocal || TeamForgeManagedReferences.IsType(path)) return false;
            if (!elements.TryGetValue(index, out var element)) elements[index] = element = new Values(StringComparer.Ordinal);
            element[rest] = value;
            return true;
        }

        private static bool AreSame(Values one, Values other)
        {
            if (one.Count != other.Count) return false;
            foreach (var pair in one) if (!other.TryGetValue(pair.Key, out var same) || !same.Equals(pair.Value)) return false;
            return true;
        }

        private static string PathOf(string list, int index, string rest) => list + Element + index.ToString(CultureInfo.InvariantCulture) + "]" + rest;

        // -1 for a path that is in none of its elements.
        private static int IndexIn(string list, string path, out string rest)
        {
            rest = null;
            if (path.Length <= list.Length + Element.Length || !path.StartsWith(list, StringComparison.Ordinal) ||
                string.CompareOrdinal(path, list.Length, Element, 0, Element.Length) != 0) return -1;
            var start = list.Length + Element.Length;
            var end = path.IndexOf(']', start);
            if (end < 0 || !TryCount(path.Substring(start, end - start), out var index)) return -1;
            rest = path.Substring(end + 1);
            return index;
        }

        private static bool TryCount(string text, out int count) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }
}
