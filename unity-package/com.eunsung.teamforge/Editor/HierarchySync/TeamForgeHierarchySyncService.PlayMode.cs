using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        // With domain reload off, the same socket can outlive the Play Scene.
        // Hold only the first shared before-name and the newest confirmed name
        // per saved target, never a native Play reference or a runtime edit.
        private sealed class PlayRename
        {
            internal string Before, Name, Path, Connection, Epoch;
            internal long Created, Revision;
            internal TeamForgeTransformRecoveryScope Scope;
        }

        private static readonly Dictionary<string, PlayRename> PlayRenames =
            new Dictionary<string, PlayRename>(StringComparer.Ordinal);

        private static bool DeferPlayRename(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (!EditorApplication.isPlaying || message.kind != "rename_object" || changed.Count != 1 ||
                !_wasConnected || !SnapshotReady || string.IsNullOrEmpty(Authority.ConnectionId) ||
                message.objectId != changed[0].ObjectId || message.sceneId != changed[0].SceneId ||
                !AuthoritativeSceneIds.Contains(message.sceneId) || ReopenedSceneIds.Contains(message.sceneId) ||
                !TryFindLoadedScene(message.sceneId, out var scene) ||
                !GlobalObjectId.TryParse(message.objectId, out var id) || id.identifierType != 2 ||
                id.targetObjectId == 0 || id.targetPrefabId != 0 || id.assetGUID.ToString() != message.sceneId) return false;

            // This is a received commit, not permission to send. The teammate
            // who renamed their selected object may still have the lock.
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
                prior.PrimitiveTemplate != row.PrimitiveTemplate || prior.ActiveState != row.ActiveState ||
                prior.Tag != row.Tag || prior.Layer != row.Layer || prior.StaticFlags != row.StaticFlags ||
                prior.Transform == null || !prior.Transform.ApproximatelyEquals(row.Transform)) return false;

            if (!PlayRenames.TryGetValue(key, out var held))
            {
                TeamForgeTransformRecoveryScope scope = null;
                if (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && !TryRenameScope(out scope)) return false;
                held = new PlayRename {
                    Before = prior.Name, Path = scene.path, Created = prior.CreatedRevision,
                    Connection = Authority.ConnectionId, Epoch = TeamForgeConnectionService.AuthorityEpoch, Scope = scope,
                };
                PlayRenames.Add(key, held);
            }
            else if (held.Revision != prior.HierarchyRevision || held.Name != prior.Name ||
                     held.Created != prior.CreatedRevision) return false;

            held.Revision = row.HierarchyRevision;
            held.Name = row.Name;
            return true;
        }

        // A reconnect can capture offline edits before it receives a new
        // snapshot. The restored before-image isn't a new personal draft.
        private static bool IsPlayRenameBaseline(TeamForgeTransformRecoveryScope scope,
            TeamForgeHierarchyState shared, GameObject target) =>
            PlayRenames.TryGetValue(Key(shared.SceneId, shared.ObjectId), out var held) &&
            ReferenceEquals(held.Scope, scope) && held.Created == shared.CreatedRevision &&
            held.Name == shared.Name && held.Revision == shared.HierarchyRevision &&
            held.Path == target.scene.path && held.Before == target.name;

        private static void RestorePlayRenames()
        {
            if (PlayRenames.Count == 0 || !_wasConnected || !SnapshotReady || EditorApplication.isPlaying) return;
            var ready = new List<(string Key, GameObject Target, string Name)>();
            foreach (var pair in PlayRenames)
            {
                var held = pair.Value;
                if (!Authoritative.TryPeekByKey(pair.Key, out var row) ||
                    held.Revision != row.HierarchyRevision || held.Created != row.CreatedRevision ||
                    held.Name != row.Name || held.Connection != Authority.ConnectionId ||
                    held.Epoch != TeamForgeConnectionService.AuthorityEpoch ||
                    (held.Scope != null && (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable ||
                        !TryRenameScope(out var scope) || !ReferenceEquals(held.Scope, scope))) ||
                    ReopenedSceneIds.Contains(row.SceneId) ||
                    !TryRenameTarget(row, out var target) || target.scene.path != held.Path ||
                    !TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var id) || id != row.ObjectId ||
                    (target.name != held.Before && target.name != row.Name))
                {
                    PauseHierarchyRecovery("A saved name changed while playing. Keep the local Scene and review the shared name.");
                    return;
                }
                ready.Add((pair.Key, target, row.Name));
            }
            // Validate the whole set before touching any name or its Undo.
            // Never replay a stale pose, Inspector value or sibling list.
            foreach (var item in ready)
            {
                LocalObjectByKey[item.Key] = item.Target;
                ApplyRecoveryName(item.Target, item.Name);
            }
            PlayRenames.Clear();
            _scanScheduled = true;
        }
    }
}
