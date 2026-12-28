using System;
using System.Collections.Generic;
using System.Globalization;
using Values = System.Collections.Generic.Dictionary<string, EunSung.TeamForge.TeamForgePropertyValue>;

namespace EunSung.TeamForge
{
    // Two people who changed one list of an asset or a Component, in a Session where the last value of
    // each property counts (#1143): what one of them added to its end would
    // take the place of the other's. It happens while one of them is in Play
    // Mode, compiles a script or has no connection, or both change it at the
    // same moment. Whoever still has to send theirs puts what was added behind
    // the other list.
    internal sealed class TeamForgeListAdditions
    {
        private const string ArraySize = ".Array.size";
        private const string Element = ".Array.data[";

        // What this Project needs to have both, and what teammates have until that is sent.
        internal readonly List<TeamForgeComponentValueDto> Write = new List<TeamForgeComponentValueDto>();
        private readonly List<TeamForgeComponentValueDto> _shared = new List<TeamForgeComponentValueDto>();
        // With whether the teammate's elements are at the same place here.
        private readonly Dictionary<string, bool> _lists = new Dictionary<string, bool>(StringComparer.Ordinal);

        internal bool Any => _lists.Count != 0;

        internal bool Has(string path) => ListOf(path) != null;

        private string ListOf(string path)
        {
            foreach (var list in _lists.Keys)
                if (path == list + ArraySize || path.StartsWith(list + Element, StringComparison.Ordinal)) return list;
            return null;
        }

        // `shared` is what both had, `mine` has what was not sent yet.
        internal static TeamForgeListAdditions Of(IReadOnlyList<TeamForgeComponentValueDto> theirs, Values mine, Values shared)
        {
            var both = new TeamForgeListAdditions();
            if (shared == null) return both;
            var sizes = new List<TeamForgeComponentValueDto>();
            foreach (var value in theirs) if (value.path.EndsWith(ArraySize, StringComparison.Ordinal)) sizes.Add(value);
            // A list before the ones in its elements.
            sizes.Sort((one, other) => one.path.Length.CompareTo(other.path.Length));
            foreach (var size in sizes)
                if (!both.Has(size.path)) both.Add(size.path.Substring(0, size.path.Length - ArraySize.Length), size, theirs, mine, shared);
            return both;
        }

        private void Add(string list, TeamForgeComponentValueDto size, IReadOnlyList<TeamForgeComponentValueDto> theirs, Values mine, Values shared)
        {
            if (!shared.TryGetValue(size.path, out var was) || !mine.TryGetValue(size.path, out var here) ||
                !TryCount(was.Text, out var before) || !TryCount(here.Text, out var count) || !TryCount(size.value, out var theirCount) ||
                (count <= before && theirCount <= before)) return;
            // Only what differs comes from a teammate.
            var after = new Values(StringComparer.Ordinal);
            foreach (var pair in shared) if (IndexIn(list, pair.Key, out _) >= 0) after[pair.Key] = pair.Value;
            foreach (var value in theirs) ForgetPastEnd(after, value);
            foreach (var value in theirs) if (IndexIn(list, value.path, out _) >= 0) after[value.path] = new TeamForgePropertyValue(value.kind, value.value);
            if (!TryRead(list, shared, before, out var both) || !TryRead(list, mine, count, out var my) || !TryRead(list, after, theirCount, out var their)) return;

            // Where neither only added to the end, nothing says what belongs together.
            var (myStart, theirStart) = (StartsWith(my, both), StartsWith(their, both));
            var result = new List<Values>();
            if (myStart && count > before && !(theirStart && theirCount == before))
            {
                result.AddRange(their);
                result.AddRange(my.GetRange(before, count - before));
                _lists.Add(list, true);
            }
            else if (theirStart && theirCount > before && !myStart)
            {
                result.AddRange(my);
                result.AddRange(their.GetRange(before, theirCount - before));
                _lists.Add(list, false);
            }
            else return;

            for (var index = 0; index < result.Count; index++)
                foreach (var pair in result[index])
                {
                    var path = PathOf(list, index, pair.Key);
                    if (index >= count || !mine.TryGetValue(path, out var own) || !own.Equals(pair.Value)) Write.Add(ValueOf(path, pair.Value));
                }
            if (result.Count != count) Write.Add(ValueOf(size.path, new TeamForgePropertyValue(size.kind, result.Count.ToString(CultureInfo.InvariantCulture))));
            foreach (var pair in after) _shared.Add(ValueOf(pair.Key, pair.Value));
            _shared.Add(size);
        }

        // Then what is left to send is what this user did. What could not be written here
        // is as it is in `now`, and no edit of this user.
        internal void SetShared(Values shared, Values now)
        {
            foreach (var list in _lists.Keys) ForgetFrom(shared, list, 0);
            foreach (var value in _shared)
                shared[value.path] = !value.path.EndsWith(ArraySize, StringComparison.Ordinal) && _lists[ListOf(value.path)] && now.TryGetValue(value.path, out var here)
                    ? here : new TeamForgePropertyValue(value.kind, value.value);
        }

        // How long each list that `values` change was in `shared`, except where it is as in `outdated`.
        internal static TeamForgeComponentValueDto[] SizesOf(IEnumerable<TeamForgeComponentValueDto> values, Values shared, Values outdated)
        {
            var sizes = new Dictionary<string, TeamForgeComponentValueDto>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                if (value.path.EndsWith(ArraySize, StringComparison.Ordinal)) Note(value.path);
                for (var at = value.path.IndexOf(Element, StringComparison.Ordinal); at > 0; at = value.path.IndexOf(Element, at + 1, StringComparison.Ordinal))
                    Note(value.path.Substring(0, at) + ArraySize);
            }
            void Note(string path)
            {
                if (!sizes.ContainsKey(path) && shared.TryGetValue(path, out var size) && !(outdated != null && outdated.TryGetValue(path, out var last) && last.Equals(size)))
                    sizes.Add(path, ValueOf(path, size));
            }
            var all = new TeamForgeComponentValueDto[sizes.Count];
            sizes.Values.CopyTo(all, 0);
            return all;
        }

        internal static bool IsLonger(TeamForgeComponentValueDto size, TeamForgeComponentValueDto than) =>
            size.path.EndsWith(ArraySize, StringComparison.Ordinal) && TryCount(size.value, out var count) && TryCount(than.value, out var other) && count > other;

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

        private static TeamForgeComponentValueDto ValueOf(string path, TeamForgePropertyValue value) =>
            new TeamForgeComponentValueDto { path = path, kind = value.Kind, value = value.Text };

        // By place, what is in each element. False when that is not known, or something in it cannot go to another place.
        private static bool TryRead(string list, Values values, int count, out List<Values> elements)
        {
            elements = new List<Values>();
            var found = new Dictionary<int, Values>();
            foreach (var pair in values)
            {
                var index = IndexIn(list, pair.Key, out var rest);
                if (index < 0) continue;
                if (pair.Value.IsLocal || TeamForgeManagedReferences.IsType(pair.Key)) return false;
                if (!found.TryGetValue(index, out var element)) found[index] = element = new Values(StringComparer.Ordinal);
                element[rest] = pair.Value;
            }
            if (found.Count != count) return false;
            for (var index = 0; index < count; index++)
            {
                if (!found.TryGetValue(index, out var element)) return false;
                elements.Add(element);
            }
            return true;
        }

        private static bool StartsWith(List<Values> list, List<Values> start)
        {
            if (list.Count < start.Count) return false;
            for (var index = 0; index < start.Count; index++) if (!AreSame(list[index], start[index])) return false;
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
