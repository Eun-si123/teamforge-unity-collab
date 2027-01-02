using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        private static readonly TeamForgeHierarchyReparentRecoveryStore ReparentRecovery = new TeamForgeHierarchyReparentRecoveryStore(
            Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "HierarchyReparentRecovery-v1.json"));
        private static PendingReparentRecovery _reparentPending;
        private static bool _reparentScopeEnabled;
        internal static string ReparentRecoveryArchiveError { get; private set; } = string.Empty;

        private sealed class PendingReparentRecovery
        {
            internal string Key, OperationId;
            internal TeamForgeReparentPlacement Desired, LiveAtSend;
        }

        [Serializable]
        private sealed class ReviewedReparentCommand : ProtocolEnvelope
        {
            public string kind, operationId, userId, sceneId, objectId, parentObjectId;
            public long baseRevision, expectedHierarchyRevision, expectedTransformRevision;
            public int siblingIndex;
            public TeamForgeVector3Dto localPosition, localScale;
            public TeamForgeQuaternionDto localRotation;
            public bool hasRectLayout;
            public TeamForgeRectLayoutDto rectLayout;
        }

        private static void InitializeReparentRecovery()
        {
            if (ReparentRecovery.Load(out var error)) return;
            ReparentRecoveryArchiveError = error;
            TeamForgeDiagnostics.Warning(error);
        }

        internal static IReadOnlyList<TeamForgeHierarchyReparentRecoveryRow> RecoveryReparentRows() => ReparentRecovery.Rows();

        private static void PreserveLocalReparents(TeamForgeTransformRecoveryScope scope, bool review, Scene scene, List<EditedScene> edited)
        {
            if (!_reparentScopeEnabled) return;
            foreach (var row in ReparentRecovery.Rows())
                if (IsOutdatedDraft(row.needsReview, row.scope, row.scenePath, scope, scene) && !ReparentRecovery.Remove(row.Key, out var error)) SetStatus(error);
            // Into what no Session has yet, there is no place to offer later.
            foreach (var own in edited)
                foreach (var shared in Authoritative.SceneSnapshot(own.Id))
                    if (!own.HasParentOf(shared) && TryRenameTarget(shared, out var target) && TryFindPlacementParent(own.Id, shared.ParentObjectId, out _, out var parent) &&
                        target.transform.parent != parent && TryReadPlacements(shared, target, out var before, out var desired, out _))
                        ArchiveReparent(scope, shared, target, before, desired, review);
        }

        private static bool TryFindPlacementParent(string sceneId, string parentId, out long createdRevision, out Transform parent)
        {
            createdRevision = 0;
            parent = null;
            if (string.IsNullOrEmpty(parentId)) return true;
            if (!Authoritative.TryGet(sceneId, parentId, out var state) || !TryRenameTarget(state, out var target)) return false;
            createdRevision = state.CreatedRevision;
            parent = target.transform;
            return true;
        }

        private static bool TryFindPlacementParent(string sceneId, TeamForgeReparentPlacement placement, GameObject target, out Transform parent)
        {
            return TryFindPlacementParent(sceneId, placement.parentObjectId, out var generation, out parent) &&
                generation == placement.parentCreatedRevision && (parent == null || (parent != target.transform && !parent.IsChildOf(target.transform)));
        }

        private static bool TryReadLocalPlacement(string sceneId, GameObject target, out TeamForgeReparentPlacement placement)
        {
            placement = null;
            var parent = target.transform.parent;
            var parentId = string.Empty;
            var parentGeneration = 0L;
            if (parent != null)
            {
                if (!TeamForgeObjectIdentity.TryGetGlobalObjectId(parent.gameObject, out parentId) || !Authoritative.Contains(sceneId, parentId))
                {
                    if (!TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(parent.gameObject, out parentId)) return false;
                }
                if (!TryFindPlacementParent(sceneId, parentId, out parentGeneration, out var resolved) || parent != resolved) return false;
            }
            placement = new TeamForgeReparentPlacement { parentObjectId = parentId, parentCreatedRevision = parentGeneration,
                siblingIndex = SiblingIndexOf(target.transform), pose = OwnPose(target, TryFindSharedRow(target, out var shared) ? shared : null) };
            return placement.IsValid;
        }

        private static bool TryReadSharedPlacement(TeamForgeHierarchyState shared, out TeamForgeReparentPlacement placement)
        {
            placement = null;
            if (!TryFindPlacementParent(shared.SceneId, shared.ParentObjectId, out var generation, out _)) return false;
            placement = new TeamForgeReparentPlacement { parentObjectId = shared.ParentObjectId, parentCreatedRevision = generation,
                siblingIndex = shared.SiblingIndex, pose = shared.Transform?.Clone() };
            return placement.IsValid;
        }

        private static bool TryReadPlacements(TeamForgeHierarchyState shared, GameObject target,
            out TeamForgeReparentPlacement before, out TeamForgeReparentPlacement desired, out string error)
        {
            desired = null;
            error = "Preserve this Scene manually. The reparent has an unsupported or unresolved saved parent or pose.";
            if (!TryReadSharedPlacement(shared, out before) || !TryReadLocalPlacement(shared.SceneId, target, out desired)) return false;
            error = string.Empty;
            return true;
        }

        private static void ArchiveReparent(TeamForgeTransformRecoveryScope scope, TeamForgeHierarchyState shared, GameObject target,
            TeamForgeReparentPlacement before, TeamForgeReparentPlacement desired, bool review)
        {
            ReparentRecovery.TryGet(RenameKey(scope, shared), out var previous);
            if (previous != null && (previous.createdRevision != shared.CreatedRevision || previous.scenePath != target.scene.path)) return;
            var row = new TeamForgeHierarchyReparentRecoveryRow {
                scope = scope, sceneId = shared.SceneId, scenePath = target.scene.path, objectId = shared.ObjectId,
                createdRevision = shared.CreatedRevision, authorityEpoch = _renameAuthorityEpoch, before = before, desired = desired,
                operationId = previous?.operationId ?? string.Empty, needsReview = review || (previous?.needsReview ?? false),
            };
            if (previous != null && previous.desired.Matches(desired) && previous.before.Matches(before) &&
                previous.authorityEpoch == row.authorityEpoch && previous.needsReview == row.needsReview) return;
            if (!ReparentRecovery.Put(row, out var error)) SetStatus(error);
        }

        private static bool SendReviewedReparent(ReviewedReparentCommand command, TeamForgeHierarchyReparentRecoveryRow row, TeamForgeReparentPlacement live)
        {
            _reparentPending = new PendingReparentRecovery { Key = row.Key, OperationId = row.operationId, Desired = row.desired, LiveAtSend = live };
            if (TrySendOperation(command, new TeamForgePendingHierarchyOperation(row.operationId, command.requestId, row.sceneId, row.objectId, "reparent_object"))) return true;
            _reparentPending = null;
            return false;
        }

        private static bool MarkReparentForReview(TeamForgePendingHierarchyOperation pending, string explanation)
        {
            if (_reparentPending?.OperationId != pending.OperationId) return false;
            _reparentPending = null;
            SetStatus(explanation + " The saved placement remains available in Session Recovery.",
                "바꾼 자리를 공유하지 못했어요. Session Recovery 창에 남아 있어요.");
            return true;
        }

        private static bool ValidateReparentReceipt(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed, out string error)
        {
            error = string.Empty;
            var pending = _reparentPending;
            if (pending == null || pending.OperationId != message.operationId) return true;
            var state = changed.Find(item => item.SceneId == message.sceneId && item.ObjectId == message.objectId);
            if (message.requestId != _pendingOperation.RequestId || message.sceneId != _pendingOperation.SceneId ||
                message.objectId != _pendingOperation.ObjectId || message.kind != "reparent_object" ||
                message.userId != TeamForgeConnectionService.Settings.UserId.Trim() || message.componentTopologyChanged ||
                message.deletedObjectIds.Length != 0 || state == null || !TryReadSharedPlacement(state, out var accepted) ||
                !accepted.Matches(pending.Desired))
            { error = "The reparent acknowledgement does not match the pending placement."; return false; }

            // One moved again meanwhile is shared by the next scan.
            return !TryRenameTarget(state, out var target) || !TryReadLocalPlacement(state.SceneId, target, out var live) ||
                !live.Matches(pending.LiveAtSend) || ApplyRecoveryPlacement(state.SceneId, state.ObjectId, target, accepted, out error);
        }

        private static void ConfirmSharedReparents(IEnumerable<TeamForgeHierarchyState> states)
        {
            if (!TeamForgeConnectionService.HierarchyReparentRecoveryAvailable || !TryRenameScope(out var scope)) return;
            foreach (var state in states)
            {
                if (!ReparentRecovery.HasFor(state.ObjectId)) continue;
                var key = RenameKey(scope, state);
                if (!ReparentRecovery.TryGet(key, out var row) || row.createdRevision != state.CreatedRevision ||
                    !TryReadSharedPlacement(state, out var shared) || !row.desired.IsSharedAs(shared)) continue;
                if (!ReparentRecovery.Remove(key, out var error)) SetStatus(error);
            }
        }

        internal static bool TryRecoveryReparentShared(string key, out TeamForgeHierarchyState shared,
            out long sessionRevision, out long transformRevision)
        {
            sessionRevision = Authority.SessionRevision;
            transformRevision = 0;
            return TryGetRecoveryReparent(key, out _, out shared) &&
                TeamForgeTransformSyncService.TryReparentRecoveryRevision(shared.SceneId, shared.ObjectId, out transformRevision);
        }

        private static bool TryGetRecoveryReparent(string key, out TeamForgeHierarchyReparentRecoveryRow row, out TeamForgeHierarchyState shared)
        {
            shared = null;
            return ReparentRecovery.TryGet(key, out row) && SnapshotReady && TeamForgeConnectionService.HierarchyReparentRecoveryAvailable &&
                TryRenameScope(out var scope) && row.scope.Key == scope.Key && Authoritative.TryGet(row.sceneId, row.objectId, out shared) &&
                row.createdRevision == shared.CreatedRevision;
        }

        private static bool TryRecoveryReparentTarget(string key, out TeamForgeHierarchyReparentRecoveryRow row,
            out TeamForgeHierarchyState shared, out GameObject target, out string error)
        {
            target = null;
            error = "Join the same durable Session and load the exact saved non-Prefab target before reviewing this placement.";
            if (!TryGetRecoveryReparent(key, out row, out shared) || EditorApplication.isPlayingOrWillChangePlaymode ||
                !TryRenameTarget(shared, out target) || row.scenePath != target.scene.path || !TeamForgeColliderSyncService.IsSceneEditReady(row.sceneId))
                return false;
            error = string.Empty;
            return true;
        }

        internal static bool SelectRecoveryReparentTarget(string key, out string error)
        {
            if (!TryRecoveryReparentTarget(key, out _, out _, out var target, out error)) return false;
            using (TeamForgeTransformSyncService.SuppressSelectionLock())
            {
                if (Selection.activeGameObject == target && TeamForgeTransformSyncService.TrackedObject != target)
                    Selection.activeGameObject = null;
                Selection.activeGameObject = target;
            }
            return true;
        }

        internal static bool RestoreSharedRecoveryPlacement(string key, out string error)
        {
            if (!TryRecoveryReparentTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (IsOperationPendingFor(row.sceneId, row.objectId) || !TeamForgeTransformSyncService.TryReparentRecoveryRevision(row.sceneId, row.objectId, out _))
            { error = "Wait for this target's Hierarchy and Transform results before restoring its placement."; return false; }
            if (!TryReadPlacements(shared, target, out var before, out var live, out error)) return false;
            if (live.Matches(before)) return true;
            if (!live.Matches(row.desired))
            {
                if (live.parentObjectId == before.parentObjectId)
                { error = "This target has a newer same-parent order or pose. Preserve it before restoring the shared placement."; return false; }
                ArchiveReparent(row.scope, shared, target, before, live, true);
                error = "A newer local placement was preserved. Review it before restoring the shared placement.";
                RaiseChanged();
                return false;
            }
            if (!ApplyRecoveryPlacement(row.sceneId, row.objectId, target, before, out error)) return false;
            RaiseChanged();
            return true;
        }

        internal static bool RequestRecoveryReparentLock(string key, out string error)
        {
            if (!TryRecoveryReparentTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (!TryReadPlacements(shared, target, out var before, out var live, out error)) return false;
            if (!live.Matches(before) || Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                TeamForgeTransformSyncService.TrackedObject != target || TeamForgeTransformSyncService.SelectedObjectId != row.objectId)
            { error = "Restore and select this exact target before requesting its lock."; return false; }
            if (Authority.Locks.TryGet(row.sceneId, row.objectId, out var lease) && lease.ownerConnectionId == Authority.ConnectionId) return true;
            if (TeamForgeTransformSyncService.RequestSelectedLock()) return true;
            error = "The selected target's lock could not be requested. Check the current lock status.";
            return false;
        }

        internal static bool ResubmitRecoveryReparent(string key, long reviewedSessionRevision, long reviewedHierarchyRevision,
            long reviewedTransformRevision, out string error)
        {
            if (!TryRecoveryReparentTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (!TryRecoveryReparentShared(key, out _, out var sessionRevision, out var transformRevision) ||
                reviewedSessionRevision != sessionRevision || reviewedHierarchyRevision != shared.HierarchyRevision || reviewedTransformRevision != transformRevision)
            { error = "Shared state changed. Review the current placement before resubmitting."; return false; }
            if (!TryReadPlacements(shared, target, out var before, out var live, out error)) return false;
            if (row.desired.Matches(before)) return ReparentRecovery.Remove(key, out error);
            if (row.desired.parentObjectId == shared.ParentObjectId || !TryFindPlacementParent(row.sceneId, row.desired, target, out _))
            { error = "The reviewed destination is unavailable or already the shared parent. Preserve the archived pose for manual review."; return false; }
            var availableIndex = Authoritative.SceneSnapshot(row.sceneId).FindAll(state =>
                state.ParentObjectId == row.desired.parentObjectId && state.ObjectId != row.objectId).Count;
            if (row.desired.siblingIndex > availableIndex)
            { error = "The destination no longer has the reviewed sibling position."; return false; }
            if (_pendingOperation != null || PendingSeeds.Count != 0 || !live.Matches(before) ||
                Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                !TeamForgeTransformSyncService.TryGetSelectedLock(out var lease) || lease.sceneId != row.sceneId ||
                lease.objectId != row.objectId || lease.ownerConnectionId != Authority.ConnectionId ||
                ParentLockedByOther(row.sceneId, before.parentObjectId) || ParentLockedByOther(row.sceneId, row.desired.parentObjectId) ||
                IsReconciliationPendingFor(row.sceneId, row.objectId, target))
            { error = "Restore and select this target, then acquire its fresh TeamForge lock before resubmitting."; return false; }
            var command = new ReviewedReparentCommand {
                type = "hierarchy_operation", kind = "reparent_object", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(), sceneId = row.sceneId, objectId = row.objectId,
                baseRevision = reviewedSessionRevision, expectedHierarchyRevision = reviewedHierarchyRevision,
                expectedTransformRevision = reviewedTransformRevision, parentObjectId = row.desired.parentObjectId,
                siblingIndex = row.desired.siblingIndex, localPosition = row.desired.pose.PositionDto(),
                localRotation = row.desired.pose.RotationDto(), localScale = row.desired.pose.ScaleDto(),
                hasRectLayout = row.desired.pose.HasRectLayout && TeamForgeConnectionService.RectTransformLayoutAvailable,
            };
            if (command.hasRectLayout) command.rectLayout = row.desired.pose.RectLayoutDto();
            row.before = before;
            row.operationId = command.operationId;
            row.authorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            row.needsReview = true;
            if (!ReparentRecovery.Put(row, out error)) return false;
            if (SendReviewedReparent(command, row, live)) return true;
            error = "The reviewed reparent could not be sent. Its recovery entry remains available.";
            return false;
        }

        internal static bool DiscardRecoveryReparent(string key, out string error)
        {
            if (_reparentPending?.Key == key)
            { error = "Wait for the pending placement result or disconnect before discarding this entry."; return false; }
            if (TryGetRecoveryReparent(key, out _, out var shared) && TryRenameTarget(shared, out var target) &&
                (!TryReadPlacements(shared, target, out var before, out var live, out _) || live.parentObjectId != before.parentObjectId))
            { error = "Restore the shared parent before discarding so the local reparent is not sent as a new edit."; return false; }
            if (!ReparentRecovery.Remove(key, out error)) return false;
            RaiseChanged();
            return true;
        }

        private static bool ApplyRecoveryPlacement(string sceneId, string objectId, GameObject target,
            TeamForgeReparentPlacement placement, out string error)
        {
            if (!TryFindPlacementParent(sceneId, placement, target, out var parent))
            { error = "The exact saved parent is unavailable. The current local placement was preserved."; return false; }
            var maximumIndex = ChildCountOf(parent, target.scene) - (target.transform.parent == parent ? 1 : 0);
            if (placement.siblingIndex > maximumIndex)
            { error = "The native destination no longer has the reviewed sibling position. Preserve local Hierarchy changes before retrying."; return false; }
            using (TeamForgeRemoteApplyScope.Enter())
            {
                ClearLocalUndo(target);
                target.transform.SetParent(parent, false);
                placement.pose.WritePose(target.transform);
                SetSiblingIndexOf(target.transform, placement.siblingIndex);
                EditorSceneManager.MarkSceneDirty(target.scene);
            }
            TeamForgeTransformSyncService.ConfirmHierarchyRecoveryTransform(sceneId, objectId, placement.pose);
            error = string.Empty;
            return true;
        }
    }
}
