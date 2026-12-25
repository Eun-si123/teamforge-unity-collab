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
        private static readonly TeamForgeHierarchySiblingRecoveryStore SiblingRecovery = new TeamForgeHierarchySiblingRecoveryStore(
            Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "HierarchySiblingRecovery-v1.json"));
        private static PendingSiblingRecovery _siblingPending;
        private static bool _siblingScopeEnabled;
        internal static string SiblingRecoveryArchiveError { get; private set; } = string.Empty;

        private sealed class PendingSiblingRecovery
        {
            internal string Key, OperationId;
            internal TeamForgeSiblingRecoveryMember[] Desired;
        }

        [Serializable]
        private sealed class ReviewedSiblingCommand : ProtocolEnvelope
        {
            public string kind, operationId, userId, sceneId, objectId, parentObjectId;
            public long baseRevision, expectedHierarchyRevision;
            public int siblingIndex;
        }

        private static void InitializeSiblingRecovery()
        {
            if (SiblingRecovery.Load(out var error)) return;
            SiblingRecoveryArchiveError = error;
            TeamForgeDiagnostics.Warning(error);
        }

        internal static IReadOnlyList<TeamForgeHierarchySiblingRecoveryRow> RecoverySiblingRows() => SiblingRecovery.Rows();

        private static List<TeamForgeHierarchyState> SiblingGroup(IEnumerable<TeamForgeHierarchyState> states, string sceneId, string parentId)
        {
            var group = new List<TeamForgeHierarchyState>();
            foreach (var state in states)
                if (state.SceneId == sceneId && state.ParentObjectId == parentId) group.Add(state);
            group.Sort((left, right) => left.SiblingIndex.CompareTo(right.SiblingIndex));
            return group;
        }

        private static TeamForgeSiblingRecoveryMember[] SiblingMembers(List<TeamForgeHierarchyState> group)
        {
            var members = new TeamForgeSiblingRecoveryMember[group.Count];
            for (var index = 0; index < group.Count; index++)
            {
                var state = group[index];
                if (state.SiblingIndex != index) return null;
                members[index] = new TeamForgeSiblingRecoveryMember { objectId = state.ObjectId, createdRevision = state.CreatedRevision };
            }
            return members;
        }

        private static bool TryReadSiblingGroup(List<TeamForgeHierarchyState> group, Scene scene, Transform parent,
            out TeamForgeSiblingRecoveryMember[] shared, out TeamForgeSiblingRecoveryMember[] native, out string selectedId)
        {
            shared = SiblingMembers(group);
            native = null;
            selectedId = null;
            if (shared == null || (parent != null ? parent.childCount : scene.rootCount) != group.Count) return false;
            var seenNative = new HashSet<int>();
            var members = new TeamForgeSiblingRecoveryMember[group.Count];
            for (var index = 0; index < group.Count; index++)
            {
                if (!TeamForgeObjectIdentity.TryResolveGameObject(group[index].ObjectId, out var target) ||
                    target == null || target.scene != scene || target.transform.parent != parent) return false;
                var nativeIndex = target.transform.GetSiblingIndex();
                if (nativeIndex < 0 || nativeIndex >= group.Count || !seenNative.Add(nativeIndex)) return false;
                members[nativeIndex] = shared[index];
                if (Selection.activeGameObject == target && Selection.gameObjects.Length == 1) selectedId = group[index].ObjectId;
            }
            native = members;
            return true;
        }

        private static void PreserveLocalSiblingOrders(TeamForgeTransformRecoveryScope scope, bool review, Scene sceneOnly)
        {
            if (!_siblingScopeEnabled) return;
            foreach (var row in SiblingRecovery.Rows())
                if (IsOutdatedDraft(row.needsReview, row.scope, row.scenePath, scope, sceneOnly) && !SiblingRecovery.Remove(row.Key, out var error)) SetStatus(error);
            foreach (var sceneId in SceneIdsWithOwnEdits(sceneOnly))
                if (TryFindLoadedScene(sceneId, out var scene))
                    foreach (var group in Authoritative.SceneSiblingGroups(sceneId)) ArchiveSiblingOrder(scope, scene, sceneId, group, review);
        }

        // A draft holds one move among the same children. What else changed in a
        // list is only offered while this Editor stays open.
        private static void ArchiveSiblingOrder(TeamForgeTransformRecoveryScope scope, Scene scene, string sceneId,
            List<TeamForgeHierarchyState> group, bool review)
        {
            var parentId = group[0].ParentObjectId;
            SiblingRecovery.TryGetGroup(scope.Key, sceneId, parentId, out var previous);
            if (!TryFindPlacementParent(sceneId, parentId, out var parentGeneration, out var parent) ||
                !TryReadSiblingGroup(group, scene, parent, out var before, out var native, out var selected) ||
                TeamForgeSiblingOrder.SameOrder(before, native) ||
                (previous != null && (previous.parentCreatedRevision != parentGeneration || !TeamForgeSiblingOrder.SameOrder(previous.beforeOrder, before))) ||
                TeamForgeSiblingOrder.Compare(before, native, previous?.objectId ?? selected, out var beforeIndex, out var desiredIndex) !=
                    TeamForgeSiblingOrderChange.SingleMove ||
                !TryRenameTarget(group[beforeIndex], out var moved) ||
                (previous != null && previous.objectId != group[beforeIndex].ObjectId)) return;
            var row = new TeamForgeHierarchySiblingRecoveryRow {
                scope = scope, sceneId = sceneId, scenePath = moved.scene.path, parentObjectId = parentId,
                parentCreatedRevision = parentGeneration, objectId = group[beforeIndex].ObjectId, createdRevision = group[beforeIndex].CreatedRevision,
                authorityEpoch = _renameAuthorityEpoch, operationId = previous?.operationId ?? string.Empty,
                beforeOrder = before, desiredOrder = native, beforeIndex = beforeIndex, desiredIndex = desiredIndex,
                needsReview = review || (previous?.needsReview ?? false),
            };
            if (previous != null && previous.authorityEpoch == row.authorityEpoch && previous.needsReview == row.needsReview &&
                TeamForgeSiblingOrder.SameOrder(previous.desiredOrder, row.desiredOrder)) return;
            if (!SiblingRecovery.Put(row, out var error)) SetStatus(error);
        }

        private static bool IsSavedSiblingDraft(Scene scene, TeamForgeHierarchyState state, List<TeamForgeHierarchyState> states)
        {
            if (!TeamForgeConnectionService.HierarchySiblingRecoveryAvailable || !TryRenameScope(out var scope) ||
                !SiblingRecovery.TryGetGroup(scope.Key, state.SceneId, state.ParentObjectId, out var row) || row.scenePath != scene.path) return false;
            Transform parent = null;
            if (row.parentObjectId.Length != 0)
            {
                var owner = states.Find(item => item.SceneId == row.sceneId && item.ObjectId == row.parentObjectId);
                if (owner == null || owner.CreatedRevision != row.parentCreatedRevision || !TryRenameTarget(owner, out var target)) return false;
                parent = target.transform;
            }
            return TryReadSiblingGroup(SiblingGroup(states, state.SceneId, state.ParentObjectId), scene, parent, out var shared, out var native, out _) &&
                TeamForgeSiblingOrder.SameOrder(shared, row.beforeOrder) && TeamForgeSiblingOrder.SameOrder(native, row.desiredOrder);
        }

        private static bool SendReviewedSibling(ReviewedSiblingCommand command, TeamForgeHierarchySiblingRecoveryRow row)
        {
            _siblingPending = new PendingSiblingRecovery { Key = row.Key, OperationId = row.operationId, Desired = row.desiredOrder };
            if (TrySendOperation(command, new TeamForgePendingHierarchyOperation(row.operationId, command.requestId, row.sceneId, row.objectId, "reorder_sibling"))) return true;
            _siblingPending = null;
            return false;
        }

        private static bool MarkSiblingForReview(TeamForgePendingHierarchyOperation pending, string explanation)
        {
            if (_siblingPending?.OperationId != pending.OperationId) return false;
            _siblingPending = null;
            SetStatus(explanation + " The saved order remains available in Session Recovery.");
            return true;
        }

        private static bool ValidateSiblingReceipt(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed, out string error)
        {
            error = string.Empty;
            var pending = _siblingPending;
            if (pending == null || pending.OperationId != message.operationId) return true;
            var state = changed.Find(item => item.SceneId == message.sceneId && item.ObjectId == message.objectId);
            var accepted = ToDictionary(Authoritative.SceneSnapshot(message.sceneId));
            foreach (var item in changed) accepted[item.ObjectId] = item;
            if (message.requestId != _pendingOperation.RequestId || message.sceneId != _pendingOperation.SceneId ||
                message.objectId != _pendingOperation.ObjectId || message.kind != "reorder_sibling" ||
                message.userId != TeamForgeConnectionService.Settings.UserId.Trim() || message.componentTopologyChanged ||
                message.deletedObjectIds.Length != 0 || state == null ||
                !(SiblingMembers(SiblingGroup(accepted.Values, message.sceneId, state.ParentObjectId)) is { } order) ||
                !TeamForgeSiblingOrder.SameOrder(order, pending.Desired))
            { error = "The sibling acknowledgement does not match the pending order."; return false; }

            // What else changed in the list meanwhile is shared by the next scan.
            if (TryFindPlacementParent(message.sceneId, state.ParentObjectId, out _, out var parent))
                MoveNativeSibling(message.sceneId, message.objectId, parent, state.SiblingIndex, out _);
            return true;
        }

        private static bool MoveNativeSibling(string sceneId, string objectId, Transform parent, int index, out string error)
        {
            error = "The exact saved sibling target or index is unavailable. The native Scene was preserved.";
            if (!Authoritative.TryGet(sceneId, objectId, out var state) || !TryRenameTarget(state, out var target) ||
                target.transform.parent != parent || index < 0 || index >= (parent != null ? parent.childCount : target.scene.rootCount)) return false;
            if (target.transform.GetSiblingIndex() != index)
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    target.transform.SetSiblingIndex(index);
                    EditorSceneManager.MarkSceneDirty(target.scene);
                }
            }
            error = string.Empty;
            return true;
        }

        private static void ConfirmSharedSiblingOrders()
        {
            if (!TeamForgeConnectionService.HierarchySiblingRecoveryAvailable || !TryRenameScope(out var scope)) return;
            foreach (var row in SiblingRecovery.Rows())
            {
                if (row.scope.Key != scope.Key || !Authoritative.TryGet(row.sceneId, row.objectId, out var shared) ||
                    shared.CreatedRevision != row.createdRevision || shared.ParentObjectId != row.parentObjectId ||
                    !TryFindPlacementParent(row.sceneId, row.parentObjectId, out var generation, out _) || generation != row.parentCreatedRevision ||
                    !TeamForgeSiblingOrder.SameOrder(row.desiredOrder, SiblingMembers(SiblingGroup(Authoritative.SceneSnapshot(row.sceneId), row.sceneId, row.parentObjectId)))) continue;
                if (!SiblingRecovery.Remove(row.Key, out var error)) SetStatus(error);
            }
        }

        internal static bool TryRecoverySiblingShared(string key, out TeamForgeHierarchyState shared, out long sessionRevision)
        {
            sessionRevision = Authority.SessionRevision;
            return TryGetRecoverySibling(key, out _, out shared);
        }

        internal static TeamForgeSiblingRecoveryMember[] RecoverySiblingSharedOrder(TeamForgeHierarchyState shared) =>
            SiblingMembers(SiblingGroup(Authoritative.SceneSnapshot(shared.SceneId), shared.SceneId, shared.ParentObjectId));

        private static bool TryGetRecoverySibling(string key, out TeamForgeHierarchySiblingRecoveryRow row, out TeamForgeHierarchyState shared)
        {
            shared = null;
            return SiblingRecovery.TryGet(key, out row) && SnapshotReady && TeamForgeConnectionService.HierarchySiblingRecoveryAvailable &&
                TryRenameScope(out var scope) && row.scope.Key == scope.Key && Authoritative.TryGet(row.sceneId, row.objectId, out shared) &&
                row.createdRevision == shared.CreatedRevision && shared.ParentObjectId == row.parentObjectId;
        }

        private static bool TryRecoverySiblingTarget(string key, out TeamForgeHierarchySiblingRecoveryRow row, out TeamForgeHierarchyState shared,
            out GameObject target, out Transform parent, out TeamForgeSiblingRecoveryMember[] before, out TeamForgeSiblingRecoveryMember[] native, out string error)
        {
            target = null;
            parent = null;
            before = native = null;
            error = "Join the same durable Session and load the exact saved sibling group before reviewing this move.";
            if (!TryGetRecoverySibling(key, out row, out shared) || EditorApplication.isPlayingOrWillChangePlaymode ||
                !TryRenameTarget(shared, out target) || row.scenePath != target.scene.path || !TeamForgeColliderSyncService.IsSceneEditReady(row.sceneId) ||
                !TryFindPlacementParent(row.sceneId, row.parentObjectId, out var generation, out parent) || generation != row.parentCreatedRevision ||
                !TryReadSiblingGroup(SiblingGroup(Authoritative.SceneSnapshot(row.sceneId), row.sceneId, row.parentObjectId), target.scene, parent,
                    out before, out native, out _)) return false;
            error = string.Empty;
            return true;
        }

        internal static bool SelectRecoverySiblingTarget(string key, out string error)
        {
            if (!TryRecoverySiblingTarget(key, out _, out _, out var target, out _, out _, out _, out error)) return false;
            using (TeamForgeTransformSyncService.SuppressSelectionLock())
            {
                if (Selection.activeGameObject == target && TeamForgeTransformSyncService.TrackedObject != target) Selection.activeGameObject = null;
                Selection.activeGameObject = target;
            }
            return true;
        }

        internal static bool RestoreSharedRecoverySiblingOrder(string key, out string error)
        {
            if (!TryRecoverySiblingTarget(key, out var row, out _, out _, out var parent, out var shared, out var live, out error)) return false;
            if (_pendingOperation != null) { error = "Wait for the pending Hierarchy result before restoring order."; return false; }
            if (TeamForgeSiblingOrder.SameOrder(shared, live)) return true;
            if (!TeamForgeSiblingOrder.SameOrder(shared, row.beforeOrder) || !TeamForgeSiblingOrder.SameOrder(live, row.desiredOrder))
            { error = "The native or shared group changed. Preserve its present order before reconciling this move manually."; return false; }
            if (!MoveNativeSibling(row.sceneId, row.objectId, parent, row.beforeIndex, out error)) return false;
            RaiseChanged();
            return true;
        }

        internal static bool RequestRecoverySiblingLock(string key, out string error)
        {
            if (!TryRecoverySiblingTarget(key, out var row, out _, out var target, out _, out var shared, out var live, out error)) return false;
            if (!TeamForgeSiblingOrder.SameOrder(shared, live) || Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                TeamForgeTransformSyncService.TrackedObject != target || TeamForgeTransformSyncService.SelectedObjectId != row.objectId)
            { error = "Restore the shared sibling order and select the exact target before requesting its lock."; return false; }
            if (Authority.Locks.TryGet(row.sceneId, row.objectId, out var lease) && lease.ownerConnectionId == Authority.ConnectionId) return true;
            if (TeamForgeTransformSyncService.RequestSelectedLock()) return true;
            error = "The selected target's lock could not be requested. Check the current lock status.";
            return false;
        }

        internal static bool ResubmitRecoverySibling(string key, long reviewedSessionRevision, long reviewedHierarchyRevision, out string error)
        {
            if (!TryRecoverySiblingTarget(key, out var row, out var shared, out var target, out _, out var order, out var live, out error)) return false;
            if (TeamForgeSiblingOrder.SameOrder(order, row.desiredOrder) && TeamForgeSiblingOrder.SameOrder(live, order))
                return SiblingRecovery.Remove(key, out error);
            if (reviewedSessionRevision != Authority.SessionRevision || reviewedHierarchyRevision != shared.HierarchyRevision ||
                !TeamForgeSiblingOrder.SameOrder(row.beforeOrder, order))
            { error = "The shared sibling order changed since this move. Keep the archive and reconcile the current order manually."; return false; }
            if (_pendingOperation != null || PendingSeeds.Count != 0 || !TeamForgeSiblingOrder.SameOrder(live, order) ||
                Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                !TeamForgeTransformSyncService.TryGetSelectedLock(out var lease) || lease.sceneId != row.sceneId || lease.objectId != row.objectId ||
                lease.ownerConnectionId != Authority.ConnectionId || ParentLockedByOther(row.sceneId, row.parentObjectId))
            { error = "Restore the shared sibling order, select this target and acquire its fresh TeamForge lock before resubmitting."; return false; }
            var command = new ReviewedSiblingCommand {
                type = "hierarchy_operation", kind = "reorder_sibling", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(), sceneId = row.sceneId, objectId = row.objectId,
                baseRevision = reviewedSessionRevision, expectedHierarchyRevision = reviewedHierarchyRevision,
                parentObjectId = row.parentObjectId, siblingIndex = row.desiredIndex,
            };
            row.operationId = command.operationId;
            row.authorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            row.needsReview = true;
            if (!SiblingRecovery.Put(row, out error)) return false;
            if (SendReviewedSibling(command, row)) return true;
            error = "The reviewed sibling move could not be sent. Its recovery entry remains available.";
            return false;
        }

        internal static bool DiscardRecoverySibling(string key, out string error)
        {
            if (_siblingPending?.Key == key)
            { error = "Wait for the pending sibling result or disconnect before discarding this entry."; return false; }
            if (TryGetRecoverySibling(key, out var row, out var state) && TryFindLoadedScene(row.sceneId, out var scene) &&
                (!TryFindPlacementParent(row.sceneId, row.parentObjectId, out _, out var parent) ||
                 !TryReadSiblingGroup(SiblingGroup(Authoritative.SceneSnapshot(row.sceneId), row.sceneId, state.ParentObjectId), scene, parent,
                     out var shared, out var native, out _) || !TeamForgeSiblingOrder.SameOrder(shared, native)))
            { error = "Restore the shared order before discarding so the native move is not sent as a new edit."; return false; }
            if (!SiblingRecovery.Remove(key, out error)) return false;
            RaiseChanged();
            return true;
        }
    }
}
