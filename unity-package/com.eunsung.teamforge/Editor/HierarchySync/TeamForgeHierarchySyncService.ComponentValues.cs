using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values a Hierarchy row carries for a Light, a Camera or a
    // Renderer's Materials (#1143): captured in the scan and the seed, sent
    // with a new object and as set_light, set_camera or set_materials, built on
    // a teammate's new object, and applied from a teammate's change.
    public static partial class TeamForgeHierarchySyncService
    {
        private sealed class ComponentValueType
        {
            internal string Kind;
            internal Func<bool> EditAvailable;
            internal Func<TeamForgeHierarchyState, ITeamForgeComponentValues> OnRow;
        }

        private const string MaterialsKind = "set_materials";

        // A fixed table, apart from the service's own fields, which hold its
        // state and are cleared between tests.
        private static class ComponentValueTypes
        {
            // In the order a scan sends them.
            internal static readonly ComponentValueType[] All =
            {
                new ComponentValueType { Kind = "set_light", OnRow = row => row.Light,
                    EditAvailable = () => TeamForgeConnectionService.LightEditAvailable },
                new ComponentValueType { Kind = "set_camera", OnRow = row => row.Camera,
                    EditAvailable = () => TeamForgeConnectionService.CameraAvailable },
                new ComponentValueType { Kind = MaterialsKind, OnRow = row => row.Materials,
                    EditAvailable = () => TeamForgeConnectionService.RendererMaterialsAvailable },
            };
        }

        private static ComponentValueType ComponentValueTypeOf(string kind) =>
            Array.Find(ComponentValueTypes.All, type => type.Kind == kind);

        private static bool AnyComponentValueEditAvailable => Array.Exists(ComponentValueTypes.All, type => type.EditAvailable());

        // What this Editor's object shows while nobody here has changed it.
        private static ITeamForgeComponentValues ExpectedValues(ComponentValueType type, TeamForgeHierarchyState state, GameObject target) =>
            type.Kind == MaterialsKind ? ExpectedMaterials(state, target) : type.OnRow(state);

        // A Light made in this Session needs Light creation; a Light saved in
        // the Scene shares its values with Light editing. Cameras need one
        // capability for both.
        private static void CaptureComponentValues(TeamForgeHierarchyState state, GameObject gameObject)
        {
            if ((TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)
                    ? TeamForgeConnectionService.LightCreateAvailable
                    : TeamForgeConnectionService.LightEditAvailable) &&
                TeamForgeLightSettings.TryCapture(gameObject, out var light)) state.Light = light;
            if (TeamForgeConnectionService.CameraAvailable &&
                TeamForgeCameraSettings.TryCapture(gameObject, out var camera)) state.Camera = camera;
            if (TeamForgeConnectionService.RendererMaterialsAvailable &&
                TeamForgeRendererMaterials.TryCapture(gameObject, out var materials)) state.Materials = materials;
        }

        // A Light from Unity's Light menu, or a Camera with its Audio Listener,
        // that every Editor can build with the same values.
        private static bool IsSharedComponentValuePart(Component component) =>
            (TeamForgeConnectionService.LightCreateAvailable && TeamForgeLightSettings.IsLightPart(component)) ||
            (TeamForgeConnectionService.CameraAvailable && TeamForgeCameraSettings.IsCameraPart(component));

        private static void AddComponentValues(string kind, TeamForgeHierarchyState current, HierarchyOperationMessage message)
        {
            if (current.Light != null && ((kind == "create_object" && TeamForgeConnectionService.LightCreateAvailable) ||
                                          (kind == "set_light" && TeamForgeConnectionService.LightEditAvailable)))
            {
                message.hasLight = true;
                message.light = current.Light.ToDto();
            }
            if (current.Camera != null && (kind == "create_object" || kind == "set_camera") &&
                TeamForgeConnectionService.CameraAvailable)
            {
                message.hasCamera = true;
                message.camera = current.Camera.ToDto();
            }
            if (current.Materials != null && kind == MaterialsKind && TeamForgeConnectionService.RendererMaterialsAvailable)
            {
                message.hasMaterials = true;
                message.materials = current.Materials.ToSlots();
            }
        }

        private static bool Shows(Component component, ITeamForgeComponentValues values) =>
            values.Read(component) is { } current && values.SameAs(current);

        // The edit that would bring this object's Light, Camera or Materials
        // to the shared values, or null when it shows them.
        private static string ComponentValueEditKind(TeamForgeHierarchyState state, GameObject target)
        {
            foreach (var type in ComponentValueTypes.All)
            {
                if (!type.EditAvailable() || (type.Kind == MaterialsKind && MaterialDragActive)) continue;
                var expected = ExpectedValues(type, state, target);
                var component = expected?.FindOn(target);
                if (component != null && expected.Read(component) is { } current && !expected.SameAs(current)) return type.Kind;
            }
            return null;
        }

        // The scan's own rule for the shared row an Inspector edit compares with.
        private delegate bool InspectorStateLookup(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared);

        // Sends the first local change to shared Component values.
        private static bool TrySendComponentValueEdit(List<TeamForgeHierarchyState> current,
            Dictionary<string, GameObject> currentObjects, InspectorStateLookup tryGetInspectorState)
        {
            foreach (var currentState in current)
            {
                foreach (var type in ComponentValueTypes.All)
                {
                    var values = type.EditAvailable() ? type.OnRow(currentState) : null;
                    if (values == null || (type.Kind == MaterialsKind && MaterialDragActive) ||
                        !tryGetInspectorState(currentState, out var previousState) ||
                        !currentObjects.TryGetValue(Key(currentState.SceneId, currentState.ObjectId), out var target)) continue;
                    var expected = ExpectedValues(type, previousState, target);
                    if (expected == null || values.SameAs(expected)) continue;
                    if (!ValidateEditableTarget(currentObjects, currentState, false, out var editError))
                    {
                        RevertUnsafeLocalChange(editError, currentState.SceneId, currentState.ObjectId);
                        return true;
                    }
                    SendOperation(CreateOperation(type.Kind, currentState, previousState));
                    return true;
                }
            }
            return false;
        }

        // Builds a teammate's new Light or Camera; false when the row has neither.
        private static bool BuildComponentValues(TeamForgeHierarchyState state, GameObject target)
        {
            if (state.Light != null) state.Light.Apply(target.AddComponent<Light>());
            if (state.Camera != null)
            {
                state.Camera.Apply(target.AddComponent<Camera>());
                if (state.Camera.AudioListener) target.AddComponent<AudioListener>();
            }
            return state.Light != null || state.Camera != null;
        }

        // A teammate's values replace this Editor's only where it has no unsent
        // change of its own: the component still shows the last shared values.
        // An unsent change stays, and the next scan shares it. A Scene reopened
        // clean shows its saved file, which can be older than the shared values,
        // so it takes them.
        private static void ApplySharedComponentValues(TeamForgeHierarchyState state, GameObject target, bool exists)
        {
            var prior = exists && !_reconcilingCleanReopenedScene &&
                Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var known) ? known : null;
            foreach (var type in ComponentValueTypes.All)
            {
                var values = type.EditAvailable() ? type.OnRow(state) : null;
                var component = values?.FindOn(target);
                if (component == null || Shows(component, values)) continue;
                var shown = prior == null ? null : ExpectedValues(type, prior, target);
                if (shown != null && !Shows(component, shown)) continue;
                if (values.CanApply) ApplyComponentValues(component, values);
                else WaitForMaterials(state, target);
            }
        }

        // Puts back what the object showed before a local change the Server refused.
        private static bool TryRestoreComponentValues(string kind, TeamForgeHierarchyState state, GameObject target)
        {
            var expected = ExpectedValues(ComponentValueTypeOf(kind), state, target);
            var component = expected?.FindOn(target);
            if (component == null || !expected.CanApply) return false;
            ApplyComponentValues(component, expected);
            return true;
        }

        private static void ApplyComponentValues(Component component, ITeamForgeComponentValues values)
        {
            Undo.ClearUndo(component);
            values.ApplyTo(component);
            if (PrefabUtility.IsPartOfPrefabInstance(component))
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
        }
    }
}
