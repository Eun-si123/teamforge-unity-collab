using System;
using System.Collections.Generic;
using UnityEditor;

namespace EunSung.TeamForge
{
    // What is not the same for teammates, because TeamForge could not share or
    // take it (#1143). Said once in the Console, where it is easily missed, and
    // listed in the TeamForge window until it is shared or the user clears it.
    internal static class TeamForgeDifferences
    {
        [Serializable]
        internal sealed class Item
        {
            // The GUID of a file, or else what it is about.
            public string key;
            public string english;
            public string korean;
        }

        // More are of one kind, such as the files of a large pack.
        internal const int MaximumItems = 200;

        private static readonly List<Item> Listed = new List<Item>();
        private static bool _isTelling;

        internal static IReadOnlyList<Item> Items { get; private set; } = Array.Empty<Item>();
        internal static event Action Changed;

        internal static string Describe(Item item, bool isKorean) => isKorean ? item.korean : item.english;

        // The last word on it counts.
        internal static void Add(string key, string english, string korean)
        {
            var index = Listed.FindIndex(item => item.key == key);
            if (index < 0 && Listed.Count >= MaximumItems) return;
            if (index >= 0 && Listed[index].english == english) return;
            var added = new Item { key = key, english = english, korean = korean };
            if (index < 0) Listed.Add(added);
            else Listed[index] = added;
            Tell();
        }

        internal static void Warn(string key, string english, string korean)
        {
            Add(key, english, korean);
            TeamForgeDiagnostics.Warning(TeamForgeEditorLanguage.UseKorean() ? korean : english);
        }

        // Teammates have it now, or it is gone.
        internal static void Remove(string key)
        {
            if (Listed.Count != 0 && Listed.RemoveAll(item => item.key == key) != 0) Tell();
        }

        // An object is gone, and with it all that was said of it and its Components.
        internal static void RemoveOf(string part)
        {
            if (Listed.Count != 0 && Listed.RemoveAll(item => item.key.Contains(part)) != 0) Tell();
        }

        // Exactly what was shown to the user.
        internal static void Dismiss(IReadOnlyList<Item> shown)
        {
            var seen = new HashSet<Item>(shown);
            if (Listed.RemoveAll(seen.Contains) != 0) Tell();
        }

        internal static void Clear()
        {
            if (Listed.Count == 0) return;
            Listed.Clear();
            Tell();
        }

        // While Unity compiles or is closed.
        internal static List<Item> Keep() => new List<Item>(Listed);

        internal static void Restore(List<Item> kept)
        {
            if (kept == null || kept.Count == 0) return;
            Listed.Clear();
            Listed.AddRange(kept);
            Tell();
        }

        // Once for all that a large import brings.
        private static void Tell()
        {
            Items = Listed.ToArray();
            if (_isTelling) return;
            _isTelling = true;
            EditorApplication.delayCall += () =>
            {
                _isTelling = false;
                Changed?.Invoke();
            };
        }
    }
}
