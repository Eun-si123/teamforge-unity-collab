using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;

namespace EunSung.TeamForge
{
    // The Sorting Layers of this Project (#1143). A Renderer has only the number
    // of its own, and their order says what is drawn over what, so teammates
    // need the whole list. It is one value beside the names of the Layers: a
    // line "<number> <name>" for each, from back to front.
    internal static class TeamForgeSortingLayers
    {
        internal const string Path = "m_SortingLayers";

        internal static void Read(SerializedObject tagManager, Dictionary<string, TeamForgePropertyValue> values)
        {
            var layers = new List<TeamForgeSharedList.Line>();
            var list = tagManager.FindProperty(Path);
            for (var index = 0; index < (list?.arraySize ?? 0); index++)
            {
                var element = list.GetArrayElementAtIndex(index);
                layers.Add(new TeamForgeSharedList.Line { Key = KeyOf(NumberOf(element)), Rest = element.FindPropertyRelative("name").stringValue });
            }
            // One with a name that nobody else could have keeps the list here.
            if (layers.Count != 0 && TeamForgeSharedList.Join(layers) is { Length: <= TeamForgeComponentEdits.MaximumValueLength } text && Split(text) != null)
                values[Path] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
        }

        internal static bool TryWrite(SerializedObject tagManager, TeamForgeComponentValueDto value)
        {
            var list = tagManager.FindProperty(Path);
            if (list == null || value.kind != TeamForgeComponentEdits.Text || !(Split(value.value) is { } layers)) return false;
            var locked = new HashSet<uint>();
            for (var index = 0; index < list.arraySize; index++)
                if (list.GetArrayElementAtIndex(index) is { } element && element.FindPropertyRelative("locked")?.boolValue == true) locked.Add(NumberOf(element));
            list.arraySize = layers.Count;
            for (var index = 0; index < layers.Count; index++)
            {
                var element = list.GetArrayElementAtIndex(index);
                element.FindPropertyRelative("name").stringValue = layers[index].Rest;
                var id = uint.Parse(layers[index].Key, CultureInfo.InvariantCulture);
                var number = element.FindPropertyRelative("uniqueID");
                if (number.numericType == SerializedPropertyNumericType.UInt32) number.uintValue = id;
                else number.intValue = unchecked((int)id);
                if (element.FindPropertyRelative("locked") is { } isLocked) isLocked.boolValue = locked.Contains(id);
            }
            TeamForgeTagManager.TellChanged("The Sorting Layers of this Project were changed, because a teammate changed them.");
            return true;
        }

        // Renderers that are open keep the place their layer had until Unity is
        // told, as its own Inspector of the list does.
        internal static void ShowOrder() =>
            typeof(InternalEditorUtility).GetMethod("UpdateSortingLayersOrder", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.Invoke(null, null);

        private static uint NumberOf(SerializedProperty element) => unchecked((uint)element.FindPropertyRelative("uniqueID").longValue);

        // Unity's own Default, number 0, is always there. Null for a text that is not such a list.
        internal static List<TeamForgeSharedList.Line> Split(string text)
        {
            if (!(TeamForgeSharedList.Split(text) is { } layers)) return null;
            var numbers = new HashSet<uint>();
            foreach (var layer in layers)
            {
                if (!uint.TryParse(layer.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || !numbers.Add(number) || !TeamForgeTagManager.IsName(layer.Rest)) return null;
                layer.Key = KeyOf(number);
            }
            return numbers.Contains(0) ? layers : null;
        }

        private static string KeyOf(uint number) => number.ToString(CultureInfo.InvariantCulture);
    }
}
