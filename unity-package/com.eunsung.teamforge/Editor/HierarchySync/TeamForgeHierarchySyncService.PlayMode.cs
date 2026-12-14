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
        // Retain a single confirmed field group per saved target, never a
        // runtime value, native reference or command to submit on return.
        private sealed class PlayEdit
        {
            internal string Kind, Path, Connection, Epoch;
            internal TeamForgeHierarchyState Before, Latest;
            internal TeamForgeTransformRecoveryScope Scope;

            internal bool Matches(TeamForgeHierarchyState row) =>
                Latest.HierarchyRevision == row.HierarchyRevision && Latest.CreatedRevision == row.CreatedRevision &&
                Latest.StructuralEquals(row) && Latest.ActiveState == row.ActiveState && SameSettings(Latest, row);
        }

        private static readonly Dictionary<string, PlayEdit> PlayEdits =
            new Dictionary<string, PlayEdit>(StringComparer.Ordinal);

        private static bool SameSettings(TeamForgeHierarchyState a, TeamForgeHierarchyState b) =>
            a.Tag == b.Tag && a.Layer == b.Layer && a.StaticFlags == b.StaticFlags;

        private static bool IsPlayEditGroup(string kind, TeamForgeHierarchyState prior, TeamForgeHierarchyState row)
        {
            switch (kind)
            {
                case "rename_object":
                    return prior.ActiveState == row.ActiveState && SameSettings(prior, row);
                case "set_active_state":
                    return TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                        !string.IsNullOrEmpty(prior.ActiveState) && !string.IsNullOrEmpty(row.ActiveState) &&
                        prior.Name == row.Name && SameSettings(prior, row);
                case "set_object_settings":
                    return TeamForgeConnectionService.HierarchyObjectSettingsAvailable &&
                        prior.TracksObjectSettings && row.TracksObjectSettings &&
                        prior.Name == row.Name && prior.ActiveState == row.ActiveState;
                default: return false;
            }
        }

        private static bool DeferPlayEdit(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (!EditorApplication.isPlaying || changed.Count != 1 ||
                !_wasConnected || !SnapshotReady || string.IsNullOrEmpty(Authority.ConnectionId) ||
                message.objectId != changed[0].ObjectId || message.sceneId != changed[0].SceneId ||
                !AuthoritativeSceneIds.Contains(message.sceneId) || ReopenedSceneIds.Contains(message.sceneId) ||
                !TryFindLoadedScene(message.sceneId, out var scene) ||
                !GlobalObjectId.TryParse(message.objectId, out var id) || id.identifierType != 2 ||
                id.targetObjectId == 0 || id.targetPrefabId != 0 || id.assetGUID.ToString() != message.sceneId) return false;

            // This is a received commit, not permission to send. The teammate
            // who edited their selected object may still have the lock.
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
                prior.PrimitiveTemplate != row.PrimitiveTemplate || !IsPlayEditGroup(message.kind, prior, row) ||
                prior.Transform == null || !prior.Transform.ApproximatelyEquals(row.Transform)) return false;

            if (!PlayEdits.TryGetValue(key, out var held))
            {
                TeamForgeTransformRecoveryScope scope = null;
                if (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && !TryRenameScope(out scope)) return false;
                held = new PlayEdit {
                    Before = prior, Kind = message.kind, Path = scene.path,
                    Connection = Authority.ConnectionId, Epoch = TeamForgeConnectionService.AuthorityEpoch, Scope = scope,
                };
                PlayEdits.Add(key, held);
            }
            else if (held.Kind != message.kind || !held.Matches(prior)) return false;

            held.Latest = row;
            return true;
        }

        // A reconnect can capture offline edits before it receives a new
        // snapshot. The restored before-image isn't a new personal draft.
        private static bool IsPlayRenameBaseline(TeamForgeTransformRecoveryScope scope,
            TeamForgeHierarchyState shared, GameObject target) =>
            PlayEdits.TryGetValue(Key(shared.SceneId, shared.ObjectId), out var held) &&
            held.Kind == "rename_object" && ReferenceEquals(held.Scope, scope) && held.Matches(shared) &&
            held.Path == target.scene.path && held.Before.Name == target.name;

        private static bool CanRestorePlayEdit(string key, PlayEdit held, out GameObject target, bool requireLatest = false)
        {
            target = null;
            if (!_wasConnected || !SnapshotReady || EditorApplication.isPlaying ||
                !PlayEdits.TryGetValue(key, out var current) || current != held ||
                !Authoritative.TryPeekByKey(key, out var row) || !held.Matches(row) ||
                held.Connection != Authority.ConnectionId || held.Epoch != TeamForgeConnectionService.AuthorityEpoch ||
                (held.Scope != null && (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable ||
                    !TryRenameScope(out var scope) || !ReferenceEquals(held.Scope, scope))) ||
                ReopenedSceneIds.Contains(row.SceneId) ||
                !TryRenameTarget(row, out target) || target.scene.path != held.Path ||
                !TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var id) || id != row.ObjectId ||
                !IsPlayEditGroup(held.Kind, held.Before, row)) return false;
            // A pre-Play change outside the accepted group remains local.
            if (held.Kind == "rename_object") return target.name == row.Name || (!requireLatest && target.name == held.Before.Name);
            if (held.Kind == "set_active_state")
            {
                var active = TeamForgeHierarchyState.ActiveStateOf(target);
                return active == row.ActiveState || (!requireLatest && active == held.Before.ActiveState);
            }
            return row.CanApplyObjectSettings(out _) &&
                (!row.ObjectSettingsDiffer(target) || (!requireLatest && !held.Before.ObjectSettingsDiffer(target)));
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
            var inspectorWrite = false;
            foreach (var item in ready)
            {
                if (inspectorWrite && (!CanRestorePlayEdit(item.Key, item.Edit, out var live) || live != item.Target))
                {
                    PauseHierarchyRecovery(problem);
                    return;
                }
                var target = item.Target;
                LocalObjectByKey[item.Key] = target;
                var row = item.Edit.Latest;
                if (item.Edit.Kind == "rename_object")
                {
                    ApplyRecoveryName(target, row.Name);
                    continue;
                }
                var activation = item.Edit.Kind == "set_active_state";
                if (activation ? TeamForgeHierarchyState.ActiveStateOf(target) == row.ActiveState :
                    !row.ObjectSettingsDiffer(target)) continue;
                inspectorWrite = true;
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    Undo.ClearUndo(target);
                    if (activation) target.SetActive(row.ActiveState == TeamForgeHierarchyState.Active);
                    else row.ApplyObjectSettings(target);
                    if (target != null && target.scene.isLoaded) EditorSceneManager.MarkSceneDirty(target.scene);
                }
            }
            if (inspectorWrite)
            {
                foreach (var item in ready)
                {
                    if (!CanRestorePlayEdit(item.Key, item.Edit, out var live, requireLatest: true) || live != item.Target)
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
