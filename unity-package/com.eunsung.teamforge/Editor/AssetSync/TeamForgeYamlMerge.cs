using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    // A Prefab, Animator Controller or other text asset that two people changed
    // before either had the other's version (#1143). With the version that both
    // began with, each object, field and list entry in the file says who changed
    // it, and the merged file has the work of both. What both changed keeps what
    // was shared first. Where that would leave the file with half of a change,
    // such as an object in two parents, there is no merged file at all.
    // Uses no Unity API.
    internal static class TeamForgeYamlMerge
    {
        internal sealed class Result
        {
            internal string Text;
            // Not all of mine is in it.
            internal bool HasOverlap;
        }

        private sealed class CannotMergeException : Exception { }

        private sealed class Part
        {
            // With the "--- !u!" line, which also says whether it is stripped.
            internal string Header;
            internal string Body;
            internal string Text => Header + Body;
        }

        private const string Reference = @"\{fileID: (-?[0-9]+)\}";
        private static readonly Regex HeaderLine = new Regex(@"^--- !u!([0-9]+) &(-?[0-9]+)( stripped)?\n\z", RegexOptions.CultureInvariant);
        private static readonly Regex Key = new Regex(@"\A( *)((?:[^\s:#'""\-]|-(?=[^\s]))[^:\n]*|'[^'\n]*'|""[^""\n]*""):(?: |\n|\z)", RegexOptions.CultureInvariant);
        private static readonly Regex LocalReference = new Regex(Reference, RegexOptions.CultureInvariant);
        private static readonly Regex ItemName = new Regex(@"^[ \-]*(?:m_Name|name|target|propertyPath|path|attribute|first|guid): [^\n]*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        // The objects of [SerializeReference] fields, which name each other in a way of their own.
        private const string Managed = "\n  references:\n    version: ";
        // One that was recorded in a Timeline. It has its curves twice, which have to fit each other.
        private const string AnimationClip = "--- !u!74 ";
        // Its cells say the places of their tiles in lists that both made longer.
        private const string Tilemap = "--- !u!1839735485 ";
        private static readonly Regex Script = new Regex(@"^  m_Script: [^\n]*", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly Regex Father = new Regex(@"^  m_Father: " + Reference, RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly Regex Children = new Regex(@"^  m_Children:\n((?:  - [^\n]*\n)*)", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly Regex Owner = new Regex(@"^  m_GameObject: " + Reference, RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly Regex Components = new Regex(@"^  m_Component:\n((?:  - [^\n]*\n)*)", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>Null when the three cannot be put together.</summary>
        internal static Result Merge(string before, string mine, string theirs)
        {
            if (mine == theirs || mine == before) return new Result { Text = theirs };
            if (theirs == before) return new Result { Text = mine };
            try
            {
                var (was, own, other) = (Split(before, out var head), Split(mine, out var ownHead), Split(theirs, out var otherHead));
                if (head != ownHead || head != otherHead) return null;
                var result = new Result();
                var merged = new Dictionary<string, Part>(StringComparer.Ordinal);
                foreach (var pair in other)
                {
                    var hadBefore = was.TryGetValue(pair.Key, out var old);
                    if (own.TryGetValue(pair.Key, out var part))
                    {
                        if (part.Header != pair.Value.Header) throw new CannotMergeException();
                        if (hadBefore && old.Body != part.Body && old.Body != pair.Value.Body && part.Body != pair.Value.Body &&
                            (part.Header.StartsWith(AnimationClip, StringComparison.Ordinal) || part.Header.StartsWith(Tilemap, StringComparison.Ordinal) || part.Body.Contains(Managed) || pair.Value.Body.Contains(Managed))) throw new CannotMergeException();
                        merged[pair.Key] = new Part { Header = pair.Value.Header, Body = MergeMap(hadBefore ? old.Body : null, part.Body, pair.Value.Body, 0, result) };
                    }
                    else if (!hadBefore) merged[pair.Key] = pair.Value;
                    // I deleted what the teammate changed.
                    else if (old.Text != pair.Value.Text) throw new CannotMergeException();
                }
                foreach (var pair in own)
                {
                    if (other.ContainsKey(pair.Key)) continue;
                    if (!was.TryGetValue(pair.Key, out var old)) merged[pair.Key] = pair.Value;
                    else if (old.Text != pair.Value.Text) throw new CannotMergeException();
                }
                if (!IsWhole(merged, own, other) || IsAddedTwice(was, own, other)) return null;
                // In the order of the teammate's file, and what I added at the end. Unity sorts it when it saves.
                var text = new StringBuilder(head);
                foreach (var id in other.Keys) if (merged.TryGetValue(id, out var part)) text.Append(part.Text);
                foreach (var id in own.Keys) if (!other.ContainsKey(id) && merged.TryGetValue(id, out var part)) text.Append(part.Text);
                result.Text = text.ToString();
                return result;
            }
            catch (CannotMergeException)
            {
                return null;
            }
        }

        private static Dictionary<string, Part> Split(string text, out string head)
        {
            var parts = new Dictionary<string, Part>(StringComparer.Ordinal);
            var at = text.StartsWith("--- ", StringComparison.Ordinal) ? 0 : text.IndexOf("\n--- ", StringComparison.Ordinal) + 1;
            if (at == 0 && !text.StartsWith("--- ", StringComparison.Ordinal)) throw new CannotMergeException();
            head = text.Substring(0, at);
            while (at < text.Length)
            {
                var next = text.IndexOf("\n--- ", at, StringComparison.Ordinal) + 1;
                if (next == 0) next = text.Length;
                var body = text.IndexOf('\n', at) + 1;
                if (body == 0 || body > next) throw new CannotMergeException();
                var header = text.Substring(at, body - at);
                if (!(HeaderLine.Match(header) is { Success: true } match) || parts.ContainsKey(match.Groups[2].Value)) throw new CannotMergeException();
                parts[match.Groups[2].Value] = new Part { Header = header, Body = text.Substring(body, next - body) };
                at = next;
            }
            return parts;
        }

        private static List<string> Lines(string text)
        {
            var lines = new List<string>();
            for (var at = 0; at < text.Length;)
            {
                var end = text.IndexOf('\n', at) + 1;
                if (end == 0) end = text.Length;
                lines.Add(text.Substring(at, end - at));
                at = end;
            }
            return lines;
        }

        private static int IndentOf(string line)
        {
            var indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            return indent;
        }

        private static bool IsItem(string line, int indent) => string.CompareOrdinal(line, indent, "- ", 0, 2) == 0 || string.CompareOrdinal(line, indent, "-\n", 0, 2) == 0;

        // The fields at `indent`, each with all lines that belong to it. Null when it is something else.
        private static List<(string Key, string Text)> Fields(string text, int indent)
        {
            var fields = new List<(string Key, string Text)>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var field = new StringBuilder();
            string key = null;
            foreach (var line in Lines(text))
            {
                var at = IndentOf(line);
                // An empty line is in the middle of a long text.
                if (at == indent && line != "\n" && line.Length > at && !IsItem(line, indent))
                {
                    if (!(Key.Match(line) is { Success: true } match)) return null;
                    if (key != null) fields.Add((key, field.ToString()));
                    field.Clear();
                    key = match.Groups[2].Value;
                    if (!keys.Add(key)) return null;
                }
                else if (key == null || (at < indent && line != "\n")) return null;
                field.Append(line);
            }
            if (key != null) fields.Add((key, field.ToString()));
            return fields;
        }

        private static string MergeMap(string before, string mine, string theirs, int indent, Result result)
        {
            if (mine == theirs || mine == before) return theirs;
            if (theirs == before) return mine;
            if (before == null || !(Fields(before, indent) is { } was && Fields(mine, indent) is { } own && Fields(theirs, indent) is { } other)) return Conflict(before, mine, theirs, result);
            string Of(List<(string Key, string Text)> fields, string key) => fields.Find(field => field.Key == key).Text;
            var merged = new StringBuilder();
            foreach (var (key, text) in other)
            {
                var (old, ownText) = (Of(was, key), Of(own, key));
                if (ownText != null) merged.Append(MergeField(old, ownText, text, indent, result));
                else if (old == null) merged.Append(text);
                else if (old != text) merged.Append(Conflict(old, string.Empty, text, result));
            }
            foreach (var (key, text) in own)
                if (Of(other, key) == null)
                {
                    var old = Of(was, key);
                    if (old == null) merged.Append(text);
                    else if (old != text) Conflict(old, text, string.Empty, result);
                }
            return merged.ToString();
        }

        private static string MergeField(string before, string mine, string theirs, int indent, Result result)
        {
            if (mine == theirs || mine == before) return theirs;
            if (theirs == before) return mine;
            if (before == null) return Conflict(before, mine, theirs, result);
            var (was, own, other) = (Items(before, indent), Items(mine, indent), Items(theirs, indent));
            if (was != null && own != null && other != null)
            {
                var first = other.Count != 0 ? theirs : own.Count != 0 ? mine : before;
                var key = first.Substring(0, first.IndexOf(':') + 1);
                return MergeItems(was, own, other, indent, result) is { } items ? items.Count == 0 ? key + " []\n" : key + "\n" + string.Concat(items) : Conflict(before, mine, theirs, result);
            }
            var (rest, ownRest, otherRest) = (Below(before, indent), Below(mine, indent), Below(theirs, indent));
            if (rest == null || ownRest == null || otherRest == null) return Conflict(before, mine, theirs, result);
            var deeper = IndentOf(rest);
            return deeper != IndentOf(ownRest) || deeper != IndentOf(otherRest) ? Conflict(before, mine, theirs, result)
                : theirs.Substring(0, theirs.Length - otherRest.Length) + MergeMap(rest, ownRest, otherRest, deeper, result);
        }

        // The fields that a field has below it, or null for one with a value of its own.
        private static string Below(string field, int indent)
        {
            var line = field.IndexOf('\n') + 1;
            return line < 2 || line == field.Length || field[line - 2] != ':' || IndentOf(field.Substring(line)) <= indent || field[line] != ' ' ? null : field.Substring(line);
        }

        // The entries of a list, or null for any other field. Unity does not indent them.
        private static List<string> Items(string field, int indent)
        {
            if (field.EndsWith(": []\n", StringComparison.Ordinal) && field.IndexOf('\n') == field.Length - 1) return new List<string>();
            var lines = Lines(field);
            if (lines.Count < 2 || !lines[0].EndsWith(":\n", StringComparison.Ordinal) || IndentOf(lines[1]) != indent || !IsItem(lines[1], indent)) return null;
            var items = new List<string>();
            for (var index = 1; index < lines.Count; index++)
            {
                if (IndentOf(lines[index]) == indent && IsItem(lines[index], indent)) items.Add(lines[index]);
                else items[items.Count - 1] += lines[index];
            }
            return items;
        }

        // What the entry is about, or null for one that only its place tells from others, such as a key of a curve.
        private static string NameOf(string item)
        {
            if (LocalReference.Match(item) is { Success: true } reference && reference.Groups[1].Value != "0" && item.IndexOf('\n') == item.Length - 1) return reference.Value;
            var name = new StringBuilder();
            foreach (Match match in ItemName.Matches(item)) name.Append(match.Value.TrimStart(' ', '-')).Append('\n');
            if (name.Length != 0) return name.ToString();
            for (var match = LocalReference.Match(item); match.Success; match = match.NextMatch()) if (match.Groups[1].Value != "0") return match.Value;
            return null;
        }

        // Null when it is not clear what belongs where.
        private static List<string> MergeItems(List<string> before, List<string> mine, List<string> theirs, int indent, Result result)
        {
            bool AreNamed(List<string> items)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                return items.TrueForAll(item => NameOf(item) is { } name && names.Add(name));
            }
            if (AreNamed(before) && AreNamed(mine) && AreNamed(theirs)) return MergeNamed(before, mine, theirs, indent, result);
            // Entries that only their place tells apart, of which neither has more or fewer.
            if (mine.Count != before.Count || theirs.Count != before.Count || AreMoved(before, mine) || AreMoved(before, theirs)) return null;
            var merged = new List<string>();
            for (var index = 0; index < before.Count; index++)
            {
                var (was, own, other) = (before[index], mine[index], theirs[index]);
                // One of them can have put another entry there.
                if (own != was && other != was && own != other) return null;
                merged.Add(own == was ? other : own);
            }
            return merged;
        }

        // One was taken out and another one added, or two changed places: then an entry
        // is more like another one from before than like the one that was in its place.
        private static bool AreMoved(List<string> before, List<string> now)
        {
            var were = before.ConvertAll(Lines);
            var steps = 0;
            for (var index = 0; index < now.Count; index++)
            {
                if (now[index] == before[index]) continue;
                // Too much to look at while the Editor waits.
                if ((steps += before.Count) > 2000000) return true;
                var lines = Lines(now[index]);
                int LikenessTo(List<string> other)
                {
                    var same = 0;
                    for (var line = Math.Min(lines.Count, other.Count) - 1; line >= 0; line--) if (lines[line] == other[line]) same++;
                    return same;
                }
                var likeness = LikenessTo(were[index]);
                for (var other = 0; other < were.Count; other++) if (other != index && LikenessTo(were[other]) > likeness) return true;
            }
            return false;
        }

        private static string MergeItem(string before, string mine, string theirs, int indent, Result result)
        {
            if (mine == theirs || mine == before) return theirs;
            if (theirs == before) return mine;
            // Its first field is on the line of the dash.
            string Open(string item) => item == null ? null : new string(' ', indent + 2) + item.Substring(Math.Min(indent + 2, item.Length));
            return !(before != null && Fields(Open(before), indent + 2) is { Count: > 0 }) ? Conflict(before, mine, theirs, result)
                : MergeMap(Open(before), Open(mine), Open(theirs), indent + 2, result) is var merged && merged.Length > indent + 2
                    ? new string(' ', indent) + "- " + merged.Substring(indent + 2) : throw new CannotMergeException();
        }

        private static List<string> MergeNamed(List<string> before, List<string> mine, List<string> theirs, int indent, Result result)
        {
            Dictionary<string, string> ByName(List<string> items)
            {
                var named = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in items) named[NameOf(item)] = item;
                return named;
            }
            var (was, own, other) = (ByName(before), ByName(mine), ByName(theirs));
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in other)
            {
                was.TryGetValue(pair.Key, out var old);
                if (own.TryGetValue(pair.Key, out var item)) merged[pair.Key] = MergeItem(old, item, pair.Value, indent, result);
                else if (old == null) merged[pair.Key] = pair.Value;
                // Taken out, or given another name, by one of them and changed by the other.
                else if (old != pair.Value) return null;
            }
            foreach (var pair in own)
            {
                if (other.ContainsKey(pair.Key)) continue;
                if (!was.TryGetValue(pair.Key, out var old)) merged[pair.Key] = pair.Value;
                else if (old != pair.Value) return null;
            }

            // The order of whoever changed it, and what the other added goes behind what it was put behind.
            List<string> Order(List<string> items, Dictionary<string, string> second, Dictionary<string, string> third) =>
                items.ConvertAll(NameOf).FindAll(name => second.ContainsKey(name) && third.ContainsKey(name));
            bool IsSame(List<string> one, List<string> two) => string.Join("\n", one) == string.Join("\n", two);
            var order = Order(before, own, other);
            var (isMineMoved, areTheirsMoved) = (!IsSame(order, Order(mine, was, other)), !IsSame(order, Order(theirs, was, own)));
            if (isMineMoved && areTheirsMoved && !IsSame(Order(mine, was, other), Order(theirs, was, own))) result.HasOverlap = true;
            var (first, next) = isMineMoved && !areTheirsMoved ? (mine, theirs) : (theirs, mine);
            var names = first.ConvertAll(NameOf).FindAll(merged.ContainsKey);
            var last = -1;
            foreach (var item in next)
            {
                var name = NameOf(item);
                if (!merged.ContainsKey(name)) continue;
                var at = names.IndexOf(name);
                if (at < 0) names.Insert(at = last + 1, name);
                last = at;
            }
            return names.ConvertAll(name => merged[name]);
        }

        // Theirs was shared first. A reference that only one of both can have would leave the other end of it without one.
        private static string Conflict(string before, string mine, string theirs, Result result)
        {
            bool HasReference(string text)
            {
                if (text == null) return false;
                for (var match = LocalReference.Match(text); match.Success; match = match.NextMatch()) if (match.Groups[1].Value != "0") return true;
                return false;
            }
            if (HasReference(before) || HasReference(mine) || HasReference(theirs)) throw new CannotMergeException();
            result.HasOverlap = true;
            return theirs;
        }

        // Both gave the same object the same kind of Component. Many can be there only once.
        private static bool IsAddedTwice(Dictionary<string, Part> before, Dictionary<string, Part> mine, Dictionary<string, Part> theirs)
        {
            HashSet<string> Added(Dictionary<string, Part> parts, Dictionary<string, Part> others)
            {
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in parts)
                    if (!before.ContainsKey(pair.Key) && !others.ContainsKey(pair.Key) && Owner.Match(pair.Value.Body) is { Success: true } owner)
                        added.Add(owner.Groups[1].Value + " " + HeaderLine.Match(pair.Value.Header).Groups[1].Value + " " + Script.Match(pair.Value.Body).Value);
                return added;
            }
            return Added(mine, theirs).Overlaps(Added(theirs, mine));
        }

        private static HashSet<string> IdsIn(string text)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (var match = LocalReference.Match(text); match.Success; match = match.NextMatch()) ids.Add(match.Groups[1].Value);
            ids.Remove("0");
            return ids;
        }

        // Nothing refers to what one of them deleted, and parents and children, and objects and their Components, name each other.
        private static bool IsWhole(Dictionary<string, Part> merged, Dictionary<string, Part> mine, Dictionary<string, Part> theirs)
        {
            foreach (var pair in merged)
                foreach (var id in IdsIn(pair.Value.Body))
                    if (!merged.ContainsKey(id) && (mine.ContainsKey(id) || theirs.ContainsKey(id))) return false;
            return AreLinked(merged, Father, Children) && AreLinked(merged, Owner, Components);
        }

        private static bool AreLinked(Dictionary<string, Part> parts, Regex up, Regex down)
        {
            var above = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in parts)
            {
                if (!(down.Match(pair.Value.Body) is { Success: true } list)) continue;
                for (var match = LocalReference.Match(list.Groups[1].Value); match.Success; match = match.NextMatch())
                {
                    var id = match.Groups[1].Value;
                    if (above.ContainsKey(id)) return false;
                    above[id] = pair.Key;
                    // A stripped one does not say what it is in.
                    if (parts.TryGetValue(id, out var part) && up.Match(part.Body) is { Success: true } said && said.Groups[1].Value != pair.Key) return false;
                }
            }
            foreach (var pair in parts)
            {
                if (up.Match(pair.Value.Body) is { Success: true } said && said.Groups[1].Value is var id && id != "0" &&
                    parts.TryGetValue(id, out var part) && !part.Header.EndsWith(" stripped\n", StringComparison.Ordinal) &&
                    !(above.TryGetValue(pair.Key, out var by) && by == id)) return false;
                // Not below itself.
                var steps = 0;
                for (var at = pair.Key; above.TryGetValue(at, out var next); at = next) if (++steps > parts.Count) return false;
            }
            return true;
        }
    }
}
