using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // What a shared object is expected to show here while nobody in this
    // Editor has changed it (#1143). Usually the shared values, but an asset
    // they name can be missing, and a row can say nothing yet.
    public static partial class TeamForgeHierarchySyncService
    {
        // Values an object keeps here although its row says something else, or
        // nothing. It holds only while the row still says the same.
        private sealed class KeptValues
        {
            internal ComponentValueType Type;
            internal string RowKey;
            internal ITeamForgeComponentValues Shared;
            // Null when what the object shows cannot be described.
            internal ITeamForgeComponentValues Kept;
            // Applied once the asset the shared values name arrives.
            internal bool AwaitsAsset;
        }

        private static readonly Dictionary<string, KeptValues> KeptValuesByKey = new Dictionary<string, KeptValues>(StringComparer.Ordinal);
        private static readonly HashSet<string> ReportedMissingAssets = new HashSet<string>(StringComparer.Ordinal);
        private static bool _projectAssetsChanged;
        private static double _materialDragUntil;

        private static void InitializeComponentValues()
        {
            EditorApplication.projectChanged += () => _projectAssetsChanged = true;
            SceneView.duringSceneGui += _ => ObserveMaterialDrag(Event.current);
        }

        private static void KeepValues(ComponentValueType type, TeamForgeHierarchyState state, ITeamForgeComponentValues kept, bool awaitsAsset = false)
        {
            var rowKey = Key(state.SceneId, state.ObjectId);
            KeptValuesByKey[type.Kind + ":" + rowKey] = new KeptValues
                { Type = type, RowKey = rowKey, Shared = type.OnRow(state), Kept = kept, AwaitsAsset = awaitsAsset };
        }

        private static void ForgetExpectedValues()
        {
            KeptValuesByKey.Clear();
            ReportedMissingAssets.Clear();
        }

        private static ITeamForgeComponentValues ExpectedValues(ComponentValueType type, TeamForgeHierarchyState state, GameObject target)
        {
            var shared = type.OnRow(state);
            if (KeptValuesByKey.Count != 0 &&
                KeptValuesByKey.TryGetValue(type.Kind + ":" + Key(state.SceneId, state.ObjectId), out var local) &&
                (local.Shared == null ? shared == null : local.Shared.SameAs(shared))) return local.Kept;
            return shared ?? (type.AnyRow ? OriginalValues(type, state, target) : null);
        }

        // Before anyone changes them, a primitive has what its template builds
        // and a placed Prefab what its asset has.
        private static ITeamForgeComponentValues OriginalValues(ComponentValueType type, TeamForgeHierarchyState state, GameObject target)
        {
            if (type == MaterialsType && !string.IsNullOrEmpty(state.PrimitiveTemplate)) return TeamForgeRendererMaterials.PipelineDefault();
            if (!state.PrefabPart && string.IsNullOrEmpty(state.PrefabAssetGuid)) return type.Absent;
            var source = PrefabUtility.GetCorrespondingObjectFromSource(target);
            return source == null ? type.Absent : type.Read(source);
        }

        // The Editor that first shared this Scene could not report such values,
        // or it was too large for them. What is here then counts as unchanged:
        // it is shared once someone changes it, not taken for an edit now.
        private static void RememberUnreportedValues(ComponentValueType type, TeamForgeHierarchyState state, GameObject target)
        {
            if (!type.AnyRow || !(type.Read(target) is { } current)) return;
            if (OriginalValues(type, state, target) is { } original && original.SameAs(current)) return;
            // They go with a Renderer that is still to be sent itself.
            if (type == MaterialsType && TeamForgeConnectionService.ComponentEditsAvailable && TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId) &&
                target.TryGetComponent<Renderer>(out var renderer) && !IsBuiltByCreation(state, renderer) && !HasWhole(state, renderer)) return;
            KeepValues(type, state, current);
        }

        private static void WaitForAsset(ComponentValueType type, TeamForgeHierarchyState state, ITeamForgeComponentValues kept, string missing)
        {
            KeepValues(type, state, kept, awaitsAsset: true);
            // Many objects can wait for one asset; say it once.
            if (!ReportedMissingAssets.Add(missing)) return;
            var message = $"'{state.Name}' uses {(type == MaterialsType ? "a Material" : "an asset")} your Project does not have yet. " +
                "It stays as it is here and changes when that asset arrives.";
            var korean = $"'{state.Name}'이(가) 쓰는 {(type == MaterialsType ? "Material" : "에셋")}이(가) 내 Project에 아직 없어요. " +
                "지금은 그대로 두고, 그 에셋이 도착하면 바꿔요.";
            SetStatus(message, korean);
            TeamForgeDiagnostics.Warning(TeamForgeEditorLanguage.T(message, korean));
        }

        // Runs each Editor tick while connected and between Hierarchy operations.
        private static void TickExpectedValues()
        {
            if (_materialDragUntil != 0 && !MaterialDragActive) EndMaterialDrag();
            if (!_projectAssetsChanged) return;
            _projectAssetsChanged = false;
            foreach (var pair in new List<KeyValuePair<string, KeptValues>>(KeptValuesByKey))
            {
                var wait = pair.Value;
                if (!wait.AwaitsAsset) continue;
                if (!Authoritative.TryPeekByKey(wait.RowKey, out var state) || !wait.Shared.SameAs(wait.Type.OnRow(state)))
                {
                    KeptValuesByKey.Remove(pair.Key);
                    continue;
                }
                if (wait.Shared.FirstMissing() != null || !LocalObjectByKey.TryGetValue(wait.RowKey, out var target) || target == null) continue;
                KeptValuesByKey.Remove(pair.Key);
                // Something chosen here meanwhile is a newer edit; the next scan shares it.
                if (wait.Kept != null && !wait.Kept.SameAs(wait.Type.Read(target))) continue;
                if (wait.Type.Absent == null && wait.Shared.FindOn(target) == null) continue;
                _suppressLocalChanges = true;
                try
                {
                    using (TeamForgeRemoteApplyScope.Enter()) ApplyComponentValues(target, wait.Shared);
                }
                finally { _suppressLocalChanges = false; }
            }
        }

        // Dragging a Material over the Scene view assigns it to each object
        // under the pointer as a preview. Only the drop is an edit.
        private static bool MaterialDragActive => _materialDragUntil > EditorApplication.timeSinceStartup;

        private static void ObserveMaterialDrag(Event current)
        {
            if (current == null) return;
            if (current.rawType == EventType.DragUpdated)
            {
                if (Array.Exists(DragAndDrop.objectReferences, dragged => dragged is Material))
                    _materialDragUntil = EditorApplication.timeSinceStartup + 2;
            }
            else if (current.rawType == EventType.DragPerform || current.rawType == EventType.DragExited) EndMaterialDrag();
        }

        private static void EndMaterialDrag()
        {
            if (_materialDragUntil == 0) return;
            _materialDragUntil = 0;
            _comparesAllObjects = true;
        }
    }
}
