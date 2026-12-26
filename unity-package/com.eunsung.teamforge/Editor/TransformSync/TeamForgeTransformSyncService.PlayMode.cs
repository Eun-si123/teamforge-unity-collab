using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Play Mode runs on throwaway copies of the open Scenes, and Unity puts the
    // Editor Scenes back when it ends. A Transform that the server confirms in
    // the meantime (a teammate's edit, or the snapshot sent when the
    // connection resumes after Play Mode's domain reload) would land on those
    // copies, or on nothing, and be lost while its revision still counts as
    // applied. It is held here instead, only the newest per object, and
    // written into the Editor Scene once Edit Mode is back. Revisions,
    // receipts and recovery records advance on arrival as before; only the
    // Scene write waits.
    public static partial class TeamForgeTransformSyncService
    {
        private readonly struct DeferredAuthoritativeTransform
        {
            internal DeferredAuthoritativeTransform(
                TransformAppliedMessage message,
                TeamForgeTransformState state,
                bool protectInitiallyDirtyScene)
            {
                Message = message;
                State = state;
                ProtectInitiallyDirtyScene = protectInitiallyDirtyScene;
            }

            internal TransformAppliedMessage Message { get; }
            internal TeamForgeTransformState State { get; }
            internal bool ProtectInitiallyDirtyScene { get; }
        }

        // One entry per Session object at most, so the server's object budget
        // bounds it. A new snapshot or connection replaces everything held.
        private static readonly Dictionary<string, DeferredAuthoritativeTransform> PlayModeDeferredTransforms =
            new Dictionary<string, DeferredAuthoritativeTransform>(StringComparer.Ordinal);

        // Tests stand in for Unity's Play Mode flag, which EditMode tests cannot enter.
        internal static Func<bool> PlayModeOverrideForTests;

        internal static int PlayModeDeferredTransformCount => PlayModeDeferredTransforms.Count;

        private static bool PlayModeActive =>
            PlayModeOverrideForTests?.Invoke() ?? EditorApplication.isPlayingOrWillChangePlaymode;

        private static bool ApplyOrDeferAuthoritativeTransform(
            TransformAppliedMessage message,
            TeamForgeTransformState state,
            bool fromSnapshot,
            HashSet<Scene> initiallyDirtyScenes)
        {
            if (!PlayModeActive)
            {
                // Written once the animation preview of this object ends.
                if (TeamForgeHierarchySyncService.HoldsPoseForPreview(message.sceneId, message.objectId)) return true;
                return ApplyAuthoritativeTransform(message, state, fromSnapshot, initiallyDirtyScenes);
            }

            var objectKey = ObjectKey(message.sceneId, message.objectId);
            if (!PlayModeDeferredTransforms.TryGetValue(objectKey, out var held) ||
                held.Message.serverRevision <= message.serverRevision)
            {
                // A newer live pose replaces the value, not the pending
                // snapshot's check for unsaved work in the restored Scene.
                PlayModeDeferredTransforms[objectKey] = new DeferredAuthoritativeTransform(
                    message, state.Clone(), fromSnapshot || held.ProtectInitiallyDirtyScene);
            }
            return true;
        }

        private static void OnTransformPlayModeStateChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode && _wasConnected && _recoverySnapshotReady) QueueMoves(true);
            if (change == PlayModeStateChange.EnteredEditMode)
            {
                ApplyPlayModeDeferredTransforms();
            }
            OnSelectionChanged();
        }

        internal static void ApplyPlayModeDeferredTransforms()
        {
            if (PlayModeDeferredTransforms.Count == 0 || PlayModeActive)
            {
                return;
            }

            var held = new List<DeferredAuthoritativeTransform>(PlayModeDeferredTransforms.Values);
            PlayModeDeferredTransforms.Clear();
            held.Sort((left, right) =>
                left.Message.serverRevision.CompareTo(right.Message.serverRevision));

            // Freeze this before any live-only row dirties the same Scene.
            var dirtyScenes = held.Exists(row => row.ProtectInitiallyDirtyScene) ? CaptureDirtyScenes() : null;
            var applied = 0;
            foreach (var item in held)
            {
                var message = item.Message;
                var objectKey = ObjectKey(message.sceneId, message.objectId);
                if (RecoverableTransformConflicts.IsKeepingLocal(message.sceneId, message.objectId))
                {
                    RecoverableTransformConflicts.DeferAuthoritativeTransform(message);
                    continue;
                }
                if (!LatestObjectRevisions.TryGetValue(objectKey, out var latest) ||
                    latest != message.serverRevision ||
                    ProtectedConflictKeys.Contains(objectKey))
                {
                    continue;
                }

                // A Scene can reopen before return to Edit Mode. Hand live-only
                // receipts to its Hierarchy preflight, but preserve a snapshot's
                // frozen dirty check: a later callback can save before Update.
                if (!item.ProtectInitiallyDirtyScene &&
                    TeamForgeHierarchySyncService.IsAwaitingReopenTransform(message.sceneId))
                {
                    HoldAuthoritativeReopenTransform(message, item.State);
                    continue;
                }
                if (ReconcileAuthoritativeTransform(
                    message, item.State, item.ProtectInitiallyDirtyScene, dirtyScenes, out var reconciled))
                {
                    if (reconciled) applied += 1;
                    continue;
                }
                if (!item.ProtectInitiallyDirtyScene)
                {
                    continue;
                }

                ProtectedConflictKeys.Add(objectKey);
                SnapshotConflictCount += 1;
                var blockedTarget = TargetFor(message.sceneId, message.objectId);
                if (blockedTarget != null)
                {
                    using (FocusOn(blockedTarget)) _syncBlocked = true;
                }
            }

            TeamForgeDiagnostics.Info(
                $"Applied {applied} Transform change(s) confirmed while the Editor was in Play Mode.");
            RaiseChanged();
        }
    }
}
