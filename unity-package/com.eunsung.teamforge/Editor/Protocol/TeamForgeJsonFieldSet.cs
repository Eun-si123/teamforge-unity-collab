using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    // JsonUtility silently ignores unknown members and keeps a single value for
    // a duplicated name, so each boundary that consumes its document with
    // JsonUtility first checks the raw text for an exact field set. This is an
    // admission check, not a JSON parser: it counts every quoted name that a
    // colon follows, anywhere in the text, then requires each counted name to
    // be expected and to appear once.
    //
    // - Names are compared as written, so an escaped spelling such as
    //   "manifest\u0048ash" is rejected as unknown, not decoded and matched.
    // - Nesting is flattened: a member of a nested object or array is counted
    //   like a top-level name, so it can only repeat a listed name or add an
    //   unlisted one, and either case refuses the document.
    // - Escaped quotes inside a string value cannot form a counted name, but
    //   text that is not JSON is judged only by the names it spells, and a
    //   truncated document can satisfy the scan before JsonUtility parses it.
    //
    // Both directions are deliberate: the scan may refuse a document it cannot
    // read exactly, but it never admits an unlisted or repeated name.
    //
    // Project descriptors/invitations and the Launcher Guest handoff previously
    // carried this scan verbatim in two files; one definition keeps the
    // admission rule identical at both trust boundaries.
    internal static class TeamForgeJsonFieldSet
    {
        private static readonly Regex KeyPattern =
            new Regex("\"(?<key>(?:\\\\.|[^\"\\\\])*)\"\\s*:", RegexOptions.CultureInvariant);

        internal static bool HasExactFields(string json, IEnumerable<string> expectedFields)
        {
            var expected = new HashSet<string>(expectedFields, StringComparer.Ordinal);
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in KeyPattern.Matches(json ?? string.Empty))
            {
                var key = match.Groups["key"].Value;
                if (!expected.Contains(key) || !found.Add(key))
                {
                    return false;
                }
            }

            return found.SetEquals(expected);
        }
    }
}
