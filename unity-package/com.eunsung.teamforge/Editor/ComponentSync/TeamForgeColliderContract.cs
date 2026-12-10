using System;
using System.Collections.Generic;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The single Unity-side description of the Collider types TeamForge shares.
    // It mirrors server/src/component-collider-contract.mjs: exact types, their
    // saved YAML class IDs, serialized properties, value kinds and sign rules.
    // Admission, the live property path, structure changes and the signed
    // saved-Scene witness all read it, so they cannot drift from each other.
    internal static class TeamForgeColliderContract
    {
        internal const string Box = "UnityEngine.BoxCollider";
        internal const string Sphere = "UnityEngine.SphereCollider";
        internal const string Capsule = "UnityEngine.CapsuleCollider";

        internal sealed class Property
        {
            internal Property(string path, string kind, bool nonNegative = false, int minimum = 0, int maximum = 0)
            {
                Path = path; Kind = kind; NonNegative = nonNegative; Minimum = minimum; Maximum = maximum;
            }

            internal string Path { get; }
            internal string Kind { get; }
            internal bool NonNegative { get; }
            // Inclusive bounds for an int32 property only.
            internal int Minimum { get; }
            internal int Maximum { get; }
        }

        private sealed class Entry
        {
            internal Entry(Type type, int classId, string root, params Property[] properties)
            {
                Type = type; ClassId = classId; Root = root; Properties = Array.AsReadOnly(properties);
            }

            internal Type Type { get; }
            internal int ClassId { get; }
            internal string Root { get; }
            internal IReadOnlyList<Property> Properties { get; }
        }

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            [Box] = new Entry(typeof(BoxCollider), 65, "BoxCollider:",
                new Property("m_IsTrigger", "boolean"),
                new Property("m_Center", "vector3"),
                new Property("m_Size", "vector3", true)),
            [Sphere] = new Entry(typeof(SphereCollider), 135, "SphereCollider:",
                new Property("m_IsTrigger", "boolean"),
                new Property("m_Center", "vector3"),
                new Property("m_Radius", "float", true)),
            // m_Direction is the capsule axis: 0 = X, 1 = Y, 2 = Z.
            [Capsule] = new Entry(typeof(CapsuleCollider), 136, "CapsuleCollider:",
                new Property("m_IsTrigger", "boolean"),
                new Property("m_Center", "vector3"),
                new Property("m_Radius", "float", true),
                new Property("m_Height", "float", true),
                new Property("m_Direction", "int32", true, 0, 2)),
        };

        // Upper bound on any one type's property count, for wire budgets.
        internal const int MaximumPropertiesPerCollider = 5;
        internal const int MaximumColliders = 512;
        internal const int MaximumProperties = MaximumColliders * MaximumPropertiesPerCollider;

        internal static int PropertyCount(string typeName) => Properties(typeName).Count;

        // The exact number of property rows a complete catalog carries.
        // An unknown type contributes none, so the total never matches.
        internal static int PropertyCount(IEnumerable<TeamForgeColliderComponentCatalogRow> components)
        {
            var total = 0;
            foreach (var component in components)
            {
                if (component == null || !IsTypeName(component.typeName)) return -1;
                total += PropertyCount(component.typeName);
            }
            return total;
        }

        internal static IEnumerable<string> TypeNames => Entries.Keys;

        internal static bool IsTypeName(string value) => value != null && Entries.ContainsKey(value);

        // Exact runtime type only: a subclass has its own serialized contract.
        internal static string TypeNameOf(Component component)
        {
            if (component == null) return null;
            var type = component.GetType();
            foreach (var pair in Entries)
                if (pair.Value.Type == type) return pair.Key;
            return null;
        }

        internal static bool IsExact(Component component, string typeName) =>
            component != null && Entries.TryGetValue(typeName ?? string.Empty, out var entry) &&
            component.GetType() == entry.Type;

        internal static Type ComponentType(string typeName) =>
            typeName != null && Entries.TryGetValue(typeName, out var entry) ? entry.Type : null;

        internal static int ClassId(string typeName) =>
            typeName != null && Entries.TryGetValue(typeName, out var entry) ? entry.ClassId : 0;

        internal static string TypeNameForClassId(int classId)
        {
            foreach (var pair in Entries)
                if (pair.Value.ClassId == classId) return pair.Key;
            return null;
        }

        internal static string YamlRoot(string typeName) =>
            typeName != null && Entries.TryGetValue(typeName, out var entry) ? entry.Root : null;

        internal static IReadOnlyList<Property> Properties(string typeName) =>
            typeName != null && Entries.TryGetValue(typeName, out var entry) ? entry.Properties : (IReadOnlyList<Property>)Array.Empty<Property>();

        internal static Property Find(string typeName, string path)
        {
            if (typeName == null || path == null || !Entries.TryGetValue(typeName, out var entry)) return null;
            foreach (var property in entry.Properties)
                if (property.Path == path) return property;
            return null;
        }

        internal static Component AddExact(GameObject owner, string typeName)
        {
            var type = ComponentType(typeName);
            if (owner == null || type == null) throw new InvalidOperationException("Unsupported Collider type.");
            return owner.AddComponent(type);
        }
    }
}
