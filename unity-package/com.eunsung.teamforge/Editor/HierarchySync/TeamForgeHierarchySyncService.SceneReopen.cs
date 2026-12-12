using System;
using System.Collections.Generic;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A Session Scene that is not open in this Editor (an additive Scene that
    // was unloaded, or a Scene closed for another one) still belongs to the
    // shared Hierarchy. Its objects stay in the authoritative model and the
    // changes teammates make to it are recorded there, but nothing is written
    // to it until it is open. When it is opened again, its file can be older
    // than the shared state (it was closed before those changes, or closed
    // without saving ones that had been applied), so it is brought up to the
    // shared state before the next local scan. Otherwise that scan would read
    // the old names, parents and order as local edits and publish them over
    // the teammates' newer work.
    public static partial class TeamForgeHierarchySyncService
    {
        private static readonly HashSet<string> ReopenedSceneIds = new HashSet<string>(StringComparer.Ordinal);

        // Set only while a reopened Scene read from disk is brought up to the
        // shared state: its differences are stale file contents, not local
        // edits, so they are not archived as rename or reparent drafts.
        private static bool _reconcilingCleanReopenedScene;

        internal static int ReopenedScenesAwaitingReconcile => ReopenedSceneIds.Count;

        // Whether the deferred Hierarchy update owns this reopen boundary.
        // This uses Scene membership rather than sceneOpened subscriber order.
        internal static bool CoordinatesReopenTransform(Scene scene) =>
            _wasConnected && _receivedSnapshot && !_recoveryBlocked &&
            TryGetSceneId(scene, out var sceneId) && AuthoritativeSceneIds.Contains(sceneId);

        internal static bool IsAwaitingReopenTransform(string sceneId) =>
            _wasConnected && _receivedSnapshot && ReopenedSceneIds.Contains(sceneId);

        private static bool IsSessionSceneClosed(string sceneId) =>
            AuthoritativeSceneIds.Contains(sceneId) && !TryFindLoadedScene(sceneId, out _);

        private static void NoteReopenedScene(string sceneId)
        {
            ReopenedSceneIds.Add(sceneId);
        }

        // Runs from Update, after every sceneOpened callback (the Transform
        // baseline registration included) and before the local scan.
        private static bool ReconcileReopenedScenes()
        {
            if (ReopenedSceneIds.Count == 0) return true;
            var sceneIds = new List<string>(ReopenedSceneIds);
            foreach (var sceneId in sceneIds)
            {
                if (!TryFindLoadedScene(sceneId, out var scene) || !AuthoritativeSceneIds.Contains(sceneId))
                {
                    ReopenedSceneIds.Remove(sceneId);
                    continue;
                }
                if (!ReconcileReopenedScene(scene, sceneId, out var error))
                {
                    PauseHierarchyRecovery($"Reopened Scene '{scene.name}' could not be brought up to the shared Hierarchy: {error}");
                    TeamForgeDiagnostics.Warning($"Reopened Scene '{scene.name}' was not reconciled: {error}");
                    RaiseChanged();
                    // Continue holding new Transform receipts for this Scene
                    // until its reopen outcome is resolved or the session resets.
                    return false;
                }
                ReopenedSceneIds.Remove(sceneId);
            }
            return true;
        }

        // A closed-Scene delete can already have cleared the Transform receipt
        // and a reparent can already have replaced its baseline parent. Neither
        // guarantees there is a protected-pose key for an edit made on reopen.
        // Check the entire batch before consuming a single tombstone.
        private static bool CanReplayReopenedPlacement(
            string sceneId, bool wasDirty, List<KeyValuePair<string, string>> deleted,
            List<TeamForgeHierarchyState> states, out string error)
        {
            foreach (var row in deleted)
            {
                if (!wasDirty && !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(sceneId, row.Value))
                    continue;
                error = "A shared deletion could remove unsaved work in the reopened Scene.";
                return false;
            }
            foreach (var state in states)
            {
                if (!wasDirty && !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(sceneId, state.ObjectId))
                    continue;
                if (!TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) || target == null)
                    continue; // A not-yet-created object has no existing local pose.
                var parent = target.transform.parent;
                if (parent == null ? string.IsNullOrEmpty(state.ParentObjectId) :
                    TeamForgeObjectIdentity.TryGetCanonicalObjectId(parent.gameObject, null, out var parentId) &&
                    parentId == state.ParentObjectId) continue;
                error = "A shared parent change could move unsaved work in the reopened Scene.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool ReconcileReopenedScene(Scene scene, string sceneId, out string error)
        {
            var wasDirty = scene.isDirty;
            var deleted = new List<KeyValuePair<string, string>>();
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    if (TeamForgeObjectIdentity.TryGetCanonicalObjectId(transform.gameObject, null, out var objectId) &&
                        Authoritative.IsTombstoned(sceneId, objectId))
                        deleted.Add(new KeyValuePair<string, string>(sceneId, objectId));
                }
            }

            var states = Authoritative.SceneSnapshot(sceneId);
            if (!CanReplayReopenedPlacement(sceneId, wasDirty, deleted, states, out error)) return false;
            // Let all sceneOpened callbacks finish before either path writes.
            // A remotely replayed pose must not look like a local edit below.
            TeamForgeTransformSyncService.ApplyClosedSceneTransforms(scene);
            if (wasDirty)
            {
                foreach (var state in states)
                {
                    if (TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(sceneId, state.ObjectId) ||
                        !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) || target == null)
                        continue;
                    var local = TeamForgeTransformState.Capture(target.transform);
                    if (local != null && local.ApproximatelyEquals(state.Transform ?? new TeamForgeTransformState()))
                        continue;
                    error = "A shared pose could overwrite unsaved work in the reopened Scene.";
                    return false;
                }
            }
            var destroyedIds = new List<string>();
            _reconcilingCleanReopenedScene = !wasDirty;
            try
            {
                _suppressLocalChanges = true;
                try
                {
                    using (TeamForgeRemoteApplyScope.Enter())
                    {
                        if (!TryDestroyDeletedObjects(deleted,
                                "A shared deletion names an object that is now in another Scene.",
                                out destroyedIds, out error)) return false;
                    }
                }
                finally
                {
                    _suppressLocalChanges = false;
                }
                foreach (var objectId in destroyedIds) TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(objectId);
                if (!ApplyAuthoritativeSnapshot(states, Array.Empty<TeamForgeHierarchyTombstoneRecord>(), false, out error, reopenedScene: true))
                    return false;
            }
            finally
            {
                _reconcilingCleanReopenedScene = false;
            }

            foreach (var state in states)
            {
                if (TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target))
                    LocalObjectByKey[Key(sceneId, state.ObjectId)] = target;
            }
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(states, sceneId, destroyedIds);
            if (!wasDirty && scene.isDirty)
            {
                TeamForgeDiagnostics.Info(
                    $"Brought '{scene.name}' up to the shared Hierarchy after it was reopened ({destroyedIds.Count} shared deletion(s) applied).");
                SetStatus($"'{scene.name}' was updated to the shared Hierarchy after reopening.");
            }
            error = string.Empty;
            return true;
        }
    }
}
