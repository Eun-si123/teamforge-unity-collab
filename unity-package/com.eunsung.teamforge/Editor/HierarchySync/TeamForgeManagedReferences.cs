using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEditor;
using UnityEngine.Serialization;

namespace EunSung.TeamForge
{
    // What a [SerializeReference] field holds (#1143): an object of one of the
    // Project's own types, which Unity saves by that type. Its values travel as
    // any others do, and one more says which object they belong to:
    //
    //   <path>.@type = "<Namespace>.<Type>, <Assembly>", "" for none, or
    //                  "=<path>" for the object that another field has as well
    //
    // Another type is another object, so all of its values go along with it.
    internal static class TeamForgeManagedReferences
    {
        internal const string Suffix = ".@type";
        private const char SameAs = '=';

        internal static bool IsType(string path) => path.EndsWith(Suffix, StringComparison.Ordinal);

        // One of a type, and not none or the one of another field.
        internal static bool IsMade(TeamForgeComponentValueDto value) => IsType(value.path) && value.value.Length != 0 && value.value[0] != SameAs;

        // Whether it is the object that `typePath` names, or one inside that.
        internal static bool IsSameAs(TeamForgeComponentValueDto value, string typePath) =>
            IsType(value.path) && value.value.Length != 0 && value.value[0] == SameAs && IsAtOrIn(typePath, value.value.Substring(1) + Suffix);

        private static bool IsAtOrIn(string typePath, string path) => path == typePath || IsPartOf(typePath, path);

        internal static bool HasAny<T>(Dictionary<string, T> values)
        {
            foreach (var path in values.Keys) if (IsType(path)) return true;
            return false;
        }

        // False when this field is not there yet.
        internal static bool IsHere(SerializedObject serialized, string typePath) => PropertyAt(serialized, typePath) != null;

        // A longer list has its last object once more in each new element.
        internal static void Empty(SerializedObject serialized, string typePath)
        {
            if (PropertyAt(serialized, typePath) is { } property) property.managedReferenceValue = null;
        }

        // What the paths of its values begin with.
        private static string PartsOf(string typePath) => typePath.Substring(0, typePath.Length - Suffix.Length + 1);

        // Whether a value belongs to the object that `typePath` names.
        internal static bool IsPartOf(string typePath, string path) => path != typePath && path.StartsWith(PartsOf(typePath), StringComparison.Ordinal);

        // False when nothing below it is a value of its own. `seen` has the
        // first field of each object.
        internal static bool Read(SerializedProperty property, Dictionary<long, string> seen, out TeamForgePropertyValue value)
        {
            var id = property.managedReferenceId;
            if (id == ManagedReferenceUtility.RefIdNull)
            {
                value = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, string.Empty);
                return false;
            }
            if (seen.TryGetValue(id, out var first))
            {
                value = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, SameAs + first);
                return false;
            }
            var type = NameOf(property.managedReferenceFullTypename);
            if (type == null || property.propertyPath.Length + Suffix.Length > TeamForgeComponentEdits.MaximumPathLength)
            {
                // Its script is gone, or its type is made of others.
                value = new TeamForgePropertyValue(TeamForgePropertyValue.Local, property.managedReferenceFullTypename + " " + id);
                return false;
            }
            seen[id] = property.propertyPath;
            value = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, type);
            return true;
        }

        // Unity's "<Assembly> <Namespace>.<Type>/<Nested type>" as every other type is named.
        private static string NameOf(string unityName)
        {
            var end = unityName?.IndexOf(' ') ?? -1;
            if (end <= 0) return null;
            var name = unityName.Substring(end + 1).Replace('/', '+') + ", " + unityName.Substring(0, end);
            return TeamForgeComponentEdits.TypeName.IsMatch(name) ? name : null;
        }

        internal static bool TryWrite(SerializedObject serialized, TeamForgeComponentValueDto value, out string reason)
        {
            reason = "is not a value this Component has here";
            var property = PropertyAt(serialized, value.path);
            if (property == null || value.kind != TeamForgeComponentEdits.Text) return false;
            if (value.value.Length == 0)
            {
                if (!TeamForgeComponentProperties.CanReplaceManaged(property, out var clearReason)) { reason = clearReason; return false; }
                property.managedReferenceValue = null;
                return true;
            }
            try
            {
                if (value.value[0] == SameAs)
                {
                    var sourcePath = value.value.Substring(1);
                    using var other = PropertyAt(serialized, sourcePath + Suffix);
                    if (other == null || other.managedReferenceId == ManagedReferenceUtility.RefIdNull) return false;
                    if (other.managedReferenceId == property.managedReferenceId) return true;
                    // The source can be private on this peer even if the destination is public.
                    // Do not make a new shared path to an item in a local-only list.
                    if (TeamForgeComponentProperties.IsInLocalArray(serialized, sourcePath))
                    {
                        reason = "would link to an item in a local-only list; your original reference was kept";
                        return false;
                    }
                    if (!TeamForgeComponentProperties.CanReplaceManaged(property, out var aliasReason)) { reason = aliasReason; return false; }
                    property.managedReferenceId = other.managedReferenceId;
                    return true;
                }
                reason = "has a type that your Project does not have yet";
                var type = Type.GetType(value.value, throwOnError: false);
                if (type == null) return false;
                reason = "cannot have a value of that type here";
                var field = NameOf(property.managedReferenceFieldTypename) is { } name ? Type.GetType(name, throwOnError: false) : null;
                if (!type.IsSerializable || type.IsAbstract || type.ContainsGenericParameters || typeof(UnityEngine.Object).IsAssignableFrom(type) ||
                    (field != null && !field.IsAssignableFrom(type))) return false;
                if (!TeamForgeComponentProperties.CanReplaceManaged(property, out var typeReason)) { reason = typeReason; return false; }
                property.managedReferenceValue =
                    type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null || type.IsValueType
                        ? Activator.CreateInstance(type, true) : FormatterServices.GetUninitializedObject(type);
                return true;
            }
            // The Project's own code, or a field that takes other types only.
            catch (Exception exception) when (exception is TargetInvocationException || exception is InvalidOperationException || exception is ArgumentException)
            {
                return false;
            }
        }

        private static SerializedProperty PropertyAt(SerializedObject serialized, string typePath) =>
            serialized.FindProperty(typePath.Substring(0, typePath.Length - Suffix.Length)) is { propertyType: SerializedPropertyType.ManagedReference } property ? property : null;

        // Of an object that is another one in `now`, no value was known before.
        internal static void ForgetReplaced(Dictionary<string, TeamForgePropertyValue> known, Dictionary<string, TeamForgePropertyValue> now)
        {
            foreach (var pair in now)
                if (IsType(pair.Key) && known.TryGetValue(pair.Key, out var before) && !before.Equals(pair.Value)) RemoveParts(known, pair.Key);
        }

        // The same for values that wait for something, once newer ones came.
        internal static void ForgetReplaced(Dictionary<string, TeamForgeComponentValueDto> waiting, IEnumerable<TeamForgeComponentValueDto> newer)
        {
            foreach (var value in newer)
                if (IsType(value.path)) RemoveParts(waiting, value.path);
        }

        private static void RemoveParts<T>(Dictionary<string, T> values, string typePath)
        {
            foreach (var path in new List<string>(values.Keys))
                if (IsPartOf(typePath, path)) values.Remove(path);
        }

        // Which objects a teammate's values make anew here, and which of theirs
        // do not count, because another one was put there here and is not sent yet.
        internal sealed class Plan
        {
            private readonly List<string> _made = new List<string>();
            private readonly List<string> _kept = new List<string>();
            private readonly List<TeamForgeComponentValueDto> _shared = new List<TeamForgeComponentValueDto>();

            internal bool IsMade(string path) => IsIn(_made, path);
            internal bool IsKept(string path) => IsIn(_kept, path);

            // The other fields with an object that is made anew have the new one too.
            internal void AddShared(List<TeamForgeComponentValueDto> write)
            {
                foreach (var value in _shared) if (!write.Exists(other => other.path == value.path)) write.Add(value);
            }

            // `known` is what everyone had, or null when nothing changed here since.
            internal static Plan Of(IEnumerable<TeamForgeComponentValueDto> values, Dictionary<string, TeamForgePropertyValue> current,
                Dictionary<string, TeamForgePropertyValue> known, Predicate<TeamForgeComponentValueDto> isChangedHere)
            {
                var types = new List<TeamForgeComponentValueDto>();
                foreach (var value in values) if (IsType(value.path)) types.Add(value);
                var plan = new Plan();
                types.Sort((left, right) => left.path.Length.CompareTo(right.path.Length));
                foreach (var value in types)
                {
                    if (plan.IsMade(value.path) || plan.IsKept(value.path)) continue;
                    if (current.TryGetValue(value.path, out var now) && now.Equals(new TeamForgePropertyValue(value.kind, value.value))) continue;
                    (isChangedHere(value) ? plan._kept : plan._made).Add(value.path);
                }
                // Where another object was put here, the teammate meant the one before it.
                if (known != null)
                    foreach (var pair in current)
                        if (IsType(pair.Key) && known.TryGetValue(pair.Key, out var before) && !before.Equals(pair.Value) &&
                            !types.Exists(other => other.path == pair.Key) && !plan.IsMade(pair.Key) && !plan.IsKept(pair.Key)) plan._kept.Add(pair.Key);
                plan._made.RemoveAll(plan.IsKept);
                foreach (var pair in current)
                {
                    if (!IsType(pair.Key)) continue;
                    var value = types.Find(other => other.path == pair.Key);
                    var here = new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text };
                    if ((value == null || value.value == here.value) && plan._made.Exists(type => IsSameAs(here, type))) plan._shared.Add(here);
                }
                return plan;
            }

            private static bool IsIn(List<string> types, string path) =>
                types.Exists(type => IsPartOf(type, path));
        }
    }
}
