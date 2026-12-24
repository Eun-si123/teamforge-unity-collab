using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Which Materials a shared object is expected to show here (#1143): the
    // shared ones, or its own while this Project lacks an asset they name.
    public static partial class TeamForgeHierarchySyncService
    {
        private sealed class MaterialsWait
        {
            internal TeamForgeRendererMaterials Shared;
            // Null when what the object shows cannot be described.
            internal TeamForgeRendererMaterials Kept;
        }

        // Objects that keep their own Materials until the shared assets arrive.
        private static readonly Dictionary<string, MaterialsWait> MaterialsWaits =
            new Dictionary<string, MaterialsWait>(StringComparer.Ordinal);
        private static readonly HashSet<string> ReportedMissingMaterials = new HashSet<string>(StringComparer.Ordinal);
        private static bool _materialAssetsChanged;
        private static double _materialDragUntil;

        private static void InitializeMaterials()
        {
            EditorApplication.projectChanged += () => _materialAssetsChanged = MaterialsWaits.Count != 0;
            SceneView.duringSceneGui += _ => ObserveMaterialDrag(Event.current);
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
            _activeStateCheckScheduled = true;
        }

        private static void ForgetMaterialWaits()
        {
            MaterialsWaits.Clear();
            ReportedMissingMaterials.Clear();
        }

        private static TeamForgeRendererMaterials ExpectedMaterials(TeamForgeHierarchyState state, GameObject target)
        {
            if (state.Materials != null)
                return MaterialsWaits.TryGetValue(Key(state.SceneId, state.ObjectId), out var wait) &&
                    wait.Shared.SameAs(state.Materials) ? wait.Kept : state.Materials;
            // Nobody changed them yet: a primitive has the pipeline's default
            // and a placed Prefab what its asset assigns.
            if (!string.IsNullOrEmpty(state.PrimitiveTemplate)) return TeamForgeRendererMaterials.PipelineDefault();
            return state.PrefabPart || !string.IsNullOrEmpty(state.PrefabAssetGuid)
                ? TeamForgeRendererMaterials.OfPrefabSource(target) : null;
        }

        private static void WaitForMaterials(TeamForgeHierarchyState state, GameObject target)
        {
            TeamForgeRendererMaterials.TryCapture(target, out var kept);
            MaterialsWaits[Key(state.SceneId, state.ObjectId)] = new MaterialsWait { Shared = state.Materials, Kept = kept };
            // Many objects can wait for one asset; say it once.
            if (!ReportedMissingMaterials.Add(state.Materials.FirstMissing() ?? string.Empty)) return;
            var message = $"'{state.Name}' uses a Material your Project does not have yet. It keeps its current look here " +
                "and changes when that asset arrives.";
            SetStatus(message);
            TeamForgeDiagnostics.Warning(message);
        }

        // Runs each Editor tick while connected and between Hierarchy operations.
        private static void TickMaterials()
        {
            if (_materialDragUntil != 0 && !MaterialDragActive) EndMaterialDrag();
            if (!_materialAssetsChanged) return;
            _materialAssetsChanged = false;
            foreach (var pair in new List<KeyValuePair<string, MaterialsWait>>(MaterialsWaits))
            {
                if (!Authoritative.TryPeekByKey(pair.Key, out var state) || state.Materials == null ||
                    !pair.Value.Shared.SameAs(state.Materials))
                {
                    MaterialsWaits.Remove(pair.Key);
                    continue;
                }
                ITeamForgeComponentValues shared = state.Materials, kept = pair.Value.Kept;
                if (!shared.CanApply || !LocalObjectByKey.TryGetValue(pair.Key, out var target) || target == null) continue;
                var component = shared.FindOn(target);
                MaterialsWaits.Remove(pair.Key);
                // A Material chosen here meanwhile is a newer edit; the next scan shares it.
                if (component == null || (kept != null && !Shows(component, kept))) continue;
                _suppressLocalChanges = true;
                try
                {
                    using (TeamForgeRemoteApplyScope.Enter()) ApplyComponentValues(component, shared);
                }
                finally { _suppressLocalChanges = false; }
            }
        }
    }
}
