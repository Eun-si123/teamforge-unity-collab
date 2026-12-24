using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        // With domain reload off, the same socket can outlive the Play Scene.
        // Retain confirmed Inspector groups and names per saved
        // target, never runtime values, native references or local commands.
        [Flags]
        private enum PlayFields { None = 0, Name = 1, Active = 2, Settings = 4 }

        private sealed class PlayEdit
        {
            internal PlayFields Fields;
            internal string Path, SavedId, Connection, Epoch;
            internal TeamForgeHierarchyState Before, Latest;
            internal TeamForgeTransformRecoveryScope Scope;

            internal bool MatchesTarget(TeamForgeHierarchyState row, GameObject target) =>
                !TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) ||
                (SavedId == SavedPlayObjectId(row.ObjectId) &&
                 TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(row.ObjectId, target));

            internal bool Matches(TeamForgeHierarchyState row) =>
                SavedId == SavedPlayObjectId(row.ObjectId) &&
                Latest.HierarchyRevision == row.HierarchyRevision && Latest.CreatedRevision == row.CreatedRevision &&
                Latest.StructuralEquals(row) && Latest.ActiveState == row.ActiveState && SameSettings(Latest, row);
        }

        private static readonly Dictionary<string, PlayEdit> PlayEdits =
            new Dictionary<string, PlayEdit>(StringComparer.Ordinal);

        private static bool SameSettings(TeamForgeHierarchyState a, TeamForgeHierarchyState b) =>
            a.Tag == b.Tag && a.Layer == b.Layer && a.StaticFlags == b.StaticFlags;

        // Validate the exact delta for every receipt, not the union of
        // earlier receipts. Only the final before/latest check uses their union.
        private static bool IsPlayEditGroup(PlayFields fields, TeamForgeHierarchyState prior, TeamForgeHierarchyState row)
        {
            if (fields == PlayFields.None || ((fields & PlayFields.Name) == 0 && prior.Name != row.Name)) return false;
            var activeOk = (fields & PlayFields.Active) != 0
                ? TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                    !string.IsNullOrEmpty(prior.ActiveState) && !string.IsNullOrEmpty(row.ActiveState)
                : prior.ActiveState == row.ActiveState;
            var settingsOk = (fields & PlayFields.Settings) != 0
                ? TeamForgeConnectionService.HierarchyObjectSettingsAvailable &&
                    prior.TracksObjectSettings && row.TracksObjectSettings
                : SameSettings(prior, row);
            return activeOk && settingsOk;
        }

        // Objects created after joining keep their logical authority key after
        // Save. Read only the existing alias here, never bind a runtime object.
        private static string SavedPlayObjectId(string objectId)
        {
            if (!TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId)) return objectId;
            return TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(objectId)
                ? TeamForgeHierarchyIdentityRegistry.SavedAliasFor(objectId) : string.Empty;
        }

        private static bool DeferPlayEdit(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (!EditorApplication.isPlaying || changed.Count != 1 ||
                !_wasConnected || !SnapshotReady || string.IsNullOrEmpty(Authority.ConnectionId) ||
                message.objectId != changed[0].ObjectId || message.sceneId != changed[0].SceneId ||
                !AuthoritativeSceneIds.Contains(message.sceneId) || ReopenedSceneIds.Contains(message.sceneId) ||
                !TryFindLoadedScene(message.sceneId, out var scene)) return false;

            var savedId = SavedPlayObjectId(message.objectId);
            if (string.IsNullOrEmpty(savedId) || !GlobalObjectId.TryParse(savedId, out var id) || id.identifierType != 2 ||
                id.targetObjectId == 0 || id.targetPrefabId != 0 || id.assetGUID.ToString() != message.sceneId) return false;

            // This is a received commit, not permission to send. The teammate
            // who edited their selected object may still have the lock.
            var fields = message.kind switch
            {
                "rename_object" => PlayFields.Name,
                "set_active_state" => PlayFields.Active,
                "set_object_settings" => PlayFields.Settings,
                _ => PlayFields.None,
            };
            var row = changed[0];
            var key = Key(row.SceneId, row.ObjectId);
            // A submitted ordinary name on another object can still be
            // travelling to the Coordinator when this commit reaches us.
            var independent = _pendingOperation != null && _pendingOperation.Kind == "rename_object" &&
                _pendingOperation.SceneId == row.SceneId && _pendingOperation.ObjectId != row.ObjectId &&
                _renamePending != null && !_renamePending.Reviewed &&
                _renamePending.OperationId == _pendingOperation.OperationId;
            if (message.replayed || message.componentTopologyChanged || message.deletedObjectIds.Length != 0 ||
                (_pendingOperation != null && !independent) || message.serverRevision <= _appliedHierarchyRevision ||
                message.baseRevision != message.serverRevision - 1 || Authority.SessionRevision > message.serverRevision ||
                row.HierarchyRevision != message.serverRevision || !Authoritative.TryPeekByKey(key, out var prior) ||
                prior.CreatedRevision != row.CreatedRevision || prior.HierarchyRevision >= row.HierarchyRevision ||
                prior.ParentObjectId != row.ParentObjectId || prior.SiblingIndex != row.SiblingIndex ||
                prior.PrimitiveTemplate != row.PrimitiveTemplate || !IsPlayEditGroup(fields, prior, row) ||
                prior.Transform == null || !prior.Transform.ApproximatelyEquals(row.Transform)) return false;

            if (!PlayEdits.TryGetValue(key, out var held))
            {
                TeamForgeTransformRecoveryScope scope = null;
                if (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && !TryRenameScope(out scope)) return false;
                held = new PlayEdit {
                    Before = prior, Path = scene.path, SavedId = savedId,
                    Connection = Authority.ConnectionId, Epoch = TeamForgeConnectionService.AuthorityEpoch, Scope = scope,
                };
                PlayEdits.Add(key, held);
            }
            else if (!held.Matches(prior)) return false;

            held.Fields |= fields;
            held.Latest = row;
            return true;
        }

        // A reconnect can capture offline edits before it receives a new
        // snapshot. The restored before-image isn't a new personal draft.
        private static bool IsPlayRenameBaseline(TeamForgeTransformRecoveryScope scope,
            TeamForgeHierarchyState shared, GameObject target) =>
            PlayEdits.TryGetValue(Key(shared.SceneId, shared.ObjectId), out var held) &&
            (held.Fields & PlayFields.Name) != 0 && ReferenceEquals(held.Scope, scope) && held.Matches(shared) &&
            held.Path == target.scene.path && held.Before.Name == target.name && held.MatchesTarget(shared, target);

        private static bool CanRestorePlayEdit(string key, PlayEdit held, out GameObject target,
            PlayFields requireLatest = PlayFields.None)
        {
            target = null;
            if (!_wasConnected || !SnapshotReady || EditorApplication.isPlaying ||
                !PlayEdits.TryGetValue(key, out var current) || current != held ||
                !Authoritative.TryPeekByKey(key, out var row) || !held.Matches(row) ||
                held.Connection != Authority.ConnectionId || held.Epoch != TeamForgeConnectionService.AuthorityEpoch ||
                (held.Scope != null && (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable ||
                    !TryRenameScope(out var scope) || !ReferenceEquals(held.Scope, scope))) ||
                ReopenedSceneIds.Contains(row.SceneId) ||
                !TryRenameTarget(row, out target) || target.scene.path != held.Path || !held.MatchesTarget(row, target) ||
                !TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var id) || id != row.ObjectId ||
                !IsPlayEditGroup(held.Fields, held.Before, row)) return false;
            // A pre-Play change outside the accepted group remains local.
            if ((held.Fields & PlayFields.Name) != 0 && target.name != row.Name &&
                ((requireLatest & PlayFields.Name) != 0 || target.name != held.Before.Name)) return false;
            if ((held.Fields & PlayFields.Active) != 0)
            {
                var active = TeamForgeHierarchyState.ActiveStateOf(target);
                if (active != row.ActiveState && ((requireLatest & PlayFields.Active) != 0 || active != held.Before.ActiveState)) return false;
            }
            return (held.Fields & PlayFields.Settings) == 0 ||
                (row.CanApplyObjectSettings(out _) &&
                 (!row.ObjectSettingsDiffer(target) || ((requireLatest & PlayFields.Settings) == 0 && !held.Before.ObjectSettingsDiffer(target))));
        }

        private static void RestorePlayEdits()
        {
            if (PlayEdits.Count == 0 || !_wasConnected || !SnapshotReady || EditorApplication.isPlaying) return;
            const string problem = "A saved object changed while playing. Keep the local Scene and review the shared change.";
            var ready = new List<(string Key, GameObject Target, PlayEdit Edit)>();
            foreach (var pair in PlayEdits)
            {
                if (!CanRestorePlayEdit(pair.Key, pair.Value, out var target))
                {
                    PauseHierarchyRecovery(problem);
                    return;
                }
                ready.Add((pair.Key, target, pair.Value));
            }
            // SetActive can run Editor callbacks. Recheck each remaining
            // target before replacing a value and all accepted fields before
            // rearming the scan, including targets changed by later callbacks.
            var wrote = false;
            foreach (var item in ready)
            {
                if (wrote && (!CanRestorePlayEdit(item.Key, item.Edit, out var live) || live != item.Target))
                {
                    PauseHierarchyRecovery(problem);
                    return;
                }
                var target = item.Target;
                LocalObjectByKey[item.Key] = target;
                var row = item.Edit.Latest;
                var rename = (item.Edit.Fields & PlayFields.Name) != 0 && target.name != row.Name;
                var activation = (item.Edit.Fields & PlayFields.Active) != 0 &&
                    TeamForgeHierarchyState.ActiveStateOf(target) != row.ActiveState;
                var settings = (item.Edit.Fields & PlayFields.Settings) != 0 && row.ObjectSettingsDiffer(target);
                if (!rename && !activation && !settings) continue;
                wrote = true;
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    var editedScene = target.scene;
                    Undo.ClearUndo(target);
                    // Finish the name and settings before SetActive can run scripts.
                    // Between writes, already-applied groups must still match exactly.
                    bool StillReady(PlayFields applied) =>
                        CanRestorePlayEdit(item.Key, item.Edit, out var same, applied) && same == target;
                    try
                    {
                        if (rename) target.name = row.Name;
                        if (settings)
                        {
                            if (rename && !StillReady(PlayFields.Name))
                            {
                                PauseHierarchyRecovery(problem);
                                return;
                            }
                            if (row.ObjectSettingsDiffer(target)) row.ApplyObjectSettings(target);
                        }
                        if (activation)
                        {
                            if ((rename || settings) && !StillReady(PlayFields.Name | PlayFields.Settings))
                            {
                                PauseHierarchyRecovery(problem);
                                return;
                            }
                            if (TeamForgeHierarchyState.ActiveStateOf(target) != row.ActiveState)
                                target.SetActive(row.ActiveState == TeamForgeHierarchyState.Active);
                        }
                    }
                    finally
                    {
                        // A callback may interrupt us after a write or even move the target.
                        if (editedScene.IsValid() && editedScene.isLoaded) EditorSceneManager.MarkSceneDirty(editedScene);
                    }
                }
            }
            if (wrote)
            {
                foreach (var item in ready)
                {
                    if (!CanRestorePlayEdit(item.Key, item.Edit, out var live, requireLatest: item.Edit.Fields) || live != item.Target)
                    {
                        PauseHierarchyRecovery(problem);
                        return;
                    }
                }
            }
            PlayEdits.Clear();
            _scanScheduled = true;
        }
    }
}
