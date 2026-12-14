using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Unity moves every selected object in one gesture. Each selected object
    // keeps its own lock, confirmed pose, pending request and conflict state,
    // and runs through exactly the same single-object authority checks as a
    // single selection. The per-object static fields of this service hold the
    // focused target's state; switching focus stores them into that target
    // and loads the next one. Outside a focus scope the active (primary)
    // selection is in focus, so single-selection behavior is unchanged.
    public static partial class TeamForgeTransformSyncService
    {
        // A larger selection is refused as a whole instead of sharing an
        // arbitrary subset of the gesture. A server that sends many objects'
        // messages in one frame (#1143) also tells this connection its lock
        // limit; an older server granted at most 8 locks, and one frame per
        // message could not carry more objects within its message rate.
        internal const int LegacyMaximumTrackedSelection = 8;
        // The default Session lock budget. Every tracked object is visited each
        // Editor tick, so even a server that grants more stops here.
        internal const int MaximumBatchedTrackedSelection = 256;

        internal static int MaximumTrackedSelection =>
            TeamForgeConnectionService.RealtimeBatchAvailable
                ? Math.Min(MaximumBatchedTrackedSelection, TeamForgeConnectionService.MaxLocksPerConnection)
                : LegacyMaximumTrackedSelection;

        private static readonly TrackedTransformTarget PrimaryTarget = new TrackedTransformTarget();
        private static readonly List<TrackedTransformTarget> SecondaryTargets = new List<TrackedTransformTarget>();
        // Selected objects that could not be tracked yet, with the reason
        // shown in the selection summary. An object leaves this list when a
        // later Hierarchy confirmation lets it be tracked.
        private static readonly List<KeyValuePair<GameObject, string>> UntrackedSelectionNotes =
            new List<KeyValuePair<GameObject, string>>();
        // The single preserved hierarchy-recovery slot belongs to the active
        // selection; other selected objects keep theirs here.
        private static readonly Dictionary<GameObject, TrackedTransformTarget> SecondaryHierarchyRecoveries =
            new Dictionary<GameObject, TrackedTransformTarget>();
        private static TrackedTransformTarget _focus = PrimaryTarget;
        // The server refused a lock for its per-connection or per-Session limit.
        // Edits of this target are reverted until the selection changes.
        private static bool _lockLimitRefused;

        /// <summary>Selected objects whose Transform is currently tracked, including the active one.</summary>
        internal static int TrackedSelectionCount
        {
            get
            {
                StoreFocusedTarget();
                var count = PrimaryTarget.Object != null ? 1 : 0;
                foreach (var target in SecondaryTargets)
                {
                    if (target.Object != null) count++;
                }
                return count;
            }
        }

        internal static IReadOnlyList<GameObject> TrackedObjects
        {
            get
            {
                var targets = TrackedTargetSnapshot();
                var objects = new List<GameObject>(targets.Length);
                foreach (var target in targets) objects.Add(target.Object);
                return objects;
            }
        }

        // A drag may start before the first lock reply. Changing the rest of
        // the selection must not end that request, archive a still-live edit
        // or silently promote the dragged pose to the confirmed baseline.
        private static Dictionary<GameObject, TrackedTransformTarget> TakeContinuousLockRequests()
        {
            if (!_wasConnected || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                string.IsNullOrEmpty(Authority.ConnectionId) || TeamForgeRemoteApplyScope.IsActive) return null;

            var selection = Selection.gameObjects;
            if (Selection.activeGameObject == null || selection == null || selection.Length == 0 ||
                selection.Length > MaximumTrackedSelection) return null;
            StoreFocusedTarget();
            Dictionary<GameObject, TrackedTransformTarget> pending = null;
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var prior = SelectionSlot(i);
                if (prior.Object == null || prior.LockGranted || prior.SyncBlocked || prior.LockLimitRefused ||
                    !string.IsNullOrEmpty(prior.AdmissionReleaseRequestId)) continue;
                if (prior.AwaitingColliderScene)
                {
                    // The first selection can be waiting for admission before any request exists.
                    // A rejected request, release or renewal must not inherit this state.
                    if (prior.InitialAdmissionConnection != Authority.ConnectionId ||
                        !string.IsNullOrEmpty(prior.PendingLockRequestId)) continue;
                }
                else if (string.IsNullOrEmpty(prior.PendingLockRequestId) ||
                    prior.PendingConnectionId != Authority.ConnectionId) continue;

                if (Array.IndexOf(selection, prior.Object) < 0 || Authority.Locks.TryGet(prior.SceneId, prior.ObjectId, out _) ||
                    HasPendingTransformForObject(prior.SceneId, prior.ObjectId) ||
                    (!prior.AwaitingColliderScene && !TeamForgeColliderSyncService.IsSceneEditReady(prior.SceneId))) continue;
                var reconciling = TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                    prior.SceneId, prior.ObjectId, prior.Object);
                // The first drag can span both Scene admission and a rename.
                // Keep its original baseline; neither gate is permission to send.
                if (reconciling && (PlayModeActive ||
                    !TeamForgeHierarchySyncService.CanRetainLockDuringRename(
                        prior.SceneId, prior.ObjectId, prior.Object, prior.LastConfirmed))) continue;

                var identity = ResolveTransformSelectionIdentity(prior.Object);
                if (!identity.CanTrack || identity.SceneId != prior.SceneId || identity.ObjectId != prior.ObjectId ||
                    identity.ParentObjectId != prior.ParentObjectId) continue;

                // A dropped socket clears its Project pin before the disconnect
                // callback. Keep the scope that ending this drag would have
                // captured, but not a stale pose if the user next undoes it.
                if (reconciling && TeamForgeConnectionService.DurableSessionRecoveryAvailable)
                {
                    if (!TryRecoveryScope(out var scope)) continue;
                    _lastRecoveryScope = scope;
                    _lastRecoveryEpoch = TeamForgeConnectionService.AuthorityEpoch;
                }

                var retained = prior.CloneTrackingState();
                retained.PendingLockRequestId = prior.PendingLockRequestId;
                retained.PendingConnectionId = prior.PendingConnectionId;
                retained.InitialAdmissionConnection = prior.InitialAdmissionConnection;
                retained.AwaitingColliderScene = prior.AwaitingColliderScene;
                retained.Status = prior.Status;
                (pending ??= new Dictionary<GameObject, TrackedTransformTarget>()).Add(prior.Object, retained);
                using (FocusOn(prior)) ResetSelectionTracking();
            }
            return pending;
        }

        private static void BeginTrackingSelection(bool requestImmediately) =>
            BeginChangedSelection(requestImmediately, null);

        private static void BeginChangedSelection(bool requestImmediately,
            Dictionary<GameObject, TrackedTransformTarget> pending)
        {
            using (FocusOn(PrimaryTarget))
            {
                // A selection retry may start without a prior finish. Release
                // any lock a previous secondary target still holds.
                FinishSecondaryTargets(false);
                var selection = Selection.gameObjects;
                var active = Selection.activeGameObject;
                BeginTrackingTarget(active, requestImmediately, pending);
                if (selection == null || selection.Length <= 1 ||
                    selection.Length > MaximumTrackedSelection ||
                    EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    return;
                }

                foreach (var selected in selection)
                {
                    if (selected == null || selected == active) continue;
                    TrackSecondarySelection(selected, requestImmediately, pending);
                }
                RaiseChanged();
            }
        }

        private static void TrackSecondarySelection(GameObject selected, bool requestImmediately,
            Dictionary<GameObject, TrackedTransformTarget> pending = null)
        {
            UntrackedSelectionNotes.RemoveAll(note => note.Key == selected);
            var target = new TrackedTransformTarget();
            SecondaryTargets.Add(target);
            string rejection;
            using (FocusOn(target))
            {
                BeginTrackingTarget(selected, requestImmediately, pending);
                rejection = _selectedObject == null ? _selectedLockStatus : null;
            }
            if (rejection != null)
            {
                SecondaryTargets.Remove(target);
                UntrackedSelectionNotes.Add(
                    new KeyValuePair<GameObject, string>(selected, $"{selected.name}: {rejection}"));
            }
        }

        // Unity selects a created or duplicated object before Hierarchy
        // authority accepts it, and a selection made before the Hierarchy
        // snapshot arrives has no baseline yet. Such selected objects are not
        // tracked at selection time. Returns the selected objects that are
        // currently untracked and could be tracked once accepted.
        private static List<GameObject> UntrackedSelectedObjects()
        {
            var untracked = new List<GameObject>();
            var selection = Selection.gameObjects;
            var active = Selection.activeGameObject;
            if (active == null || selection == null || selection.Length == 0 ||
                selection.Length > MaximumTrackedSelection)
            {
                return untracked;
            }
            foreach (var selected in selection)
            {
                if (selected != null && TargetFor(selected) == null) untracked.Add(selected);
            }
            return untracked;
        }

        // Tracks the selected objects that Hierarchy authority has just
        // accepted, without restarting objects that are already tracked, so
        // their locks and pending moves are kept.
        private static void TrackAcceptedSelection(
            IList<KeyValuePair<GameObject, TeamForgeHierarchyState>> accepted)
        {
            var active = Selection.activeGameObject;
            var multiple = Selection.gameObjects != null && Selection.gameObjects.Length > 1;
            foreach (var pair in accepted)
            {
                var selected = pair.Key;
                if (selected == null || TargetFor(selected) != null) continue;
                if (selected == active)
                {
                    using (FocusOn(PrimaryTarget)) BeginTrackingTarget(selected, _wasConnected);
                }
                else if (multiple && !EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    TrackSecondarySelection(selected, _wasConnected);
                }
            }

            foreach (var pair in accepted)
            {
                var target = TargetFor(pair.Key);
                if (target == null || pair.Value?.Transform == null) continue;
                using (FocusOn(target))
                {
                    // If the user moved the object while its create_object was
                    // in flight, keep the server-approved create transform as
                    // the last confirmed value so the post-lock delta is sent
                    // instead of being adopted as a new local baseline.
                    var authoritativeTransform = pair.Value.Transform.Clone();
                    var currentTransform = TeamForgeTransformState.Capture(pair.Key.transform);
                    if (currentTransform != null &&
                        !authoritativeTransform.ApproximatelyEquals(currentTransform))
                    {
                        _lastObservedState = authoritativeTransform.Clone();
                        _lastConfirmedState = authoritativeTransform.Clone();
                        _stateAtLockRequest = authoritativeTransform.Clone();
                        _dirty = true;
                    }
                }
            }
            RaiseChanged();
        }

        private static void FinishTrackingSelection(bool sendFinalTransform = true)
        {
            using (FocusOn(PrimaryTarget))
            {
                FinishSecondaryTargets(sendFinalTransform);
                // The active selection finishes last so it owns the single
                // preserved hierarchy-recovery slot, as before.
                FinishTrackingTarget(sendFinalTransform);
            }
        }

        private static void FinishSecondaryTargets(bool sendFinalTransform)
        {
            foreach (var target in SecondaryTargets.ToArray())
            {
                using (FocusOn(target))
                {
                    FinishTrackingTarget(sendFinalTransform);
                }
            }
            SecondaryTargets.Clear();
            UntrackedSelectionNotes.Clear();
        }

        private static void ResetAllSelectionTracking()
        {
            foreach (var target in SecondaryTargets.ToArray())
            {
                using (FocusOn(target)) ResetSelectionTracking();
            }
            SecondaryTargets.Clear();
            UntrackedSelectionNotes.Clear();
            using (FocusOn(PrimaryTarget)) ResetSelectionTracking();
        }

        private static void ForEachTrackedTarget(Action action)
        {
            foreach (var target in TrackedTargetSnapshot())
            {
                using (FocusOn(target)) action();
            }
            // A target whose identity changed was finished by its own checks.
            StoreFocusedTarget();
            SecondaryTargets.RemoveAll(target => target.Object == null);
        }

        private static TrackedTransformTarget[] TrackedTargetSnapshot()
        {
            StoreFocusedTarget();
            var targets = new List<TrackedTransformTarget>(SecondaryTargets.Count + 1);
            if (PrimaryTarget.Object != null) targets.Add(PrimaryTarget);
            foreach (var target in SecondaryTargets)
            {
                if (target.Object != null) targets.Add(target);
            }
            return targets.ToArray();
        }

        // Lookups run for each message in a multi-object drag. Flush the
        // current focus first, then scan in snapshot order without allocating
        // a full copy per message. Check Unity liveness before returning a
        // match. Loops that can change the selection still need the snapshot.
        private static TrackedTransformTarget SelectionSlot(int index) =>
            index == 0 ? PrimaryTarget : SecondaryTargets[index - 1];

        private static TrackedTransformTarget TargetFor(string sceneId, string objectId)
        {
            if (string.IsNullOrEmpty(sceneId) || string.IsNullOrEmpty(objectId)) return null;
            StoreFocusedTarget();
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var target = SelectionSlot(i);
                if (target.SceneId == sceneId && target.ObjectId == objectId && target.Object != null) return target;
            }
            return null;
        }

        private static TrackedTransformTarget TargetFor(GameObject gameObject)
        {
            if (gameObject == null) return null;
            StoreFocusedTarget();
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var target = SelectionSlot(i);
                if (target.Object != null && target.Object == gameObject) return target;
            }
            return null;
        }

        private static TrackedTransformTarget TargetForLockRequest(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            StoreFocusedTarget();
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var target = SelectionSlot(i);
                if (target.PendingLockRequestId == requestId && target.Object != null) return target;
            }
            return null;
        }

        // Events that belong to no tracked target keep the active selection in
        // focus, which is exactly the single-selection behavior.
        private static TargetFocus FocusOn(TrackedTransformTarget target) =>
            new TargetFocus(target ?? PrimaryTarget);

        private static void SwitchFocus(TrackedTransformTarget target)
        {
            if (ReferenceEquals(target, _focus)) return;
            StoreFocusedTarget();
            _focus = target;
            LoadFocusedTarget();
        }

        private static void StoreFocusedTarget()
        {
            var target = _focus;
            target.Object = _selectedObject;
            target.SceneId = _selectedSceneId;
            target.ObjectId = _selectedObjectId;
            target.ParentObjectId = _selectedParentObjectId;
            target.PendingLockRequestId = _pendingLockRequestId;
            target.PendingConnectionId = _pendingLockConnectionId;
            target.AdmissionReleaseRequestId = _colliderAdmissionReleaseRequestId;
            target.AdmissionReleaseSceneId = _colliderAdmissionReleaseSceneId;
            target.AdmissionReleaseObjectId = _colliderAdmissionReleaseObjectId;
            target.LastObserved = _lastObservedState;
            target.LastConfirmed = _lastConfirmedState;
            target.StateAtLockRequest = _stateAtLockRequest;
            target.LockGranted = _selectedLockGranted;
            target.Dirty = _dirty;
            target.AwaitingColliderScene = _awaitingColliderScene;
            target.SyncBlocked = _syncBlocked;
            target.LockLimitRefused = _lockLimitRefused;
            target.NextTransformSendAt = _nextTransformSendAt;
            target.NextLockRenewalAt = _nextLockRenewalAt;
            target.LockExpiresAt = _selectedLockExpiresAt;
            target.NextIdentityValidationAt = _nextIdentityValidationAt;
            target.Status = _selectedLockStatus;
        }

        private static void LoadFocusedTarget()
        {
            var target = _focus;
            _selectedObject = target.Object;
            _selectedSceneId = target.SceneId ?? string.Empty;
            _selectedObjectId = target.ObjectId ?? string.Empty;
            _selectedParentObjectId = target.ParentObjectId ?? string.Empty;
            _pendingLockRequestId = target.PendingLockRequestId ?? string.Empty;
            _pendingLockConnectionId = target.PendingConnectionId;
            _colliderAdmissionReleaseRequestId = target.AdmissionReleaseRequestId ?? string.Empty;
            _colliderAdmissionReleaseSceneId = target.AdmissionReleaseSceneId ?? string.Empty;
            _colliderAdmissionReleaseObjectId = target.AdmissionReleaseObjectId ?? string.Empty;
            _lastObservedState = target.LastObserved;
            _lastConfirmedState = target.LastConfirmed;
            _stateAtLockRequest = target.StateAtLockRequest;
            _selectedLockGranted = target.LockGranted;
            _dirty = target.Dirty;
            _awaitingColliderScene = target.AwaitingColliderScene;
            _syncBlocked = target.SyncBlocked;
            _lockLimitRefused = target.LockLimitRefused;
            _nextTransformSendAt = target.NextTransformSendAt;
            _nextLockRenewalAt = target.NextLockRenewalAt;
            _selectedLockExpiresAt = target.LockExpiresAt;
            _nextIdentityValidationAt = target.NextIdentityValidationAt;
            _selectedLockStatus = target.Status ?? string.Empty;
        }

        private static double SharedTransformSendInterval()
        {
            // Every tracked object shares one update budget so a multi-object
            // drag never exceeds the configured rate (and the server's
            // per-connection message limit) that one object would use. A
            // batch costs one rate unit per eight items, so with batching each
            // object updates up to eight times as often for the same budget.
            var rate = Math.Max(1, TeamForgeConnectionService.ResolvedProfile.Connection.TransformUpdatesPerSecond);
            var tracked = Math.Max(1, TrackedSelectionCount);
            var units = TeamForgeConnectionService.RealtimeBatchAvailable
                ? (tracked + TeamForgeRealtimeBatch.ItemsPerRateUnit - 1) / TeamForgeRealtimeBatch.ItemsPerRateUnit
                : tracked;
            return units / (double)rate;
        }

        private static string ComposeSelectionStatus()
        {
            var tracked = TrackedTargetSnapshot();
            if (SecondaryTargets.Count == 0 && UntrackedSelectionNotes.Count == 0)
            {
                return PrimaryTarget.Status;
            }

            var total = tracked.Length + UntrackedSelectionNotes.Count +
                        (PrimaryTarget.Object == null && Selection.activeGameObject != null ? 1 : 0);
            var locked = 0;
            string attention = null;
            foreach (var target in tracked)
            {
                if (target.LockGranted) locked += 1;
                if (attention == null && !ReferenceEquals(target, PrimaryTarget) &&
                    (target.SyncBlocked || target.LockLimitRefused))
                {
                    attention = $"{target.Object.name}: {target.Status}";
                }
            }
            if (attention == null && UntrackedSelectionNotes.Count > 0)
            {
                attention = UntrackedSelectionNotes[0].Value;
            }

            var summary = $"{tracked.Length} of {total} selected objects shared, {locked} locked";
            return attention == null
                ? $"{PrimaryTarget.Status} · {summary}"
                : $"{PrimaryTarget.Status} · {summary} · {attention}";
        }

        private static void PreserveSecondaryHierarchyRecovery()
        {
            StoreFocusedTarget();
            SecondaryHierarchyRecoveries[_selectedObject] = _focus.CloneTrackingState();
        }

        private static bool TryResumeSecondaryHierarchyRecovery(GameObject selected)
        {
            if (selected == null ||
                !SecondaryHierarchyRecoveries.TryGetValue(selected, out var recovery) ||
                !TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                    recovery.SceneId,
                    recovery.ObjectId,
                    selected))
            {
                return false;
            }

            _selectedObject = selected;
            _selectedSceneId = recovery.SceneId;
            _selectedObjectId = recovery.ObjectId;
            _selectedParentObjectId = recovery.ParentObjectId;
            _lastObservedState = recovery.LastObserved?.Clone();
            _lastConfirmedState = recovery.LastConfirmed?.Clone();
            _stateAtLockRequest = recovery.StateAtLockRequest?.Clone();
            _selectedLockGranted = false;
            _dirty = false;
            RestoreTransformConflictBlock();
            _nextTransformSendAt = 0;
            _nextIdentityValidationAt = 0;
            if (!_syncBlocked) SetStatus("Hierarchy reconciliation in progress; Transform authority is paused.");
            return true;
        }

        private static void ClearSecondaryHierarchyRecoveries(string sceneId, string objectId)
        {
            if (string.IsNullOrWhiteSpace(sceneId))
            {
                SecondaryHierarchyRecoveries.Clear();
                return;
            }

            foreach (var entry in new List<KeyValuePair<GameObject, TrackedTransformTarget>>(SecondaryHierarchyRecoveries))
            {
                if (entry.Key == null ||
                    (entry.Value.SceneId == sceneId && entry.Value.ObjectId == objectId))
                {
                    SecondaryHierarchyRecoveries.Remove(entry.Key);
                }
            }
        }

        private static void ConfirmSecondaryHierarchyRecoveryPose(
            string sceneId,
            string objectId,
            TeamForgeTransformState state)
        {
            foreach (var recovery in SecondaryHierarchyRecoveries.Values)
            {
                if (recovery.SceneId != sceneId || recovery.ObjectId != objectId) continue;
                recovery.LastConfirmed = state.Clone();
                recovery.LastObserved = state.Clone();
                recovery.StateAtLockRequest = state.Clone();
            }
        }

        private readonly struct TargetFocus : IDisposable
        {
            private readonly TrackedTransformTarget _previous;

            internal TargetFocus(TrackedTransformTarget target)
            {
                _previous = _focus;
                SwitchFocus(target);
            }

            public void Dispose()
            {
                SwitchFocus(_previous ?? PrimaryTarget);
            }
        }

        private sealed class TrackedTransformTarget
        {
            public GameObject Object;
            public string SceneId = string.Empty;
            public string ObjectId = string.Empty;
            public string ParentObjectId = string.Empty;
            public string PendingLockRequestId = string.Empty;
            public string PendingConnectionId;
            public string InitialAdmissionConnection;
            public string AdmissionReleaseRequestId = string.Empty;
            public string AdmissionReleaseSceneId = string.Empty;
            public string AdmissionReleaseObjectId = string.Empty;
            public TeamForgeTransformState LastObserved;
            public TeamForgeTransformState LastConfirmed;
            public TeamForgeTransformState StateAtLockRequest;
            public bool LockGranted;
            public bool Dirty;
            public bool AwaitingColliderScene;
            public bool SyncBlocked;
            public bool LockLimitRefused;
            public double NextTransformSendAt;
            public double NextLockRenewalAt;
            public double LockExpiresAt;
            public double NextIdentityValidationAt;
            public string Status = string.Empty;

            public TrackedTransformTarget CloneTrackingState()
            {
                return new TrackedTransformTarget
                {
                    Object = Object,
                    SceneId = SceneId,
                    ObjectId = ObjectId,
                    ParentObjectId = ParentObjectId,
                    LastObserved = LastObserved?.Clone(),
                    LastConfirmed = LastConfirmed?.Clone(),
                    StateAtLockRequest = StateAtLockRequest?.Clone(),
                };
            }
        }
    }
}
