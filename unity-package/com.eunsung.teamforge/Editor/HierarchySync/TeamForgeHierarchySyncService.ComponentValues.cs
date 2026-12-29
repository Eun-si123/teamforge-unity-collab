using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values a Hierarchy row carries for a Light, a Camera, a
    // Renderer's Materials, a Rigidbody or an Audio Source (#1143): captured in
    // the scan and the seed, sent with a new Light or Camera and as set_light,
    // set_materials and so on, and applied from a teammate's change.
    public static partial class TeamForgeHierarchySyncService
    {
        // A new kind of Component is one more of these.
        private sealed class ComponentValueType
        {
            internal string Kind;
            internal Func<bool> EditAvailable;
            internal Func<TeamForgeHierarchyState, ITeamForgeComponentValues> OnRow;
            // What an object shows now; null when this build cannot describe
            // it, which is never an edit.
            internal Func<GameObject, ITeamForgeComponentValues> Read;
            // True when an object whose row has no values can still gain them.
            internal bool AnyRow;
            // That the object has no such Component. Set only for one a
            // teammate can add and remove.
            internal ITeamForgeComponentValues Absent;

            // All but Materials go with the other Components, which leave nothing of one
            // out and take several. Only one that an earlier version put into the row
            // stays there.
            internal bool IsFor(TeamForgeHierarchyState shared) => EditAvailable() &&
                (this == MaterialsType || !TeamForgeConnectionService.ComponentEditsAvailable || (shared != null && OnRow(shared) != null));
        }

        private static readonly ComponentValueType MaterialsType = new ComponentValueType
        {
            Kind = "set_materials", OnRow = row => row.Materials, AnyRow = true,
            Read = target => TeamForgeRendererMaterials.TryCapture(target, out var values) ? values : null,
            EditAvailable = () => TeamForgeConnectionService.RendererMaterialsAvailable,
        };

        // A fixed table, apart from the service's own fields, which hold its
        // state and are cleared between tests.
        private static class ComponentValueTypes
        {
            internal static readonly ComponentValueType Light = new ComponentValueType { Kind = "set_light", OnRow = row => row.Light,
                Read = target => TeamForgeLightSettings.TryCapture(target, out var values) ? values : null,
                EditAvailable = () => TeamForgeConnectionService.LightEditAvailable };
            internal static readonly ComponentValueType Camera = new ComponentValueType { Kind = "set_camera", OnRow = row => row.Camera,
                Read = target => TeamForgeCameraSettings.TryCapture(target, out var values) ? values : null,
                EditAvailable = () => TeamForgeConnectionService.CameraAvailable };
            internal static readonly ComponentValueType Rigidbody = new ComponentValueType { Kind = "set_rigidbody", OnRow = row => row.Rigidbody, AnyRow = true,
                Read = TeamForgeRigidbodyValues.Read, Absent = TeamForgeRigidbodyValues.Absent,
                EditAvailable = () => TeamForgeConnectionService.RigidbodyAvailable };
            internal static readonly ComponentValueType AudioSource = new ComponentValueType { Kind = "set_audio_source", OnRow = row => row.AudioSource, AnyRow = true,
                Read = TeamForgeAudioSourceValues.Read, Absent = TeamForgeAudioSourceValues.Absent,
                EditAvailable = () => TeamForgeConnectionService.AudioSourceAvailable };

            // In the order a scan sends them.
            internal static readonly ComponentValueType[] All =
            {
                Light,
                Camera,
                MaterialsType,
                Rigidbody,
                AudioSource,
            };
        }

        private static ComponentValueType ComponentValueTypeOf(string kind) =>
            Array.Find(ComponentValueTypes.All, type => type.Kind == kind);

        private static bool AnyComponentValueEditAvailable => Array.Exists(ComponentValueTypes.All, type => type.EditAvailable());

        private static bool AnyComponentCanBeAdded =>
            Array.Exists(ComponentValueTypes.All, type => type.Absent != null && type.EditAvailable());

        // A Light made in this Session needs Light creation; a Light saved in
        // the Scene shares its values with Light editing. Other Components
        // need one capability for both.
        private static void CaptureComponentValues(TeamForgeHierarchyState state, GameObject gameObject, TeamForgeHierarchyState shared)
        {
            var isInRow = !TeamForgeConnectionService.ComponentEditsAvailable || shared?.Light != null;
            if ((TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)
                    ? TeamForgeConnectionService.LightCreateAvailable
                    : TeamForgeConnectionService.LightEditAvailable) && isInRow &&
                TeamForgeLightSettings.TryCapture(gameObject, out var light)) state.Light = light;
            if (ComponentValueTypes.Camera.IsFor(shared) &&
                TeamForgeCameraSettings.TryCapture(gameObject, out var camera)) state.Camera = camera;
            if (TeamForgeConnectionService.RendererMaterialsAvailable &&
                TeamForgeRendererMaterials.TryCapture(gameObject, out var materials)) state.Materials = materials;
            if (ComponentValueTypes.Rigidbody.IsFor(shared)) state.Rigidbody = TeamForgeRigidbodyValues.Read(gameObject);
            if (ComponentValueTypes.AudioSource.IsFor(shared)) state.AudioSource = TeamForgeAudioSourceValues.Read(gameObject);
        }

        // A Component that every Editor can build with the same values: a Light
        // from Unity's Light menu, a Camera with its Audio Listener, a
        // Rigidbody or an Audio Source.
        private static bool IsSharedComponentValuePart(Component component) =>
            (TeamForgeConnectionService.LightCreateAvailable && TeamForgeLightSettings.IsLightPart(component)) ||
            (TeamForgeConnectionService.CameraAvailable && TeamForgeCameraSettings.IsCameraPart(component)) ||
            IsAddableComponent(component);

        // One a teammate can add to any shared object. The object is shared
        // first, and the Component follows as its first change.
        internal static bool IsAddableComponent(Component component)
        {
            if (component == null) return false;
            if (TeamForgeConnectionService.ComponentEditsAvailable && TeamForgeComponentProperties.IsShareable(component)) return true;
            foreach (var type in ComponentValueTypes.All)
                if (type.Absent != null && type.EditAvailable() && type.Absent.FindOn(component.gameObject) == component)
                    return type.Read(component.gameObject) != null;
            return false;
        }

        // A plain new Light or Camera travels with its values.
        private static void AddComponentValues(string kind, TeamForgeHierarchyState current, HierarchyOperationMessage message)
        {
            if (kind == "create_object")
            {
                if (TeamForgeConnectionService.LightCreateAvailable) (current.Light as ITeamForgeComponentValues)?.WriteTo(message);
                if (TeamForgeConnectionService.CameraAvailable) (current.Camera as ITeamForgeComponentValues)?.WriteTo(message);
            }
            else if (ComponentValueTypeOf(kind) is { } type && type.EditAvailable()) type.OnRow(current)?.WriteTo(message);
        }

        // The edit that would bring this object to the shared values, or null
        // when it shows them.
        private static string ComponentValueEditKind(TeamForgeHierarchyState state, GameObject target)
        {
            foreach (var type in ComponentValueTypes.All)
            {
                if (!type.IsFor(state) || (type == MaterialsType && MaterialDragActive)) continue;
                var expected = ExpectedValues(type, state, target);
                if (expected != null && type.Read(target) is { } current && !expected.SameAs(current)) return type.Kind;
            }
            return null;
        }

        // The scan's own rule for the shared row an Inspector edit compares with.
        private delegate bool InspectorStateLookup(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared);

        // Sends the first local change to shared Component values.
        private static bool TrySendComponentValueEdit(List<TeamForgeHierarchyState> current,
            Dictionary<string, GameObject> currentObjects, InspectorStateLookup tryGetInspectorState, Func<HierarchyOperationMessage, bool> sendWithMore)
        {
            // Like the other Components, these wait until an animation preview ends.
            if (TeamForgeAnimationPreview.IsOn) return false;
            string kind = null;
            foreach (var currentState in current)
            {
                foreach (var type in ComponentValueTypes.All)
                {
                    var values = type.EditAvailable() ? type.OnRow(currentState) : null;
                    if (values == null || (kind != null && kind != type.Kind) || (type == MaterialsType && MaterialDragActive) ||
                        !tryGetInspectorState(currentState, out var previousState) ||
                        !currentObjects.TryGetValue(Key(currentState.SceneId, currentState.ObjectId), out var target)) continue;
                    var expected = ExpectedValues(type, previousState, target);
                    if (expected == null || values.SameAs(expected)) continue;
                    if (!ValidateEditableTarget(currentObjects, currentState, false, out var editError))
                    {
                        if (kind == null) RevertRefusedEdit(type.Kind, editError, currentState.SceneId, currentState.ObjectId);
                        return true;
                    }
                    if (!sendWithMore(CreateOperation(type.Kind, currentState, previousState))) return true;
                    kind = type.Kind;
                }
            }
            return kind != null;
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
            // HoldForPreview has it for later.
            if (exists && TeamForgeAnimationPreview.IsOn) return;
            var key = Key(state.SceneId, state.ObjectId);
            var prior = exists && !_reconcilingCleanReopenedScene &&
                (Authoritative.TryPeekByKey(key, out var known) || LastShared.Rows.TryGetValue(key, out known)) ? known : null;
            ApplySharedValuesOver(prior, state, target, exists, true);
        }

        // `prior` is the row this object showed before, or null.
        private static void ApplySharedValuesOver(TeamForgeHierarchyState prior, TeamForgeHierarchyState state, GameObject target,
            bool exists, bool lookBeforeReload)
        {
            var key = Key(state.SceneId, state.ObjectId);
            foreach (var type in ComponentValueTypes.All)
            {
                if (!type.IsFor(state)) continue;
                var values = type.OnRow(state);
                var before = prior ?? (exists && lookBeforeReload ? RowBeforeReload(key, type) : null);
                if (values == null)
                {
                    if (exists && before == null) RememberUnreportedValues(type, state, target);
                    continue;
                }
                if (type.Absent == null && values.FindOn(target) == null) continue;
                var current = type.Read(target);
                if (current != null && values.SameAs(current)) continue;
                var shown = before == null ? null : ExpectedValues(type, before, target);
                if (shown != null && (current == null || !shown.SameAs(current))) continue;
                if (values.FirstMissing() is { } missing) WaitForAsset(type, state, current, missing);
                else ApplyComponentValues(target, values);
            }
        }

        // Puts back what the object showed before a local change the Server refused.
        private static bool TryRestoreComponentValues(string kind, TeamForgeHierarchyState state, GameObject target)
        {
            var type = ComponentValueTypeOf(kind);
            var expected = ExpectedValues(type, state, target);
            if (expected == null || expected.FirstMissing() != null) return false;
            // Never delete a Component someone just added: it stays, only here.
            if (expected == type.Absent)
            {
                KeepValues(type, state, type.Read(target));
                return true;
            }
            if (type.Absent == null && expected.FindOn(target) == null) return false;
            ApplyComponentValues(target, expected);
            return true;
        }

        private static void ApplyComponentValues(GameObject target, ITeamForgeComponentValues values)
        {
            var component = values.FindOn(target);
            if (component != null) Undo.ClearUndo(component);
            values.ApplyTo(target);
            component = values.FindOn(target);
            if (component != null && PrefabUtility.IsPartOfPrefabInstance(component))
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            EditorSceneManager.MarkSceneDirty(target.scene);
        }
    }
}
