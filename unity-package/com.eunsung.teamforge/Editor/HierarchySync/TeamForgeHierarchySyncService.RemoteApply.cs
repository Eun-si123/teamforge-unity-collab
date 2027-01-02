using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A teammate's change in the open Scenes (#1143).
    public static partial class TeamForgeHierarchySyncService
    {
        private static bool ApplyRemoteAppliedMessage(
            HierarchyAppliedMessage message,
            List<TeamForgeHierarchyState> changed,
            out string error)
        {
            if (changed.Exists(TeamForgeTransformSyncService.ConflictsWithOwnedPlayPlacement) ||
                Array.Exists(message.deletedObjectIds, objectId =>
                    TeamForgeTransformSyncService.IsHoldingOwnedPlaySnapshotPose(message.sceneId, objectId)))
            {
                error = "A teammate moved or deleted the object with an unresolved Edit pose. Keep a local copy before reconnecting.";
                return false;
            }
            if (message.deletedObjectIds.Length != 0)
                using (TeamForgeRemoteApplyScope.Enter())
                    MoveOutOfDeleted(Array.ConvertAll(message.deletedObjectIds, id =>
                        new TeamForgeHierarchyTombstoneRecord { sceneId = message.sceneId, objectId = id }), changed);
            if (message.componentTopologyChanged && message.deletedObjectIds.Length > 0 &&
                !ValidatePrimitiveDeletionFrame(message, out error)) return false;
            if (message.kind == "create_object" && !TryValidatePrefabRows(NewRows(changed), out error)) return false;
            changed = WithoutMissingParts(changed);
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    var keepsUnsent = KeepsUnsentEdits(message);
                    KeepLocalSiblingsInPlace(changed);
                    var deleted = new List<KeyValuePair<string, string>>();
                    foreach (var deletedObjectId in message.deletedObjectIds)
                        deleted.Add(new KeyValuePair<string, string>(message.sceneId, deletedObjectId));
                    if (!TryDestroyDeletedObjects(deleted, "Remote delete target changed Scene ownership locally.",
                            out _, out error)) return false;

                    TryFindLoadedScene(message.sceneId, out var scene);
                    foreach (var state in GetRemotePlacementApplyOrder(message, changed))
                    {
                        if (keepsUnsent && WentAlong(message, state, scene)) continue;
                        if (_receivedSnapshot && KeepsUnsentDeletion(state))
                        {
                            TakeEditOfOutgoing(state);
                            continue;
                        }
                        var applyTransform =
                            (message.kind == "create_object" || message.kind == "reparent_object") &&
                            (state.ObjectId == message.objectId ||
                             (state.PrefabPart && message.kind == "create_object" && TeamForgeConnectionService.PrefabOverridesAvailable));
                        var liveRename = message.kind == "rename_object" && !message.replayed &&
                            !message.componentTopologyChanged && message.deletedObjectIds.Length == 0 &&
                            changed.Count == 1 && state.SceneId == message.sceneId;
                        var liveObjectEdit = state.ObjectId == message.objectId &&
                            (liveRename || message.kind == "set_active_state" || message.kind == "set_object_settings")
                            ? message.kind : null;
                        var isolatedBefore = changed.Count == 1 && liveObjectEdit != null &&
                            !ParentLockedByOther(state.SceneId, state.ObjectId)
                            ? IsolatedObjectEditBaseline(message, state) : null;
                        // Only a fresh flag-only receipt can safely distinguish unchanged
                        // values in the full row from an independent, still-unsent edit.
                        var freshInspectorEdit = liveObjectEdit != null && isolatedBefore != null && isolatedBefore.Name == state.Name &&
                            _receivedSnapshot && !EditorApplication.isPlayingOrWillChangePlaymode &&
                            message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision == message.baseRevision;
                        var here = WithUnsentPlacement(state);
                        if (state.ObjectId == message.objectId && here.ParentObjectId == state.ParentObjectId &&
                            (applyTransform ? IsHeldGroup(state.SceneId, state.ParentObjectId)
                                : message.kind == "reorder_sibling" && Held.Reordered.Contains(Key(state.SceneId, state.ParentObjectId))))
                            here.SiblingIndex = PlaceBehindShared(state);
                        if (!EnsureAndApplyObjectCore(here, out var target, out error, applyTransform, false,
                                liveObjectEdit, isolatedBefore, freshInspectorEdit,
                                keepsUnsent && liveObjectEdit == null && !ParentLockedByOther(state.SceneId, state.ObjectId),
                                message.kind == "create_object"))
                        {
                            return false;
                        }
                        LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                    }
                    if (!KeepsPrefabOrder(changed, out error)) return false;
                }
            }
            finally
            {
                _suppressLocalChanges = false;
            }
            TeamForgeHierarchyIdentityRegistry.RefreshAndPersist(afterEdit: true);
            error = string.Empty;
            return true;
        }

        // A teammate's edit carries whole rows, also of the siblings it only
        // shifts. What was changed here since, and is still to be sent, is not
        // what the teammate changed, so it stays for the next scan (#1143).
        private static bool KeepsUnsentEdits(HierarchyAppliedMessage message) =>
            !message.replayed && message.serverRevision > _appliedHierarchyRevision && SnapshotReady && _wasConnected &&
            !EditorApplication.isPlayingOrWillChangePlaymode && AuthoritativeSceneIds.Contains(message.sceneId) &&
            !ReopenedSceneIds.Contains(message.sceneId) && TeamForgeColliderSyncService.IsSceneEditReady(message.sceneId);

        // Reopen preflight is limited to a single saved leaf.
        private static bool IsLiveLeafRemoval(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.componentTopologyChanged || message.deletedObjectIds.Length != 1 || message.deletedObjectIds[0] != message.objectId) return false;
            var key = Key(message.sceneId, message.objectId);
            if (!Authoritative.TryPeekByKey(key, out var removed) || !string.IsNullOrEmpty(removed.PrimitiveTemplate) ||
                !TryRenameTarget(removed, out var target) || !LocalObjectByKey.TryGetValue(key, out var known) ||
                known != target || ChildCountOf(target.transform) != 0 ||
                ParentLockedByOther(message.sceneId, removed.ParentObjectId) ||
                !TryFindPlacementParent(message.sceneId, removed.ParentObjectId, out _, out var parent) ||
                target.transform.parent != parent || SiblingIndexOf(target.transform) != removed.SiblingIndex) return false;
            var count = ChildCountOf(parent, target.scene);
            if (count - removed.SiblingIndex - 1 != changed.Count) return false;
            for (var i = 0; i < changed.Count; i++)
            {
                var row = changed[i];
                var priorIndex = removed.SiblingIndex + i + 1;
                var rowKey = Key(row.SceneId, row.ObjectId);
                if (row.SceneId != message.sceneId || row.ParentObjectId != removed.ParentObjectId ||
                    row.SiblingIndex != priorIndex - 1 || row.HierarchyRevision != message.serverRevision ||
                    !Authoritative.TryPeekByKey(rowKey, out var prior) || prior.ParentObjectId != row.ParentObjectId ||
                    prior.SiblingIndex != priorIndex || prior.CreatedRevision != row.CreatedRevision ||
                    !LocalObjectByKey.TryGetValue(rowKey, out var current) || current == null || current.scene != target.scene ||
                    current.transform.parent != parent || SiblingIndexOf(current.transform) != priorIndex) return false;
            }
            return true;
        }

        private static bool OnlyShiftedSibling(TeamForgeHierarchyState row, GameObject target, int siblingShift)
        {
            if (ParentLockedByOther(row.SceneId, row.ObjectId) || IsUnsafePrefabContext(target)) return false;
            var key = Key(row.SceneId, row.ObjectId);
            return LocalObjectByKey.TryGetValue(key, out var known) && known == target &&
                Authoritative.TryPeekByKey(key, out var prior) && prior.CreatedRevision == row.CreatedRevision &&
                prior.HierarchyRevision < row.HierarchyRevision && prior.SiblingIndex == row.SiblingIndex - siblingShift &&
                prior.ParentObjectId == row.ParentObjectId && prior.PrimitiveTemplate == row.PrimitiveTemplate &&
                prior.Transform != null && prior.Transform.ApproximatelyEquals(row.Transform) &&
                prior.Name == row.Name && !string.IsNullOrEmpty(row.ActiveState) && prior.ActiveState == row.ActiveState &&
                row.TracksObjectSettings && prior.Tag == row.Tag && prior.Layer == row.Layer && prior.StaticFlags == row.StaticFlags;
        }

        // An Inspector request changes only its target. While its reply is in flight,
        // a teammate can win the revision on another object. Do not let the unchanged
        // fields in that receipt erase independent native edits before the next scan.
        private static bool IndependentPendingObjectEdit(TeamForgePendingHierarchyOperation pending, HierarchyAppliedMessage message)
        {
            // A normal rename also changes only its own target. Keep reviewed
            // recovery submissions on the original path.
            // What is new here concerns no other object, unless one is moved.
            var ordinaryRename = pending.Kind == "rename_object" && _renamePending == null;
            var ordinaryCreation = pending.Kind == "create_object" && message.kind != "reparent_object";
            // The same object can get a name from one and a Tag from the other.
            return (pending.Kind == "set_active_state" || pending.Kind == "set_object_settings" || ordinaryRename || ordinaryCreation) &&
                !pending.AuthorityBeforeLocalMutation && pending.OperationId != message.operationId &&
                (pending.ObjectId != message.objectId || (pending.Kind != message.kind && message.kind != "reparent_object"));
        }

        // Revisions are session-wide. The pending Inspector edit can be in a
        // different loaded Scene, not the placement itself.
        private static bool CanIsolatePendingScene(TeamForgePendingHierarchyOperation pending, HierarchyAppliedMessage message)
        {
            if (pending.SceneId == message.sceneId) return true;
            return AuthoritativeSceneIds.Contains(pending.SceneId) &&
                !ReopenedSceneIds.Contains(pending.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId) &&
                LocalObjectByKey.TryGetValue(Key(pending.SceneId, pending.ObjectId), out var prior) && prior != null &&
                TryGetSceneId(prior.scene, out var sceneId) && sceneId == pending.SceneId;
        }

        private static bool CanIsolateLiveEdit(HierarchyAppliedMessage message)
        {
            if (_pendingOperation == null) return true;
            foreach (var pending in AllPending())
                if (!CanIsolatePendingScene(pending, message) || !IndependentPendingObjectEdit(pending, message)) return false;
            return (message.kind == "set_active_state" || message.kind == "set_object_settings" ||
                    message.kind == "rename_object" || message.kind == "reparent_object") &&
                _wasConnected && SnapshotReady && !EditorApplication.isPlayingOrWillChangePlaymode &&
                AuthoritativeSceneIds.Contains(message.sceneId) && !ReopenedSceneIds.Contains(message.sceneId) &&
                TeamForgeColliderSyncService.IsSceneEditReady(message.sceneId) &&
                message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision == message.baseRevision;
        }

        // A live name, Inspector or placement edit carries a full row. Only
        // an exact single-group change may leave unrelated fields for the next scan.
        private static TeamForgeHierarchyState IsolatedObjectEditBaseline(HierarchyAppliedMessage message, TeamForgeHierarchyState state)
        {
            if (message.replayed || message.componentTopologyChanged || message.deletedObjectIds.Length != 0 ||
                message.sceneId != state.SceneId || message.serverRevision <= _appliedHierarchyRevision ||
                state.HierarchyRevision != message.serverRevision || !CanIsolateLiveEdit(message) ||
                !TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                !TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                !Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var prior) ||
                prior.CreatedRevision != state.CreatedRevision || prior.HierarchyRevision >= state.HierarchyRevision ||
                prior.Transform == null || state.Transform == null ||
                !prior.TracksObjectSettings || !state.TracksObjectSettings ||
                string.IsNullOrEmpty(prior.ActiveState) || string.IsNullOrEmpty(state.ActiveState)) return null;

            var sameSettings = prior.Tag == state.Tag && prior.Layer == state.Layer && prior.StaticFlags == state.StaticFlags;
            var sameActive = prior.ActiveState == state.ActiveState;
            if (message.kind == "reparent_object")
                return sameActive && sameSettings && prior.Name == state.Name && prior.PrimitiveTemplate == state.PrimitiveTemplate &&
                    prior.ParentObjectId != state.ParentObjectId && message.baseRevision == message.serverRevision - 1 &&
                    Authority.SessionRevision == message.baseRevision && _wasConnected && SnapshotReady &&
                    !EditorApplication.isPlayingOrWillChangePlaymode && AuthoritativeSceneIds.Contains(state.SceneId) &&
                    !ReopenedSceneIds.Contains(state.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId)
                    ? prior : null;
            if (!prior.Transform.ApproximatelyEquals(state.Transform)) return null;
            if (message.kind == "rename_object")
                return message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision <= message.serverRevision &&
                    prior.Name != state.Name && prior.ParentObjectId == state.ParentObjectId &&
                    prior.SiblingIndex == state.SiblingIndex && prior.PrimitiveTemplate == state.PrimitiveTemplate &&
                    sameActive && sameSettings ? prior : null;
            if (!prior.StructuralEquals(state)) return null;
            if (message.kind == "set_active_state" && !sameActive && sameSettings) return prior;
            if (message.kind == "set_object_settings" && sameActive && !sameSettings) return prior;
            return null;
        }

        // The Coordinator sorts by parent and index. If an exact ordinary
        // source group comes first, moving the object first lets Unity perform
        // the implied sibling shifts without disposing of their local Undo.
        // Keep original order for a replay, or a Prefab or diverged affected suffix.
        private static List<TeamForgeHierarchyState> GetRemotePlacementApplyOrder(
            HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.kind == "create_object" && changed.Exists(row => row.PrefabPart)) return ParentFirst(changed);
            if (message.kind != "reparent_object" || message.componentTopologyChanged || message.replayed ||
                message.deletedObjectIds.Length != 0) return changed;

            var primary = changed.FindIndex(state => state.ObjectId == message.objectId);
            if (primary <= 0 || !Authoritative.TryGet(message.sceneId, message.objectId, out var before) ||
                !TryRenameTarget(before, out var moving)) return changed;
            var move = changed[primary];
            // An unrelated Inspector request in a second Scene cannot change
            // this placement. Require a fresh move and exact shifted rows
            // before relying on the mover to displace its siblings implicitly.
            var pending = _pendingOperation;
            if (pending != null && (pending.SceneId == message.sceneId ||
                IsolatedObjectEditBaseline(message, move) == null ||
                !LocalObjectByKey.TryGetValue(Key(move.SceneId, move.ObjectId), out var tracked) || tracked != moving ||
                TeamForgeTransformState.Capture(moving.transform)?.ApproximatelyEquals(before.Transform) != true ||
                ParentLockedByOther(move.SceneId, move.ObjectId) ||
                ParentLockedByOther(move.SceneId, before.ParentObjectId) ||
                ParentLockedByOther(move.SceneId, move.ParentObjectId) ||
                changed.Exists(row => row.ObjectId == pending.ObjectId))) return changed;
            if (move.SceneId != before.SceneId || move.CreatedRevision != before.CreatedRevision ||
                move.ParentObjectId == before.ParentObjectId ||
                !TryFindPlacementParent(before.SceneId, before.ParentObjectId, out _, out var sourceParent) ||
                !TryFindPlacementParent(before.SceneId, move.ParentObjectId, out _, out var destinationParent) ||
                sourceParent == destinationParent || moving.transform.parent != sourceParent ||
                (destinationParent != null && (destinationParent.gameObject.scene != moving.scene ||
                    destinationParent == moving.transform || destinationParent.IsChildOf(moving.transform)))) return changed;

            // Only the actual suffixes at or after the two insertion indices
            // can shift. Prove each affected native member; avoid scanning or
            // cloning a full Scene registry for a single live move.
            var sourceCount = ChildCountOf(sourceParent, moving.scene);
            var destinationCount = ChildCountOf(destinationParent, moving.scene);
            if (before.SiblingIndex < 0 || SiblingIndexOf(moving.transform) != before.SiblingIndex ||
                primary != sourceCount - before.SiblingIndex - 1 ||
                move.SiblingIndex < 0 || move.SiblingIndex > destinationCount ||
                changed.Count - primary - 1 != destinationCount - move.SiblingIndex) return changed;

            for (var i = 0; i < changed.Count; i++)
            {
                if (i == primary) continue;
                var row = changed[i];
                var fromSource = i < primary;
                var priorIndex = fromSource ? before.SiblingIndex + i + 1 : move.SiblingIndex + i - primary - 1;
                if (!Authoritative.TryPeekByKey(Key(before.SceneId, row.ObjectId), out var previous) ||
                    previous.SiblingIndex != priorIndex ||
                    previous.ParentObjectId != (fromSource ? before.ParentObjectId : move.ParentObjectId)) return changed;
                if (row.SceneId != previous.SceneId || row.ObjectId != previous.ObjectId ||
                    row.CreatedRevision != previous.CreatedRevision || row.ParentObjectId != previous.ParentObjectId ||
                    row.SiblingIndex != priorIndex + (fromSource ? -1 : 1) ||
                    !TryRenameTarget(previous, out var target) || HasPrefabDefinedPlacement(target) ||
                    (pending != null && (row.HierarchyRevision != message.serverRevision ||
                        !OnlyShiftedSibling(row, target, fromSource ? -1 : 1))) ||
                    target.transform.parent != (fromSource ? sourceParent : destinationParent) ||
                    SiblingIndexOf(target.transform) != priorIndex ||
                    NameOf(target) != row.Name ||
                    (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                        TeamForgeHierarchyState.TryGetActiveSelf(row.ActiveState, out var active) && target.activeSelf != active) ||
                    (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && row.ObjectSettingsDiffer(target)))
                    return changed;
            }

            var ordered = new List<TeamForgeHierarchyState>(changed.Count) { move };
            for (var i = 0; i < changed.Count; i++)
                if (i != primary) ordered.Add(changed[i]);
            return ordered;
        }

        // A settings receipt always carries Tag, Layer and Static together.
        // Equal choices agree; any divergent choice keeps the full peer tuple.
        // Project only independent edits onto the native object. Never change the
        // shared row; the next normal scan must submit the combined settings.
        private static TeamForgeHierarchyState ProjectIndependentInspectorEdits(
            TeamForgeHierarchyState before, TeamForgeHierarchyState shared, GameObject target)
        {
            var local = (Tag: target.tag, Layer: target.layer, StaticFlags: TeamForgeHierarchyState.StaticFlagsOf(target));
            if (!TeamForgeInspectorProjection.TryProject(
                    (before.Tag, before.Layer, before.StaticFlags), local,
                    (shared.Tag, shared.Layer, shared.StaticFlags), out var settings) ||
                !TeamForgeHierarchyState.IsObjectSettings(local.Tag, local.Layer, local.StaticFlags)) return shared;

            var projected = shared.Clone();
            projected.Tag = settings.Tag;
            projected.Layer = settings.Layer;
            projected.StaticFlags = settings.StaticFlags;
            return projected.CanApplyObjectSettings(out _) ? projected : shared;
        }

        private static bool EnsureAndApplyObject(
            TeamForgeHierarchyState state,
            out GameObject target,
            out string error,
            bool applyTransform) =>
            EnsureAndApplyObjectCore(state, out target, out error, applyTransform, false);

        // A teammate may rename or change flags between a native move
        // and our first lock. Keep that exact saved object's personal edit
        // separate; do not accept or send its pose through Hierarchy.
        // The same isolation applies to negotiated UI layout edits. The
        // Hierarchy row carries localPosition, not the authored UI layout.
        private static bool CanIsolatePersonalMove(TeamForgeHierarchyState before,
            TeamForgeHierarchyState shared, GameObject target, TeamForgeTransformState local) =>
            before != null && _wasConnected && SnapshotReady && !EditorApplication.isPlayingOrWillChangePlaymode &&
            Authority.SessionRevision == shared.HierarchyRevision - 1 && AuthoritativeSceneIds.Contains(shared.SceneId) &&
            !ReopenedSceneIds.Contains(shared.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(shared.SceneId) &&
            !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(shared.SceneId, shared.ObjectId) &&
            !ParentLockedByOther(shared.SceneId, shared.ParentObjectId) && !IsUnsafePrefabContext(target) &&
            LocalObjectByKey.TryGetValue(Key(shared.SceneId, shared.ObjectId), out var known) && known == target &&
            TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) && savedId == shared.ObjectId &&
            (!local.HasRectLayout || TeamForgeConnectionService.RectTransformLayoutAvailable) && local.IsValidPose() &&
            before.Transform.LocalPosition.Equals(shared.Transform.LocalPosition) &&
            before.Transform.LocalRotation.Equals(shared.Transform.LocalRotation) &&
            before.Transform.LocalScale.Equals(shared.Transform.LocalScale);

        // The object of a row, here already or made for it, and where it belongs. What is
        // made has the values it was created with; its pose and flags are the caller's.
        private static bool TryFindOrMakeObject(TeamForgeHierarchyState state, out GameObject target, out Scene scene,
            out Transform parentTransform, out bool exists, out string error)
        {
            (target, parentTransform, exists, error) = (null, null, false, string.Empty);
            if (!TryFindLoadedScene(state.SceneId, out scene))
            {
                error = $"Authoritative Scene {ShortId(state.SceneId)} is not loaded.";
                return false;
            }

            exists = TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out target);
            if (exists && (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != state.SceneId))
            {
                error = "Authoritative object is loaded in a different Scene; cross-Scene movement is unavailable.";
                return false;
            }

            if (!string.IsNullOrEmpty(state.ParentObjectId))
            {
                if (!TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out var parent) || parent == null)
                {
                    error = $"Authoritative parent {ShortId(state.ParentObjectId)} is not loaded.";
                    return false;
                }
                if (exists && (parent == target || parent.transform.IsChildOf(target.transform)))
                {
                    error = "Authoritative parent would create a local Hierarchy cycle.";
                    return false;
                }
                parentTransform = parent.transform;
            }
            if (exists && target.transform.parent != parentTransform) target = TakenOutOfPrefab(state, target);

            if (!exists)
            {
                if (!TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                {
                    var diagKey = Key(state.SceneId, state.ObjectId);
                    UnityEngine.Debug.Log("[TeamForge] DIAG missing '" + state.Name + "' " + state.ObjectId + " created " + state.CreatedRevision + " rejoins " + RejoinsScene(state.SceneId) + " before " + (LastShared.Rows.TryGetValue(diagKey, out var diagRow) ? diagRow.Name + " " + diagRow.HierarchyRevision : "none") + " missed " + (Held.Missed.TryGetValue(diagKey, out var diagNever) ? diagNever.ToString() : "no") + " elsewhere " + (Held.InOtherScene.TryGetValue(diagKey, out var diagThere) ? diagThere?.name + " in " + diagThere?.scene.name : "no") + " deleted " + (LastShared.Plan?.DeletedKeys.Contains(diagKey)) + " planned " + (LastShared.Plan?.Rows.Exists(row => row.ObjectId == state.ObjectId)) + " reused " + TeamForgeSavedIdentityOwners.IsReused(state.ObjectId) + " file " + LastShared.FromFile.Contains(state.SceneId) + " snapshot " + _receivedSnapshot + "\n" + TeamForgeSavedIdentityOwners.Diag(state.ObjectId, state.Name));
                    error = $"Saved baseline object {ShortId(state.ObjectId)} is missing locally ('{state.Name}'); refusing to fabricate a GlobalObjectId.";
                    return false;
                }
                if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && !state.CanApplyObjectSettings(out error))
                    return false;
                // A placed Prefab is built from the asset and binds its own identities.
                var prefabRow = !string.IsNullOrEmpty(state.PrefabAssetGuid) || state.PrefabPart;
                if (prefabRow)
                {
                    if (!TryMaterializePrefabRow(state, scene, parentTransform, out target, out error)) return false;
                }
                else if (string.IsNullOrEmpty(state.PrimitiveTemplate))
                {
                    // A UI container a teammate created carries its layout,
                    // and a Light or Camera its Inspector values.
                    target = state.Transform?.HasRectLayout == true
                        ? new GameObject(state.Name, typeof(RectTransform))
                        : new GameObject(state.Name);
                    if (!BuildComponentValues(state, target) && _wasConnected && !_hierarchyOnlyCreationNoticeIssued &&
                        !TeamForgeConnectionService.ComponentEditsAvailable)
                    {
                        _hierarchyOnlyCreationNoticeIssued = true;
                        TeamForgeDiagnostics.Warning(HierarchyOnlyCreationNotice);
                    }
                }
                else if (!TeamForgePrimitiveTemplateRuntime.TryCreate(state.PrimitiveTemplate, out target, out error))
                {
                    return false;
                }
                else target.layer = TeamForgePrimitiveTemplateRuntime.CreationLayer(parentTransform);
                if (!prefabRow)
                {
                    SceneManager.MoveGameObjectToScene(target, scene);
                    TeamForgeHierarchyIdentityRegistry.BindNew(state.ObjectId, target);
                    EditorSceneManager.MarkSceneDirty(scene);
                }
            }
            return true;
        }

        private static bool EnsureAndApplyObjectCore(
            TeamForgeHierarchyState state,
            out GameObject target,
            out string error,
            bool applyTransform,
            bool reopenedScene,
            string liveObjectEdit = null,
            TeamForgeHierarchyState isolatedBefore = null,
            bool freshInspectorEdit = false,
            bool keepsUnsent = false,
            bool primePrefabChildScale = false)
        {
            target = null;
            error = string.Empty;
            if (!TryFindOrMakeObject(state, out target, out var scene, out var parentTransform, out var exists, out error)) return false;
            if (parentTransform != null && (!exists || target.transform.parent != parentTransform)) KeepFromUndo(parentTransform);

            // The scene-open Transform callback already held this local pose
            // for an explicit choice. A later Hierarchy replay must not bypass it.
            var keepLocalPose = reopenedScene && exists &&
                TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(state.SceneId, state.ObjectId);
            if (keepLocalPose && target.transform.parent != parentTransform)
            {
                error = "The reopened object has an unsaved Transform under a different parent.";
                return false;
            }
            if (keepLocalPose) applyTransform = false;

            Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var sharedBefore);
            // A preview is put back when it ends, and this change with it.
            if (exists && TeamForgeAnimationPreview.IsOn) HoldForPreview(Key(state.SceneId, state.ObjectId));

            var transformState = state.Transform ?? new TeamForgeTransformState();
            var capturedTransform = OwnPose(target, sharedBefore);
            // The create record traditionally applies pose only to the root.
            // A witnessed child has an independently authorized scale only on
            // first materialization; do not overwrite other native axes.
            var initialChildScale = primePrefabChildScale && !exists && state.PrefabChildScale && !applyTransform;
            var transformChanged =
                (applyTransform && capturedTransform != null && !capturedTransform.ApproximatelyEquals(transformState)) ||
                (initialChildScale && !target.transform.localScale.Equals(transformState.LocalScale));
            var changes = new ObjectChanges
            {
                Name = NameOf(target) != state.Name && target.name != state.Name,
                Parent = target.transform.parent != parentTransform,
                Pose = transformChanged,
                IsActive = target.activeSelf,
                Settings = TeamForgeConnectionService.HierarchyObjectSettingsAvailable && state.ObjectSettingsDiffer(target),
                SettingsToApply = state,
            };
            // An object the Prefab defines moves only as others come and go
            // beside it. Its place is checked once they all have.
            changes.Sibling = SiblingIndexOf(target.transform) != state.SiblingIndex && (changes.Parent || !HasPrefabDefinedPlacement(target));
            if (TeamForgeConnectionService.HierarchyActiveStateAvailable && TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var isActive))
            {
                changes.IsActive = isActive;
                changes.Active = target.activeSelf != isActive && !(exists && TeamForgeAnimationPreview.DrivesActive(target));
            }
            // Refuse before changing anything else, so no partial object is left.
            if (changes.Settings && !state.CanApplyObjectSettings(out error)) return false;
            if (exists && keepsUnsent) KeepUnsentEdits(state, target, sharedBefore, ref changes);
            if (isolatedBefore != null && exists)
                KeepIndependentEdits(state, target, isolatedBefore, capturedTransform, liveObjectEdit, freshInspectorEdit, ref changes);
            ApplySharedComponentValues(state, target, exists);
            if (exists) FindUnsentComponents(state, target);
            ReadSharedComponentEdits(state);
            if (exists && (changes.Parent || changes.Sibling) && HasPrefabDefinedPlacement(target))
            {
                error = $"Authoritative placement of {ShortId(state.ObjectId)} would restructure a Prefab instance or Prefab Mode object.";
                return false;
            }
            if (changes.IsAny)
            {
                if (exists && changes.Name && !_receivedSnapshot) KeepNewerDraftName(state, target);
                if (keepLocalPose || (exists && !applyTransform && IsObjectEditOnly(state, target, isolatedBefore, capturedTransform, liveObjectEdit, changes)))
                    Undo.ClearUndo(target);
                else ClearLocalUndo(target);
                WriteObject(state, target, parentTransform, changes, applyTransform, initialChildScale, exists);
                EditorSceneManager.MarkSceneDirty(scene);
            }
            if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
            return true;
        }

        // What of a shared row is not so in the Scene yet.
        private struct ObjectChanges
        {
            internal bool Name, Parent, Sibling, Pose, Active, Settings;
            internal bool IsActive;
            internal TeamForgeHierarchyState SettingsToApply;

            internal bool IsAny => Name || Parent || Sibling || Pose || Active || Settings;
        }

        // What the row did not change stays as the user has it here, and is shared after this.
        private static void KeepUnsentEdits(TeamForgeHierarchyState state, GameObject target, TeamForgeHierarchyState sharedBefore, ref ObjectChanges changes)
        {
            if ((!changes.Name && !changes.Active && !changes.Settings) || sharedBefore == null ||
                sharedBefore.CreatedRevision != state.CreatedRevision ||
                !LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var mine) || mine != target) return;
            if (sharedBefore.Name == state.Name && TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(target))) changes.Name = false;
            if (sharedBefore.ActiveState == state.ActiveState) changes.Active = false;
            if (!changes.Settings || !sharedBefore.TracksObjectSettings) return;
            changes.SettingsToApply = ProjectIndependentInspectorEdits(sharedBefore, state, target);
            changes.Settings = changes.SettingsToApply.ObjectSettingsDiffer(target);
        }

        // The same for one live edit of a single object.
        private static void KeepIndependentEdits(
            TeamForgeHierarchyState state,
            GameObject target,
            TeamForgeHierarchyState isolatedBefore,
            TeamForgeTransformState capturedTransform,
            string liveObjectEdit,
            bool freshInspectorEdit,
            ref ObjectChanges changes)
        {
            var sameInspectorPose = freshInspectorEdit && capturedTransform != null &&
                capturedTransform.ApproximatelyEquals(state.Transform ?? new TeamForgeTransformState());
            var canProjectSettings = freshInspectorEdit && _wasConnected && SnapshotReady &&
                AuthoritativeSceneIds.Contains(state.SceneId) && !ReopenedSceneIds.Contains(state.SceneId) &&
                TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId);
            // For an Inspector receipt, IsolatedObjectEditBaseline already proved
            // that any pending request edits another object, or something else of this one. Leave its send slot alone.
            // Hierarchy rows carry localPosition but not the authored UI layout.
            // A different Game view or a local Rect edit must not erase a separate
            // Inspector choice. This receipt applies neither a pose nor a rename.
            var uiSettings = !changes.Name && liveObjectEdit == "set_object_settings" &&
                capturedTransform?.HasRectLayout == true && TeamForgeConnectionService.RectTransformLayoutAvailable;
            var independentMove = canProjectSettings && !sameInspectorPose && (changes.Name || _pendingOperation != null || uiSettings) &&
                capturedTransform != null && CanIsolatePersonalMove(isolatedBefore, state, target, capturedTransform);
            if (!changes.Parent && !changes.Sibling &&
                (!changes.Name || NameOf(target) == isolatedBefore.Name ||
                 ((sameInspectorPose || independentMove) && TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(target)) &&
                  (freshInspectorEdit || (canProjectSettings && TryRenameTarget(isolatedBefore, out var exact) && exact == target)))) &&
                !IsUnsafePrefabContext(target) && LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var known) &&
                known == target)
            {
                // A simultaneous local rename must not discard disjoint flags.
                // A saved object can also have a local move awaiting its own
                // Transform path. A settings-only receipt neither approves nor
                // publishes that pose. A rename still requires the stricter guard above.
                if (canProjectSettings && liveObjectEdit == "set_object_settings" && changes.Settings &&
                    (sameInspectorPose || independentMove || (!changes.Name && _pendingOperation == null &&
                     capturedTransform != null && !capturedTransform.HasRectLayout && capturedTransform.IsValidPose() &&
                     !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(state.SceneId, state.ObjectId) &&
                     TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) && savedId == state.ObjectId)))
                    changes.SettingsToApply = ProjectIndependentInspectorEdits(isolatedBefore, state, target);
                if (freshInspectorEdit) changes.Name = false;
                if (liveObjectEdit == "set_active_state" || liveObjectEdit == "rename_object") changes.Settings = false;
                if (liveObjectEdit == "set_object_settings" || liveObjectEdit == "rename_object") changes.Active = false;
            }
        }

        // A live name or flag edit replaces GameObject history, not the
        // user's own Transform move. A rename must be a single live edit with
        // unchanged placement and shared pose.
        // Its isolated baseline already excludes competing pending requests;
        // waiting on a different object's edit does not invalidate a local move.
        private static bool IsObjectEditOnly(TeamForgeHierarchyState state, GameObject target, TeamForgeHierarchyState isolatedBefore,
            TeamForgeTransformState capturedTransform, string liveObjectEdit, in ObjectChanges changes)
        {
            if (liveObjectEdit == null || changes.Parent || changes.Sibling) return false;
            if (liveObjectEdit != "rename_object") return !changes.Name && (changes.Active || changes.Settings);
            return changes.Name && !changes.Active && !changes.Settings && capturedTransform != null &&
                (capturedTransform.ApproximatelyEquals(state.Transform ?? new TeamForgeTransformState()) ||
                 (CanIsolatePersonalMove(isolatedBefore, state, target, capturedTransform) && NameOf(target) == isolatedBefore.Name));
        }

        private static void WriteObject(TeamForgeHierarchyState state, GameObject target, Transform parentTransform, in ObjectChanges changes,
            bool applyTransform, bool initialChildScale, bool exists)
        {
            if (changes.Name)
            {
                target.name = state.Name;
                RecordPrefabOverride(target, target);
            }
            if (changes.Parent)
            {
                target.transform.SetParent(parentTransform, false);
            }
            var pose = state.Transform ?? new TeamForgeTransformState();
            if (applyTransform)
            {
                pose.WritePose(target.transform);
            }
            else if (initialChildScale)
            {
                target.transform.localScale = pose.LocalScale;
            }
            // SetParent can change the index even when the old index matched.
            if (changes.Parent ? SiblingIndexOf(target.transform) != state.SiblingIndex : changes.Sibling)
            {
                SetSiblingIndexOf(target.transform, Mathf.Max(0, state.SiblingIndex));
            }
            var reopening = exists && (changes.Active || changes.Settings) && ReopenedSceneIds.Contains(state.SceneId) &&
                ClosedInspectorFlags.TryGetValue(state.SceneId, out var saved) && saved.Rows.ContainsKey(state.ObjectId) ? saved : null;
            if (changes.Active)
            {
                var applying = reopening != null && target.activeSelf != changes.IsActive;
                target.SetActive(changes.IsActive);
                if (applying) reopening.Applied(state.ObjectId, nameof(state.ActiveState));
            }
            if (PrefabUtility.IsPartOfPrefabInstance(target) &&
                (changes.Parent || changes.Sibling || changes.Pose))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
            }
            if (changes.Settings)
            {
                if (reopening != null) reopening.ApplySettings(state, target);
                else changes.SettingsToApply.ApplyObjectSettings(target);
            }
            if ((changes.Active || changes.Settings) && PrefabUtility.IsPartOfPrefabInstance(target))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
            }
        }
    }
}
