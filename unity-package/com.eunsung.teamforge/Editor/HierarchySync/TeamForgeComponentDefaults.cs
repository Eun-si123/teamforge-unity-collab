using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // What a newly added Component of Unity's own shows (#1143). One that is
    // sent whole leaves these out, and every Editor fills them in: a Particle
    // System has more values than a row can hold, and few that anyone chose.
    // A script's are always sent, because making one here would run its code.
    internal static class TeamForgeComponentDefaults
    {
        private static readonly Dictionary<Type, Dictionary<string, TeamForgePropertyValue>> ByType =
            new Dictionary<Type, Dictionary<string, TeamForgePropertyValue>>();

        // Null when there are none to leave out.
        internal static Dictionary<string, TeamForgePropertyValue> Of(Type type)
        {
            if (typeof(MonoBehaviour).IsAssignableFrom(type)) return null;
            if (ByType.TryGetValue(type, out var known)) return known;
            var target = EditorUtility.CreateGameObjectWithHideFlags("TeamForge defaults", HideFlags.HideAndDontSave);
            try
            {
                target.SetActive(false);
                var component = target.AddComponent(type);
                return ByType[type] = component == null ? null : TeamForgeComponentProperties.Read(component, _ => null, materials: false);
            }
            finally { Object.DestroyImmediate(target); }
        }

        // The values of a whole Component with those that were left out.
        internal static IReadOnlyList<TeamForgeComponentValueDto> Complete(Type type, TeamForgeComponentEditDto shared)
        {
            var defaults = shared.whole ? Of(type) : null;
            if (defaults == null) return shared.values;
            var values = new List<TeamForgeComponentValueDto>(shared.values);
            var given = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in shared.values) given[value.path] = value.value;
            foreach (var pair in defaults)
                if (!pair.Value.IsLocal && !given.ContainsKey(pair.Key) && IsInItsLists(pair.Key, given))
                    values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            return values;
        }

        // False for an element past the end of a list that was sent shorter.
        private static bool IsInItsLists(string path, Dictionary<string, string> given)
        {
            const string element = ".Array.data[";
            for (var at = path.IndexOf(element, StringComparison.Ordinal); at >= 0; at = path.IndexOf(element, at + 1, StringComparison.Ordinal))
            {
                var start = at + element.Length;
                if (given.TryGetValue(path.Substring(0, at) + ".Array.size", out var size) &&
                    int.Parse(path.Substring(start, path.IndexOf(']', start) - start), CultureInfo.InvariantCulture) >=
                    int.Parse(size, CultureInfo.InvariantCulture)) return false;
            }
            return true;
        }
    }
}
