using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A Transform that the server confirms for an object whose Scene is not
    // open in this Editor (an additive Scene that was unloaded, or a Scene
    // closed for another one) has nothing to be written to. It used to be
    // dropped while its revision still counted as applied, so reopening the
    // Scene showed the saved pose, and a move made from there overwrote the
    // teammate's newer one. It is held here instead, only the newest per
    // object, and written into the Scene once it is opened again, after the
    // Scene's clean baseline is registered.
    public static partial class TeamForgeTransformSyncService
    {
        // One entry per Session object at most, so the server's object budget
        // bounds it. A new snapshot or connection replaces everything held.
        private static readonly Dictionary<string, DeferredAuthoritativeTransform> ClosedSceneTransforms =
            new Dictionary<string, DeferredAuthoritativeTransform>(StringComparer.Ordinal);

        internal static int ClosedSceneTransformCount => ClosedSceneTransforms.Count;

        internal static bool HasProtectedUnsavedReopenPose(string sceneId, string objectId) =>
            ProtectedConflictKeys.Contains(ObjectKey(sceneId, objectId)) &&
            RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId);

        private static bool HoldTransformForClosedScene(
            TransformAppliedMessage message,
            TeamForgeTransformState state)
        {
            if (IsSessionSceneLoaded(message.sceneId))
            {
                return false;
            }

            HoldAuthoritativeReopenTransform(message, state);
            return true;
        }

        private static void HoldAuthoritativeReopenTransform(
            TransformAppliedMessage message, TeamForgeTransformState state)
        {
            var objectKey = ObjectKey(message.sceneId, message.objectId);
            if (!ClosedSceneTransforms.TryGetValue(objectKey, out var held) ||
                held.Message.serverRevision <= message.serverRevision)
            {
                ClosedSceneTransforms[objectKey] = new DeferredAuthoritativeTransform(message, state.Clone(), false);
            }
        }

        private static bool IsSessionSceneLoaded(string sceneId)
        {
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                if (TryGetSceneIdOfScene(SceneManager.GetSceneAt(index), out var loadedSceneId) &&
                    loadedSceneId == sceneId)
                {
                    return true;
                }
            }
            return false;
        }

        // Earlier scene-open callbacks may already have dirtied the Scene.
        // Keep the snapshot-style conflict protection for those local poses.
        internal static void ApplyClosedSceneTransforms(Scene scene)
        {
            if (ClosedSceneTransforms.Count == 0 || PlayModeActive ||
                !TryGetSceneIdOfScene(scene, out var sceneId))
            {
                return;
            }

            var held = new List<DeferredAuthoritativeTransform>();
            foreach (var pair in ClosedSceneTransforms)
            {
                if (pair.Value.Message.sceneId == sceneId) held.Add(pair.Value);
            }
            if (held.Count == 0)
            {
                return;
            }
            held.Sort((left, right) =>
                left.Message.serverRevision.CompareTo(right.Message.serverRevision));

            var applied = 0;
            var dirtyScenes = scene.isDirty ? new HashSet<Scene> { scene } : null;
            foreach (var item in held)
            {
                var message = item.Message;
                var objectKey = ObjectKey(message.sceneId, message.objectId);
                ClosedSceneTransforms.Remove(objectKey);
                if (!LatestObjectRevisions.TryGetValue(objectKey, out var latest) ||
                    latest != message.serverRevision ||
                    ProtectedConflictKeys.Contains(objectKey))
                {
                    continue;
                }
                var handled = ReconcileAuthoritativeTransform(
                    message, item.State, dirtyScenes != null, dirtyScenes, out var reconciled);
                if (!handled && RecoverableTransformConflicts.IsUnsavedLocal(message.sceneId, message.objectId))
                {
                    if (ProtectedConflictKeys.Add(objectKey)) SnapshotConflictCount += 1;
                    var blockedTarget = TargetFor(message.sceneId, message.objectId);
                    if (blockedTarget != null)
                    {
                        using (FocusOn(blockedTarget)) _syncBlocked = true;
                    }
                }
                if (reconciled)
                {
                    applied += 1;
                }
            }

            TeamForgeDiagnostics.Info(
                $"Applied {applied} Transform change(s) confirmed while {scene.name} was closed.");
            RaiseChanged();
        }

        private static bool TryGetSceneIdOfScene(Scene scene, out string sceneId)
        {
            sceneId = string.Empty;
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path))
            {
                return false;
            }
            sceneId = AssetDatabase.AssetPathToGUID(scene.path);
            return !string.IsNullOrWhiteSpace(sceneId);
        }
    }
}
