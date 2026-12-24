using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Shares Inspector values of any Component on a shared object, the user's
    // own scripts included (#1143). Unlike the typed values, these are not part
    // of the scan: Unity says which Component changed, only its changed values
    // are sent, and several objects can be on their way at once. A refused edit
    // stays in this Scene; nothing is undone.
    public static partial class TeamForgeHierarchySyncService
    {
        private const int MaximumEditsInFlight = 8;
        private const double EditIntervalSeconds = 0.05;
        private const double SameObjectIntervalSeconds = 0.1;
        private const double RetrySeconds = 0.5;
        private const double TickBudgetSeconds = 0.004;

        // Its state, cleared as one.
        private static class ComponentEdits
        {
            internal static readonly TeamForgeComponentEditTracker Tracker =
                new TeamForgeComponentEditTracker(SharedIdOf, SharedObject);
            // By request; one at a time for each object.
            internal static readonly Dictionary<string, (string Key, List<TeamForgeComponentEditTracker.Edit> Edits)> InFlight =
                new Dictionary<string, (string, List<TeamForgeComponentEditTracker.Edit>)>(StringComparer.Ordinal);
            internal static readonly Dictionary<string, double> NotBefore = new Dictionary<string, double>(StringComparer.Ordinal);
            // Rows whose values this Scene may not show yet, and those that
            // need something it does not have.
            internal static readonly HashSet<string> ToApply = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly HashSet<string> Waiting = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly Queue<GameObject> ToObserve = new Queue<GameObject>();
            internal static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
            internal static double NextSend;

            internal static void Clear()
            {
                Tracker.Clear();
                InFlight.Clear();
                NotBefore.Clear();
                ToApply.Clear();
                Waiting.Clear();
                ToObserve.Clear();
                Notices.Clear();
                NextSend = 0;
            }
        }

        private static bool TracksComponentEdits => _wasConnected && TeamForgeConnectionService.ComponentEditsAvailable &&
            !EditorApplication.isPlayingOrWillChangePlaymode;

        private static void InitializeComponentEdits()
        {
            ObjectChangeEvents.changesPublished += NoteComponentChanges;
            Selection.selectionChanged += ObserveSelectedComponents;
            PrefabUtility.prefabInstanceUpdated += ForgetPrefabInstance;
            EditorApplication.projectChanged += RetryWaitingComponentEdits;
        }

        private static void NoteComponentChanges(ref ObjectChangeEventStream stream)
        {
            if (!TracksComponentEdits) return;
            for (var index = 0; index < stream.length; index++)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
#if UNITY_6000_6_OR_NEWER
                        if (Resources.EntityIdToObject(change.entityId) is Component component) ComponentEdits.Tracker.NoteChanged(component);
#else
                        if (EditorUtility.InstanceIDToObject(change.instanceId) is Component component) ComponentEdits.Tracker.NoteChanged(component);
#endif
                        break;
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        // What a waiting value needs may be here now.
                        RetryWaitingComponentEdits();
                        break;
                }
            }
        }

        // An Inspector shows what is selected, so this is what an edit starts from.
        private static void ObserveSelectedComponents()
        {
            if (!TracksComponentEdits) return;
            foreach (var target in Selection.gameObjects) ComponentEdits.ToObserve.Enqueue(target);
        }

        private static void ForgetPrefabInstance(GameObject instance)
        {
            if (!TracksComponentEdits || instance == null) return;
            foreach (var component in instance.GetComponentsInChildren<Component>(true))
                if (component != null) ComponentEdits.Tracker.Forget(component);
            ObserveSelectedComponents();
        }

        private static void RetryWaitingComponentEdits()
        {
            ComponentEdits.ToApply.UnionWith(ComponentEdits.Waiting);
            ComponentEdits.Waiting.Clear();
        }

        private static void ReadSharedComponentEdits(TeamForgeHierarchyState state)
        {
            if (state.ComponentEdits == null) return;
            var key = Key(state.SceneId, state.ObjectId);
            ComponentEdits.Waiting.Remove(key);
            ComponentEdits.ToApply.Add(key);
        }

        private static string SharedIdOf(GameObject target) => TryFindSharedRow(target, out var state) ? state.ObjectId : null;

        private static GameObject SharedObject(string objectId) =>
            TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) && TryFindSharedRow(target, out _) ? target : null;

        // The row of an object that is shared and open here. Read only.
        private static bool TryFindSharedRow(GameObject target, out TeamForgeHierarchyState state)
        {
            state = null;
            return target != null && TryGetSceneId(target.scene, out var sceneId) && !IsPrefabModeObject(target) &&
                TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var objectId) &&
                Authoritative.TryPeekByKey(Key(sceneId, objectId), out state) &&
                LocalObjectByKey.TryGetValue(Key(sceneId, objectId), out var known) &&
                // Play Mode without a domain reload builds every object again.
                (known == target || known == null);
        }

        // Runs on an Editor tick with nothing else of the Hierarchy to send.
        private static void TickComponentEdits()
        {
            // An animation preview is not an edit; it is put back when it ends.
            if (!TracksComponentEdits || AnimationMode.InAnimationMode()) return;
            var now = EditorApplication.timeSinceStartup;
            var end = now + TickBudgetSeconds;
            if (ComponentEdits.ToApply.Count != 0)
                foreach (var key in new List<string>(ComponentEdits.ToApply))
                {
                    ComponentEdits.ToApply.Remove(key);
                    ApplySharedComponentEdits(key);
                    if (EditorApplication.timeSinceStartup >= end) return;
                }
            while (ComponentEdits.ToObserve.Count != 0)
            {
                var target = ComponentEdits.ToObserve.Dequeue();
                if (target != null && TryFindSharedRow(target, out _))
                    foreach (var component in target.GetComponents<Component>()) ComponentEdits.Tracker.Observe(component);
                if (EditorApplication.timeSinceStartup >= end) return;
            }
            SendComponentEdits(now);
        }

        private static void SendComponentEdits(double now)
        {
            if (ComponentEdits.Tracker.Changed.Count == 0 || now < ComponentEdits.NextSend ||
                ComponentEdits.InFlight.Count >= MaximumEditsInFlight) return;
            var end = EditorApplication.timeSinceStartup + TickBudgetSeconds;
            foreach (var component in new List<Component>(ComponentEdits.Tracker.Changed))
            {
                if (component == null || !TryFindSharedRow(component.gameObject, out var state))
                {
                    ComponentEdits.Tracker.ForgetChange(component);
                    continue;
                }
                var key = Key(state.SceneId, state.ObjectId);
                if (ComponentEdits.NotBefore.TryGetValue(key, out var earliest) && now < earliest) continue;
                if (IsInFlight(key) || !TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId)) continue;
                if (Authority.Locks.TryGet(state.SceneId, state.ObjectId, out var held) && held.ownerConnectionId != Authority.ConnectionId)
                {
                    ComponentEdits.NotBefore[key] = now + RetrySeconds;
                    NoticeComponentEdit("lock:" + key + held.ownerConnectionId, false,
                        $"Your change to '{state.Name}' is shared when {held.ownerDisplayName} is done with it.");
                    continue;
                }
                if (SendComponentEditsOf(component.gameObject, state, key, now)) return;
                if (EditorApplication.timeSinceStartup >= end) return;
            }
        }

        private static bool IsInFlight(string key)
        {
            foreach (var sent in ComponentEdits.InFlight.Values)
                if (sent.Key == key) return true;
            return false;
        }

        // Sends every changed Component of one object together.
        private static bool SendComponentEditsOf(GameObject target, TeamForgeHierarchyState state, string key, double now)
        {
            var edits = new List<TeamForgeComponentEditTracker.Edit>();
            foreach (var component in target.GetComponents<Component>())
            {
                if (component == null || !ComponentEdits.Tracker.IsChanged(component)) continue;
                var edit = ComponentEdits.Tracker.Take(component, out var local, out var tooLarge);
                var label = $"{component.GetType().Name} on '{state.Name}'";
                if (tooLarge) NoticeComponentEdit("size:" + component.GetType(), true, $"{label} has too many values to share. Your changes to it stay in this Scene.");
                if (local != null)
                    NoticeComponentEdit("local:" + component.GetType() + local, true,
                        $"'{local}' of {label} is not shared: it refers to something only your Scene has, or is a kind of value TeamForge cannot send.");
                if (edit != null) edits.Add(edit);
            }
            if (edits.Count == 0) return false;
            var message = CreateOperation(TeamForgeComponentEdits.OperationKind, state, state);
            message.hasComponentEdits = true;
            message.componentEdits = edits.ConvertAll(edit => edit.Values).ToArray();
            if (!TeamForgeConnectionService.SendHierarchy(message, "Component edit"))
            {
                foreach (var edit in edits) ComponentEdits.Tracker.PutBack(edit);
                ComponentEdits.NotBefore[key] = now + RetrySeconds;
                return true;
            }
            ComponentEdits.InFlight[message.requestId] = (key, edits);
            ComponentEdits.NotBefore[key] = now + SameObjectIntervalSeconds;
            ComponentEdits.NextSend = now + EditIntervalSeconds;
            return true;
        }

        // The Coordinator confirmed someone's Component values, ours included.
        // Nothing else of the row can have changed.
        private static void HandleComponentEditsApplied(HierarchyAppliedMessage message)
        {
            ComponentEdits.InFlight.Remove(message.requestId ?? string.Empty);
            if (message.changedObjects.Length != 1 ||
                !TeamForgeHierarchyState.TryFromRecord(message.changedObjects[0], out var row, out var error))
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Component values from the Coordinator.");
                return;
            }
            var key = Key(row.SceneId, row.ObjectId);
            if (Authoritative.TryGet(row.SceneId, row.ObjectId, out var shared) && row.HierarchyRevision > shared.HierarchyRevision)
            {
                var playEdit = PlayEdits.TryGetValue(key, out var deferred) && deferred.Matches(shared) ? deferred : null;
                shared.ComponentEdits = row.ComponentEdits;
                shared.HierarchyRevision = row.HierarchyRevision;
                Authoritative.Upsert(shared);
                // A name or checkbox held for the end of Play Mode is still the shared one.
                if (playEdit != null) playEdit.Latest = shared;
                ReadSharedComponentEdits(shared);
            }
            _appliedHierarchyRevision = Math.Max(_appliedHierarchyRevision, message.serverRevision);
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
        }

        // True when the refused request was a Component edit. The change stays
        // in this Scene; a passing obstacle only delays it.
        private static bool RefuseComponentEdits(string requestId, string reason, string detail)
        {
            if (requestId == null || !ComponentEdits.InFlight.TryGetValue(requestId, out var sent)) return false;
            ComponentEdits.InFlight.Remove(requestId);
            if (!Authoritative.TryPeekByKey(sent.Key, out var state)) return true;
            if (reason == "locked_by_other_user" || reason == "stale_revision" || reason == "component_sync_required")
            {
                foreach (var edit in sent.Edits) ComponentEdits.Tracker.PutBack(edit);
                ComponentEdits.NotBefore[sent.Key] = EditorApplication.timeSinceStartup + RetrySeconds;
                return true;
            }
            NoticeComponentEdit("refused:" + reason, true,
                $"Your change to '{state.Name}' stays in this Scene and is not shared: {(string.IsNullOrEmpty(detail) ? reason : detail)}");
            return true;
        }

        private static void ApplySharedComponentEdits(string key)
        {
            // A closed Scene reads its rows again when it is opened.
            if (!Authoritative.TryPeekByKey(key, out var state) || state.ComponentEdits == null ||
                !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) || target == null) return;
            foreach (var shared in state.ComponentEdits)
            {
                var component = TeamForgeComponentProperties.Find(target, shared.type, shared.index, shared.count);
                Dictionary<string, string> missing;
                if (component == null || !TeamForgeComponentProperties.IsShareable(component))
                    missing = new Dictionary<string, string> { [string.Empty] = "is missing here or there is another number of them" };
                // An edit made before this Editor knew the values goes out first.
                else if (ComponentEdits.Tracker.IsChanged(component) && !ComponentEdits.Tracker.IsKnown(component))
                {
                    ComponentEdits.Waiting.Add(key);
                    continue;
                }
                else missing = WriteSharedComponentEdits(component, shared);
                if (missing == null) continue;
                ComponentEdits.Waiting.Add(key);
                foreach (var pair in missing)
                {
                    var name = shared.type.Substring(0, shared.type.IndexOf(','));
                    NoticeComponentEdit("waiting:" + shared.type + pair.Key + pair.Value, true,
                        $"A teammate changed {name} on '{state.Name}', but {(pair.Key.Length == 0 ? "it" : "'" + pair.Key + "'")} {pair.Value}. " +
                        "It stays as it is here until that is resolved.");
                    break;
                }
            }
        }

        private static Dictionary<string, string> WriteSharedComponentEdits(Component component, TeamForgeComponentEditDto shared)
        {
            var before = _suppressLocalChanges;
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                    return ComponentEdits.Tracker.Apply(component, shared, written =>
                    {
                        Undo.ClearUndo(written);
                        EditorSceneManager.MarkSceneDirty(written.gameObject.scene);
                    });
            }
            finally { _suppressLocalChanges = before; }
        }

        private static void NoticeComponentEdit(string key, bool warning, string message)
        {
            if (!ComponentEdits.Notices.Add(key)) return;
            SetStatus(message);
            if (warning) TeamForgeDiagnostics.Warning(message);
        }
    }
}
