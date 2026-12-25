using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    [InitializeOnLoad]
    public static partial class TeamForgeHierarchySyncService
    {
        private const int MaximumPendingSeedRequests = 16;
        private const double SeedReplyDelaySeconds = 8;
        private const string HierarchyOnlyCreationNotice =
            "A newly received live Hierarchy GameObject has Transform only. " +
            "Mesh, Renderer, Collider, Material, Prefab and other Component data are not synchronized. " +
            "For visible shared objects, include them in the saved Project baseline before publishing. " +
            "TeamForge will not guess a Unity primitive from an object name.";
        private static readonly TeamForgeHierarchyRegistry Authoritative = new TeamForgeHierarchyRegistry();
        private static readonly Dictionary<string, TeamForgePendingHierarchyOperation> PendingByRequestId =
            new Dictionary<string, TeamForgePendingHierarchyOperation>(StringComparer.Ordinal);
        private static readonly Dictionary<string, SeedRequest> PendingSeeds =
            new Dictionary<string, SeedRequest>(StringComparer.Ordinal);
        private static readonly HashSet<string> RetriedSeedSceneIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> RejectedSeedSceneIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, GameObject> LocalObjectByKey =
            new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static readonly HashSet<string> UnsafePrefabKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> AuthoritativeSceneIds = new HashSet<string>(StringComparer.Ordinal);
        private static IAuthorityView Authority => TeamForgeAuthorityView.Current;

        private static TeamForgePendingHierarchyOperation _pendingOperation;
        private static bool _wasConnected;
        private static bool _receivedSnapshot;
        private static bool _scanScheduled;
        private static bool _retrySeedScanInEditMode;
        private static bool _seedReplyDelayed;
        private static bool _activeStateCheckScheduled;
        private static bool _colliderSceneReady = true;
        private static bool _suppressLocalChanges;
        private static bool _recoveryBlocked;
        private static string _status = "Offline";
        private static int _conflictCount;
        private static bool _hierarchyOnlyCreationNoticeIssued;
        private static bool _componentOnlyCreationWarningIssued;

        static TeamForgeHierarchySyncService()
        {
            // OnConnectionChanged reads the new state there, so it has to be
            // told first. Otherwise this goes on as if connected, and gives new
            // objects another identity that the next snapshot does not know.
            RuntimeHelpers.RunClassConstructor(typeof(TeamForgeAuthorityView).TypeHandle);
            TeamForgeConnectionService.Changed += OnConnectionChanged;
            TeamForgeConnectionService.HierarchyMessageReceived += OnHierarchyMessageReceived;
            TeamForgeConnectionService.ProtocolErrorReceived += OnProtocolErrorReceived;
            TeamForgeColliderSyncService.Changed += OnColliderSceneChanged;
            ObjectChangeEvents.changesPublished += OnObjectChangesPublished;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            EditorApplication.playModeStateChanged += ResumeSeedScanInEditMode;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneClosing += RememberCleanInspectorFlags;
            EditorSceneManager.sceneClosed += OnSceneClosed;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorApplication.update += Update;
            InitializeRenameRecovery();
            InitializePrimitiveDeleteRecovery();
            InitializeComponentValues();
            InitializeComponentEdits();
            InitializeKeptScenes();
        }

        public static event Action Changed;
        internal static event Action SeedReplyDelayChanged;
        internal static bool IsSeedReplyDelayed => _seedReplyDelayed;
        internal static string StatusSummary => _status;
        public static string Status => _seedReplyDelayed
            ? _status + " A Hierarchy baseline reply is delayed. New Hierarchy edits are not being sent yet; keep your local changes."
            : _status;
        public static bool SnapshotReady => _receivedSnapshot && !_recoveryBlocked;
        public static int ConflictCount => _conflictCount;
        public static int TrackedObjectCount => Authoritative.Count;
        public static int TombstoneCount => Authoritative.TombstoneCount;

        // A Component tombstone can outlive its GameObject. This reports only
        // received authority metadata; callers still verify no native owner is
        // present before treating the Component as already absent.
        internal static bool IsAuthoritativelyDeleted(string sceneId, string objectId) =>
            _wasConnected && _receivedSnapshot && AuthoritativeSceneIds.Contains(sceneId) &&
            Authoritative.IsTombstoned(sceneId, objectId);

        // Someone deleted the object in this Editor, and the Coordinator has
        // not answered yet. Its shared Components are gone with it, not lost.
        internal static bool IsDeletedHere(string sceneId, string objectId) =>
            _wasConnected && SnapshotReady && Authoritative.Contains(sceneId, objectId) &&
            TryFindLoadedScene(sceneId, out _) &&
            LocalObjectByKey.TryGetValue(Key(sceneId, objectId), out var known) && known == null &&
            (PrefabLinks.Retired.Contains(Key(sceneId, objectId)) || !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out _));
        public static bool HasPendingOperation => _pendingOperation != null;

        internal static bool IsOperationPendingFor(string sceneId, string objectId)
        {
            return _pendingOperation != null &&
                   _pendingOperation.SceneId == sceneId &&
                   _pendingOperation.ObjectId == objectId;
        }

        internal static bool IsReconciliationPendingFor(
            string sceneId,
            string objectId,
            GameObject target)
        {
            if (!_wasConnected ||
                !_receivedSnapshot ||
                target == null ||
                string.IsNullOrWhiteSpace(sceneId) ||
                string.IsNullOrWhiteSpace(objectId))
            {
                return false;
            }
            if (IsOperationPendingFor(sceneId, objectId) || IsPendingNativePose(sceneId, objectId, target))
            {
                return true;
            }
            if (_recoveryBlocked)
            {
                return true;
            }
            if (!Authoritative.TryGet(sceneId, objectId, out var authoritative))
            {
                return false;
            }
            if (!TryGetSceneId(target.scene, out var currentSceneId) || currentSceneId != sceneId)
            {
                return true;
            }

            Transform authoritativeParent = null;
            if (!string.IsNullOrEmpty(authoritative.ParentObjectId))
            {
                if (!TeamForgeObjectIdentity.TryResolveGameObject(
                        authoritative.ParentObjectId,
                        out var parent) ||
                    parent == null)
                {
                    return true;
                }
                authoritativeParent = parent.transform;
            }

            return NameOf(target) != authoritative.Name ||
                   target.transform.parent != authoritativeParent ||
                   target.transform.GetSiblingIndex() != authoritative.SiblingIndex;
        }

        // Keep only the first outstanding Transform request across a selection
        // change. Sending still waits for the normal reconciliation gate.
        internal static bool CanRetainLockDuringRename(
            string sceneId, string objectId, GameObject target, TeamForgeTransformState confirmed)
        {
            if (!_wasConnected || !Authority.HierarchySyncAvailable || !SnapshotReady || IsAwaitingReopenTransform(sceneId) ||
                (IsOperationPendingFor(sceneId, objectId) &&
                    (_pendingOperation.Kind != "rename_object" || _renamePending?.Reviewed == true)) ||
                !Authoritative.TryGet(sceneId, objectId, out var shared) ||
                confirmed == null || !confirmed.ApproximatelyEquals(shared.Transform) ||
                !TryRenameTarget(shared, out var exact) || exact != target || NameOf(target) == shared.Name ||
                !TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(target)) ||
                confirmed.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)) ||
                (TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId) &&
                    !TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(objectId, target)) ||
                (!string.IsNullOrEmpty(shared.ActiveState) && shared.ActiveState != TeamForgeHierarchyState.ActiveStateOf(target)) ||
                shared.ObjectSettingsDiffer(target)) return false;

            var parent = ResolveParent(shared);
            return (string.IsNullOrEmpty(shared.ParentObjectId) || parent != null) &&
                   target.transform.parent == parent && target.transform.GetSiblingIndex() == shared.SiblingIndex;
        }

        private static void OnConnectionChanged()
        {
            var connected = Authority.IsConnected && Authority.HierarchySyncAvailable;
            TeamForgeHierarchyIdentityRegistry.BeginConnectionIdentityEpoch(
                Authority.IsConnected ? Authority.ConnectionId : string.Empty);
            if (connected == _wasConnected)
            {
                return;
            }

            var canReadHierarchy = PrepareRenameConnection(connected, out var renameError);
            ClosedInspectorFlags.Clear();
            _wasConnected = connected;
            CarryLastShared(connected);
            CarryComponentEdits(connected);
            _retrySeedScanInEditMode = false;
            ResetPrimitiveOperations();
            RetriedSeedSceneIds.Clear();
            RejectedSeedSceneIds.Clear();
            if (connected)
            {
                _hierarchyOnlyCreationNoticeIssued = false;
                _componentOnlyCreationWarningIssued = false;
                if (canReadHierarchy) Authoritative.Clear();
                PlayEdits.Clear();
                PendingByRequestId.Clear();
                PendingSeeds.Clear();
                ReopenedSceneIds.Clear();
                if (canReadHierarchy)
                {
                    LocalObjectByKey.Clear();
                    UnsafePrefabKeys.Clear();
                    AuthoritativeSceneIds.Clear();
                    if (LastShared.SceneIds.Count == 0) ForgetExpectedValues();
                }
                _pendingOperation = null;
                _receivedSnapshot = false;
                _scanScheduled = false;
                _recoveryBlocked = !canReadHierarchy;
                _conflictCount = 0;
                SetStatus(canReadHierarchy ? "Connected; waiting for authoritative Hierarchy snapshot." :
                    renameError + " Hierarchy recovery is paused. Preserve the Scene and correct the local archive before reconnecting.");
            }
            else
            {
                PendingByRequestId.Clear();
                PendingSeeds.Clear();
                ReopenedSceneIds.Clear();
                _pendingOperation = null;
                _receivedSnapshot = false;
                _scanScheduled = false;
                _recoveryBlocked = false;
                SetStatus(
                    Authority.IsConnected
                        ? "Server does not support Hierarchy Sync."
                        : "Offline");
            }
            if (_seedReplyDelayed) CheckSeedReplyDelay(EditorApplication.timeSinceStartup);
        }

        private static void OnObjectChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (!_wasConnected || TeamForgeRemoteApplyScope.IsActive || _suppressLocalChanges)
            {
                return;
            }

            for (var index = 0; index < stream.length; index += 1)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                    case ObjectChangeKind.DestroyGameObjectHierarchy:
                    case ObjectChangeKind.ChangeGameObjectParent:
                    case ObjectChangeKind.ChangeChildrenOrder:
                        _scanScheduled = true;
                        return;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        // Someone added or removed a Component.
                        if (AnyComponentCanBeAdded) _activeStateCheckScheduled = true;
                        break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        // The active checkbox, Tag, Layer and Static flags and a
                        // shared Light's, Camera's or Renderer's values raise no Hierarchy event.
                        // Property edits are frequent, so Update first compares only those values,
                        // and a move, the most frequent of all, changes none of them.
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
#if UNITY_6000_6_OR_NEWER
                        if (Resources.EntityIdToObject(change.entityId) is Transform) break;
#else
                        if (EditorUtility.InstanceIDToObject(change.instanceId) is Transform) break;
#endif
                        if (TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                            TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                            AnyComponentValueEditAvailable)
                            _activeStateCheckScheduled = true;
                        break;
                }
            }
        }

        private static void OnHierarchyChanged()
        {
            if (_wasConnected && !TeamForgeRemoteApplyScope.IsActive && !_suppressLocalChanges)
            {
                _scanScheduled = true;
            }
        }

        private static void OnUndoRedo()
        {
            if (_wasConnected && !TeamForgeRemoteApplyScope.IsActive && !_suppressLocalChanges)
            {
                _scanScheduled = true;
            }
        }

        private static void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (!_receivedSnapshot && TryGetSceneId(scene, out var openedId)) ForgetLastShared(openedId);
            if (ComponentEdits.Kept != null && TryGetSceneId(scene, out var reopenedId)) ComponentEdits.Kept.Forget(reopenedId);
            if (_wasConnected)
            {
                _scanScheduled = true;
                if (_receivedSnapshot && !_recoveryBlocked)
                {
                    // Reopening a Scene replaces its native instances. Track the new instances
                    // before the next user edit, including while Collider admission is pending.
                    if (TryGetSceneId(scene, out var sceneId) && AuthoritativeSceneIds.Contains(sceneId))
                    {
                        NoteReopenedScene(sceneId);
                        foreach (var state in Authoritative.SceneSnapshot(sceneId))
                        {
                            if (TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) &&
                                target.scene == scene)
                                LocalObjectByKey[Key(sceneId, state.ObjectId)] = target;
                        }
                    }
                    TrySeedMissingCleanScenes();
                }
            }
        }

        private static void OnSceneClosed(Scene scene)
        {
            _scanScheduled = _wasConnected;
        }

        private static void OnSceneSaved(Scene scene)
        {
            TeamForgeHierarchyIdentityRegistry.RefreshSavedSceneAliases(scene);
            PreserveSavedRenames(scene);
            // Unity can publish final saved file IDs after the save callback.
            EditorApplication.delayCall += () => TeamForgeHierarchyIdentityRegistry.RefreshSavedSceneAliases(scene);
            if (_wasConnected)
            {
                _scanScheduled = true;
            }
        }

        private static void OnColliderSceneChanged()
        {
            // Keep authority snapshot receipt independent of Collider admission.
            // A ready transition re-arms waiting deltas; ordinary property ACKs
            // do not cause a new full Hierarchy scan.
            var ready = TeamForgeColliderSyncService.IsSceneEditReady(TeamForgeConnectionService.RequiredComponentSceneId) &&
                TeamForgeColliderSyncService.IsSceneEditReady(TeamForgeColliderSyncService.SceneId);
            if (ready && !_colliderSceneReady && _wasConnected && _receivedSnapshot && !_recoveryBlocked)
                _scanScheduled = true;
            _colliderSceneReady = ready;
            ConfirmPrimitiveDeletes();
        }

        private static void Update()
        {
            TeamForgeAnimationPreview.Follow();
            TickPrimitiveOperation();
            if (PendingSeeds.Count != 0 || _seedReplyDelayed)
                CheckSeedReplyDelay(EditorApplication.timeSinceStartup);
            if (!_wasConnected) ObserveQueuedComponents(EditorApplication.timeSinceStartup + TickBudgetSeconds);
            if (!_wasConnected || !_receivedSnapshot || _recoveryBlocked || _pendingOperation != null || PendingSeeds.Count > 0)
            {
                return;
            }
            if (PlayEdits.Count != 0 || !ReconcileReopenedScenes()) return;
            TickExpectedValues();
            if (_activeStateCheckScheduled)
            {
                _activeStateCheckScheduled = false;
                if (!_scanScheduled && LocalObjectFlagsDiffer()) _scanScheduled = true;
            }
            if (WaitsForConversion()) _scanScheduled = true;
            if (!_scanScheduled)
            {
                TickComponentEdits();
                return;
            }

            // Their answers give rows a newer revision, which an edit sent
            // before them would not have seen. An asset made just now has to
            // be there before what uses it.
            if (ComponentEdits.InFlight.Count != 0 || TeamForgeNewAssets.HasUnsent || LeavesPrefabToTeammate()) return;

            _scanScheduled = false;
            ProcessOneLocalDifference();
        }

        private static bool LocalObjectFlagsDiffer()
        {
            var activeAvailable = TeamForgeConnectionService.HierarchyActiveStateAvailable;
            var definedTags = TeamForgeConnectionService.HierarchyObjectSettingsAvailable
                ? TeamForgeHierarchyState.DefinedTags() : null;
            foreach (var pair in LocalObjectByKey)
            {
                if (pair.Value == null || !Authoritative.TryPeekByKey(pair.Key, out var state)) continue;
                if (activeAvailable && TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var activeSelf) &&
                    pair.Value.activeSelf != activeSelf && !TeamForgeAnimationPreview.DrivesActive(pair.Value))
                    return true;
                if (definedTags != null && state.ObjectSettingsDiffer(pair.Value, definedTags)) return true;
                if (!TeamForgeAnimationPreview.IsOn && ComponentValueEditKind(state, pair.Value) != null) return true;
            }
            return false;
        }

        private static void OnHierarchyMessageReceived(string messageType, string json)
        {
            // Preserve unresolved local data until the user reviews it and
            // reconnects; a later snapshot must not bypass a recovery refusal.
            if (_recoveryBlocked) return;
            switch (messageType)
            {
                case "hierarchy_snapshot":
                    HandleHierarchySnapshot(TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(json));
                    break;
                case "hierarchy_seed_accepted":
                    HandleSeedAccepted(TeamForgeProtocol.Deserialize<HierarchySeedAcceptedMessage>(json));
                    break;
                case "hierarchy_applied":
                    HandleHierarchyApplied(TeamForgeProtocol.Deserialize<HierarchyAppliedMessage>(json));
                    break;
                case "hierarchy_conflict":
                    HandleHierarchyConflict(TeamForgeProtocol.Deserialize<HierarchyConflictMessage>(json));
                    break;
            }
        }

        private static void HandleHierarchySnapshot(HierarchySnapshotMessage snapshot)
        {
            if (snapshot == null || snapshot.serverRevision < 0 || snapshot.objects == null || snapshot.tombstones == null)
            {
                RejectSnapshot("Hierarchy snapshot envelope is invalid.");
                return;
            }

            var snapshotSceneIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sceneId in snapshot.sceneIds ?? Array.Empty<string>())
            {
                if (!ValidText(sceneId, 128) || !snapshotSceneIds.Add(sceneId.Trim()))
                {
                    RejectSnapshot("Hierarchy snapshot contains an invalid or duplicate Scene identity.");
                    return;
                }
            }

            var states = new List<TeamForgeHierarchyState>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in snapshot.objects)
            {
                if (!TeamForgeHierarchyState.TryFromRecord(record, out var state, out var error))
                {
                    RejectSnapshot(error);
                    return;
                }
                if (!ValidatePrimitiveRecord(state, out error))
                {
                    RejectSnapshot(error);
                    return;
                }
                var key = Key(state.SceneId, state.ObjectId);
                if (!keys.Add(key))
                {
                    RejectSnapshot("Hierarchy snapshot contains a duplicate Scene/Object identity.");
                    return;
                }
                states.Add(state);
                snapshotSceneIds.Add(state.SceneId);
            }

            foreach (var tombstone in snapshot.tombstones)
            {
                if (tombstone == null ||
                    !ValidText(tombstone.sceneId, 128) ||
                    !ValidText(tombstone.objectId, 512) ||
                    tombstone.deletedRevision < 1 ||
                    tombstone.deletedRevision > snapshot.serverRevision)
                {
                    RejectSnapshot("Hierarchy snapshot contains an invalid tombstone.");
                    return;
                }
                if (!keys.Add(Key(tombstone.sceneId, tombstone.objectId)))
                {
                    RejectSnapshot("Hierarchy snapshot contains a live/tombstone identity collision.");
                    return;
                }
                snapshotSceneIds.Add(tombstone.sceneId.Trim());
            }

            if (!ValidateParentGraph(states, out var graphError))
            {
                RejectSnapshot(graphError);
                return;
            }

            // Initial and later snapshots can carry unrelated authoritative
            // tombstones. Check loaded Prefab identity before either path
            // destroys anything. Retain the existing materialization check
            // afterward because native delete callbacks can change live state.
            if (snapshot.tombstones.Length != 0 &&
                states.Exists(state => !string.IsNullOrEmpty(state.PrefabAssetGuid) || state.PrefabChildScale || state.PrefabChildActive) &&
                !TryValidatePrefabRows(states.FindAll(state => TryFindLoadedScene(state.SceneId, out _)), out var prefabError))
            {
                RejectSnapshot(prefabError);
                return;
            }

            if (states.Exists(TeamForgeTransformSyncService.ConflictsWithOwnedPlayPlacement) ||
                Array.Exists(snapshot.tombstones, item =>
                    TeamForgeTransformSyncService.IsHoldingOwnedPlaySnapshotPose(item.sceneId, item.objectId)))
            {
                RejectSnapshot("Hierarchy changed the object with an unresolved Edit pose. Keep a local copy before reconnecting.");
                return;
            }

            var firstSnapshot = !_receivedSnapshot;
            var deleted = WithoutBroughtBack(firstSnapshot ? WithoutUndoneDeletion(snapshot.tombstones) : snapshot.tombstones, states);
            if (firstSnapshot && (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable || TeamForgeConnectionService.HierarchyReparentRecoveryAvailable ||
                TeamForgeConnectionService.HierarchySiblingRecoveryAvailable) &&
                !TryRenameScope(out _))
            {
                RejectSnapshot("The signed Project registry does not match this Editor's publication. Verify the Project and reconnect before recovering Hierarchy changes.");
                return;
            }
            if (!PreserveSiblingSnapshot(states, firstSnapshot, out var siblingError))
            {
                PauseHierarchyRecovery(siblingError);
                return;
            }
            TeamForgeHierarchyState protectedPlayRow = null;
            if (firstSnapshot && !PrepareInitialSnapshot(states, deleted, snapshotSceneIds, out var safetyError,
                    out protectedPlayRow))
            {
                RejectSnapshot(safetyError);
                return;
            }

            if (protectedPlayRow != null)
                TeamForgeTransformSyncService.HoldOwnedPlaySnapshotPose(protectedPlayRow, snapshot.serverRevision);
            var rows = firstSnapshot && LastShared.Plan != null ? LastShared.Plan.RowsFor(states) : states;
            if (!ApplyAuthoritativeSnapshot(rows, deleted, firstSnapshot, out var applyError))
            {
                RejectSnapshot(applyError);
                return;
            }

            PlayEdits.Clear();
            Authoritative.ReplaceAll(states, snapshot.tombstones);
            ConfirmSharedRenames(states);
            ConfirmSharedReparents(states);
            ConfirmSharedSiblingOrders();
            AuthoritativeSceneIds.Clear();
            foreach (var sceneId in snapshotSceneIds)
            {
                AuthoritativeSceneIds.Add(sceneId);
            }
            RebuildLocalReferenceIndex(states);
            ClosedInspectorFlags.Clear();
            ReopenedSceneIds.Clear();
            _receivedSnapshot = true;
            _appliedHierarchyRevision = snapshot.serverRevision;
            TeamForgeAuthorityView.ObserveRevision(snapshot.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(states, string.Empty, null);
            if (firstSnapshot) FinishRejoin();
            ConfirmPrimitiveDeletes();
            ComponentEdits.Kept = null;
            ObserveSelectedComponents();
            RecordAllComponents();
            SetStatus(
                $"Hierarchy snapshot ready at revision {snapshot.serverRevision} " +
                $"({states.Count} object(s), {snapshot.tombstones.Length} tombstone(s)).");
            TrySeedMissingCleanScenes();
            _scanScheduled = true;
        }

        private static void HandleSeedAccepted(HierarchySeedAcceptedMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.requestId) ||
                !PendingSeeds.TryGetValue(message.requestId, out var pending))
            {
                return;
            }
            PendingSeeds.Remove(message.requestId);
            RetriedSeedSceneIds.Remove(pending.SceneId);
            AuthoritativeSceneIds.Add(pending.SceneId);
            foreach (var state in pending.States)
            {
                Authoritative.Upsert(state);
                if (pending.LocalObjects.TryGetValue(state.ObjectId, out var target) && target != null)
                {
                    LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                }
            }
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(pending.States, pending.SceneId, null);
            RecordAllComponents();
            SetStatus(message.idempotent
                ? $"Hierarchy baseline for {ShortId(pending.SceneId)} already matched the server."
                : $"Hierarchy baseline for {ShortId(pending.SceneId)} was seeded.");
            ResumeAfterSeedBatch();
        }

        private static void ResumeAfterSeedBatch()
        {
            if (_seedReplyDelayed) CheckSeedReplyDelay(EditorApplication.timeSinceStartup);
            if (PendingSeeds.Count != 0) return;
            _scanScheduled = true;
            TrySeedMissingCleanScenes();
        }

        private static void HandleHierarchyApplied(HierarchyAppliedMessage message)
        {
            if (message == null ||
                !ValidText(message.operationId, 128) ||
                !ValidText(message.sceneId, 128) ||
                !ValidText(message.objectId, 512) ||
                message.serverRevision < 1 ||
                message.changedObjects == null ||
                message.deletedObjectIds == null)
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Hierarchy applied message.");
                return;
            }

            if (message.kind == TeamForgeComponentEdits.OperationKind)
            {
                HandleComponentEditsApplied(message);
                return;
            }

            var ownPending = _pendingOperation != null && _pendingOperation.OperationId == message.operationId;
            if (!ValidatePrimitiveReceipt(message, ownPending, out var receiptError))
            {
                PauseHierarchyRecovery(receiptError);
                return;
            }
            if (message.componentTopologyChanged && message.serverRevision < _appliedHierarchyRevision) return;
            if (!ownPending) NoteTeammatesChange(message.kind);
            if (message.replayed && ((message.kind == "rename_object" && TeamForgeConnectionService.HierarchyRenameRecoveryAvailable) ||
                (message.kind == "reparent_object" && TeamForgeConnectionService.HierarchyReparentRecoveryAvailable) ||
                (message.kind == "reorder_sibling" && TeamForgeConnectionService.HierarchySiblingRecoveryAvailable)))
            {
                // A receipt in the durable journal can describe an earlier
                // state. The observed snapshot or live commit remains current.
                if (ownPending && message.requestId == _pendingOperation.RequestId &&
                    (MarkRenameForReview(_pendingOperation, "The Coordinator returned a historical rename receipt.") ||
                     MarkReparentForReview(_pendingOperation, "The Coordinator returned a historical reparent receipt.") ||
                     MarkSiblingForReview(_pendingOperation, "The Coordinator returned a historical sibling receipt.")))
                {
                    PendingByRequestId.Remove(_pendingOperation.RequestId);
                    _pendingOperation = null;
                }
                return;
            }

            var changed = new List<TeamForgeHierarchyState>();
            foreach (var record in message.changedObjects)
            {
                if (!TeamForgeHierarchyState.TryFromRecord(record, out var state, out var error))
                {
                    TeamForgeDiagnostics.Warning($"Rejected Hierarchy applied message: {error}");
                    return;
                }
                if (!ValidatePrimitiveRecord(state, out error))
                {
                    PauseHierarchyRecovery(error);
                    return;
                }
                changed.Add(state);
            }

            if (message.kind == "create_object" && changed.Exists(row => row.PrefabChildScale || row.PrefabChildActive) &&
                message.serverRevision <= _appliedHierarchyRevision)
            {
                // An ordinary duplicate create can carry historical full rows
                // without a replay flag. Do not restore old child scales (or
                // their shared baseline) over a later edit. Unknown identity
                // is not a safe duplicate; preserve the local Scene for review.
                if (!ownPending && changed.TrueForAll(row =>
                    Authoritative.IsTombstoned(row.SceneId, row.ObjectId) ||
                    (Authoritative.TryGet(row.SceneId, row.ObjectId, out var current) &&
                     current.CreatedRevision == row.CreatedRevision && current.HierarchyRevision >= row.HierarchyRevision &&
                     current.PrefabPart == row.PrefabPart && current.PrefabChildScale == row.PrefabChildScale && current.PrefabChildActive == row.PrefabChildActive &&
                     current.PrefabAssetGuid == row.PrefabAssetGuid && current.PrefabSourceOrderHash == row.PrefabSourceOrderHash)))
                    return;
                PauseHierarchyRecovery("A historical Prefab child override receipt cannot be reconciled with the current Hierarchy.");
                return;
            }

            if (!ValidateNativePrimitiveBeforeApply(message, changed, out var nativeError))
            {
                PauseHierarchyRecovery(nativeError);
                return;
            }
            if (ownPending && (!ValidateRenameReceipt(message, changed, out var recoveryError) ||
                !ValidateReparentReceipt(message, changed, out recoveryError)))
            {
                PauseHierarchyRecovery(recoveryError);
                return;
            }

            var duplicatePrimitive = message.componentTopologyChanged && !ownPending &&
                IsAuthoritativelyApplied(message.sceneId, message.serverRevision);
            // Keep recording remote authority while the Scene is closed or
            // the deferred reopen still owns this native write.
            var playEdit = !ownPending && DeferPlayEdit(message, changed);
            // A different kind of commit can carry the same values in a
            // complete row. Do not replay that row onto the private copy.
            if (!playEdit && PlayEdits.Count > 0 &&
                (changed.Exists(row => PlayEdits.ContainsKey(Key(row.SceneId, row.ObjectId))) ||
                 Array.Exists(message.deletedObjectIds, id => PlayEdits.ContainsKey(Key(message.sceneId, id)))))
            {
                PauseHierarchyRecovery("A later change conflicted with an edit waiting for Edit Mode.");
                return;
            }
            if (!ownPending && !playEdit && WouldLoseReopenedEdit(message, changed))
            {
                PauseHierarchyRecovery("A shared deletion could discard edits in the reopened Scene. Your local Scene was kept for review.");
                return;
            }
            var deferWrite = playEdit || (!ownPending && !message.componentTopologyChanged && DeferRemoteSceneWrite(message));
            // A committed remote Prefab create that this Editor cannot apply
            // leaves its Hierarchy behind authority. Pause before any sibling
            // restoration or native creation, instead of simply reporting a
            // warning and allowing later local edits against the missing row.
            var remotePrefabCreate = !ownPending && !deferWrite && message.kind == "create_object" &&
                changed.Exists(row => !string.IsNullOrEmpty(row.PrefabAssetGuid) || row.PrefabChildScale || row.PrefabChildActive);
            if (remotePrefabCreate && !TryValidatePrefabRows(changed, out var prefabError))
            {
                _conflictCount += 1;
                PauseHierarchyRecovery(prefabError);
                TeamForgeDiagnostics.Warning(prefabError);
                return;
            }
            var applySibling = !deferWrite && ShouldApplySiblingReceipt(message, ownPending);
            if (applySibling && !ApplySiblingReceipt(message, changed, ownPending, out var siblingError))
            {
                PauseHierarchyRecovery(siblingError);
                return;
            }
            if (!duplicatePrimitive && !applySibling && !deferWrite &&
                (!ownPending || _pendingOperation.AuthorityBeforeLocalMutation))
            {
                var restoredSiblingGroup = false;
                try
                {
                    // A locally created native primitive is already present
                    // when its server-side create is approved. Validate the
                    // *complete* sibling group (Scene root or its shared
                    // parent's children) membership/order plus its exact before
                    // image instead of treating the single expected extra
                    // GameObject as an unrelated sibling-order draft.
                    var nativeChanges = WithoutChangedInstance(message, changed);
                    var canApply = IsPendingNativeCreationReceipt(message)
                        ? ValidateNativeCreationSiblingReceipt(message, changed, out nativeChanges, out var preserveError)
                        : PreserveSiblingBeforeRemoteApply(message, nativeChanges, out restoredSiblingGroup, out preserveError);
                    if (!canApply)
                    {
                        PauseHierarchyRecovery(preserveError);
                        return;
                    }
                    if (!ApplyRemoteAppliedMessage(message, nativeChanges, out var applyError))
                    {
                        _conflictCount += 1;
                        if (message.componentTopologyChanged || restoredSiblingGroup || remotePrefabCreate) PauseHierarchyRecovery(applyError);
                        else if (!_recoveryBlocked) SetStatus($"Hierarchy apply blocked: {applyError}");
                        TeamForgeDiagnostics.Warning(applyError);
                        RaiseChanged();
                        return;
                    }
                }
                catch (Exception exception) when (restoredSiblingGroup)
                {
                    PauseHierarchyRecovery("The remote Hierarchy change did not complete after restoring a sibling group. Its draft remains in Session Recovery.");
                    TeamForgeDiagnostics.Warning("Remote Hierarchy apply failed after sibling restoration: " + exception.GetType().Name);
                    return;
                }
            }

            if (duplicatePrimitive) return;

            foreach (var state in changed)
            {
                Authoritative.Upsert(state);
                AuthoritativeSceneIds.Add(state.SceneId);
                if (!playEdit && TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target))
                {
                    LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                    if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                    {
                        TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
                    }
                    if (ownPending && message.kind == "create_object") ShareComponentsOfCreated(state, target);
                }
                // Deleted here while its creation was on its way.
                else if (ownPending && message.kind == "create_object") LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = null;
            }
            // A shared value can refer to an object that is here only now.
            if (message.kind == "create_object") RetryWaitingComponentEdits();
            foreach (var deletedObjectId in message.deletedObjectIds)
            {
                Authoritative.Remove(message.sceneId, deletedObjectId, true);
                LocalObjectByKey.Remove(Key(message.sceneId, deletedObjectId));
                UnsafePrefabKeys.Remove(Key(message.sceneId, deletedObjectId));
                PrefabLinks.Forget(Key(message.sceneId, deletedObjectId));
                // Undone here before the Coordinator answered.
                if (ownPending && TeamForgeObjectIdentity.TryResolveGameObject(deletedObjectId, out _))
                    TeamForgeHierarchyIdentityRegistry.Forget(deletedObjectId);
                else TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(deletedObjectId);
            }
            ConfirmNativePrimitiveOrigin(message, changed);
            ConfirmSharedRenames(changed);
            ConfirmSharedReparents(changed);
            ConfirmSharedSiblingOrders();

            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(changed, message.sceneId, message.deletedObjectIds);
            if (_nativePrimitiveOrigin is { Accepted: true, ProjectedPendingPose: true } nativePose &&
                nativePose.OperationId == message.operationId)
            {
                nativePose.AcceptedTransformBaseline = TeamForgeTransformSyncService.CaptureNativePoseBaseline(
                    nativePose.Owner, nativePose.SceneId, nativePose.ObjectId, nativePose.Before.Transform);
                if (nativePose.AcceptedTransformBaseline == null)
                    PauseHierarchyRecovery("The native pose did not obtain its signed Transform baseline.");
            }
            ConfirmPrimitiveDeletes();
            _appliedHierarchyRevision = Math.Max(_appliedHierarchyRevision, message.serverRevision);
            if (message.componentTopologyChanged)
            {
                _appliedPrimitiveScene = message.sceneId;
                _appliedPrimitiveRevision = message.serverRevision;
                _appliedPrimitiveReplay = message.replayed;
            }
            if (ownPending)
            {
                var completed = _pendingOperation;
                if (_renamePending?.OperationId == completed.OperationId) _renamePending = null;
                if (_reparentPending?.OperationId == completed.OperationId) _reparentPending = null;
                if (_siblingPending?.OperationId == completed.OperationId) _siblingPending = null;
                PendingByRequestId.Remove(_pendingOperation.RequestId);
                _pendingOperation = null;
                _primitiveOperationJson = null;
                TeamForgeTransformSyncService.CompleteHierarchyReconciliation(
                    completed.SceneId,
                    completed.ObjectId);
            }
            SetStatus($"Hierarchy synchronized at revision {message.serverRevision}: {message.kind}.");
            _scanScheduled = true;
            RaiseChanged();
        }

        private static void HandleHierarchyConflict(HierarchyConflictMessage message)
        {
            if (message == null)
            {
                return;
            }
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            if (RefuseComponentEdits(message.requestId, message.reason, message.detail)) return;
            _conflictCount += 1;

            if (_pendingOperation != null &&
                (!string.IsNullOrWhiteSpace(message.operationId) && message.operationId == _pendingOperation.OperationId))
            {
                var rejected = _pendingOperation;
                PendingByRequestId.Remove(rejected.RequestId);
                _pendingOperation = null;
                if (SendsAgain(rejected, message)) return;
                if (MarkRenameForReview(rejected, "The Coordinator rejected the rename (" + message.reason + ").") ||
                    MarkReparentForReview(rejected, "The Coordinator rejected the reparent (" + message.reason + ").") ||
                    MarkSiblingForReview(rejected, "The Coordinator rejected the sibling move (" + message.reason + ").")) return;
                if (rejected.AuthorityBeforeLocalMutation)
                    RejectPrimitiveOperation(message.reason);
                else
                    RevertLastLocalHierarchyChange(rejected, message.reason);
            }
            else if (PendingSeeds.TryGetValue(message.requestId ?? string.Empty, out var rejectedSeed))
            {
                PendingSeeds.Remove(message.requestId);
                // A teammate can advance the revision while the batch is in flight.
                // Re-capture the still-clean Scene once at the newer revision, not forever.
                var retry = message.reason == "hierarchy_seed_revision_conflict" &&
                    message.serverRevision > rejectedSeed.BaseRevision &&
                    RetriedSeedSceneIds.Add(rejectedSeed.SceneId);
                if (!retry) RejectedSeedSceneIds.Add(rejectedSeed.SceneId);
                SetStatus(retry ? "Hierarchy baseline revision advanced; retrying the clean Scene after this batch." :
                    $"Hierarchy baseline seed conflicted ({message.reason}). Disconnect/reconnect after resolving the Scene state.");
                ResumeAfterSeedBatch();
            }
            else
            {
                SetStatus($"Hierarchy conflict ({message.reason}) at server revision {message.serverRevision}.");
            }
            TeamForgeDiagnostics.Warning(
                $"Hierarchy conflict {message.reason}: {message.detail} (server revision {message.serverRevision}).");
            RaiseChanged();
        }

        // A teammate's create, delete or move reached the Coordinator first,
        // and has been applied here before this answer. What is still
        // different in this Scene is sent again from there (#1143).
        private static bool SendsAgain(TeamForgePendingHierarchyOperation rejected, HierarchyConflictMessage message)
        {
            // Only when there was something newer to see, or it would go on forever.
            if (message.reason != "stale_revision" || _recoveryBlocked || message.serverRevision != Authority.SessionRevision) return false;
            switch (rejected.Kind)
            {
                case "create_object" when rejected.AuthorityBeforeLocalMutation:
                    // One made from TeamForge's own menu is not in the Scene yet.
                    if (_nativePrimitiveOrigin?.OperationId != rejected.OperationId) return false;
                    _nativePrimitiveOrigin = null;
                    _primitiveOperationJson = null;
                    break;
                case "delete_object" when rejected.AuthorityBeforeLocalMutation:
                    return false;
                case "create_object":
                case "delete_object":
                    break;
                case "reparent_object":
                    if (_reparentPending?.OperationId == rejected.OperationId)
                    {
                        if (!ReparentRecovery.TryGet(_reparentPending.Key, out var move) || move.needsReview) return false;
                        _reparentPending = null;
                    }
                    break;
                case "reorder_sibling":
                    if (_siblingPending?.OperationId == rejected.OperationId)
                    {
                        if (!SiblingRecovery.TryGet(_siblingPending.Key, out var order) || order.needsReview) return false;
                        _siblingPending = null;
                    }
                    break;
                default:
                    return false;
            }
            SetStatus($"A teammate's change came first; sharing this {rejected.Kind} again.");
            _scanScheduled = true;
            RaiseChanged();
            return true;
        }

        private static void OnProtocolErrorReceived(ProtocolErrorMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.requestId))
            {
                return;
            }
            if (RefuseComponentEdits(message.requestId, message.code, message.message)) return;
            if (PendingByRequestId.TryGetValue(message.requestId, out var pending))
            {
                PendingByRequestId.Remove(message.requestId);
                if (_pendingOperation?.RequestId == message.requestId)
                {
                    _pendingOperation = null;
                }
                _conflictCount += 1;
                if (MarkRenameForReview(pending, "The Coordinator rejected the rename (" + message.code + ").") ||
                    MarkReparentForReview(pending, "The Coordinator rejected the reparent (" + message.code + ").") ||
                    MarkSiblingForReview(pending, "The Coordinator rejected the sibling move (" + message.code + ").")) return;
                if (pending.AuthorityBeforeLocalMutation)
                {
                    RejectPrimitiveOperation(message.code);
                    return;
                }
                if (message.code == "component_sync_required" &&
                    !TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId))
                {
                    _colliderSceneReady = false;
                    SetStatus("Collider Scene admission is pending; the rejected local Hierarchy delta is preserved.");
                    return;
                }
                RevertLastLocalHierarchyChange(pending, message.code);
                return;
            }
            if (PendingSeeds.TryGetValue(message.requestId, out var rejectedSeed))
            {
                PendingSeeds.Remove(message.requestId);
                RejectedSeedSceneIds.Add(rejectedSeed.SceneId);
                _conflictCount += 1;
                SetStatus($"Hierarchy baseline seed rejected ({message.code}). Reconnect after resolving the Scene state.");
                ResumeAfterSeedBatch();
            }
        }

        private static void RevertLastLocalHierarchyChange(TeamForgePendingHierarchyOperation pending, string reason)
        {
            try
            {
                _suppressLocalChanges = true;
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    if (!TryRestoreRejectedTarget(pending.SceneId, pending.ObjectId, pending.Kind, out var error))
                    {
                        PauseHierarchyRecovery($"Local {pending.Kind} was rejected ({reason}); {error}");
                        return;
                    }
                }
                SetStatus(
                    $"Local {pending.Kind} was rejected ({reason}) and its authoritative target was restored. " +
                    "Review the authoritative Hierarchy before retrying.");
            }
            catch (Exception exception)
            {
                PauseHierarchyRecovery($"Local {pending.Kind} was rejected ({reason}); target recovery failed.");
                TeamForgeDiagnostics.Error($"Hierarchy target recovery failed: {exception.Message}");
            }
            finally
            {
                _suppressLocalChanges = false;
                _scanScheduled = !_recoveryBlocked;
                if (!_recoveryBlocked)
                    TeamForgeTransformSyncService.CompleteHierarchyReconciliation(pending.SceneId, pending.ObjectId);
            }
        }

        private static void ProcessOneLocalDifference()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                SetStatus("Hierarchy Sync is disabled in Play Mode.");
                return;
            }

            foreach (var pair in LocalObjectByKey)
            {
                var previous = pair.Value;
                if (previous == null || !previous.scene.IsValid() || !previous.scene.isLoaded)
                {
                    continue;
                }
                var parts = SplitKey(pair.Key);
                if (parts == null) continue;
                // A move can look like a delete in the origin and a create in the destination.
                // Check tracked objects even when one Scene is unadmitted or unsaved.
                if (!TryGetSceneId(previous.scene, out var currentSceneId) || currentSceneId != parts.Item1)
                {
                    _conflictCount += 1;
                    PauseHierarchyRecovery("Cross-Scene moves cannot be shared. Move the object back to its original Scene before reconnecting.");
                    return;
                }
            }

            if (!TryCaptureAllLoadedScenes(false, out var currentByScene, out var currentObjects, out var captureError))
            {
                SetStatus(captureError);
                return;
            }

            // A single Unity Undo group can delete objects in several additive Scenes.
            // Preflight the whole captured selection before publishing its first delete.
            TeamForgeHierarchyState pendingDelete = null;
            var waitingForDeletionPreflight = false;
            var deleteRootCount = 0;
            var deletionLockedByOther = false;
            foreach (var sceneId in AuthoritativeSceneIds)
            {
                if (!TeamForgeColliderSyncService.IsSceneEditReady(sceneId))
                {
                    _colliderSceneReady = false;
                    SetStatus("Waiting for Collider Scene admission before sharing local Hierarchy edits.");
                    if (currentByScene.ContainsKey(sceneId) &&
                        Authoritative.SceneSnapshot(sceneId).Exists(row => !currentObjects.ContainsKey(Key(sceneId, row.ObjectId))))
                        waitingForDeletionPreflight = true;
                    continue;
                }
                // Closing a Scene removes it from capture; it does not delete
                // its shared objects. A loaded empty Scene still has an entry.
                if (!currentByScene.TryGetValue(sceneId, out var current))
                {
                    continue;
                }
                var previous = Authoritative.SceneSnapshot(sceneId);
                var previousById = ToDictionary(previous);
                var currentById = ToDictionary(current);

                // Check every missing root in this Scene before sending the first ordinary delete.
                TeamForgeHierarchyState firstMissingRoot = null;
                HashSet<string> missingRootIds = null;
                HashSet<string> incompleteSiblingGroups = null;
                // A scan can fall between the Hierarchy and Collider frames.
                // The reserved local slots are not sibling reorder gestures.
                if (_nativePrimitiveOrigin is { Accepted: true, Following: not null } awaiting &&
                    awaiting.SceneId == sceneId && awaiting.Before.SiblingIndex < awaiting.SharedSiblings.Length)
                    incompleteSiblingGroups = new HashSet<string> { awaiting.Before.ParentObjectId };
                Dictionary<string, bool> localTrees = null;
                TeamForgeHierarchyState departing = null, movingPlacement = null;
                var multipleMoves = false;
                foreach (var state in previous)
                {
                    if (currentById.TryGetValue(state.ObjectId, out var live))
                    {
                        // Delete tombstones the Coordinator's entire subtree. A child moved
                        // out before this scan is still in it until the reparent is accepted.
                        if (!string.IsNullOrEmpty(state.ParentObjectId) && !currentById.ContainsKey(state.ParentObjectId))
                        {
                            PauseHierarchyRecovery("A moved child would be deleted with its former parent. Restore the parent and share the move before deleting it.");
                            return;
                        }
                        if (live.ParentObjectId != state.ParentObjectId)
                        {
                            if (departing != null) multipleMoves = true;
                            departing = state;
                            movingPlacement = live;
                        }
                        // Moving under a local-only tree can shift both its insertion
                        // group and the old group. Do not reorder normal empty creates:
                        // inspect only new trees containing an already shared object.
                        if (live.ParentObjectId != state.ParentObjectId && !string.IsNullOrEmpty(live.ParentObjectId) &&
                            !previousById.ContainsKey(live.ParentObjectId) && currentById.TryGetValue(live.ParentObjectId, out var root))
                        {
                            var remaining = currentById.Count;
                            while (!string.IsNullOrEmpty(root.ParentObjectId) && !previousById.ContainsKey(root.ParentObjectId) &&
                                currentById.TryGetValue(root.ParentObjectId, out var ancestor))
                            {
                                if (--remaining == 0)
                                {
                                    PauseHierarchyRecovery("The new parent's local identity chain is ambiguous.");
                                    return;
                                }
                                root = ancestor;
                            }
                            localTrees ??= new Dictionary<string, bool>();
                            if (!localTrees.TryGetValue(root.ObjectId, out var localOnly))
                            {
                                // The ancestor has children, so cannot be a native primitive.
                                localOnly = currentObjects.TryGetValue(Key(sceneId, root.ObjectId), out var owner) &&
                                    !CanShareAsHierarchyOnly(owner);
                                localTrees.Add(root.ObjectId, localOnly);
                            }
                            if (localOnly)
                            {
                                (incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                                incompleteSiblingGroups.Add(root.ParentObjectId);
                            }
                        }
                        continue;
                    }
                    // Each delete is committed separately. Check the missing descendants
                    // as well as the parent whose child list would change, before
                    // skipping rows covered by a deleted ancestor.
                    if (!deletionLockedByOther && Authority.Locks.Count != 0)
                        deletionLockedByOther = ParentLockedByOther(sceneId, state.ObjectId) ||
                            ParentLockedByOther(sceneId, state.ParentObjectId);
                    if (!string.IsNullOrEmpty(state.ParentObjectId) && !currentById.ContainsKey(state.ParentObjectId))
                    {
                        continue;
                    }
                    if (PrefabLinks.Retired.Contains(Key(sceneId, state.ObjectId)) && IsTreeLockedByOther(previous, state))
                    {
                        SetStatus($"'{state.Name}' became another kind of object here. It is shared once your teammate no longer has it selected.");
                        return;
                    }
                    if (UnsafePrefabKeys.Contains(Key(sceneId, state.ObjectId)) && !IsRemovedFromInstance(state))
                    {
                        if (IsGoneFromAsset(state))
                        {
                            (incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                            NoticeChangedPrefab();
                            continue;
                        }
                        RevertUnsafeLocalChange(
                            "An object inside a Prefab instance was deleted. Only a whole Prefab instance can be deleted from a shared Scene; undo the deletion or delete the instance from its root.",
                            state.SceneId,
                            state.ObjectId);
                        return;
                    }
                    if (firstMissingRoot == null)
                    {
                        firstMissingRoot = state;
                        missingRootIds = new HashSet<string>();
                    }
                    missingRootIds.Add(state.ObjectId);
                }
                if (firstMissingRoot != null)
                {
                    // The Collider of a built-in shape is deleted with it, which
                    // takes this Scene's Collider collaboration.
                    if (TeamForgeConnectionService.PrimitiveTemplateSyncAvailable && string.IsNullOrEmpty(ColliderEpochOf(sceneId)))
                    {
                        // A shared ancestor cannot need checking twice within this frozen snapshot.
                        var visited = new HashSet<string>();
                        foreach (var row in previous)
                        {
                            if (string.IsNullOrEmpty(row.PrimitiveTemplate)) continue;
                            var ancestor = row;
                            while (ancestor != null && visited.Add(ancestor.ObjectId))
                            {
                                if (missingRootIds.Contains(ancestor.ObjectId))
                                {
                                    PauseHierarchyRecovery("Restore the native deletion and use Delete Selected Shared Primitive for the shared shape.");
                                    return;
                                }
                                if (string.IsNullOrEmpty(ancestor.ParentObjectId)) break;
                                previousById.TryGetValue(ancestor.ParentObjectId, out ancestor);
                            }
                        }
                    }
                    deleteRootCount += missingRootIds.Count;
                    pendingDelete ??= firstMissingRoot;
                }
                // Keep the original one-operation order while checking later Scenes.
                if (pendingDelete != null) continue;

                Dictionary<string, int> prefabSlots = null;
                bool CountsLocalPrefab(TeamForgeHierarchyState row) =>
                    prefabSlots != null && prefabSlots.TryGetValue(row.ParentObjectId, out var first) && row.SiblingIndex >= first;
                // An unmodified instance of a Project Prefab is placed for everyone.
                var prefabPlacements = current.Count > previous.Count
                    ? FindPrefabPlacements(sceneId, current, previousById, currentById, currentObjects) : null;
                if (current.Count > previous.Count &&
                    !TryFindNewPrefabSlots(sceneId, current, previousById, currentById, currentObjects, prefabPlacements, out prefabSlots))
                {
                    PauseHierarchyRecovery("The local Prefab instance could not be distinguished from a shared object.");
                    return;
                }
                if (prefabSlots != null)
                {
                    var message = "The new Prefab instance and its new local parents were NOT shared. " +
                        (TeamForgeConnectionService.PrefabOverridesAvailable
                            ? "Only an instance of a Prefab in Assets whose changes TeamForge can send "
                            : "Only an instance of a Prefab in Assets with supported changes, placed outside other Prefab instances, ") +
                        "is shared with compatible Editors. Dependent placements stay local. " +
                        "Publish a saved Project baseline to include the Prefab.";
                    SetStatus(message);
                    if (!_componentOnlyCreationWarningIssued)
                    {
                        _componentOnlyCreationWarningIssued = true;
                        TeamForgeDiagnostics.Warning(message);
                    }
                    // A withheld move still occupies its old shared slot. Do
                    // not use shifted source indices in the create pass below.
                    if (departing != null)
                        foreach (var row in previous)
                            if (currentById.TryGetValue(row.ObjectId, out var live) && row.ParentObjectId != live.ParentObjectId &&
                                (CountsLocalPrefab(live) || (!string.IsNullOrEmpty(live.ParentObjectId) && !previousById.ContainsKey(live.ParentObjectId))))
                                (incompleteSiblingGroups ??= new HashSet<string>()).Add(row.ParentObjectId);
                }

                // A departing sibling is missing from local creation indices until
                // the move is acknowledged. Prefer the move only if the surviving
                // siblings on both sides are still in their original relative order.
                // Otherwise the insertion can turn one recoverable reorder into two.
                var deferDestinationCreate = false;
                var moveBeforeSiblingCreate = departing != null && !multipleMoves &&
                    (string.IsNullOrEmpty(movingPlacement.ParentObjectId) ||
                     previousById.ContainsKey(movingPlacement.ParentObjectId));
                if (moveBeforeSiblingCreate)
                {
                    var originCreate = false;
                    var destinationCreate = false;
                    var lastOrigin = -1;
                    var lastDestination = -1;
                    // Capture already sorts by parent and native sibling index.
                    foreach (var row in current)
                    {
                        if (row.ObjectId == departing.ObjectId) continue;
                        var origin = row.ParentObjectId == departing.ParentObjectId;
                        if (!origin && row.ParentObjectId != movingPlacement.ParentObjectId) continue;
                        if (!previousById.TryGetValue(row.ObjectId, out var prior))
                        {
                            if (origin)
                            {
                                originCreate = true;
                                continue;
                            }
                            // A later insertion already counts the incoming sibling.
                            // A native primitive receipt also requires that sibling
                            // to be present in the shared group before admission.
                            if (!destinationCreate && row.SiblingIndex > movingPlacement.SiblingIndex)
                            {
                                destinationCreate = true;
                                continue;
                            }
                            moveBeforeSiblingCreate = false;
                            break;
                        }
                        if (prior.SiblingIndex <= (origin ? lastOrigin : lastDestination))
                        {
                            moveBeforeSiblingCreate = false;
                            break;
                        }
                        if (origin) lastOrigin = prior.SiblingIndex;
                        else lastDestination = prior.SiblingIndex;
                    }
                    // Keep mixed insertions and multi-move batches on the existing path.
                    moveBeforeSiblingCreate &= (originCreate != destinationCreate);
                    deferDestinationCreate = moveBeforeSiblingCreate && destinationCreate;
                }

                HashSet<string> groupsWithUnsharedComponentSlots = null;
                Dictionary<string, int> lastSharedLocalSlots = null;
                HashSet<string> movingSharedSiblingGroups = null;
                bool InsertionCountsEarlierLocalComponent(TeamForgeHierarchyState state)
                {
                    if (groupsWithUnsharedComponentSlots?.Contains(state.ParentObjectId) != true) return false;
                    if (lastSharedLocalSlots == null)
                    {
                        lastSharedLocalSlots = new Dictionary<string, int>(StringComparer.Ordinal);
                        // Current rows are sorted by parent and native sibling index.
                        foreach (var row in current)
                        {
                            if (!previousById.TryGetValue(row.ObjectId, out var prior)) continue;
                            lastSharedLocalSlots[row.ParentObjectId] = row.SiblingIndex;
                            if (prior.ParentObjectId == row.ParentObjectId) continue;
                            (movingSharedSiblingGroups ??= new HashSet<string>(StringComparer.Ordinal)).Add(prior.ParentObjectId);
                            movingSharedSiblingGroups.Add(row.ParentObjectId);
                        }
                    }
                    if (movingSharedSiblingGroups?.Contains(state.ParentObjectId) == true) return true;
                    // The server clamps an append to the end of the shared list.
                    // Any insertion before a shared sibling would use a different
                    // slot if it counted the earlier local-only component tree.
                    return lastSharedLocalSlots.TryGetValue(state.ParentObjectId, out var last) &&
                        state.SiblingIndex < last;
                }

                // Create parents before children so every destination parent already exists authoritatively.
                foreach (var state in current)
                {
                    if (previousById.ContainsKey(state.ObjectId))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(state.ParentObjectId) && !previousById.ContainsKey(state.ParentObjectId))
                    {
                        continue;
                    }
                    PrefabPlacement placement = null;
                    if (!currentObjects.TryGetValue(Key(sceneId, state.ObjectId), out var target) ||
                        (IsUnsafePrefabContext(target) && prefabPlacements?.TryGetValue(state.ObjectId, out placement) != true))
                    {
                        if (target != null && CountsLocalPrefab(state) && !IsPrefabModeObject(target) &&
                            PrefabUtility.IsOutermostPrefabInstanceRoot(target)) continue;
                        if (IsNewInAsset(target))
                        {
                            (incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                            NoticeChangedPrefab();
                            continue;
                        }
                        RevertUnsafeLocalChange(
                            "Prefab instance/Prefab Mode Hierarchy creation is outside Phase 4 MVP scope.",
                            state.SceneId,
                            state.ObjectId);
                        return;
                    }
                    if (CountsLocalPrefab(state)) continue;
                    if (ParentLockedByOther(state.SceneId, state.ParentObjectId))
                    {
                        // Defer only the dependent insertion. The durable mover checks
                        // both parent locks below and archives the placement for review.
                        if (deferDestinationCreate && state.ParentObjectId == movingPlacement.ParentObjectId &&
                            TeamForgeConnectionService.HierarchyReparentRecoveryAvailable &&
                            TryRenameTarget(departing, out _)) continue;
                        RevertUnsafeLocalChange(
                            "Create was reverted because the destination parent is locked by another editor.",
                            state.SceneId,
                            state.ObjectId);
                        return;
                    }
                    // These local indices do not yet describe the shared sibling list.
                    if (incompleteSiblingGroups?.Contains(state.ParentObjectId) == true) continue;
                    if (InsertionCountsEarlierLocalComponent(state))
                    {
                        SetStatus("This insertion stays local because an earlier local-only object changes its shared sibling index.");
                        continue;
                    }
                    if (moveBeforeSiblingCreate && (state.ParentObjectId == departing.ParentObjectId ||
                        state.ParentObjectId == movingPlacement.ParentObjectId)) continue;
                    // Generic Hierarchy wire carries only Transform/name/parent. Sending a
                    // new native Cube/Prefab-like component tree through it would create an
                    // invisible/incomplete object on peers while appearing successful here.
                    // Keep the exact local work untouched until a component-aware,
                    // server-authorized operation can represent it.
                    if (placement != null)
                    {
                        SendOperation(PrefabPlacementOperation(state, placement));
                        return;
                    }
                    if (IsSharedAsPrimitive(target, state) || !CanShareAsHierarchyOnly(target))
                    {
                        // A plain earlier insert keeps its true index. A native
                        // M3 receipt still requires complete sibling membership.
                        if (prefabSlots?.ContainsKey(state.ParentObjectId) == true) continue;
                        // A native primitive uses the same signed M3
                        // authority/catalog as the explicit shared menu.
                        // Unsupported graphs remain local; no type name guessing.
                        if (TryShareNativePrimitive(state, target, out var primitiveError)) return;
                        (groupsWithUnsharedComponentSlots ??= new HashSet<string>(StringComparer.Ordinal))
                            .Add(state.ParentObjectId);
                        // A recognized primitive that could not be shared owes
                        // the user the exact reason; the generic notice below is
                        // for objects this build cannot represent at all.
                        if (!string.IsNullOrEmpty(primitiveError))
                        {
                            ReportNativePrimitiveShareFailure(state, target, primitiveError);
                            continue;
                        }
                        var message = TeamForgeConnectionService.ComponentEditsAvailable
                            ? "The new GameObject was NOT shared: it or an object under it has something TeamForge cannot share yet, " +
                              "such as a missing script. It stays as it is in your Scene."
                            : "The new local GameObject was NOT shared: ordinary Hierarchy Sync carries " +
                            "plain Transform (and, with compatible Editors, an empty RectTransform, a Directional, Point or " +
                            "Spot Light, a Camera, a Rigidbody or an Audio Source), not UI, Mesh, Renderer, Collider or other Components. " +
                            "Local objects are preserved. Publish a saved Project baseline for " +
                            "component-bearing objects. Default Cube, Sphere, Capsule, Cylinder and Built-in Plane or Quad " +
                            "can share through Unity’s 3D Object menu with compatible Editors.";
                        if (!_componentOnlyCreationWarningIssued)
                        {
                            _componentOnlyCreationWarningIssued = true;
                            SetStatus(message);
                            TeamForgeDiagnostics.Warning(message);
                        }
                        // Unsupported local objects stay local, but must not
                        // block independent supported edits in the same Scene.
                        continue;
                    }
                    SendOperation(CreateOperation("create_object", state, null));
                    return;
                }

                foreach (var currentState in current)
                {
                    if (!previousById.TryGetValue(currentState.ObjectId, out var previousState))
                    {
                        continue;
                    }
                    if (currentState.ParentObjectId != previousState.ParentObjectId)
                    {
                        if (CountsLocalPrefab(currentState))
                        {
                            SetStatus("A local Prefab changes this move's destination index. Preserve the Scene or undo the local placement.");
                            continue;
                        }
                        // New parents that could be shared were submitted above. Do not
                        // send a move to an unknown parent (missing_parent would undo
                        // local work), or let it starve unrelated edits in recovery mode.
                        if (!string.IsNullOrEmpty(currentState.ParentObjectId) &&
                            !previousById.ContainsKey(currentState.ParentObjectId) &&
                            currentObjects.TryGetValue(Key(sceneId, currentState.ObjectId), out var moving) &&
                            !HasPrefabDefinedPlacement(moving))
                        {
                            SetStatus("This move stays local because the new parent is not shared. Undo it or choose a shared parent to resume affected sibling edits.");
                            continue;
                        }
                        // The review of an interrupted move covers no place inside a Prefab instance.
                        if (TeamForgeConnectionService.HierarchyReparentRecoveryAvailable && TryRenameTarget(previousState, out var recoveryTarget) &&
                            !IsInPrefabInstance(previousState.ParentObjectId) && !IsInPrefabInstance(currentState.ParentObjectId))
                        {
                            if (SendDurableLocalReparent(currentState, previousState, recoveryTarget, deferDestinationCreate)) return;
                            if (!deferDestinationCreate || _recoveryBlocked || _pendingOperation != null ||
                                !_wasConnected || !_receivedSnapshot) return;
                            // An unsent/review-only move leaves *both* sibling lists
                            // provisional. Let independent edits through, not their
                            // incidental shifts or the insertion waiting on the move.
                            (incompleteSiblingGroups ??= new HashSet<string>()).Add(previousState.ParentObjectId);
                            incompleteSiblingGroups.Add(currentState.ParentObjectId);
                            continue;
                        }
                        if (RejectUnsafeParentEdit(currentObjects, currentState,
                            "Reparent was blocked by another editor's parent lock. Wait for the lock to be released."))
                        {
                            return;
                        }
                        SendOperation(CreateOperation("reparent_object", currentState, previousState));
                        return;
                    }
                }

                // Only independent edits may pass a held move. A later scan
                // naturally retries it after the destination becomes shared.
                bool TryGetSameParentState(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared) =>
                    previousById.TryGetValue(row.ObjectId, out shared) && row.ParentObjectId == shared.ParentObjectId;

                // A scan between native creation and Collider adoption is too
                // early for this object's rename, Active or settings operation.
                bool TryGetInspectorState(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared) =>
                    TryGetSameParentState(row, out shared) &&
                    !(_nativePrimitiveOrigin is { Accepted: true } creating &&
                      creating.SceneId == sceneId && creating.ObjectId == row.ObjectId);

                foreach (var currentState in current)
                {
                    if (!TryGetInspectorState(currentState, out var previousState))
                    {
                        continue;
                    }
                    if (currentState.Name != previousState.Name)
                    {
                        if (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && TryRenameTarget(previousState, out _))
                        {
                            if (SendDurableLocalRename(currentState, previousState)) return;
                            continue;
                        }
                        if (!ValidateEditableTarget(currentObjects, currentState, false, out var editError))
                        {
                            RevertUnsafeLocalChange(
                                editError,
                                currentState.SceneId,
                                currentState.ObjectId);
                            return;
                        }
                        SendOperation(CreateOperation("rename_object", currentState, previousState));
                        return;
                    }
                }

                foreach (var currentState in current)
                {
                    if (!TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                        !TryGetInspectorState(currentState, out var previousState) ||
                        string.IsNullOrEmpty(previousState.ActiveState) ||
                        string.IsNullOrEmpty(currentState.ActiveState) ||
                        currentState.ActiveState == previousState.ActiveState)
                    {
                        continue;
                    }
                    if (!ValidateEditableTarget(currentObjects, currentState, false, out var activeEditError))
                    {
                        RevertUnsafeLocalChange(activeEditError, currentState.SceneId, currentState.ObjectId);
                        return;
                    }
                    SendOperation(CreateOperation("set_active_state", currentState, previousState));
                    return;
                }

                foreach (var currentState in current)
                {
                    if (!TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                        !TryGetInspectorState(currentState, out var previousState) ||
                        !previousState.TracksObjectSettings || !currentState.TracksObjectSettings ||
                        (currentState.Tag == previousState.Tag && currentState.Layer == previousState.Layer &&
                         currentState.StaticFlags == previousState.StaticFlags))
                    {
                        continue;
                    }
                    if (!ValidateEditableTarget(currentObjects, currentState, false, out var settingsEditError))
                    {
                        RevertUnsafeLocalChange(settingsEditError, currentState.SceneId, currentState.ObjectId);
                        return;
                    }
                    SendOperation(CreateOperation("set_object_settings", currentState, previousState));
                    return;
                }

                if (TrySendComponentValueEdit(current, currentObjects, TryGetInspectorState)) return;

                // A retained local copy can become unsupported even between the
                // first Hierarchy ACK and Collider adoption. Never send an index
                // shift caused solely by such local slots as a shared reorder.
                // Both snapshots are sorted by parent and index. Walk each
                // affected group once; any ambiguity keeps the normal path.
                var sharedCursor = 0;
                bool OnlyLocalSlotsShifted(int index, out int end)
                {
                    var parent = current[index].ParentObjectId;
                    while (index > 0 && current[index - 1].ParentObjectId == parent) index--;
                    while (sharedCursor < previous.Count &&
                        string.CompareOrdinal(previous[sharedCursor].ParentObjectId, parent) < 0) sharedCursor++;
                    var start = sharedCursor;
                    for (end = index; end < current.Count && current[end].ParentObjectId == parent; end++)
                    {
                        var live = current[end];
                        if (live.SiblingIndex != end - index) return false;
                        if (!previousById.ContainsKey(live.ObjectId)) continue;
                        if (sharedCursor >= previous.Count) return false;
                        var shared = previous[sharedCursor];
                        if (shared.ParentObjectId != parent || shared.ObjectId != live.ObjectId ||
                            shared.SiblingIndex != sharedCursor - start) return false;
                        sharedCursor++;
                    }
                    return end - index > sharedCursor - start &&
                        (sharedCursor == previous.Count || previous[sharedCursor].ParentObjectId != parent);
                }

                for (var index = 0; index < current.Count; index++)
                {
                    var currentState = current[index];
                    if (!TryGetSameParentState(currentState, out var previousState))
                    {
                        continue;
                    }
                    if (currentState.SiblingIndex != previousState.SiblingIndex &&
                        incompleteSiblingGroups?.Contains(previousState.ParentObjectId) != true &&
                        prefabSlots?.ContainsKey(previousState.ParentObjectId) != true)
                    {
                        if (current.Count > previous.Count && OnlyLocalSlotsShifted(index, out var end))
                        {
                            index = end - 1;
                            continue;
                        }
                        if (TeamForgeConnectionService.HierarchySiblingRecoveryAvailable && !IsInPrefabInstance(previousState.ParentObjectId))
                        {
                            SendDurableLocalSibling(sceneId, previousState.ParentObjectId, previous);
                            return;
                        }
                        MoveBehindPart(previous, currentObjects, ref currentState, ref previousState);
                        if (RejectUnsafeParentEdit(currentObjects, currentState,
                            "Sibling reorder was blocked by another editor's parent lock. Wait for the lock to be released."))
                        {
                            return;
                        }
                        SendOperation(CreateOperation("reorder_sibling", currentState, previousState));
                        return;
                    }
                }
            }
            if (pendingDelete != null && !waitingForDeletionPreflight)
            {
                // Keep single deletes and locks acquired after this scan subject
                // to the Coordinator's normal per-operation authority checks.
                if (deleteRootCount > 1 && deletionLockedByOther)
                {
                    _conflictCount += 1;
                    PauseHierarchyRecovery("Deletions were not shared because another editor holds a lock on an affected object or parent.");
                    return;
                }
                var deletion = CreateOperation("delete_object", pendingDelete, null);
                deletion.prefabOverrides = UnsafePrefabKeys.Contains(Key(pendingDelete.SceneId, pendingDelete.ObjectId));
                if (TeamForgeConnectionService.PrimitiveTemplateSyncAvailable)
                    deletion.componentEpoch = ColliderEpochOf(pendingDelete.SceneId);
                SendOperation(deletion);
            }
        }

        // Empty where the Scene has no Collider collaboration.
        private static string ColliderEpochOf(string sceneId) =>
            TeamForgeColliderSyncService.SceneId == sceneId ? TeamForgeColliderSyncService.CurrentStructureEpoch ?? string.Empty : string.Empty;

        // An exact Cube or other primitive gets a Collider identity of its own
        // where the Scene has Collider collaboration.
        private static bool IsSharedAsPrimitive(GameObject root, TeamForgeHierarchyState state) =>
            TeamForgeConnectionService.PrimitiveTemplateSyncAvailable && root.TryGetComponent<Collider>(out _) &&
            !string.IsNullOrEmpty(ColliderEpochOf(state.SceneId)) &&
            TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(root, out _,
                TeamForgeConnectionService.HierarchyActiveStateAvailable ? state.ActiveState : string.Empty,
                TeamForgeConnectionService.HierarchyObjectSettingsAvailable ? state : null);

        private static bool CanShareAsHierarchyOnly(GameObject root)
        {
            if (root == null) return false;
            // The generic create operation cannot serialize any Component except
            // Transform. Check descendants too: otherwise a newly created parent
            // can commit while a visual child is silently omitted from its peers.
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                foreach (var component in transform.GetComponents<Component>())
                {
                    if (component == null) return false;
                    var type = component.GetType();
                    if (type == typeof(Transform)) continue;
                    // An empty UI container: every Editor in the Session builds it
                    // with a RectTransform and places it by its layout (#1143).
                    // Without that capability peers would build a plain GameObject.
                    if (type == typeof(RectTransform) && TeamForgeConnectionService.RectTransformCreateAvailable) continue;
                    // A Light, Camera, Rigidbody or Audio Source: every Editor
                    // builds it with the same Inspector values (#1143).
                    if (IsSharedComponentValuePart(component)) continue;
                    return false;
                }
            }
            return true;
        }

        // Even a Transform-only Prefab must not become an empty replica.
        // Find the first local-only slot in each list, including an unshared
        // enclosing tree. Do not change existing shared Prefab overrides.
        private static bool TryFindNewPrefabSlots(string sceneId, List<TeamForgeHierarchyState> current,
            Dictionary<string, TeamForgeHierarchyState> previousById, Dictionary<string, TeamForgeHierarchyState> currentById,
            Dictionary<string, GameObject> currentObjects, Dictionary<string, PrefabPlacement> placements,
            out Dictionary<string, int> slots)
        {
            slots = null;
            foreach (var added in current)
            {
                if (previousById.ContainsKey(added.ObjectId) || placements?.ContainsKey(added.ObjectId) == true ||
                    !currentObjects.TryGetValue(Key(sceneId, added.ObjectId), out var instance) ||
                    instance == null || !PrefabUtility.IsOutermostPrefabInstanceRoot(instance) || IsPrefabModeObject(instance)) continue;
                if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(instance, out var id) ||
                    id != added.ObjectId || Authoritative.IsTombstoned(sceneId, id) ||
                    !TeamForgeObjectIdentity.TryResolveGameObject(id, out var exact) || exact != instance ||
                    (TeamForgeObjectIdentity.TryGetGlobalObjectId(instance, out var saved) &&
                     previousById.ContainsKey(saved))) return false;

                slots ??= new Dictionary<string, int>(StringComparer.Ordinal);
                var child = added;
                while (true)
                {
                    var parent = child.ParentObjectId;
                    if (slots.TryGetValue(parent, out var first))
                    {
                        if (child.SiblingIndex < first) slots[parent] = child.SiblingIndex;
                        break; // The ancestors of this list have already been visited.
                    }
                    slots.Add(parent, child.SiblingIndex);
                    if (string.IsNullOrEmpty(parent) || previousById.ContainsKey(parent)) break;
                    if (!currentById.TryGetValue(parent, out child)) return false;
                }
            }
            return true;
        }

        private static HierarchyOperationMessage CreateOperation(
            string kind,
            TeamForgeHierarchyState current,
            TeamForgeHierarchyState previous)
        {
            var operationId = Guid.NewGuid().ToString("N");
            var requestId = Guid.NewGuid().ToString("N");
            var source = current ?? previous;
            var message = new HierarchyOperationMessage
            {
                type = "hierarchy_operation",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                operationId = operationId,
                userId = TeamForgeConnectionService.Settings.UserId,
                kind = kind,
                sceneId = source.SceneId,
                objectId = source.ObjectId,
                baseRevision = Authority.SessionRevision,
                name = current?.Name ?? string.Empty,
                parentObjectId = current?.ParentObjectId ?? string.Empty,
                siblingIndex = current?.SiblingIndex ?? 0,
            };
            if (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                (kind == "set_active_state" || kind == "create_object"))
            {
                // Explicit menu creations default to active; native copies carry activeSelf.
                message.activeState = string.IsNullOrEmpty(current?.ActiveState)
                    ? TeamForgeHierarchyState.Active : current.ActiveState;
            }
            if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && current != null && current.TracksObjectSettings &&
                (kind == "set_object_settings" || kind == "create_object"))
            {
                message.tag = current.Tag;
                message.layer = current.Layer;
                message.staticFlags = current.StaticFlags;
            }
            if (kind == "create_object" || kind == "reparent_object")
            {
                var transform = current.Transform;
                message.localPosition = transform.PositionDto();
                message.localRotation = transform.RotationDto();
                message.localScale = transform.ScaleDto();
                // A UI object's localPosition depends on this Editor's Game view.
                message.hasRectLayout = transform.HasRectLayout && TeamForgeConnectionService.RectTransformLayoutAvailable;
                if (message.hasRectLayout) message.rectLayout = transform.RectLayoutDto();
            }
            AddComponentValues(kind, current, message);
            return message;
        }

        private static void SendOperation(HierarchyOperationMessage message)
        {
            if (message == null) return;
            var pending = new TeamForgePendingHierarchyOperation(
                message.operationId,
                message.requestId,
                message.sceneId,
                message.objectId,
                message.kind);
            TrySendOperation(message, pending);
        }

        private static bool TrySendOperation(object message, TeamForgePendingHierarchyOperation pending)
        {
            if (_pendingOperation != null) return false;
            if (!TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId))
            {
                _colliderSceneReady = false;
                SetStatus("Waiting for Collider Scene admission; the local Hierarchy delta is preserved.");
                return false;
            }
            _pendingOperation = pending;
            PendingByRequestId[pending.RequestId] = pending;
            if (!TeamForgeConnectionService.SendHierarchy(message, "Hierarchy operation"))
            {
                PendingByRequestId.Remove(pending.RequestId);
                _pendingOperation = null;
                SetStatus("Hierarchy operation could not be sent; local change remains pending review.");
                return false;
            }
            SetStatus($"Waiting for authoritative {pending.Kind} acknowledgement.");
            RaiseChanged();
            return true;
        }

        private static bool ValidateEditableTarget(
            Dictionary<string, GameObject> currentObjects,
            TeamForgeHierarchyState state,
            bool changesPlacement,
            out string error)
        {
            error = string.Empty;
            if (!currentObjects.TryGetValue(Key(state.SceneId, state.ObjectId), out var target) || target == null)
            {
                error = "Hierarchy target is not loaded.";
                return false;
            }
            if (IsPrefabModeObject(target))
            {
                error = PrefabModeRefusal;
                return false;
            }
            if (changesPlacement && HasPrefabDefinedPlacement(target))
            {
                error = PrefabPlacementRefusal;
                return false;
            }
            if (Authority.Locks.TryGet(state.SceneId, state.ObjectId, out var lockState) &&
                lockState.ownerConnectionId != Authority.ConnectionId)
            {
                error = $"Hierarchy edit is locked by {lockState.ownerDisplayName}.";
                return false;
            }
            return true;
        }

        private static bool RejectUnsafeParentEdit(
            Dictionary<string, GameObject> currentObjects,
            TeamForgeHierarchyState state,
            string parentLockReason)
        {
            // Target validation and parent ownership are separate refusal
            // conditions. A successful target check returns an empty error.
            if (!ValidateEditableTarget(currentObjects, state, true, out var error))
            {
                RevertUnsafeLocalChange(error, state.SceneId, state.ObjectId);
                return true;
            }
            if (!ParentLockedByOther(state.SceneId, state.ParentObjectId)) return false;
            RevertUnsafeLocalChange(parentLockReason, state.SceneId, state.ObjectId);
            return true;
        }

        private static bool ParentLockedByOther(string sceneId, string parentObjectId)
        {
            return !string.IsNullOrWhiteSpace(parentObjectId) &&
                   Authority.Locks.TryGet(sceneId, parentObjectId, out var lockState) &&
                   lockState.ownerConnectionId != Authority.ConnectionId;
        }

        private static void RevertUnsafeLocalChange(
            string reason,
            string sceneId,
            string objectId)
        {
            _conflictCount += 1;
            try
            {
                _suppressLocalChanges = true;
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    // A local refusal may precede operation classification.
                    // Restore only a known live authoritative object; unknown
                    // creates/deleted objects require explicit user recovery.
                    if (!Authoritative.TryGet(sceneId, objectId, out var state) ||
                        !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null)
                    {
                        PauseHierarchyRecovery(reason);
                        return;
                    }
                    var kind = (!string.IsNullOrEmpty(state.ParentObjectId) && ResolveParent(state) == null) ||
                               target.transform.parent != ResolveParent(state)
                        ? "reparent_object"
                        : NameOf(target) != state.Name ? "rename_object"
                        : TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var authoritativeActive) &&
                          target.activeSelf != authoritativeActive ? "set_active_state"
                        : state.ObjectSettingsDiffer(target) ? "set_object_settings"
                        : ComponentValueEditKind(state, target) ?? "reorder_sibling";
                    if (!TryRestoreRejectedTarget(sceneId, objectId, kind, out var error))
                    {
                        PauseHierarchyRecovery(reason + " " + error);
                        return;
                    }
                }
                SetStatus(reason);
            }
            catch (Exception exception)
            {
                PauseHierarchyRecovery(reason + " Target recovery failed.");
                TeamForgeDiagnostics.Error($"Hierarchy target recovery failed: {exception.Message}");
            }
            finally
            {
                _suppressLocalChanges = false;
                _scanScheduled = !_recoveryBlocked;
                if (!_recoveryBlocked)
                    TeamForgeTransformSyncService.CompleteHierarchyReconciliation(sceneId, objectId);
            }
        }

        private static void PauseHierarchyRecovery(string detail)
        {
            _recoveryBlocked = true;
            _scanScheduled = false;
            SetStatus(detail + " Hierarchy is paused. Preserve/review local changes, use manual Undo if appropriate, then disconnect/reconnect.");
        }

        internal static void ObserveAuthoritativeTransform(string sceneId, string objectId, TeamForgeTransformState transform, long revision)
        {
            if (!_wasConnected || !_receivedSnapshot || _recoveryBlocked || transform == null ||
                !Authoritative.TryGet(sceneId, objectId, out var state) || revision < state.HierarchyRevision)
                return;
            if (TeamForgeAnimationPreview.IsOn && TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) &&
                TeamForgeAnimationPreview.DrivesPose(target)) HoldForPreview(Key(sceneId, objectId));
            state.Transform = transform.Clone();
            Authoritative.Upsert(state);
        }

        private static Transform ResolveParent(TeamForgeHierarchyState state)
        {
            return !string.IsNullOrEmpty(state.ParentObjectId) &&
                   TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out var parent) && parent != null
                ? parent.transform : null;
        }

        private static bool TryRestoreRejectedTarget(string sceneId, string objectId, string kind, out string error)
        {
            error = "Exact live target recovery is unavailable; no arbitrary Undo or object reconstruction was attempted.";
            if (kind != "rename_object" && kind != "reparent_object" && kind != "reorder_sibling" &&
                kind != "set_active_state" && kind != "set_object_settings" && ComponentValueTypeOf(kind) == null) return false;
            if (!Authoritative.TryGet(sceneId, objectId, out var state) ||
                !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null ||
                !TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != sceneId ||
                IsPrefabModeObject(target) ||
                ((kind == "reparent_object" || kind == "reorder_sibling") && HasPrefabDefinedPlacement(target))) return false;

            if (kind == "set_active_state")
            {
                if (!TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var activeSelf)) return false;
                Undo.ClearUndo(target);
                target.SetActive(activeSelf);
                if (PrefabUtility.IsPartOfPrefabInstance(target))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                EditorSceneManager.MarkSceneDirty(target.scene);
                error = string.Empty;
                return true;
            }

            if (ComponentValueTypeOf(kind) != null)
            {
                if (!TryRestoreComponentValues(kind, state, target)) return false;
                error = string.Empty;
                return true;
            }

            if (kind == "set_object_settings")
            {
                if (!state.TracksObjectSettings || !state.CanApplyObjectSettings(out error)) return false;
                Undo.ClearUndo(target);
                state.ApplyObjectSettings(target);
                if (PrefabUtility.IsPartOfPrefabInstance(target))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                EditorSceneManager.MarkSceneDirty(target.scene);
                return true;
            }

            var parent = ResolveParent(state);
            if (kind != "rename_object")
            {
                if (!string.IsNullOrEmpty(state.ParentObjectId) && parent == null) return false;
                if (parent != null &&
                    (parent == target.transform || parent.IsChildOf(target.transform) ||
                     !TryGetSceneId(parent.gameObject.scene, out var parentSceneId) || parentSceneId != sceneId ||
                     IsUnsafePrefabContext(parent.gameObject))) return false;
                if (kind == "reorder_sibling" && target.transform.parent != parent) return false;
                if (kind == "reparent_object" && state.Transform == null) return false;
            }

            // Clear only the affected object's stale history. Never traverse
            // the global stack: newer unrelated edits and their Undo survive.
            if (kind == "rename_object")
            {
                Undo.ClearUndo(target);
                target.name = state.Name;
                RecordPrefabOverride(target, target);
            }
            else
            {
                Undo.ClearUndo(target.transform);
                if (kind == "reparent_object")
                {
                    target.transform.SetParent(parent, false);
                    state.Transform.WritePose(target.transform);
                    TeamForgeTransformSyncService.ConfirmHierarchyRecoveryTransform(sceneId, objectId, state.Transform);
                }
                target.transform.SetSiblingIndex(state.SiblingIndex);
                RecordPrefabOverride(target.transform, target);
            }
            EditorSceneManager.MarkSceneDirty(target.scene);
            error = string.Empty;
            return true;
        }

        private static bool TryCaptureAllLoadedScenes(
            bool seedMode,
            out Dictionary<string, List<TeamForgeHierarchyState>> byScene,
            out Dictionary<string, GameObject> objects,
            out string error)
        {
            byScene = new Dictionary<string, List<TeamForgeHierarchyState>>(StringComparer.Ordinal);
            objects = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path))
                {
                    continue;
                }
                if (!TryCaptureScene(scene, seedMode, out var states, out var localObjects, out error))
                {
                    return false;
                }
                if (!TryGetSceneId(scene, out var sceneId))
                {
                    error = "Loaded Scene GUID could not be resolved.";
                    return false;
                }
                byScene[sceneId] = states;
                foreach (var pair in localObjects)
                {
                    objects[pair.Key] = pair.Value;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool TryCaptureScene(
            Scene scene,
            bool seedMode,
            out List<TeamForgeHierarchyState> states,
            out Dictionary<string, GameObject> localObjects,
            out string error)
        {
            states = new List<TeamForgeHierarchyState>();
            localObjects = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            if (!TryGetSceneId(scene, out var sceneId))
            {
                error = "Scene must be loaded and saved before Hierarchy Sync can identify it.";
                return false;
            }

            var gameObjects = new List<GameObject>();
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    if (PrefabStageUtility.GetPrefabStage(transform.gameObject) == null)
                    {
                        gameObjects.Add(transform.gameObject);
                    }
                }
            }

            var renewed = new HashSet<GameObject>();
            if (!seedMode)
            {
                RenewConvertedObjects(scene, sceneId, renewed);
                foreach (var target in LastShared.BroughtBack)
                    if (target != null && target.scene == scene) renewed.Add(target);
                LastShared.BroughtBack.ExceptWith(renewed);
            }
            var idsByEntity = new Dictionary<EntityId, string>();
            foreach (var gameObject in gameObjects)
            {
                string objectId;
                if (seedMode)
                {
                    if (!TeamForgeObjectIdentity.TryGetGlobalObjectId(gameObject, out objectId))
                    {
                        error = $"Saved baseline object '{gameObject.name}' has no stable GlobalObjectId.";
                        return false;
                    }
                }
                else if (TeamForgeObjectIdentity.TryGetGlobalObjectId(gameObject, out var globalObjectId) &&
                         Authoritative.Contains(sceneId, globalObjectId) && !PrefabLinks.Retired.Contains(Key(sceneId, globalObjectId)))
                {
                    objectId = globalObjectId;
                }
                else if (TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(gameObject, out var logicalId))
                {
                    objectId = logicalId;
                }
                else
                {
                    objectId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(gameObject);
                }
                // The Session never uses a deleted identity again. Deleting
                // something and undoing that makes a new object for everyone.
                if (!seedMode && Authoritative.IsTombstoned(sceneId, objectId))
                {
                    TeamForgeHierarchyIdentityRegistry.Forget(objectId);
                    objectId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(gameObject);
                    renewed.Add(gameObject);
                }
                idsByEntity[gameObject.GetEntityId()] = objectId;
            }

            if (renewed.Count != 0) NoteReferencesTo(renewed);
            foreach (var gameObject in gameObjects)
            {
                var objectId = idsByEntity[gameObject.GetEntityId()];
                var parent = gameObject.transform.parent;
                var parentObjectId = string.Empty;
                if (parent != null && !idsByEntity.TryGetValue(parent.gameObject.GetEntityId(), out parentObjectId))
                {
                    error = $"Parent identity for '{gameObject.name}' could not be resolved.";
                    return false;
                }
                Authoritative.TryPeekByKey(Key(sceneId, objectId), out var shared);
                var state = new TeamForgeHierarchyState
                {
                    SceneId = sceneId,
                    ObjectId = objectId,
                    Name = NameOf(gameObject),
                    ParentObjectId = parentObjectId ?? string.Empty,
                    SiblingIndex = gameObject.transform.GetSiblingIndex(),
                    Transform = OwnPose(gameObject, shared),
                    CreatedRevision = 0,
                    HierarchyRevision = Authority.SessionRevision,
                    // Report it only when negotiated; the server refuses it otherwise.
                    ActiveState = TeamForgeConnectionService.HierarchyActiveStateAvailable
                        ? shared != null && TeamForgeAnimationPreview.DrivesActive(gameObject)
                            ? shared.ActiveState : TeamForgeHierarchyState.ActiveStateOf(gameObject) : string.Empty,
                };
                if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable) state.CaptureObjectSettings(gameObject);
                CaptureComponentValues(state, gameObject);
                states.Add(state);
                var key = Key(sceneId, objectId);
                localObjects[key] = gameObject;
                if (HasPrefabDefinedPlacement(gameObject))
                {
                    UnsafePrefabKeys.Add(key);
                }
                else
                {
                    UnsafePrefabKeys.Remove(key);
                }
            }

            states.Sort(CompareHierarchyStates);
            error = string.Empty;
            return true;
        }

        private static void ResumeSeedScanInEditMode(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredEditMode) return;
            RestorePlayEdits();
            ObserveSelectedComponents();
            if (!_retrySeedScanInEditMode) return;
            _retrySeedScanInEditMode = false;
            TrySeedMissingCleanScenes();
        }

        private static void TrySeedMissingCleanScenes()
        {
            if (!_wasConnected || !_receivedSnapshot || _recoveryBlocked || PendingSeeds.Count >= MaximumPendingSeedRequests)
            {
                return;
            }
            // A reconnect snapshot, an opened Scene or a seed ACK can reach
            // this path without ProcessOneLocalDifference's Play Mode guard.
            // Remember only the need to scan, never the runtime GameObjects.
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                _retrySeedScanInEditMode = true;
                return;
            }

            for (var index = 0; index < SceneManager.sceneCount && PendingSeeds.Count < MaximumPendingSeedRequests; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path) || scene.isDirty ||
                    !TryGetSceneId(scene, out var sceneId) || AuthoritativeSceneIds.Contains(sceneId) ||
                    RejectedSeedSceneIds.Contains(sceneId) || SeedRequestExists(sceneId))
                {
                    continue;
                }
                if (SeedWaitsForPreview(scene.name)) return;
                if (!TryCaptureScene(scene, true, out var states, out var objects, out var error))
                {
                    TeamForgeDiagnostics.Warning($"Hierarchy baseline seed skipped for '{scene.name}': {error}");
                    continue;
                }
                var requestId = Guid.NewGuid().ToString("N");
                var message = new HierarchySeedMessage
                {
                    type = "hierarchy_seed",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = requestId,
                    userId = TeamForgeConnectionService.Settings.UserId,
                    sceneId = sceneId,
                    baseRevision = Authority.SessionRevision,
                    objects = states.ConvertAll(state => state.ToRecord()).ToArray(),
                };
                if (!TeamForgeConnectionService.SendHierarchy(message, "Hierarchy baseline seed"))
                {
                    return;
                }
                PendingSeeds[requestId] = new SeedRequest(
                    sceneId, message.baseRevision, states, objects, EditorApplication.timeSinceStartup);
                SetStatus($"Seeding clean Hierarchy baseline for '{scene.name}'.");
            }
        }

        private static void CheckSeedReplyDelay(double now)
        {
            // A missing reply is not a refusal. Keep the exact request in flight
            // so a late result can still resolve it without repeating the seed.
            var delayed = false;
            foreach (var pending in PendingSeeds.Values)
            {
                if (now - pending.SentAt < SeedReplyDelaySeconds) continue;
                delayed = true;
                break;
            }
            if (delayed == _seedReplyDelayed) return;
            _seedReplyDelayed = delayed;
            SeedReplyDelayChanged?.Invoke();
            RaiseChanged();
        }

        private static bool SeedRequestExists(string sceneId)
        {
            foreach (var pending in PendingSeeds.Values)
            {
                if (pending.SceneId == sceneId)
                {
                    return true;
                }
            }
            return false;
        }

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
                if (scene.isDirty && TryGetSceneId(scene, out var sceneId)) edited.Add(sceneId);
            }
            // A server tombstone is authoritative even if this Editor was offline long enough to
            // dirty the stale local object. Apply only tombstone deletes before the dirty-scene
            // safety gate; live objects are still protected from silent overwrite below.
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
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

                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                    {
                        var target = transform.gameObject;
                        if (PrefabStageUtility.GetPrefabStage(target) != null)
                        {
                            continue;
                        }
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

                        error =
                            $"Scene '{scene.name}' contains clean local object '{target.name}' that is not in the authoritative " +
                            "Hierarchy snapshot. TeamForge will not guess identity or duplicate the object; open the matching " +
                            "Project baseline or start a new Hierarchy session.";
                        return false;
                    }
                }

                // A clean Scene can also be missing a saved object. Check all loaded
                // Scenes before the first live write, not after clearing another
                // object's Undo. Logical creations and tombstones need no saved row.
                if (authoritativeIds.Count == 0) continue;
                foreach (var state in states)
                {
                    if (state.SceneId != sceneId || !authoritativeIds.Contains(state.ObjectId) ||
                        TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) continue;
                    error = $"Saved baseline object {ShortId(state.ObjectId)} is missing locally; open the matching Project baseline and reconnect.";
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
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    var target = transform.gameObject;
                    if (PrefabStageUtility.GetPrefabStage(target) != null)
                    {
                        continue;
                    }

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
                var siblingChanged = target.transform.GetSiblingIndex() != state.SiblingIndex;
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
            if (!TryDestroyDeletedObjects(rows,
                    "Tombstone target Scene identity does not match the authoritative snapshot.",
                    out var destroyedIds, out error)) return false;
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
            foreach (var row in sceneAndObjectIds)
            {
                if (!TeamForgeObjectIdentity.TryResolveGameObject(row.Value, out var target) || target == null) continue;
                if (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != row.Key)
                {
                    error = sceneMismatchError;
                    return false;
                }
                destroyedIds.Add(row.Value);
                if (named.Add(target)) targets.Add(target);
            }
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
                    (target.transform.childCount == 0 && !PrefabUtility.IsPartOfPrefabInstance(target))) continue;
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
                    if (!TryApplyAuthoritativeTombstones(tombstones, out error))
                    {
                        return false;
                    }

                    // A Session Scene that is not open here keeps its shared
                    // state in the model and is brought up to it when opened.
                    var remaining = states.FindAll(state => TryFindLoadedScene(state.SceneId, out _));
                    if (!TryValidatePrefabRows(remaining, out error)) return false;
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

        private static bool ApplyRemoteAppliedMessage(
            HierarchyAppliedMessage message,
            List<TeamForgeHierarchyState> changed,
            out string error)
        {
            if (changed.Exists(TeamForgeTransformSyncService.ConflictsWithOwnedPlayPlacement) ||
                Array.Exists(message.deletedObjectIds, objectId =>
                    TeamForgeTransformSyncService.IsHoldingOwnedPlaySnapshotPose(message.sceneId, objectId)))
            {
                error = "A teammate moved or deleted the object with an unresolved Edit pose. Keep a local copy before reconnecting.";
                return false;
            }
            if (message.componentTopologyChanged && message.deletedObjectIds.Length > 0 &&
                !ValidatePrimitiveDeletionFrame(message, out error)) return false;
            if (message.kind == "create_object" && !TryValidatePrefabRows(changed, out error)) return false;
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    var siblingShift = LiveSiblingShift(message, changed);
                    var groupMove = IsolatedGroupMove(message, changed) || IsolatedSiblingReorder(message, changed);
                    var deleted = new List<KeyValuePair<string, string>>();
                    foreach (var deletedObjectId in message.deletedObjectIds)
                        deleted.Add(new KeyValuePair<string, string>(message.sceneId, deletedObjectId));
                    if (!TryDestroyDeletedObjects(deleted, "Remote delete target changed Scene ownership locally.",
                            out _, out error)) return false;

                    foreach (var state in GetRemotePlacementApplyOrder(message, changed))
                    {
                        if (KeepsUnsentPlacement(message, state)) continue;
                        var applyTransform =
                            (message.kind == "create_object" || message.kind == "reparent_object") &&
                            (state.ObjectId == message.objectId ||
                             (state.PrefabPart && message.kind == "create_object" && TeamForgeConnectionService.PrefabOverridesAvailable));
                        var liveRename = message.kind == "rename_object" && !message.replayed &&
                            !message.componentTopologyChanged && message.deletedObjectIds.Length == 0 &&
                            changed.Count == 1 && state.SceneId == message.sceneId;
                        var liveObjectEdit = state.ObjectId == message.objectId &&
                            (liveRename || message.kind == "set_active_state" || message.kind == "set_object_settings")
                            ? message.kind : null;
                        var isolatedBefore = changed.Count == 1 &&
                            (liveObjectEdit != null || (applyTransform && message.kind == "reparent_object")) &&
                            !ParentLockedByOther(state.SceneId, state.ObjectId)
                            ? IsolatedObjectEditBaseline(message, state) : null;
                        // Only a fresh flag-only receipt can safely distinguish unchanged
                        // values in the full row from an independent, still-unsent edit.
                        var freshInspectorEdit = liveObjectEdit != null && isolatedBefore != null && isolatedBefore.Name == state.Name &&
                            _receivedSnapshot && !EditorApplication.isPlayingOrWillChangePlaymode &&
                            message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision == message.baseRevision;
                        if (!EnsureAndApplyObjectCore(state, out var target, out error, applyTransform, false,
                                liveObjectEdit, isolatedBefore, freshInspectorEdit, siblingShift, groupMove,
                                message.kind == "create_object"))
                        {
                            return false;
                        }
                        LocalObjectByKey[Key(state.SceneId, state.ObjectId)] = target;
                    }
                    if (!KeepsPrefabOrder(changed, out error)) return false;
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

        // An object this Editor deleted, or is moving to another parent, while
        // a teammate's edit was on its way: the row is not the reason to build
        // it again or to move it back. The next scan shares what was done here.
        private static bool KeepsUnsentPlacement(HierarchyAppliedMessage message, TeamForgeHierarchyState row)
        {
            var key = Key(row.SceneId, row.ObjectId);
            if (!string.IsNullOrEmpty(row.PrimitiveTemplate) || !_receivedSnapshot ||
                !Authoritative.TryPeekByKey(key, out var shared) || !LocalObjectByKey.TryGetValue(key, out var known)) return false;
            if (known == null)
                return (PrefabLinks.Retired.Contains(key) || !TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out _)) &&
                    TryFindLoadedScene(row.SceneId, out _);
            return row.ObjectId != message.objectId && row.ParentObjectId == shared.ParentObjectId &&
                _pendingOperation is { Kind: "reparent_object" } moving && moving.SceneId == row.SceneId && moving.ObjectId == row.ObjectId;
        }

        // Both creating and deleting a sibling can send unchanged names and
        // Inspector values for the entire shifted suffix. Prove the placement
        // while the original native sibling group still exists.
        private static int LiveSiblingShift(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if ((message.kind != "create_object" && message.kind != "delete_object") ||
                !CanKeepSiblingEdits(message, changed)) return 0;
            if (message.kind == "delete_object") return IsLiveRemoval(message, changed) ? -1 : 0;
            return IsLiveInsertion(message, changed) ? 1 : 0;
        }

        private static bool CanKeepSiblingEdits(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (changed.Count == 0 || message.replayed || !SnapshotReady ||
                !_wasConnected || EditorApplication.isPlayingOrWillChangePlaymode ||
                !AuthoritativeSceneIds.Contains(message.sceneId) || ReopenedSceneIds.Contains(message.sceneId) ||
                !TeamForgeColliderSyncService.IsSceneEditReady(message.sceneId) ||
                message.serverRevision <= _appliedHierarchyRevision || message.baseRevision != message.serverRevision - 1 ||
                Authority.SessionRevision != message.baseRevision || !TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                !TeamForgeConnectionService.HierarchyObjectSettingsAvailable) return false;

            // A pending edit may be independent of the entire changed range.
            // Keep its own reply path and never merge pending placement or topology.
            var pending = _pendingOperation;
            if (pending == null) return true;
            if (!CanIsolatePendingScene(pending, message) || !IndependentPendingObjectEdit(pending, message) ||
                changed.Exists(row => row.ObjectId == pending.ObjectId)) return false;

            if (!message.componentTopologyChanged) return true;
            // Only a primitive insertion or single leaf removal can shift these
            // siblings. The unrelated request must not target their parent.
            if (pending.ObjectId == changed[0].ParentObjectId ||
                (message.kind != "create_object" && (message.kind != "delete_object" || message.deletedObjectIds.Length != 1)))
                return false;

            // An ordinary rename is also object-local. If tracked, require its
            // original live recovery binding; reviewed submissions stay excluded.
            if (pending.Kind != "rename_object" || !TeamForgeConnectionService.HierarchyRenameRecoveryAvailable) return true;
            return !string.IsNullOrEmpty(_renamePending?.Key) &&
                TryRecoveryRenameTarget(_renamePending.Key, out var row, out _, out _, out _) &&
                !row.needsReview && row.operationId == pending.OperationId && row.authorityEpoch == _renameAuthorityEpoch &&
                row.sceneId == pending.SceneId && row.objectId == pending.ObjectId;
        }

        // With negotiated recovery, ApplySiblingReceipt already moves only the
        // Transform. Otherwise a fresh reorder sends full rows for one contiguous
        // range. Prove that only indices changed before moving the first object.
        private static bool IsolatedSiblingReorder(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.kind != "reorder_sibling" || TeamForgeConnectionService.HierarchySiblingRecoveryAvailable ||
                changed.Count < 2 || message.componentTopologyChanged || message.deletedObjectIds.Length != 0 ||
                !CanKeepSiblingEdits(message, changed)) return false;
            var first = changed[0];
            if (ParentLockedByOther(message.sceneId, first.ParentObjectId) ||
                !TryFindPlacementParent(message.sceneId, first.ParentObjectId, out _, out var parent)) return false;

            // The mover lands at one end; every other row shifts one slot in
            // the opposite direction. Rows arrive sorted by the final index.
            // Leave the whole range on its ordinary path on any peer lease,
            // even if the sender and lease holder have the same public user ID.
            var forward = first.ObjectId != message.objectId;
            var mover = forward ? changed.Count - 1 : 0;
            var step = forward ? -1 : 1;
            for (var i = 0; i < changed.Count; i++)
            {
                var row = changed[i];
                var shift = i == mover ? -step * (changed.Count - 1) : step;
                if ((row.ObjectId == message.objectId) != (i == mover) || row.SceneId != message.sceneId ||
                    row.ParentObjectId != first.ParentObjectId || row.SiblingIndex != first.SiblingIndex + i ||
                    row.HierarchyRevision != message.serverRevision || !TryRenameTarget(row, out var target) ||
                    target.transform.parent != parent || target.transform.GetSiblingIndex() != row.SiblingIndex - shift ||
                    !OnlyShiftedSibling(row, target, shift) ||
                    TeamForgeTransformState.Capture(target.transform)?.ApproximatelyEquals(row.Transform) != true) return false;
            }
            return true;
        }

        // Reopen preflight remains limited to a single saved leaf.
        private static bool IsLiveLeafRemoval(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed) =>
            !message.componentTopologyChanged && message.deletedObjectIds.Length == 1 && IsLiveRemoval(message, changed);

        // Retiring one shared primitive also retires its Collider. In the
        // hierarchy it still occupies just one slot. Never infer a simple
        // displacement from an arbitrary component topology transaction.
        private static bool IsPrimitiveLeafRemoval(HierarchyAppliedMessage message, TeamForgeHierarchyState removed) =>
            message.deletedObjectIds.Length == 1 && TeamForgeHierarchyIdentityRegistry.IsLogicalId(removed.ObjectId) &&
            TeamForgePrimitiveTemplateRuntime.IsTemplate(removed.PrimitiveTemplate) && ValidatePrimitiveRecord(removed, out _);

        private static bool IsLiveRemoval(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.deletedObjectIds.Length == 0 || message.deletedObjectIds[0] != message.objectId) return false;
            var key = Key(message.sceneId, message.objectId);
            if (!Authoritative.TryPeekByKey(key, out var removed) ||
                (message.componentTopologyChanged ? !IsPrimitiveLeafRemoval(message, removed) : !string.IsNullOrEmpty(removed.PrimitiveTemplate)) ||
                !TryRenameTarget(removed, out var target) || !LocalObjectByKey.TryGetValue(key, out var known) ||
                known != target || !MatchesRemovedTree(message, target) ||
                ParentLockedByOther(message.sceneId, removed.ParentObjectId) ||
                !TryFindPlacementParent(message.sceneId, removed.ParentObjectId, out _, out var parent) ||
                target.transform.parent != parent || target.transform.GetSiblingIndex() != removed.SiblingIndex) return false;
            var count = parent == null ? target.scene.rootCount : parent.childCount;
            if (count - removed.SiblingIndex - 1 != changed.Count) return false;
            for (var i = 0; i < changed.Count; i++)
            {
                var row = changed[i];
                var priorIndex = removed.SiblingIndex + i + 1;
                var rowKey = Key(row.SceneId, row.ObjectId);
                if (row.SceneId != message.sceneId || row.ParentObjectId != removed.ParentObjectId ||
                    row.SiblingIndex != priorIndex - 1 || row.HierarchyRevision != message.serverRevision ||
                    !Authoritative.TryPeekByKey(rowKey, out var prior) || prior.ParentObjectId != row.ParentObjectId ||
                    prior.SiblingIndex != priorIndex || prior.CreatedRevision != row.CreatedRevision ||
                    !LocalObjectByKey.TryGetValue(rowKey, out var current) || current == null || current.scene != target.scene ||
                    current.transform.parent != parent || current.transform.GetSiblingIndex() != priorIndex) return false;
            }
            return true;
        }

        // A whole saved branch occupies just one slot in its parent's list.
        // Only infer that shift for an exact, parent-first Coordinator receipt.
        // TryDestroyDeletedObjects still independently validates the deletion.
        private static bool MatchesRemovedTree(HierarchyAppliedMessage message, GameObject root)
        {
            var ids = message.deletedObjectIds;
            if (ids.Length == 1) return root.transform.childCount == 0;
            var members = new Dictionary<string, Transform>(StringComparer.Ordinal) { [message.objectId] = root.transform };
            var remaining = ids.Length - 1 - root.transform.childCount;
            for (var i = 1; i < ids.Length; i++)
            {
                var id = ids[i];
                if (remaining < 0 || string.IsNullOrEmpty(id) || members.ContainsKey(id) || id == _pendingOperation?.ObjectId)
                    return false;
                var key = Key(message.sceneId, id);
                if (!Authoritative.TryPeekByKey(key, out var row) || !string.IsNullOrEmpty(row.PrimitiveTemplate) ||
                    !members.TryGetValue(row.ParentObjectId, out var parent) || !TryRenameTarget(row, out var target) ||
                    !LocalObjectByKey.TryGetValue(key, out var known) || known != target ||
                    target.transform.parent != parent || target.transform.GetSiblingIndex() != row.SiblingIndex) return false;
                remaining -= target.transform.childCount;
                members.Add(id, target.transform);
            }
            return remaining == 0;
        }

        private static bool IsLiveInsertion(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (changed.Count < 2 || message.deletedObjectIds.Length != 0) return false;
            var created = changed[0];
            if (created.SceneId != message.sceneId || created.ObjectId != message.objectId ||
                created.CreatedRevision != message.serverRevision || created.HierarchyRevision != message.serverRevision ||
                !TeamForgeHierarchyIdentityRegistry.IsLogicalId(created.ObjectId) ||
                message.componentTopologyChanged != TeamForgePrimitiveTemplateRuntime.IsTemplate(created.PrimitiveTemplate) ||
                Authoritative.Contains(created.SceneId, created.ObjectId) || Authoritative.IsTombstoned(created.SceneId, created.ObjectId) ||
                TeamForgeObjectIdentity.TryResolveGameObject(created.ObjectId, out _) ||
                ParentLockedByOther(created.SceneId, created.ParentObjectId) ||
                !TryFindPlacementParent(created.SceneId, created.ParentObjectId, out _, out var parent) ||
                !TryFindLoadedScene(created.SceneId, out var scene)) return false;
            var count = parent == null ? scene.rootCount : parent.childCount;
            if (count - created.SiblingIndex != changed.Count - 1) return false;
            for (var i = 1; i < changed.Count; i++)
            {
                var row = changed[i];
                if (row.SceneId != created.SceneId || row.ParentObjectId != created.ParentObjectId ||
                    row.SiblingIndex != created.SiblingIndex + i || row.HierarchyRevision != message.serverRevision) return false;
            }
            return true;
        }

        private static bool OnlyShiftedSibling(TeamForgeHierarchyState row, GameObject target, int siblingShift,
            bool keepSavedPrefabFlags = false)
        {
            if (ParentLockedByOther(row.SceneId, row.ObjectId)) return false;
            // A peer insertion/deletion has already displaced this saved instance.
            // We need not move it or rewrite its independent Inspector overrides.
            // Never infer permission to create, reorder or reparent a Prefab here.
            if (IsUnsafePrefabContext(target) &&
                (!keepSavedPrefabFlags || IsPrefabModeObject(target) || !string.IsNullOrEmpty(row.PrimitiveTemplate) ||
                 !PrefabUtility.IsOutermostPrefabInstanceRoot(target) ||
                 PrefabUtility.GetPrefabInstanceStatus(target) != PrefabInstanceStatus.Connected ||
                 PrefabUtility.GetPrefabAssetType(target) != PrefabAssetType.Regular ||
                 !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var saved) || saved != row.ObjectId ||
                 !GlobalObjectId.TryParse(saved, out var id) || id.identifierType != 2 ||
                 id.targetPrefabId == 0 || id.targetObjectId == 0 || id.assetGUID.ToString() != row.SceneId)) return false;
            var key = Key(row.SceneId, row.ObjectId);
            return LocalObjectByKey.TryGetValue(key, out var known) && known == target &&
                Authoritative.TryPeekByKey(key, out var prior) && prior.CreatedRevision == row.CreatedRevision &&
                prior.HierarchyRevision < row.HierarchyRevision && prior.SiblingIndex == row.SiblingIndex - siblingShift &&
                prior.ParentObjectId == row.ParentObjectId && prior.PrimitiveTemplate == row.PrimitiveTemplate &&
                prior.Transform != null && prior.Transform.ApproximatelyEquals(row.Transform) &&
                prior.Name == row.Name && !string.IsNullOrEmpty(row.ActiveState) && prior.ActiveState == row.ActiveState &&
                row.TracksObjectSettings && prior.Tag == row.Tag && prior.Layer == row.Layer && prior.StaticFlags == row.StaticFlags;
        }

        // An Inspector request changes only its target. While its reply is in flight,
        // a teammate can win the revision on another object. Do not let the unchanged
        // fields in that receipt erase independent native edits before the next scan.
        private static bool IndependentPendingObjectEdit(TeamForgePendingHierarchyOperation pending, HierarchyAppliedMessage message)
        {
            // A normal rename also changes only its own target. Keep reviewed
            // recovery submissions and mismatched tracking on the original path.
            var ordinaryRename = pending.Kind == "rename_object" &&
                (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable
                    ? _renamePending != null && !_renamePending.Reviewed && _renamePending.OperationId == pending.OperationId
                    : _renamePending == null);
            return (pending.Kind == "set_active_state" || pending.Kind == "set_object_settings" || ordinaryRename) &&
                !pending.AuthorityBeforeLocalMutation &&
                pending.ObjectId != message.objectId && pending.OperationId != message.operationId;
        }

        // Revisions are session-wide. The pending Inspector edit can be in a
        // different loaded Scene, not the placement itself. OnlyMovedTail and
        // IsolatedGroupMove still prove both parents in the mover's own Scene.
        private static bool CanIsolatePendingScene(TeamForgePendingHierarchyOperation pending, HierarchyAppliedMessage message)
        {
            if (pending.SceneId == message.sceneId) return true;
            return AuthoritativeSceneIds.Contains(pending.SceneId) &&
                !ReopenedSceneIds.Contains(pending.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId) &&
                LocalObjectByKey.TryGetValue(Key(pending.SceneId, pending.ObjectId), out var prior) && prior != null &&
                TryGetSceneId(prior.scene, out var sceneId) && sceneId == pending.SceneId;
        }

        private static bool CanIsolateLiveEdit(HierarchyAppliedMessage message)
        {
            var pending = _pendingOperation;
            if (pending == null) return true;
            if (!CanIsolatePendingScene(pending, message)) return false;
            return IndependentPendingObjectEdit(pending, message) &&
                // Moves still require an exact tail or complete shifted groups before keeping edits.
                (message.kind == "set_active_state" || message.kind == "set_object_settings" ||
                    message.kind == "rename_object" || message.kind == "reparent_object") &&
                _wasConnected && SnapshotReady && !EditorApplication.isPlayingOrWillChangePlaymode &&
                AuthoritativeSceneIds.Contains(message.sceneId) && !ReopenedSceneIds.Contains(message.sceneId) &&
                TeamForgeColliderSyncService.IsSceneEditReady(message.sceneId) &&
                message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision == message.baseRevision;
        }

        // A live name, Inspector or placement edit carries a full row. Only
        // an exact single-group change may leave unrelated fields for the next scan.
        private static TeamForgeHierarchyState IsolatedObjectEditBaseline(HierarchyAppliedMessage message, TeamForgeHierarchyState state)
        {
            if (message.replayed || message.componentTopologyChanged || message.deletedObjectIds.Length != 0 ||
                message.sceneId != state.SceneId || message.serverRevision <= _appliedHierarchyRevision ||
                state.HierarchyRevision != message.serverRevision || !CanIsolateLiveEdit(message) ||
                !TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                !TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                !Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var prior) ||
                prior.CreatedRevision != state.CreatedRevision || prior.HierarchyRevision >= state.HierarchyRevision ||
                prior.Transform == null || state.Transform == null ||
                !prior.TracksObjectSettings || !state.TracksObjectSettings ||
                string.IsNullOrEmpty(prior.ActiveState) || string.IsNullOrEmpty(state.ActiveState)) return null;

            var sameSettings = prior.Tag == state.Tag && prior.Layer == state.Layer && prior.StaticFlags == state.StaticFlags;
            var sameActive = prior.ActiveState == state.ActiveState;
            if (message.kind == "reparent_object")
                return sameActive && sameSettings && prior.Name == state.Name && prior.PrimitiveTemplate == state.PrimitiveTemplate &&
                    prior.ParentObjectId != state.ParentObjectId && message.baseRevision == message.serverRevision - 1 &&
                    Authority.SessionRevision == message.baseRevision && _wasConnected && SnapshotReady &&
                    !EditorApplication.isPlayingOrWillChangePlaymode && AuthoritativeSceneIds.Contains(state.SceneId) &&
                    !ReopenedSceneIds.Contains(state.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId)
                    ? prior : null;
            if (!prior.Transform.ApproximatelyEquals(state.Transform)) return null;
            if (message.kind == "rename_object")
                return message.baseRevision == message.serverRevision - 1 && Authority.SessionRevision <= message.serverRevision &&
                    prior.Name != state.Name && prior.ParentObjectId == state.ParentObjectId &&
                    prior.SiblingIndex == state.SiblingIndex && prior.PrimitiveTemplate == state.PrimitiveTemplate &&
                    sameActive && sameSettings ? prior : null;
            if (!prior.StructuralEquals(state)) return null;
            if (message.kind == "set_active_state" && !sameActive && sameSettings) return prior;
            if (message.kind == "set_object_settings" && sameActive && !sameSettings) return prior;
            return null;
        }

        // A move through occupied indices carries the mover and both shifted
        // suffixes, in parent order. Prove them before Unity changes any index.
        // Do not change receipt order or the normal recovery/placement path.
        private static bool IsolatedGroupMove(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.kind != "reparent_object" || changed.Count < 2 ||
                (_pendingOperation != null && changed.Exists(row => row.ObjectId == _pendingOperation.ObjectId))) return false;
            var primary = changed.FindIndex(row => row.ObjectId == message.objectId);
            if (primary < 0) return false;
            var move = changed[primary];
            // A normal drag can arrive under the sender's mover lease.
            // This only validates the shape. StillMatchesMovingGroup always
            // rejects local edits on the leased object itself.
            if (Authority.Locks.TryGet(move.SceneId, move.ObjectId, out var lease) &&
                lease.ownerConnectionId != Authority.ConnectionId && lease.ownerUserId != message.userId) return false;
            var before = IsolatedObjectEditBaseline(message, move);
            if (before == null || !TryRenameTarget(before, out var moving) ||
                !LocalObjectByKey.TryGetValue(Key(before.SceneId, before.ObjectId), out var known) || known != moving ||
                ParentLockedByOther(before.SceneId, before.ParentObjectId) || ParentLockedByOther(move.SceneId, move.ParentObjectId) ||
                !TryFindPlacementParent(before.SceneId, before.ParentObjectId, out _, out var source) ||
                !TryFindPlacementParent(move.SceneId, move.ParentObjectId, out _, out var destination) ||
                source == destination || moving.transform.parent != source || moving.transform.GetSiblingIndex() != before.SiblingIndex ||
                (destination != null && (destination == moving.transform || destination.IsChildOf(moving.transform))) ||
                TeamForgeTransformState.Capture(moving.transform)?.ApproximatelyEquals(before.Transform) != true) return false;

            var leavingCount = (source == null ? moving.scene.rootCount : source.childCount) - before.SiblingIndex - 1;
            var enteringCount = (destination == null ? moving.scene.rootCount : destination.childCount) - move.SiblingIndex;
            if (enteringCount < 0 || leavingCount + enteringCount != changed.Count - 1 ||
                (primary != 0 && primary != leavingCount)) return false;
            var from = before.SiblingIndex + 1;
            var into = move.SiblingIndex;
            for (var i = 0; i < changed.Count; i++)
            {
                if (i == primary) continue;
                var row = changed[i];
                var leaving = primary == 0 ? i > enteringCount : i < primary;
                var index = leaving ? from++ : into++;
                if (row.SceneId != move.SceneId || row.ObjectId == move.ObjectId ||
                    row.ParentObjectId != (leaving ? before.ParentObjectId : move.ParentObjectId) ||
                    row.HierarchyRevision != message.serverRevision || row.SiblingIndex != index + (leaving ? -1 : 1) ||
                    !TryRenameTarget(row, out var target) || target.transform.parent != (leaving ? source : destination) ||
                    target.transform.GetSiblingIndex() != index || !OnlyShiftedSibling(row, target, leaving ? -1 : 1) ||
                    TeamForgeTransformState.Capture(target.transform)?.ApproximatelyEquals(row.Transform) != true) return false;
            }
            return true;
        }

        // A prior SetParent may already have shifted this index. Recheck
        // the object, parent, lease and original pose at the point of use.
        private static bool StillMatchesMovingGroup(TeamForgeHierarchyState row, GameObject target, TeamForgeTransformState pose)
        {
            var key = Key(row.SceneId, row.ObjectId);
            return LocalObjectByKey.TryGetValue(key, out var tracked) && tracked == target &&
                Authoritative.TryPeekByKey(key, out var prior) && prior.CreatedRevision == row.CreatedRevision &&
                TryRenameTarget(prior, out var exact) && exact == target && pose != null && pose.ApproximatelyEquals(prior.Transform) &&
                TryFindPlacementParent(row.SceneId, prior.ParentObjectId, out _, out var parent) && target.transform.parent == parent &&
                !ParentLockedByOther(row.SceneId, row.ObjectId) && !ParentLockedByOther(row.SceneId, prior.ParentObjectId) &&
                !ParentLockedByOther(row.SceneId, row.ParentObjectId);
        }

        // A one-row reparent can only remove the last sibling and append it.
        // Compare the native pose against its old parent, not the peer's new pose.
        private static bool OnlyMovedTail(TeamForgeHierarchyState prior, TeamForgeHierarchyState row,
            GameObject target, TeamForgeTransformState captured)
        {
            if (captured == null || !captured.ApproximatelyEquals(prior.Transform) ||
                ParentLockedByOther(row.SceneId, prior.ParentObjectId) || ParentLockedByOther(row.SceneId, row.ParentObjectId) ||
                !LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var known) || known != target ||
                !TryRenameTarget(prior, out var exact) || exact != target ||
                !TryFindPlacementParent(row.SceneId, prior.ParentObjectId, out _, out var source) ||
                !TryFindPlacementParent(row.SceneId, row.ParentObjectId, out _, out var destination) ||
                source == destination || target.transform.parent != source ||
                target.transform.GetSiblingIndex() != prior.SiblingIndex) return false;
            return prior.SiblingIndex == (source == null ? target.scene.rootCount : source.childCount) - 1 &&
                row.SiblingIndex == (destination == null ? target.scene.rootCount : destination.childCount);
        }

        // The Coordinator sorts by parent and index. If an exact ordinary
        // source group comes first, moving the object first lets Unity perform
        // the implied sibling shifts without disposing of their local Undo.
        // Keep original order for any recovery, Prefab or diverged affected suffix.
        private static List<TeamForgeHierarchyState> GetRemotePlacementApplyOrder(
            HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.kind == "create_object" && changed.Exists(row => row.PrefabPart)) return ParentFirst(changed);
            if (message.kind != "reparent_object" || message.componentTopologyChanged || message.replayed ||
                message.deletedObjectIds.Length != 0 ||
                TeamForgeConnectionService.DurableSessionRecoveryAvailable ||
                TeamForgeConnectionService.HierarchySiblingRecoveryAvailable ||
                TeamForgeConnectionService.HierarchyReparentRecoveryAvailable) return changed;

            var primary = changed.FindIndex(state => state.ObjectId == message.objectId);
            if (primary <= 0 || !Authoritative.TryGet(message.sceneId, message.objectId, out var before) ||
                !TryRenameTarget(before, out var moving)) return changed;
            var move = changed[primary];
            // An unrelated Inspector request in a second Scene cannot change
            // this placement. Require a fresh move and exact shifted rows
            // before relying on the mover to displace its siblings implicitly.
            var pending = _pendingOperation;
            if (pending != null && (pending.SceneId == message.sceneId ||
                IsolatedObjectEditBaseline(message, move) == null ||
                !LocalObjectByKey.TryGetValue(Key(move.SceneId, move.ObjectId), out var tracked) || tracked != moving ||
                TeamForgeTransformState.Capture(moving.transform)?.ApproximatelyEquals(before.Transform) != true ||
                ParentLockedByOther(move.SceneId, move.ObjectId) ||
                ParentLockedByOther(move.SceneId, before.ParentObjectId) ||
                ParentLockedByOther(move.SceneId, move.ParentObjectId) ||
                changed.Exists(row => row.ObjectId == pending.ObjectId))) return changed;
            if (move.SceneId != before.SceneId || move.CreatedRevision != before.CreatedRevision ||
                move.ParentObjectId == before.ParentObjectId ||
                !TryFindPlacementParent(before.SceneId, before.ParentObjectId, out _, out var sourceParent) ||
                !TryFindPlacementParent(before.SceneId, move.ParentObjectId, out _, out var destinationParent) ||
                sourceParent == destinationParent || moving.transform.parent != sourceParent ||
                (destinationParent != null && (destinationParent.gameObject.scene != moving.scene ||
                    destinationParent == moving.transform || destinationParent.IsChildOf(moving.transform)))) return changed;

            // Only the actual suffixes at or after the two insertion indices
            // can shift. Prove each affected native member; avoid scanning or
            // cloning a full Scene registry for a single live move.
            var sourceCount = sourceParent != null ? sourceParent.childCount : moving.scene.rootCount;
            var destinationCount = destinationParent != null ? destinationParent.childCount : moving.scene.rootCount;
            if (before.SiblingIndex < 0 || moving.transform.GetSiblingIndex() != before.SiblingIndex ||
                primary != sourceCount - before.SiblingIndex - 1 ||
                move.SiblingIndex < 0 || move.SiblingIndex > destinationCount ||
                changed.Count - primary - 1 != destinationCount - move.SiblingIndex) return changed;

            for (var i = 0; i < changed.Count; i++)
            {
                if (i == primary) continue;
                var row = changed[i];
                var fromSource = i < primary;
                var priorIndex = fromSource ? before.SiblingIndex + i + 1 : move.SiblingIndex + i - primary - 1;
                if (!Authoritative.TryPeekByKey(Key(before.SceneId, row.ObjectId), out var previous) ||
                    previous.SiblingIndex != priorIndex ||
                    previous.ParentObjectId != (fromSource ? before.ParentObjectId : move.ParentObjectId)) return changed;
                if (row.SceneId != previous.SceneId || row.ObjectId != previous.ObjectId ||
                    row.CreatedRevision != previous.CreatedRevision || row.ParentObjectId != previous.ParentObjectId ||
                    row.SiblingIndex != priorIndex + (fromSource ? -1 : 1) ||
                    !TryRenameTarget(previous, out var target) || HasPrefabDefinedPlacement(target) ||
                    (pending != null && (row.HierarchyRevision != message.serverRevision ||
                        !OnlyShiftedSibling(row, target, fromSource ? -1 : 1))) ||
                    target.transform.parent != (fromSource ? sourceParent : destinationParent) ||
                    target.transform.GetSiblingIndex() != priorIndex ||
                    NameOf(target) != row.Name ||
                    (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                        TeamForgeHierarchyState.TryGetActiveSelf(row.ActiveState, out var active) && target.activeSelf != active) ||
                    (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && row.ObjectSettingsDiffer(target)))
                    return changed;
            }

            var ordered = new List<TeamForgeHierarchyState>(changed.Count) { move };
            for (var i = 0; i < changed.Count; i++)
                if (i != primary) ordered.Add(changed[i]);
            return ordered;
        }

        // A settings receipt always carries Tag, Layer and Static together.
        // Equal choices agree; any divergent choice keeps the full peer tuple.
        // Project only independent edits onto the native object. Never change the
        // shared row; the next normal scan must submit the combined settings.
        private static TeamForgeHierarchyState ProjectIndependentInspectorEdits(
            TeamForgeHierarchyState before, TeamForgeHierarchyState shared, GameObject target)
        {
            var local = (Tag: target.tag, Layer: target.layer, StaticFlags: TeamForgeHierarchyState.StaticFlagsOf(target));
            if (!TeamForgeInspectorProjection.TryProject(
                    (before.Tag, before.Layer, before.StaticFlags), local,
                    (shared.Tag, shared.Layer, shared.StaticFlags), out var settings) ||
                !TeamForgeHierarchyState.IsObjectSettings(local.Tag, local.Layer, local.StaticFlags)) return shared;

            var projected = shared.Clone();
            projected.Tag = settings.Tag;
            projected.Layer = settings.Layer;
            projected.StaticFlags = settings.StaticFlags;
            return projected.CanApplyObjectSettings(out _) ? projected : shared;
        }

        private static bool EnsureAndApplyObject(
            TeamForgeHierarchyState state,
            out GameObject target,
            out string error,
            bool applyTransform) =>
            EnsureAndApplyObjectCore(state, out target, out error, applyTransform, false);

        // A teammate may rename or change flags between a native move
        // and our first lock. Keep that exact saved object's personal edit
        // separate; do not accept or send its pose through Hierarchy.
        // The same isolation applies to negotiated UI layout edits. The
        // Hierarchy row carries localPosition, not the authored UI layout.
        private static bool CanIsolatePersonalMove(TeamForgeHierarchyState before,
            TeamForgeHierarchyState shared, GameObject target, TeamForgeTransformState local) =>
            before != null && _wasConnected && SnapshotReady && !EditorApplication.isPlayingOrWillChangePlaymode &&
            Authority.SessionRevision == shared.HierarchyRevision - 1 && AuthoritativeSceneIds.Contains(shared.SceneId) &&
            !ReopenedSceneIds.Contains(shared.SceneId) && TeamForgeColliderSyncService.IsSceneEditReady(shared.SceneId) &&
            !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(shared.SceneId, shared.ObjectId) &&
            !ParentLockedByOther(shared.SceneId, shared.ParentObjectId) && !IsUnsafePrefabContext(target) &&
            LocalObjectByKey.TryGetValue(Key(shared.SceneId, shared.ObjectId), out var known) && known == target &&
            TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) && savedId == shared.ObjectId &&
            (!local.HasRectLayout || TeamForgeConnectionService.RectTransformLayoutAvailable) && local.IsValidPose() &&
            before.Transform.LocalPosition.Equals(shared.Transform.LocalPosition) &&
            before.Transform.LocalRotation.Equals(shared.Transform.LocalRotation) &&
            before.Transform.LocalScale.Equals(shared.Transform.LocalScale);

        private static bool EnsureAndApplyObjectCore(
            TeamForgeHierarchyState state,
            out GameObject target,
            out string error,
            bool applyTransform,
            bool reopenedScene,
            string liveObjectEdit = null,
            TeamForgeHierarchyState isolatedBefore = null,
            bool freshInspectorEdit = false,
            int siblingShift = 0,
            bool groupMove = false,
            bool primePrefabChildScale = false)
        {
            target = null;
            error = string.Empty;
            if (!TryFindLoadedScene(state.SceneId, out var scene))
            {
                error = $"Authoritative Scene {ShortId(state.SceneId)} is not loaded.";
                return false;
            }

            var exists = TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out target);
            if (exists && (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != state.SceneId))
            {
                error = "Authoritative object is loaded in a different Scene; cross-Scene movement is unavailable.";
                return false;
            }

            Transform parentTransform = null;
            if (!string.IsNullOrEmpty(state.ParentObjectId))
            {
                if (!TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out var parent) || parent == null)
                {
                    error = $"Authoritative parent {ShortId(state.ParentObjectId)} is not loaded.";
                    return false;
                }
                if (exists && (parent == target || parent.transform.IsChildOf(target.transform)))
                {
                    error = "Authoritative parent would create a local Hierarchy cycle.";
                    return false;
                }
                parentTransform = parent.transform;
            }

            if (!exists)
            {
                if (!TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                {
                    error = $"Saved baseline object {ShortId(state.ObjectId)} is missing locally; refusing to fabricate a GlobalObjectId.";
                    return false;
                }
                if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && !state.CanApplyObjectSettings(out error))
                    return false;
                // A placed Prefab is built from the asset and binds its own identities.
                var prefabRow = !string.IsNullOrEmpty(state.PrefabAssetGuid) || state.PrefabPart;
                if (prefabRow)
                {
                    if (!TryMaterializePrefabRow(state, scene, parentTransform, out target, out error)) return false;
                }
                else if (string.IsNullOrEmpty(state.PrimitiveTemplate))
                {
                    // A UI container a teammate created carries its layout,
                    // and a Light or Camera its Inspector values.
                    target = state.Transform?.HasRectLayout == true
                        ? new GameObject(state.Name, typeof(RectTransform))
                        : new GameObject(state.Name);
                    if (!BuildComponentValues(state, target) && _wasConnected && !_hierarchyOnlyCreationNoticeIssued &&
                        !TeamForgeConnectionService.ComponentEditsAvailable)
                    {
                        _hierarchyOnlyCreationNoticeIssued = true;
                        TeamForgeDiagnostics.Warning(HierarchyOnlyCreationNotice);
                    }
                }
                else if (!TeamForgePrimitiveTemplateRuntime.TryCreate(state.PrimitiveTemplate, out target, out error))
                {
                    return false;
                }
                else target.layer = TeamForgePrimitiveTemplateRuntime.CreationLayer(parentTransform);
                if (!prefabRow)
                {
                    SceneManager.MoveGameObjectToScene(target, scene);
                    TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
                    EditorSceneManager.MarkSceneDirty(scene);
                }
            }

            // The scene-open Transform callback already held this local pose
            // for an explicit choice. A later Hierarchy replay must not bypass it.
            var keepLocalPose = reopenedScene && exists &&
                TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(state.SceneId, state.ObjectId);
            if (keepLocalPose && target.transform.parent != parentTransform)
            {
                error = "The reopened object has an unsaved Transform under a different parent.";
                return false;
            }
            if (keepLocalPose) applyTransform = false;

            Authoritative.TryPeekByKey(Key(state.SceneId, state.ObjectId), out var sharedBefore);
            // A preview is put back when it ends, and this change with it.
            if (exists && TeamForgeAnimationPreview.IsOn) HoldForPreview(Key(state.SceneId, state.ObjectId));

            var transformState = state.Transform ?? new TeamForgeTransformState();
            var capturedTransform = OwnPose(target, sharedBefore);
            // The create record traditionally applies pose only to the root.
            // A witnessed child has an independently authorized scale only on
            // first materialization; do not overwrite other native axes.
            var initialChildScale = primePrefabChildScale && !exists && state.PrefabChildScale && !applyTransform;
            var transformChanged =
                (applyTransform && capturedTransform != null && !capturedTransform.ApproximatelyEquals(transformState)) ||
                (initialChildScale && !target.transform.localScale.Equals(transformState.LocalScale));
            var nameChanged = NameOf(target) != state.Name && target.name != state.Name;
            var parentChanged = target.transform.parent != parentTransform;
            // An object the Prefab defines moves only as others come and go
            // beside it. Its place is checked once they all have.
            var siblingChanged = target.transform.GetSiblingIndex() != state.SiblingIndex &&
                (parentChanged || !HasPrefabDefinedPlacement(target));
            var desiredActive = target.activeSelf;
            var activeChanged = TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                                TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out desiredActive) &&
                                target.activeSelf != desiredActive && !(exists && TeamForgeAnimationPreview.DrivesActive(target));
            var settingsChanged = TeamForgeConnectionService.HierarchyObjectSettingsAvailable && state.ObjectSettingsDiffer(target);
            // Refuse before changing anything else, so no partial object is left.
            if (settingsChanged && !state.CanApplyObjectSettings(out error)) return false;
            if (exists && (nameChanged || activeChanged || settingsChanged) &&
                ((groupMove && StillMatchesMovingGroup(state, target, capturedTransform)) ||
                 (siblingShift != 0 && !applyTransform && !parentChanged && !siblingChanged && capturedTransform != null &&
                  capturedTransform.ApproximatelyEquals(transformState) &&
                  OnlyShiftedSibling(state, target, siblingShift, keepSavedPrefabFlags: !nameChanged && !capturedTransform.HasRectLayout)) ||
                 (applyTransform && parentChanged && isolatedBefore != null &&
                  OnlyMovedTail(isolatedBefore, state, target, capturedTransform))))
            {
                // Keep independent edits on a shifted sibling or the moved object
                // for the next scan. Negotiated name recovery keeps its own path.
                if (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable &&
                    TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(target))) nameChanged = false;
                activeChanged = settingsChanged = false;
            }
            // Negotiated rename recovery retains its own review path.
            var allowUnsentRename = freshInspectorEdit && !TeamForgeConnectionService.HierarchyRenameRecoveryAvailable;
            var sameInspectorPose = freshInspectorEdit && capturedTransform != null &&
                capturedTransform.ApproximatelyEquals(transformState);
            var canProjectSettings = freshInspectorEdit && _wasConnected && SnapshotReady &&
                AuthoritativeSceneIds.Contains(state.SceneId) && !ReopenedSceneIds.Contains(state.SceneId) &&
                TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId);
            // For an Inspector receipt, IsolatedObjectEditBaseline already proved
            // that any pending request edits another object. Leave its send slot alone.
            // Hierarchy rows carry localPosition but not the authored UI layout.
            // A different Game view or a local Rect edit must not erase a separate
            // Inspector choice. This receipt applies neither a pose nor a rename.
            var uiSettings = !nameChanged && liveObjectEdit == "set_object_settings" &&
                capturedTransform?.HasRectLayout == true && TeamForgeConnectionService.RectTransformLayoutAvailable;
            var independentMove = canProjectSettings && !sameInspectorPose && (nameChanged || _pendingOperation != null || uiSettings) &&
                capturedTransform != null && CanIsolatePersonalMove(isolatedBefore, state, target, capturedTransform);
            var settingsToApply = state;
            if (isolatedBefore != null && exists && !parentChanged && !siblingChanged &&
                (!nameChanged || NameOf(target) == isolatedBefore.Name ||
                 ((sameInspectorPose || independentMove) && TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(target)) &&
                  (allowUnsentRename || (canProjectSettings && TryRenameTarget(isolatedBefore, out var exact) && exact == target)))) &&
                !IsUnsafePrefabContext(target) && LocalObjectByKey.TryGetValue(Key(state.SceneId, state.ObjectId), out var known) &&
                known == target)
            {
                // A simultaneous local rename must not discard disjoint flags.
                // Durable names still go through PreserveRenameBeforeApply below.
                // A saved object can also have a local move awaiting its own
                // Transform path. A settings-only receipt neither approves nor
                // publishes that pose. A rename still requires the stricter guard above.
                if (canProjectSettings && liveObjectEdit == "set_object_settings" && settingsChanged &&
                    (sameInspectorPose || independentMove || (!nameChanged && _pendingOperation == null &&
                     capturedTransform != null && !capturedTransform.HasRectLayout && capturedTransform.IsValidPose() &&
                     !TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(state.SceneId, state.ObjectId) &&
                     TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) && savedId == state.ObjectId)))
                    settingsToApply = ProjectIndependentInspectorEdits(isolatedBefore, state, target);
                if (allowUnsentRename) nameChanged = false;
                if (liveObjectEdit == "set_active_state" || liveObjectEdit == "rename_object") settingsChanged = false;
                if (liveObjectEdit == "set_object_settings" || liveObjectEdit == "rename_object") activeChanged = false;
            }
            ApplySharedComponentValues(state, target, exists);
            if (exists) FindUnsentComponents(state, target);
            ReadSharedComponentEdits(state);
            var changed = nameChanged || parentChanged || siblingChanged || transformChanged || activeChanged || settingsChanged;
            if (exists && (parentChanged || siblingChanged) && HasPrefabDefinedPlacement(target))
            {
                error = $"Authoritative placement of {ShortId(state.ObjectId)} would restructure a Prefab instance or Prefab Mode object.";
                return false;
            }
            if (!changed)
            {
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                {
                    TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
                }
                return true;
            }

            if (TeamForgeConnectionService.HierarchySiblingRecoveryAvailable && exists && siblingChanged &&
                !nameChanged && !parentChanged && !transformChanged && !activeChanged && !settingsChanged && capturedTransform != null)
            {
                target.transform.SetSiblingIndex(state.SiblingIndex);
                EditorSceneManager.MarkSceneDirty(scene);
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
                return true;
            }

            if (exists && nameChanged && !_reconcilingCleanReopenedScene &&
                !PreserveRenameBeforeApply(state, target, out error))
            {
                // Our baseline is now behind this receipt; do not send further
                // local operations against it while the rename is unprotected.
                PauseHierarchyRecovery(error);
                return false;
            }
            if (exists && parentChanged && !_reconcilingCleanReopenedScene &&
                !PreserveReparentBeforeApply(state, target, out error))
            {
                PauseHierarchyRecovery(error);
                return false;
            }
            // A live name or flag edit replaces GameObject history, not the
            // user's own Transform move. A rename without durable recovery
            // must be a single live edit with unchanged placement and shared pose.
            // Its isolated baseline already excludes competing pending requests;
            // waiting on a different object's edit does not invalidate a local move.
            var objectOnly = liveObjectEdit != null && exists && !applyTransform && !parentChanged && !siblingChanged &&
                (liveObjectEdit == "rename_object"
                    ? nameChanged && !activeChanged && !settingsChanged && capturedTransform != null &&
                        (capturedTransform.ApproximatelyEquals(transformState) ||
                         (!TeamForgeConnectionService.HierarchyRenameRecoveryAvailable &&
                          CanIsolatePersonalMove(isolatedBefore, state, target, capturedTransform) &&
                          NameOf(target) == isolatedBefore.Name))
                    : !nameChanged && (activeChanged || settingsChanged));
            if (keepLocalPose || objectOnly || (TeamForgeConnectionService.HierarchyRenameRecoveryAvailable && nameChanged && !parentChanged && !siblingChanged && !transformChanged))
                Undo.ClearUndo(target);
            else ClearLocalUndo(target);
            if (nameChanged)
            {
                target.name = state.Name;
                RecordPrefabOverride(target, target);
            }
            if (parentChanged)
            {
                target.transform.SetParent(parentTransform, false);
            }
            if (applyTransform)
            {
                transformState.WritePose(target.transform);
            }
            else if (initialChildScale)
            {
                target.transform.localScale = transformState.LocalScale;
            }
            // SetParent can change the index even when the old index matched.
            if (parentChanged ? target.transform.GetSiblingIndex() != state.SiblingIndex : siblingChanged)
            {
                target.transform.SetSiblingIndex(Mathf.Max(0, state.SiblingIndex));
            }
            var reopening = exists && (activeChanged || settingsChanged) && ReopenedSceneIds.Contains(state.SceneId) &&
                ClosedInspectorFlags.TryGetValue(state.SceneId, out var saved) && saved.Rows.ContainsKey(state.ObjectId) ? saved : null;
            if (activeChanged)
            {
                var applying = reopening != null && target.activeSelf != desiredActive;
                target.SetActive(desiredActive);
                if (applying) reopening.Applied(state.ObjectId, nameof(state.ActiveState));
            }
            if (PrefabUtility.IsPartOfPrefabInstance(target) &&
                (parentChanged || siblingChanged || transformChanged))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
            }
            if (settingsChanged)
            {
                if (reopening != null) reopening.ApplySettings(state, target);
                else settingsToApply.ApplyObjectSettings(target);
            }
            if ((activeChanged || settingsChanged) && PrefabUtility.IsPartOfPrefabInstance(target))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
            }
            EditorSceneManager.MarkSceneDirty(scene);
            if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
            {
                TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target);
            }
            return true;
        }

        private static void RebuildLocalReferenceIndex(IEnumerable<TeamForgeHierarchyState> states)
        {
            LocalObjectByKey.Clear();
            UnsafePrefabKeys.Clear();
            PrefabLinks.Retired.Clear();
            foreach (var state in states)
            {
                if (TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target))
                {
                    var key = Key(state.SceneId, state.ObjectId);
                    LocalObjectByKey[key] = target;
                    if (HasPrefabDefinedPlacement(target))
                    {
                        UnsafePrefabKeys.Add(key);
                    }
                }
            }
        }

        private static bool ValidateParentGraph(List<TeamForgeHierarchyState> states, out string error)
        {
            var byKey = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states)
            {
                byKey[Key(state.SceneId, state.ObjectId)] = state;
            }
            foreach (var state in states)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal) { state.ObjectId };
                var parentObjectId = state.ParentObjectId;
                var depth = 0;
                while (!string.IsNullOrEmpty(parentObjectId))
                {
                    depth += 1;
                    if (depth > 256)
                    {
                        error = "Hierarchy snapshot exceeds the supported parent depth.";
                        return false;
                    }
                    if (!seen.Add(parentObjectId))
                    {
                        error = "Hierarchy snapshot contains a parent cycle.";
                        return false;
                    }
                    if (!byKey.TryGetValue(Key(state.SceneId, parentObjectId), out var parent))
                    {
                        error = "Hierarchy snapshot references a missing parent.";
                        return false;
                    }
                    parentObjectId = parent.ParentObjectId;
                }
            }
            error = string.Empty;
            return true;
        }

        private static Dictionary<string, TeamForgeHierarchyState> ToDictionary(IEnumerable<TeamForgeHierarchyState> states)
        {
            var result = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states)
            {
                result[state.ObjectId] = state;
            }
            return result;
        }

        private static bool TryGetSceneId(Scene scene, out string sceneId)
        {
            sceneId = string.Empty;
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path))
            {
                return false;
            }
            sceneId = AssetDatabase.AssetPathToGUID(scene.path);
            return !string.IsNullOrWhiteSpace(sceneId);
        }

        private static bool TryFindLoadedScene(string sceneId, out Scene scene)
        {
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var candidate = SceneManager.GetSceneAt(index);
                if (TryGetSceneId(candidate, out var candidateId) && candidateId == sceneId)
                {
                    scene = candidate;
                    return true;
                }
            }
            scene = default;
            return false;
        }

        private static bool IsUnsafePrefabContext(GameObject target)
        {
            return target != null &&
                   (PrefabStageUtility.GetPrefabStage(target) != null || PrefabUtility.IsPartOfPrefabInstance(target));
        }

        // Prefab Mode edits the Prefab asset itself, which is not shared yet.
        internal static bool IsPrefabModeObject(GameObject target)
        {
            return target != null && PrefabStageUtility.GetPrefabStage(target) != null;
        }

        // In a Scene, a saved Prefab instance is edited like any other object
        // within Unity's own rules: every object in it can take a name, active
        // state, Tag, Layer or Static override, but only the outermost instance
        // root can be moved to another parent, reordered or deleted. The place
        // of everything inside it comes from the Prefab asset, and Unity refuses
        // to change it without unpacking the instance.
        internal static bool HasPrefabDefinedPlacement(GameObject target)
        {
            return target != null && (IsPrefabModeObject(target) ||
                (PrefabUtility.IsPartOfPrefabInstance(target) && !PrefabUtility.IsOutermostPrefabInstanceRoot(target)));
        }

        private const string PrefabModeRefusal =
            "Edits in Prefab Mode change the Prefab asset, which TeamForge does not share yet. Edit the instance in the Scene instead.";
        private const string PrefabPlacementRefusal =
            "This object's place comes from its Prefab asset. Move, reorder or delete the whole Prefab instance from its root instead.";

        private static string NameOf(GameObject target) => TeamForgeHierarchyState.SharedNameOf(target);

        private static void RecordPrefabOverride(UnityEngine.Object target, GameObject owner)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(owner))
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        }

        private static void ClearLocalUndo(GameObject target)
        {
            if (target == null)
            {
                return;
            }
            Undo.ClearUndo(target.transform);
            Undo.ClearUndo(target);
        }

        private static void RejectSnapshot(string error)
        {
            _conflictCount += 1;
            SetStatus($"Hierarchy snapshot rejected: {error}");
            TeamForgeDiagnostics.Warning($"Hierarchy snapshot rejected: {error}");
        }

        private static bool ValidText(string value, int maximumLength)
        {
            var candidate = value?.Trim() ?? string.Empty;
            if (candidate.Length == 0 || candidate.Length > maximumLength)
            {
                return false;
            }
            foreach (var character in candidate)
            {
                if (char.IsControl(character)) return false;
            }
            return true;
        }

        private static string Key(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
        }

        private static Tuple<string, string> SplitKey(string key)
        {
            var index = key?.IndexOf('\n') ?? -1;
            return index < 0 ? null : Tuple.Create(key.Substring(0, index), key.Substring(index + 1));
        }

        private static int CompareHierarchyStates(TeamForgeHierarchyState left, TeamForgeHierarchyState right)
        {
            var parent = string.CompareOrdinal(left.ParentObjectId, right.ParentObjectId);
            if (parent != 0) return parent;
            var sibling = left.SiblingIndex.CompareTo(right.SiblingIndex);
            return sibling != 0 ? sibling : string.CompareOrdinal(left.ObjectId, right.ObjectId);
        }

        private static string ShortId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length <= 16)
            {
                return value ?? string.Empty;
            }
            return value.Substring(0, 8) + "…" + value.Substring(value.Length - 8);
        }

        private static void SetStatus(string status)
        {
            if (_status == status)
            {
                return;
            }
            _status = status;
            RaiseChanged();
        }

        private static void RaiseChanged()
        {
            Changed?.Invoke();
        }

        private sealed class SeedRequest
        {
            public SeedRequest(
                string sceneId,
                long baseRevision,
                List<TeamForgeHierarchyState> states,
                Dictionary<string, GameObject> localObjects,
                double sentAt)
            {
                SceneId = sceneId;
                SentAt = sentAt;
                BaseRevision = baseRevision;
                States = states;
                LocalObjects = new Dictionary<string, GameObject>(StringComparer.Ordinal);
                foreach (var state in states)
                {
                    var key = Key(sceneId, state.ObjectId);
                    if (localObjects.TryGetValue(key, out var target))
                    {
                        LocalObjects[state.ObjectId] = target;
                    }
                }
            }

            public string SceneId { get; }
            public long BaseRevision { get; }
            public double SentAt { get; }
            public List<TeamForgeHierarchyState> States { get; }
            public Dictionary<string, GameObject> LocalObjects { get; }
        }
    }
}
