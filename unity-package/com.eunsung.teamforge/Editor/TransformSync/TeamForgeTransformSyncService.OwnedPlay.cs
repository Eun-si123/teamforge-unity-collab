namespace EunSung.TeamForge
{
    public static partial class TeamForgeTransformSyncService
    {
        // Do not rely only on the ordinary conflict set: a Transform snapshot
        // rebuilds it, and a missing row never gives permission to write.
        private static TeamForgeHierarchyState _ownedPlayProtectedRow;
        private static long _ownedPlayHierarchyRevision;
        private static TransformAppliedMessage _ownedPlayChoice;

        internal static void HoldOwnedPlaySnapshotPose(TeamForgeHierarchyState row, long snapshotRevision)
        {
            _ownedPlayProtectedRow = row.Clone();
            _ownedPlayHierarchyRevision = snapshotRevision;
            _ownedPlayChoice = null;
            RestoreOwnedPlaySnapshotProtection();
        }

        internal static bool IsHoldingOwnedPlaySnapshotPose(string sceneId, string objectId) =>
            _ownedPlayProtectedRow != null &&
            _ownedPlayProtectedRow.SceneId == sceneId && _ownedPlayProtectedRow.ObjectId == objectId;

        internal static bool ConflictsWithOwnedPlayPlacement(TeamForgeHierarchyState row) =>
            IsHoldingOwnedPlaySnapshotPose(row.SceneId, row.ObjectId) &&
            (row.ParentObjectId != _ownedPlayProtectedRow.ParentObjectId ||
             row.SiblingIndex != _ownedPlayProtectedRow.SiblingIndex);

        private static void RestoreOwnedPlaySnapshotProtection()
        {
            var row = _ownedPlayProtectedRow;
            if (row == null) return;
            var key = ObjectKey(row.SceneId, row.ObjectId);
            if (ProtectedConflictKeys.Add(key)) SnapshotConflictCount++;
            if (_ownedPlayChoice != null)
            {
                LatestObjectRevisions[key] = _ownedPlayChoice.serverRevision;
                RecoverableTransformConflicts.MarkUnsavedLocal(_ownedPlayChoice);
            }
            var target = TargetFor(row.SceneId, row.ObjectId);
            if (target != null)
            {
                using (FocusOn(target)) _syncBlocked = true;
            }
        }

        private static void ObserveOwnedPlaySnapshotChoice(TransformAppliedMessage message,
            TeamForgeTransformState authoritative, long revision)
        {
            if (revision < _ownedPlayHierarchyRevision || (_ownedPlayChoice != null && message.serverRevision <= _ownedPlayChoice.serverRevision) ||
                authoritative.HasRectLayout ||
                (message.serverRevision <= _ownedPlayHierarchyRevision &&
                 !authoritative.ApproximatelyEquals(_ownedPlayProtectedRow.Transform))) return;
            RecoverableTransformConflicts.MarkUnsavedLocal(message);
            _ownedPlayChoice = message;
        }

        private static void ReleaseOwnedPlaySnapshotProtection(string sceneId, string objectId)
        {
            if (IsHoldingOwnedPlaySnapshotPose(sceneId, objectId)) ResetOwnedPlaySnapshotProtection();
        }

        private static void ResetOwnedPlaySnapshotProtection()
        {
            _ownedPlayProtectedRow = null;
            _ownedPlayHierarchyRevision = 0;
            _ownedPlayChoice = null;
        }
    }
}
