using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // An animation preview is not an edit, and a teammate's change of what it
    // shows waits until it ends (#1143). Other objects are shared as always.
    public static partial class TeamForgeHierarchySyncService
    {
        // Its state, cleared as one.
        private static class Previewed
        {
            // Objects a teammate changed during the preview, with the row that both
            // had before. Null for one of a Session that was joined meanwhile.
            internal static readonly Dictionary<string, TeamForgeHierarchyState> Before =
                new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            internal static bool SeedWaits;
        }

        private static void HoldForPreview(string key)
        {
            if (Previewed.Before.ContainsKey(key)) return;
            var known = _receivedSnapshot ? Authoritative.TryPeekByKey(key, out var row) : LastShared.Rows.TryGetValue(key, out row);
            Previewed.Before[key] = known ? row.Clone() : null;
        }

        // The pose this object has apart from a preview.
        private static TeamForgeTransformState OwnPose(GameObject target, TeamForgeHierarchyState shared) =>
            shared?.Transform != null && TeamForgeAnimationPreview.DrivesPose(target)
                ? shared.Transform.Clone() : TeamForgeTransformState.Capture(target.transform);

        internal static TeamForgeTransformState SharedPoseOf(string sceneId, string objectId) =>
            Authoritative.TryPeekByKey(Key(sceneId, objectId), out var row)
                ? SharedPoseFor(row, TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) ? target : null) : null;

        // An object gets a UI layout along with its first UI Component. Until someone changes
        // that, it is the one that Unity gives it.
        internal static TeamForgeTransformState SharedPoseFor(TeamForgeHierarchyState row, GameObject target) => SharedPoseFor(row.Transform, target);

        internal static TeamForgeTransformState SharedPoseFor(TeamForgeTransformState shared, GameObject target) =>
            target != null && target.transform is RectTransform && shared?.HasRectLayout == false && TeamForgeConnectionService.RectTransformLayoutAvailable
                ? shared.WithNewLayout() : shared?.Clone();

        internal static bool HoldsPoseForPreview(string sceneId, string objectId) => Previewed.Before.ContainsKey(Key(sceneId, objectId)) &&
            TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) && TeamForgeAnimationPreview.DrivesPose(target);

        // A Scene shared for the first time would have the preview in it.
        private static bool SeedWaitsForPreview(string sceneName)
        {
            if (!TeamForgeAnimationPreview.IsOn) return false;
            if (!Previewed.SeedWaits)
                TeamForgeTeammateNews.Tell($"Scene '{sceneName}' is shared once the Animation or Timeline preview is off. Turn off Preview in that window.",
                    $"Animation이나 Timeline 미리보기가 꺼지면 Scene '{sceneName}'을(를) 공유해요. 그 창에서 Preview를 꺼 주세요.");
            Previewed.SeedWaits = true;
            SetStatus($"Waiting for the Animation or Timeline preview to end before sharing '{sceneName}'.",
                $"Animation이나 Timeline 미리보기가 꺼지면 Scene '{sceneName}'을(를) 공유해요.");
            return true;
        }

        // Unity put the values from before the preview back. Where they are the
        // last ones both sides had, the teammate's are newer.
        internal static void EndAnimationPreview()
        {
            var held = new List<KeyValuePair<string, TeamForgeHierarchyState>>(Previewed.Before);
            Previewed.Before.Clear();
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                    foreach (var pair in held)
                        if ((Authoritative.TryPeekByKey(pair.Key, out var row) || LastShared.Rows.TryGetValue(pair.Key, out row)) &&
                            TryFindLoadedScene(row.SceneId, out var scene) &&
                            TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) && target != null && target.scene == scene)
                            ShowSharedAfterPreview(pair.Value, row, target);
            }
            finally { _suppressLocalChanges = false; }
            // An edit that waited goes out now.
            if (_wasConnected && !_recoveryBlocked) _scanScheduled = true;
            if (!Previewed.SeedWaits) return;
            Previewed.SeedWaits = false;
            TrySeedMissingCleanScenes();
        }

        private static void ShowSharedAfterPreview(TeamForgeHierarchyState before, TeamForgeHierarchyState row, GameObject target)
        {
            if (TeamForgeHierarchyState.TryGetActiveSelf(row.ActiveState, out var active) && target.activeSelf != active &&
                (before == null || before.ActiveState == TeamForgeHierarchyState.ActiveStateOf(target)))
            {
                Undo.ClearUndo(target);
                target.SetActive(active);
                RecordPrefabOverride(target, target);
                EditorSceneManager.MarkSceneDirty(target.scene);
            }
            ApplySharedValuesOver(before, row, target, true, false);
            var pose = TeamForgeTransformState.Capture(target.transform);
            if (row.Transform == null || pose == null || pose.ApproximatelyEquals(row.Transform) ||
                (before?.Transform != null && !pose.ApproximatelyEquals(before.Transform)) ||
                !TeamForgeTransformState.ApplyRemote(target, row.Transform)) return;
            TeamForgeTransformSyncService.ConfirmHierarchyRecoveryTransform(row.SceneId, row.ObjectId, row.Transform);
        }
    }
}
