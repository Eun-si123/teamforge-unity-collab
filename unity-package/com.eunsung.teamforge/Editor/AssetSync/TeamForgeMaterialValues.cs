using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // A Material keeps its shader properties in lists, in an order of its own
    // in every Editor. Here each has the property's name instead of its place:
    // "float:_Metallic", "color:_BaseColor.r", "texture:_BaseMap.scale.x"
    // (#1143). A Material Variant lists only what it overrides.
    internal static class TeamForgeMaterialValues
    {
        private const string Shader = "m_Shader";
        private const string Keywords = "keywords";
        private const string DisabledPasses = "disabledPasses";
        private static readonly string[] Plain =
            { Shader, "m_Parent", "m_CustomRenderQueue", "m_LightmapFlags", "m_EnableInstancingVariants", "m_DoubleSidedGI" };
        // The list, what a value of it is called here, and its parts.
        private static readonly (string List, string Prefix, (string Part, string Path)[] Parts)[] Lists =
        {
            ("m_SavedProperties.m_Floats", "float:", new[] { ("", "") }),
            ("m_SavedProperties.m_Ints", "int:", new[] { ("", "") }),
            ("m_SavedProperties.m_Colors", "color:", new[] { (".r", ".r"), (".g", ".g"), (".b", ".b"), (".a", ".a") }),
            ("m_SavedProperties.m_TexEnvs", "texture:", new[] { ("", ".m_Texture"), (".scale.x", ".m_Scale.x"), (".scale.y", ".m_Scale.y"),
                (".offset.x", ".m_Offset.x"), (".offset.y", ".m_Offset.y") }),
            ("stringTagMap", "tag:", new[] { ("", "") }),
        };

        internal static Dictionary<string, TeamForgePropertyValue> Read(Material material)
        {
            var values = new Dictionary<string, TeamForgePropertyValue>(StringComparer.Ordinal);
            using (var serialized = new SerializedObject(material))
            {
                foreach (var path in Plain)
                    if (serialized.FindProperty(path) is { } property) values[path] = Describe(property);
                foreach (var (list, prefix, parts) in Lists)
                    ForEachPair(serialized, list, (name, pair) =>
                    {
                        foreach (var (part, path) in parts)
                            values[prefix + name + part] = Describe(pair.FindPropertyRelative("second" + path));
                    });
            }
            // Which keyword the shader knows depends on what it has compiled.
            values[Keywords] = Joined(material.shaderKeywords);
            var disabled = new List<string>();
            using (var serialized = new SerializedObject(material))
                if (serialized.FindProperty("disabledShaderPasses") is { } passes)
                    for (var index = 0; index < passes.arraySize; index++) disabled.Add(passes.GetArrayElementAtIndex(index).stringValue);
            values[DisabledPasses] = Joined(disabled.ToArray());
            return values;
        }

        internal static Dictionary<string, string> Write(Material material, IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            // Another shader brings properties of its own, so it goes first.
            WriteSome(material, values, value => value.path == Shader || value.path == "m_Parent", refused);
            WriteSome(material, values, value => value.path != Shader && value.path != "m_Parent", refused);
            foreach (var value in values)
            {
                if (value.path != Keywords || refused.ContainsKey(value.path)) continue;
                material.shaderKeywords = Split(value.value);
                EditorUtility.SetDirty(material);
            }
            return refused;
        }

        private static void WriteSome(Material material, IReadOnlyList<TeamForgeComponentValueDto> values,
            Predicate<TeamForgeComponentValueDto> which, Dictionary<string, string> refused)
        {
            using (var serialized = new SerializedObject(material))
            {
                foreach (var value in values)
                {
                    if (value.path == Keywords || !which(value)) continue;
                    var reason = "is not a value a Material has here";
                    if (!TryWrite(serialized, value, ref reason)) refused[value.path] = reason;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        private static bool TryWrite(SerializedObject serialized, TeamForgeComponentValueDto value, ref string reason)
        {
            if (Array.IndexOf(Plain, value.path) >= 0)
                return TeamForgeComponentProperties.TryWrite(serialized.FindProperty(value.path), value, null, ref reason);
            if (value.path == DisabledPasses)
            {
                if (value.kind != TeamForgeComponentEdits.Text || !(serialized.FindProperty("disabledShaderPasses") is { } passes)) return false;
                var names = Split(value.value);
                passes.arraySize = names.Length;
                for (var index = 0; index < names.Length; index++) passes.GetArrayElementAtIndex(index).stringValue = names[index];
                return true;
            }
            foreach (var (list, prefix, parts) in Lists)
            {
                if (!value.path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                // The longest ending: a texture itself has none.
                (string Part, string Path)? found = null;
                foreach (var part in parts)
                    if (value.path.EndsWith(part.Part, StringComparison.Ordinal) && (found == null || part.Part.Length > found.Value.Part.Length)) found = part;
                if (found == null) return false;
                var name = value.path.Substring(prefix.Length, value.path.Length - prefix.Length - found.Value.Part.Length);
                if (name.Length == 0 || !(serialized.FindProperty(list) is { isArray: true } pairs)) return false;
                var place = PlaceOf(pairs, name);
                if (value.kind == TeamForgeAssetEdits.Gone)
                {
                    if (place >= 0) pairs.DeleteArrayElementAtIndex(place);
                    return true;
                }
                if (place < 0)
                {
                    place = pairs.arraySize;
                    pairs.arraySize = place + 1;
                    pairs.GetArrayElementAtIndex(place).FindPropertyRelative("first").stringValue = name;
                    // Unity copies the element before it.
                    foreach (var part in parts) Clear(pairs.GetArrayElementAtIndex(place).FindPropertyRelative("second" + part.Path));
                }
                return TeamForgeComponentProperties.TryWrite(
                    pairs.GetArrayElementAtIndex(place).FindPropertyRelative("second" + found.Value.Path), value, null, ref reason);
            }
            return false;
        }

        private static void Clear(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.ObjectReference: property.objectReferenceValue = null; break;
                case SerializedPropertyType.Float: property.floatValue = 0f; break;
                case SerializedPropertyType.Integer: property.intValue = 0; break;
                case SerializedPropertyType.String: property.stringValue = string.Empty; break;
            }
        }

        private static void ForEachPair(SerializedObject serialized, string list, Action<string, SerializedProperty> visit)
        {
            if (!(serialized.FindProperty(list) is { isArray: true } pairs)) return;
            for (var index = 0; index < pairs.arraySize; index++)
            {
                var pair = pairs.GetArrayElementAtIndex(index);
                var name = pair.FindPropertyRelative("first")?.stringValue;
                if (!string.IsNullOrEmpty(name)) visit(name, pair);
            }
        }

        private static int PlaceOf(SerializedProperty pairs, string name)
        {
            for (var index = 0; index < pairs.arraySize; index++)
                if (pairs.GetArrayElementAtIndex(index).FindPropertyRelative("first")?.stringValue == name) return index;
            return -1;
        }

        private static TeamForgePropertyValue Describe(SerializedProperty property) => TeamForgeComponentProperties.Describe(property, null, null);

        private static TeamForgePropertyValue Joined(string[] names)
        {
            Array.Sort(names, StringComparer.Ordinal);
            return new TeamForgePropertyValue(TeamForgeComponentEdits.Text, string.Join(" ", names));
        }

        private static string[] Split(string names) => names.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
    }
}
