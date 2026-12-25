using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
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
            var layers = new List<Layer>();
            var list = tagManager.FindProperty(Path);
            for (var index = 0; index < (list?.arraySize ?? 0); index++)
            {
                var element = list.GetArrayElementAtIndex(index);
                layers.Add(new Layer { Id = NumberOf(element), Name = element.FindPropertyRelative("name").stringValue });
            }
            // One with a name that nobody else could have keeps the list here.
            if (layers.Count != 0 && Join(layers) is { Length: <= TeamForgeComponentEdits.MaximumValueLength } text && TrySplit(text, out _))
                values[Path] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
        }

        internal static bool TryWrite(SerializedObject tagManager, TeamForgeComponentValueDto value)
        {
            var list = tagManager.FindProperty(Path);
            if (list == null || value.kind != TeamForgeComponentEdits.Text || !TrySplit(value.value, out var layers)) return false;
            var locked = new HashSet<uint>();
            for (var index = 0; index < list.arraySize; index++)
                if (list.GetArrayElementAtIndex(index) is { } element && element.FindPropertyRelative("locked")?.boolValue == true) locked.Add(NumberOf(element));
            list.arraySize = layers.Count;
            for (var index = 0; index < layers.Count; index++)
            {
                var element = list.GetArrayElementAtIndex(index);
                element.FindPropertyRelative("name").stringValue = layers[index].Name;
                var number = element.FindPropertyRelative("uniqueID");
                if (number.numericType == SerializedPropertyNumericType.UInt32) number.uintValue = layers[index].Id;
                else number.intValue = unchecked((int)layers[index].Id);
                if (element.FindPropertyRelative("locked") is { } isLocked) isLocked.boolValue = locked.Contains(layers[index].Id);
            }
            TeamForgeTagManager.TellChanged("The Sorting Layers of this Project were changed, because a teammate changed them.");
            return true;
        }

        // Renderers that are open keep the place their layer had until Unity is
        // told, as its own Inspector of the list does.
        internal static void ShowOrder() =>
            typeof(InternalEditorUtility).GetMethod("UpdateSortingLayersOrder", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.Invoke(null, null);

        // What two people made of the list that both had, `before`, or null when
        // that is not known. A layer that either of them added is there, one that
        // either deleted is not, and the order is theirs unless only this one changed it.
        internal static string Merge(string before, string mine, string theirs)
        {
            if (!TrySplit(theirs, out var there) || !TrySplit(mine, out var here)) return theirs;
            if (before == null || !TrySplit(before, out var was)) was = new List<Layer>();
            foreach (var layer in here)
                if (Find(there, layer.Id) is { } same)
                {
                    if (Find(was, layer.Id) is { } old && old.Name != layer.Name) same.Name = layer.Name;
                    else layer.Name = same.Name;
                }
            var isOnlyMine = IsInOrderOf(was, there) && !IsInOrderOf(was, here);
            return Join(isOnlyMine ? Combine(was, here, there) : Combine(was, there, here));
        }

        // The first list with what the second one added and deleted.
        private static List<Layer> Combine(List<Layer> was, List<Layer> first, List<Layer> second)
        {
            first.RemoveAll(layer => Find(was, layer.Id) != null && Find(second, layer.Id) == null);
            // Each new one stays next to the one behind it.
            var next = 0;
            foreach (var layer in second)
            {
                var place = first.FindIndex(other => other.Id == layer.Id);
                if (place < 0 && Find(was, layer.Id) != null) continue;
                if (place < 0) first.Insert(place = next, layer);
                next = place + 1;
            }
            return first;
        }

        private static bool IsInOrderOf(List<Layer> was, List<Layer> layers)
        {
            var last = -1;
            foreach (var layer in layers)
            {
                var place = was.FindIndex(other => other.Id == layer.Id);
                if (place < 0) continue;
                if (place < last) return false;
                last = place;
            }
            return true;
        }

        private static Layer Find(List<Layer> layers, uint id) => layers.Find(layer => layer.Id == id);

        private sealed class Layer
        {
            internal uint Id;
            internal string Name;
        }

        private static uint NumberOf(SerializedProperty element) => unchecked((uint)element.FindPropertyRelative("uniqueID").longValue);

        private static string Join(List<Layer> layers)
        {
            var text = new StringBuilder();
            foreach (var layer in layers) text.Append(text.Length == 0 ? string.Empty : "\n").Append(layer.Id.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(layer.Name);
            return text.ToString();
        }

        // Unity's own Default, number 0, is always there.
        private static bool TrySplit(string text, out List<Layer> layers)
        {
            layers = new List<Layer>();
            var hasDefault = false;
            foreach (var line in text.Split('\n'))
            {
                var end = line.IndexOf(' ');
                if (end <= 0 || !uint.TryParse(line.Substring(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                    !TeamForgeTagManager.IsName(line.Substring(end + 1)) || layers.Exists(layer => layer.Id == id)) return false;
                hasDefault |= id == 0;
                layers.Add(new Layer { Id = id, Name = line.Substring(end + 1) });
            }
            return hasDefault;
        }
    }
}
