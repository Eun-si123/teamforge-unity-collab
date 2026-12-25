using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        // Capture just one Realtime-managed, already saved ordinary root.
        // This witness cannot authorize structural edits or writes on return.
        internal static bool TryCaptureOwnedPlayRootPose(string runtime, string route,
            string connectionId, long connectionEpoch, out TeamForgeOwnedPlayPoseFence witness)
        {
            witness = null;
            if (!SnapshotReady || PendingByRequestId.Count != 0 ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Connected ||
                !TeamForgeConnectionService.OwnedHostConnectionDesired ||
                TeamForgeConnectionService.ConnectionId != connectionId)
                return false;

            var scene = SceneManager.GetActiveScene();
            const int maxRoots = 512;
            if (!scene.IsValid() || !scene.isLoaded || !scene.isDirty ||
                ChildCountOf(null, scene) is var rootCount && (rootCount == 0 || rootCount > maxRoots) || !TryGetSceneId(scene, out var sceneId))
                return false;

            TeamForgeOwnedPlayPoseFence candidate = null;
            foreach (var target in scene.GetRootGameObjects())
            {
                if (target == null || PrefabStageUtility.GetPrefabStage(target) != null ||
                    PrefabUtility.IsPartOfPrefabInstance(target) ||
                    !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var objectId) ||
                    !Authoritative.TryGet(sceneId, objectId, out var shared) ||
                    shared.Transform == null || shared.Transform.HasRectLayout ||
                    !string.IsNullOrEmpty(shared.ParentObjectId) || !string.IsNullOrEmpty(shared.PrimitiveTemplate))
                    continue;
                var pose = TeamForgeTransformState.Capture(target.transform);
                if (pose == null || pose.HasRectLayout || pose.ApproximatelyEquals(shared.Transform)) continue;
                if (candidate != null || NameOf(target) != shared.Name || SiblingIndexOf(target.transform) != shared.SiblingIndex ||
                    (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                     TeamForgeHierarchyState.TryGetActiveSelf(shared.ActiveState, out var active) && target.activeSelf != active) ||
                    (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && shared.ObjectSettingsDiffer(target)))
                    return false;
                if (!TeamForgeOwnedPlayPoseFence.TryCapture(runtime, route, sceneId, objectId, string.Empty,
                        connectionId, connectionEpoch, OwnedPlayPoseValues(pose), out var captured))
                    return false;
                candidate = captured;
            }
            witness = candidate;
            return witness != null;
        }

        private static float[] OwnedPlayPoseValues(TeamForgeTransformState pose) => new[]
        {
            pose.LocalPosition.x, pose.LocalPosition.y, pose.LocalPosition.z,
            pose.LocalRotation.x, pose.LocalRotation.y, pose.LocalRotation.z, pose.LocalRotation.w,
            pose.LocalScale.x, pose.LocalScale.y, pose.LocalScale.z,
        };
    }
}
