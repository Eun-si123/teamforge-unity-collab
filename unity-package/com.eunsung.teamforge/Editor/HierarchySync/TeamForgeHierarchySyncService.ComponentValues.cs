using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values a Hierarchy row carries for a Light or a Camera
    // (#1143): captured in the scan and the seed, sent with a new object and as
    // set_light or set_camera, built on a teammate's new object, and applied
    // from a teammate's change.
    public static partial class TeamForgeHierarchySyncService
    {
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
        }

        // The edit that would bring this object's Light or Camera to the
        // shared values, or null when it shows them.
        private static string ComponentValueEditKind(TeamForgeHierarchyState state, GameObject target)
        {
            if (TeamForgeConnectionService.LightEditAvailable && state.Light != null &&
                target.TryGetComponent<Light>(out var light) && !state.Light.Matches(light)) return "set_light";
            if (TeamForgeConnectionService.CameraAvailable && state.Camera != null &&
                target.TryGetComponent<Camera>(out var camera) && !state.Camera.Matches(camera)) return "set_camera";
            return null;
        }

        // The scan's own rule for the shared row an Inspector edit compares with.
        private delegate bool InspectorStateLookup(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared);

        // Sends the first local change to shared Light or Camera values.
        private static bool TrySendComponentValueEdit(List<TeamForgeHierarchyState> current,
            Dictionary<string, GameObject> currentObjects, InspectorStateLookup tryGetInspectorState)
        {
            foreach (var currentState in current)
            {
                if (!tryGetInspectorState(currentState, out var previousState)) continue;
                var kind =
                    TeamForgeConnectionService.LightEditAvailable && currentState.Light != null &&
                    previousState.Light != null && !currentState.Light.SameAs(previousState.Light) ? "set_light"
                    : TeamForgeConnectionService.CameraAvailable && currentState.Camera != null &&
                      previousState.Camera != null && !currentState.Camera.SameAs(previousState.Camera) ? "set_camera"
                    : null;
                if (kind == null) continue;
                if (!ValidateEditableTarget(currentObjects, currentState, false, out var editError))
                {
                    RevertUnsafeLocalChange(editError, currentState.SceneId, currentState.ObjectId);
                    return true;
                }
                SendOperation(CreateOperation(kind, currentState, previousState));
                return true;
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
            if (TeamForgeConnectionService.LightEditAvailable && state.Light != null &&
                target.TryGetComponent<Light>(out var light) && !state.Light.Matches(light) &&
                (prior?.Light == null || prior.Light.Matches(light)))
                ApplyComponentValues(light, () => state.Light.Apply(light));
            if (TeamForgeConnectionService.CameraAvailable && state.Camera != null &&
                target.TryGetComponent<Camera>(out var camera) && !state.Camera.Matches(camera) &&
                (prior?.Camera == null || prior.Camera.Matches(camera)))
                ApplyComponentValues(camera, () => state.Camera.Apply(camera));
        }

        // Puts back the shared values after the Server refused a local change.
        private static bool TryRestoreComponentValues(string kind, TeamForgeHierarchyState state, GameObject target)
        {
            if (kind == "set_light" && state.Light != null && target.TryGetComponent<Light>(out var light))
            {
                ApplyComponentValues(light, () => state.Light.Apply(light));
                return true;
            }
            if (kind == "set_camera" && state.Camera != null && target.TryGetComponent<Camera>(out var camera))
            {
                ApplyComponentValues(camera, () => state.Camera.Apply(camera));
                return true;
            }
            return false;
        }

        private static void ApplyComponentValues(Component component, System.Action apply)
        {
            Undo.ClearUndo(component);
            apply();
            if (PrefabUtility.IsPartOfPrefabInstance(component))
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
        }
    }
}
