using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEditor;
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

        // A dirty Scene is not proof that every Inspector was edited. Capture
        // only on a clean close, not in sceneOpened (callback order varies).
        // One-use, in-session evidence only; never write to the Scene/Library.
        private sealed class InspectorReceipt
        {
            // Borrow only the saved rows. Cache verified disk values for one
            // receipt, never for a later callback or the deferred Update.
            internal InspectorReceipt ForDeletionPreflight() => (InspectorReceipt)MemberwiseClone();

            // A full sibling row can already have applied an Inspector
            // field before the next receipt or Update. A later change back
            // to its disk value is no longer an untouched stale baseline.
            private HashSet<(string Id, string Field)> _applied;
            internal void Applied(string id, string field) =>
                (_applied ??= new HashSet<(string, string)>()).Add((id, field));

            internal bool WasApplied(string id, string field) => _applied?.Contains((id, field)) == true;

            internal void ApplySettings(TeamForgeHierarchyState state, GameObject target)
            {
                var tag = target.tag;
                var layer = target.layer;
                var flags = TeamForgeHierarchyState.StaticFlagsOf(target);
                state.ApplyObjectSettings(target);
                if (tag != state.Tag) Applied(state.ObjectId, nameof(state.Tag));
                if (layer != state.Layer) Applied(state.ObjectId, nameof(state.Layer));
                if (flags != state.StaticFlags) Applied(state.ObjectId, nameof(state.StaticFlags));
            }

            internal string Path;
            internal string Digest;
            internal Dictionary<ulong, (bool Active, string Tag, int Layer, int Flags)> Verified;
            internal Dictionary<ulong, string> VerifiedNames;
            internal TeamForgeTransformRecoveryScope RenameScope;
            internal string Epoch, Connection;
            internal Dictionary<TeamForgeHierarchyState, GameObject> StaleNames;
            internal readonly Dictionary<string, (string GlobalId, ulong FileId, bool Active, string Tag, int Layer, int Flags, (string Name, long Created) Baseline)> Rows =
                new Dictionary<string, (string, ulong, bool, string, int, int, (string, long))>(StringComparer.Ordinal);
        }

        private static readonly Dictionary<string, InspectorReceipt> ClosedInspectorFlags =
            new Dictionary<string, InspectorReceipt>(StringComparer.Ordinal);

        private static bool CheckInspectorFile(InspectorReceipt receipt, bool closing)
        {
            var path = receipt.Path;
            const int limit = TeamForgeWp6YamlColliderWitness.MaximumSerializedBytes;
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !path.EndsWith(".unity", StringComparison.Ordinal) ||
                path.IndexOfAny(new[] { '\\', ':' }) >= 0) return false;
            try
            {
                var full = Directory.GetParent(Application.dataPath).FullName;
                foreach (var segment in path.Split('/'))
                {
                    if (segment.Length == 0 || segment == "." || segment == "..") return false;
                    full = Path.Combine(full, segment);
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
                }
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!closing)
                {
                    // A clean live Scene can be stale if the file was edited
                    // externally before we closed it. Verify values from the
                    // same bytes as the digest, never the path a second time.
                    return TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(stream, receipt.Digest, out var yaml, out _) &&
                        TeamForgeWp6YamlColliderWitness.TryReadInspectorRows(yaml, out receipt.Verified, out receipt.VerifiedNames);
                }
                using var hash = SHA256.Create();
                var remaining = stream.Length;
                if (remaining < 1 || remaining > limit) return false;
                var buffer = new byte[65536];
                while (remaining > 0)
                {
                    var count = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0) return false;
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                    remaining -= count;
                }
                if (stream.ReadByte() != -1) return false;
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                receipt.Digest = BitConverter.ToString(hash.Hash).Replace("-", string.Empty).ToLowerInvariant();
                return true;
            }
            catch (Exception) { return false; } // Missing evidence never authorizes an overwrite.
        }

        private static void RememberCleanInspectorFlags(Scene scene, bool removingScene)
        {
            if (!_wasConnected || !_receivedSnapshot || !TryGetSceneId(scene, out var sceneId)) return;
            ClosedInspectorFlags.Remove(sceneId);
            if (_recoveryBlocked || !AuthoritativeSceneIds.Contains(sceneId) || scene.isDirty ||
                ReopenedSceneIds.Contains(sceneId) || EditorSceneManager.IsPreviewScene(scene) ||
                ClosedInspectorFlags.Count >= 4 || LocalObjectByKey.Count > 8192 ||
                !(TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                  TeamForgeConnectionService.HierarchyObjectSettingsAvailable)) return;

            var receipt = new InspectorReceipt { Path = scene.path };
            if (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && TryRenameScope(out var scope))
            {
                receipt.RenameScope = scope;
                receipt.Epoch = TeamForgeConnectionService.AuthorityEpoch;
                receipt.Connection = TeamForgeConnectionService.ConnectionId;
            }
            foreach (var pair in LocalObjectByKey)
            {
                var target = pair.Value;
                if (target == null || target.scene != scene || !Authoritative.TryPeekByKey(pair.Key, out var state) ||
                    state.SceneId != sceneId || PrefabUtility.IsPartOfPrefabInstance(target) || IsPrefabModeObject(target))
                    continue;
                var savedId = TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)
                    ? TeamForgeHierarchyIdentityRegistry.SavedAliasFor(state.ObjectId) : state.ObjectId;
                if (!GlobalObjectId.TryParse(savedId, out var parsed) || parsed.identifierType != 2 ||
                    parsed.targetObjectId == 0UL || parsed.targetPrefabId != 0UL || parsed.assetGUID.ToString() != sceneId ||
                    !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var current) || current != savedId) continue;
                receipt.Rows[state.ObjectId] = (savedId, parsed.targetObjectId, target.activeSelf, target.tag, target.layer,
                    TeamForgeHierarchyState.StaticFlagsOf(target),
                    (target.name == state.Name ? state.Name : null, state.CreatedRevision));
            }
            if (receipt.Rows.Count == 0 || scene.isDirty) return;
            if (CheckInspectorFile(receipt, true)) ClosedInspectorFlags[sceneId] = receipt;
        }

        private static bool InspectorConflict(TeamForgeHierarchyState state, GameObject target,
            InspectorReceipt saved)
        {
            var activeChanged = TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var active) && target.activeSelf != active;
            var settingsChanged = TeamForgeConnectionService.HierarchyObjectSettingsAvailable &&
                state.ObjectSettingsDiffer(target);
            // A name changed between a clean close and this dirty reopen
            // must not lose its value and Undo to a stale Hierarchy row.
            var nameChanged = target.name != state.Name;
            if (!activeChanged && !settingsChanged && !nameChanged) return false;
            if (saved == null || !saved.Rows.TryGetValue(state.ObjectId, out var row))
            {
                // No clean-close evidence: keep existing behavior outside
                // this cohort, but never replace another saved name draft.
                return activeChanged || settingsChanged ||
                    (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable &&
                     (!TryRenameScope(out var scope) || RenameRecovery.TryGet(RenameKey(scope, state), out _)));
            }
            if (target.scene.path != saved.Path || PrefabUtility.IsPartOfPrefabInstance(target) ||
                !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var current) || current != row.GlobalId ||
                (nameChanged && (target.name != row.Baseline.Name || state.CreatedRevision != row.Baseline.Created)))
                return true;
            // Only hash on the first divergence, not for every object or Update.
            if (saved.Verified == null && !CheckInspectorFile(saved, false)) return true;
            if (nameChanged)
            {
                if (!saved.VerifiedNames.TryGetValue(row.FileId, out var diskName) || diskName != row.Baseline.Name)
                    return true;
                if (saved.RenameScope != null || TeamForgeConnectionService.HierarchyRenameRecoveryAvailable)
                {
                    if (!CanApplySavedRename(saved, state, target)) return true;
                    (saved.StaleNames ??= new Dictionary<TeamForgeHierarchyState, GameObject>()).Add(state, target);
                }
            }
            if (!activeChanged && !settingsChanged) return false;
            if (!saved.Verified.TryGetValue(row.FileId, out var disk) ||
                disk != (row.Active, row.Tag, row.Layer, row.Flags)) return true;
            bool Applied(string field) => saved.WasApplied(state.ObjectId, field);
            return (activeChanged && (target.activeSelf != row.Active || Applied(nameof(state.ActiveState)))) ||
                   (settingsChanged && ((target.tag != state.Tag && (target.tag != row.Tag || Applied(nameof(state.Tag)))) ||
                       (target.layer != state.Layer && (target.layer != row.Layer || Applied(nameof(state.Layer)))) ||
                       (TeamForgeHierarchyState.StaticFlagsOf(target) != state.StaticFlags &&
                        (TeamForgeHierarchyState.StaticFlagsOf(target) != row.Flags || Applied(nameof(state.StaticFlags))))));
        }

        // Only the exact preflighted state instances can identify a stale
        // disk name. Neither this check nor the receipt grants rename rights.
        private static InspectorReceipt _applyingReopenNames;
        private static bool CanApplySavedRename(InspectorReceipt saved, TeamForgeHierarchyState state, GameObject target)
        {
            if (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable || saved.RenameScope == null ||
                !TryRenameScope(out var scope) || !ReferenceEquals(saved.RenameScope, scope) ||
                saved.Epoch != TeamForgeConnectionService.AuthorityEpoch ||
                saved.Connection != TeamForgeConnectionService.ConnectionId ||
                !TryRenameTarget(state, out var exact) || exact != target ||
                !Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var current) ||
                current.CreatedRevision != state.CreatedRevision || current.HierarchyRevision != state.HierarchyRevision ||
                current.Name != state.Name) return false;
            // Keep ArchiveRename's lifetime and saved-target checks, even though
            // this replay must not write a new archive.
            return !RenameRecovery.TryGet(RenameKey(scope, state), out var prior) ||
                (prior.createdRevision == state.CreatedRevision && prior.scenePath == target.scene.path);
        }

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

        private static bool DeferRemoteSceneWrite(HierarchyAppliedMessage message)
        {
            var sceneId = message.sceneId;
            if (!AuthoritativeSceneIds.Contains(sceneId)) return false;
            if (!TryFindLoadedScene(sceneId, out var scene)) return true;
            if (!ReopenedSceneIds.Contains(sceneId)) return false;

            // Receipts can arrive after sceneOpened and before the first
            // eligible Update. Let the same dirty-Scene preflight protect
            // immediate edits and their Undo, even while another ACK is due.
            if (message.kind == "rename_object" || message.kind == "set_active_state" || message.kind == "set_object_settings")
                return message.deletedObjectIds.Length == 0 && message.changedObjects.Length == 1 &&
                    message.changedObjects[0].sceneId == sceneId && message.changedObjects[0].objectId == message.objectId;

            // A logical alias can lose its session binding with the delete
            // receipt. Only defer a plain saved leaf with no shifted siblings.
            return message.kind == "delete_object" && message.changedObjects.Length == 0 &&
                message.deletedObjectIds.Length == 1 && message.deletedObjectIds[0] == message.objectId &&
                !TeamForgeHierarchyIdentityRegistry.IsLogicalId(message.objectId) &&
                TeamForgeObjectIdentity.TryResolveGameObject(message.objectId, out var target) && target != null &&
                target.scene == scene && target.transform.childCount == 0 && !IsUnsafePrefabContext(target) &&
                TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var id) && id == message.objectId;
        }

        // A non-final leaf deletion also carries complete rows for every
        // shifted sibling. Deleting now can discard a pose on the deleted
        // leaf or overwrite an Inspector edit before reopen preflight.
        // Do not defer just one shift:
        // the next receipt in the batch relies on the new native order.
        private static bool WouldLoseReopenedEdit(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.kind != "delete_object" || changed.Count == 0 || message.componentTopologyChanged ||
                !ReopenedSceneIds.Contains(message.sceneId) || !AuthoritativeSceneIds.Contains(message.sceneId) ||
                message.replayed || !SnapshotReady || !_wasConnected || EditorApplication.isPlayingOrWillChangePlaymode ||
                message.serverRevision <= _appliedHierarchyRevision || message.baseRevision != message.serverRevision - 1 ||
                Authority.SessionRevision != message.baseRevision || !TryFindLoadedScene(message.sceneId, out var scene) ||
                !scene.isDirty || !IsLiveLeafRemoval(message, changed) ||
                !LocalObjectByKey.TryGetValue(Key(message.sceneId, message.objectId), out var target) ||
                target == null || target.scene != scene ||
                target.transform.GetType() != typeof(Transform) || target.GetComponents<Component>().Length != 1) return false;

            // IsLiveLeafRemoval verified the target and the complete shifted
            // suffix have the same parent. Match the saved prefix in that
            // same group, whether these are Scene roots or saved children.
            var parent = target.transform.parent;
            var parentId = changed[0].ParentObjectId;
            if (parent != null && (TeamForgeHierarchyIdentityRegistry.IsLogicalId(parentId) ||
                !LocalObjectByKey.TryGetValue(Key(message.sceneId, parentId), out var knownParent) ||
                knownParent != parent.gameObject ||
                !TeamForgeObjectIdentity.TryGetCanonicalObjectId(parent.gameObject, null, out var actualParent) ||
                actualParent != parentId)) return false;

            // A prior remote write can itself mark the Scene dirty; only hold
            // for an affected edit, not for unrelated dirty objects.
            ClosedInspectorFlags.TryGetValue(message.sceneId, out var receipt);
            var saved = receipt?.ForDeletionPreflight();
            var removedIndex = target.transform.GetSiblingIndex();
            var index = 0;
            var different = false;
            foreach (var row in Authoritative.SceneSnapshot(message.sceneId))
            {
                if (row.ParentObjectId == message.objectId) return false;
                if (parent == null ? !string.IsNullOrEmpty(row.ParentObjectId) : row.ParentObjectId != parentId) continue;
                if (row.SiblingIndex != index || row.HierarchyRevision > message.baseRevision ||
                    TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) ||
                    !LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var sibling) ||
                    sibling == null || sibling.scene != scene || sibling.transform.parent != parent ||
                    sibling.transform.GetSiblingIndex() != index || IsUnsafePrefabContext(sibling) ||
                    !TeamForgeObjectIdentity.TryGetCanonicalObjectId(sibling, null, out var id) || id != row.ObjectId) return false;
                var shifted = index - removedIndex - 1;
                if (shifted >= 0 && (shifted >= changed.Count || changed[shifted].ObjectId != id ||
                    !OnlyShiftedSibling(changed[shifted], sibling, -1))) return false;
                if (!different && index >= removedIndex)
                    different = sibling.name != row.Name || InspectorConflict(row, sibling, saved) ||
                        (index == removedIndex && row.Transform != null &&
                         !row.Transform.ApproximatelyEquals(TeamForgeTransformState.Capture(sibling.transform)));
                index++;
            }
            return different && index == (parent == null ? scene.rootCount : parent.childCount);
        }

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
            List<TeamForgeHierarchyState> states, InspectorReceipt saved, out string error)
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
                // sceneOpened callbacks can change Inspector flags before the
                // next Update. A held pose does not protect GameObject edits
                // or their Undo, so preflight the batch before replaying it.
                if (wasDirty && InspectorConflict(state, target, saved))
                {
                    error = "A shared name, Active, Tag, Layer or Static setting could overwrite unsaved work in the reopened Scene.";
                    return false;
                }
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
            ClosedInspectorFlags.TryGetValue(sceneId, out var saved);
            ClosedInspectorFlags.Remove(sceneId);
            var wasDirty = scene.isDirty;
            var loaded = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            var deleted = new List<KeyValuePair<string, string>>();
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    if (!TeamForgeObjectIdentity.TryGetCanonicalObjectId(transform.gameObject, null, out var objectId)) continue;
                    if (!loaded.TryAdd(objectId, transform.gameObject))
                    {
                        error = "Duplicate identities in the reopened Scene.";
                        return false;
                    }
                    if (Authoritative.IsTombstoned(sceneId, objectId))
                        deleted.Add(new KeyValuePair<string, string>(sceneId, objectId));
                }
            }

            var states = Authoritative.SceneSnapshot(sceneId);
            if (!CanReplayReopenedPlacement(sceneId, wasDirty, deleted, states, saved, out error)) return false;
            if (!CanReorderReopenedScene(scene, sceneId, states, loaded, wasDirty, out error)) return false;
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
                _applyingReopenNames = saved;
                if (!ApplyAuthoritativeSnapshot(states, Array.Empty<TeamForgeHierarchyTombstoneRecord>(), false, out error, reopenedScene: true))
                    return false;
            }
            finally
            {
                _applyingReopenNames = null;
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

        // Check both sides of every move before even applying tombstones. A Scene
        // saved with a local-only sibling is clean too: moving a shared child can
        // silently change that sibling's index even if SetSiblingIndex is skipped.
        private static bool CanReorderReopenedScene(Scene scene, string sceneId, List<TeamForgeHierarchyState> states,
            Dictionary<string, GameObject> loaded, bool wasDirty, out string error)
        {
            error = "The reopened Scene has a missing or ambiguous Hierarchy placement.";
            var affected = new HashSet<Transform>();
            var known = new HashSet<GameObject>();
            var sparseGroups = new HashSet<Transform>();
            var previousParent = string.Empty;
            var nextIndex = 0;
            foreach (var state in states)
            {
                var parentId = state.ParentObjectId ?? string.Empty;
                if (parentId != previousParent) nextIndex = 0;
                var sparse = state.SiblingIndex != nextIndex++;
                previousParent = parentId;
                var exists = loaded.TryGetValue(state.ObjectId, out var target);
                if (exists) known.Add(target);
                else if (!TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) return false;
                else if (TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var elsewhere) &&
                    elsewhere.scene != scene)
                {
                    // A logical row can be materialized only if it is genuinely missing.
                    // Detect a live cross-Scene move before consuming this Scene's tombstones.
                    error = "A shared object is loaded in a different Scene; the reopened Scene was left unchanged.";
                    return false;
                }

                GameObject parent = null;
                var parentExists = string.IsNullOrEmpty(state.ParentObjectId) ||
                    loaded.TryGetValue(state.ParentObjectId, out parent);
                if (!parentExists && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ParentObjectId)) return false;
                // A valid-looking logical ID alone is not a promise to create
                // the missing parent. Require the actual row before any writes.
                if (parentId.Length != 0 && !Authoritative.Contains(sceneId, parentId)) return false;
                var destination = parent != null ? parent.transform : null;
                if (sparse)
                {
                    if (!parentExists) return false;
                    sparseGroups.Add(destination);
                }
                if (exists && parentExists && target.transform.parent == destination &&
                    target.transform.GetSiblingIndex() == state.SiblingIndex) continue;
                if (wasDirty)
                {
                    error = "A shared placement could reorder unsaved work in the reopened Scene.";
                    return false;
                }
                // The current apply loop can encounter this link before a
                // descendant is detached. Refuse before changing other groups.
                if (exists && destination != null &&
                    (parent == target || destination.IsChildOf(target.transform))) return false;
                if (exists) affected.Add(target.transform.parent);
                if (parentExists) affected.Add(destination);
            }

            if (sparseGroups.Overlaps(affected)) return false;
            error = "A reopened sibling group contains local-only or Prefab-defined objects.";
            foreach (var parent in affected)
            {
                if (parent != null && (!known.Contains(parent.gameObject) || HasPrefabDefinedPlacement(parent.gameObject)))
                    return false;
                var roots = parent == null ? scene.GetRootGameObjects() : null;
                var count = parent == null ? roots.Length : parent.childCount;
                for (var i = 0; i < count; i++)
                {
                    var child = parent == null ? roots[i] : parent.GetChild(i).gameObject;
                    if (HasPrefabDefinedPlacement(child)) return false;
                    if (!known.Contains(child) &&
                        (!TeamForgeObjectIdentity.TryGetCanonicalObjectId(child, null, out var id) ||
                         !Authoritative.IsTombstoned(sceneId, id))) return false;
                }
            }
            error = string.Empty;
            return true;
        }

        // Reparenting appends a child, even when its old index was already
        // the requested one. Only after every parent exists are indexes final.
        // Both callers supply ascending sibling indices within each loaded group.
        private static bool FinishSnapshotSiblingOrder(List<TeamForgeHierarchyState> states, out string error,
            bool initial = false)
        {
            foreach (var state in states)
            {
                error = initial ? "The initial Scene did not reach the shared sibling order." :
                    "The reopened Scene did not reach the shared sibling order.";
                if (!LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var target) || target == null)
                    return false;
                GameObject parent = null;
                if (!string.IsNullOrEmpty(state.ParentObjectId) &&
                    (!LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ParentObjectId), out parent) || parent == null))
                    return false;
                if (target.transform.parent != (parent != null ? parent.transform : null)) return false;
                if (target.transform.GetSiblingIndex() == state.SiblingIndex) continue;
                if (initial)
                {
                    // Correct only placement, never replay Inspector fields or clear
                    // personal Undo history just because another child moved.
                    if (HasPrefabDefinedPlacement(target) ||
                        !TryGetSceneId(target.scene, out var sceneId) || sceneId != state.SceneId ||
                        !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var exact) || exact != target)
                        return false;
                    target.transform.SetSiblingIndex(state.SiblingIndex);
                    RecordPrefabOverride(target.transform, target);
                    EditorSceneManager.MarkSceneDirty(target.scene);
                }
                else if (!EnsureAndApplyObject(state, out _, out error, false)) return false;
                if (target.transform.GetSiblingIndex() != state.SiblingIndex)
                {
                    error = initial ? "Unity did not apply the initial sibling order." :
                        "Unity did not apply the reopened sibling order.";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }
    }
}
