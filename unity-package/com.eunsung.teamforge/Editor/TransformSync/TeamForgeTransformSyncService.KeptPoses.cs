using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Objects moved here while the connection was gone, that nobody else moved,
    // and those that an Editor tool, Revert or a drag of too many objects moved
    // without their being tracked (#1143). Each is locked, sent and released like
    // an object that is dragged, some at a time, without being selected. One that
    // is selected is sent by its own tracking.
    public static partial class TeamForgeTransformSyncService
    {
        // Its state, cleared as one.
        private static class KeptPoses
        {
            // Waiting to be sent, with the pose the Session has.
            internal static readonly Dictionary<string, (GameObject Target, TeamForgeTransformState Shared)> Waiting =
                new Dictionary<string, (GameObject, TeamForgeTransformState)>(StringComparer.Ordinal);
            internal static readonly TrackedTransformTarget[] Sending =
                Array.ConvertAll(new int[ItemsPerRateUnit], _ => new TrackedTransformTarget());
            // Changed since the last look, by whatever it was.
            internal static readonly HashSet<GameObject> Moved = new HashSet<GameObject>();
            internal static double NextLookAt, NextStartAt;
            // When the connection ended: poses it had not answered, which the
            // Session may have, until the Hierarchy is brought together with
            // it, and objects whose pose waited for a decision.
            internal static readonly Dictionary<string, List<TeamForgeTransformState>> Unanswered =
                new Dictionary<string, List<TeamForgeTransformState>>(StringComparer.Ordinal);
            internal static readonly HashSet<string> Undecided = new HashSet<string>(StringComparer.Ordinal);
            // The server grants no more locks for now.
            internal static double NotBefore;

            // As many locks or poses as one batch carries for the price of a message.
            private const int ItemsPerRateUnit = 16;
            internal const double SecondsBetween = 0.1, LookBudgetSeconds = 0.004, SendingSeconds = 10.0;
            internal const int EnoughWaiting = 8 * ItemsPerRateUnit;
            internal static bool IsIdle => Waiting.Count == 0 && Moved.Count == 0 && !Array.Exists(Sending, target => target.Object != null);
        }

        internal static bool HasDraftOf(string sceneId, string objectId) => _transformRecovery.Count > 0 && HasRecoveryReview(sceneId, objectId);

        internal static bool HasMovesToSend => !KeptPoses.IsIdle;

        private static bool IsSendingKeptPose => Array.IndexOf(KeptPoses.Sending, _focus) >= 0;

        private static void EndKeptPoses()
        {
            foreach (var sending in KeptPoses.Sending)
                using (FocusOn(sending)) ResetSelectionTracking();
            KeptPoses.Waiting.Clear();
            KeptPoses.Moved.Clear();
            KeptPoses.NotBefore = 0;
            foreach (var target in TrackedTargetSnapshot()) target.KeptPose = false;
            if (!_recoverySnapshotReady) return; // Nothing newer than at the last end.
            KeptPoses.Undecided.Clear();
            KeptPoses.Undecided.UnionWith(ProtectedConflictKeys);
            foreach (var pending in PendingOperationByRequestId.Values)
                if (pending.Desired != null) NoteUnanswered(ObjectKey(pending.SceneId, pending.ObjectId), pending.Desired);
        }

        private static void NoteUnanswered(string key, TeamForgeTransformState pose)
        {
            if (!KeptPoses.Unanswered.TryGetValue(key, out var poses)) KeptPoses.Unanswered.Add(key, poses = new List<TeamForgeTransformState>());
            poses.Add(pose);
        }

        // The Hierarchy is as the Session has it, so these are in it or never got there.
        internal static void ForgetUnanswered() => KeptPoses.Unanswered.Clear();

        [Serializable]
        internal sealed class UnansweredPose
        {
            public string key;
            public TeamForgeTransformState pose;
        }

        // For what is written down when scripts compile or a Scene is saved.
        internal static List<UnansweredPose> UnansweredPoses
        {
            get
            {
                var unanswered = new List<UnansweredPose>();
                foreach (var pair in KeptPoses.Unanswered)
                    foreach (var pose in pair.Value) unanswered.Add(new UnansweredPose { key = pair.Key, pose = pose });
                foreach (var pending in PendingOperationByRequestId.Values)
                    if (pending.Desired != null) unanswered.Add(new UnansweredPose { key = ObjectKey(pending.SceneId, pending.ObjectId), pose = pending.Desired });
                return unanswered;
            }
        }

        internal static void RestoreUnanswered(List<UnansweredPose> kept)
        {
            // An earlier version wrote none down.
            if (kept != null) foreach (var one in kept) NoteUnanswered(one.key, one.pose);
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
            // compared with: the shared pose did not change. Left there, it
            // would hold back every later move.
            if (TryRecoveryScope(out var scope) && !_transformRecovery.Remove(
                    TeamForgeTransformRecoveryStore.TargetKey(scope.Key, shared.SceneId, shared.ObjectId), out var error))
                TeamForgeDiagnostics.Warning(error);
            var pose = TeamForgeHierarchySyncService.SharedPoseFor(shared, target);
            if (pose.ApproximatelyEquals(OwnPose(target, pose))) return;
            KeptPoses.Waiting[ObjectKey(shared.SceneId, shared.ObjectId)] = (target, pose);
            if (!(TargetFor(target) is { } selected)) return;
            using (FocusOn(selected))
            {
                _focus.KeptPose = true;
                _lastObservedState = pose.Clone();
                _lastConfirmedState = pose.Clone();
                _stateAtLockRequest = pose.Clone();
            }
        }

        // An object made here and moved before the Coordinator had it. One that
        // is selected is sent by its own tracking.
        internal static void ShareMovedSince(TeamForgeHierarchyState shared, GameObject target)
        {
            if (target == null || shared.Transform == null || !Authority.TransformSyncAvailable || TargetFor(target) != null ||
                (TeamForgeHierarchySyncService.SharedPoseFor(shared, target) is { } pose && pose.ApproximatelyEquals(OwnPose(target, pose)))) return;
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

        // The lock ended by itself, and nobody else has it: the move goes on
        // once it is granted again. A teammate's move in between still counts.
        private static bool KeepPoseWithoutLock(string status)
        {
            if (_selectedObject == null || _lastConfirmedState == null || SelectedHasProtectedConflict() ||
                IsLockedByOther(ObjectKey(_selectedSceneId, _selectedObjectId)) ||
                _lastConfirmedState.ApproximatelyEquals(OwnPose())) return false;
            _focus.KeptPose = true;
            _lastObservedState = _lastConfirmedState.Clone();
            // A renewal that is still on its way asks for it already.
            var requested = _pendingLockRequestId;
            HoldKeptPose(status);
            _pendingLockRequestId = requested;
            return true;
        }

        // Sent before anybody could know that the lock had ended, also for
        // something that was deselected since.
        private static bool KeepsRefusedPose(PendingTransformOperation refused)
        {
            var key = ObjectKey(refused.SceneId, refused.ObjectId);
            if (refused.Review != null || ProtectedConflictKeys.Contains(key)) return false;
            if (refused.SceneId == _selectedSceneId && refused.ObjectId == _selectedObjectId)
                return _focus.KeptPose || KeepPoseWithoutLock("The lock had ended.") ||
                    (!IsLockedByOther(key) && _lastConfirmedState?.ApproximatelyEquals(OwnPose()) == true);
            if (KeptPoses.Waiting.ContainsKey(key)) return true;
            if (!TeamForgeObjectIdentity.TryResolveGameObject(refused.ObjectId, out var target) || target == null ||
                !(TeamForgeHierarchySyncService.SharedPoseOf(refused.SceneId, refused.ObjectId) is { } shared)) return false;
            if (!shared.ApproximatelyEquals(OwnPose(target, shared))) KeptPoses.Waiting[key] = (target, shared.Clone());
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
            var sending = selected == null ? null : Array.Find(KeptPoses.Sending, target => target.Object == selected);
            if (sending == null || ReferenceEquals(_focus, sending)) return;
            var key = ObjectKey(sending.SceneId, sending.ObjectId);
            var shared = sending.LastObserved?.Clone();
            using (FocusOn(sending))
            {
                if (TrySendCurrentTransform(true)) shared = null;
                FinishTrackingTarget(false);
            }
            if (shared != null) KeptPoses.Waiting[key] = (selected, shared);
        }

        private static (string SceneId, string ObjectId) SplitObjectKey(string key)
        {
            var end = key.IndexOf('\n');
            return (key.Substring(0, end), key.Substring(end + 1));
        }

        private static bool IsLockedByOther(string key)
        {
            var (sceneId, objectId) = SplitObjectKey(key);
            return Authority.Locks.TryGet(sceneId, objectId, out var held) && held.ownerConnectionId != Authority.ConnectionId;
        }

        // Deselected before its lock came, or before it could be sent.
        private static void NoteUnsentMove()
        {
            if (_wasConnected && !PlayModeActive && !IsSendingKeptPose && _selectedObject != null && _lastObservedState != null &&
                !_lastObservedState.ApproximatelyEquals(OwnPose())) KeptPoses.Moved.Add(_selectedObject);
        }

        private static void WaitWithKeptPose()
        {
            var (target, shared, key) = (_selectedObject, _lastConfirmedState ?? _lastObservedState, ObjectKey(_selectedSceneId, _selectedObjectId));
            ResetSelectionTracking();
            if (target != null && shared != null) KeptPoses.Waiting[key] = (target, shared.Clone());
        }

        private static readonly Dictionary<GameObject, string> DiagSaid = new Dictionary<GameObject, string>();
        private static void Say(GameObject target, string what)
        {
            if (target == null || (DiagSaid.TryGetValue(target, out var last) && last == what)) return;
            DiagSaid[target] = what;
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "DIAG kept {0}: {1}", target.name, what);
        }

        private static void NoteMoves(ref ObjectChangeEventStream stream)
        {
            var raw = "";
            for (var diag = 0; diag < stream.length; diag++)
            {
                var kind = stream.GetEventType(diag);
                UnityEngine.Object what = null;
                var id = "";
                if (kind == ObjectChangeKind.ChangeGameObjectOrComponentProperties) { stream.GetChangeGameObjectOrComponentPropertiesEvent(diag, out var one); what = TeamForgeHierarchySyncService.ObjectOf(one); }
                else if (kind == ObjectChangeKind.ChangeGameObjectStructure) { stream.GetChangeGameObjectStructureEvent(diag, out var one); what = TeamForgeHierarchySyncService.ObjectOf(one); }
                else if (kind == ObjectChangeKind.ChangeGameObjectStructureHierarchy) { stream.GetChangeGameObjectStructureHierarchyEvent(diag, out var one); what = TeamForgeHierarchySyncService.ObjectOf(one); }
                raw += " " + kind + " " + id + " " + (what == null ? "null" : what.name + "." + what.GetType().Name) + ";";
            }
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "DIAG raw{0}", raw);
            for (var diag = 0; diag < stream.length; diag++)
                if (stream.GetEventType(diag) == ObjectChangeKind.ChangeGameObjectOrComponentProperties)
                {
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(diag, out var seen);
                    if (TeamForgeHierarchySyncService.ObjectOf(seen) is Transform place) Say(place.gameObject, "event connected " + _wasConnected + " remote " + TeamForgeRemoteApplyScope.IsActive + " " + place.localPosition);
                }
            if (!_wasConnected || PlayModeActive || TeamForgeRemoteApplyScope.IsActive) return;
            for (var index = 0; index < stream.length; index++)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
                        // A Canvas that goes into the world keeps the size and place that this Editor's Game view gave it.
                        if (TeamForgeHierarchySyncService.ObjectOf(change) is Component moved && (moved is Transform || moved is Canvas)) KeptPoses.Moved.Add(moved.gameObject);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        // Its first UI Component gives it a layout, and not always the same one:
                        // that of an object with a Sprite Renderer has its size.
                        stream.GetChangeGameObjectStructureEvent(index, out var structure);
                        if (TeamForgeHierarchySyncService.ObjectOf(structure) is GameObject { transform: RectTransform layout } && layout.drivenByObject == null)
                            KeptPoses.Moved.Add(layout.gameObject);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        // A Prefab instance was reverted, for example. What a layout places
                        // is placed by the layout of each Editor.
                        stream.GetChangeGameObjectStructureHierarchyEvent(index, out var tree);
                        if (!(TeamForgeHierarchySyncService.ObjectOf(tree) is GameObject root)) break;
                        foreach (var part in root.GetComponentsInChildren<Transform>(true))
                            if (!(part is RectTransform rect && rect.drivenByObject != null)) KeptPoses.Moved.Add(part.gameObject);
                        break;
                }
            }
        }

        // What teammates do not have yet. A teammate's own move is as shared.
        private static void QueueMoves(bool all = false)
        {
            var now = EditorApplication.timeSinceStartup;
            if (KeptPoses.Moved.Count == 0 || !TeamForgeHierarchySyncService.SnapshotReady || (!all && now < KeptPoses.NextLookAt)) return;
            KeptPoses.NextLookAt = now + KeptPoses.SecondsBetween;
            var end = now + KeptPoses.LookBudgetSeconds;
            var isTooLarge = Selection.gameObjects.Length > MaximumTrackedSelection;
            KeptPoses.Moved.RemoveWhere(target => (all || (KeptPoses.Waiting.Count < KeptPoses.EnoughWaiting && EditorApplication.timeSinceStartup < end)) &&
                (target == null || Queue(target, isTooLarge)));
        }

        // False to look at it again.
        private static bool Queue(GameObject target, bool isTooLarge)
        {
            if (!TeamForgeHierarchySyncService.TryFindSharedRow(target, out var shared) || shared.Transform == null) { Say(target, "no row"); return true; }
            var key = ObjectKey(shared.SceneId, shared.ObjectId);
            if (KeptPoses.Waiting.ContainsKey(key)) { Say(target, "waits already"); return true; }
            // An answer on its way can be this very move. One to another parent takes the pose along.
            if (HasPendingTransformForObject(shared.SceneId, shared.ObjectId) || TargetFor(shared.SceneId, shared.ObjectId) is { } busy && TargetFor(target) != busy ||
                TeamForgeHierarchySyncService.IsReconciliationPendingFor(shared.SceneId, shared.ObjectId, target)) { Say(target, "later pending " + HasPendingTransformForObject(shared.SceneId, shared.ObjectId) + " reconciling " + TeamForgeHierarchySyncService.IsReconciliationPendingFor(shared.SceneId, shared.ObjectId, target)); return false; }
            var before = TeamForgeHierarchySyncService.SharedPoseFor(shared, target);
            var pose = OwnPose(target, before);
            Say(target, "queue same " + before.ApproximatelyEquals(pose) + " protected " + ProtectedConflictKeys.Contains(key) + " keeping " + RecoverableTransformConflicts.IsKeepingLocal(shared.SceneId, shared.ObjectId) + " review " + HasRecoveryReview(shared.SceneId, shared.ObjectId) + " tracked " + (TargetFor(target) != null) + " selected " + Selection.Contains(target) + " " + pose.LocalPosition + " " + pose.AnchoredPosition + " shared " + before.LocalPosition + " " + before.AnchoredPosition);
            // What needs a decision keeps its draft.
            if (before.ApproximatelyEquals(pose) || ProtectedConflictKeys.Contains(key) ||
                RecoverableTransformConflicts.IsKeepingLocal(shared.SceneId, shared.ObjectId)) return true;
            if (HasRecoveryReview(shared.SceneId, shared.ObjectId))
            {
                TeamForgeAssetEditService.Notice("draft of " + key,
                    $"'{target.name}' is not shared: an earlier move of it never reached teammates and waits for you in Window → TeamForge → Session Recovery.",
                    $"'{target.name}'은(는) 공유되지 않고 있어요. 전에 옮겼다가 팀원에게 못 보낸 위치가 남아 있어요. Window → TeamForge → Session Recovery에서 그 위치로 옮기거나 그 기록을 버리면 다시 공유돼요.");
                return true;
            }
            TeamForgeDifferences.Remove("draft of " + key);
            if (TargetFor(target) is { } tracked)
            {
                // Moved and selected in one step, so tracking took it for the shared pose.
                using (FocusOn(tracked))
                    if (!_syncBlocked && _lastObservedState != null && _lastObservedState.ApproximatelyEquals(pose) &&
                        !(RecoveryShared.TryGetValue(key, out var reviewed) && reviewed.PreservedReviewEdit != null))
                    {
                        _lastObservedState = before.Clone();
                        _lastConfirmedState = before.Clone();
                        _stateAtLockRequest = before.Clone();
                    }
            }
            // Tracking said why a selected one is not shared.
            else if (isTooLarge || !Selection.Contains(target)) KeptPoses.Waiting[key] = (target, before);
            return true;
        }

        private static void SendKeptPoses()
        {
            if (!_recoverySnapshotReady || PlayModeActive || TeamForgeRemoteApplyScope.IsActive) return;
            QueueMoves();
            var free = new List<TrackedTransformTarget>();
            foreach (var sending in KeptPoses.Sending)
            {
                if (sending.Object != null) ContinueKeptPose(sending);
                if (sending.Object == null) free.Add(sending);
            }
            var now = EditorApplication.timeSinceStartup;
            if (KeptPoses.Waiting.Count == 0 || now < KeptPoses.NotBefore || now < KeptPoses.NextStartAt) return;
            KeptPoses.NextStartAt = now + KeptPoses.SecondsBetween;
            // Without batches each takes messages of its own. With them, the selection needs its locks.
            var room = TeamForgeConnectionService.RealtimeBatchAvailable
                ? TeamForgeConnectionService.MaxLocksPerConnection - TrackedSelectionCount - (KeptPoses.Sending.Length - free.Count)
                : 1 - (KeptPoses.Sending.Length - free.Count);
            foreach (var pair in new List<KeyValuePair<string, (GameObject Target, TeamForgeTransformState Shared)>>(KeptPoses.Waiting))
            {
                if (free.Count == 0 || room <= 0) return;
                var (sceneId, objectId) = SplitObjectKey(pair.Key);
                var target = pair.Value.Target;
                // Play Mode built the Scene again.
                if (target == null && TeamForgeObjectIdentity.TryResolveGameObject(objectId, out target)) KeptPoses.Waiting[pair.Key] = (target, pair.Value.Shared);
                if (target == null || TargetFor(target) != null)
                {
                    Say(target, "tracked instead");
                    KeptPoses.Waiting.Remove(pair.Key);
                    continue;
                }
                // It goes out when that teammate is done, or what it depends on is settled.
                if (IsLockedByOther(pair.Key) || TeamForgeAnimationPreview.DrivesPose(target) || !TeamForgeColliderSyncService.IsSceneEditReady(sceneId) ||
                    TeamForgeHierarchySyncService.IsReconciliationPendingFor(sceneId, objectId, target)) { Say(target, "held locked " + IsLockedByOther(pair.Key) + " preview " + TeamForgeAnimationPreview.DrivesPose(target) + " ready " + TeamForgeColliderSyncService.IsSceneEditReady(sceneId)); continue; }
                if (HasRecoveryReview(sceneId, objectId) || (TeamForgeHierarchySyncService.SharedPoseOf(sceneId, objectId) is { } pose && pose.ApproximatelyEquals(OwnPose(target, pose))))
                {
                    Say(target, "same as shared or review " + HasRecoveryReview(sceneId, objectId));
                    KeptPoses.Waiting.Remove(pair.Key);
                    continue;
                }
                // It, or what it is in, was put there a moment ago and has no name for teammates yet.
                if (ResolveTransformSelectionIdentity(target).Rejection is TeamForgeTransformSelectionRejection.ObjectIdentityUnavailable or
                    TeamForgeTransformSelectionRejection.ParentIdentityUnavailable)
                {
                    Say(target, "identity " + ResolveTransformSelectionIdentity(target).Rejection);
                    if (TeamForgeHierarchySyncService.SharedPoseOf(sceneId, objectId) == null) KeptPoses.Waiting.Remove(pair.Key);
                    continue;
                }
                var sending = free[free.Count - 1];
                free.RemoveAt(free.Count - 1);
                sending.KeptUntil = now + KeptPoses.SendingSeconds;
                room--;
                using (FocusOn(sending)) BeginTrackingTarget(target, true);
                Say(target, "sending " + sending.Status);
                if (KeptPoses.Waiting.Remove(pair.Key)) // Refused, so not taken.
                    TeamForgeAssetEditService.Notice("move " + pair.Key, $"The move of '{target.name}' was not shared: {sending.Status}",
                        $"'{target.name}'을(를) 옮긴 것은 공유되지 않았습니다. 다시 옮기면 공유됩니다.");
            }
        }

        // Each sends one pose and lets go. What moves on after that is noted again.
        private static void ContinueKeptPose(TrackedTransformTarget sending)
        {
            using (FocusOn(sending))
            {
                // A teammate selected it first. The move stays until they are done.
                if (IsLockedByOther(ObjectKey(_selectedSceneId, _selectedObjectId)))
                {
                    WaitWithKeptPose();
                    return;
                }
                if (_selectedLockGranted && !HasPendingTransformForObject(_selectedSceneId, _selectedObjectId) &&
                    (_syncBlocked || (_lastConfirmedState != null && !_lastConfirmedState.ApproximatelyEquals(_stateAtLockRequest)) ||
                     (_lastObservedState != null && _lastObservedState.ApproximatelyEquals(OwnPose())) || HasRecoveryReview(_selectedSceneId, _selectedObjectId)))
                {
                    FinishTrackingTarget(false);
                    return;
                }
                if (!HasPendingTransformForObject(_selectedSceneId, _selectedObjectId)) UpdateTrackedTarget();
                if (_selectedObject == null) return;
                if (_lockLimitRefused)
                {
                    WaitWithKeptPose();
                    KeptPoses.NotBefore = EditorApplication.timeSinceStartup + 5;
                }
                else if (_syncBlocked) FinishTrackingTarget(false);
                // Others get their turn when this one cannot go.
                else if (_awaitingColliderScene || IsHierarchyReconciliationInProgress() || EditorApplication.timeSinceStartup > sending.KeptUntil) StopSending();
            }
        }

        // The rest waits, and its lock is free for another object.
        private static void StopSending()
        {
            var (sceneId, objectId, granted) = (_selectedSceneId, _selectedObjectId, _selectedLockGranted);
            WaitWithKeptPose();
            if (granted) SendLockReleaseFor(sceneId, objectId, leavingSelection: true);
        }

        // Each selected object needs a lock too.
        private static void MakeRoomForSelection(int selected)
        {
            if (selected > MaximumTrackedSelection) return;
            var room = MaximumTrackedSelection - selected;
            foreach (var sending in KeptPoses.Sending)
                if (sending.Object != null && --room < 0)
                    using (FocusOn(sending)) StopSending();
        }
    }
}
