using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // What the Coordinator tells of the Hierarchy, and what becomes of an edit of this Editor
    // that it refuses (#1143).
    public static partial class TeamForgeHierarchySyncService
    {
        private static void OnHierarchyMessageReceived(string messageType, string json)
        {
            // Preserve unresolved local data until the user reviews it and
            // reconnects; a later snapshot must not bypass a recovery refusal.
            if (_recoveryBlocked || KeptScenes.RejoinsAfterPlay) return;
            switch (messageType)
            {
                case "hierarchy_snapshot":
                    HandleHierarchySnapshot(TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(json));
                    break;
                case "hierarchy_seed_accepted":
                    HandleSeedAccepted(TeamForgeProtocol.Deserialize<HierarchySeedAcceptedMessage>(json));
                    break;
                case "hierarchy_applied":
                    HandleHierarchyApplied(TeamForgeProtocol.Deserialize<HierarchyAppliedMessage>(json));
                    break;
                case "hierarchy_conflict":
                    HandleHierarchyConflict(TeamForgeProtocol.Deserialize<HierarchyConflictMessage>(json));
                    break;
            }
        }

        private static void HandleHierarchySnapshot(HierarchySnapshotMessage snapshot)
        {
            if (snapshot == null || snapshot.serverRevision < 0 || snapshot.objects == null || snapshot.tombstones == null)
            {
                RejectSnapshot("Hierarchy snapshot envelope is invalid.");
                return;
            }
            if (IsPlayScene && (snapshot.objects.Length != 0 || snapshot.tombstones.Length != 0))
            {
                KeptScenes.RejoinsAfterPlay = true;
                return;
            }

            var snapshotSceneIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sceneId in snapshot.sceneIds ?? Array.Empty<string>())
            {
                if (!ValidText(sceneId, 128) || !snapshotSceneIds.Add(sceneId.Trim()))
                {
                    RejectSnapshot("Hierarchy snapshot contains an invalid or duplicate Scene identity.");
                    return;
                }
            }

            var states = new List<TeamForgeHierarchyState>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in snapshot.objects)
            {
                if (!TeamForgeHierarchyState.TryFromRecord(record, out var state, out var error))
                {
                    RejectSnapshot(error);
                    return;
                }
                if (!ValidatePrimitiveRecord(state, out error))
                {
                    RejectSnapshot(error);
                    return;
                }
                var key = Key(state.SceneId, state.ObjectId);
                if (!keys.Add(key))
                {
                    RejectSnapshot("Hierarchy snapshot contains a duplicate Scene/Object identity.");
                    return;
                }
                states.Add(state);
                snapshotSceneIds.Add(state.SceneId);
            }

            foreach (var tombstone in snapshot.tombstones)
            {
                if (tombstone == null ||
                    !ValidText(tombstone.sceneId, 128) ||
                    !ValidText(tombstone.objectId, 512) ||
                    tombstone.deletedRevision < 1 ||
                    tombstone.deletedRevision > snapshot.serverRevision)
                {
                    RejectSnapshot("Hierarchy snapshot contains an invalid tombstone.");
                    return;
                }
                if (!keys.Add(Key(tombstone.sceneId, tombstone.objectId)))
                {
                    RejectSnapshot("Hierarchy snapshot contains a live/tombstone identity collision.");
                    return;
                }
                snapshotSceneIds.Add(tombstone.sceneId.Trim());
            }

            if (!ValidateParentGraph(states, out var graphError))
            {
                RejectSnapshot(graphError);
                return;
            }

            // Initial and later snapshots can carry unrelated authoritative
            // tombstones. Check loaded Prefab identity before either path
            // destroys anything. Retain the existing materialization check
            // afterward because native delete callbacks can change live state.
            if (snapshot.tombstones.Length != 0 &&
                states.Exists(state => !string.IsNullOrEmpty(state.PrefabAssetGuid) || state.PrefabChildScale || state.PrefabChildActive) &&
                !TryValidatePrefabRows(states.FindAll(state => TryFindLoadedScene(state.SceneId, out _)), out var prefabError))
            {
                RejectSnapshot(prefabError);
                return;
            }

            if (states.Exists(TeamForgeTransformSyncService.ConflictsWithOwnedPlayPlacement) ||
                Array.Exists(snapshot.tombstones, item =>
                    TeamForgeTransformSyncService.IsHoldingOwnedPlaySnapshotPose(item.sceneId, item.objectId)))
            {
                RejectSnapshot("Hierarchy changed the object with an unresolved Edit pose. Keep a local copy before reconnecting.");
                return;
            }

            var firstSnapshot = !_receivedSnapshot;
            if (firstSnapshot && !DeletionHistoryHoldsMatchSnapshot(states, snapshot.tombstones))
            {
                PauseHierarchyRecovery("A rejected saved deletion is still unresolved. " +
                    "Restore the original identity or verify the Host baseline before connecting again.", false);
                return;
            }
            PrefabParts.ForgetOutdated();
            if (firstSnapshot) ForgetSavedScenesOfAnotherSession(states, snapshot.tombstones, snapshot.serverRevision);
            var deleted = WithoutBroughtBack(firstSnapshot ? WithoutUndoneDeletion(snapshot.tombstones) : snapshot.tombstones, states);
            if (firstSnapshot && (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable || TeamForgeConnectionService.HierarchyReparentRecoveryAvailable ||
                TeamForgeConnectionService.HierarchySiblingRecoveryAvailable) &&
                !TryRenameScope(out _))
            {
                RejectSnapshot("The signed Project registry does not match this Editor's publication. Verify the Project and reconnect before recovering Hierarchy changes.");
                return;
            }
            foreach (var sceneId in snapshotSceneIds) TeamForgeDifferences.Remove(sceneId);
            TeamForgeHierarchyState protectedPlayRow = null;
            if (firstSnapshot && !PrepareInitialSnapshot(states, deleted, snapshotSceneIds, out var safetyError,
                    out protectedPlayRow))
            {
                RejectSnapshot(safetyError);
                return;
            }

            if (protectedPlayRow != null)
                TeamForgeTransformSyncService.HoldOwnedPlaySnapshotPose(protectedPlayRow, snapshot.serverRevision);
            Dictionary<string, GameObject> gone = null;
            var rows = !firstSnapshot ? WithoutHeldChanges(states, out gone) : LastShared.Plan != null ? LastShared.Plan.RowsFor(states) : states;
            if (firstSnapshot) RenewInOtherScenes(rows);
            if (!ApplyAuthoritativeSnapshot(rows, deleted, firstSnapshot, out var applyError))
            {
                RejectSnapshot(applyError);
                return;
            }

            PlayEdits.Clear();
            Authoritative.ReplaceAll(states, snapshot.tombstones);
            ConfirmSharedRenames(states);
            ConfirmSharedReparents(states);
            ConfirmSharedSiblingOrders();
            AuthoritativeSceneIds.Clear();
            foreach (var sceneId in snapshotSceneIds)
            {
                AuthoritativeSceneIds.Add(sceneId);
                // The answer to its objects can be lost with the connection.
                TeamForgeNewAssets.ShareScene(sceneId);
            }
            RebuildLocalReferenceIndex(states);
            if (gone != null)
                foreach (var pair in gone)
                    if (Authoritative.TryPeekByKey(pair.Key, out _)) LocalObjectByKey.TryAdd(pair.Key, pair.Value);
            if (!firstSnapshot) ArrangeHeldGroups(states);
            ClosedInspectorFlags.Clear();
            ReopenedSceneIds.Clear();
            _receivedSnapshot = true;
            if (firstSnapshot) DeletionHistoryHolds.Clear();
            NoteOpenScenesJoined();
            _appliedHierarchyRevision = snapshot.serverRevision;
            TeamForgeAuthorityView.ObserveRevision(snapshot.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(states, string.Empty, null);
            if (firstSnapshot) FinishRejoin();
            ConfirmPrimitiveDeletes();
            (ComponentEdits.Kept, ComponentEdits.AtConnection) = (null, null);
            ObserveSelectedComponents();
            RecordAllComponents();
            SetOrdinaryStatus(
                $"Hierarchy snapshot ready at revision {snapshot.serverRevision} " +
                $"({states.Count} object(s), {snapshot.tombstones.Length} tombstone(s)).");
            foreach (var sceneId in snapshotSceneIds)
                if (TryFindLoadedScene(sceneId, out var joined)) KeepSavedSceneAsJoined(joined);
            TrySeedMissingCleanScenes();
            _scanScheduled = true;
        }

        private static void HandleSeedAccepted(HierarchySeedAcceptedMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.requestId) ||
                !PendingSeeds.TryGetValue(message.requestId, out var pending))
            {
                return;
            }
            PendingSeeds.Remove(message.requestId);
            RetriedSeedSceneIds.Remove(pending.SceneId);
            AuthoritativeSceneIds.Add(pending.SceneId);
            TeamForgeDifferences.Remove(pending.SceneId);
            TeamForgeNewAssets.ShareScene(pending.SceneId);
            foreach (var state in pending.States)
            {
                Authoritative.Upsert(state);
                if (pending.LocalObjects.TryGetValue(state.ObjectId, out var target) && target != null)
                {
                    LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                }
            }
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(pending.States, pending.SceneId, null);
            RecordAllComponents();
            if (TryFindLoadedScene(pending.SceneId, out var seeded)) KeepSavedSceneAsJoined(seeded);
            SetOrdinaryStatus(message.idempotent
                ? $"Hierarchy baseline for {ShortId(pending.SceneId)} already matched the server."
                : $"Hierarchy baseline for {ShortId(pending.SceneId)} was seeded.");
            ResumeAfterSeedBatch();
        }

        private static void ResumeAfterSeedBatch()
        {
            if (_seedReplyDelayed) CheckSeedReplyDelay(EditorApplication.timeSinceStartup);
            if (PendingSeeds.Count != 0) return;
            _scanScheduled = true;
            TrySeedMissingCleanScenes();
        }

        private static void HandleHierarchyApplied(HierarchyAppliedMessage message)
        {
            if (message == null ||
                !ValidText(message.operationId, 128) ||
                !ValidText(message.sceneId, 128) ||
                !ValidText(message.objectId, 512) ||
                message.serverRevision < 1 ||
                message.changedObjects == null ||
                message.deletedObjectIds == null)
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Hierarchy applied message.");
                return;
            }

            if (message.kind == TeamForgeComponentEdits.OperationKind)
            {
                HandleComponentEditsApplied(message);
                return;
            }
            if (message.siblingShifts?.Length > 0)
            {
                // Before the Scene has arrived, that is the answer to all of it.
                if (!_receivedSnapshot) return;
                // With a revision that is here already, so are the places.
                if (message.serverRevision > _appliedHierarchyRevision && !TryAddShiftedRows(message))
                {
                    _missesChange = true;
                    return;
                }
            }

            var ownPending = _pendingOperation != null && _pendingOperation.OperationId == message.operationId;
            if (!ValidatePrimitiveReceipt(message, ownPending, out var receiptError))
            {
                PauseHierarchyRecovery(receiptError);
                return;
            }
            if (message.componentTopologyChanged && message.serverRevision < _appliedHierarchyRevision) return;
            if (!ownPending) NoteTeammatesChange(message.kind);
            if (message.replayed && ((message.kind == "rename_object" && TeamForgeConnectionService.HierarchyRenameRecoveryAvailable) ||
                (message.kind == "reparent_object" && TeamForgeConnectionService.HierarchyReparentRecoveryAvailable) ||
                (message.kind == "reorder_sibling" && TeamForgeConnectionService.HierarchySiblingRecoveryAvailable)))
            {
                // A receipt in the durable journal can describe an earlier
                // state. The observed snapshot or live commit remains current.
                if (ownPending && message.requestId == _pendingOperation.RequestId &&
                    (MarkRenameForReview(_pendingOperation, "The Coordinator returned a historical rename receipt.") ||
                     MarkReparentForReview(_pendingOperation, "The Coordinator returned a historical reparent receipt.") ||
                     MarkSiblingForReview(_pendingOperation, "The Coordinator returned a historical sibling receipt.")))
                {
                    FinishPending();
                }
                return;
            }

            var changed = new List<TeamForgeHierarchyState>();
            foreach (var record in message.changedObjects)
            {
                if (!TeamForgeHierarchyState.TryFromRecord(record, out var state, out var error))
                {
                    TeamForgeDiagnostics.Warning($"Rejected Hierarchy applied message: {error}");
                    return;
                }
                if (!ValidatePrimitiveRecord(state, out error))
                {
                    PauseHierarchyRecovery(error);
                    return;
                }
                changed.Add(state);
            }

            var playEdit = !ownPending && DeferPlayEdit(message, changed);
            if (!playEdit && IsPlayScene && (!ownPending || _pendingOperation.AuthorityBeforeLocalMutation))
            {
                PlayEdits.Clear();
                KeptScenes.RejoinsAfterPlay = true;
                SetStatus("A teammate changed the Scene. It is brought up to date when you leave Play Mode.");
                return;
            }

            if (message.kind == "create_object" && changed.Exists(row => row.PrefabChildScale || row.PrefabChildActive) &&
                message.serverRevision <= _appliedHierarchyRevision)
            {
                // An ordinary duplicate create can carry historical full rows
                // without a replay flag. Do not restore old child scales (or
                // their shared baseline) over a later edit. Unknown identity
                // is not a safe duplicate; preserve the local Scene for review.
                if (!ownPending && changed.TrueForAll(row =>
                    Authoritative.IsTombstoned(row.SceneId, row.ObjectId) ||
                    (Authoritative.TryGet(row.SceneId, row.ObjectId, out var current) &&
                     current.CreatedRevision == row.CreatedRevision && current.HierarchyRevision >= row.HierarchyRevision &&
                     current.PrefabPart == row.PrefabPart && current.PrefabChildScale == row.PrefabChildScale && current.PrefabChildActive == row.PrefabChildActive &&
                     current.PrefabAssetGuid == row.PrefabAssetGuid && current.PrefabSourceOrderHash == row.PrefabSourceOrderHash)))
                    return;
                PauseHierarchyRecovery("A historical Prefab child override receipt cannot be reconciled with the current Hierarchy.");
                return;
            }

            if (!ValidateNativePrimitiveBeforeApply(message, changed, out var nativeError))
            {
                PauseHierarchyRecovery(nativeError);
                return;
            }
            if (ownPending && (!ValidateRenameReceipt(message, changed, out var recoveryError) ||
                !ValidateReparentReceipt(message, changed, out recoveryError) || !ValidateSiblingReceipt(message, changed, out recoveryError)))
            {
                PauseHierarchyRecovery(recoveryError);
                return;
            }

            var duplicatePrimitive = message.componentTopologyChanged && !ownPending &&
                IsAuthoritativelyApplied(message.sceneId, message.serverRevision);
            // Keep recording remote authority while the Scene is closed or
            // the deferred reopen still owns this native write.
            // A different kind of commit can carry the same values in a
            // complete row. Do not replay that row onto the private copy.
            if (!playEdit && PlayEdits.Count > 0 &&
                (changed.Exists(row => PlayEdits.ContainsKey(Key(row.SceneId, row.ObjectId))) ||
                 Array.Exists(message.deletedObjectIds, id => PlayEdits.ContainsKey(Key(message.sceneId, id)))))
            {
                PauseHierarchyRecovery("A later change conflicted with an edit waiting for Edit Mode.");
                return;
            }
            if (!ownPending && !playEdit && WouldLoseReopenedEdit(message, changed))
            {
                PauseHierarchyRecovery("A shared deletion could discard edits in the reopened Scene. Your local Scene was kept for review.");
                return;
            }
            var deferWrite = playEdit || (!ownPending && !message.componentTopologyChanged && DeferRemoteSceneWrite(message));
            // The Scene first gets what teammates did while it was closed, on which this one builds.
            if (!deferWrite && !ownPending && !message.componentTopologyChanged && ReopenedSceneIds.Contains(message.sceneId) &&
                _pendingOperation?.SceneId != message.sceneId && PendingSeeds.Count == 0 && !ReconcileReopenedScenes()) return;
            // A committed remote Prefab create that this Editor cannot apply
            // leaves its Hierarchy behind authority. Pause before any native
            // creation, instead of simply reporting a warning and allowing
            // later local edits against the missing row.
            var remotePrefabCreate = !ownPending && !deferWrite && message.kind == "create_object" &&
                NewRows(changed).Exists(row => !string.IsNullOrEmpty(row.PrefabAssetGuid) || row.PrefabChildScale || row.PrefabChildActive);
            if (remotePrefabCreate && !TryValidatePrefabRows(NewRows(changed), out var prefabError))
            {
                _conflictCount += 1;
                PauseHierarchyRecovery(prefabError);
                TeamForgeDiagnostics.Warning(prefabError);
                return;
            }
            // A primitive made with Unity's own menu, or copied, is in the Scene
            // already, among whatever else was made there since. As after any
            // other edit made here, the next scan shares what still differs.
            if (!duplicatePrimitive && !deferWrite && !IsPendingNativeCreationReceipt(message) &&
                (!ownPending || _pendingOperation.AuthorityBeforeLocalMutation))
            {
                if (!ApplyRemoteAppliedMessage(message, WithoutChangedInstance(message, changed), out var applyError))
                {
                    _conflictCount += 1;
                    if (message.componentTopologyChanged || remotePrefabCreate) PauseHierarchyRecovery(applyError);
                    else if (!_recoveryBlocked)
                    {
                        _missesChange = true;
                        SetStatus($"Hierarchy apply blocked: {applyError}");
                    }
                    TeamForgeDiagnostics.Warning(applyError);
                    RaiseChanged();
                    return;
                }
            }

            if (!duplicatePrimitive) AcceptApplied(message, changed, ownPending, playEdit, isWritten: !deferWrite);
        }

        // Without the siblings that the new ones shifted. An instance among those can be
        // gone or unpacked here, which is still to be sent and no other copy of its Prefab.
        private static List<TeamForgeHierarchyState> NewRows(List<TeamForgeHierarchyState> changed) =>
            changed.FindAll(row => !Authoritative.Contains(row.SceneId, row.ObjectId));

        // The Scene has it, or gets it once it can be written. It is what everyone has now.
        private static void AcceptApplied(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed, bool ownPending, bool playEdit, bool isWritten)
        {
            var isRenewal = ownPending && message.kind == "delete_object" && IsRetired(message.sceneId, message.objectId);
            var placed = changed.FindAll(row => !Authoritative.TryPeekByKey(Key(row.SceneId, row.ObjectId), out var known) ||
                known.ParentObjectId != row.ParentObjectId || known.SiblingIndex != row.SiblingIndex);
            foreach (var state in changed)
            {
                // The others only have another place now.
                var isCreated = message.kind == "create_object" &&
                    (state.ObjectId == message.objectId || !Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out _));
                Authoritative.Upsert(state);
                AuthoritativeSceneIds.Add(state.SceneId);
                if (ownPending && state.ObjectId == message.objectId) Held.Missed.Remove(Key(state.SceneId, state.ObjectId));
                // It is the object that it was.
                if (message.Shifted?.Contains(state.ObjectId) == true && LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var same) && same != null) continue;
                if (!playEdit && TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target))
                {
                    LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                    if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                    {
                        TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
                    }
                    if (ownPending && isCreated) ShareComponentsOfCreated(state, target);
                    // One removed before it was selected here would not be missed.
                    else if (isCreated && TracksComponentEdits) ComponentEdits.Structure.Record(Key(state.SceneId, state.ObjectId), target);
                    if (!ownPending && message.kind == "create_object" && TeamForgeTilemapValues.On(target) != null) ComponentEdits.ToObserve.Enqueue(target);
                }
                // Deleted here while its creation was on its way.
                else if (ownPending && message.kind == "create_object") LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = null;
            }
            if (!ownPending && isWritten) ArrangeHeldGroups(placed);
            // A shared value can refer to an object that is here only now.
            if (message.kind == "create_object") RetryWaitingComponentEdits();
            using var gone = TeamForgeObjectIdentity.LookForAll(ownPending ? message.deletedObjectIds : Array.Empty<string>());
            foreach (var deletedObjectId in message.deletedObjectIds)
            {
                Authoritative.Remove(message.sceneId, deletedObjectId, true);
                LocalObjectByKey.Remove(Key(message.sceneId, deletedObjectId));
                UnsafePrefabKeys.Remove(Key(message.sceneId, deletedObjectId));
                PrefabLinks.Forget(Key(message.sceneId, deletedObjectId));
                TeamForgeDifferences.RemoveOf(DifferenceOf(Key(message.sceneId, deletedObjectId), string.Empty));
                // Undone here before the Coordinator answered.
                if (ownPending && TeamForgeObjectIdentity.TryResolveGameObject(deletedObjectId, out var back))
                {
                    TeamForgeHierarchyIdentityRegistry.Forget(deletedObjectId);
                    PrefabLinks.Renewed.Add(back);
                }
                else TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(deletedObjectId);
            }
            ConfirmNativePrimitiveOrigin(message, changed);
            ConfirmSharedRenames(changed);
            ConfirmSharedReparents(changed);
            ConfirmSharedSiblingOrders();

            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(changed, message.sceneId, message.deletedObjectIds);
            // Moved since its creation was sent.
            if (ownPending && message.kind == "create_object")
                foreach (var state in changed)
                    if (LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var made)) TeamForgeTransformSyncService.ShareMovedSince(state, made);
            ConfirmPrimitiveDeletes();
            _appliedHierarchyRevision = Math.Max(_appliedHierarchyRevision, message.serverRevision);
            if (message.componentTopologyChanged)
            {
                _appliedPrimitiveScene = message.sceneId;
                _appliedPrimitiveRevision = message.serverRevision;
                _appliedPrimitiveReplay = message.replayed;
            }
            if (ownPending)
            {
                var completed = _pendingOperation;
                if (_renamePending?.OperationId == completed.OperationId) _renamePending = null;
                if (_reparentPending?.OperationId == completed.OperationId) _reparentPending = null;
                if (_siblingPending?.OperationId == completed.OperationId) _siblingPending = null;
                FinishPending();
                _primitiveOperationJson = null;
                TeamForgeTransformSyncService.CompleteHierarchyReconciliation(
                    completed.SceneId,
                    completed.ObjectId);
            }
            SetOrdinaryStatus($"Hierarchy synchronized at revision {message.serverRevision}: {message.kind}.");
            if (!_scanScheduled && ownPending && LastLook.CanGoOn(message, isRenewal)) LastLook.GoesOn = true;
            else if (ownPending || !isWritten || !LastLook.WaitsAfterTeammate()) _scanScheduled = true;
            RaiseChanged();
        }

        private static void HandleHierarchyConflict(HierarchyConflictMessage message)
        {
            if (message == null)
            {
                return;
            }
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            if (RefuseComponentEdits(message.requestId, message.reason, message.detail)) return;
            _conflictCount += 1;

            if (_pendingOperation != null &&
                (!string.IsNullOrWhiteSpace(message.operationId) && message.operationId == _pendingOperation.OperationId))
            {
                var rejected = _pendingOperation;
                FinishPending();
                if (PauseRejectedDeletionHistoryLimit(rejected, message.reason, message.detail)) return;
                if (SendsAgain(rejected, message) || StaysForLackOfRoom(rejected, message.reason)) return;
                if (MarkRenameForReview(rejected, "The Coordinator rejected the rename (" + message.reason + ").") ||
                    MarkReparentForReview(rejected, "The Coordinator rejected the reparent (" + message.reason + ").") ||
                    MarkSiblingForReview(rejected, "The Coordinator rejected the sibling move (" + message.reason + ").")) return;
                if (rejected.AuthorityBeforeLocalMutation)
                    RejectPrimitiveOperation(message.reason);
                else
                    RevertLastLocalHierarchyChange(rejected, message.reason);
            }
            else if (PendingSeeds.TryGetValue(message.requestId ?? string.Empty, out var rejectedSeed))
            {
                PendingSeeds.Remove(message.requestId);
                // A teammate can advance the revision while the batch is in flight.
                // Re-capture the still-clean Scene once at the newer revision, not forever.
                var retry = message.reason == "hierarchy_seed_revision_conflict" &&
                    message.serverRevision > rejectedSeed.BaseRevision &&
                    RetriedSeedSceneIds.Add(rejectedSeed.SceneId);
                if (!retry && RejectedSeedSceneIds.Add(rejectedSeed.SceneId)) NoteSceneNotShared(rejectedSeed.SceneId, rejectedSeed.States.Count, message.reason);
                SetStatus(retry ? "Hierarchy baseline revision advanced; retrying the clean Scene after this batch." :
                    $"Hierarchy baseline seed conflicted ({message.reason}). Disconnect/reconnect after resolving the Scene state.");
                ResumeAfterSeedBatch();
            }
            else
            {
                // A repeated or late response must not replace the actionable
                // capacity hold with a generic conflict status.
                if (DeletionHistoryHolds.Count != 0 && message.reason == "hierarchy_tombstone_limit") return;
                SetStatus($"Hierarchy conflict ({message.reason}) at server revision {message.serverRevision}.");
            }
            TeamForgeDiagnostics.Warning(
                $"Hierarchy conflict {message.reason}: {message.detail} (server revision {message.serverRevision}).");
            RaiseChanged();
        }

        // A teammate's create, delete or move reached the Coordinator first,
        // and has been applied here before this answer. What is still
        // different in this Scene is sent again from there (#1143).
        private static bool SendsAgain(TeamForgePendingHierarchyOperation rejected, HierarchyConflictMessage message)
        {
            if (WasDeletedByTeammate(rejected))
            {
                SetStatus($"A teammate deleted this object before the {rejected.Kind} reached the Coordinator.");
                _scanScheduled = true;
                RaiseChanged();
                return true;
            }
            // Or this user deleted it, or undid its creation, while the answer was on its way.
            if (WasDeletedHereSince(rejected))
            {
                SetStatus($"This object was deleted here before the {rejected.Kind} reached the Coordinator.");
                _scanScheduled = true;
                RaiseChanged();
                return true;
            }
            // Or closed its Scene, which is compared with the shared one when it is opened again.
            if (!_recoveryBlocked && !rejected.AuthorityBeforeLocalMutation && !IsReviewed(rejected) && !TryFindLoadedScene(rejected.SceneId, out _)) return true;
            // Or a teammate selected something just before, and it waits for that.
            var taken = IsSelectedByTeammate(message.reason);
            // Only when there was something newer to see, or it would go on forever.
            if (_recoveryBlocked || (!taken && (message.reason != "stale_revision" || message.serverRevision != Authority.SessionRevision))) return false;
            var key = Key(rejected.SceneId, rejected.ObjectId);
            // What was sent again from Session Recovery is asked for there.
            if (IsReviewed(rejected)) return false;
            // What still has its shared parent goes back to its place there.
            if (taken && (rejected.Kind == "reorder_sibling" || rejected.Kind == "reparent_object") && CanGoBack(rejected.SceneId, rejected.ObjectId) &&
                (rejected.Kind == "reorder_sibling" || !Held.Moves.Contains(key))) return false;
            switch (rejected.Kind)
            {
                case "create_object" when rejected.AuthorityBeforeLocalMutation:
                    // One made from TeamForge's own menu is not in the Scene yet.
                    if (_nativePrimitiveOrigin?.OperationId != rejected.OperationId) return false;
                    _nativePrimitiveOrigin = null;
                    _primitiveOperationJson = null;
                    break;
                case "delete_object" when rejected.AuthorityBeforeLocalMutation:
                    return false;
                case "create_object":
                case "delete_object":
                case "reparent_object":
                case "reorder_sibling":
                    break;
                default:
                    // One object's value: only when its row changed meanwhile,
                    // as when something came in above it, and not this value.
                    if (taken || !StillDiffersFromNewerRow(rejected)) return false;
                    break;
            }
            if (taken) Held.Refused[key] = EditorApplication.timeSinceStartup + RefusedRetrySeconds;
            else SetStatus($"A teammate's change came first; sharing this {rejected.Kind} again.");
            _scanScheduled = true;
            RaiseChanged();
            return true;
        }

        // Not when its shared parent was deleted here, or is in it by now.
        private static bool CanGoBack(string sceneId, string objectId)
        {
            if (!Authoritative.TryPeekByKey(Key(sceneId, objectId), out var row) || string.IsNullOrEmpty(row.ParentObjectId)) return true;
            var parent = ResolveParent(row);
            return parent != null && (!TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null ||
                !parent.IsChildOf(target.transform));
        }

        private static bool IsReviewed(TeamForgePendingHierarchyOperation sent) =>
            _renamePending?.OperationId == sent.OperationId || _reparentPending?.OperationId == sent.OperationId ||
            _siblingPending?.OperationId == sent.OperationId;

        // The deletion is applied here already, so nothing is left to share or to restore.
        private static bool WasDeletedByTeammate(TeamForgePendingHierarchyOperation rejected) =>
            !_recoveryBlocked && !IsReviewed(rejected) && rejected.Kind != "create_object" && !rejected.AuthorityBeforeLocalMutation &&
            !Authoritative.Contains(rejected.SceneId, rejected.ObjectId);

        // Its row is as it was, and the deletion is what is left to share.
        private static bool WasDeletedHereSince(TeamForgePendingHierarchyOperation rejected) =>
            !_recoveryBlocked && !IsReviewed(rejected) && rejected.Kind != "create_object" && rejected.Kind != "delete_object" &&
            !rejected.AuthorityBeforeLocalMutation && IsGoneHere(rejected.SceneId, rejected.ObjectId);

        private static bool StillDiffersFromNewerRow(TeamForgePendingHierarchyOperation rejected)
        {
            var key = Key(rejected.SceneId, rejected.ObjectId);
            if (!Authoritative.TryPeekByKey(key, out var row) || row.HierarchyRevision <= rejected.BaseRevision ||
                !LocalObjectByKey.TryGetValue(key, out var target) || target == null) return false;
            return rejected.Kind switch
            {
                "rename_object" => NameOf(target) != row.Name,
                "set_active_state" => TeamForgeHierarchyState.ActiveStateOf(target) != row.ActiveState,
                "set_object_settings" => row.ObjectSettingsDiffer(target),
                _ => ComponentValueTypeOf(rejected.Kind) != null,
            };
        }

        private static void OnProtocolErrorReceived(ProtocolErrorMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.requestId))
            {
                return;
            }
            if (RefuseComponentEdits(message.requestId, message.code, message.message)) return;
            if (PendingByRequestId.TryGetValue(message.requestId, out var pending))
            {
                PendingByRequestId.Remove(message.requestId);
                if (_pendingOperation == pending) FinishPending();
                else ForgetPending(pending);
                _conflictCount += 1;
                if (PauseRejectedDeletionHistoryLimit(pending, message.code, message.message)) return;
                if (MarkRenameForReview(pending, "The Coordinator rejected the rename (" + message.code + ").") ||
                    MarkReparentForReview(pending, "The Coordinator rejected the reparent (" + message.code + ").") ||
                    MarkSiblingForReview(pending, "The Coordinator rejected the sibling move (" + message.code + ").")) return;
                if (pending.AuthorityBeforeLocalMutation)
                {
                    RejectPrimitiveOperation(message.code);
                    return;
                }
                if (message.code == "component_sync_required" &&
                    !TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId))
                {
                    _colliderSceneReady = false;
                    SetStatus("Collider Scene admission is pending; the rejected local Hierarchy delta is preserved.");
                    return;
                }
                RevertLastLocalHierarchyChange(pending, message.code);
                return;
            }
            if (PendingSeeds.TryGetValue(message.requestId, out var rejectedSeed))
            {
                PendingSeeds.Remove(message.requestId);
                RejectedSeedSceneIds.Add(rejectedSeed.SceneId);
                NoteSceneNotShared(rejectedSeed.SceneId, rejectedSeed.States.Count, message.code);
                _conflictCount += 1;
                SetStatus($"Hierarchy baseline seed rejected ({message.code}). Reconnect after resolving the Scene state.");
                ResumeAfterSeedBatch();
            }
        }

        // The Coordinator cannot safely retain the additional saved deletion
        // history. Reconnecting automatically cannot create that capacity,
        // and could replay the same locally missing object as another delete.
        private static bool PauseRejectedDeletionHistoryLimit(TeamForgePendingHierarchyOperation pending, string reason, string detail)
        {
            if (reason != "hierarchy_tombstone_limit" || pending.Kind != "delete_object" ||
                pending.AuthorityBeforeLocalMutation || Authoritative.IsTombstoned(pending.SceneId, pending.ObjectId))
                return false;

            RememberDeletionHistoryHold(pending);
            if (!string.IsNullOrEmpty(detail)) TeamForgeDiagnostics.Warning($"Hierarchy conflict {reason}: {detail}");
            var knownBaseline = AuthoritativeSceneIds.Contains(pending.SceneId) &&
                Authoritative.TryPeekByKey(Key(pending.SceneId, pending.ObjectId), out _);
            PauseHierarchyRecoveryCore("The local deletion was not committed (hierarchy_tombstone_limit). " +
                "The Coordinator preserved previous saved deletion records. Automatic reconnect will not fix this.", false, knownBaseline);
            return true;
        }

        private static void RevertLastLocalHierarchyChange(TeamForgePendingHierarchyOperation pending, string reason)
        {
            try
            {
                _suppressLocalChanges = true;
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    if (!TryRestoreRejectedTarget(pending.SceneId, pending.ObjectId, pending.Kind, out var error))
                    {
                        PauseHierarchyRecovery($"Local {pending.Kind} was rejected ({reason}); {error}");
                        return;
                    }
                }
                SetStatus(
                    $"Local {pending.Kind} was rejected ({reason}) and its authoritative target was restored. " +
                    "Review the authoritative Hierarchy before retrying.");
            }
            catch (Exception exception)
            {
                PauseHierarchyRecovery($"Local {pending.Kind} was rejected ({reason}); target recovery failed.");
                TeamForgeDiagnostics.Error($"Hierarchy target recovery failed: {exception.Message}");
            }
            finally
            {
                _suppressLocalChanges = false;
                _scanScheduled = !_recoveryBlocked;
                if (!_recoveryBlocked)
                    TeamForgeTransformSyncService.CompleteHierarchyReconciliation(pending.SceneId, pending.ObjectId);
            }
        }
    }
}
