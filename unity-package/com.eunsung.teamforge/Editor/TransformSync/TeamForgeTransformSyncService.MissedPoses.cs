using System;
using System.Collections.Generic;
using UnityEditor;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeTransformSyncService
    {
        // Moved by a teammate while it was in another parent here. When that
        // move is shared, its own pose goes along. When it is undone instead,
        // the object goes where the teammate put it (#1143).
        private static readonly HashSet<string> MissedPoses = new HashSet<string>(StringComparer.Ordinal);

        private static void TakeMissedPoses()
        {
            if (MissedPoses.Count == 0 || !_wasConnected || !TeamForgeHierarchySyncService.SnapshotReady ||
                TeamForgeRemoteApplyScope.IsActive || EditorApplication.isPlayingOrWillChangePlaymode) return;
            foreach (var key in new List<string>(MissedPoses))
            {
                var parts = key.Split('\n');
                var (sceneId, objectId) = (parts[0], parts[1]);
                var shared = TeamForgeHierarchySyncService.SharedPoseOf(sceneId, objectId);
                if (shared == null || !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null ||
                    ProtectedConflictKeys.Contains(key))
                {
                    MissedPoses.Remove(key);
                    continue;
                }
                if (TeamForgeHierarchySyncService.IsReconciliationPendingFor(sceneId, objectId, target)) continue;
                MissedPoses.Remove(key);
                if (!TeamForgeTransformState.ApplyRemote(target, shared, true)) continue;
                ConfirmHierarchyRecoveryTransform(sceneId, objectId, shared);
                CompleteHierarchyReconciliation(sceneId, objectId);
            }
        }
    }
}
