using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    internal sealed class TeamForgeSessionRecoveryWindow : EditorWindow
    {
        private string message;
        private Vector2 scroll;
        private readonly RenderedReviews renderedPoses = new RenderedReviews();
        private readonly RenderedReviews renderedNames = new RenderedReviews();
        private readonly RenderedReviews paintedMoves = new RenderedReviews();
        private readonly RenderedReviews paintedOrders = new RenderedReviews();
        private readonly RenderedReviews paintedDeletions = new RenderedReviews();

        private static (bool connected, string connection, string epoch) LiveAuthority()
        {
            var authority = TeamForgeAuthorityView.Current;
            return authority.IsConnected ? (true, authority.ConnectionId, TeamForgeConnectionService.AuthorityEpoch) : default;
        }

        // IMGUI queries the latest recovery rows on every event. A click may only
        // approve the values painted before the press, not a refresh under it.
        internal sealed class RenderedReviews
        {
            private readonly Dictionary<int, ((string key, string path, bool review, string desired, string shared, long revision) values,
                (string epoch, string operation, string parent, string before, long created) origin, object intent,
                (long session, long hierarchy)? orderRevisions)> rows = new();
            private (bool connected, string connection, string epoch) lastAuthority;
            private bool recording;

            internal void Begin(EventType type, int hotControl, (bool connected, string connection, string epoch) authority)
            {
                recording = type == EventType.Repaint && hotControl == 0;
                if (recording || lastAuthority != authority) rows.Clear();
                lastAuthority = authority;
            }

            internal bool Matches(int index, string key, string path, bool review, string desired, string shared,
                long revision, (string epoch, string operation, string parent, string before, long created) origin, object intent)
            {
                var current = (key, path, review, desired, shared, revision);
                if (recording) rows[index] = (current, origin, intent, null);
                return rows.TryGetValue(index, out var painted) && painted.values.Equals(current) && painted.origin == origin;
            }

            // Unlike resubmission, discard is available even without a shared target.
            internal void RecordIntent(int index, object intent, (long session, long hierarchy)? orderRevisions = null)
            {
                if (recording) rows[index] = (default, default, intent, orderRevisions);
            }

            // A sibling order is reviewable only when the shared group matches
            // the archived before-order. Bind those revisions to the same paint.
            internal bool CanResubmitOrder(int index, TeamForgeHierarchySiblingRecoveryRow row,
                (long session, long hierarchy)? revisions) =>
                revisions.HasValue && rows.TryGetValue(index, out var painted) && painted.orderRevisions == revisions &&
                SameIntent(painted.intent, row);

            // Compare the complete detached record only on a click,
            // not every layout pass. The same desired value can have a new origin.
            internal bool CanDiscard(int index, object intent) =>
                rows.TryGetValue(index, out var painted) && SameIntent(painted.intent, intent);

            private static bool SameIntent(object painted, object current) =>
                JsonUtility.ToJson(painted) == JsonUtility.ToJson(current);
        }

        private readonly Dictionary<string, RenderedReparent> renderedReparents = new Dictionary<string, RenderedReparent>();
        private readonly Dictionary<string, long> renderedPrimitiveDeletes = new Dictionary<string, long>();

        private sealed class RenderedReparent
        {
            internal long SessionRevision, HierarchyRevision, TransformRevision;
            internal TeamForgeReparentPlacement Desired;
        }
        [MenuItem("Window/TeamForge/Session Recovery")]
        private static void Open() => GetWindow<TeamForgeSessionRecoveryWindow>("Session Recovery");
        private void OnEnable()
        {
            minSize = new Vector2(430, 310);
            TeamForgeTransformSyncService.Changed += Repaint;
            TeamForgeHierarchySyncService.Changed += Repaint;
            TeamForgeConnectionService.Changed += Repaint;
        }
        private void OnDisable()
        {
            TeamForgeTransformSyncService.Changed -= Repaint;
            TeamForgeHierarchySyncService.Changed -= Repaint;
            TeamForgeConnectionService.Changed -= Repaint;
        }
        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            DrawHierarchyRenameRecovery();
            EditorGUILayout.Space();
            DrawHierarchyReparentRecovery();
            EditorGUILayout.Space();
            DrawHierarchySiblingRecovery();
            EditorGUILayout.Space();
            DrawPrimitiveDeleteRecovery();
            EditorGUILayout.Space();
            DrawTransformRecovery();
            if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, MessageType.Warning);
            EditorGUILayout.EndScrollView();
        }

        // Recovery lists return detached snapshots. A confirmation dialog can yield
        // to Editor callbacks; a newer intent can even have the same target key.
        private bool ConfirmDiscard<T>(bool reviewed, int index, T row, System.Func<IReadOnlyList<T>> reload,
            string title, string details)
        {
            if (reviewed)
            {
                var authority = LiveAuthority();
                if (!EditorUtility.DisplayDialog(title, details, "Discard", "Keep")) return false;
                if (authority == LiveAuthority() && StillPreserved(index, row, reload())) return true;
            }
            message = "The preserved edit changed. Review the updated entry before discarding.";
            return false;
        }

        internal static bool StillPreserved<T>(int index, T row, IReadOnlyList<T> rows) =>
            index >= 0 && index < rows.Count && JsonUtility.ToJson(row) == JsonUtility.ToJson(rows[index]);

        private void DrawTransformRecovery()
        {
            renderedPoses.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField("Transform", EditorStyles.boldLabel);
            var archiveError = TeamForgeTransformSyncService.TransformRecoveryArchiveError;
            if (!string.IsNullOrEmpty(archiveError))
            {
                EditorGUILayout.HelpBox(archiveError, MessageType.Warning);
                return;
            }
            EditorGUILayout.HelpBox("Unconfirmed local poses are preserved in this Project's Library folder. Review the current shared pose, restore it locally, acquire the target's fresh lock, then explicitly resubmit your desired pose. Saving a Scene is separate from Coordinator acceptance.", MessageType.Info);
            var rows = TeamForgeTransformSyncService.RecoveryRows();
            EditorGUILayout.LabelField(rows.Count + " preserved target(s)");
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                var key = row.Key;
                var hasShared = TeamForgeTransformSyncService.TryRecoveryShared(key, out var shared, out var revision);
                // Unity looks through all that is open for one that is gone, so not for those.
                EditorGUILayout.LabelField(hasShared && TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var target) && target != null
                    ? target.name + " · " + row.scenePath : row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(row.needsReview ? "Review required" : "Awaiting Coordinator acceptance");
                var desiredPose = Pose(row.desired);
                EditorGUILayout.LabelField("Local desired: " + desiredPose, EditorStyles.wordWrappedLabel);
                var sharedPose = Pose(shared);
                var reviewed = renderedPoses.Matches(index, key, row.scenePath, row.needsReview, desiredPose,
                    hasShared ? sharedPose : null, revision,
                    (row.authorityEpoch, row.operationId, row.parentObjectId, Pose(row.before), 0), row);
                EditorGUILayout.LabelField(hasShared ? "Shared r" + revision + ": " + sharedPose :
                    "Shared: unavailable until the same durable Session and exact source are joined.", EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    if (GUILayout.Button(TeamForgeEditorLanguage.T("Move it there now", "지금 그 위치로 옮기기")))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.MoveToRecovery(key, out message);
                        else message = "The pose changed. Review the updated values before moving it.";
                    }
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Select target")) TeamForgeTransformSyncService.SelectRecoveryTarget(row.Key, out message);
                    if (GUILayout.Button("Restore shared pose"))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(key, out message);
                        else message = "The pose changed. Review the updated values before restoring.";
                    }
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Acquire selected lock")) TeamForgeTransformSyncService.RequestSelectedLock();
                    if (GUILayout.Button("Resubmit reviewed local pose"))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.ResubmitRecovery(key, revision, out message);
                        else message = "The pose changed. Review the updated values before resubmitting.";
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("Discard this preserved intent…") &&
                    ConfirmDiscard(reviewed && renderedPoses.CanDiscard(index, row), index, row,
                        TeamForgeTransformSyncService.RecoveryRows, "Discard preserved Transform?",
                        "This removes only the local recovery intent. Current Scene and shared poses remain unchanged."))
                    TeamForgeTransformSyncService.DiscardRecovery(key, out message);
                EditorGUILayout.EndVertical();
            }
            if (rows.Count > 0 && GUILayout.Button("Export preserved Transform intents"))
            {
                var path = EditorUtility.SaveFilePanel("Export Transform recovery", "", "teamforge-transform-recovery.json", "json");
                if (!string.IsNullOrEmpty(path)) TeamForgeTransformSyncService.ExportRecovery(path, out message);
            }
        }

        private void DrawHierarchyRenameRecovery()
        {
            renderedNames.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField("Hierarchy names", EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.RenameRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.RenameRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoveryRenameRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField("No preserved name changes.");
                return;
            }
            EditorGUILayout.HelpBox("Compare the preserved name with the current shared name. Restore the shared name, select that target, acquire its lock and resubmit the reviewed name. Save the Scene separately.", MessageType.Info);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(row.needsReview ? "Review required" : "Awaiting Coordinator acceptance");
                EditorGUILayout.LabelField("Preserved: " + row.desiredName, EditorStyles.wordWrappedLabel);
                var key = row.Key;
                var hasShared = TeamForgeHierarchySyncService.TryRecoveryRenameShared(key, out var name, out var revision);
                var reviewed = renderedNames.Matches(index, key, row.scenePath, row.needsReview, row.desiredName,
                    hasShared ? name : null, revision,
                    (row.authorityEpoch, row.operationId, null, row.beforeName, row.createdRevision), row);
                EditorGUILayout.LabelField(hasShared ? "Shared at revision " + revision + ": " + name :
                    "Shared name unavailable in the current Session.", EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Restore shared name"))
                    {
                        if (hasShared && reviewed) TeamForgeHierarchySyncService.RestoreSharedRecoveryName(key, out message);
                        else message = "The name changed. Review the updated values before restoring.";
                    }
                    if (GUILayout.Button("Select target")) TeamForgeHierarchySyncService.SelectRecoveryRenameTarget(row.Key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Acquire target lock")) TeamForgeHierarchySyncService.RequestRecoveryRenameLock(row.Key, out message);
                    if (GUILayout.Button("Resubmit reviewed name"))
                    {
                        if (hasShared && reviewed) TeamForgeHierarchySyncService.ResubmitRecoveryRename(key, revision, out message);
                        else message = "The name changed. Review the updated values before resubmitting.";
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("Discard preserved name…") &&
                    ConfirmDiscard(reviewed && renderedNames.CanDiscard(index, row), index, row,
                        TeamForgeHierarchySyncService.RecoveryRenameRows, "Discard preserved name?",
                        "This removes the name from Session Recovery."))
                    TeamForgeHierarchySyncService.DiscardRecoveryRename(key, out message);
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawHierarchyReparentRecovery()
        {
            paintedMoves.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            var isRepaint = Event.current.type == EventType.Repaint;
            if (isRepaint) renderedReparents.Clear();
            EditorGUILayout.LabelField("Hierarchy placement", EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.ReparentRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.ReparentRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoveryReparentRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField("No preserved parent changes.");
                return;
            }

            EditorGUILayout.HelpBox("Compare the current shared and preserved placement. Restore the shared placement, select the object, acquire its lock and resubmit the reviewed move.", MessageType.Info);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                paintedMoves.RecordIntent(index, row);
                var key = row.Key;
                var hasShared = TeamForgeHierarchySyncService.TryRecoveryReparentShared(key, out var shared,
                    out var sessionRevision, out var transformRevision);
                if (isRepaint && hasShared)
                    renderedReparents[key] = new RenderedReparent { SessionRevision = sessionRevision, HierarchyRevision = shared.HierarchyRevision,
                        TransformRevision = transformRevision, Desired = row.desired };

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(row.needsReview ? "Review required" : "Awaiting Coordinator acceptance");
                EditorGUILayout.LabelField("Preserved: " + Placement(row.desired.parentObjectId, row.desired.siblingIndex, row.desired.pose), EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(hasShared ? "Shared session revision " + sessionRevision + ": " +
                    Placement(shared.ParentObjectId, shared.SiblingIndex, shared.Transform) : "Shared placement unavailable in the current Session.",
                    EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Restore shared placement")) TeamForgeHierarchySyncService.RestoreSharedRecoveryPlacement(key, out message);
                    if (GUILayout.Button("Select target")) TeamForgeHierarchySyncService.SelectRecoveryReparentTarget(key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Acquire target lock")) TeamForgeHierarchySyncService.RequestRecoveryReparentLock(key, out message);
                    if (GUILayout.Button("Resubmit reviewed move"))
                    {
                        if (renderedReparents.TryGetValue(key, out var reviewed) && row.desired.Matches(reviewed.Desired))
                            TeamForgeHierarchySyncService.ResubmitRecoveryReparent(key, reviewed.SessionRevision, reviewed.HierarchyRevision,
                                reviewed.TransformRevision, out message);
                        else message = "The preserved placement changed. Review the updated values before submitting.";
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("Discard preserved move…") &&
                    ConfirmDiscard(paintedMoves.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoveryReparentRows,
                        "Discard preserved move?", "This removes the placement from Session Recovery."))
                    TeamForgeHierarchySyncService.DiscardRecoveryReparent(key, out message);
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawHierarchySiblingRecovery()
        {
            paintedOrders.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField("Hierarchy sibling order", EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.SiblingRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.SiblingRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoverySiblingRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField("No preserved sibling moves.");
                return;
            }

            EditorGUILayout.HelpBox("Compare the current and preserved order. Restore the shared order, select the exact child and acquire its lock before resubmitting.", MessageType.Info);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                var key = row.Key;
                var hasShared = TeamForgeHierarchySyncService.TryRecoverySiblingShared(key, out var shared, out var sessionRevision);
                var sharedOrder = hasShared ? TeamForgeHierarchySyncService.RecoverySiblingSharedOrder(shared) : null;
                var sameGroupOrder = TeamForgeSiblingOrder.SameOrder(row.beforeOrder, sharedOrder);
                (long session, long hierarchy)? revisions = hasShared && sameGroupOrder
                    ? (sessionRevision, shared.HierarchyRevision) : null;
                paintedOrders.RecordIntent(index, row, revisions);

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.parentObjectId.Length == 0 ? "Scene root" : "Parent " + row.parentObjectId, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField("Moved child " + row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField((row.needsReview ? "Review required" : "Awaiting Coordinator acceptance") +
                    " · Index " + row.beforeIndex + " → " + row.desiredIndex);
                EditorGUILayout.LabelField("Preserved ordered children: " + SiblingOrderLabel(row.desiredOrder), EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(hasShared ? "Shared session revision " + sessionRevision + ": " + SiblingOrderLabel(sharedOrder) :
                    "Shared sibling order unavailable in the current Session.", EditorStyles.wordWrappedLabel);
                if (hasShared && !sameGroupOrder)
                    EditorGUILayout.HelpBox("Shared order or membership changed after this draft. The original move remains available for manual reconciliation.", MessageType.Warning);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Restore shared order")) TeamForgeHierarchySyncService.RestoreSharedRecoverySiblingOrder(key, out message);
                    if (GUILayout.Button("Select child")) TeamForgeHierarchySyncService.SelectRecoverySiblingTarget(key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Acquire child lock")) TeamForgeHierarchySyncService.RequestRecoverySiblingLock(key, out message);
                    using (new EditorGUI.DisabledScope(!sameGroupOrder))
                        if (GUILayout.Button("Resubmit reviewed order"))
                        {
                            if (paintedOrders.CanResubmitOrder(index, row, revisions))
                                TeamForgeHierarchySyncService.ResubmitRecoverySibling(key, sessionRevision, shared.HierarchyRevision, out message);
                            else message = "The preserved order changed. Review the updated group before submitting.";
                        }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("Discard preserved order…") &&
                    ConfirmDiscard(paintedOrders.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoverySiblingRows,
                        "Discard preserved order?", "This removes the order from Session Recovery."))
                    TeamForgeHierarchySyncService.DiscardRecoverySibling(key, out message);
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawPrimitiveDeleteRecovery()
        {
            paintedDeletions.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            var rows = TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes();
            var archiveError = TeamForgeHierarchySyncService.PrimitiveDeleteArchiveError;
            var repaint = Event.current.type == EventType.Repaint;
            if (repaint) renderedPrimitiveDeletes.Clear();
            if (rows.Count == 0 && string.IsNullOrEmpty(archiveError)) return;

            EditorGUILayout.LabelField("Shared primitive deletions", EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(archiveError)) EditorGUILayout.HelpBox(archiveError, MessageType.Warning);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                paintedDeletions.RecordIntent(index, row);
                var canReview = TeamForgeHierarchySyncService.TryRecoveryPrimitiveDeleteShared(row.Key, out var shared,
                    out var sessionRevision, out var reviewError);
                if (repaint && canReview) renderedPrimitiveDeletes[row.Key] = sessionRevision;

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.name + " · " + row.objectId, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(canReview ? "Shared at revision " + sessionRevision + " · " + shared.Name + " · " + Pose(shared.Transform) : reviewError,
                    EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!canReview))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Select primitive")) TeamForgeHierarchySyncService.SelectRecoveryPrimitiveDelete(row.Key, out message);
                    if (GUILayout.Button("Acquire lock")) TeamForgeHierarchySyncService.RequestRecoveryPrimitiveDeleteLock(row.Key, out message);
                    EditorGUILayout.EndHorizontal();
                    if (GUILayout.Button("Submit reviewed deletion…"))
                    {
                        if (!renderedPrimitiveDeletes.TryGetValue(row.Key, out var reviewed))
                            message = "Review the current primitive before submitting the deletion.";
                        else if (EditorUtility.DisplayDialog("Delete shared primitive?",
                            "Delete " + shared.Name + " and its shared Colliders from the current Scene?", "Delete", "Keep"))
                            TeamForgeHierarchySyncService.ResubmitRecoveryPrimitiveDelete(row.Key, reviewed, out message);
                    }
                }
                if (row.CanDiscard)
                {
                    if (GUILayout.Button("Discard preserved deletion…") &&
                        ConfirmDiscard(paintedDeletions.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes,
                            "Discard preserved deletion?", "Remove this deletion request from Session Recovery?"))
                        TeamForgeHierarchySyncService.DiscardRecoveryPrimitiveDelete(row.Key, out message);
                }
                else
                {
                    EditorGUILayout.LabelField("This deletion may already be submitted. Its recovery record stays until reconciliation.",
                        EditorStyles.wordWrappedLabel);
                }
                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.Space();
        }

        private static string SiblingOrderLabel(TeamForgeSiblingRecoveryMember[] members)
        {
            if (members == null) return "unavailable";
            var labels = new string[members.Length];
            for (var index = 0; index < members.Length; index++)
            {
                var id = members[index].objectId;
                labels[index] = TeamForgeObjectIdentity.TryResolveGameObject(id, out var target) && target != null
                    ? target.name : id;
            }
            return string.Join(" → ", labels);
        }

        private static string Placement(string parentId, int index, TeamForgeTransformState pose) =>
            "Parent " + (string.IsNullOrEmpty(parentId) ? "Scene root" : parentId) + " · Sibling index " + index + " · " + Pose(pose);

        // G9 preserves adjacent single-precision values in the rendered comparison.
        internal static string Pose(TeamForgeTransformState pose) => pose == null ? "unavailable" :
            (pose.HasRectLayout ? "Anchored position " + pose.AnchoredPosition.ToString("G9") +
                " · Anchors " + pose.AnchorMin.ToString("G9") + " to " + pose.AnchorMax.ToString("G9") +
                " · Pivot " + pose.Pivot.ToString("G9") + " · Size delta " + pose.SizeDelta.ToString("G9")
                : "Position " + pose.LocalPosition.ToString("G9")) + " · Rotation " + pose.LocalRotation.ToString("G9") +
            " · Scale " + pose.LocalScale.ToString("G9");
    }
}
