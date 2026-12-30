using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Serialization;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // Someone renames or removes a field of a script during the Session, which still has the values
    // of the field as it was (#1143). A new name that the script itself gives (FormerlySerializedAs)
    // is followed, as Unity does with a file. A value whose field is gone for everyone is no news.
    internal static class TeamForgeScriptFields
    {
        internal const string Gone = "is not a field of this script any more";

        // By script: the name a field has now, by each it had before. Null when no field was renamed.
        private static readonly Dictionary<Type, Dictionary<string, string>> Names = new Dictionary<Type, Dictionary<string, string>>();

        // The scripts of the tests are in a package.
        internal static Func<Object, bool> IsAsForTeammates = IsSharedAndUpToDate;

        // One from Assets, when no version of a teammate waits for the user.
        private static bool IsSharedAndUpToDate(Object target)
        {
            if (!TeamForgeConnectionService.AssetScriptsAvailable || TeamForgeSharedScripts.Offers.Count != 0) return false;
            var script = target is MonoBehaviour behaviour ? MonoScript.FromMonoBehaviour(behaviour)
                : target is ScriptableObject data ? MonoScript.FromScriptableObject(data) : null;
            return script != null && AssetDatabase.GetAssetPath(script).StartsWith("Assets/", StringComparison.Ordinal);
        }

        internal static TeamForgeComponentEditDto NowNamed(Type type, TeamForgeComponentEditDto shared)
        {
            var values = NowNamed(type, shared.values);
            return values == shared.values ? shared
                : new TeamForgeComponentEditDto { type = shared.type, index = shared.index, count = shared.count, whole = shared.whole, values = values };
        }

        internal static TeamForgeComponentValueDto[] NowNamed(Type type, TeamForgeComponentValueDto[] values)
        {
            if (!(NewNamesOf(type) is { } names)) return values;
            var given = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in values) given.Add(FieldOf(value.path));
            // Not where someone gave the field a value under its new name since.
            var used = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in new List<string>(given))
                if (names.TryGetValue(field, out var now) && given.Add(now)) used[field] = now;
            return used.Count == 0 ? values : Array.ConvertAll(values, value => FieldOf(value.path) is var field && used.TryGetValue(field, out var now)
                ? new TeamForgeComponentValueDto { path = now + value.path.Substring(field.Length), kind = value.kind, value = value.value } : value);
        }

        private static string FieldOf(string path) => path.IndexOf('.') is var end && end >= 0 ? path.Substring(0, end) : path;

        private static Dictionary<string, string> NewNamesOf(Type type)
        {
            if (Names.TryGetValue(type, out var known)) return known;
            Dictionary<string, string> names = null;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            for (var at = type; at != null && at != typeof(object); at = at.BaseType)
                foreach (var field in at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    fields.Add(field.Name);
                    foreach (var former in field.GetCustomAttributes<FormerlySerializedAsAttribute>())
                        (names ??= new Dictionary<string, string>(StringComparer.Ordinal))[former.oldName] = field.Name;
                }
            // Another field can have the name now.
            if (names != null) foreach (var field in fields) names.Remove(field);
            return Names[type] = names?.Count > 0 ? names : null;
        }

        // Whether the script has no such field, or one of another kind.
        internal static bool IsGone(SerializedObject serialized, TeamForgeComponentValueDto value)
        {
            if (!IsAsForTeammates(serialized.targetObject)) return false;
            const string list = ".Array";
            for (var end = value.path.IndexOf('.'); ; end = value.path.IndexOf('.', end + 1))
            {
                var part = end < 0 ? value.path : value.path.Substring(0, end);
                if (!part.EndsWith(list, StringComparison.Ordinal))
                {
                    using var property = serialized.FindProperty(part);
                    // A list that is shorter here still has that field.
                    if (property == null) return !part.EndsWith("]", StringComparison.Ordinal);
                    // Another kind of object can be there.
                    if (property.propertyType == SerializedPropertyType.ManagedReference) return false;
                    if (end < 0) return TeamForgeComponentProperties.KindOf(property) != value.kind;
                    if (!property.isArray && string.CompareOrdinal(value.path, end, list, 0, list.Length) == 0) return true;
                }
                if (end < 0) return false;
            }
        }

        // Nobody has to do anything about those.
        internal static void Forget(Dictionary<string, string> refused)
        {
            foreach (var pair in new List<KeyValuePair<string, string>>(refused)) if (pair.Value == Gone) refused.Remove(pair.Key);
        }
    }
}
