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

        // Framing a teammate's selection does not request a lock. If a native
        // move and Ctrl-selection happen before Update, the normal selection
        // requests are still needed, but the moved pose is not a new baseline.
        internal static void SelectForRemoteFrame(GameObject selected)
        {
            if (selected == null) return;
            using var navigation = SuppressSelectionLock();
            if (!IsExactSingleSelection(selected)) Selection.objects = new UnityEngine.Object[] { selected };
            if (!ReferenceEquals(_focus, PrimaryTarget) || !IsExactSingleSelection(selected)) return;

            // Active-object callbacks alone can run before Unity's selection
            // array agrees. Complete an unsettled bind under the same no-lock
            // scope, then arm only the settled, actually tracked target.
            if (_selectedObject != selected || SecondaryTargets.Count != 0) OnSelectionChanged();
            if (!ReferenceEquals(_focus, PrimaryTarget) || _selectedObject != selected ||
                SecondaryTargets.Count != 0 || !IsExactSingleSelection(selected) ||
                _stateAtLockRequest == null || _selectedLockGranted || _awaitingColliderScene ||
                !_wasConnected || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                string.IsNullOrEmpty(Authority.ConnectionId) ||
                !string.IsNullOrEmpty(_pendingLockRequestId) || _syncBlocked || _lockLimitRefused ||
                TeamForgeRemoteApplyScope.IsActive || IsHierarchyReconciliationInProgress() ||
                TeamForgeHierarchyIdentityRegistry.IsLogicalId(_selectedObjectId) ||
                Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out _) ||
                HasPendingTransformForObject(_selectedSceneId, _selectedObjectId) ||
                _lastConfirmedState == null || !_lastConfirmedState.ApproximatelyEquals(_lastObservedState) ||
                !_lastConfirmedState.ApproximatelyEquals(TeamForgeTransformState.Capture(selected.transform))) return;
            string key = null;
            if (TeamForgeConnectionService.DurableSessionRecoveryAvailable)
            {
                if (!TryRecoveryScope(out var scope)) return;
                key = scope.Key;
                if (_transformRecovery.NeedsReview(key, _selectedSceneId, _selectedObjectId)) return;
            }
            _focus.Navigation = (_stateAtLockRequest, Authority.ConnectionId, TeamForgeConnectionService.AuthorityEpoch, key);
        }

        private static bool IsExactSingleSelection(GameObject selected) =>
            Selection.activeGameObject == selected &&
            Selection.gameObjects is { Length: 1 } single && single[0] == selected;

        private static bool CanCarryNavigationDrag(TrackedTransformTarget prior)
        {
            // The request reference is only a lifetime marker. A peer can have
            // supplied a newer confirmed baseline since we framed this object.
            var start = prior.Navigation;
            if (start.BeforeRequest == null || !ReferenceEquals(start.BeforeRequest, prior.StateAtLockRequest) ||
                !Authority.IsConnected || !Authority.TransformSyncAvailable || PlayModeActive || TeamForgeRemoteApplyScope.IsActive ||
                Selection.gameObjects is not { Length: > 1 } selection || Array.IndexOf(selection, prior.Object) < 0 ||
                !TeamForgeObjectIdentity.TryResolveGameObject(prior.ObjectId, out var exact) || exact != prior.Object ||
                prior.LastConfirmed == null || !prior.LastConfirmed.ApproximatelyEquals(prior.LastObserved) ||
                start.Connection != Authority.ConnectionId || start.Epoch != TeamForgeConnectionService.AuthorityEpoch ||
                Authority.Locks.TryGet(prior.SceneId, prior.ObjectId, out _) ||
                HasPendingTransformForObject(prior.SceneId, prior.ObjectId) ||
                !TeamForgeColliderSyncService.IsSceneEditReady(prior.SceneId) ||
                TeamForgeHierarchySyncService.IsReconciliationPendingFor(prior.SceneId, prior.ObjectId, prior.Object))
                return false;
            var current = TeamForgeTransformState.Capture(prior.Object.transform);
            if (!TeamForgeTransformRecoveryRow.ValidPose(current) || prior.LastConfirmed.ApproximatelyEquals(current)) return false;
            if (start.Scope == null) return !TeamForgeConnectionService.DurableSessionRecoveryAvailable;
            if (!TryRecoveryScope(out var scope) || scope.Key != start.Scope ||
                _transformRecovery.NeedsReview(start.Scope, prior.SceneId, prior.ObjectId)) return false;
            _lastRecoveryScope = scope;
            _lastRecoveryEpoch = start.Epoch;
            return true;
        }

        // Keep a continuous first request, a clean held lease, or an owned lease
        // whose unsent drag cannot be flushed because a rename is pending.
        // A dirty ordinary target still flushes its final pose before release.
        // Never promote that drag to a new confirmed baseline on re-selection.
        private static Dictionary<GameObject, TrackedTransformTarget> TakeContinuousLockRequests(out bool retainedLease)
        {
            retainedLease = false;
            if (!_wasConnected || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                string.IsNullOrEmpty(Authority.ConnectionId) || TeamForgeRemoteApplyScope.IsActive) return null;

            var selection = Selection.gameObjects;
            if (Selection.activeGameObject == null || selection == null || selection.Length == 0 ||
                selection.Length > MaximumTrackedSelection) return null;
            var selected = new HashSet<GameObject>(selection);
            StoreFocusedTarget();
            Dictionary<GameObject, TrackedTransformTarget> pending = null;
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var prior = SelectionSlot(i);
                if (prior.Object == null || prior.SyncBlocked || prior.LockLimitRefused ||
                    !string.IsNullOrEmpty(prior.AdmissionReleaseRequestId)) continue;
                var navigationDrag = false;
                TeamForgeLockRecord held = null;
                if (prior.LockGranted)
                {
                    if (prior.AwaitingColliderScene ||
                        prior.LastConfirmed == null || !prior.LastConfirmed.ApproximatelyEquals(prior.LastObserved) ||
                        !(prior.LockExpiresAt > EditorApplication.timeSinceStartup) ||
                        !Authority.Locks.TryGet(prior.SceneId, prior.ObjectId, out held) ||
                        held.ownerConnectionId != Authority.ConnectionId ||
                        held.ownerUserId != TeamForgeConnectionService.Settings.UserId ||
                        SelectionReleases.TryGetValue(held, out _) ||
                        (!string.IsNullOrEmpty(prior.PendingLockRequestId) &&
                            (!SelectionRenewals.TryGetValue(held, out var renewal) || renewal != prior.PendingLockRequestId)))
                        continue;
                }
                else if (prior.AwaitingColliderScene)
                {
                    // The first selection can be waiting for admission before any request exists.
                    // A rejected request, release or renewal must not inherit this state.
                    if (prior.InitialAdmissionConnection != Authority.ConnectionId ||
                        !string.IsNullOrEmpty(prior.PendingLockRequestId)) continue;
                }
                else if (string.IsNullOrEmpty(prior.PendingLockRequestId))
                {
                    if (!CanCarryNavigationDrag(prior)) continue;
                    navigationDrag = true;
                }
                else if (prior.PendingConnectionId != Authority.ConnectionId) continue;

                if (!selected.Contains(prior.Object) ||
                    (held == null && Authority.Locks.TryGet(prior.SceneId, prior.ObjectId, out var leaving) &&
                        (prior.AwaitingColliderScene || !IsLeavingSelectionLease(leaving))) ||
                    HasPendingTransformForObject(prior.SceneId, prior.ObjectId) ||
                    (!prior.AwaitingColliderScene && !TeamForgeColliderSyncService.IsSceneEditReady(prior.SceneId))) continue;
                var reconciling = TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                    prior.SceneId, prior.ObjectId, prior.Object);
                if (held != null)
                {
                    var clean = prior.LastConfirmed.ApproximatelyEquals(TeamForgeTransformState.Capture(prior.Object.transform));
                    // Keep the old narrow rename handoff for outstanding drags.
                    // Never carry a normal dirty pose through a selection change.
                    if (PlayModeActive || (reconciling && clean)) continue;
                    if (!reconciling && (!clean || !string.IsNullOrEmpty(prior.PendingLockRequestId))) continue;
                }
                // Keep the original baseline. Neither gate is permission to send.
                if (reconciling && (PlayModeActive ||
                    !TeamForgeHierarchySyncService.CanRetainLockDuringRename(
                        prior.SceneId, prior.ObjectId, prior.Object, prior.LastConfirmed))) continue;

                var identity = ResolveTransformSelectionIdentity(prior.Object);
                if (!identity.CanTrack || identity.SceneId != prior.SceneId || identity.ObjectId != prior.ObjectId ||
                    identity.ParentObjectId != prior.ParentObjectId) continue;

                // A dropped socket clears its Project pin before the disconnect
                // callback. Keep the scope that ending this drag would have
                // captured, but not a stale pose if the user next undoes it.
                if ((reconciling || held != null) && TeamForgeConnectionService.DurableSessionRecoveryAvailable)
                {
                    if (!TryRecoveryScope(out var scope) ||
                        (held != null && _transformRecovery.NeedsReview(scope.Key, prior.SceneId, prior.ObjectId))) continue;
                    _lastRecoveryScope = scope;
                    _lastRecoveryEpoch = TeamForgeConnectionService.AuthorityEpoch;
                }

                var retained = prior.CloneTrackingState();
                retainedLease |= held != null;
                if (navigationDrag)
                {
                    retained.Navigation = prior.Navigation;
                    retained.Navigation.BeforeRequest = retained.StateAtLockRequest;
                }
                retained.LockGranted = held != null;
                retained.SelectionLease = held;
                retained.DuringRename = reconciling;
                if (held != null && TeamForgeConnectionService.DurableSessionRecoveryAvailable)
                {
                    retained.SelectionScope = _lastRecoveryScope.Key;
                    retained.SelectionEpoch = _lastRecoveryEpoch;
                }
                retained.NextTransformSendAt = prior.NextTransformSendAt;
                retained.NextLockRenewalAt = prior.NextLockRenewalAt;
                retained.LockExpiresAt = prior.LockExpiresAt;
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

        private static bool SameSelectionLease(TrackedTransformTarget prior) =>
            prior.SelectionLease != null && prior.SelectionLease.ownerConnectionId == Authority.ConnectionId &&
            prior.SelectionLease.ownerUserId == TeamForgeConnectionService.Settings.UserId &&
            Authority.Locks.TryGet(prior.SceneId, prior.ObjectId, out var current) &&
            ReferenceEquals(current, prior.SelectionLease) && !SelectionReleases.TryGetValue(current, out _);

        private static bool SameSelectionScope(TrackedTransformTarget prior) =>
            prior.SelectionScope == null
                ? !TeamForgeConnectionService.DurableSessionRecoveryAvailable
                : prior.SelectionEpoch == TeamForgeConnectionService.AuthorityEpoch &&
                  TryRecoveryScope(out var scope) && scope.Key == prior.SelectionScope;

        private static bool SelectionNeedsReview(TrackedTransformTarget prior) =>
            prior.SelectionScope != null &&
            _transformRecovery.NeedsReview(prior.SelectionScope, prior.SceneId, prior.ObjectId);

        // A callback may also make the target untrackable before it
        // consumes its hand-off copy. Never release a replacement lease
        // or apply an old local pose to a different object or parent.
        private static void ProtectDetachedLease(TrackedTransformTarget prior)
        {
            if (prior.Object == null || !Authority.IsConnected ||
                prior.SelectionLease.ownerConnectionId != Authority.ConnectionId ||
                !Baseline.Contains(prior.SceneId, prior.ObjectId) ||
                prior.LastConfirmed.ApproximatelyEquals(TeamForgeTransformState.Capture(prior.Object.transform))) return;

            if (ProtectedConflictKeys.Add(ObjectKey(prior.SceneId, prior.ObjectId)))
                RecoverableTransformConflicts.MarkNonRecoverable(prior.SceneId, prior.ObjectId);
            if (prior.SelectionScope == null || !SameSelectionScope(prior) || SelectionNeedsReview(prior) ||
                !TryGetSceneId(prior.Object, out var scene) || scene != prior.SceneId ||
                !Baseline.TryGetCanonicalObjectId(scene, prior.Object, out var id) || id != prior.ObjectId ||
                !Baseline.TryGetCanonicalParentObjectId(prior.SceneId, prior.Object, out var parent) ||
                parent != prior.ParentObjectId) return;
            using (FocusOn(prior)) PreserveCurrentRecoveryIntent(true);
        }

        // Even an immediate callback can install a different lease or
        // recovery decision. Preserve the old confirmed pose independently
        // of whether the old authority is still valid.
        private static void ResumeSelectionLease(TrackedTransformTarget prior)
        {
            var sameConnection = Authority.IsConnected && Authority.TransformSyncAvailable &&
                prior.SelectionLease.ownerConnectionId == Authority.ConnectionId;
            var sameSession = sameConnection && SameSelectionScope(prior);
            var sameLease = sameSession && SameSelectionLease(prior);
            prior.SelectionLease = null;
            var sameScope = sameSession && !SelectionNeedsReview(prior);
            if (!sameLease || !sameScope || !(prior.LockExpiresAt > EditorApplication.timeSinceStartup) ||
                PlayModeActive || !TeamForgeColliderSyncService.IsSceneEditReady(prior.SceneId) ||
                HasPendingTransformForObject(prior.SceneId, prior.ObjectId) ||
                (prior.DuringRename ? !TeamForgeHierarchySyncService.CanRetainLockDuringRename(
                    prior.SceneId, prior.ObjectId, prior.Object, prior.LastConfirmed) :
                    TeamForgeHierarchySyncService.IsReconciliationPendingFor(prior.SceneId, prior.ObjectId, prior.Object)))
            {
                if (sameScope && prior.SelectionScope != null) PreserveCurrentRecoveryIntent(true);
                if (sameLease) SendLockReleaseFor(prior.SceneId, prior.ObjectId, leavingSelection: true);
                if (sameScope) HandleSelectedLockLoss("Previous lock no longer applies.");
                else
                {
                    // A new connection's registry cannot authorize rolling
                    // this edit back, nor can it own the previous archive.
                    ProtectedConflictKeys.Add(ObjectKey(prior.SceneId, prior.ObjectId));
                    RecoverableTransformConflicts.MarkNonRecoverable(prior.SceneId, prior.ObjectId);
                    _syncBlocked = true;
                    SetStatus("Local Transform is not shared. Review it before reconnecting.");
                }
                return;
            }
            _selectedLockGranted = true;
            _nextTransformSendAt = prior.NextTransformSendAt;
            _nextLockRenewalAt = prior.NextLockRenewalAt;
            _selectedLockExpiresAt = prior.LockExpiresAt;
            SetStatus(prior.Status);
        }

        // Sending a release or requesting the new active lock can trigger
        // a synchronous selection change mid-handoff. Finish the snapshot,
        // then follow the latest selection without promoting navigation.
        private static void RebindWithHeldLeases(Dictionary<GameObject, TrackedTransformTarget> pending)
        {
            _finishingRemovedTargets = true;
            _deferredSelectionSuppressed = false;
            GameObject active;
            GameObject[] selection;
            try
            {
                FinishTrackingSelection(changingSelection: true);
                active = Selection.activeGameObject;
                selection = Selection.gameObjects ?? Array.Empty<GameObject>();
                BeginChangedSelection(!_deferredSelectionSuppressed, pending);
                foreach (var prior in pending.Values)
                {
                    if (prior.SelectionLease == null) continue;
                    ProtectDetachedLease(prior);
                    // The release owns no archive rights, and the archive
                    // owns no lease. Recheck the original session and record.
                    if (SameSelectionScope(prior) && SameSelectionLease(prior))
                        SendLockReleaseFor(prior.SceneId, prior.ObjectId, leavingSelection: true);
                }
            }
            finally { _finishingRemovedTargets = false; }

            var current = Selection.gameObjects ?? Array.Empty<GameObject>();
            if (Selection.activeGameObject == active && selection.Length == current.Length &&
                Array.TrueForAll(selection, item => Array.IndexOf(current, item) >= 0)) return;
            using var navigation = _deferredSelectionSuppressed ? SuppressSelectionLock() : null;
            OnSelectionChanged();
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

        internal static bool CanTrackFreshNativePose(GameObject owner, string sceneId, string objectId) =>
            owner != null && _wasConnected && Authority.IsConnected && Authority.TransformSyncAvailable &&
            !_awaitingInitialTransformSnapshot && !PlayModeActive && !TeamForgeRemoteApplyScope.IsActive &&
            IsExactSingleSelection(owner) && TargetFor(owner) == null && TargetFor(sceneId, objectId) == null &&
            !Baseline.Contains(sceneId, objectId) && !HasPendingTransformForObject(sceneId, objectId) &&
            !ProtectedConflictKeys.Contains(ObjectKey(sceneId, objectId)) && !HasRecoveryReview(sceneId, objectId);

        internal static TeamForgeTransformState CaptureNativePoseBaseline(GameObject owner, string sceneId,
            string objectId, TeamForgeTransformState signed)
        {
            if (owner == null || !IsExactSingleSelection(owner) || TargetFor(sceneId, objectId) is not { } target ||
                target.Object != owner || target.SyncBlocked || target.LockGranted ||
                !string.IsNullOrEmpty(target.PendingLockRequestId) ||
                !signed.ApproximatelyEquals(target.LastConfirmed) ||
                !signed.ApproximatelyEquals(target.LastObserved) ||
                !signed.ApproximatelyEquals(target.StateAtLockRequest))
                return null;
            return target.LastConfirmed;
        }

        // A deselection or rebind cannot borrow confirmation from the prior
        // tracker or replace its signed cursor with the live displaced pose.
        internal static bool HasNativePoseBaseline(GameObject owner, string sceneId, string objectId,
            TeamForgeTransformState baseline) =>
            baseline != null && ReferenceEquals(baseline, CaptureNativePoseBaseline(owner, sceneId, objectId, baseline));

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

        private static void FinishTrackingSelection(bool sendFinalTransform = true, bool changingSelection = false)
        {
            using (FocusOn(PrimaryTarget))
            {
                FinishSecondaryTargets(sendFinalTransform, changingSelection);
                // The active selection finishes last so it owns the single
                // preserved hierarchy-recovery slot, as before.
                FinishTrackingTarget(sendFinalTransform, changingSelection);
            }
        }

        private static void FinishSecondaryTargets(bool sendFinalTransform, bool changingSelection = false)
        {
            foreach (var target in SecondaryTargets.ToArray())
            {
                using (FocusOn(target))
                {
                    FinishTrackingTarget(sendFinalTransform, changingSelection);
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
            var kept = KeptPoses.Sending;
            return kept.SceneId == sceneId && kept.ObjectId == objectId && kept.Object != null ? kept : null;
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
            return KeptPoses.Sending.PendingLockRequestId == requestId && KeptPoses.Sending.Object != null ? KeptPoses.Sending : null;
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

        // Every tracked object shares one update budget so a multi-object drag
        // stays within the server's per-connection message limit.
        private static double SharedTransformSendInterval() =>
            TeamForgeRealtimeBatch.SharedSendInterval(TrackedSelectionCount,
                TeamForgeConnectionService.ResolvedProfile.Connection.TransformUpdatesPerSecond,
                TeamForgeConnectionService.RealtimeBatchAvailable,
                TeamForgeConnectionService.RealtimeBatchItemsPerRateUnit,
                TeamForgeConnectionService.ServerRateLimitPerSecond);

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
            public (TeamForgeTransformState BeforeRequest, string Connection, string Epoch, string Scope) Navigation;
            public string AdmissionReleaseRequestId = string.Empty;
            public string AdmissionReleaseSceneId = string.Empty;
            public string AdmissionReleaseObjectId = string.Empty;
            public TeamForgeTransformState LastObserved;
            public TeamForgeTransformState LastConfirmed;
            public TeamForgeTransformState StateAtLockRequest;
            // Used on the hand-off copy only, never as evidence of ownership.
            public TeamForgeLockRecord SelectionLease;
            public bool DuringRename;
            public string SelectionScope, SelectionEpoch;
            public bool LockGranted;
            public bool Dirty;
            public bool AwaitingColliderScene;
            public bool SyncBlocked;
            public bool LockLimitRefused;
            // Moved while the connection was gone, and no lock held since.
            public bool KeptPose;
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
                    KeptPose = KeptPose,
                };
            }
        }
    }
}
