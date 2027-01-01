using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Applies what the server confirms: Transform snapshots and receipts,
    // protocol errors, and the identity, parent and unsaved-edit checks that
    // decide whether a confirmed Transform may be written to the Scene.
    public static partial class TeamForgeTransformSyncService
    {
        private static void OnTransformMessageReceived(string messageType, string json)
        {
            if (Authority.HierarchySyncAvailable && !TeamForgeHierarchySyncService.SnapshotReady)
            {
                TeamForgeDiagnostics.Warning(
                    $"Ignored {messageType}: waiting for the authoritative Hierarchy snapshot.");
                return;
            }

            switch (messageType)
            {
                case "transform_snapshot":
                    HandleTransformSnapshot(json);
                    break;
                case "transform_applied":
                {
                    var applied = TeamForgeProtocol.Deserialize<TransformAppliedMessage>(json);
                    using (FocusOn(TargetFor(applied?.sceneId, applied?.objectId)))
                        HandleTransformApplied(applied);
                    break;
                }
                case "lock_granted":
                {
                    var granted = TeamForgeProtocol.Deserialize<LockStateMessage>(json);
                    using (FocusOn(TargetFor(granted?.lockState?.sceneId, granted?.lockState?.objectId)))
                        HandleLockGranted(granted);
                    break;
                }
                case "lock_state_changed":
                {
                    var changed = TeamForgeProtocol.Deserialize<LockStateMessage>(json);
                    using (FocusOn(TargetFor(changed?.lockState?.sceneId, changed?.lockState?.objectId)))
                        HandleLockChanged(changed);
                    break;
                }
                case "lock_denied":
                {
                    var denied = TeamForgeProtocol.Deserialize<LockDeniedMessage>(json);
                    using (FocusOn(TargetFor(denied?.lockState?.sceneId, denied?.lockState?.objectId)))
                        HandleLockDenied(denied);
                    break;
                }
                case "lock_released":
                {
                    var released = TeamForgeProtocol.Deserialize<LockReleasedMessage>(json);
                    using (FocusOn(TargetFor(released?.sceneId, released?.objectId)))
                        HandleLockReleased(released);
                    break;
                }
            }
        }

        internal static bool IsMoveRequest(string requestId) => !string.IsNullOrEmpty(requestId) && PendingOperationByRequestId.ContainsKey(requestId);

        private static void OnProtocolErrorReceived(ProtocolErrorMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.requestId))
            {
                return;
            }

            var target = PendingOperationByRequestId.TryGetValue(message.requestId, out var pendingTarget)
                ? TargetFor(pendingTarget.SceneId, pendingTarget.ObjectId)
                : TargetForLockRequest(message.requestId);
            using (FocusOn(target))
            {
                HandleTransformProtocolError(message);
            }
        }

        private static void HandleTransformProtocolError(ProtocolErrorMessage message)
        {
            if (PendingOperationByRequestId.TryGetValue(message.requestId, out var pending))
            {
                var lockRequired = string.Equals(message.code, "lock_required", StringComparison.Ordinal);
                if (lockRequired && KeepsRefusedPose(pending))
                {
                    if (pending.RecoveryKey != null && !_transformRecovery.Remove(pending.RecoveryKey, out var error)) TeamForgeDiagnostics.Warning(error);
                    RemovePendingOperation(pending.OperationId, message.requestId);
                    return;
                }
                MarkRejectedRecovery(pending);
                RemovePendingOperation(pending.OperationId, message.requestId);
                if (IsComponentReadinessRefusal(message, pending.SceneId))
                {
                    if (pending.SceneId == _selectedSceneId && pending.ObjectId == _selectedObjectId)
                    {
                        _awaitingColliderScene = true;
                        _dirty = true;
                        // Sending advanced the observation cursor. Restore only
                        // that cursor, not the Scene, so the still-local delta can
                        // be resubmitted after admission and a fresh lock grant.
                        if (_lastConfirmedState != null) _lastObservedState = _lastConfirmedState.Clone();
                        if (_selectedLockGranted)
                            SendLockReleaseFor(_selectedSceneId, _selectedObjectId, true);
                        _selectedLockGranted = false; _selectedLockExpiresAt = 0;
                        _pendingLockRequestId = string.Empty; _nextLockRenewalAt = 0;
                    }
                    SetStatus("Collider Scene admission is required; the rejected local Transform remains pending.");
                    return;
                }
                var objectKey = ObjectKey(pending.SceneId, pending.ObjectId);
                ProtectedConflictKeys.Add(objectKey);
                if (lockRequired)
                {
                    RecoverableTransformConflicts.MarkLockRequired(pending.SceneId, pending.ObjectId);
                }
                else
                {
                    RecoverableTransformConflicts.MarkNonRecoverable(pending.SceneId, pending.ObjectId);
                }

                if (pending.SceneId == _selectedSceneId && pending.ObjectId == _selectedObjectId)
                {
                    _syncBlocked = true;
                    _dirty = false;
                    if (_selectedLockGranted)
                    {
                        SendLockReleaseFor(_selectedSceneId, _selectedObjectId);
                        _selectedLockGranted = false;
                        _selectedLockExpiresAt = 0;
                    }
                    SetStatus(
                        lockRequired
                            ? "Transform rejected (lock_required); waiting for the active edit to end before restoring authority."
                            : $"Transform rejected ({message.code}); local value was not shared. " +
                              "Review it, then disconnect and reconnect.");
                }

                if (lockRequired)
                {
                    TeamForgeDiagnostics.Warning(
                        $"Transform operation {ShortId(pending.OperationId)} was rejected because this connection no longer owns the lock. " +
                        "The local value will be restored after the active edit ends.");
                    TryRecoverSelectedLockRequiredConflict();
                }
                else
                {
                    TeamForgeDiagnostics.Warning(
                        $"Transform operation {ShortId(pending.OperationId)} was rejected by the server ({message.code}). " +
                        $"The affected object {ShortId(pending.ObjectId)} is blocked until reconnect.");
                }
                return;
            }

            if (message.requestId == _pendingLockRequestId)
            {
                _pendingLockRequestId = string.Empty;
                _selectedLockGranted = false;
                if (IsComponentReadinessRefusal(message, _selectedSceneId))
                {
                    _awaitingColliderScene = true; _dirty = true;
                    _selectedLockExpiresAt = 0; _nextLockRenewalAt = 0;
                    if (_lastConfirmedState != null) _lastObservedState = _lastConfirmedState.Clone();
                    SetStatus("Collider Scene admission is required before the selected object's lock can be reacquired.");
                }
                else if (message.code == "connection_lock_limit" || message.code == "session_lock_limit")
                {
                    // Retrying every frame would only hit the same limit and the
                    // message-rate limit. Stop until the selection changes.
                    _lockLimitRefused = true;
                    SetStatus($"Lock request rejected ({message.code}); this object's edits are not shared.");
                }
                else SetStatus($"Lock request rejected ({message.code}).");
            }
        }

        private static bool IsComponentReadinessRefusal(ProtocolErrorMessage message, string sceneId)
        {
            return message.code == "component_sync_required" && !string.IsNullOrEmpty(sceneId) &&
                TeamForgeConnectionService.ComponentPropertySyncAvailable &&
                TeamForgeConnectionService.RequiredComponentSceneId == sceneId;
        }

        private static void HandleTransformSnapshot(string json)
        {
            var snapshot = TeamForgeProtocol.Deserialize<TransformSnapshotMessage>(json);
            if (snapshot == null || snapshot.serverRevision < 0 ||
                snapshot.transforms == null || snapshot.locks == null)
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Transform snapshot envelope.");
                return;
            }

            var validated = new List<ValidatedTransform>();
            var objectKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var message in snapshot.transforms)
            {
                if (!TryValidateApplied(message, out var state, out var error))
                {
                    TeamForgeDiagnostics.Warning($"Rejected Transform snapshot: {error}");
                    return;
                }
                if (message.serverRevision > snapshot.serverRevision)
                {
                    TeamForgeDiagnostics.Warning(
                        "Rejected Transform snapshot containing a future object revision.");
                    return;
                }

                var key = message.sceneId + "\n" + message.objectId;
                if (!objectKeys.Add(key))
                {
                    TeamForgeDiagnostics.Warning("Rejected Transform snapshot with duplicate object state.");
                    return;
                }
                validated.Add(new ValidatedTransform(message, state));
            }

            var candidateLocks = new TeamForgeLockRegistry();
            if (!candidateLocks.ReplaceAll(snapshot.locks, out var lockError))
            {
                TeamForgeDiagnostics.Warning($"Rejected Transform snapshot: {lockError}");
                return;
            }

            if (!TeamForgeAuthorityView.ReplaceLocks(snapshot.locks, out lockError))
            {
                TeamForgeDiagnostics.Warning($"Rejected Transform snapshot: {lockError}");
                return;
            }
            foreach (var lease in snapshot.locks) ObservePeerLock(lease, snapshot.serverTimestampUnixMs);
            SceneView.RepaintAll();

            validated.Sort((left, right) =>
                left.Message.serverRevision.CompareTo(right.Message.serverRevision));
            var initiallyDirtyScenes = ConsumeInitialTransformSnapshotDirtyScenes();
            TeamForgeAuthorityView.ObserveRevision(snapshot.serverRevision);
            SnapshotConflictCount = 0;
            LatestObjectRevisions.Clear();
            PlayModeDeferredTransforms.Clear();
            ClosedSceneTransforms.Clear();
            ProtectedConflictKeys.Clear();
            RecoverableTransformConflicts.Clear();
            RestoreOwnedPlaySnapshotProtection();
            foreach (var item in validated)
            {
                var objectKey = ObjectKey(item.Message.sceneId, item.Message.objectId);
                if (IsHoldingOwnedPlaySnapshotPose(item.Message.sceneId, item.Message.objectId) &&
                    (snapshot.serverRevision < _ownedPlayHierarchyRevision ||
                     (LatestObjectRevisions.TryGetValue(objectKey, out var heldRevision) &&
                      heldRevision >= item.Message.serverRevision))) continue;
                RememberOperation(item.Message.operationId);
                LatestObjectRevisions[objectKey] = item.Message.serverRevision;
                ObserveRecoveryTransform(item.Message, item.State);
                TeamForgeHierarchySyncService.ObserveAuthoritativeTransform(
                    item.Message.sceneId, item.Message.objectId, item.State, item.Message.serverRevision);
                if (IsHoldingOwnedPlaySnapshotPose(item.Message.sceneId, item.Message.objectId))
                {
                    ObserveOwnedPlaySnapshotChoice(item.Message, item.State, snapshot.serverRevision);
                    continue;
                }
                if (KeptPoses.Waiting.ContainsKey(objectKey) || TargetFor(item.Message.sceneId, item.Message.objectId)?.KeptPose == true)
                    continue; // Moved only here.
                if (!ApplyOrDeferAuthoritativeTransform(
                        item.Message,
                        item.State,
                        true,
                        initiallyDirtyScenes))
                {
                    ProtectedConflictKeys.Add(objectKey);
                    SnapshotConflictCount += 1;
                    var blockedTarget = TargetFor(item.Message.sceneId, item.Message.objectId);
                    if (blockedTarget != null)
                    {
                        using (FocusOn(blockedTarget)) _syncBlocked = true;
                    }
                }
            }

            _recoverySnapshotReady = true;
            if (TrackedSelectionCount == 0)
            {
                RefreshSelectedLockFromRegistry(snapshot.serverTimestampUnixMs);
            }
            else
            {
                ForEachTrackedTarget(() => RefreshSelectedLockFromRegistry(snapshot.serverTimestampUnixMs));
            }
            TeamForgeDiagnostics.Info(
                $"Transform snapshot applied at revision {Authority.SessionRevision} " +
                $"({validated.Count} object state(s), {snapshot.locks.Length} lock(s), " +
                $"{SnapshotConflictCount} protected conflict(s)).");
            RaiseChanged();
        }

        private static void HandleTransformApplied(TransformAppliedMessage message)
        {
            if (!TryValidateApplied(message, out var state, out var error))
            {
                TeamForgeDiagnostics.Warning($"Rejected Transform operation: {error}");
                return;
            }

            if (AppliedOperationIds.Contains(message.operationId))
            {
                RemovePendingOperation(message.operationId, message.requestId);
                TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
                return;
            }

            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "DIAG {0} {1} {2} {3}", "pose came", TeamForgeObjectIdentity.TryResolveGameObject(message.objectId, out var diag) ? diag.name : "-", message.objectId, state.LocalRotation);
            var objectKey = ObjectKey(message.sceneId, message.objectId);
            if (LatestObjectRevisions.TryGetValue(objectKey, out var latestObjectRevision) &&
                message.serverRevision <= latestObjectRevision)
            {
                RememberOperation(message.operationId);
                RemovePendingOperation(message.operationId, message.requestId);
                TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
                return;
            }

            BeforeRecoveryReceipt(message, state);
            ObserveRecoveryTransform(message, state);
            // Not when the changes before it wait for a file.
            if (message.serverRevision > Authority.SessionRevision + 1 &&
                TeamForgeConnectionService.KnownRevision(message.serverRevision) == message.serverRevision)
            {
                TeamForgeDiagnostics.Warning(
                    $"Transform revision gap detected: local {Authority.SessionRevision}, received {message.serverRevision}. " +
                    "Reconnect to request a full in-memory snapshot.");
            }

            RememberOperation(message.operationId);
            LatestObjectRevisions[objectKey] = message.serverRevision;
            TeamForgeHierarchySyncService.ObserveAuthoritativeTransform(
                message.sceneId, message.objectId, state, message.serverRevision);
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            var ownPending = RemovePendingOperation(message.operationId, message.requestId);
            // A teammate moved it after all.
            if (!ownPending)
            {
                KeptPoses.Waiting.Remove(objectKey);
                if (TargetFor(message.sceneId, message.objectId) is { } moved) moved.KeptPose = false;
            }
            if (ownPending &&
                message.sceneId == _selectedSceneId &&
                message.objectId == _selectedObjectId)
            {
                _lastConfirmedState = state.Clone();
            }
            else if (!ownPending && IsHoldingOwnedPlaySnapshotPose(message.sceneId, message.objectId))
            {
                ObserveOwnedPlaySnapshotChoice(message, state, Math.Max(Authority.SessionRevision, message.serverRevision));
            }
            else if (!ownPending && ProtectedConflictKeys.Contains(objectKey))
            {
                if (RecoverableTransformConflicts.IsLockRequired(message.sceneId, message.objectId))
                {
                    RecoverableTransformConflicts.DeferAuthoritativeTransform(message);
                    if (message.sceneId == _selectedSceneId && message.objectId == _selectedObjectId)
                    {
                        TryRecoverSelectedLockRequiredConflict();
                    }
                }
                else if (RecoverableTransformConflicts.IsUnsavedLocal(message.sceneId, message.objectId))
                {
                    RecoverableTransformConflicts.DeferAuthoritativeTransform(message);
                }
                else
                {
                    TeamForgeDiagnostics.Warning(
                        $"Protected unresolved local Transform conflict from live overwrite: {ShortId(message.objectId)}. " +
                        "Save or revert the local Scene, then disconnect and reconnect.");
                }
            }
            else if (!ownPending && RecoverableTransformConflicts.IsKeepingLocal(message.sceneId, message.objectId))
            {
                // The user kept their pose; it is sent over this one once they hold the lock.
                RecoverableTransformConflicts.DeferAuthoritativeTransform(message);
            }
            else if (!ownPending && TeamForgeHierarchySyncService.IsAwaitingReopenTransform(message.sceneId))
            {
                HoldAuthoritativeReopenTransform(message, state);
            }
            else if (!ownPending)
            {
                ApplyOrDeferAuthoritativeTransform(message, state, false, null);
            }
            RaiseChanged();
        }

        internal static bool TryRecoverSelectedLockRequiredConflict()
        {
            if (_selectedObject == null ||
                string.IsNullOrWhiteSpace(_selectedSceneId) ||
                string.IsNullOrWhiteSpace(_selectedObjectId))
            {
                return false;
            }

            var objectKey = ObjectKey(_selectedSceneId, _selectedObjectId);
            if (!ProtectedConflictKeys.Contains(objectKey) ||
                !RecoverableTransformConflicts.IsLockRequired(_selectedSceneId, _selectedObjectId) ||
                GUIUtility.hotControl != 0 ||
                TeamForgeAnimationPreview.DrivesPose(_selectedObject) ||
                HasPendingTransformForObject(_selectedSceneId, _selectedObjectId))
            {
                return false;
            }

            if (RecoverableTransformConflicts.TryGetDeferredAuthoritativeTransform(
                    _selectedSceneId,
                    _selectedObjectId,
                    out var deferredMessage))
            {
                if (!TryValidateApplied(deferredMessage, out var deferredState, out var error))
                {
                    RecoverableTransformConflicts.MarkNonRecoverable(_selectedSceneId, _selectedObjectId);
                    TeamForgeDiagnostics.Warning(
                        $"Deferred Transform conflict recovery was invalid and remains fail-closed: {error}");
                    return false;
                }
                if (!ApplyAuthoritativeTransform(deferredMessage, deferredState, false, null))
                {
                    RecoverableTransformConflicts.MarkNonRecoverable(_selectedSceneId, _selectedObjectId);
                    TeamForgeDiagnostics.Warning(
                        "Lock-contention recovery encountered a non-recoverable Transform authority conflict; reconnect is still required.");
                    return false;
                }
            }
            else
            {
                if (_lastConfirmedState == null ||
                    !TeamForgeTransformState.ApplyRemote(_selectedObject, _lastConfirmedState))
                {
                    return false;
                }
                _lastObservedState = _lastConfirmedState.Clone();
                _dirty = false;
                SceneView.RepaintAll();
            }

            ProtectedConflictKeys.Remove(objectKey);
            RecoverableTransformConflicts.Remove(_selectedSceneId, _selectedObjectId);
            _syncBlocked = false;
            _selectedLockGranted = false;
            _selectedLockExpiresAt = 0;
            _pendingLockRequestId = string.Empty;
            _dirty = false;
            RefreshSelectedLockStatusAfterLockRequiredRecovery();
            TeamForgeDiagnostics.Info(
                "Recovered a lock-contention Transform conflict by restoring the latest authoritative value.");
            RaiseChanged();
            return true;
        }

        private static bool HasPendingTransformForObject(string sceneId, string objectId)
        {
            foreach (var pending in PendingOperationByRequestId.Values)
            {
                if (pending.SceneId == sceneId && pending.ObjectId == objectId)
                {
                    return true;
                }
            }
            return false;
        }

        private static void RefreshSelectedLockStatusAfterLockRequiredRecovery()
        {
            if (_selectedObject == null)
            {
                return;
            }

            if (!Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var lockState))
            {
                SetStatus("Object is unlocked. Edit to acquire.");
                return;
            }

            if (lockState.ownerConnectionId == Authority.ConnectionId)
            {
                // lock_required came from the server, so a self-owned registry entry here is stale.
                // Never re-arm sending from that stale local view; wait for the next authority event.
                SetStatus("Transform restored; waiting for authoritative lock state refresh.");
                return;
            }

            HandleSelectedLockLoss($"Locked by {lockState.ownerDisplayName}.");
        }

        private static bool TryValidateApplied(
            TransformAppliedMessage message,
            out TeamForgeTransformState state,
            out string error)
        {
            state = null;
            if (message == null ||
                !ValidText(message.operationId, 128) ||
                !ValidText(message.userId, 128) ||
                !ValidText(message.sceneId, 128) ||
                !ValidText(message.objectId, 512) ||
                message.baseRevision < 0 ||
                message.serverRevision < 1)
            {
                error = "Transform metadata is invalid.";
                return false;
            }

            return TeamForgeTransformState.TryFromMessage(message, out state, out error);
        }

        private static bool ApplyAuthoritativeTransform(
            TransformAppliedMessage message,
            TeamForgeTransformState state,
            bool protectInitiallyDirtyScene,
            HashSet<Scene> initiallyDirtyScenes) =>
            ReconcileAuthoritativeTransform(message, state, protectInitiallyDirtyScene, initiallyDirtyScenes, out _);

        private static bool ReconcileAuthoritativeTransform(
            TransformAppliedMessage message,
            TeamForgeTransformState state,
            bool protectInitiallyDirtyScene,
            HashSet<Scene> initiallyDirtyScenes,
            out bool reconciled)
        {
            // The ordinary return value is an intake decision; holding or
            // skipping a missing target is not a reconciled Scene object.
            reconciled = false;
            // A teammate still moves what waits here to be deleted for everyone.
            if (TeamForgeHierarchySyncService.IsDeletedHere(message.sceneId, message.objectId)) return true;
            if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(message.objectId) &&
                !TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(message.objectId))
            {
                ProtectedConflictKeys.Add(ObjectKey(message.sceneId, message.objectId));
                TeamForgeDiagnostics.Warning(
                    $"Ignored Transform for {ShortId(message.objectId)}: logical identity is not confirmed by the current Hierarchy authority.");
                return false;
            }
            if (!TeamForgeObjectIdentity.TryResolveGameObject(message.objectId, out var target))
            {
                if (HoldTransformForClosedScene(message, state))
                {
                    return true;
                }
                TeamForgeDiagnostics.Warning(
                    $"Transform target is not loaded or does not match Scene: {ShortId(message.objectId)}.");
                return true;
            }
            if (!Baseline.TryGetCanonicalObjectId(message.sceneId, target, out var canonicalObjectId) ||
                canonicalObjectId != message.objectId)
            {
                ProtectedConflictKeys.Add(ObjectKey(message.sceneId, message.objectId));
                TeamForgeDiagnostics.Warning(
                    $"Ignored Transform for {target.name}: object identity does not match the current authority baseline.");
                return false;
            }
            if (PrefabStageUtility.GetPrefabStage(target) != null)
            {
                ProtectedConflictKeys.Add(ObjectKey(message.sceneId, message.objectId));
                TeamForgeDiagnostics.Warning(
                    $"Ignored Transform for {target.name}: Prefab Mode is outside Phase 2 scope.");
                return false;
            }
            if (!TryGetSceneId(target, out var actualSceneId) ||
                actualSceneId != message.sceneId)
            {
                TeamForgeDiagnostics.Warning(
                    $"Transform target is not loaded or does not match Scene: {ShortId(message.objectId)}.");
                return true;
            }
            if (!Baseline.Contains(message.sceneId, message.objectId))
            {
                ProtectedConflictKeys.Add(ObjectKey(message.sceneId, message.objectId));
                TeamForgeDiagnostics.Warning(
                    $"Ignored Transform for {target.name}: object is not in the clean Scene baseline.");
                return false;
            }
            if (!Baseline.TryGetCanonicalParentObjectId(
                    message.sceneId,
                    target,
                    out var actualParentObjectId) ||
                !Baseline.MatchesParent(message.sceneId, message.objectId, actualParentObjectId))
            {
                HierarchyBlockedKeys.Add(ObjectKey(message.sceneId, message.objectId));
                // Moved while the connection was gone. Its new place is shared next, with where it is there.
                if (protectInitiallyDirtyScene && TeamForgeHierarchySyncService.IsReconciliationPendingFor(message.sceneId, message.objectId, target)) return true;
                TeamForgeDiagnostics.Warning(
                    $"Ignored Transform for {target.name}: parent differs from the clean Scene baseline.");
                return false;
            }

            if (protectInitiallyDirtyScene &&
                initiallyDirtyScenes != null &&
                initiallyDirtyScenes.Contains(target.scene))
            {
                var localState = TeamForgeTransformState.Capture(target.transform);
                if (localState != null && !localState.ApproximatelyEquals(state))
                {
                    RecoverableTransformConflicts.MarkUnsavedLocal(message);
                    TeamForgeDiagnostics.Warning(
                        $"Protected local unsaved Transform from snapshot overwrite: {target.name}. " +
                        UnsavedLocalConflictChoice);
                    return false;
                }
            }

            // A snapshot row or receipt whose last writer is this user carries
            // that user's own confirmed edit, so it keeps their personal Undo.
            var ownLastEdit = !string.IsNullOrEmpty(message.userId) && string.Equals(
                message.userId,
                TeamForgeConnectionService.Settings.UserId?.Trim(),
                StringComparison.Ordinal);
            if (!TeamForgeTransformState.ApplyRemote(target, state, ownLastEdit))
            {
                TeamForgeDiagnostics.Warning($"Could not apply Transform for {target.name}.");
                return true;
            }

            reconciled = true;
            var trackedTarget = TargetFor(message.sceneId, message.objectId);
            if (trackedTarget != null)
            {
                using (FocusOn(trackedTarget))
                {
                    _lastObservedState = state.Clone();
                    _lastConfirmedState = state.Clone();
                    _dirty = false;
                }
            }
            SceneView.RepaintAll();
            return true;
        }
    }
}
