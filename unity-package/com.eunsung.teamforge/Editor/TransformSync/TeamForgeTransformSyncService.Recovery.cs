using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeTransformSyncService
    {
        private static TeamForgeTransformRecoveryStore _transformRecovery = new TeamForgeTransformRecoveryStore(
            Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "TransformRecovery-v1.json"));
        private static readonly Dictionary<string, RecoverySharedState> RecoveryShared = new Dictionary<string, RecoverySharedState>(StringComparer.Ordinal);
        private static TeamForgeTransformRecoveryScope _lastRecoveryScope;
        // The scope of now, and what it was made from.
        private static (TeamForgeTransformRecoveryScope Scope, object Source) _currentScope;
        private static string _lastRecoveryEpoch;
        private static bool _recoverySnapshotReady;
        private sealed class RecoverySharedState
        {
            internal TeamForgeTransformState Pose, PreservedReviewEdit;
            internal long Revision;
            internal string ParentId;
        }
        [Serializable] private sealed class RecoveryTransformCommand : ProtocolEnvelope
        {
            public string operationId, userId, sceneId, objectId;
            public long baseRevision, expectedTransformRevision;
            public TeamForgeVector3Dto localPosition, localScale;
            public TeamForgeQuaternionDto localRotation;
            public bool hasRectLayout;
            public TeamForgeRectLayoutDto rectLayout = new TeamForgeRectLayoutDto();
        }
        private sealed class ReviewedTransformSubmission
        {
            internal GameObject Target;
            internal string ConnectionId;
            internal RecoveryTransformCommand Command;
            internal bool LayoutWriteDeclined;
            internal TeamForgeTransformState CheckpointedEdit;
        }
        internal static string TransformRecoveryArchiveError { get; private set; } = string.Empty;
        private static void InitializeTransformRecovery()
        {
            if (!_transformRecovery.Load(out var error)) TeamForgeDiagnostics.Warning(error);
            TransformRecoveryArchiveError = error;
        }
        internal static IReadOnlyList<TeamForgeTransformRecoveryRow> RecoveryRows() => _transformRecovery.Rows();
        internal static IDisposable SaveRecoveryTogether() => _transformRecovery.Together();
        internal static bool TryReparentRecoveryRevision(string sceneId, string objectId, out long revision)
        {
            revision = 0;
            if (!_recoverySnapshotReady || HasPendingTransformForObject(sceneId, objectId)) return false;
            if (RecoveryShared.TryGetValue(ObjectKey(sceneId, objectId), out var shared)) revision = shared.Revision;
            return true;
        }
        private static bool TryRecoveryScope(out TeamForgeTransformRecoveryScope scope)
        {
            scope = null;
            // Each object of a drag asks several times.
            var source = (TeamForgeProjectService.DescriptorIdentity, TeamForgeProjectService.Registry.BaselineIdentity, TeamForgeProjectService.State,
                TeamForgeConnectionService.ConnectionId, TeamForgeConnectionService.DurableSessionId, TeamForgeConnectionService.Settings.ProjectId, TeamForgeConnectionService.Settings.SessionId);
            var isReady = TeamForgeConnectionService.State == TeamForgeConnectionState.Connected && TeamForgeConnectionService.DurableSessionRecoveryAvailable &&
                TeamForgeConnectionService.ProjectTransferAvailable && TeamForgeProjectService.RegistrySnapshotReceived;
            if (isReady && source.Equals(_currentScope.Source))
            {
                scope = _currentScope.Scope;
                return true;
            }
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out _)) return false;
            scope = new TeamForgeTransformRecoveryScope { projectId = pin.ProjectId, sessionId = pin.SessionId,
                projectUuid = pin.ProjectUuid, baselineRevision = pin.BaselineRevision, manifestHash = pin.ManifestHash,
                descriptorHash = pin.DescriptorHash, durableSessionId = TeamForgeConnectionService.DurableSessionId };
            if (!scope.IsValid) return false;
            scope.KeepKey();
            if (isReady) _currentScope = (scope, source);
            return true;
        }
        private static bool HasRecoveryReview(string sceneId, string objectId)
        {
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable) return false;
            if (TryRecoveryScope(out var scope))
            { _lastRecoveryScope = scope; _lastRecoveryEpoch = TeamForgeConnectionService.AuthorityEpoch; }
            return scope != null && _transformRecovery.NeedsReview(scope.Key, sceneId, objectId);
        }
        private static bool ArchiveTransformIntent(TeamForgeTransformState desired, string operationId,
            bool review, out string key, out string error)
        {
            key = null; error = string.Empty;
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable && (Authority.IsConnected || _lastRecoveryScope == null)) return true;
            if (TryRecoveryScope(out var scope))
            { _lastRecoveryScope = scope; _lastRecoveryEpoch = TeamForgeConnectionService.AuthorityEpoch; }
            else if (!Authority.IsConnected) scope = _lastRecoveryScope;
            if (scope == null || !TeamForgeTransformRecoveryRow.ValidPose(desired) || _selectedObject == null ||
                !TryGetSceneId(_selectedObject, out var sceneId) || sceneId != _selectedSceneId ||
                !Baseline.TryGetCanonicalObjectId(sceneId, _selectedObject, out var objectId) || objectId != _selectedObjectId ||
                !Baseline.TryGetCanonicalParentObjectId(sceneId, _selectedObject, out var parentId) ||
                !Baseline.MatchesParent(sceneId, objectId, parentId))
            { error = "A verified durable source and exact Transform target are required before preserving or sharing this pose."; return false; }
            RecoveryShared.TryGetValue(ObjectKey(sceneId, objectId), out var shared);
            var row = new TeamForgeTransformRecoveryRow { scope = scope, sceneId = sceneId, scenePath = _selectedObject.scene.path,
                objectId = objectId, parentObjectId = parentId, authorityEpoch = _lastRecoveryEpoch,
                operationId = operationId ?? string.Empty, desired = desired.Clone(), before = shared?.Pose.Clone() ?? _lastConfirmedState?.Clone(), needsReview = review };
            key = row.Key;
            if (_transformRecovery.TryGet(key, out var previous))
            {
                row.needsReview |= previous.needsReview;
                if (string.IsNullOrEmpty(operationId)) row.operationId = previous.operationId;
            }
            if (shared != null) shared.PreservedReviewEdit = null;
            return _transformRecovery.Put(row, out error);
        }
        private static void PreserveCurrentRecoveryIntent(bool review)
        {
            if (_selectedObject == null || TeamForgeRemoteApplyScope.IsActive || TeamForgeAnimationPreview.DrivesPose(_selectedObject)) return;
            var current = TeamForgeTransformState.Capture(_selectedObject.transform);
            if (current == null) return;
            // This exact edit was already checkpointed at receipt time. A
            // passive save or deselection must not recreate a discarded row.
            if (_lastObservedState != null &&
                RecoveryShared.TryGetValue(ObjectKey(_selectedSceneId, _selectedObjectId), out var shared) &&
                ReferenceEquals(shared.PreservedReviewEdit, _lastObservedState) &&
                StillAtReviewedPose(_selectedObject.transform, _lastObservedState) &&
                !HasPendingTransformForObject(_selectedSceneId, _selectedObjectId)) return;
            // A reviewed request leaves the native pose untouched until acceptance.
            // Match the receipt's exact edit check on save/deselect too; otherwise
            // accepting the old request can retire a newer, sub-threshold edit.
            PendingTransformOperation reviewed = null;
            foreach (var pending in PendingOperationByRequestId.Values)
            {
                if (pending.SceneId != _selectedSceneId || pending.ObjectId != _selectedObjectId ||
                    pending.RecoveryKey == null || pending.LiveAtSend == null) continue;
                if (pending.Review != null && ReferenceEquals(_selectedObject, pending.Review.Target))
                {
                    if (!StillAtReviewedPose(_selectedObject.transform, pending.LiveAtSend))
                    { reviewed = pending; continue; }
                    if (Authority.IsConnected) RestoreRevertedReviewCheckpoint(pending);
                    return;
                }
                if (current.ApproximatelyEquals(pending.LiveAtSend)) return;
            }
            var changed = _lastConfirmedState != null && !_lastConfirmedState.ApproximatelyEquals(current);
            if (!changed && !HasPendingTransformForObject(_selectedSceneId, _selectedObjectId)) return;
            if (!ArchiveTransformIntent(current, null, review, out var key, out var error)) SetStatus(error);
            if (reviewed != null && key == reviewed.RecoveryKey) reviewed.Review.CheckpointedEdit = current;
        }

        // Only the edit captured by this pending review can become obsolete
        // when the exact original pose returns. Never replace another draft.
        private static bool IsRevertedReviewCheckpoint(PendingTransformOperation pending,
            TeamForgeTransformRecoveryRow row, GameObject target, string epoch)
        {
            var edit = pending.Review?.CheckpointedEdit;
            return edit != null && !PlayModeActive && pending.Desired != null && pending.LiveAtSend != null &&
                ReferenceEquals(target, pending.Review.Target) && row.operationId == pending.OperationId &&
                row.authorityEpoch == epoch &&
                StillAtReviewedPose(target.transform, pending.LiveAtSend) &&
                ExactlySameReviewedPose(row.desired, edit);
        }

        private static bool RestoreRevertedReviewCheckpoint(PendingTransformOperation pending)
        {
            if (pending.Review?.CheckpointedEdit == null) return false;
            TeamForgeTransformRecoveryRow row;
            GameObject target;
            string epoch;
            if (Authority.IsConnected)
            {
                if (pending.Review.ConnectionId != Authority.ConnectionId ||
                    !TryRecoveryTarget(pending.RecoveryKey, out row, out target, out _, out _, out _)) return false;
                epoch = TeamForgeConnectionService.AuthorityEpoch;
            }
            else
            {
                // Transport loss clears live authority before local checkpointing.
                // Only the original object and its last verified scope can qualify.
                if (!_transformRecovery.TryGet(pending.RecoveryKey, out row) ||
                    row.scope.Key != _lastRecoveryScope?.Key || row.sceneId != pending.SceneId ||
                    row.objectId != pending.ObjectId ||
                    !TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out target) || target == null ||
                    row.scenePath != target.scene.path ||
                    !TryGetSceneId(target, out var sceneId) || sceneId != row.sceneId ||
                    PrefabStageUtility.GetPrefabStage(target) != null ||
                    !Baseline.Contains(sceneId, row.objectId) ||
                    !Baseline.MatchesParent(sceneId, row.objectId, row.parentObjectId)) return false;
                // The connection epoch has already retired its canonical IDs.
                // Resolve the recorded parent directly instead of asking which
                // ID a future network update would use.
                var parent = target.transform.parent;
                if (parent == null ? !string.IsNullOrEmpty(row.parentObjectId) :
                    !TeamForgeObjectIdentity.TryResolveGameObject(row.parentObjectId, out var priorParent) ||
                    !ReferenceEquals(parent.gameObject, priorParent)) return false;
                epoch = _lastRecoveryEpoch;
            }
            if (!IsRevertedReviewCheckpoint(pending, row, target, epoch)) return false;
            row.desired = pending.Desired.Clone();
            row.needsReview = true;
            if (!_transformRecovery.Put(row, out var error)) SetStatus(error);
            else pending.Review.CheckpointedEdit = null;
            return true;
        }

        private static bool ApplyAcceptedReview(PendingTransformOperation pending, TeamForgeTransformRecoveryRow row,
            GameObject target, TeamForgeTransformState state, bool afterDeselect)
        {
            var reverted = pending.Review.ConnectionId == Authority.ConnectionId &&
                IsRevertedReviewCheckpoint(pending, row, target, TeamForgeConnectionService.AuthorityEpoch);
            if (afterDeselect && !reverted && !TeamForgeTransformRecoveryRow.MatchesReview(row.desired, pending.Desired)) return false;
            if (!TeamForgeTransformState.ApplyReviewedRemote(target, state, keepLocalUndoWhenUnchanged: afterDeselect))
            {
                if (state.HasRectLayout) pending.Review.LayoutWriteDeclined = true;
                return false;
            }
            // Normal matching poses retire in ObserveRecoveryTransform. A reverted
            // intermediate must not block an accepted pose on a failed disk write.
            if (reverted && !TeamForgeTransformRecoveryRow.MatchesReview(row.desired, state) &&
                !_transformRecovery.Remove(pending.RecoveryKey, out _))
                TeamForgeDiagnostics.Warning("The reviewed Transform was accepted, but its prior checkpoint could not be retired.");
            return true;
        }

        private static void PreserveRecoveryBeforeEndingScope()
        {
            ForEachTrackedTarget(() => PreserveCurrentRecoveryIntent(true));
            // A locked Inspector can revert the intermediate edit after selection
            // moved elsewhere. Only revisit edits checkpointed by a pending review.
            if (!TeamForgeRemoteApplyScope.IsActive && PendingOperationByRequestId.Count > 0)
                foreach (var pending in new List<PendingTransformOperation>(PendingOperationByRequestId.Values))
                    if (pending.Review?.CheckpointedEdit != null &&
                        (!Authority.IsConnected || TargetFor(pending.SceneId, pending.ObjectId) == null))
                        RestoreRevertedReviewCheckpoint(pending);
            foreach (var row in _transformRecovery.Rows())
            {
                if (!row.needsReview) { row.needsReview = true; if (!_transformRecovery.Put(row, out var error)) SetStatus(error); }
            }
        }
        private static void OnRecoveryConnectionChanged(bool connected, bool wasConnected)
        {
            if (!connected && wasConnected) PreserveRecoveryBeforeEndingScope();
            if (connected != wasConnected)
            {
                RecoveryShared.Clear(); _recoverySnapshotReady = false;
                if (connected) { _lastRecoveryScope = null; _lastRecoveryEpoch = null; }
            }
        }
        private static void BeforeTransformAssemblyReload()
        { PreserveRecoveryBeforeEndingScope(); PersistBaseline(); }
        private static void OnTransformSceneSaved(Scene scene)
        {
            var tracked = TrackedTargetSnapshot();
            if (TeamForgeConnectionService.DurableSessionRecoveryAvailable && tracked.Length > 0 &&
                Array.TrueForAll(tracked, target => target.Object.scene == scene))
            {
                // Saving does not end this selection or flush a late network
                // write. Revalidate its saved aliases on the next ordinary tick.
                ForEachTrackedTarget(() => { PreserveCurrentRecoveryIntent(false); _nextIdentityValidationAt = 0; });
                return;
            }
            OnSelectionChanged();
        }

        private static void ObserveRecoveryHierarchy(TeamForgeHierarchyState state)
        {
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable || state?.Transform == null) return;
            var key = ObjectKey(state.SceneId, state.ObjectId);
            if (!RecoveryShared.TryGetValue(key, out var current))
                RecoveryShared[key] = new RecoverySharedState { Pose = state.Transform.Clone(), Revision = 0, ParentId = state.ParentObjectId ?? string.Empty };
            else
            {
                if (current.Revision > 0 && (!current.Pose.ApproximatelyEquals(state.Transform) || current.ParentId != state.ParentObjectId))
                    current.Revision = state.HierarchyRevision;
                current.Pose = state.Transform.Clone(); current.ParentId = state.ParentObjectId ?? string.Empty;
            }
        }
        private static void ObserveRecoveryTransform(TransformAppliedMessage message, TeamForgeTransformState state)
        {
            // It was moved again.
            TeamForgeAssetEditService.TakeBack("move " + ObjectKey(message.sceneId, message.objectId));
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable) return;
            var key = ObjectKey(message.sceneId, message.objectId);
            if (!RecoveryShared.TryGetValue(key, out var shared))
                RecoveryShared[key] = shared = new RecoverySharedState { ParentId = string.Empty };
            if (shared.Revision > message.serverRevision) return;
            shared.Pose = state.Clone(); shared.Revision = message.serverRevision;
            if (!TryRecoveryScope(out var scope)) return;
            _lastRecoveryScope = scope; _lastRecoveryEpoch = TeamForgeConnectionService.AuthorityEpoch;
            // The authority may have accepted an exact layout the local Editor
            // could not write. Keep only this own reviewed draft for another review.
            if (state.HasRectLayout && PendingOperationByRequestId.TryGetValue(message.requestId ?? string.Empty, out var pending) &&
                pending.Review?.LayoutWriteDeclined == true && pending.OperationId == message.operationId &&
                pending.SceneId == message.sceneId && pending.ObjectId == message.objectId) return;
            if (!_transformRecovery.ConfirmShared(scope.Key, message.sceneId, message.objectId, state, out var error)) SetStatus(error);
        }
        private static void BeforeRecoveryReceipt(TransformAppliedMessage message, TeamForgeTransformState state)
        {
            if (!PendingOperationByRequestId.TryGetValue(message.requestId ?? string.Empty, out var pending) ||
                pending.OperationId != message.operationId || pending.SceneId != message.sceneId || pending.ObjectId != message.objectId) return;
            if (_selectedObject != null && _selectedSceneId == pending.SceneId && _selectedObjectId == pending.ObjectId)
            {
                if (pending.Review != null && !ReferenceEquals(_selectedObject, pending.Review.Target)) return;
                var live = _selectedObject.transform;
                var current = TeamForgeTransformState.Capture(live);
                var newerEdit = current != null && !TeamForgeAnimationPreview.DrivesPose(_selectedObject) && pending.LiveAtSend != null && (pending.Review != null
                    ? !StillAtReviewedPose(live, pending.LiveAtSend)
                    : !current.ApproximatelyEquals(pending.LiveAtSend));
                // In a drag every answer finds a newer pose, and the next message has it. Only a reviewed
                // one was meant to be the last.
                if (newerEdit && !ArchiveTransformIntent(current, null, pending.Review != null, out _, out var captureError))
                { SetStatus(captureError); return; }
                if (pending.Review != null && pending.Desired != null && TeamForgeTransformRecoveryRow.MatchesReview(pending.Desired, state))
                {
                    if (newerEdit)
                    {
                        // The receipt still advances shared/confirmed state. Keep the newer
                        // native edit and Undo; do not echo it even if review is discarded.
                        _lastObservedState = current;
                        if (RecoveryShared.TryGetValue(ObjectKey(pending.SceneId, pending.ObjectId), out var shared))
                            shared.PreservedReviewEdit = current;
                        _dirty = false;
                        SetStatus(TeamForgeTransformRecoveryRow.MatchesReview(current, state)
                            ? "Recovery Transform accepted by the Coordinator. Saving the Scene remains a separate action."
                            : "The recovered pose was accepted. Review the newer local pose in Session Recovery.");
                        return;
                    }
                    if (!TryRecoveryTarget(pending.RecoveryKey, out var row, out var target, out _, out _, out _) ||
                        target != _selectedObject || !ApplyAcceptedReview(pending, row, target, state, afterDeselect: false))
                    {
                        SetStatus("The Coordinator accepted the recovered pose. Review the current local target before applying it.");
                        return;
                    }
                    _lastObservedState = state.Clone(); _lastConfirmedState = state.Clone(); _dirty = false;
                    SetStatus("Recovery Transform accepted by the Coordinator. Saving the Scene remains a separate action.");
                }
            }
            else if (pending.Review != null)
            {
                ApplyReviewedPoseAfterDeselect(pending, message, state);
            }
        }

        // A reviewed submission is not optimistic. Its own receipt normally never
        // reaches the remote-apply path, even if another selection is now active.
        private static void ApplyReviewedPoseAfterDeselect(PendingTransformOperation pending,
            TransformAppliedMessage message, TeamForgeTransformState state)
        {
            var review = pending.Review;
            var command = review.Command;
            if (review.Target == null || PlayModeActive || review.ConnectionId != Authority.ConnectionId ||
                message.userId != command.userId || message.baseRevision != command.baseRevision ||
                message.serverRevision != command.baseRevision + 1 || !TeamForgeTransformRecoveryRow.MatchesReview(pending.Desired, state) ||
                ProtectedConflictKeys.Contains(ObjectKey(pending.SceneId, pending.ObjectId)) ||
                RecoverableTransformConflicts.IsKeepingLocal(pending.SceneId, pending.ObjectId) ||
                TeamForgeHierarchySyncService.IsAwaitingReopenTransform(pending.SceneId) ||
                !TryRecoveryTarget(pending.RecoveryKey, out var row, out var target, out var shared, out var revision, out _) ||
                !ReferenceEquals(target, review.Target) || revision != command.expectedTransformRevision ||
                row.operationId != command.operationId || row.authorityEpoch != TeamForgeConnectionService.AuthorityEpoch ||
                !shared.ApproximatelyEquals(pending.LiveAtSend)) return;

            // Do not touch newer edits (including their Undo), or the newly
            // selected object's tracking, even when the reviewed pose was accepted.
            if (StillAtReviewedPose(target.transform, pending.LiveAtSend))
                ApplyAcceptedReview(pending, row, target, state, afterDeselect: true);
        }

        // Even an edit below the network send threshold belongs to the local Undo stack.
        private static bool StillAtReviewedPose(Transform live, TeamForgeTransformState atSend) =>
            ExactlySameReviewedPose(TeamForgeTransformState.Capture(live), atSend);

        private static bool ExactlySameReviewedPose(TeamForgeTransformState now, TeamForgeTransformState earlier)
        {
            if (now == null || earlier == null || now.HasRectLayout != earlier.HasRectLayout ||
                !now.LocalRotation.Equals(earlier.LocalRotation) || !now.LocalScale.Equals(earlier.LocalScale)) return false;
            if (!earlier.HasRectLayout) return now.LocalPosition.Equals(earlier.LocalPosition);
            return now.SameAuthoredLayout(earlier);
        }

        private static void MarkRejectedRecovery(PendingTransformOperation pending)
        {
            if (RestoreRevertedReviewCheckpoint(pending)) return;
            if (pending.RecoveryKey != null && _transformRecovery.TryGet(pending.RecoveryKey, out var row))
            { row.needsReview = true; if (!_transformRecovery.Put(row, out var error)) SetStatus(error); }
        }
        internal static bool TryRecoveryShared(string key, out TeamForgeTransformState pose, out long revision)
        {
            pose = null; revision = 0;
            if (!_recoverySnapshotReady || !_transformRecovery.TryGet(key, out var row) || !TryRecoveryScope(out var scope) ||
                row.scope.Key != scope.Key || !RecoveryShared.TryGetValue(ObjectKey(row.sceneId, row.objectId), out var shared)) return false;
            pose = shared.Pose.Clone(); revision = shared.Revision; return true;
        }
        private static bool TryRecoveryTarget(string key, out TeamForgeTransformRecoveryRow row, out GameObject target,
            out TeamForgeTransformState shared, out long revision, out string error)
        {
            target = null; shared = null; revision = 0; error = TeamForgeEditorLanguage.T(
                "Wait for the current durable Session, approved Project source and full Scene snapshots. A different source or Session requires separate review.",
                "같은 Session에 접속하고 그 Scene을 연 다음, 공유 준비가 끝나면 다시 눌러 주세요.");
            if (!_transformRecovery.TryGet(key, out row) || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                !TeamForgeConnectionService.DurableSessionRecoveryAvailable || !TeamForgeHierarchySyncService.SnapshotReady ||
                !TryRecoveryShared(key, out shared, out revision) ||
                !TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out target) || target == null ||
                !TryGetSceneId(target, out var sid) || sid != row.sceneId || target.scene.path != row.scenePath ||
                PrefabStageUtility.GetPrefabStage(target) != null ||
                !Baseline.TryGetCanonicalObjectId(sid, target, out var oid) || oid != row.objectId ||
                !Baseline.TryGetCanonicalParentObjectId(sid, target, out var parent) || parent != row.parentObjectId ||
                !Baseline.MatchesParent(sid, oid, parent) || HierarchyBlockedKeys.Contains(ObjectKey(sid, oid)) ||
                TeamForgeHierarchySyncService.IsReconciliationPendingFor(sid, oid, target) ||
                !TeamForgeColliderSyncService.IsSceneEditReady(sid)) return false;
            error = string.Empty; return true;
        }
        internal static bool SelectRecoveryTarget(string key, out string error)
        {
            if (!TryRecoveryTarget(key, out _, out var target, out _, out _, out error)) return false;
            using (SuppressSelectionLock()) Selection.activeGameObject = target;
            return true;
        }
        internal static bool RestoreSharedRecoveryTarget(string key, out string error)
        {
            if (!TryRecoveryTarget(key, out var row, out var target, out var shared, out _, out error)) return false;
            if (HasPendingTransformForObject(row.sceneId, row.objectId)) { error = "Wait for this target's pending Transform result."; return false; }
            var current = TeamForgeTransformState.Capture(target.transform);
            if ((row.desired.HasRectLayout || shared.HasRectLayout) && current?.HasRectLayout != true)
            { error = "Review this UI layout on a matching RectTransform."; return false; }
            if (row.desired.HasRectLayout && !shared.HasRectLayout &&
                (!ExactlySameReviewedPose(current, row.desired) || !current.ApproximatelyEquals(shared)))
            { error = "The shared pose has no UI layout to restore. Review the preserved layout separately."; return false; }
            if (current != null && !TeamForgeTransformRecoveryRow.MatchesReview(shared, current) &&
                !TeamForgeTransformRecoveryRow.MatchesReview(row.desired, current))
            {
                row.desired = current; row.needsReview = true;
                if (!_transformRecovery.Put(row, out error)) return false;
                error = "A newer local pose was preserved. Review the updated local value before restoring the shared pose."; return false;
            }
            if (!TeamForgeTransformState.ApplyReviewedRemote(target, shared)) { error = "The exact shared Transform could not be restored."; return false; }
            var objectKey = ObjectKey(row.sceneId, row.objectId);
            if (ProtectedConflictKeys.Remove(objectKey)) SnapshotConflictCount = Math.Max(0, SnapshotConflictCount - 1);
            RecoverableTransformConflicts.Remove(row.sceneId, row.objectId);
            using (SuppressSelectionLock()) Selection.activeGameObject = target;
            BeginTrackingSelection(false); RaiseChanged(); return true;
        }
        private static bool IsInAnotherGroup(TeamForgeTransformRecoveryRow row) => row != null && Authority.IsConnected &&
            TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var target) && target != null && TryGetSceneId(target, out var sceneId) &&
            Baseline.TryGetCanonicalParentObjectId(sceneId, target, out var parent) && parent != row.parentObjectId;
        // An ordinary move from where it is now: it can be undone, and is shared like any other.
        internal static bool MoveToRecovery(string key, out string error)
        {
            if (!TryRecoveryTarget(key, out var row, out var target, out _, out _, out error))
            {
                if (IsInAnotherGroup(row)) error = TeamForgeEditorLanguage.T(
                    "It is in another group now, where that position is another place. Discard this entry, and its next move is shared again.",
                    "지금은 다른 그룹에 있어서 그 위치가 다른 곳을 뜻해요. 이 기록을 버리면 다음 이동부터 다시 공유돼요.");
                return false;
            }
            if (ProtectedConflictKeys.Contains(ObjectKey(row.sceneId, row.objectId)))
            {
                error = TeamForgeEditorLanguage.T("A teammate moved it too. Choose between the two in the TeamForge window.", "팀원도 이 오브젝트를 옮겼어요. TeamForge 창에서 둘 중 하나를 골라 주세요.");
                return false;
            }
            if (row.desired.HasRectLayout != target.transform is RectTransform)
            {
                error = TeamForgeEditorLanguage.T("It is no longer the same kind of object.", "이제 다른 종류의 오브젝트예요. 이 기록은 버려 주세요.");
                return false;
            }
            if (!DiscardRecovery(key, out error)) return false;
            Undo.RecordObject(target.transform, "Move to Preserved Pose");
            row.desired.WritePose(target.transform);
            if (PrefabUtility.IsPartOfPrefabInstance(target)) PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
            KeptPoses.Moved.Add(target);
            return true;
        }
        internal static bool ResubmitRecovery(string key, long reviewedRevision, out string error)
        {
            if (!TryRecoveryTarget(key, out var row, out var target, out var shared, out var revision, out error)) return false;
            if (reviewedRevision != revision) { error = "The shared pose changed. Review it again before resubmitting."; return false; }
            if (row.desired.HasRectLayout && (!(target.transform is RectTransform) || !TeamForgeConnectionService.RectTransformLayoutAvailable))
            { error = "Review this UI layout on a matching RectTransform with layout sharing available."; return false; }
            var live = TeamForgeTransformState.Capture(target.transform);
            if (TeamForgeTransformRecoveryRow.MatchesReview(row.desired, shared))
            {
                if (row.desired.HasRectLayout && !TeamForgeTransformRecoveryRow.MatchesReview(shared, live))
                { error = "The layout is shared but not applied here. Restore the shared layout before retiring this review."; return false; }
                return _transformRecovery.Remove(key, out error);
            }
            // A position-only baseline cannot authorize overwriting another
            // layout. Bootstrap only the exact UI intent already present here.
            if (row.desired.HasRectLayout && !shared.HasRectLayout && !ExactlySameReviewedPose(live, row.desired))
            { error = "The shared pose has no UI layout and the local layout differs from this review."; return false; }
            if (_selectedObject != target || _syncBlocked || !TeamForgeTransformRecoveryRow.MatchesReview(shared, live) ||
                HasPendingTransformForObject(row.sceneId, row.objectId) || !Authority.Locks.TryGet(row.sceneId, row.objectId, out var lease) ||
                lease.ownerConnectionId != Authority.ConnectionId || !_selectedLockGranted ||
                PendingLocalOperations.Count >= MaximumPendingLocalOperations ||
                (_selectedLockExpiresAt > 0 && EditorApplication.timeSinceStartup >= _selectedLockExpiresAt))
            { error = "Restore this target's shared pose, select it, and acquire a fresh live lock before resubmitting."; return false; }
            var command = new RecoveryTransformCommand { type = "transform_update", protocolVersion = 1,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(), sceneId = row.sceneId, objectId = row.objectId,
                baseRevision = Authority.SessionRevision, expectedTransformRevision = revision,
                localPosition = row.desired.PositionDto(), localRotation = row.desired.RotationDto(), localScale = row.desired.ScaleDto() };
            if (row.desired.HasRectLayout)
            {
                command.hasRectLayout = true;
                command.rectLayout = row.desired.RectLayoutDto();
            }
            row.operationId = command.operationId; row.authorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            row.before = shared.Clone(); row.needsReview = true;
            if (!_transformRecovery.Put(row, out error)) return false;
            PendingLocalOperations.Add(command.operationId);
            PendingOperationByRequestId[command.requestId] = new PendingTransformOperation(command.operationId, row.sceneId, row.objectId)
            {
                Desired = row.desired.Clone(), LiveAtSend = live, RecoveryKey = key,
                Review = new ReviewedTransformSubmission { Target = target, ConnectionId = Authority.ConnectionId, Command = command },
            };
            if (!TeamForgeConnectionService.SendTransform(command, "Reviewed Transform recovery"))
            { RemovePendingOperation(command.operationId, command.requestId); error = "The reviewed command was not sent; its local intent remains preserved."; return false; }
            _dirty = false; SetStatus("Recovery Transform pending — awaiting Coordinator acceptance."); return true;
        }
        internal static bool DiscardRecovery(string key, out string error)
        {
            if (_transformRecovery.TryGet(key, out var row) && HasPendingTransformForObject(row.sceneId, row.objectId))
            { error = "Wait for the pending result or disconnect before discarding its recovery intent."; return false; }
            var removed = _transformRecovery.Remove(key, out error);
            RaiseChanged(); return removed;
        }
        internal static bool ExportRecovery(string path, out string error)
        {
            error = string.Empty;
            try
            {
                var text = "["; var rows = _transformRecovery.Rows();
                for (var index = 0; index < rows.Count; index++)
                    text += (index == 0 ? string.Empty : ",") + JsonUtility.ToJson(rows[index]);
                File.WriteAllText(path, text + "]"); return true;
            }
            catch (Exception) { error = "Transform recovery could not be exported; its inbox remains preserved."; return false; }
        }
    }
}
