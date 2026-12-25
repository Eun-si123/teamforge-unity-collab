using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Objects moved here while the connection was gone, that nobody else moved
    // (#1143). Each is locked, sent and released like an object that is dragged,
    // one after the other, without being selected. One that is selected is sent
    // by its own tracking.
    public static partial class TeamForgeTransformSyncService
    {
        // Its state, cleared as one.
        private static class KeptPoses
        {
            // Waiting to be sent, with the pose the Session has.
            internal static readonly Dictionary<string, (GameObject Target, TeamForgeTransformState Shared)> Waiting =
                new Dictionary<string, (GameObject, TeamForgeTransformState)>(StringComparer.Ordinal);
            internal static readonly TrackedTransformTarget Sending = new TrackedTransformTarget();
            // When the connection ended: poses it had not answered, which the
            // Session may have, and objects whose pose waited for a decision.
            internal static readonly Dictionary<string, List<TeamForgeTransformState>> Unanswered =
                new Dictionary<string, List<TeamForgeTransformState>>(StringComparer.Ordinal);
            internal static readonly HashSet<string> Undecided = new HashSet<string>(StringComparer.Ordinal);
            // The server grants no more locks for now.
            internal static double NotBefore;
        }

        private static void EndKeptPoses()
        {
            using (FocusOn(KeptPoses.Sending)) ResetSelectionTracking();
            KeptPoses.Waiting.Clear();
            KeptPoses.NotBefore = 0;
            foreach (var target in TrackedTargetSnapshot()) target.KeptPose = false;
            if (!_recoverySnapshotReady) return; // Nothing newer than at the last end.
            KeptPoses.Unanswered.Clear();
            KeptPoses.Undecided.Clear();
            KeptPoses.Undecided.UnionWith(ProtectedConflictKeys);
            foreach (var pending in PendingOperationByRequestId.Values)
            {
                if (pending.Desired == null) continue;
                var key = ObjectKey(pending.SceneId, pending.ObjectId);
                if (!KeptPoses.Unanswered.TryGetValue(key, out var poses)) KeptPoses.Unanswered.Add(key, poses = new List<TeamForgeTransformState>());
                poses.Add(pending.Desired);
            }
        }

        // Compiling forgets these, and nobody should lose the choice by that.
        internal static List<string> UndecidedPoses
        {
            get => new List<string>(_recoverySnapshotReady ? ProtectedConflictKeys : KeptPoses.Undecided);
            set
            {
                KeptPoses.Undecided.Clear();
                KeptPoses.Undecided.UnionWith(value);
            }
        }

        // Whether the pose the Session has now is still the one this Editor
        // last saw there, or came from here.
        internal static bool OnlyMovedHere(string sceneId, string objectId, TeamForgeTransformState before, TeamForgeTransformState now)
        {
            var key = ObjectKey(sceneId, objectId);
            return Authority.TransformSyncAvailable && !KeptPoses.Undecided.Contains(key) &&
                (now.ApproximatelyEquals(before) ||
                 (KeptPoses.Unanswered.TryGetValue(key, out var poses) && poses.Exists(now.ApproximatelyEquals)));
        }

        internal static void ShareKeptPose(TeamForgeHierarchyState shared, GameObject target)
        {
            // The draft kept when the connection ended has nothing to be
            // compared with: the shared pose did not change.
            if (TryRecoveryScope(out var scope) && !_transformRecovery.Remove(
                    TeamForgeTransformRecoveryStore.TargetKey(scope.Key, shared.SceneId, shared.ObjectId), out var error))
                TeamForgeDiagnostics.Warning(error);
            KeptPoses.Waiting[ObjectKey(shared.SceneId, shared.ObjectId)] = (target, shared.Transform.Clone());
            if (!(TargetFor(target) is { } selected)) return;
            using (FocusOn(selected))
            {
                _focus.KeptPose = true;
                _lastObservedState = shared.Transform.Clone();
                _lastConfirmedState = shared.Transform.Clone();
                _stateAtLockRequest = shared.Transform.Clone();
            }
        }

        // An object made here and moved before the Coordinator had it. One that
        // is selected is sent by its own tracking.
        internal static void ShareMovedSince(TeamForgeHierarchyState shared, GameObject target)
        {
            if (target == null || shared.Transform == null || !Authority.TransformSyncAvailable || TargetFor(target) != null ||
                shared.Transform.ApproximatelyEquals(OwnPose(target, shared.Transform))) return;
            ShareKeptPose(shared, target);
        }

        // Without the lock an edit is put back, as a teammate's lock allows no
        // other. This one was made when nobody could know: it stays, and asks
        // for the lock again once that is free.
        private static bool HoldKeptPose(string status)
        {
            if (!_focus.KeptPose || _selectedObject == null) return false;
            _focus.InitialAdmissionConnection = null;
            _pendingLockRequestId = string.Empty;
            _selectedLockGranted = false;
            _selectedLockExpiresAt = 0;
            SetStatus(status + " Your move is shared once it is free.");
            return true;
        }

        // The pose to compare with when this object starts being tracked.
        private static TeamForgeTransformState TakeKeptPose(GameObject target)
        {
            foreach (var pair in KeptPoses.Waiting)
            {
                if (pair.Value.Target != target) continue;
                KeptPoses.Waiting.Remove(pair.Key);
                return pair.Value.Shared;
            }
            return null;
        }

        // Someone selected the object that is being sent.
        private static void StopSendingKeptPose(GameObject selected)
        {
            StoreFocusedTarget();
            var sending = KeptPoses.Sending;
            if (ReferenceEquals(_focus, sending) || sending.Object == null || sending.Object != selected) return;
            var key = ObjectKey(sending.SceneId, sending.ObjectId);
            var shared = sending.LastObserved?.Clone();
            using (FocusOn(sending))
            {
                if (TrySendCurrentTransform(true)) shared = null;
                FinishTrackingTarget(false);
            }
            if (shared != null) KeptPoses.Waiting[key] = (selected, shared);
        }

        private static bool IsLockedByOther(string key)
        {
            var end = key.IndexOf('\n');
            return Authority.Locks.TryGet(key.Substring(0, end), key.Substring(end + 1), out var held) && held.ownerConnectionId != Authority.ConnectionId;
        }

        private static void WaitWithKeptPose()
        {
            var (target, shared, key) = (_selectedObject, _lastConfirmedState ?? _lastObservedState, ObjectKey(_selectedSceneId, _selectedObjectId));
            ResetSelectionTracking();
            if (target != null && shared != null) KeptPoses.Waiting[key] = (target, shared.Clone());
        }

        private static void SendKeptPoses()
        {
            if (!_recoverySnapshotReady || PlayModeActive || TeamForgeRemoteApplyScope.IsActive) return;
            var sending = KeptPoses.Sending;
            if (sending.Object == null)
            {
                if (KeptPoses.Waiting.Count == 0 || EditorApplication.timeSinceStartup < KeptPoses.NotBefore ||
                    Selection.gameObjects.Length > MaximumTrackedSelection) return;
                var next = default(KeyValuePair<string, (GameObject Target, TeamForgeTransformState Shared)>);
                foreach (var pair in KeptPoses.Waiting)
                {
                    // It goes out when that teammate is done.
                    if (IsLockedByOther(pair.Key) || TeamForgeAnimationPreview.DrivesPose(pair.Value.Target)) continue;
                    next = pair;
                    break;
                }
                if (next.Key == null) return;
                if (next.Value.Target == null || TargetFor(next.Value.Target) != null)
                {
                    KeptPoses.Waiting.Remove(next.Key);
                    return;
                }
                using (FocusOn(sending)) BeginTrackingTarget(next.Value.Target, true);
                if (KeptPoses.Waiting.Remove(next.Key)) // Refused, so not taken.
                    TeamForgeDiagnostics.Warning($"The move of '{next.Value.Target.name}' made while disconnected was not shared: {sending.Status}");
                return;
            }

            // A teammate selected it first. The move stays until they are done.
            if (IsLockedByOther(ObjectKey(sending.SceneId, sending.ObjectId)))
            {
                using (FocusOn(sending)) WaitWithKeptPose();
                return;
            }

            using (FocusOn(sending))
            {
                UpdateTrackedTarget();
                if (_selectedObject == null) return;
                if (_lockLimitRefused)
                {
                    WaitWithKeptPose();
                    KeptPoses.NotBefore = EditorApplication.timeSinceStartup + 5;
                    return;
                }
                var settled = !_dirty && !TeamForgeAnimationPreview.DrivesPose(_selectedObject) && string.IsNullOrEmpty(_pendingLockRequestId) && !_awaitingColliderScene &&
                    !HasPendingTransformForObject(_selectedSceneId, _selectedObjectId) && _lastObservedState != null &&
                    _lastObservedState.ApproximatelyEquals(TeamForgeTransformState.Capture(_selectedObject.transform));
                if (settled || _syncBlocked) FinishTrackingTarget(false);
            }
        }
    }
}
