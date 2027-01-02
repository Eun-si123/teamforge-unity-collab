using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EunSung.TeamForge
{
    // A script, or another text file with lines, that two people changed before
    // either had the other's (#1143). With the version that both began with, each
    // line says who changed it, and the file gets the work of both. Where both
    // changed the same lines nobody can tell what is meant, so there is no result
    // then and the user keeps their own as a copy.
    internal static class TeamForgeTextMerge
    {
        internal const int MaximumBytes = 1048576;
        // Lines that are in one of two versions only. With more, it is another file.
        private const int MaximumDifferences = 2000;
        private static readonly HashSet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".txt", ".md", ".csv", ".json", ".xml", ".yaml", ".htm", ".html", ".uxml", ".uss", ".tss", ".shader", ".hlsl", ".cginc", ".compute",
        };
        // Any byte is one letter and comes out as it went in, whatever the encoding of the file is.
        private static readonly Encoding Bytes = Encoding.GetEncoding("iso-8859-1");
        private const string Mark = "\u00EF\u00BB\u00BF";

        internal static bool Takes(string path) => Extensions.Contains(Path.GetExtension(path));

        // Null when both changed the same place, or when it is no text that can be compared.
        internal static byte[] Merge(byte[] before, byte[] mine, byte[] theirs)
        {
            if (Math.Max(before.Length, Math.Max(mine.Length, theirs.Length)) > MaximumBytes || !AreOfOneEncoding(before, mine, theirs)) return null;
            var (was, own, other) = (LinesOf(before, out _), LinesOf(mine, out _), LinesOf(theirs, out var mark));
            if (!(Match(was, own) is { } inOwn) || !(Match(was, other) is { } inOther)) return null;
            var merged = new List<string>();
            var (atWas, atOwn, atOther) = (0, 0, 0);
            for (var line = 0; line <= was.Length; line++)
            {
                // What is between two lines that nobody changed.
                if (line < was.Length && (inOwn[line] < 0 || inOther[line] < 0)) continue;
                var (toOwn, toOther) = line < was.Length ? (inOwn[line], inOther[line]) : (own.Length, other.Length);
                if (!TryAdd(new ArraySegment<string>(was, atWas, line - atWas), new ArraySegment<string>(own, atOwn, toOwn - atOwn),
                    new ArraySegment<string>(other, atOther, toOther - atOther), merged)) return null;
                if (line < was.Length) merged.Add(was[line]);
                (atWas, atOwn, atOther) = (line + 1, toOwn + 1, toOther + 1);
            }
            return Bytes.GetBytes(mark + string.Join(HasReturns(theirs) ? "\r\n" : "\n", merged));
        }

        private static bool TryAdd(ArraySegment<string> was, ArraySegment<string> own, ArraySegment<string> other, List<string> merged)
        {
            if (IsSame(own, was) || IsSame(own, other)) merged.AddRange(other);
            else if (IsSame(other, was)) merged.AddRange(own);
            else if (was.Count == 0 && TryJoin(own, other) is { } both) merged.AddRange(both);
            else return false;
            return true;
        }

        // Both put something new at one place, such as a method at the end of a class or a `using` at
        // the top. Not when a line is in both: it may be the same method twice.
        private static List<string> TryJoin(IReadOnlyList<string> own, IReadOnlyList<string> other)
        {
            if (!IsClosed(own) || !IsClosed(other)) return null;
            var both = new List<string>(other);
            foreach (var line in own)
            {
                var text = line.Trim();
                var isKnown = false;
                foreach (var known in other) isKnown |= text.Length > 1 && known.Trim() == text;
                if (!isKnown) both.Add(line);
                else if (!text.StartsWith("using ", StringComparison.Ordinal)) return null;
            }
            return both;
        }

        private static bool IsClosed(IEnumerable<string> lines)
        {
            var (braces, brackets) = (0, 0);
            foreach (var line in lines)
                foreach (var letter in line)
                    if (letter == '{') braces++;
                    else if (letter == '}') braces--;
                    else if (letter == '(' || letter == '[') brackets++;
                    else if (letter == ')' || letter == ']') brackets--;
            return braces == 0 && brackets == 0;
        }

        private static bool IsSame(ArraySegment<string> one, ArraySegment<string> other)
        {
            if (one.Count != other.Count) return false;
            for (var index = 0; index < one.Count; index++)
                if (one.Array[one.Offset + index] != other.Array[other.Offset + index]) return false;
            return true;
        }

        // A file of one encoding with lines of another in it would be good for nobody.
        private static bool AreOfOneEncoding(params byte[][] files)
        {
            var (isUnicode, isOther) = (false, false);
            foreach (var file in files)
            {
                if (Array.IndexOf(file, (byte)0) >= 0) return false;
                if (Array.TrueForAll(file, letter => letter < 128)) continue;
                try
                {
                    new UTF8Encoding(false, true).GetCharCount(file);
                    isUnicode = true;
                }
                catch (DecoderFallbackException) { isOther = true; }
            }
            return !(isUnicode && isOther);
        }

        private static bool HasReturns(byte[] file)
        {
            var (returns, lines) = (0, 0);
            for (var index = 0; index < file.Length; index++)
                if (file[index] == '\n')
                {
                    lines++;
                    if (index > 0 && file[index - 1] == '\r') returns++;
                }
            return returns * 2 > lines;
        }

        // One editor writes other line ends than the next. That is no change of a line.
        private static string[] LinesOf(byte[] file, out string mark)
        {
            var text = Bytes.GetString(file);
            mark = text.StartsWith(Mark, StringComparison.Ordinal) ? Mark : string.Empty;
            return text.Substring(mark.Length).Replace("\r\n", "\n").Split('\n');
        }

        // For each line of `one`, which line of `other` it is, or -1. The fewest differences, as
        // Myers finds them. Null when there are too many.
        internal static int[] Match(IReadOnlyList<string> one, IReadOnlyList<string> other)
        {
            var match = new int[one.Count];
            for (var index = 0; index < match.Length; index++) match[index] = -1;
            var start = 0;
            var (oneEnd, otherEnd) = (one.Count, other.Count);
            for (; start < oneEnd && start < otherEnd && one[start] == other[start]; start++) match[start] = start;
            while (oneEnd > start && otherEnd > start && one[oneEnd - 1] == other[otherEnd - 1]) match[--oneEnd] = --otherEnd;
            var (width, height) = (oneEnd - start, otherEnd - start);
            if (width == 0 || height == 0) return match;
            var most = Math.Min(width + height, MaximumDifferences);
            // By diagonal: how far one gets with so many differences.
            var furthest = new int[2 * most + 3];
            var middle = most + 1;
            var steps = new List<int[]>();
            for (var differences = 0; differences <= most; differences++)
            {
                var step = new int[2 * differences + 3];
                Array.Copy(furthest, middle - differences - 1, step, 0, step.Length);
                steps.Add(step);
                for (var diagonal = -differences; diagonal <= differences; diagonal += 2)
                {
                    var x = IsDown(furthest, middle, diagonal, differences) ? furthest[middle + diagonal + 1] : furthest[middle + diagonal - 1] + 1;
                    var y = x - diagonal;
                    for (; x < width && y < height && one[start + x] == other[start + y]; x++) y++;
                    furthest[middle + diagonal] = x;
                    if (x < width || y < height) continue;
                    Trace(steps, start, width, height, match);
                    return match;
                }
            }
            return null;
        }

        private static bool IsDown(int[] furthest, int middle, int diagonal, int differences) => diagonal == -differences ||
            (diagonal != differences && furthest[middle + diagonal - 1] < furthest[middle + diagonal + 1]);

        private static void Trace(List<int[]> steps, int start, int x, int y, int[] match)
        {
            for (var differences = steps.Count - 1; differences >= 0; differences--)
            {
                var (step, middle, diagonal) = (steps[differences], differences + 1, x - y);
                var before = IsDown(step, middle, diagonal, differences) ? diagonal + 1 : diagonal - 1;
                var beforeX = differences == 0 ? 0 : step[middle + before];
                var beforeY = differences == 0 ? 0 : beforeX - before;
                while (x > beforeX && y > beforeY) match[start + --x] = start + --y;
                (x, y) = (beforeX, beforeY);
            }
        }
    }
}
