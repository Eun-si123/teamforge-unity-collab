using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Joining a Session: its objects against those of the open Scenes (#1143).
    public static partial class TeamForgeHierarchySyncService
    {
        internal static bool PrepareInitialSnapshot(
            List<TeamForgeHierarchyState> states,
            TeamForgeHierarchyTombstoneRecord[] tombstones,
            IEnumerable<string> authoritativeSceneIds,
            out string error,
            out TeamForgeHierarchyState protectedPlayRow)
        {
            protectedPlayRow = null;
            // Deleting from a Scene without unsaved changes leaves nothing of this Editor's in it.
            var edited = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!TryGetSceneId(scene, out var sceneId)) continue;
                if (TeamForgeSceneEdits.CanBeIn(scene)) edited.Add(sceneId);
                if (!LastShared.SceneIds.Contains(sceneId)) TakeBackRetired(scene, sceneId, states, tombstones);
            }
            // A server tombstone is authoritative even if this Editor was offline long enough to
            // dirty the stale local object. Apply only tombstone deletes before the dirty-scene
            // safety gate; live objects are still protected from silent overwrite below.
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    MoveOutOfDeleted(tombstones, states);
                    if (!TryApplyAuthoritativeTombstones(tombstones, out error))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                _suppressLocalChanges = false;
            }
            TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
            var witness = TeamForgeOwnedPlayReturn.TakeForFirstHierarchy(TeamForgeConnectionService.ConnectionId);
            return CanApplyInitialSnapshot(states, tombstones, authoritativeSceneIds, edited, witness, out protectedPlayRow, out error);
        }

        // Opened again without saving, so its objects are those of before.
        private static void TakeBackRetired(Scene scene, string sceneId, List<TeamForgeHierarchyState> states, TeamForgeHierarchyTombstoneRecord[] tombstones)
        {
            var shared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var state in states)
                if (state.SceneId == sceneId) shared.Add(state.ObjectId);
            foreach (var tombstone in tombstones)
                if (tombstone.sceneId == sceneId) shared.Add(tombstone.objectId);
            if (shared.Count == 0) return;
            foreach (var target in ObjectsIn(scene)) TeamForgeHierarchyIdentityRegistry.TakeBackRetired(target, shared);
        }

        private static bool CanApplyInitialSnapshot(
            List<TeamForgeHierarchyState> states,
            TeamForgeHierarchyTombstoneRecord[] tombstones,
            IEnumerable<string> authoritativeSceneIds,
            HashSet<string> edited,
            (TeamForgeOwnedPlayPoseFence fence, string runtime, string route) witness,
            out TeamForgeHierarchyState protectedPlayRow, out string error)
        {
            protectedPlayRow = null;
            LastShared.Plan = new RejoinPlan();
            var scenes = new HashSet<string>(authoritativeSceneIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            foreach (var state in states) scenes.Add(state.SceneId);
            foreach (var tombstone in tombstones) scenes.Add(tombstone.sceneId);
            HashSet<string> definedTags = null;
            foreach (var sceneId in scenes)
            {
                if (!TryFindLoadedScene(sceneId, out var scene))
                {
                    continue;
                }
                // A pose Play Mode left has a check of its own.
                var rejoins = witness.fence == null && LastShared.SceneIds.Contains(sceneId);
                var priorPlayRow = protectedPlayRow;
                if (!rejoins && edited.Contains(sceneId) && !DirtySceneHierarchyMatchesAuthoritative(scene, sceneId, states, witness, ref protectedPlayRow, out error))
                {
                    // More changed meanwhile than that pose, so all of it is merged.
                    if (!LastShared.SceneIds.Contains(sceneId)) return false;
                    protectedPlayRow = priorPlayRow;
                    rejoins = true;
                }
                if (rejoins && !TryPlanRejoin(scene, sceneId, states, out error)) return false;

                var authoritativeIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var state in states)
                {
                    if (state.SceneId != sceneId) continue;
                    authoritativeIds.Add(state.ObjectId);
                    if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && state.TracksObjectSettings)
                    {
                        definedTags ??= TeamForgeHierarchyState.DefinedTags();
                        // Only query Unity again for a Tag that is new here, not for every object.
                        if (definedTags.Add(state.Tag) && !state.CanApplyObjectSettings(out error)) return false;
                    }
                }
                if (rejoins) continue;
                foreach (var tombstone in tombstones)
                {
                    if (tombstone.sceneId == sceneId) authoritativeIds.Add(tombstone.objectId);
                }

                foreach (var target in ObjectsIn(scene))
                {
                    if (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var logicalId) &&
                        authoritativeIds.Contains(logicalId))
                    {
                        continue;
                    }
                    if (TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var globalObjectId) &&
                        authoritativeIds.Remove(globalObjectId))
                    {
                        continue;
                    }

                    // The Prefab got it during this Session, and the instance is about to be renewed.
                    if (IsNewInAsset(target) && TeamForgeNewAssets.IsChangedInSession(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(
                            PrefabUtility.GetOutermostPrefabInstanceRoot(target)))) continue;
                    error =
                        $"Scene '{scene.name}' contains clean local object '{target.name}' that is not in the authoritative " +
                        "Hierarchy snapshot. TeamForge will not guess identity or duplicate the object; open the matching " +
                        "Project baseline or start a new Hierarchy session.";
                    return false;
                }

                // A clean Scene can also be missing a saved object. Check all loaded
                // Scenes before the first live write, not after clearing another
                // object's Undo. Logical creations and tombstones need no saved row.
                if (authoritativeIds.Count == 0) continue;
                foreach (var state in states)
                {
                    if (state.SceneId != sceneId || !authoritativeIds.Contains(state.ObjectId) ||
                        TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) continue;
                    error = $"Saved baseline object {ShortId(state.ObjectId)} is missing locally ('{state.Name}'); open the matching Project baseline and reconnect.";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool DirtySceneHierarchyMatchesAuthoritative(
            Scene scene,
            string sceneId,
            List<TeamForgeHierarchyState> states,
            (TeamForgeOwnedPlayPoseFence fence, string runtime, string route) witness,
            ref TeamForgeHierarchyState protectedPlayRow, out string error)
        {
            var authoritativeById = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states)
            {
                if (state.SceneId == sceneId)
                {
                    authoritativeById[state.ObjectId] = state;
                }
            }

            var localById = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            foreach (var target in ObjectsIn(scene))
            {
                string objectId = null;
                if (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var logicalId) &&
                    authoritativeById.ContainsKey(logicalId))
                {
                    objectId = logicalId;
                }
                else if (TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var globalObjectId) &&
                         authoritativeById.ContainsKey(globalObjectId))
                {
                    objectId = globalObjectId;
                }

                if (string.IsNullOrEmpty(objectId))
                {
                    error =
                        $"Scene '{scene.name}' contains unsaved local object '{target.name}' ({ShortId(logicalId)}) that is not in the " +
                        "authoritative Hierarchy snapshot. Save/revert and reconnect; TeamForge will not overwrite it silently.";
                    return false;
                }
                if (!localById.TryAdd(objectId, target))
                {
                    error = $"Scene '{scene.name}' contains duplicate local identity {ShortId(objectId)}.";
                    return false;
                }
            }

            if (localById.Count != authoritativeById.Count)
            {
                error =
                    $"Scene '{scene.name}' has unsaved local Hierarchy changes that do not match the authoritative snapshot. " +
                    "Save/revert and reconnect; TeamForge will not recreate or overwrite live objects silently.";
                return false;
            }

            var savedSiblingGroups = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var pair in authoritativeById)
            {
                var state = pair.Value;
                if (!localById.TryGetValue(pair.Key, out var target) || target == null)
                {
                    error =
                        $"Scene '{scene.name}' is missing authoritative live object {ShortId(pair.Key)} while it has unsaved changes. " +
                        "Save/revert and reconnect before continuing.";
                    return false;
                }

                var localParentId = string.Empty;
                if (target.transform.parent != null)
                {
                    var parent = target.transform.parent.gameObject;
                    foreach (var localPair in localById)
                    {
                        if (localPair.Value == parent)
                        {
                            localParentId = localPair.Key;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(localParentId))
                    {
                        error = $"Scene '{scene.name}' has an unresolved local parent for '{target.name}'.";
                        return false;
                    }
                }

                var currentTransform = TeamForgeTransformState.Capture(target.transform);
                var siblingChanged = SiblingIndexOf(target.transform) != state.SiblingIndex;
                if (siblingChanged && !savedSiblingGroups.ContainsKey(state.ParentObjectId))
                    savedSiblingGroups.Add(state.ParentObjectId, IsSavedSiblingDraft(scene, state, states));
                if ((NameOf(target) != state.Name && !IsSavedRename(state, target)) ||
                    localParentId != state.ParentObjectId ||
                    (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                     TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var authoritativeActive) &&
                     target.activeSelf != authoritativeActive) ||
                    (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && state.ObjectSettingsDiffer(target)) ||
                    (siblingChanged && !savedSiblingGroups[state.ParentObjectId]) ||
                    currentTransform == null ||
                    (!currentTransform.ApproximatelyEquals(state.Transform ?? new TeamForgeTransformState()) &&
                     !(protectedPlayRow == null && witness.fence != null && witness.fence.MatchesObject(state.SceneId, state.ObjectId) &&
                       TeamForgeConnectionService.TransformSyncAvailable &&
                       NameOf(target) == state.Name && !siblingChanged && target.transform.parent == null &&
                       string.IsNullOrEmpty(state.ParentObjectId) && string.IsNullOrEmpty(state.PrimitiveTemplate) &&
                       PrefabStageUtility.GetPrefabStage(target) == null && !PrefabUtility.IsPartOfPrefabInstance(target) &&
                       !currentTransform.HasRectLayout && state.Transform != null && !state.Transform.HasRectLayout &&
                       witness.fence.TryConsumeVerifiedReturn(witness.runtime, witness.route, state.SceneId, state.ObjectId,
                           localParentId, TeamForgeConnectionService.ConnectionId, OwnedPlayPoseValues(currentTransform)) &&
                       (protectedPlayRow = state) != null)))
                {
                    error =
                        $"Scene '{scene.name}' has unsaved Hierarchy/Transform changes on live object '{target.name}'. " +
                        "Preserve or revert the other live edits, then reconnect.";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        // Undoing the deletion of an object that is saved in the Scene shares it
        // under a new identity, but the saved file still knows it by the deleted
        // one. That deletion no longer names the object that is here.
        private static TeamForgeHierarchyTombstoneRecord[] WithoutBroughtBack(
            TeamForgeHierarchyTombstoneRecord[] tombstones, List<TeamForgeHierarchyState> states)
        {
            if (tombstones.Length == 0) return tombstones;
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var state in states)
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) live.Add(Key(state.SceneId, state.ObjectId));
            var deleted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in tombstones)
                if (row != null) deleted.Add(Key(row.sceneId, row.objectId));
            return Array.FindAll(tombstones, row =>
            {
                if (row == null || TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.objectId) ||
                    !TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var target) ||
                    !TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var id)) return true;
                if (live.Contains(Key(row.sceneId, id))) return false;
                // Or it was about to be shared under that identity when the
                // connection ended: neither is there, and the next scan does it.
                if (deleted.Contains(Key(row.sceneId, id)) || LastShared.Rows.ContainsKey(Key(row.sceneId, row.objectId))) return true;
                // Its Scene was opened from its file since, which has neither the deletion nor what came after it.
                if (!_receivedSnapshot && !LastShared.SceneIds.Contains(row.sceneId) && !target.scene.isDirty) return true;
                LastShared.BroughtBack.Add(target);
                return false;
            });
        }

        private static bool TryApplyAuthoritativeTombstones(
            TeamForgeHierarchyTombstoneRecord[] tombstones,
            out string error)
        {
            if (!ValidatePrimitiveTombstones(tombstones, out error)) return false;
            var rows = new List<KeyValuePair<string, string>>();
            foreach (var tombstone in tombstones ?? Array.Empty<TeamForgeHierarchyTombstoneRecord>())
                rows.Add(new KeyValuePair<string, string>(tombstone.sceneId, tombstone.objectId));
            List<string> destroyedIds;
            Noting.Deleting = _receivedSnapshot ? null : string.Empty;
            try
            {
                if (!TryDestroyDeletedObjects(rows,
                        "Tombstone target Scene identity does not match the authoritative snapshot.",
                        out destroyedIds, out error)) return false;
            }
            finally { Noting.Deleting = null; }
            foreach (var objectId in destroyedIds) TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(objectId);
            return true;
        }

        private const string InnerPrefabDeletionRefusal =
            "A shared deletion targets an object inside a Prefab instance without its whole instance, which only the instance root can remove.";

        // Destroys every loaded object that a deletion names. An object whose
        // place comes from a Prefab instance cannot be destroyed on its own; it
        // goes with a deleted ancestor that can, which must be in the same
        // deletion. That holds whatever order the list is in (a live delete
        // lists the root first, a snapshot may list it last), and a list that
        // names such an object without that ancestor is refused before
        // anything is destroyed.
        private static bool TryDestroyDeletedObjects(
            List<KeyValuePair<string, string>> sceneAndObjectIds,
            string sceneMismatchError,
            out List<string> destroyedIds,
            out string error)
        {
            destroyedIds = new List<string>();
            var targets = new List<GameObject>();
            var named = new HashSet<GameObject>();
            var renewed = new HashSet<GameObject>();
            using (TeamForgeObjectIdentity.LookForAll(sceneAndObjectIds.Select(row => row.Value))) foreach (var row in sceneAndObjectIds)
            {
                if (IsRetired(row.Key, row.Value) || !TeamForgeObjectIdentity.TryResolveGameObject(row.Value, out var target) || target == null) continue;
                if (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != row.Key)
                {
                    // Dragged to another Scene here, where it is a new object: a teammate deleted the one before.
                    if (actualSceneId.Length != 0 && TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.Value))
                    {
                        TeamForgeHierarchyIdentityRegistry.Forget(row.Value);
                        TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
                        renewed.Add(target);
                        continue;
                    }
                    error = sceneMismatchError;
                    return false;
                }
                destroyedIds.Add(row.Value);
                if (named.Add(target)) targets.Add(target);
            }
            if (renewed.Count != 0) NoteReferencesTo(renewed);
            var removedWithAncestor = new HashSet<GameObject>();
            foreach (var target in targets)
            {
                if (!HasPrefabDefinedPlacement(target)) continue;
                var covered = false;
                for (var ancestor = target.transform.parent; ancestor != null && !covered; ancestor = ancestor.parent)
                    covered = named.Contains(ancestor.gameObject) && CanDeleteAlone(ancestor.gameObject);
                if (!covered && CanDeleteAlone(target)) continue;
                if (!covered || IsPrefabModeObject(target))
                {
                    error = InnerPrefabDeletionRefusal;
                    return false;
                }
                removedWithAncestor.Add(target);
            }
            // Deleting a plain parent also destroys its descendants. Preflight each
            // outermost deleted subtree before changing any object, even when the
            // frame has no component topology and the peer has no primitive support.
            Dictionary<string, HashSet<string>> deletionIdsByScene = null;
            foreach (var target in targets)
            {
                if (removedWithAncestor.Contains(target) ||
                    (ChildCountOf(target.transform) == 0 && !PrefabUtility.IsPartOfPrefabInstance(target))) continue;
                var covered = false;
                for (var ancestor = target.transform.parent; ancestor != null && !covered; ancestor = ancestor.parent)
                    covered = named.Contains(ancestor.gameObject);
                if (covered) continue; // Its outermost named ancestor validates the entire branch.
                if (!TryGetSceneId(target.scene, out var sceneId))
                {
                    error = sceneMismatchError;
                    return false;
                }
                if (deletionIdsByScene == null)
                {
                    deletionIdsByScene = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                    foreach (var row in sceneAndObjectIds)
                    {
                        if (!deletionIdsByScene.TryGetValue(row.Key, out var ids))
                            deletionIdsByScene.Add(row.Key, ids = new HashSet<string>(StringComparer.Ordinal));
                        ids.Add(row.Value);
                    }
                }
                if (!ValidateNativeDeletion(target, deletionIdsByScene[sceneId], out error)) return false;
            }
            NoteDeletions(targets);
            foreach (var target in targets)
            {
                if (target == null || removedWithAncestor.Contains(target)) continue;
                DestroyAuthoritativeTarget(target);
                if (target == null) continue;
                error = InnerPrefabDeletionRefusal;
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool ApplyAuthoritativeSnapshot(
            List<TeamForgeHierarchyState> states,
            TeamForgeHierarchyTombstoneRecord[] tombstones,
            bool initial,
            out string error,
            bool reopenedScene = false)
        {
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    MoveOutOfDeleted(tombstones, states);
                    if (!TryApplyAuthoritativeTombstones(tombstones, out error))
                    {
                        return false;
                    }

                    // A Session Scene that is not open here keeps its shared
                    // state in the model and is brought up to it when opened.
                    var remaining = states.FindAll(state => TryFindLoadedScene(state.SceneId, out _));
                    if (!TryValidatePrefabRows(remaining, out error)) return false;
                    remaining = WithoutMissingParts(remaining);
                    // On first join, finalize only the Scenes admitted and materialized
                    // here. Closed additive Scenes stay in the registry until reopen.
                    var initialOrder = initial ? new List<TeamForgeHierarchyState>(remaining) : null;
                    var appliedIds = new HashSet<string>(StringComparer.Ordinal);
                    var guard = remaining.Count + 1;
                    while (remaining.Count > 0 && guard-- > 0)
                    {
                        var progress = false;
                        for (var index = remaining.Count - 1; index >= 0; index -= 1)
                        {
                            var state = remaining[index];
                            if (!string.IsNullOrEmpty(state.ParentObjectId) &&
                                !appliedIds.Contains(Key(state.SceneId, state.ParentObjectId)) &&
                                !TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out _))
                            {
                                continue;
                            }
                            if (initial && Rejoins(state.SceneId))
                            {
                                if (WaitsForParentToMove(state)) continue;
                                KeepPlaceUntilArranged(state);
                            }
                            var writePose = !TeamForgeTransformSyncService.IsHoldingOwnedPlaySnapshotPose(state.SceneId, state.ObjectId);
                            if (!EnsureAndApplyObjectCore(state, out var target, out error, writePose, reopenedScene))
                            {
                                return false;
                            }
                            LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                            appliedIds.Add(Key(state.SceneId, state.ObjectId));
                            remaining.RemoveAt(index);
                            progress = true;
                        }
                        if (!progress)
                        {
                            error = "Hierarchy snapshot parent ordering could not be materialized safely.";
                            return false;
                        }
                    }
                    if (initialOrder != null)
                    {
                        // A reverse pass can append equal-index children to the wrong
                        // end of their new parent, or clamp not-yet-present siblings.
                        initialOrder.RemoveAll(state => Rejoins(state.SceneId));
                        initialOrder.Sort(CompareHierarchyStates);
                        if (!FinishSnapshotSiblingOrder(initialOrder, out error, initial: true) ||
                            !ArrangeRejoinedSiblings(out error)) return false;
                    }
                    else if (_reconcilingCleanReopenedScene && !FinishSnapshotSiblingOrder(states, out error))
                        return false;
                }
            }
            finally
            {
                _suppressLocalChanges = false;
            }
            TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
            error = string.Empty;
            return true;
        }
    }
}
