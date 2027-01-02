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
        // Sent together with it. They are answered in this order.
        private static readonly Queue<TeamForgePendingHierarchyOperation> PendingAfter = new Queue<TeamForgePendingHierarchyOperation>();
        private static bool _wasConnected;
        private static bool _receivedSnapshot;
        private static bool _scanScheduled;
        private static bool _retrySeedScanInEditMode;
        // One made in this Session is shared once what it uses is.
        private static bool _newSceneSaved;
        private static bool _newSceneWaits;
        private static bool _seedReplyDelayed;
        // Those with an edit in the Inspector since the last comparison, and whether to compare all others too.
        private static readonly HashSet<GameObject> EditedObjects = new HashSet<GameObject>();
        private static bool _comparesAllObjects;
        // Only the edited objects were compared since the last time.
        private static bool _owesFullComparison;
        private const double SecondsBetweenFullComparisons = 5.0;
        private static double _nextFullComparisonAt;
        private static bool _colliderSceneReady = true;
        private static bool _suppressLocalChanges;
        private static bool _recoveryBlocked;
        private static string _status = "Offline";
        private static string _statusKorean;
        private static int _conflictCount;
        private static bool _hierarchyOnlyCreationNoticeIssued;
        private static bool _componentOnlyCreationWarningIssued;

        static TeamForgeHierarchySyncService()
        {
            // OnConnectionChanged reads the new state there, so it has to be
            // told first. Otherwise this goes on as if connected, and gives new
            // objects another identity that the next snapshot does not know.
            RuntimeHelpers.RunClassConstructor(typeof(TeamForgeAuthorityView).TypeHandle);
            TeamForgeSavedIdentityOwners.Initialize();
            TeamForgeConnectionService.Changed += OnConnectionChanged;
            TeamForgeConnectionService.HierarchyMessageReceived += OnHierarchyMessageReceived;
            TeamForgeConnectionService.ProtocolErrorReceived += OnProtocolErrorReceived;
            TeamForgeColliderSyncService.Changed += OnColliderSceneChanged;
            ObjectChangeEvents.changesPublished += OnObjectChangesPublished;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            EditorApplication.playModeStateChanged += ResumeSeedScanInEditMode;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneClosing += RememberCleanInspectorFlags;
            EditorSceneManager.sceneClosing += (scene, _) => NoteSentWork(scene);
            EditorSceneManager.sceneClosed += OnSceneClosed;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorApplication.update += Update;
            InitializeRenameRecovery();
            InitializePrimitiveDeleteRecovery();
            InitializeComponentValues();
            InitializeComponentEdits();
            InitializePrefabConversion();
            InitializeKeptScenes();
        }

        public static event Action Changed;
        internal static event Action SeedReplyDelayChanged;
        internal static bool IsSeedReplyDelayed => _seedReplyDelayed;
        internal static string StatusSummary => _status;
        // Null where edits go out and come in, and there is nothing else to tell the user.
        internal static string StatusForUser(bool isKorean) => _statusKorean == null ? null : isKorean ? _statusKorean : _status;
        public static string Status => _seedReplyDelayed
            ? _status + " A Hierarchy baseline reply is delayed. New Hierarchy edits are not being sent yet; keep your local changes."
            : _status;
        public static bool SnapshotReady => _receivedSnapshot && !_recoveryBlocked;
        public static int ConflictCount => _conflictCount;
        // Why nothing more is sent, for a test that waited in vain.
        internal static string Waiting => $"operation {_pendingOperation?.Kind}, seeds {PendingSeeds.Count}, blocked {_recoveryBlocked}, scan {_scanScheduled}, " +
            $"reopened {ReopenedSceneIds.Count}, held {Held.Gone.Count}/{Held.Moves.Count}/{Held.New.Count}/{Held.Blockers.Count}/{Held.InOtherScene.Count}, " +
            $"components {ComponentEdits.InFlight.Count}, files {TeamForgeNewAssets.HasUnsent}, collider {_colliderSceneReady}, " +
            $"next look in {LastLook.NextAt - EditorApplication.timeSinceStartup:0.0}, locks {Authority.Locks.Count}";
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
            IsGoneHere(sceneId, objectId) && TryFindLoadedScene(sceneId, out _);
        public static bool HasPendingOperation => _pendingOperation != null;

        internal static bool IsOperationPendingFor(string sceneId, string objectId) => PendingFor(sceneId, objectId) != null;

        private static TeamForgePendingHierarchyOperation PendingFor(string sceneId, string objectId)
        {
            foreach (var pending in AllPending())
                if (pending.SceneId == sceneId && pending.ObjectId == objectId) return pending;
            return null;
        }

        private static IEnumerable<TeamForgePendingHierarchyOperation> AllPending()
        {
            if (_pendingOperation == null) yield break;
            yield return _pendingOperation;
            foreach (var pending in PendingAfter) yield return pending;
        }

        // The oldest one was answered, or is given up.
        private static void FinishPending()
        {
            if (_pendingOperation == null) return;
            PendingByRequestId.Remove(_pendingOperation.RequestId);
            _pendingOperation = PendingAfter.Count != 0 ? PendingAfter.Dequeue() : null;
        }

        // Answers of another kind do not wait for a teammate's asset, so this one was not the oldest.
        private static void ForgetPending(TeamForgePendingHierarchyOperation answered)
        {
            for (var count = PendingAfter.Count; count > 0; count--)
                if (PendingAfter.Dequeue() is var pending && pending != answered) PendingAfter.Enqueue(pending);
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
                   (SiblingIndexOf(target.transform) != authoritative.SiblingIndex && !IsHeldGroup(sceneId, authoritative.ParentObjectId) &&
                    !Held.InOrder.Contains(Key(sceneId, authoritative.ParentObjectId)));
        }

        // Keep only the first outstanding Transform request across a selection
        // change. Sending still waits for the normal reconciliation gate.
        internal static bool CanRetainLockDuringRename(
            string sceneId, string objectId, GameObject target, TeamForgeTransformState confirmed)
        {
            if (!_wasConnected || !Authority.HierarchySyncAvailable || !SnapshotReady || IsAwaitingReopenTransform(sceneId) ||
                (PendingFor(sceneId, objectId) is { } pending && (pending.Kind != "rename_object" || _renamePending != null)) ||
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
                   target.transform.parent == parent && SiblingIndexOf(target.transform) == shared.SiblingIndex;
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

            PrepareRenameConnection(connected);
            if (!connected)
                for (var index = 0; index < SceneManager.sceneCount; index++) NoteSentWork(SceneManager.GetSceneAt(index));
            SavedToNote.Clear();
            ClosedInspectorFlags.Clear();
            _wasConnected = connected;
            if (connected) Held.StartConnection();
            CarryLastShared(connected);
            CarryComponentEdits(connected);
            _retrySeedScanInEditMode = false;
            _newSceneSaved = false;
            _newSceneWaits = false;
            LastLook.Forget();
            ResetPrimitiveOperations();
            RetriedSeedSceneIds.Clear();
            RejectedSeedSceneIds.Clear();
            NoRoom.Clear();
            if (connected)
            {
                _hierarchyOnlyCreationNoticeIssued = false;
                _componentOnlyCreationWarningIssued = false;
                Authoritative.Clear();
                PlayEdits.Clear();
                PendingByRequestId.Clear();
                PendingSeeds.Clear();
                ReopenedSceneIds.Clear();
                LocalObjectByKey.Clear();
                UnsafePrefabKeys.Clear();
                AuthoritativeSceneIds.Clear();
                if (LastShared.SceneIds.Count == 0) ForgetExpectedValues();
                _pendingOperation = null;
                PendingAfter.Clear();
                _receivedSnapshot = false;
                _scanScheduled = false;
                _recoveryBlocked = false;
                _conflictCount = 0;
                SetStatus("Connected; waiting for authoritative Hierarchy snapshot.");
            }
            else
            {
                PendingByRequestId.Clear();
                PendingSeeds.Clear();
                var reopened = new List<string>(ReopenedSceneIds);
                ReopenedSceneIds.Clear();
                _pendingOperation = null;
                PendingAfter.Clear();
                var failed = !_receivedSnapshot;
                _receivedSnapshot = false;
                _scanScheduled = false;
                _recoveryBlocked = false;
                TakeReopenedScenes(reopened);
                if (failed) GoOnAfterFailedConnection();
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
                    case ObjectChangeKind.ChangeRootOrder:
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                    case ObjectChangeKind.UpdatePrefabInstances:
                        // Edits can be told of together with these.
                        _scanScheduled = true;
                        LastLook.NextAt = 0.0;
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        // Someone added or removed a Component.
                        if (!AnyComponentCanBeAdded) break;
                        stream.GetChangeGameObjectStructureEvent(index, out var structure);
                        NoteEdited(ObjectOf(structure));
                        break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        // The active checkbox, Tag, Layer and Static flags and a
                        // shared Light's, Camera's or Renderer's values raise no Hierarchy event.
                        // Property edits are frequent, so Update first compares only those values,
                        // and a move, the most frequent of all, changes none of them.
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
                        var edited = ObjectOf(change);
                        if (edited is Transform) break;
                        if (TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                            TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                            AnyComponentValueEditAvailable)
                            NoteEdited(edited);
                        break;
                }
            }
        }

        private static void OnHierarchyChanged()
        {
            if (_wasConnected && !TeamForgeRemoteApplyScope.IsActive && !_suppressLocalChanges && !LastLook.IsToldOfTeammate())
            {
                _scanScheduled = true;
            }
        }

        private static void OnUndoRedo()
        {
            if (_wasConnected && !TeamForgeRemoteApplyScope.IsActive && !_suppressLocalChanges)
            {
                _scanScheduled = true;
                LastLook.NextAt = 0.0;
                NoteUndoneApply();
            }
        }

        private static void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (TryGetSceneId(scene, out var openedId))
            {
                ComponentEdits.Kept?.Forget(openedId);
                if (_receivedSnapshot) NoteOpenScenesJoined();
                else
                {
                    ForgetLastShared(openedId);
                    NoteOpenedFromFile(openedId);
                }
            }
            if (_wasConnected)
            {
                _scanScheduled = true;
                // Also after a stop: its file is no edit of what was shared since.
                if (_receivedSnapshot)
                {
                    // Reopening a Scene replaces its native instances. Track the new instances
                    // before the next user edit, including while Collider admission is pending.
                    if (TryGetSceneId(scene, out var sceneId) && AuthoritativeSceneIds.Contains(sceneId))
                    {
                        Held.ForgetScene(sceneId);
                        NoteReopenedScene(sceneId);
                        foreach (var state in Authoritative.SceneSnapshot(sceneId))
                        {
                            if (TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) &&
                                target.scene == scene)
                                LocalObjectByKey[Key(sceneId, state.ObjectId)] = target;
                        }
                    }
                    if (!_recoveryBlocked) TrySeedMissingCleanScenes();
                }
                TeamForgeNewAssets.SceneOpened();
            }
        }

        private static void OnSceneClosed(Scene scene)
        {
            _scanScheduled = _wasConnected;
        }

        private static void OnSceneSaved(Scene scene)
        {
            LeaveSceneSavedAsAnother(scene);
            NoteReusedIdentities(scene);
            TeamForgeHierarchyIdentityRegistry.RefreshSavedSceneAliases(scene);
            PreserveSavedRenames(scene);
            if (!KeepSavedScene(scene) && _receivedSnapshot && TryGetSceneId(scene, out var savedId)) SavedToNote.Add(savedId);
            // Unity can publish final saved file IDs after the save callback.
            EditorApplication.delayCall += () =>
            {
                NoteReusedIdentities(scene);
                TeamForgeHierarchyIdentityRegistry.RefreshSavedSceneAliases(scene);
                NoteNewScene(scene);
            };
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
            {
                _scanScheduled = true;
                SetStatus("Collider Scene admission is done; local Hierarchy edits are shared.");
            }
            _colliderSceneReady = ready;
            ConfirmPrimitiveDeletes();
        }

        private static void Update()
        {
            try
            {
                Tick();
            }
            // It would only fail again with the next one, and nothing of this user would reach teammates.
            catch (Exception exception) when (_wasConnected && _receivedSnapshot && !_recoveryBlocked)
            {
                Debug.LogException(exception);
                PauseHierarchyRecovery("Something went wrong here.");
            }
        }

        private static void Tick()
        {
            TeamForgeAnimationPreview.Follow();
            // Play Mode was called off before it began.
            if (!IsPlayScene) RejoinAfterPlay();
            RejoinForMissedChange();
            RejoinAfterPause();
            if (_looksForSavedScenes && !IsPlayScene) TakeSavedScenes();
            TickPrimitiveOperation();
            if (PendingSeeds.Count != 0 || _seedReplyDelayed)
                CheckSeedReplyDelay(EditorApplication.timeSinceStartup);
            // Also while the Hierarchy is busy: what an object had can only be seen before someone changes it.
            var looksAhead = _wasConnected && _receivedSnapshot && TracksComponentEdits && !TeamForgeAnimationPreview.IsOn;
            if (looksAhead) RecordQueuedComponents(MinimumRecordsPerTick, 0);
            if (looksAhead || !_wasConnected) ObserveQueuedComponents(EditorApplication.timeSinceStartup + TickBudgetSeconds);
            if (!_wasConnected || !_receivedSnapshot || _recoveryBlocked || _pendingOperation != null || PendingSeeds.Count > 0 ||
                !TeamForgeConnectionService.HasRoomForEdits)
            {
                _busyAt = EditorApplication.timeSinceStartup;
                return;
            }
            if (PlayEdits.Count != 0 || !ReconcileReopenedScenes()) return;
            TickExpectedValues();
            if (_comparesAllObjects || EditedObjects.Count != 0 || (_owesFullComparison && EditorApplication.timeSinceStartup >= _nextFullComparisonAt))
            {
                if (!_scanScheduled && LocalObjectFlagsDiffer()) _scanScheduled = true;
                if (!double.IsInfinity(PrefabLinks.LeftToTeammateSince)) PrefabLinks.EditedSince.UnionWith(EditedObjects);
                _comparesAllObjects = false;
                EditedObjects.Clear();
            }
            if (WaitsForConversion() || HeldChangeCanGo() || LastLook.IsDue) _scanScheduled = true;
            if ((!_scanScheduled && !LastLook.GoesOn) || EditorApplication.timeSinceStartup < LastLook.NextAt)
            {
                TickComponentEdits();
                TickSavedScenes();
                return;
            }

            // Their answers give rows a newer revision, which an edit sent
            // before them would not have seen. An asset made just now has to
            // be there before what uses it.
            if (ComponentEdits.InFlight.Count != 0 || TeamForgeNewAssets.HasUnsent) return;
            if (LeavesPrefabToTeammate())
            {
                if (!SendEditOfInstance()) TickComponentEdits();
                return;
            }

            if (_newSceneSaved)
            {
                _newSceneSaved = false;
                TrySeedMissingCleanScenes();
                if (PendingSeeds.Count != 0) return;
            }

            _busyAt = EditorApplication.timeSinceStartup;
            var goesOn = !_scanScheduled && LastLook.IsRecent;
            _scanScheduled = false;
            LastLook.GoesOn = false;
            ProcessOneLocalDifference(goesOn);
            // What no event tells of can have changed since that look.
            if (goesOn && _pendingOperation == null && !_recoveryBlocked) ProcessOneLocalDifference(false);
            LastLook.Finish();
        }

        private static bool LocalObjectFlagsDiffer()
        {
            var activeAvailable = TeamForgeConnectionService.HierarchyActiveStateAvailable;
            var definedTags = TeamForgeConnectionService.HierarchyObjectSettingsAvailable
                ? TeamForgeHierarchyState.DefinedTags() : null;
            bool Differs(TeamForgeHierarchyState state, GameObject target) => state.Name != NameOf(target) ||
                (activeAvailable && TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var activeSelf) &&
                    target.activeSelf != activeSelf && !TeamForgeAnimationPreview.DrivesActive(target)) ||
                (definedTags != null && state.ObjectSettingsDiffer(target, definedTags)) ||
                (!TeamForgeAnimationPreview.IsOn && ComponentValueEditKind(state, target) != null);
            // Dragging a value in the Inspector comes here again and again. A tool
            // can change others without telling, which is noticed now and then.
            var now = EditorApplication.timeSinceStartup;
            if (now >= _nextFullComparisonAt) _comparesAllObjects = true;
            _owesFullComparison = !_comparesAllObjects;
            if (_comparesAllObjects) _nextFullComparisonAt = now + SecondsBetweenFullComparisons;
            else
            {
                foreach (var target in EditedObjects)
                    if (TryFindSharedRow(target, out var row) && Differs(row, target)) return true;
                return false;
            }
            foreach (var pair in LocalObjectByKey)
                if (pair.Value != null && Authoritative.TryPeekByKey(pair.Key, out var state) && Differs(state, pair.Value)) return true;
            return false;
        }

        // One that is not in an open Scene can be a Prefab, whose instances change with it.
        private static void NoteEdited(UnityEngine.Object edited)
        {
            var target = edited as GameObject ?? (edited as Component)?.gameObject;
            if (target != null && target.scene.IsValid() && !IsPrefabModeObject(target)) EditedObjects.Add(target);
            else _comparesAllObjects = true;
        }

        // With `goesOn`, by what the last look at the Scenes found.
        private static void ProcessOneLocalDifference(bool goesOn)
        {
            if (IsPlayScene)
            {
                SetStatus("Changes in Play Mode are not shared.", "Play Mode에서 바꾸는 것은 공유하지 않아요.");
                return;
            }

            TakeEditsOfOutgoing();
            if (!goesOn && !LastLook.Take()) return;
            var (currentByScene, currentObjects) = (LastLook.ByScene, LastLook.Objects);

            // A single Unity Undo group can delete objects in several additive Scenes.
            // Look at all of them before publishing the first delete.
            List<TeamForgeHierarchyState> pendingDeletes = null;
            var waitingForDeletionPreflight = false;
            foreach (var sceneId in AuthoritativeSceneIds)
            {
                if (!TeamForgeColliderSyncService.IsSceneEditReady(sceneId))
                {
                    _colliderSceneReady = false;
                    if (TryFindLoadedScene(sceneId, out var waiting) && waiting != SceneManager.GetActiveScene() && string.IsNullOrEmpty(TeamForgeColliderSyncService.SceneId))
                        SetStatus($"Make '{waiting.name}' the active Scene once, so that TeamForge can join its Colliders and share your edits in it.",
                            $"'{waiting.name}'을(를) 한 번 활성 Scene으로 만들어 주세요. 그러면 그 Scene에서 바꾼 것도 공유돼요.");
                    else SetStatus("Waiting for Collider Scene admission before sharing local Hierarchy edits.");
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
                if (_sourcesChanged && LostSource(sceneId, previous, row => currentById.ContainsKey(row.ObjectId), out var lost))
                {
                    PauseHierarchyRecovery(lost);
                    return;
                }
                if (HoldChanges(sceneId, previous, previousById, currentById, currentObjects, ref current))
                {
                    currentById = ToDictionary(current);
                    LastLook.IsAsFound = false;
                }
                NoteSharedOrders(sceneId, previousById, current);

                // Check every missing root in this Scene before sending the first ordinary delete.
                var difference = new SceneDifference(sceneId, previous, previousById, current, currentById, currentObjects, goesOn);
                if (difference.FindMissing() || difference.RefusesDeletion()) return;
                pendingDeletes ??= difference.MissingRoots;
                // Keep the original one-operation order while checking later Scenes.
                if (pendingDeletes == null && difference.SendOne()) return;
            }
            if (_sourcesChanged && pendingDeletes == null && !waitingForDeletionPreflight) NoteNothingMissing();
            if (pendingDeletes == null || waitingForDeletionPreflight) return;
            // One that is made anew goes alone: what a teammate changed in it just now has to be seen before.
            var isTogether = TeamForgeConnectionService.HierarchyBatchesAvailable && !pendingDeletes.Exists(row => IsRetired(row.SceneId, row.ObjectId));
            using (isTogether ? TeamForgeConnectionService.BatchRealtime() : null)
                for (var index = 0; index < pendingDeletes.Count && index < SceneDifference.MaximumAtOnce; index++)
                {
                    var row = pendingDeletes[index];
                    var deletion = CreateOperation("delete_object", row, null);
                    deletion.prefabOverrides = UnsafePrefabKeys.Contains(Key(row.SceneId, row.ObjectId));
                    if (TeamForgeConnectionService.PrimitiveTemplateSyncAvailable)
                        deletion.componentEpoch = ColliderEpochOf(row.SceneId);
                    // With a Collider, each changes what the next one has to name.
                    if (!SendOperation(deletion, isMore: index != 0) || !isTogether || !string.IsNullOrEmpty(deletion.componentEpoch)) return;
                }
        }

        // Dragging an object down the list moves everything it passes up by one.
        // It is sent once, instead of each of those.
        private static void FindMovedDown(List<TeamForgeHierarchyState> previous, List<TeamForgeHierarchyState> current,
            Dictionary<string, TeamForgeHierarchyState> previousById, Dictionary<string, GameObject> currentObjects,
            ref TeamForgeHierarchyState currentState, ref TeamForgeHierarchyState previousState)
        {
            var (parentId, slot, objectId) = (currentState.ParentObjectId, currentState.SiblingIndex, currentState.ObjectId);
            var first = previous.FindIndex(row => row.ParentObjectId == parentId && row.SiblingIndex == slot);
            if (first < 0 || first + 1 >= previous.Count || previous[first + 1].ObjectId != objectId) return;
            var moved = previous[first];
            var count = 0;
            var place = -1;
            foreach (var row in current)
            {
                if (row.ParentObjectId != parentId || !previousById.TryGetValue(row.ObjectId, out var shared) || shared.ParentObjectId != parentId) continue;
                if (row.ObjectId == moved.ObjectId) place = count;
                count++;
            }
            if (place <= slot + 1 || IsHeld(moved) || !currentObjects.TryGetValue(Key(moved.SceneId, moved.ObjectId), out var target) ||
                HasPrefabDefinedPlacement(target)) return;
            currentState = moved.Clone();
            currentState.SiblingIndex = place;
            previousState = moved;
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
                if (Generated.Includes(transform)) continue;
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
                    instance == null || HasNoRoom(instance) || !PrefabUtility.IsOutermostPrefabInstanceRoot(instance) || IsPrefabModeObject(instance)) continue;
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

        private static bool SendOperation(HierarchyOperationMessage message, bool isMore = false)
        {
            if (message == null) return false;
            var pending = new TeamForgePendingHierarchyOperation(
                message.operationId,
                message.requestId,
                message.sceneId,
                message.objectId,
                message.kind,
                baseRevision: message.baseRevision);
            if (message.prefabParts != null) pending.PartIds = Array.ConvertAll(message.prefabParts, part => part.objectId);
            if (message.kind is "rename_object" or "set_active_state" or "set_object_settings" or "reparent_object") pending.Edit = message;
            return TrySendOperation(message, pending, isMore);
        }

        // With `isMore`, together with those that were sent just before.
        private static bool TrySendOperation(object message, TeamForgePendingHierarchyOperation pending, bool isMore = false)
        {
            if (_pendingOperation != null && !isMore) return false;
            if (!TeamForgeColliderSyncService.IsSceneEditReady(pending.SceneId))
            {
                _colliderSceneReady = false;
                SetStatus("Waiting for Collider Scene admission; the local Hierarchy delta is preserved.");
                return false;
            }
            if (!TeamForgeConnectionService.SendHierarchy(message, "Hierarchy operation"))
            {
                if (TeamForgeConnectionService.IsHierarchyTooLarge && pending.Kind == "create_object") NoteTooLarge(pending.ObjectId);
                SetStatus("Hierarchy operation could not be sent; local change remains pending review.", "방금 바꾼 것을 아직 보내지 못했어요. 내 Scene에는 그대로 있어요.");
                return false;
            }
            PendingByRequestId[pending.RequestId] = pending;
            if (_pendingOperation == null) _pendingOperation = pending;
            else PendingAfter.Enqueue(pending);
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
                RevertUnsafeLocalChange(error, state.SceneId, state.ObjectId, isPlacement: true);
                return true;
            }
            if (!ParentLockedByOther(state.SceneId, state.ParentObjectId)) return false;
            RevertUnsafeLocalChange(parentLockReason, state.SceneId, state.ObjectId, isPlacement: true);
            return true;
        }

        private static bool ParentLockedByOther(string sceneId, string parentObjectId)
        {
            return !string.IsNullOrWhiteSpace(parentObjectId) &&
                   Authority.Locks.TryGet(sceneId, parentObjectId, out var lockState) &&
                   lockState.ownerConnectionId != Authority.ConnectionId;
        }

        private static void RevertUnsafeLocalChange(string reason, string sceneId, string objectId, bool isPlacement = false) =>
            RevertRefusedEdit(null, reason, sceneId, objectId, isPlacement);

        // With the `kind` of the edit when that is known. What else differs, as
        // a new place that waits for a teammate, is not taken back with it.
        private static void RevertRefusedEdit(string kind, string reason, string sceneId, string objectId, bool isPlacement = false)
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
                    kind ??= (!string.IsNullOrEmpty(state.ParentObjectId) && ResolveParent(state) == null) ||
                               target.transform.parent != ResolveParent(state)
                        ? "reparent_object"
                        : isPlacement ? "reorder_sibling"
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
                SetStatus(reason, TakenBack);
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

        private static void PauseHierarchyRecovery(string detail, bool canRejoin = true)
        {
            if (!_recoveryBlocked) TeamForgeDiagnostics.Warning($"Hierarchy is paused: {detail}");
            NotePause(canRejoin);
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
            if (IsGoneHere(sceneId, objectId)) Held.Miss(Key(sceneId, objectId));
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
                     IsPrefabModeObject(parent.gameObject))) return false;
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
                SetSiblingIndexOf(target.transform, HasOtherSiblingsHere(state, parent, target.scene) ? PlaceBehindShared(state) : state.SiblingIndex);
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
            PrefabLinks.IsAtIt = false;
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
            if (!PrefabLinks.IsAtIt) NoteReferencesToRenewed();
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

            Generated.Invalidate();
            var gameObjects = ObjectsIn(scene);

            var renewed = new HashSet<GameObject>();
            if (!seedMode)
            {
                RenewConvertedObjects(scene, sceneId, renewed);
                foreach (var target in LastShared.BroughtBack)
                    if (target != null && target.scene == scene) renewed.Add(target);
                LastShared.BroughtBack.ExceptWith(renewed);
            }
            var idsByEntity = new Dictionary<EntityId, string>();
            var added = new List<(GameObject Target, string FileId)>();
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
                else if (TeamForgeObjectIdentity.TryGetGlobalObjectId(gameObject, out var fileId) &&
                         Authoritative.Contains(sceneId, fileId) && !IsRetired(sceneId, fileId) && !HasIdentityOfAnother(sceneId, gameObject, fileId))
                {
                    objectId = fileId;
                }
                else if (TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(gameObject, out var logicalId))
                {
                    objectId = logicalId;
                }
                else
                {
                    added.Add((gameObject, fileId));
                    continue;
                }
                // The Session never uses a deleted identity again. Deleting
                // something and undoing that makes a new object for everyone.
                if (!seedMode && Authoritative.IsTombstoned(sceneId, objectId))
                {
                    TeamForgeHierarchyIdentityRegistry.Retire(objectId);
                    objectId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(gameObject);
                    renewed.Add(gameObject);
                }
                idsByEntity[gameObject.GetEntityId()] = objectId;
            }
            using (TeamForgeObjectIdentity.LookForAll(added.ConvertAll(one => one.FileId), true))
                foreach (var one in added)
                    idsByEntity[one.Target.GetEntityId()] = TakeNameInFile(sceneId, one.Target, one.FileId) ?? TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(one.Target);

            PrefabLinks.Renewed.UnionWith(renewed);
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
                var key = Key(sceneId, objectId);
                Authoritative.TryPeekByKey(key, out var shared);
                var state = new TeamForgeHierarchyState
                {
                    SceneId = sceneId,
                    ObjectId = objectId,
                    Name = NameOf(gameObject),
                    ParentObjectId = parentObjectId ?? string.Empty,
                    SiblingIndex = SiblingIndexOf(gameObject.transform),
                    Transform = OwnPose(gameObject, shared),
                    CreatedRevision = 0,
                    HierarchyRevision = Authority.SessionRevision,
                    // Report it only when negotiated; the server refuses it otherwise.
                    ActiveState = TeamForgeConnectionService.HierarchyActiveStateAvailable
                        ? shared != null && TeamForgeAnimationPreview.DrivesActive(gameObject)
                            ? shared.ActiveState : TeamForgeHierarchyState.ActiveStateOf(gameObject) : string.Empty,
                };
                if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable) state.CaptureObjectSettings(gameObject);
                CaptureComponentValues(state, gameObject, shared);
                states.Add(state);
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
            // Before RestoreKeptScenes, which leaves a connection alone.
            RejoinAfterPlay();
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
            if (IsPlayScene)
            {
                _retrySeedScanInEditMode = true;
                return;
            }

            for (var index = 0; index < SceneManager.sceneCount && PendingSeeds.Count < MaximumPendingSeedRequests; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path) ||
                    !TryGetSceneId(scene, out var sceneId) || AuthoritativeSceneIds.Contains(sceneId) ||
                    RejectedSeedSceneIds.Contains(sceneId) || SeedRequestExists(sceneId))
                {
                    continue;
                }
                if (scene.isDirty)
                {
                    NoteUnsavedScene(scene, sceneId);
                    continue;
                }
                if (SeedWaitsForPreview(scene.name)) return;
                string newSceneText = null;
                if (TeamForgeNewAssets.IsNewScene(sceneId, scene.path) && !TryReadNewScene(scene, sceneId, out newSceneText)) continue;
                if (!TryCaptureScene(scene, true, out var states, out var objects, out var error))
                {
                    TeamForgeDiagnostics.Warning($"Hierarchy baseline seed skipped for '{scene.name}': {error}");
                    continue;
                }
                // Everyone knows an object of a saved Scene by its file.
                if (newSceneText != null)
                    foreach (var target in objects.Values)
                        if (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var logicalId)) TeamForgeHierarchyIdentityRegistry.Forget(logicalId);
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
                    if (TeamForgeConnectionService.IsHierarchyTooLarge && RejectedSeedSceneIds.Add(sceneId))
                        NoteSceneNotShared(sceneId, states.Count, "hierarchy_object_limit");
                    return;
                }
                PendingSeeds[requestId] = new SeedRequest(
                    sceneId, message.baseRevision, states, objects, EditorApplication.timeSinceStartup);
                if (newSceneText != null) TeamForgeNewAssets.KeepScene(sceneId, newSceneText);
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

        private static void RebuildLocalReferenceIndex(IEnumerable<TeamForgeHierarchyState> states)
        {
            LocalObjectByKey.Clear();
            UnsafePrefabKeys.Clear();
            PrefabLinks.Retired.Clear();
            PrefabLinks.Outgoing.Clear();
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

        // Prefab Mode edits the Prefab asset itself, which is shared as a file.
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
            "Edits in Prefab Mode change the Prefab asset, not an object of a Scene. Teammates get them when you save the Prefab.";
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
            if (!_receivedSnapshot) SetStopped(true);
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

        // With `korean`, it is for the user too, and the TeamForge window shows it. Without, only the Advanced window does.
        private static void SetStatus(string status, string korean = null)
        {
            if (_status == status && _statusKorean == korean)
            {
                return;
            }
            (_status, _statusKorean) = (status, korean);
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
