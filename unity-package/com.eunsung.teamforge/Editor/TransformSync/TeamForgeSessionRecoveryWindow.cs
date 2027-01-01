using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    internal sealed class TeamForgeSessionRecoveryWindow : EditorWindow
    {
        private string message;

        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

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
        private bool ConfirmDiscard<TRow>(bool reviewed, int index, TRow row, System.Func<IReadOnlyList<TRow>> reload,
            string title, string details)
        {
            if (reviewed)
            {
                var authority = LiveAuthority();
                if (!EditorUtility.DisplayDialog(title, details, T("Discard", "버리기"), T("Keep", "그대로 두기"))) return false;
                if (authority == LiveAuthority() && StillPreserved(index, row, reload())) return true;
            }
            message = T("The preserved edit changed. Review the updated entry before discarding.", "남아 있던 기록이 바뀌었어요. 바뀐 내용을 보고 다시 버려 주세요.");
            return false;
        }

        internal static bool StillPreserved<T>(int index, T row, IReadOnlyList<T> rows) =>
            index >= 0 && index < rows.Count && JsonUtility.ToJson(row) == JsonUtility.ToJson(rows[index]);

        private void DrawTransformRecovery()
        {
            renderedPoses.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField(T("Transform", "이동, 회전, 크기"), EditorStyles.boldLabel);
            var archiveError = TeamForgeTransformSyncService.TransformRecoveryArchiveError;
            if (!string.IsNullOrEmpty(archiveError))
            {
                EditorGUILayout.HelpBox(archiveError, MessageType.Warning);
                return;
            }
            EditorGUILayout.HelpBox(T("Moves that may not have reached your teammates are kept here. Press 'Move it there now' to use the place where you put it, or discard the entry to leave it where it is shared now.", "팀원에게 갔는지 확인하지 못한 이동이 여기 남아 있어요. 내가 옮긴 위치로 하려면 '지금 그 위치로 옮기기'를, 지금 공유된 위치로 두려면 '이 기록 버리기'를 누르세요."), MessageType.Info);
            var rows = TeamForgeTransformSyncService.RecoveryRows();
            EditorGUILayout.LabelField(rows.Count + T(" preserved target(s)", "개 남아 있음"));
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
                EditorGUILayout.LabelField(row.needsReview ? T("Review required", "결정이 필요해요") : T("Awaiting Coordinator acceptance", "Session의 답을 기다리는 중"));
                var desiredPose = Pose(row.desired);
                EditorGUILayout.LabelField(T("Local desired: ", "내가 옮긴 위치: ") + desiredPose, EditorStyles.wordWrappedLabel);
                var sharedPose = Pose(shared);
                var reviewed = renderedPoses.Matches(index, key, row.scenePath, row.needsReview, desiredPose,
                    hasShared ? sharedPose : null, revision,
                    (row.authorityEpoch, row.operationId, row.parentObjectId, Pose(row.before), 0), row);
                EditorGUILayout.LabelField(hasShared ? T("Shared r", "지금 공유된 위치 r") + revision + ": " + sharedPose :
                    T("Shared: unavailable until the same durable Session and exact source are joined.", "지금 공유된 위치: 같은 Session에 접속하면 보여요."), EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    if (GUILayout.Button(T("Move it there now", "지금 그 위치로 옮기기")))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.MoveToRecovery(key, out message);
                        else message = T("The pose changed. Review the updated values before moving it.", "위치가 바뀌었어요. 바뀐 값을 보고 다시 옮겨 주세요.");
                    }
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Select target", "오브젝트 선택"))) TeamForgeTransformSyncService.SelectRecoveryTarget(row.Key, out message);
                    if (GUILayout.Button(T("Restore shared pose", "공유된 위치로 되돌리기")))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(key, out message);
                        else message = T("The pose changed. Review the updated values before restoring.", "위치가 바뀌었어요. 바뀐 값을 보고 다시 되돌려 주세요.");
                    }
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Acquire selected lock", "선택한 오브젝트 잡기"))) TeamForgeTransformSyncService.RequestSelectedLock();
                    if (GUILayout.Button(T("Resubmit reviewed local pose", "내가 옮긴 위치 다시 보내기")))
                    {
                        if (hasShared && reviewed) TeamForgeTransformSyncService.ResubmitRecovery(key, revision, out message);
                        else message = T("The pose changed. Review the updated values before resubmitting.", "위치가 바뀌었어요. 바뀐 값을 보고 다시 보내 주세요.");
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button(T("Discard this preserved intent…", "이 기록 버리기…")) &&
                    ConfirmDiscard(reviewed && renderedPoses.CanDiscard(index, row), index, row,
                        TeamForgeTransformSyncService.RecoveryRows, T("Discard preserved Transform?", "남아 있는 이동 기록을 버릴까요?"),
                        T("This removes only the local recovery intent. Current Scene and shared poses remain unchanged.", "내 컴퓨터에 남은 기록만 지워요. 지금 Scene과 공유된 위치는 그대로예요.")))
                    TeamForgeTransformSyncService.DiscardRecovery(key, out message);
                EditorGUILayout.EndVertical();
            }
            if (rows.Count > 0 && GUILayout.Button(T("Export preserved Transform intents", "남아 있는 이동 기록 파일로 내보내기")))
            {
                var path = EditorUtility.SaveFilePanel(T("Export Transform recovery", "이동 기록 내보내기"), "", "teamforge-transform-recovery.json", "json");
                if (!string.IsNullOrEmpty(path)) TeamForgeTransformSyncService.ExportRecovery(path, out message);
            }
        }

        private void DrawHierarchyRenameRecovery()
        {
            renderedNames.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField(T("Hierarchy names", "오브젝트 이름"), EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.RenameRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.RenameRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoveryRenameRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField(T("No preserved name changes.", "남아 있는 이름 변경이 없어요."));
                return;
            }
            EditorGUILayout.HelpBox(T("Compare the preserved name with the current shared name. Restore the shared name, select that target, acquire its lock and resubmit the reviewed name. Save the Scene separately.", "남아 있는 이름과 지금 공유된 이름을 비교하세요. 내 이름으로 하려면 공유된 이름으로 되돌리고, 오브젝트를 선택해 잡은 다음 이름을 다시 보내세요. Scene은 따로 저장하세요."), MessageType.Info);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(row.scenePath, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(row.needsReview ? T("Review required", "결정이 필요해요") : T("Awaiting Coordinator acceptance", "Session의 답을 기다리는 중"));
                EditorGUILayout.LabelField(T("Preserved: ", "남아 있는 것: ") + row.desiredName, EditorStyles.wordWrappedLabel);
                var key = row.Key;
                var hasShared = TeamForgeHierarchySyncService.TryRecoveryRenameShared(key, out var name, out var revision);
                var reviewed = renderedNames.Matches(index, key, row.scenePath, row.needsReview, row.desiredName,
                    hasShared ? name : null, revision,
                    (row.authorityEpoch, row.operationId, null, row.beforeName, row.createdRevision), row);
                EditorGUILayout.LabelField(hasShared ? T("Shared at revision ", "지금 공유된 것, revision ") + revision + ": " + name :
                    T("Shared name unavailable in the current Session.", "지금 Session에서는 공유된 이름을 알 수 없어요."), EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Restore shared name", "공유된 이름으로 되돌리기")))
                    {
                        if (hasShared && reviewed) TeamForgeHierarchySyncService.RestoreSharedRecoveryName(key, out message);
                        else message = T("The name changed. Review the updated values before restoring.", "이름이 바뀌었어요. 바뀐 값을 보고 다시 되돌려 주세요.");
                    }
                    if (GUILayout.Button(T("Select target", "오브젝트 선택"))) TeamForgeHierarchySyncService.SelectRecoveryRenameTarget(row.Key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Acquire target lock", "오브젝트 잡기"))) TeamForgeHierarchySyncService.RequestRecoveryRenameLock(row.Key, out message);
                    if (GUILayout.Button(T("Resubmit reviewed name", "이름 다시 보내기")))
                    {
                        if (hasShared && reviewed) TeamForgeHierarchySyncService.ResubmitRecoveryRename(key, revision, out message);
                        else message = T("The name changed. Review the updated values before resubmitting.", "이름이 바뀌었어요. 바뀐 값을 보고 다시 보내 주세요.");
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button(T("Discard preserved name…", "남아 있는 이름 버리기…")) &&
                    ConfirmDiscard(reviewed && renderedNames.CanDiscard(index, row), index, row,
                        TeamForgeHierarchySyncService.RecoveryRenameRows, T("Discard preserved name?", "남아 있는 이름을 버릴까요?"),
                        T("This removes the name from Session Recovery.", "이 창에 남아 있는 이름만 지워요.")))
                    TeamForgeHierarchySyncService.DiscardRecoveryRename(key, out message);
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawHierarchyReparentRecovery()
        {
            paintedMoves.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            var isRepaint = Event.current.type == EventType.Repaint;
            if (isRepaint) renderedReparents.Clear();
            EditorGUILayout.LabelField(T("Hierarchy placement", "오브젝트가 있는 그룹"), EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.ReparentRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.ReparentRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoveryReparentRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField(T("No preserved parent changes.", "남아 있는 그룹 변경이 없어요."));
                return;
            }

            EditorGUILayout.HelpBox(T("Compare the current shared and preserved placement. Restore the shared placement, select the object, acquire its lock and resubmit the reviewed move.", "지금 공유된 자리와 남아 있는 자리를 비교하세요. 내가 옮긴 자리로 하려면 공유된 자리로 되돌리고, 오브젝트를 선택해 잡은 다음 다시 보내세요."), MessageType.Info);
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
                EditorGUILayout.LabelField(row.needsReview ? T("Review required", "결정이 필요해요") : T("Awaiting Coordinator acceptance", "Session의 답을 기다리는 중"));
                EditorGUILayout.LabelField(T("Preserved: ", "남아 있는 것: ") + Placement(row.desired.parentObjectId, row.desired.siblingIndex, row.desired.pose), EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(hasShared ? T("Shared session revision ", "지금 공유된 것, Session revision ") + sessionRevision + ": " +
                    Placement(shared.ParentObjectId, shared.SiblingIndex, shared.Transform) : T("Shared placement unavailable in the current Session.", "지금 Session에서는 공유된 자리를 알 수 없어요."),
                    EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Restore shared placement", "공유된 자리로 되돌리기"))) TeamForgeHierarchySyncService.RestoreSharedRecoveryPlacement(key, out message);
                    if (GUILayout.Button(T("Select target", "오브젝트 선택"))) TeamForgeHierarchySyncService.SelectRecoveryReparentTarget(key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Acquire target lock", "오브젝트 잡기"))) TeamForgeHierarchySyncService.RequestRecoveryReparentLock(key, out message);
                    if (GUILayout.Button(T("Resubmit reviewed move", "옮긴 자리 다시 보내기")))
                    {
                        if (renderedReparents.TryGetValue(key, out var reviewed) && row.desired.Matches(reviewed.Desired))
                            TeamForgeHierarchySyncService.ResubmitRecoveryReparent(key, reviewed.SessionRevision, reviewed.HierarchyRevision,
                                reviewed.TransformRevision, out message);
                        else message = T("The preserved placement changed. Review the updated values before submitting.", "남아 있는 자리가 바뀌었어요. 바뀐 값을 보고 다시 보내 주세요.");
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button(T("Discard preserved move…", "남아 있는 자리 버리기…")) &&
                    ConfirmDiscard(paintedMoves.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoveryReparentRows,
                        T("Discard preserved move?", "남아 있는 자리를 버릴까요?"), T("This removes the placement from Session Recovery.", "이 창에 남아 있는 자리만 지워요.")))
                    TeamForgeHierarchySyncService.DiscardRecoveryReparent(key, out message);
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawHierarchySiblingRecovery()
        {
            paintedOrders.Begin(Event.current.type, GUIUtility.hotControl, LiveAuthority());
            EditorGUILayout.LabelField(T("Hierarchy sibling order", "오브젝트 순서"), EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(TeamForgeHierarchySyncService.SiblingRecoveryArchiveError))
                EditorGUILayout.HelpBox(TeamForgeHierarchySyncService.SiblingRecoveryArchiveError, MessageType.Warning);
            var rows = TeamForgeHierarchySyncService.RecoverySiblingRows();
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField(T("No preserved sibling moves.", "남아 있는 순서 변경이 없어요."));
                return;
            }

            EditorGUILayout.HelpBox(T("Compare the current and preserved order. Restore the shared order, select the exact child and acquire its lock before resubmitting.", "지금 순서와 남아 있는 순서를 비교하세요. 내가 바꾼 순서로 하려면 공유된 순서로 되돌리고, 그 오브젝트를 선택해 잡은 다음 다시 보내세요."), MessageType.Info);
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
                EditorGUILayout.LabelField(row.parentObjectId.Length == 0 ? T("Scene root", "Scene 맨 위") : T("Parent ", "부모 ") + row.parentObjectId, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(T("Moved child ", "옮긴 오브젝트 ") + row.objectId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField((row.needsReview ? T("Review required", "결정이 필요해요") : T("Awaiting Coordinator acceptance", "Session의 답을 기다리는 중")) +
                    T(" · Index ", " · 순서 ") + row.beforeIndex + " → " + row.desiredIndex);
                EditorGUILayout.LabelField(T("Preserved ordered children: ", "남아 있는 순서: ") + SiblingOrderLabel(row.desiredOrder), EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(hasShared ? T("Shared session revision ", "지금 공유된 것, Session revision ") + sessionRevision + ": " + SiblingOrderLabel(sharedOrder) :
                    T("Shared sibling order unavailable in the current Session.", "지금 Session에서는 공유된 순서를 알 수 없어요."), EditorStyles.wordWrappedLabel);
                if (hasShared && !sameGroupOrder)
                    EditorGUILayout.HelpBox(T("Shared order or membership changed after this draft. The original move remains available for manual reconciliation.", "그 뒤에 공유된 순서나 그룹에 든 오브젝트가 바뀌었어요. 남아 있는 순서를 보고 직접 옮겨 주세요."), MessageType.Warning);
                using (new EditorGUI.DisabledScope(!hasShared))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Restore shared order", "공유된 순서로 되돌리기"))) TeamForgeHierarchySyncService.RestoreSharedRecoverySiblingOrder(key, out message);
                    if (GUILayout.Button(T("Select child", "오브젝트 선택"))) TeamForgeHierarchySyncService.SelectRecoverySiblingTarget(key, out message);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Acquire child lock", "오브젝트 잡기"))) TeamForgeHierarchySyncService.RequestRecoverySiblingLock(key, out message);
                    using (new EditorGUI.DisabledScope(!sameGroupOrder))
                        if (GUILayout.Button(T("Resubmit reviewed order", "순서 다시 보내기")))
                        {
                            if (paintedOrders.CanResubmitOrder(index, row, revisions))
                                TeamForgeHierarchySyncService.ResubmitRecoverySibling(key, sessionRevision, shared.HierarchyRevision, out message);
                            else message = T("The preserved order changed. Review the updated group before submitting.", "남아 있는 순서가 바뀌었어요. 바뀐 그룹을 보고 다시 보내 주세요.");
                        }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button(T("Discard preserved order…", "남아 있는 순서 버리기…")) &&
                    ConfirmDiscard(paintedOrders.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoverySiblingRows,
                        T("Discard preserved order?", "남아 있는 순서를 버릴까요?"), T("This removes the order from Session Recovery.", "이 창에 남아 있는 순서만 지워요.")))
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

            EditorGUILayout.LabelField(T("Shared primitive deletions", "기본 도형 삭제"), EditorStyles.boldLabel);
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
                EditorGUILayout.LabelField(canReview ? T("Shared at revision ", "지금 공유된 것, revision ") + sessionRevision + " · " + shared.Name + " · " + Pose(shared.Transform) : reviewError,
                    EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!canReview))
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("Select primitive", "도형 선택"))) TeamForgeHierarchySyncService.SelectRecoveryPrimitiveDelete(row.Key, out message);
                    if (GUILayout.Button(T("Acquire lock", "잡기"))) TeamForgeHierarchySyncService.RequestRecoveryPrimitiveDeleteLock(row.Key, out message);
                    EditorGUILayout.EndHorizontal();
                    if (GUILayout.Button(T("Submit reviewed deletion…", "삭제 보내기…")))
                    {
                        if (!renderedPrimitiveDeletes.TryGetValue(row.Key, out var reviewed))
                            message = T("Review the current primitive before submitting the deletion.", "지금 도형을 보고 나서 삭제를 보내 주세요.");
                        else if (EditorUtility.DisplayDialog(T("Delete shared primitive?", "공유된 도형을 지울까요?"),
                            T("Delete " + shared.Name + " and its shared Colliders from the current Scene?", "지금 Scene에서 " + shared.Name + "와(과) 공유된 Collider를 지울까요?"), T("Delete", "지우기"), T("Keep", "그대로 두기")))
                            TeamForgeHierarchySyncService.ResubmitRecoveryPrimitiveDelete(row.Key, reviewed, out message);
                    }
                }
                if (row.CanDiscard)
                {
                    if (GUILayout.Button(T("Discard preserved deletion…", "남아 있는 삭제 버리기…")) &&
                        ConfirmDiscard(paintedDeletions.CanDiscard(index, row), index, row, TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes,
                            T("Discard preserved deletion?", "남아 있는 삭제를 버릴까요?"), T("Remove this deletion request from Session Recovery?", "이 창에 남아 있는 삭제 요청만 지울까요?")))
                        TeamForgeHierarchySyncService.DiscardRecoveryPrimitiveDelete(row.Key, out message);
                }
                else
                {
                    EditorGUILayout.LabelField(T("This deletion may already be submitted. Its recovery record stays until reconciliation.", "이 삭제는 이미 보냈을 수 있어요. 결과를 확인할 때까지 기록이 남아 있어요."),
                        EditorStyles.wordWrappedLabel);
                }
                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.Space();
        }

        private static string SiblingOrderLabel(TeamForgeSiblingRecoveryMember[] members)
        {
            if (members == null) return T("unavailable", "알 수 없음");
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
            T("Parent ", "부모 ") + (string.IsNullOrEmpty(parentId) ? T("Scene root", "Scene 맨 위") : parentId) + T(" · Sibling index ", " · 순서 ") + index + " · " + Pose(pose);

        // G9 preserves adjacent single-precision values in the rendered comparison.
        internal static string Pose(TeamForgeTransformState pose) => pose == null ? T("unavailable", "알 수 없음") :
            (pose.HasRectLayout ? "Anchored position " + pose.AnchoredPosition.ToString("G9") +
                " · Anchors " + pose.AnchorMin.ToString("G9") + " to " + pose.AnchorMax.ToString("G9") +
                " · Pivot " + pose.Pivot.ToString("G9") + " · Size delta " + pose.SizeDelta.ToString("G9")
                : T("Position ", "위치 ") + pose.LocalPosition.ToString("G9")) + T(" · Rotation ", " · 회전 ") + pose.LocalRotation.ToString("G9") +
            T(" · Scale ", " · 크기 ") + pose.LocalScale.ToString("G9");
    }
}
