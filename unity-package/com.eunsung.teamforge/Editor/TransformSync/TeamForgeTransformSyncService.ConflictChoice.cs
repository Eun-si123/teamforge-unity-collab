using System;
using System.Collections.Generic;
using UnityEditor;

namespace EunSung.TeamForge
{
    // A snapshot that meets an object whose Scene had unsaved local edits keeps
    // the local pose and holds the shared one instead of overwriting it. The
    // user settles that object here without reconnecting: take the shared
    // pose, or keep theirs and send it as an ordinary edit once they hold the
    // object's lock. Until then a remote move only replaces the held shared
    // pose, so neither choice is decided by whoever moves the object next.
    public static partial class TeamForgeTransformSyncService
    {
        private const string UnsavedLocalConflictChoice =
            "Select it and choose Use shared Transform or Keep my Transform in Window > TeamForge > Advanced.";

        public static bool ActiveSelectionCanUseSharedTransform =>
            TryGetConflictChoiceKey(Selection.activeGameObject, out var sceneId, out var objectId) &&
            (RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId) ||
             RecoverableTransformConflicts.IsKeepingLocal(sceneId, objectId));

        public static bool ActiveSelectionCanKeepLocalTransform =>
            TryGetConflictChoiceKey(Selection.activeGameObject, out var sceneId, out var objectId) &&
            RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId);

        public static bool UseSharedTransformForActiveSelection(out string message)
        {
            if (!TryGetConflictChoiceKey(Selection.activeGameObject, out var sceneId, out var objectId) ||
                !(RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId) ||
                  RecoverableTransformConflicts.IsKeepingLocal(sceneId, objectId)))
            {
                message = "The selected object has no unsaved local Transform to settle.";
                return false;
            }
            if (HasPendingTransformForObject(sceneId, objectId))
            {
                message = "Wait for this object's pending Transform result.";
                return false;
            }
            if (!RecoverableTransformConflicts.TryGetDeferredAuthoritativeTransform(sceneId, objectId, out var shared) ||
                !TryValidateApplied(shared, out var state, out _))
            {
                message = "The shared Transform is not available here; reconnect to receive it again.";
                return false;
            }

            var objectKey = ObjectKey(sceneId, objectId);
            var wasProtected = ProtectedConflictKeys.Remove(objectKey);
            RecoverableTransformConflicts.Remove(sceneId, objectId);
            if (!ApplyAuthoritativeTransform(shared, TeamForgeHierarchySyncService.SharedPoseFor(state, Selection.activeGameObject), false, null))
            {
                // The object no longer matches the shared state's identity or
                // parent, so it stays blocked like any other protected conflict.
                ProtectedConflictKeys.Add(objectKey);
                if (!wasProtected) SnapshotConflictCount += 1;
                message = "The shared Transform could not be applied; this object stays blocked until you reconnect.";
                RaiseChanged();
                return false;
            }

            ReleaseOwnedPlaySnapshotProtection(sceneId, objectId);
            if (wasProtected) SnapshotConflictCount = Math.Max(0, SnapshotConflictCount - 1);
            TrackAfterConflictChoice(false);
            message = "The shared Transform replaced your unsaved local one.";
            RaiseChanged();
            return true;
        }

        public static bool KeepLocalTransformForActiveSelection(out string message)
        {
            if (!TryGetConflictChoiceKey(Selection.activeGameObject, out var sceneId, out var objectId) ||
                !RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId))
            {
                message = "The selected object has no unsaved local Transform to keep.";
                return false;
            }
            if (Authority.Locks.TryGet(sceneId, objectId, out var owner) &&
                owner.ownerConnectionId != Authority.ConnectionId)
            {
                message = $"{owner.ownerDisplayName} holds this object's lock; keep yours once it is released.";
                return false;
            }

            RecoverableTransformConflicts.BeginKeepingLocal(sceneId, objectId);
            ReleaseOwnedPlaySnapshotProtection(sceneId, objectId);
            if (ProtectedConflictKeys.Remove(ObjectKey(sceneId, objectId)))
            {
                SnapshotConflictCount = Math.Max(0, SnapshotConflictCount - 1);
            }
            // Tracking starts from the local pose, so a lock refusal or a
            // foreign lock leaves the Scene as the user has it.
            TrackAfterConflictChoice(true);
            message = "Your Transform is kept; it is shared once this object's lock is granted.";
            RaiseChanged();
            return true;
        }

        private static void TrackAfterConflictChoice(bool requestImmediately)
        {
            // Settling the active object is not a selection change. Restarting
            // the other targets would release their locks and treat any moves
            // still waiting for a grant or send tick as already confirmed.
            var active = Selection.activeGameObject;
            if (SecondaryTargets.Count > 0 && active != null && Selection.gameObjects is { } selection)
            {
                var remaining = new HashSet<UnityEngine.GameObject>(selection);
                if (remaining.Remove(active) &&
                    SecondaryTargets.TrueForAll(target => target.Object != null && remaining.Remove(target.Object)) &&
                    UntrackedSelectionNotes.TrueForAll(note => note.Key != null && remaining.Remove(note.Key)) &&
                    remaining.Count == 0)
                {
                    using (FocusOn(PrimaryTarget)) BeginTrackingTarget(active, requestImmediately);
                    return;
                }
            }
            BeginTrackingSelection(requestImmediately);
        }

        // Called with the kept object in focus when its lock is granted: the
        // shared pose becomes the confirmed one, so the local pose is sent as
        // an edit over it.
        private static void MeasureKeptLocalTransformAgainstShared()
        {
            if (!RecoverableTransformConflicts.IsKeepingLocal(_selectedSceneId, _selectedObjectId))
            {
                return;
            }

            if (RecoverableTransformConflicts.TryGetDeferredAuthoritativeTransform(
                    _selectedSceneId,
                    _selectedObjectId,
                    out var shared) &&
                TryValidateApplied(shared, out var state, out _))
            {
                _lastConfirmedState = TeamForgeHierarchySyncService.SharedPoseFor(state, _selectedObject);
                _lastObservedState = _lastConfirmedState.Clone();
            }
            RecoverableTransformConflicts.Remove(_selectedSceneId, _selectedObjectId);
        }

        // What is put into another parent takes its pose along, and that is the shared one from
        // then on. If it is the one here, as after this user's own move, nothing is left to decide.
        private static void ObserveMovedConflict(TeamForgeHierarchyState state)
        {
            var (sceneId, objectId) = (state.SceneId, state.ObjectId);
            if (state.Transform == null ||
                !(RecoverableTransformConflicts.IsUnsavedLocal(sceneId, objectId) || RecoverableTransformConflicts.IsKeepingLocal(sceneId, objectId)) ||
                !RecoverableTransformConflicts.TryGetDeferredAuthoritativeTransform(sceneId, objectId, out var before) ||
                state.HierarchyRevision <= before.serverRevision ||
                (TeamForgeTransformState.TryFromMessage(before, out var pose, out _) && pose.ApproximatelyEquals(state.Transform))) return;
            if (TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) && target != null &&
                TeamForgeHierarchySyncService.SharedPoseFor(state, target) is { } shared && shared.ApproximatelyEquals(OwnPose(target, shared)))
            {
                RecoverableTransformConflicts.Remove(sceneId, objectId);
                ReleaseOwnedPlaySnapshotProtection(sceneId, objectId);
                if (ProtectedConflictKeys.Remove(ObjectKey(sceneId, objectId))) SnapshotConflictCount = Math.Max(0, SnapshotConflictCount - 1);
                return;
            }
            RecoverableTransformConflicts.DeferAuthoritativeTransform(new TransformAppliedMessage
            {
                type = before.type, protocolVersion = before.protocolVersion, requestId = before.requestId,
                operationId = before.operationId, userId = before.userId, sceneId = sceneId, objectId = objectId,
                baseRevision = state.HierarchyRevision - 1, serverRevision = state.HierarchyRevision, serverTimestampUnixMs = before.serverTimestampUnixMs,
                localPosition = state.Transform.PositionDto(), localRotation = state.Transform.RotationDto(), localScale = state.Transform.ScaleDto(),
                hasRectLayout = state.Transform.HasRectLayout, rectLayout = state.Transform.HasRectLayout ? state.Transform.RectLayoutDto() : null,
            });
        }

        private static bool TryGetConflictChoiceKey(
            UnityEngine.GameObject selected,
            out string sceneId,
            out string objectId)
        {
            sceneId = string.Empty;
            objectId = string.Empty;
            if (selected == null)
            {
                return false;
            }

            var resolution = ResolveTransformSelectionIdentity(selected);
            // ProtectedConflict is the reason we are here. A different
            // rejection may still carry IDs, but cannot start safe tracking.
            if (!resolution.CanTrack &&
                resolution.Rejection != TeamForgeTransformSelectionRejection.ProtectedConflict)
            {
                return false;
            }
            sceneId = resolution.SceneId;
            objectId = resolution.ObjectId;
            return !string.IsNullOrEmpty(sceneId) && !string.IsNullOrEmpty(objectId);
        }
    }
}
