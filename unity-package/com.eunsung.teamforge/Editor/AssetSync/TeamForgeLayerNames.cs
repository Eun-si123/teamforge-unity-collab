using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The names of the user Layers and the Rendering Layers, and with them the Sorting Layers. Objects have only
    // the number of theirs, so a teammate needs the name too (#1143). They are shared like the values of
    // an asset. No Project has an asset with this reference: an older Editor
    // takes it for one that is not there yet, and does nothing.
    internal static class TeamForgeLayerNames
    {
        internal const string Reference = "7eaf0e9e1a9e4a3e8d10000000001143:1";
        private const string Layers = "layers", RenderingLayers = "m_RenderingLayers";

        private static Object _tagManager;
        // The last name the Session gave each. Only such a name is replaced by another one.
        private static readonly Dictionary<string, string> FromSession = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);

        internal static Object Asset
        {
            get
            {
                if (_tagManager == null)
                    foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(TeamForgeTagManager.AssetPath)) _tagManager = asset;
                return _tagManager;
            }
        }

        internal static bool Is(Object asset) => asset is not null && ReferenceEquals(asset, _tagManager);

        internal static void Clear()
        {
            FromSession.Clear();
            Notices.Clear();
        }

        internal static string PathOf(int layer, bool isRendering = false) =>
            (isRendering ? RenderingLayers : Layers) + ".Array.data[" + layer.ToString(CultureInfo.InvariantCulture) + "]";

        // Unity's own cannot be renamed.
        private static bool IsUser(int layer, bool isRendering) => layer >= (isRendering ? 1 : 6) && layer <= 31 || layer == 3;

        private static string NameOf(int layer, bool isRendering) => isRendering ? RenderingLayerMask.RenderingLayerToName(layer) : LayerMask.LayerToName(layer);

        internal static Dictionary<string, TeamForgePropertyValue> Read()
        {
            var values = new Dictionary<string, TeamForgePropertyValue>(StringComparer.Ordinal);
            foreach (var isRendering in new[] { false, true })
                for (var layer = 0; layer < (isRendering ? RenderingLayerMask.GetRenderingLayerCount() : 32); layer++)
                    if (IsUser(layer, isRendering) && NameOf(layer, isRendering) is { Length: > 0 } name && TeamForgeTagManager.IsName(name))
                        values[PathOf(layer, isRendering)] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, name);
            if (Asset is { } tagManager)
                using (var serialized = new SerializedObject(tagManager)) TeamForgeSortingLayers.Read(serialized, values);
            return values;
        }

        // Fills an empty Layer. One with a name of this Project's own keeps it.
        internal static Dictionary<string, string> Write(Object tagManager, IReadOnlyList<TeamForgeComponentValueDto> values)
        {
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            var isOrderNew = false;
            using (var serialized = new SerializedObject(tagManager))
            {
                foreach (var value in values)
                {
                    if (value.path == TeamForgeSortingLayers.Path)
                    {
                        isOrderNew = TeamForgeSortingLayers.TryWrite(serialized, value);
                        if (!isOrderNew) refused[value.path] = "is not a list of Sorting Layers";
                        continue;
                    }
                    var isRendering = value.path.StartsWith(RenderingLayers, StringComparison.Ordinal);
                    var layer = 31;
                    while (layer >= 0 && !(IsUser(layer, isRendering) && PathOf(layer, isRendering) == value.path)) layer--;
                    var isName = layer >= 0 && value.kind == TeamForgeComponentEdits.Text && TeamForgeTagManager.IsName(value.value);
                    // There are as many Rendering Layers as someone added.
                    if (isName && isRendering && serialized.FindProperty(RenderingLayers) is { } list)
                        while (list.arraySize <= layer)
                        {
                            list.arraySize++;
                            list.GetArrayElementAtIndex(list.arraySize - 1).stringValue = string.Empty;
                        }
                    var property = isName ? serialized.FindProperty(value.path) : null;
                    if (property == null)
                    {
                        refused[value.path] = "is not the name of a Layer";
                        continue;
                    }
                    var own = property.stringValue;
                    if (own.Length != 0 && !(FromSession.TryGetValue(value.path, out var given) && given == own))
                    {
                        refused[value.path] = "has another name here";
                        if (Notices.Add(value.path + value.value))
                            TeamForgeTeammateNews.Tell($"{(isRendering ? "Rendering Layer" : "Layer")} {layer} is '{own}' in your Project, but a teammate named it '{value.value}'. " +
                                "Agree on one name in Project Settings > Tags and Layers, or objects on it work differently for each of you.",
                                $"{(isRendering ? "Rendering Layer" : "Layer")} {layer}이(가) 내 Project에서는 '{own}'인데 팀원은 '{value.value}'(으)로 정했어요. " +
                                "Project Settings > Tags and Layers에서 한 이름으로 맞춰 주세요. 다르면 이 Layer의 오브젝트가 서로 다르게 동작해요.");
                        continue;
                    }
                    property.stringValue = value.value;
                    TeamForgeTagManager.TellChanged($"{(isRendering ? "Rendering Layer" : "Layer")} {layer} is now named '{value.value}' in this Project, because a teammate named it.");
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            if (isOrderNew) TeamForgeSortingLayers.ShowOrder();
            return refused;
        }

        internal static void NoteShared(IEnumerable<TeamForgeComponentValueDto> values)
        {
            foreach (var value in values) FromSession[value.path] = value.value;
        }
    }
}
