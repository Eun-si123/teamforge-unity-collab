using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    internal sealed class TeamForgeColliderSyncWindow : EditorWindow
    {
        private string _message = string.Empty;
        private Vector2 _scroll;
        private TeamForgeColliderSyncService.RecoveryReview _review;

        private bool Reviewed(TeamForgeColliderSyncService.RecoveryReview shown)
        {
            if (shown?.Current() == true) { _message = string.Empty; return true; }
            _message = "The Collider recovery inbox changed. Review the updated entries and try again.";
            Repaint();
            return false;
        }

        [MenuItem("Window/TeamForge/Collider Collaboration")]
        private static void Open() { GetWindow<TeamForgeColliderSyncWindow>("Collider Collaboration"); }
        private void OnEnable()
        {
            minSize = new Vector2(410, 360);
            TeamForgeColliderSyncService.Changed += Repaint;
            TeamForgeConnectionService.Changed += Repaint;
        }
        private void OnDisable()
        {
            _review = null;
            TeamForgeColliderSyncService.Changed -= Repaint;
            TeamForgeConnectionService.Changed -= Repaint;
        }
        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("Collider collaboration", EditorStyles.boldLabel);
            if (TeamForgeColliderSyncService.SharesWithOtherComponents)
            {
                EditorGUILayout.HelpBox("Every Collider in every Scene is shared with the other Components, with all its Inspector fields. There is nothing to do here.", MessageType.Info);
                if (TeamForgeColliderSyncService.RecoveryCount + TeamForgeColliderSyncService.StructureRecoveryCount == 0)
                {
                    EditorGUILayout.EndScrollView();
                    return;
                }
            }
            EditorGUILayout.LabelField("Saved, non-Prefab Scenes · Box, Sphere and Capsule Colliders", EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField("Shared: Is Trigger, Center, Size / Radius / Height / Direction. Other Inspector fields remain local.", EditorStyles.wordWrappedLabel);
            var enabled = EditorGUILayout.Toggle("Enable when connecting", TeamForgeConnectionService.ComponentPropertySyncOptIn);
            if (enabled != TeamForgeConnectionService.ComponentPropertySyncOptIn &&
                !TeamForgeConnectionService.TrySetComponentPropertySyncOptIn(enabled, out _message)) Repaint();
            var structureEnabled = EditorGUILayout.Toggle("Enable shared add/remove", TeamForgeConnectionService.ComponentStructureSyncOptIn);
            if (structureEnabled != TeamForgeConnectionService.ComponentStructureSyncOptIn &&
                !TeamForgeConnectionService.TrySetComponentStructureSyncOptIn(structureEnabled, out _message)) Repaint();
            var primitiveEnabled = EditorGUILayout.Toggle("Enable shared Cube, Sphere, Capsule and Cylinder", TeamForgeConnectionService.PrimitiveTemplateSyncOptIn);
            if (primitiveEnabled != TeamForgeConnectionService.PrimitiveTemplateSyncOptIn &&
                !TeamForgeConnectionService.TrySetPrimitiveTemplateSyncOptIn(primitiveEnabled, out _message)) Repaint();
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Connection", TeamForgeConnectionService.State.ToString());
            if (TeamForgeConnectionService.DurableSessionRecoveryAvailable)
                EditorGUILayout.LabelField("Coordinator storage", "Durable Session");
            EditorGUILayout.LabelField("Collider compatibility", TeamForgeConnectionService.ComponentPropertySyncAvailable ? "Negotiated" : "Unavailable");
            EditorGUILayout.LabelField("Component add/remove", TeamForgeConnectionService.ComponentStructureSyncAvailable ? "Negotiated" : "Unavailable");
            EditorGUILayout.LabelField("Shared primitives", TeamForgeConnectionService.PrimitiveTemplateSyncAvailable ? "Negotiated" : "Unavailable");
            EditorGUILayout.HelpBox(TeamForgeColliderSyncService.Status, MessageType.Info);
            using (new EditorGUI.DisabledScope(!TeamForgeConnectionService.ComponentPropertySyncAvailable || TeamForgeColliderSyncService.Pending ||
                TeamForgeColliderSyncService.SharesWithOtherComponents))
                if (GUILayout.Button(TeamForgeColliderSyncService.Ready ? "Refresh shared Scene" : "Join active Scene / reconnect"))
                    TeamForgeColliderSyncService.JoinActiveScene(out _message);
            EditorGUILayout.LabelField("Server acceptance and Editor application", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(TeamForgeColliderSyncService.EditorApplyStatus, EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField(TeamForgeColliderSyncService.ReportStatus, EditorStyles.wordWrappedLabel);
            var scene = SceneManager.GetActiveScene();
            EditorGUILayout.LabelField("Disk", scene.IsValid() && scene.isDirty ? "Unsaved local Scene changes" : "Scene currently saved locally");
            EditorGUILayout.LabelField("Saving in this Editor does not confirm that another Editor saved its Scene.", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space();
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.CanUndo))
                if (GUILayout.Button("Undo my shared edit")) TeamForgeColliderSyncService.UndoOwnEdit();
            using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.CanRedo))
                if (GUILayout.Button("Redo my shared edit")) TeamForgeColliderSyncService.RedoOwnEdit();
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField("Undo submits a conditional inverse. A newer change to that property is preserved.", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Shared Components · " + TeamForgeColliderSyncService.CatalogRows().Count, EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.StructureReady || TeamForgeColliderSyncService.Pending))
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Add shared BoxCollider"))
                    TeamForgeColliderSyncService.AddColliderToSelection("UnityEngine.BoxCollider", out _message);
                if (GUILayout.Button("Add shared SphereCollider"))
                    TeamForgeColliderSyncService.AddColliderToSelection("UnityEngine.SphereCollider", out _message);
                if (GUILayout.Button("Add shared CapsuleCollider"))
                    TeamForgeColliderSyncService.AddColliderToSelection(TeamForgeColliderContract.Capsule, out _message);
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.LabelField("Select a GameObject and acquire its lock. Native Inspector additions remain local; shared controls wait for server approval.", EditorStyles.wordWrappedMiniLabel);
            foreach (var component in TeamForgeColliderSyncService.CatalogRows())
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(component.typeName, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(component.componentId, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Select Component") && TeamForgeColliderComponentBindings.TryResolve(
                    component.sceneId, component.objectId, component.componentId, component.typeName, out var target, out _message))
                    Selection.activeGameObject = target.gameObject;
                using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.StructureReady || TeamForgeColliderSyncService.Pending))
                    if (GUILayout.Button("Remove shared Component")) TeamForgeColliderSyncService.RemoveCollider(component, out _message);
                EditorGUILayout.EndHorizontal(); EditorGUILayout.EndVertical();
            }
            _review = TeamForgeColliderSyncService.RecoveryReview.Paint(_review, Event.current.type, GUIUtility.hotControl);
            var shown = _review;
            if (TeamForgeColliderSyncService.StructureRecoveryCount > 0)
            {
                EditorGUILayout.HelpBox("Unconfirmed Component intents require review against the current shared Scene. Recovered inverses retain their original server preconditions. Inspector additions keep their exact local target and reserved ID. Other new additions receive a fresh ID.", MessageType.Warning);
                EditorGUILayout.LabelField(TeamForgeColliderSyncService.StructureRecoverySummary(), EditorStyles.wordWrappedLabel);
                using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.StructureReady || TeamForgeColliderSyncService.Pending))
                    if (GUILayout.Button("Resubmit next reviewed Component intent") && Reviewed(shown))
                        TeamForgeColliderSyncService.ResubmitStructureRecovery(out _message);
            }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Recovery inbox · " + TeamForgeColliderSyncService.RecoveryCount, EditorStyles.boldLabel);
            if (TeamForgeColliderSyncService.RecoveryCount > 0 || TeamForgeColliderSyncService.StructureRecoveryCount > 0)
            {
                EditorGUILayout.HelpBox("Local edits awaiting review are kept in this project's Library folder. Select the intended GameObject and acquire its lock before resubmitting. A rejected edit never calls global Unity Undo.", MessageType.Warning);
                foreach (var row in TeamForgeColliderSyncService.RecoveryRows())
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.LabelField(row.TypeName + " · " + row.Path, EditorStyles.wordWrappedLabel);
                    EditorGUILayout.LabelField(row.ComponentId, EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField("Local: " + TeamForgeColliderSyncService.ValueText(row) +
                        "    Shared: " + TeamForgeColliderSyncService.SharedValueText(row), EditorStyles.wordWrappedLabel);
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Select target")) TeamForgeColliderSyncService.SelectRecoveryTarget(row);
                    using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.Ready || TeamForgeColliderSyncService.Pending))
                        if (GUILayout.Button("Resubmit this value") && Reviewed(shown))
                            TeamForgeColliderSyncService.ResubmitRecovery(row.Key);
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.EndVertical();
                }
                EditorGUILayout.BeginHorizontal();
                using (new EditorGUI.DisabledScope(!TeamForgeColliderSyncService.Ready || TeamForgeColliderSyncService.Pending))
                    if (GUILayout.Button("Resubmit next local value") && Reviewed(shown))
                        TeamForgeColliderSyncService.ResubmitRecovery();
                if (GUILayout.Button("Export local values"))
                {
                    var path = EditorUtility.SaveFilePanel("Export Collider recovery values", "", "teamforge-collider-recovery.json", "json");
                    if (!string.IsNullOrEmpty(path)) TeamForgeColliderSyncService.ExportRecovery(path, out _message);
                }
                EditorGUILayout.EndHorizontal();
                if (GUILayout.Button("Discard recovery inbox…") && Reviewed(shown) &&
                    EditorUtility.DisplayDialog("Discard local Collider recovery?",
                        "This removes preserved Collider values and Component intents. Current Scene values and shared server values remain.",
                        "Discard", "Keep") && Reviewed(shown))
                    TeamForgeColliderSyncService.DiscardRecovery();
            }
            if (GUILayout.Button("Leave Collider Scene…"))
                TeamForgeColliderSyncService.LeaveScene(false, out _message);
            if (!string.IsNullOrEmpty(_message)) EditorGUILayout.HelpBox(_message, MessageType.Warning);
            EditorGUILayout.EndScrollView();
        }
    }
}
