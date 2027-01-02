using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Names, places and orders that never reached the Session are kept on disk
    // when a Scene is saved or its connection, scripts or Editor end. Going on in
    // the same Editor shares them like any other edit; after a crash or a
    // restart they are offered in Session Recovery, as are those an earlier
    // version left (#1143). An edit being made is never held back for one.
    public static partial class TeamForgeHierarchySyncService
    {
        private static readonly TeamForgeHierarchyRenameRecoveryStore RenameRecovery = new TeamForgeHierarchyRenameRecoveryStore(
            Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "HierarchyRenameRecovery-v1.json"));
        private static TeamForgeTransformRecoveryScope _renameScope;
        private static string _renameAuthorityEpoch;
        private static PendingRenameRecovery _renamePending;
        private static bool _renameScopeEnabled;
        internal static string RenameRecoveryArchiveError { get; private set; } = string.Empty;

        private sealed class PendingRenameRecovery
        {
            internal string Key, OperationId, NameAtSend, DesiredName;
        }

        [Serializable]
        private sealed class ReviewedRenameCommand : ProtocolEnvelope
        {
            public string kind, operationId, userId, sceneId, objectId, name;
            public long baseRevision, expectedHierarchyRevision;
        }

        private static void InitializeRenameRecovery()
        {
            if (!RenameRecovery.Load(out var error))
            {
                RenameRecoveryArchiveError = error;
                TeamForgeDiagnostics.Warning(error);
            }
            TeamForgeProjectService.Changed += OnRenameProjectChanged;
            TeamForgeConnectionService.Disconnecting += PreserveRenamesBeforeDisconnect;
            AssemblyReloadEvents.beforeAssemblyReload += PreserveRenamesBeforeDisconnect;
            EditorApplication.quitting += PreserveRenamesBeforeDisconnect;
            InitializeReparentRecovery();
            InitializeSiblingRecovery();
        }

        internal static IReadOnlyList<TeamForgeHierarchyRenameRecoveryRow> RecoveryRenameRows() => RenameRecovery.Rows();

        private static bool TryRenameScope(out TeamForgeTransformRecoveryScope scope)
        {
            scope = null;
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out _)) return false;
            _renameScopeEnabled = TeamForgeConnectionService.HierarchyRenameRecoveryAvailable;
            _reparentScopeEnabled = TeamForgeConnectionService.HierarchyReparentRecoveryAvailable;
            _siblingScopeEnabled = TeamForgeConnectionService.HierarchySiblingRecoveryAvailable;
            if (_renameScope != null && _renameAuthorityEpoch == TeamForgeConnectionService.AuthorityEpoch &&
                _renameScope.projectId == pin.ProjectId && _renameScope.sessionId == pin.SessionId &&
                _renameScope.durableSessionId == TeamForgeConnectionService.DurableSessionId &&
                _renameScope.projectUuid == pin.ProjectUuid && _renameScope.baselineRevision == pin.BaselineRevision &&
                _renameScope.manifestHash == pin.ManifestHash && _renameScope.descriptorHash == pin.DescriptorHash)
            {
                scope = _renameScope;
                return true;
            }
            scope = new TeamForgeTransformRecoveryScope {
                projectId = pin.ProjectId, sessionId = pin.SessionId, projectUuid = pin.ProjectUuid,
                baselineRevision = pin.BaselineRevision, manifestHash = pin.ManifestHash,
                descriptorHash = pin.DescriptorHash, durableSessionId = TeamForgeConnectionService.DurableSessionId,
            };
            if (!scope.IsValid) return false;
            scope.KeepKey();
            _renameScope = scope;
            _renameAuthorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            return true;
        }

        private static void OnRenameProjectChanged()
        {
            if (!_wasConnected || _recoveryBlocked || !TeamForgeProjectService.RegistrySnapshotReceived) return;
            TryRenameScope(out _);
        }

        private static void PrepareRenameConnection(bool connected)
        {
            _renamePending = null;
            _reparentPending = null;
            _siblingPending = null;
            if (!connected)
            {
                PreserveRenamesBeforeDisconnect();
                return;
            }
            // What changed since the last connection, while the rows it is
            // compared with are still here.
            if (_renameScope != null && _renameScope.durableSessionId == TeamForgeConnectionService.DurableSessionId && MatchesLocalRenameScope(_renameScope))
                PreserveLocalEdits(_renameScope, true, default);
            _renameScope = null;
            _renameAuthorityEpoch = null;
            _renameScopeEnabled = false;
            _reparentScopeEnabled = false;
            _siblingScopeEnabled = false;
        }

        private static bool MatchesLocalRenameScope(TeamForgeTransformRecoveryScope scope)
        {
            var descriptor = TeamForgeProjectService.Descriptor;
            return descriptor != null && (TeamForgeConnectionService.Settings.ProjectId ?? string.Empty).Trim() == scope.projectId &&
                (TeamForgeConnectionService.Settings.SessionId ?? string.Empty).Trim() == scope.sessionId &&
                descriptor.projectUuid == scope.projectUuid && descriptor.baselineRevision == scope.baselineRevision &&
                descriptor.manifestHash == scope.manifestHash && descriptor.descriptorHash == scope.descriptorHash;
        }

        private static void PreserveRenamesBeforeDisconnect()
        {
            if (!TryRenameScope(out var scope)) scope = _renameScope;
            if (scope != null && MatchesLocalRenameScope(scope)) PreserveLocalEdits(scope, true, default);
        }

        private static void PreserveSavedRenames(Scene scene)
        {
            if (_wasConnected && TryRenameScope(out var scope)) PreserveLocalEdits(scope, false, scene);
            else if (!_wasConnected && _renameScope != null && MatchesLocalRenameScope(_renameScope)) PreserveLocalEdits(_renameScope, true, scene);
        }

        // Without a Scene, of all of them.
        private static void PreserveLocalEdits(TeamForgeTransformRecoveryScope scope, bool review, Scene scene)
        {
            // Play Mode's objects are not those of the Scene, and what came from
            // teammates meanwhile is not in it yet.
            if (EditorApplication.isPlaying || PlayEdits.Count != 0) return;
            var edited = new List<EditedScene>();
            foreach (var sceneId in SceneIdsWithOwnEdits(scene))
                if (TryFindLoadedScene(sceneId, out var own)) edited.Add(new EditedScene(sceneId, own));
            var gone = new List<string>();
            foreach (var own in edited)
                foreach (var shared in Authoritative.SceneSnapshot(own.Id))
                    if (!own.Has(shared)) gone.Add(shared.ObjectId);
            using var lookedFor = TeamForgeObjectIdentity.LookForAll(gone);
            PreserveLocalRenames(scope, review, scene, edited);
            PreserveLocalReparents(scope, review, scene, edited);
            PreserveLocalSiblingOrders(scope, review, scene, edited);
        }

        // The shared objects that are here, read all at once. Looking each up by its identity takes
        // seconds in a large Scene, so that is only done for what differs.
        private sealed class EditedScene
        {
            internal readonly string Id;
            internal readonly Scene Scene;
            private readonly Dictionary<string, GameObject> _objects = new Dictionary<string, GameObject>(StringComparer.Ordinal);

            internal EditedScene(string id, Scene scene)
            {
                (Id, Scene) = (id, scene);
                Generated.Invalidate();
                foreach (var target in ObjectsIn(scene))
                    if ((TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var objectId) && Authoritative.Contains(id, objectId)) ||
                        TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out objectId)) _objects[objectId] = target;
            }

            internal bool Has(TeamForgeHierarchyState shared) => _objects.ContainsKey(shared.ObjectId);

            internal bool HasNameOf(TeamForgeHierarchyState shared) => _objects.TryGetValue(shared.ObjectId, out var target) && NameOf(target) == shared.Name;

            internal bool HasParentOf(TeamForgeHierarchyState shared)
            {
                if (!_objects.TryGetValue(shared.ObjectId, out var target)) return false;
                var parent = target.transform.parent;
                return string.IsNullOrEmpty(shared.ParentObjectId) ? parent == null
                    : parent != null && _objects.TryGetValue(shared.ParentObjectId, out var known) && known == parent.gameObject;
            }

            internal bool HasOrderOf(List<TeamForgeHierarchyState> group)
            {
                var last = -1;
                foreach (var shared in group)
                {
                    if (!HasParentOf(shared)) return false;
                    var index = _objects[shared.ObjectId].transform.GetSiblingIndex();
                    if (index <= last) return false;
                    last = index;
                }
                return true;
            }
        }

        // One read again from its file can just be older than the Session.
        private static IEnumerable<string> SceneIdsWithOwnEdits(Scene only)
        {
            foreach (var sceneId in AuthoritativeSceneIds)
                if (!ReopenedSceneIds.Contains(sceneId) && TryFindLoadedScene(sceneId, out var scene) &&
                    (only.IsValid() ? scene == only : _receivedSnapshot || scene.isDirty || LastShared.SceneIds.Contains(sceneId))) yield return sceneId;
        }

        // A draft from while the connection was there is written again from
        // what is still different.
        private static bool IsOutdatedDraft(bool needsReview, TeamForgeTransformRecoveryScope drafted, string scenePath,
            TeamForgeTransformRecoveryScope scope, Scene scene) =>
            !needsReview && drafted.Key == scope.Key && (!scene.IsValid() || scenePath == scene.path);

        private static void PreserveLocalRenames(TeamForgeTransformRecoveryScope scope, bool review, Scene scene, List<EditedScene> edited)
        {
            if (!_renameScopeEnabled) return;
            foreach (var row in RenameRecovery.Rows())
                if (IsOutdatedDraft(row.needsReview, row.scope, row.scenePath, scope, scene) && !RenameRecovery.Remove(row.Key, out var error)) SetStatus(error);
            foreach (var own in edited)
                foreach (var shared in Authoritative.SceneSnapshot(own.Id))
                    if (!own.HasNameOf(shared) && TryRenameTarget(shared, out var target) && NameOf(target) != shared.Name)
                        ArchiveRename(scope, shared, target, review);
        }

        private static bool TryRenameTarget(TeamForgeHierarchyState shared, out GameObject target)
        {
            return TeamForgeObjectIdentity.TryResolveGameObject(shared.ObjectId, out target) && target != null &&
                TryGetSceneId(target.scene, out var sceneId) && sceneId == shared.SceneId && !IsUnsafePrefabContext(target) &&
                (!TeamForgeHierarchyIdentityRegistry.IsLogicalId(shared.ObjectId) ||
                 TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(shared.ObjectId, target) ||
                 TeamForgePrimitiveTemplateRuntime.IsTemplate(shared.PrimitiveTemplate));
        }

        private static string RenameKey(TeamForgeTransformRecoveryScope scope, TeamForgeHierarchyState shared) =>
            TeamForgeTransformRecoveryStore.TargetKey(scope.Key, shared.SceneId, shared.ObjectId);

        private static void ArchiveRename(TeamForgeTransformRecoveryScope scope, TeamForgeHierarchyState shared, GameObject target, bool review)
        {
            RenameRecovery.TryGet(RenameKey(scope, shared), out var previous);
            // A draft of another object that had this identity stays as it is.
            if (previous != null && (previous.createdRevision != shared.CreatedRevision || previous.scenePath != target.scene.path)) return;
            var row = new TeamForgeHierarchyRenameRecoveryRow {
                scope = scope, sceneId = shared.SceneId, scenePath = target.scene.path, objectId = shared.ObjectId,
                createdRevision = shared.CreatedRevision, authorityEpoch = _renameAuthorityEpoch,
                beforeName = shared.Name, desiredName = NameOf(target), operationId = previous?.operationId ?? string.Empty,
                needsReview = review || (previous?.needsReview ?? false),
            };
            if (previous != null && previous.desiredName == row.desiredName && previous.beforeName == row.beforeName &&
                previous.authorityEpoch == row.authorityEpoch && previous.needsReview == row.needsReview) return;
            if (!RenameRecovery.Put(row, out var error)) SetStatus(error);
        }

        // What Session Recovery sent again. Everything else is an ordinary edit.
        private static bool SendReviewedRename(ReviewedRenameCommand command, TeamForgeHierarchyRenameRecoveryRow row, string nameAtSend)
        {
            _renamePending = new PendingRenameRecovery { Key = row.Key, OperationId = row.operationId, DesiredName = row.desiredName, NameAtSend = nameAtSend };
            if (TrySendOperation(command, new TeamForgePendingHierarchyOperation(row.operationId, command.requestId, row.sceneId, row.objectId, "rename_object"))) return true;
            _renamePending = null;
            return false;
        }

        private static bool MarkRenameForReview(TeamForgePendingHierarchyOperation pending, string explanation)
        {
            if (_renamePending?.OperationId != pending.OperationId) return false;
            _renamePending = null;
            SetStatus(explanation + " The saved name remains available in Session Recovery.",
                "바꾼 이름을 공유하지 못했어요. Session Recovery 창에 남아 있어요.");
            return true;
        }

        private static bool ValidateRenameReceipt(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed,
            out string error)
        {
            error = string.Empty;
            var pending = _renamePending;
            if (pending == null || pending.OperationId != message.operationId) return true;
            if (message.requestId != _pendingOperation.RequestId || message.sceneId != _pendingOperation.SceneId ||
                message.objectId != _pendingOperation.ObjectId || message.kind != "rename_object" ||
                message.userId != TeamForgeConnectionService.Settings.UserId.Trim() || message.componentTopologyChanged ||
                message.deletedObjectIds.Length != 0 || changed.Count != 1 || changed[0].SceneId != message.sceneId ||
                changed[0].ObjectId != message.objectId || changed[0].Name != pending.DesiredName)
            {
                error = "The rename acknowledgement does not match the pending operation.";
                return false;
            }
            // One changed again meanwhile is shared by the next scan.
            if (TryRenameTarget(changed[0], out var target) && NameOf(target) == pending.NameAtSend) ApplyRecoveryName(target, pending.DesiredName);
            return true;
        }

        private static bool FailRenameContext(out string error)
        {
            error = "The current Hierarchy recovery source could not be verified. Preserve the local Scene before reconnecting.";
            return false;
        }

        private static bool IsSavedRename(TeamForgeHierarchyState state, GameObject target)
        {
            return TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && TryRenameScope(out var scope) &&
                TryRenameTarget(state, out var exact) && exact == target &&
                RenameRecovery.TryGet(RenameKey(scope, state), out var row) && row.createdRevision == state.CreatedRevision &&
                row.scenePath == target.scene.path && row.CoversSnapshotName(NameOf(target), state.Name, state.HierarchyRevision);
        }

        // A Scene that was opened with a draft can have been renamed again since,
        // before its first snapshot. That name is offered instead.
        private static void KeepNewerDraftName(TeamForgeHierarchyState state, GameObject target)
        {
            if (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable || !TryRenameScope(out var scope) ||
                !TryRenameTarget(state, out var exact) || exact != target ||
                !RenameRecovery.TryGet(RenameKey(scope, state), out var saved) ||
                NameOf(target) == saved.beforeName || NameOf(target) == saved.desiredName) return;
            ArchiveRename(scope, state, target, true);
        }

        private static void ConfirmSharedRenames(IEnumerable<TeamForgeHierarchyState> states)
        {
            if (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable || !TryRenameScope(out var scope)) return;
            foreach (var state in states)
            {
                if (!RenameRecovery.HasFor(state.ObjectId)) continue;
                var key = RenameKey(scope, state);
                if (!RenameRecovery.TryGet(key, out var row) || row.createdRevision != state.CreatedRevision || row.desiredName != state.Name)
                    continue;
                if (!RenameRecovery.Remove(key, out var error)) SetStatus(error);
            }
        }

        internal static bool TryRecoveryRenameShared(string key, out string name, out long revision)
        {
            name = string.Empty;
            revision = 0;
            if (!TryGetRecoveryRename(key, out _, out var state)) return false;
            name = state.Name;
            revision = state.HierarchyRevision;
            return true;
        }

        private static bool TryGetRecoveryRename(string key, out TeamForgeHierarchyRenameRecoveryRow row,
            out TeamForgeHierarchyState state)
        {
            state = null;
            return RenameRecovery.TryGet(key, out row) && SnapshotReady && TeamForgeConnectionService.HierarchyRenameRecoveryAvailable &&
                TryRenameScope(out var scope) && row.scope.Key == scope.Key &&
                Authoritative.TryGet(row.sceneId, row.objectId, out state) && row.createdRevision == state.CreatedRevision;
        }

        private static bool TryRecoveryRenameTarget(string key, out TeamForgeHierarchyRenameRecoveryRow row,
            out TeamForgeHierarchyState shared, out GameObject target, out string error)
        {
            target = null;
            error = "Join the same durable Session and load the exact saved non-Prefab target before reviewing this name.";
            if (!TryGetRecoveryRename(key, out row, out shared) || EditorApplication.isPlayingOrWillChangePlaymode ||
                !TryRenameTarget(shared, out target) || row.scenePath != target.scene.path || !TeamForgeColliderSyncService.IsSceneEditReady(row.sceneId))
                return false;
            error = string.Empty;
            return true;
        }

        internal static bool SelectRecoveryRenameTarget(string key, out string error)
        {
            if (!TryRecoveryRenameTarget(key, out _, out _, out var target, out error)) return false;
            using (TeamForgeTransformSyncService.SuppressSelectionLock())
            {
                if (Selection.activeGameObject == target && TeamForgeTransformSyncService.TrackedObject != target)
                    Selection.activeGameObject = null;
                Selection.activeGameObject = target;
            }
            return true;
        }

        internal static bool RestoreSharedRecoveryName(string key, out string error)
        {
            if (!TryRecoveryRenameTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (IsOperationPendingFor(row.sceneId, row.objectId))
            { error = "Wait for this target's Hierarchy result before restoring its name."; return false; }
            if (NameOf(target) != shared.Name && NameOf(target) != row.desiredName)
            {
                ArchiveRename(row.scope, shared, target, true);
                error = "The newer local name was preserved. Review it before restoring the shared name.";
                RaiseChanged();
                return false;
            }
            ApplyRecoveryName(target, shared.Name);
            RaiseChanged();
            return true;
        }

        internal static bool RequestRecoveryRenameLock(string key, out string error)
        {
            if (!TryRecoveryRenameTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (NameOf(target) != shared.Name || Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                TeamForgeTransformSyncService.TrackedObject != target || TeamForgeTransformSyncService.SelectedObjectId != row.objectId)
            {
                error = "Restore and select this exact target before requesting its lock.";
                return false;
            }
            if (Authority.Locks.TryGet(row.sceneId, row.objectId, out var lease) && lease.ownerConnectionId == Authority.ConnectionId)
                return true;
            if (TeamForgeTransformSyncService.RequestSelectedLock()) return true;
            error = "The selected target's lock could not be requested. Check the current lock status.";
            return false;
        }

        internal static bool ResubmitRecoveryRename(string key, long reviewedRevision, out string error)
        {
            if (!TryRecoveryRenameTarget(key, out var row, out var shared, out var target, out error)) return false;
            if (reviewedRevision != shared.HierarchyRevision)
            { error = "The shared Hierarchy changed. Review the current name before resubmitting."; return false; }
            if (row.desiredName == shared.Name) return RenameRecovery.Remove(key, out error);
            if (_pendingOperation != null || PendingSeeds.Count != 0 || NameOf(target) != shared.Name ||
                Selection.activeGameObject != target || Selection.gameObjects.Length != 1 ||
                !TeamForgeTransformSyncService.TryGetSelectedLock(out var lease) ||
                lease.sceneId != row.sceneId || lease.objectId != row.objectId || lease.ownerConnectionId != Authority.ConnectionId ||
                IsReconciliationPendingFor(row.sceneId, row.objectId, target))
            {
                error = "Restore and select this target, then acquire its fresh TeamForge lock before resubmitting the name.";
                return false;
            }
            var command = new ReviewedRenameCommand {
                type = "hierarchy_operation", kind = "rename_object", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(), sceneId = row.sceneId, objectId = row.objectId,
                baseRevision = Authority.SessionRevision, expectedHierarchyRevision = shared.HierarchyRevision, name = row.desiredName,
            };
            row.beforeName = shared.Name;
            row.operationId = command.operationId;
            row.reviewedCommitRevision = command.baseRevision + 1;
            row.authorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            row.needsReview = true;
            if (!RenameRecovery.Put(row, out error)) return false;
            if (SendReviewedRename(command, row, NameOf(target))) return true;
            error = "The reviewed rename could not be sent. Its recovery entry remains available.";
            return false;
        }

        internal static bool DiscardRecoveryRename(string key, out string error)
        {
            if (_renamePending?.Key == key)
            { error = "Wait for the pending rename result or disconnect before discarding this entry."; return false; }
            if (TryGetRecoveryRename(key, out var row, out var shared) && TryRenameTarget(shared, out var target) &&
                row.scenePath == target.scene.path && NameOf(target) != shared.Name)
            { error = "Restore the shared name before discarding this entry so the local name is not sent as a new edit."; return false; }
            if (!RenameRecovery.Remove(key, out error)) return false;
            RaiseChanged();
            return true;
        }

        private static void ApplyRecoveryName(GameObject target, string name)
        {
            if (NameOf(target) == name) return;
            using (TeamForgeRemoteApplyScope.Enter())
            {
                Undo.ClearUndo(target);
                target.name = name;
                EditorSceneManager.MarkSceneDirty(target.scene);
            }
        }
    }
}
