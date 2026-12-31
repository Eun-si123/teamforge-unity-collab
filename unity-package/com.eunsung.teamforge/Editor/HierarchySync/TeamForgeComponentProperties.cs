using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // One serialized value of a Component as text. A Local value exists only
    // in this Editor, such as a reference to an object nobody else has; it is
    // compared, never sent.
    internal readonly struct TeamForgePropertyValue : IEquatable<TeamForgePropertyValue>
    {
        internal const string Local = "local";
        internal readonly string Kind;
        internal readonly string Text;

        internal TeamForgePropertyValue(string kind, string text) { Kind = kind; Text = text; }

        internal bool IsLocal => Kind == Local;
        public bool Equals(TeamForgePropertyValue other) => Kind == other.Kind && Text == other.Text;
        public override bool Equals(object other) => other is TeamForgePropertyValue value && Equals(value);
        public override int GetHashCode() => Text?.GetHashCode() ?? 0;
        public override string ToString() => $"{Kind} {Text}";
    }

    // Reads and writes the Inspector values of any Component through Unity's
    // own serialization, the same way its Inspector does (#1143).
    internal static class TeamForgeComponentProperties
    {
        private const int MaximumValues = 8192;
        private const int MaximumArraySize = 1024;
        private const string ArraySize = ".Array.size";

        // Unity's own bookkeeping, and which script this is.
        private static readonly HashSet<string> InternalRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_PrefabInternal",
            "m_PrefabParentObject", "m_GameObject", "m_EditorHideFlags", "m_Script", "m_Name", "m_EditorClassIdentifier",
        };

        private static readonly Dictionary<Type, string> TypeNames = new Dictionary<Type, string>();

        [Serializable] private sealed class CurveValue { public AnimationCurve value; }
        [Serializable] private sealed class GradientValue { public Gradient value; }

        // "Namespace.Type, Assembly": the same for everyone with the same Project.
        internal static string TypeNameOf(Component component) => TypeNameOf(component.GetType());

        internal static string TypeNameOf(Type type)
        {
            if (!TypeNames.TryGetValue(type, out var name))
                TypeNames[type] = name = type.FullName + ", " + type.Assembly.GetName().Name;
            return name;
        }

        // False for a Component whose values already travel another way.
        internal static bool IsShareable(Component component) =>
            component != null && (component.hideFlags & HideFlags.DontSaveInEditor) == 0 && IsShareableOn(component.gameObject, component.GetType());

        internal static bool IsShareableOn(GameObject target, Type type) => typeof(Component).IsAssignableFrom(type) && !type.IsAbstract &&
            !typeof(Transform).IsAssignableFrom(type) && !TeamForgeHierarchySyncService.IsSharedApart(target, type);

        // Which of several Components of one type this is.
        internal static void Place(Component component, out int index, out int count)
        {
            index = -1;
            count = 0;
            foreach (var other in component.gameObject.GetComponents(component.GetType()))
            {
                if (other.GetType() != component.GetType()) continue;
                if (other == component) index = count;
                count++;
            }
        }

        // Null when this object has no such Component, or another number of them.
        internal static Component Find(GameObject target, string type, int index, int count)
        {
            Component found = null;
            var seen = 0;
            foreach (var component in target.GetComponents<Component>())
                if (component != null && TypeNameOf(component) == type && seen++ == index) found = component;
            return seen == count ? found : null;
        }

        // Every value the Component has now, by property path. Null when it has
        // more than a shared Component can. With `onlyOverrides`, just what
        // differs from the Prefab asset; without `materials`, a Renderer's are
        // left to the row's own field.
        internal static Dictionary<string, TeamForgePropertyValue> Read(
            Component component, Func<GameObject, string> sharedIdOf, bool onlyOverrides = false, bool materials = true) =>
            ReadAll(component, component.gameObject, sharedIdOf, onlyOverrides, materials);

        // An asset has no place in a Scene, so what it refers to there stays local.
        internal static Dictionary<string, TeamForgePropertyValue> ReadAsset(Object asset) => ReadAll(asset, null, null, false, true);

        private static Dictionary<string, TeamForgePropertyValue> ReadAll(
            Object component, GameObject owner, Func<GameObject, string> sharedIdOf, bool onlyOverrides, bool materials)
        {
            var values = new Dictionary<string, TeamForgePropertyValue>(StringComparer.Ordinal);
            var isTilemap = TeamForgeTilemapValues.Is(component);
            var hasDerived = isTilemap || component is Light || TeamForgeProBuilder.HasMesh(component) || TeamForgeFontAssets.Is(component) || component.GetType().FullName == "UnityEngine.CompositeCollider2D";
            using (var serialized = new SerializedObject(component))
            {
                // Hidden values too: a custom Inspector edits them, as Unity's
                // own does with a Renderer's sorting order and every checkbox.
                var managedReferences = (component is MonoBehaviour || component is ScriptableObject) && serialized.FindProperty("references.RefIds") != null;
                var seen = new Dictionary<long, string>();
                // Where another object is than in the Prefab asset, nothing of it is from there.
                var another = string.Empty;
                var property = serialized.GetIterator();
                var enter = true;
                while (property.Next(enter))
                {
                    enter = false;
                    if (property.depth == 0 && hasDerived && IsDerived(component, property.propertyPath)) continue;
                    if (property.depth == 0 && (IsInternal(property.propertyPath) ||
                        (!materials && property.propertyPath == "m_Materials" && component is Renderer) ||
                        (managedReferences && property.propertyPath == "references"))) continue;
                    if (property.isArray && property.propertyType != SerializedPropertyType.String && property.arraySize > MaximumArraySize)
                        values[property.propertyPath] = new TeamForgePropertyValue(TeamForgePropertyValue.Local, property.arraySize + " elements");
                    else if (HasParts(property)) enter = true;
                    else if (property.propertyType == SerializedPropertyType.ManagedReference)
                    {
                        enter = TeamForgeManagedReferences.Read(property, seen, out var type);
                        var isInAnother = another.Length != 0 && property.propertyPath.StartsWith(another, StringComparison.Ordinal);
                        if (onlyOverrides && !isInAnother && (!property.prefabOverride || property.isDefaultOverride)) continue;
                        values[property.propertyPath + TeamForgeManagedReferences.Suffix] = type;
                        if (!isInAnother) another = property.propertyPath + ".";
                    }
                    else if (!onlyOverrides || (property.prefabOverride && !property.isDefaultOverride) ||
                        (another.Length != 0 && property.propertyPath.StartsWith(another, StringComparison.Ordinal)))
                        values[property.propertyPath] = Describe(property, owner, sharedIdOf);
                    if (values.Count > MaximumValues) return null;
                }
                if (isTilemap && (!onlyOverrides || serialized.FindProperty("m_Tiles")?.prefabOverride != false) &&
                    !TeamForgeTilemapValues.Read(component, values)) return null;
            }
            return values;
        }

        private static bool IsInternal(string path) => InternalRoots.Contains(RootOf(path));

        private static string RootOf(string path)
        {
            var end = path.IndexOf('.');
            return end < 0 ? path : path.Substring(0, end);
        }

        // What every Editor makes itself of the rest: the cells of a Tilemap by
        // number, the outline of the Colliders that a composite one is made of, the
        // Mesh of a ProBuilder shape, the letters that a dynamic font has drawn, and
        // what baking left on a Light, which comes with the baked lighting.
        internal static bool IsDerived(Object component, string path) =>
            TeamForgeTilemapValues.Is(component) ? TeamForgeTilemapValues.IsDerived(RootOf(path))
                : component is Light ? RootOf(path) == "m_BakingOutput"
                : TeamForgeProBuilder.HasMesh(component) ? TeamForgeProBuilder.IsDerived(RootOf(path))
                : TeamForgeFontAssets.Is(component) ? TeamForgeFontAssets.IsDerived(RootOf(path))
                : component.GetType().FullName == "UnityEngine.CompositeCollider2D" && RootOf(path) is "m_ColliderPaths" or "m_CompositePaths";

        private static bool HasParts(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.Bounds:
                case SerializedPropertyType.Vector2Int:
                case SerializedPropertyType.Vector3Int:
                case SerializedPropertyType.RectInt:
                case SerializedPropertyType.BoundsInt:
                    return true;
                default:
                    return false;
            }
        }

        internal static string KindOf(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean: return TeamForgeComponentEdits.Boolean;
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.RenderingLayerMask:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Character:
                case SerializedPropertyType.ArraySize: return TeamForgeComponentEdits.Integer;
                case SerializedPropertyType.Float: return TeamForgeComponentEdits.Number;
                case SerializedPropertyType.String: return TeamForgeComponentEdits.Text;
                case SerializedPropertyType.ObjectReference: return TeamForgeComponentEdits.Reference;
                case SerializedPropertyType.AnimationCurve: return TeamForgeComponentEdits.Curve;
                case SerializedPropertyType.Gradient: return TeamForgeComponentEdits.Gradient;
                default: return TeamForgePropertyValue.Local;
            }
        }

        internal static TeamForgePropertyValue Describe(SerializedProperty property, GameObject owner, Func<GameObject, string> sharedIdOf)
        {
            var kind = KindOf(property);
            string text;
            switch (kind)
            {
                case TeamForgeComponentEdits.Boolean: text = TeamForgeComponentEdits.FromBoolean(property.boolValue); break;
                case TeamForgeComponentEdits.Integer:
                    text = property.propertyType != SerializedPropertyType.Integer ? TeamForgeComponentEdits.FromInteger(property.intValue)
                        : property.numericType == SerializedPropertyNumericType.UInt64
                            ? property.ulongValue.ToString(CultureInfo.InvariantCulture)
                            : TeamForgeComponentEdits.FromInteger(property.longValue);
                    break;
                case TeamForgeComponentEdits.Number:
                    text = property.numericType == SerializedPropertyNumericType.Double
                        ? TeamForgeComponentEdits.FromNumber(property.doubleValue) : TeamForgeComponentEdits.FromNumber(property.floatValue);
                    break;
                case TeamForgeComponentEdits.Text: text = property.stringValue ?? string.Empty; break;
                case TeamForgeComponentEdits.Reference:
                    text = ReferenceTo(property, owner, sharedIdOf, out var isLocal);
                    if (isLocal) kind = TeamForgePropertyValue.Local;
                    break;
                case TeamForgeComponentEdits.Curve: text = JsonUtility.ToJson(new CurveValue { value = property.animationCurveValue }); break;
                case TeamForgeComponentEdits.Gradient: text = JsonUtility.ToJson(new GradientValue { value = property.gradientValue }); break;
                default: text = property.propertyType.ToString(); break;
            }
            // Keep a long value comparable without keeping it.
            if (text.Length > TeamForgeComponentEdits.MaximumValueLength)
                return new TeamForgePropertyValue(TeamForgePropertyValue.Local, text.Length + " characters " + Hash128.Compute(text));
            if (property.propertyPath.Length > TeamForgeComponentEdits.MaximumPathLength) kind = TeamForgePropertyValue.Local;
            return new TeamForgePropertyValue(kind, text);
        }

        // "", "asset:<GUID>:<file id>", "object:<shared id>" or
        // "component:<shared id>|<index>|<type>".
        // A reference to something that is gone.
        internal const string Missing = "missing";

        private static string ReferenceTo(SerializedProperty property, GameObject owner, Func<GameObject, string> sharedIdOf, out bool isLocal)
        {
            isLocal = false;
            var value = property.objectReferenceValue;
            if (value == null)
            {
                isLocal = TeamForgeAssetReference.IsMissing(property);
                return isLocal ? Missing : string.Empty;
            }
            if (EditorUtility.IsPersistent(value))
            {
                if (TeamForgeAssetReference.Of(value) is { } asset) return "asset:" + asset;
            }
            else if (owner != null)
            {
                var component = value as Component;
                var target = component != null ? component.gameObject : value as GameObject;
                if (target != null && target.scene == owner.scene && sharedIdOf(target) is { } id)
                {
                    if (component == null) return "object:" + id;
                    Place(component, out var index, out _);
                    return "component:" + id + "|" + index.ToString(CultureInfo.InvariantCulture) + "|" + TypeNameOf(component);
                }
            }
            isLocal = true;
            return value.GetEntityId().ToString();
        }

        // Writes values a teammate changed. What cannot be written here stays
        // as it is and is returned by path with the reason.
        internal static Dictionary<string, string> Write(Object component, IReadOnlyList<TeamForgeComponentValueDto> values,
            Func<string, GameObject> objectOf) => Write(component, values, objectOf, out _);

        internal static Dictionary<string, string> Write(Object component, IReadOnlyList<TeamForgeComponentValueDto> values,
            Func<string, GameObject> objectOf, out bool changed)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var serialized = new SerializedObject(component))
            {
                // An element exists only once its list is long enough, and a value
                // once its object is there. An outer one comes before those inside.
                var ordered = new List<TeamForgeComponentValueDto>(values);
                ordered.Sort((left, right) => SizeRank(left).CompareTo(SizeRank(right)));
                var missing = new List<string>();
                var added = ordered.FindAll(value => TeamForgeManagedReferences.IsType(value.path) && !TeamForgeManagedReferences.IsHere(serialized, value.path));
                foreach (var value in ordered)
                {
                    if (TeamForgeTilemapValues.IsCells(value.path) && TeamForgeTilemapValues.Is(component)) continue;
                    // Capture treats oversized lists as local. An older, smaller
                    // peer snapshot must not resize them or change their elements.
                    if (IsInLocalArray(serialized, value.path))
                    {
                        refused[value.path] = "belongs to a list too large to share; your local values were kept";
                        continue;
                    }
                    var reason = "belongs to an object that is not here";
                    if (!missing.Exists(type => TeamForgeManagedReferences.IsPartOf(type, value.path) || TeamForgeManagedReferences.IsSameAs(value, type)) && TryWrite(serialized, value, objectOf, out reason)) continue;
                    refused[value.path] = !TeamForgeManagedReferences.IsType(value.path) && TeamForgeScriptFields.IsGone(serialized, value) ? TeamForgeScriptFields.Gone : reason;
                    if (!TeamForgeManagedReferences.IsType(value.path)) continue;
                    missing.Add(value.path);
                    if (added.Contains(value)) TeamForgeManagedReferences.Empty(serialized, value.path);
                }
                changed = serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            if (TeamForgeTilemapValues.Is(component))
                foreach (var value in values)
                {
                    if (!TeamForgeTilemapValues.IsCells(value.path)) continue;
                    if (!TeamForgeTilemapValues.TryWrite(component, value, out var reason, out var tileChanged)) refused[value.path] = reason;
                    changed |= tileChanged;
                }
            return refused;
        }

        internal static bool IsInLocalArray(SerializedObject serialized, string path)
        {
            const string segment = ".Array.";
            for (var at = path.IndexOf(segment, StringComparison.Ordinal); at >= 0;
                at = path.IndexOf(segment, at + segment.Length, StringComparison.Ordinal))
            {
                using var array = serialized.FindProperty(path.Substring(0, at));
                if (array != null && array.isArray && array.propertyType != SerializedPropertyType.String && array.arraySize > MaximumArraySize)
                    return true;
            }
            return false;
        }

        // Only inspect the suffix a shrink would discard. Ordinary numeric arrays
        // need no traversal, and an oversized nested array need not be enumerated.
        private static bool CanDiscardTail(SerializedProperty array, int keep, out string reason)
        {
            reason = null;
            if (keep >= array.arraySize) return true;
            using var cursor = array.GetArrayElementAtIndex(keep);
            if (cursor.propertyType != SerializedPropertyType.Generic && cursor.propertyType != SerializedPropertyType.ManagedReference)
                return true;
            return CanDiscardRange(cursor, cursor.depth, null, out reason);
        }

        internal static bool CanReplaceManaged(SerializedProperty property, out string reason)
        {
            reason = null;
            using var cursor = property.Copy();
            var firstChildDepth = cursor.depth + 1;
            var rootId = cursor.managedReferenceId;
            if (!cursor.Next(true) || cursor.depth < firstChildDepth) return true;
            return CanDiscardRange(cursor, firstChildDepth, new HashSet<long> {rootId}, out reason);
        }

        private static bool CanDiscardRange(SerializedProperty cursor, int depth, HashSet<long> visited, out string reason)
        {
            reason = null;
            var remaining = MaximumValues;
            do
            {
                if (--remaining < 0)
                {
                    reason = "would remove more nested values than can be verified; the list was kept";
                    return false;
                }
                var kind = cursor.propertyType;
                var enter = kind == SerializedPropertyType.Generic;
                if (kind == SerializedPropertyType.ManagedReference)
                    enter = (visited ??= new HashSet<long>()).Add(cursor.managedReferenceId);
                if (kind != SerializedPropertyType.String && cursor.isArray)
                {
                    if (cursor.arraySize > MaximumArraySize)
                    {
                        reason = "would remove a nested local-only list; your local values were kept";
                        return false;
                    }
                    enter = false;
                    if (cursor.arraySize != 0)
                    {
                        using var first = cursor.GetArrayElementAtIndex(0);
                        enter = first.propertyType == SerializedPropertyType.Generic || first.propertyType == SerializedPropertyType.ManagedReference;
                    }
                }
                if (!cursor.Next(enter)) break;
            } while (cursor.depth >= depth);
            return true;
        }

        private static int SizeRank(TeamForgeComponentValueDto value) =>
            value.path.EndsWith(ArraySize, StringComparison.Ordinal) || TeamForgeManagedReferences.IsMade(value) ? value.path.Length
                // One that another field has as well is there by then.
                : TeamForgeManagedReferences.IsType(value.path) ? int.MaxValue - 1 : int.MaxValue;

        private static bool TryWrite(SerializedObject serialized, TeamForgeComponentValueDto value,
            Func<string, GameObject> objectOf, out string reason)
        {
            reason = "is not a value this Component has here";
            if (IsInternal(value.path)) return false;
            if (TeamForgeManagedReferences.IsType(value.path)) return TeamForgeManagedReferences.TryWrite(serialized, value, out reason);
            return TryWrite(serialized.FindProperty(value.path), value, objectOf, ref reason);
        }

        internal static bool TryWrite(SerializedProperty property, TeamForgeComponentValueDto value, Func<string, GameObject> objectOf, ref string reason)
        {
            if (property == null || KindOf(property) != value.kind) return false;
            var text = value.value;
            switch (value.kind)
            {
                case TeamForgeComponentEdits.Boolean:
                    property.boolValue = text == "1";
                    return true;
                case TeamForgeComponentEdits.Integer:
                    if (property.propertyType == SerializedPropertyType.Integer &&
                        property.numericType == SerializedPropertyNumericType.UInt64)
                    {
                        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var large)) return false;
                        property.ulongValue = large;
                        return true;
                    }
                    if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return false;
                    if (property.propertyType == SerializedPropertyType.ArraySize)
                    {
                        if (number < 0 || number > MaximumArraySize) return false;
                        var array = property.serializedObject.FindProperty(property.propertyPath.Substring(0, property.propertyPath.Length - ArraySize.Length));
                        if (!CanDiscardTail(array, (int)number, out var keepReason))
                        {
                            reason = keepReason;
                            return false;
                        }
                        array.arraySize = (int)number;
                    }
                    else if (property.propertyType == SerializedPropertyType.Integer) property.longValue = number;
                    else if (number < int.MinValue || number > uint.MaxValue) return false;
                    else property.intValue = unchecked((int)number);
                    return true;
                case TeamForgeComponentEdits.Number:
                    if (!TeamForgeComponentEdits.TryNumber(text, out var real)) return false;
                    if (property.numericType == SerializedPropertyNumericType.Double) property.doubleValue = real;
                    else property.floatValue = (float)real;
                    return true;
                case TeamForgeComponentEdits.Text:
                    property.stringValue = text;
                    return true;
                case TeamForgeComponentEdits.Reference:
                    if (!TryResolve(text, objectOf, out var target, out reason)) return false;
                    property.objectReferenceValue = target;
                    // Unity drops an object of another type.
                    if (property.objectReferenceValue == target) return true;
                    reason = "names an object of another type";
                    return false;
                case TeamForgeComponentEdits.Curve:
                    if (!(FromJson<CurveValue>(text)?.value is { } curve)) return false;
                    property.animationCurveValue = curve;
                    return true;
                case TeamForgeComponentEdits.Gradient:
                    if (!(FromJson<GradientValue>(text)?.value is { } gradient)) return false;
                    property.gradientValue = gradient;
                    return true;
                default:
                    return false;
            }
        }

        private static T FromJson<T>(string text) where T : class
        {
            try { return JsonUtility.FromJson<T>(text); }
            catch (ArgumentException) { return null; }
        }

        internal static bool TryResolve(string text, Func<string, GameObject> objectOf, out Object target, out string reason)
        {
            target = null;
            reason = null;
            if (text.Length == 0) return true;
            var separator = text.IndexOf(':');
            var name = separator < 0 ? string.Empty : text.Substring(separator + 1);
            switch (separator < 0 ? text : text.Substring(0, separator))
            {
                case "asset":
                    if (TeamForgeAssetReference.TryLoad(name, out target) && target != null) return true;
                    reason = "uses an asset your Project does not have yet";
                    return false;
                case "object":
                    target = objectOf?.Invoke(name);
                    break;
                case "component":
                    var parts = name.Split('|');
                    if (parts.Length == 3 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                        objectOf?.Invoke(parts[0]) is { } owner)
                        foreach (var component in owner.GetComponents<Component>())
                            if (component != null && TypeNameOf(component) == parts[2] && index-- == 0) target = component;
                    break;
            }
            reason = "refers to an object or Component that is not in your Scene";
            return target != null;
        }
    }
}
