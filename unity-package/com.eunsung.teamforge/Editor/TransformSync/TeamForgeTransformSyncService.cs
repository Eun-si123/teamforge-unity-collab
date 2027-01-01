using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Tools.hidden is Editor-wide. Only restore it when TeamForge itself
    // changed the value, and never erase a preexisting hidden preference.
    internal sealed class TeamForgeNativeHandleVisibilityLease
    {
        private bool _scopeEnded;

        internal bool OwnsHiddenState { get; private set; }

        internal void Refresh(bool showForeignLock, bool interactionIdle)
        {
            if (_scopeEnded)
            {
                return;
            }
            if (!showForeignLock)
            {
                Restore();
                return;
            }
            if (OwnsHiddenState || Tools.hidden || !interactionIdle)
            {
                return;
            }
            Tools.hidden = true;
            OwnsHiddenState = true;
        }

        internal void EndScope()
        {
            _scopeEnded = true;
            Restore();
        }

        internal void Restore()
        {
            if (!OwnsHiddenState)
            {
                return;
            }
            // Do not overwrite an explicit change made while the lease was
            // active if the native handles are already visible.
            if (Tools.hidden)
            {
                Tools.hidden = false;
            }
            OwnsHiddenState = false;
        }
    }

    [InitializeOnLoad]
    public static partial class TeamForgeTransformSyncService
    {
        private const int MaximumRememberedOperations = 2048;
        // Every tracked object may send on one shared tick, so a selection
        // never waits on its own pending limit.
        private static int MaximumPendingLocalOperations => Math.Max(64, MaximumTrackedSelection);
        private const double IdentityValidationIntervalSeconds = 0.5;
        private const string BaselineSessionStateKey = "EunSung.TeamForge.TransformBaseline.v1";
        private static readonly TeamForgeNativeHandleVisibilityLease NativeHandleVisibility =
            new TeamForgeNativeHandleVisibilityLease();

        private static readonly HashSet<string> AppliedOperationIds =
            new HashSet<string>(StringComparer.Ordinal);
        private static readonly Queue<string> AppliedOperationOrder = new Queue<string>();
        private static readonly HashSet<string> PendingLocalOperations =
            new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, PendingTransformOperation> PendingOperationByRequestId =
            new Dictionary<string, PendingTransformOperation>(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> LatestObjectRevisions =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly HashSet<string> ProtectedConflictKeys =
            new HashSet<string>(StringComparer.Ordinal);
        private static readonly TeamForgeTransformConflictRecoveryRegistry RecoverableTransformConflicts =
            new TeamForgeTransformConflictRecoveryRegistry();
        private static readonly HashSet<string> HierarchyBlockedKeys =
            new HashSet<string>(StringComparer.Ordinal);
        private static readonly TeamForgeObjectBaselineRegistry Baseline =
            new TeamForgeObjectBaselineRegistry();
        private static readonly HashSet<Scene> InitialSnapshotLocalDirtyScenes =
            new HashSet<Scene>();
        private static IAuthorityView Authority => TeamForgeAuthorityView.Current;

        private static GameObject _selectedObject;
        private static string _selectedSceneId = string.Empty;
        private static string _selectedObjectId = string.Empty;
        private static string _selectedParentObjectId = string.Empty;
        private static string _pendingLockRequestId = string.Empty;
        private static string _pendingLockConnectionId;
        // An exact release caused by a rejected Collider admission is not
        // an unrelated loss of Transform authority.
        private static string _colliderAdmissionReleaseRequestId = string.Empty;
        private static string _colliderAdmissionReleaseSceneId = string.Empty;
        private static string _colliderAdmissionReleaseObjectId = string.Empty;
        private static TeamForgeTransformState _lastObservedState;
        private static TeamForgeTransformState _lastConfirmedState;
        private static TeamForgeTransformState _stateAtLockRequest;
        private static bool _selectedLockGranted;
        private static bool _wasConnected;
        private static bool _dirty;
        private static bool _awaitingColliderScene;
        private static bool _syncBlocked;
        private static bool _awaitingInitialTransformSnapshot;
        private static int _selectionLockSuppressionDepth;
        private static bool _finishingRemovedTargets;
        private static bool _deferredSelectionSuppressed;
        private static GameObject _hierarchyRecoveryObject;
        private static string _hierarchyRecoverySceneId = string.Empty;
        private static string _hierarchyRecoveryObjectId = string.Empty;
        private static string _hierarchyRecoveryParentObjectId = string.Empty;
        private static TeamForgeTransformState _hierarchyRecoveryObservedState;
        private static TeamForgeTransformState _hierarchyRecoveryConfirmedState;
        private static TeamForgeTransformState _hierarchyRecoveryLockRequestState;
        private static double _nextTransformSendAt;
        // With batching, tracked objects send only on a shared tick: the tick's
        // updates then leave as one batch whose rate cost is a share of the
        // selection, and the tick advances once something was sent on it.
        private static double _nextSharedTransformTickAt;
        private static bool _sharedTransformTickOpen;
        private static bool _sentOnSharedTransformTick;
        private static double _nextLockRenewalAt;
        private static double _selectedLockExpiresAt;
        private static double _nextIdentityValidationAt;
        private static string _selectedLockStatus = "Offline";

        static TeamForgeTransformSyncService()
        {
            InitializeTransformRecovery();
            RestoreBaseline();
            TeamForgeAuthorityView.Changed += RaiseChanged;
            TeamForgeConnectionService.Changed += OnConnectionChanged;
            TeamForgeConnectionService.Disconnecting += OnDisconnecting;
            TeamForgeConnectionService.TransformMessageReceived += OnTransformMessageReceived;
            TeamForgeConnectionService.ProtocolErrorReceived += OnProtocolErrorReceived;
            Selection.selectionChanged += OnSelectionChanged;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            EditorSceneManager.activeSceneChangedInEditMode += (_, __) => OnSelectionChanged();
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneSaved += OnTransformSceneSaved;
            EditorSceneManager.sceneDirtied += OnSceneDirtied;
            EditorApplication.playModeStateChanged += OnTransformPlayModeStateChanged;
            Undo.postprocessModifications += OnPostprocessModifications;
            ObjectChangeEvents.changesPublished += NoteMoves;
            Undo.undoRedoPerformed += OnUndoRedo;
            // End the Editor-wide UI lease first. Recovery can publish a
            // synchronous state change while a foreign lock is still visible.
            AssemblyReloadEvents.beforeAssemblyReload += NativeHandleVisibility.EndScope;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeTransformAssemblyReload;
            EditorApplication.quitting += NativeHandleVisibility.EndScope;
            EditorApplication.quitting += PreserveRecoveryBeforeEndingScope;
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.update += Update;
        }

        public static event Action Changed;

        public static TeamForgeLockRegistry Locks => Authority.Locks;
        public static long CurrentRevision => Authority.SessionRevision;
        public static int SnapshotConflictCount { get; private set; }
        // These describe the active selection, even while a handler works on
        // another selected object.
        public static string SelectedObjectId =>
            ReferenceEquals(_focus, PrimaryTarget) ? _selectedObjectId : PrimaryTarget.ObjectId;
        public static string SelectedLockStatus => ComposeSelectionStatus();
        public static bool SelectedObjectBlocked =>
            ReferenceEquals(_focus, PrimaryTarget) ? _syncBlocked : PrimaryTarget.SyncBlocked;
        internal static GameObject TrackedObject =>
            ReferenceEquals(_focus, PrimaryTarget) ? _selectedObject : PrimaryTarget.Object;
        internal static TeamForgeObjectBaselineRegistry SelectionBaseline => Baseline;

        internal static void ObserveAuthoritativeRevision(long revision)
        {
            TeamForgeAuthorityView.ObserveRevision(revision);
        }

        internal static void ApplyHierarchyAuthoritativeState(
            IEnumerable<TeamForgeHierarchyState> changedObjects,
            string sceneId,
            IEnumerable<string> deletedObjectIds)
        {
            var activeSelection = Selection.activeGameObject;
            // Selected objects that are not tracked yet: a fresh create or
            // duplicate awaiting acceptance, or a selection made before the
            // Hierarchy snapshot. Accepting one of them starts its tracking.
            // Each candidate's identity is resolved once here; a changed state
            // is then compared by key and confirmed against the updated baseline.
            var untrackedSelection = new List<(GameObject Target, string SceneId, string ObjectId)>();
            foreach (var selected in UntrackedSelectedObjects())
            {
                if (TryGetSceneId(selected, out var selectedSceneId) &&
                    TeamForgeObjectIdentity.TryGetCanonicalObjectId(selected, null, out var selectedObjectId))
                {
                    untrackedSelection.Add((selected, selectedSceneId, selectedObjectId));
                }
            }
            var acceptedSelection = new List<KeyValuePair<GameObject, TeamForgeHierarchyState>>();

            if (changedObjects != null)
            {
                foreach (var state in changedObjects)
                {
                    if (state == null)
                    {
                        continue;
                    }
                    Baseline.Upsert(state.SceneId, state.ObjectId, state.ParentObjectId);
                    ObserveRecoveryHierarchy(state);
                    ObserveMovedConflict(state);
                    HierarchyBlockedKeys.Remove(ObjectKey(state.SceneId, state.ObjectId));
                    var trackedState = TargetFor(state.SceneId, state.ObjectId);
                    if (trackedState != null)
                    {
                        using (FocusOn(trackedState))
                        {
                            _selectedParentObjectId = state.ParentObjectId;
                            RestoreTransformConflictBlock();
                        }
                    }
                    else
                    {
                        for (var index = 0; index < untrackedSelection.Count; index++)
                        {
                            var candidate = untrackedSelection[index];
                            if (state.SceneId == candidate.SceneId &&
                                state.ObjectId == candidate.ObjectId &&
                                Baseline.TryGetCanonicalObjectId(candidate.SceneId, candidate.Target, out var candidateObjectId) &&
                                MatchesAuthoritativeSelection(candidate.SceneId, candidateObjectId, state))
                            {
                                acceptedSelection.Add(
                                    new KeyValuePair<GameObject, TeamForgeHierarchyState>(candidate.Target, state));
                                untrackedSelection.RemoveAt(index);
                                break;
                            }
                        }
                    }
                }
            }
            if (deletedObjectIds != null)
            {
                foreach (var objectId in deletedObjectIds)
                {
                    Baseline.Remove(sceneId, objectId);
                    HierarchyBlockedKeys.Remove(ObjectKey(sceneId, objectId));
                    ProtectedConflictKeys.Remove(ObjectKey(sceneId, objectId));
                    RecoverableTransformConflicts.Remove(sceneId, objectId);
                    LatestObjectRevisions.Remove(ObjectKey(sceneId, objectId));
                    RecoveryShared.Remove(ObjectKey(sceneId, objectId));
                }
            }

            // A freshly-created object is selected by Unity before its create_object operation
            // is acknowledged. The initial selection callback therefore sees no Transform
            // baseline entry and intentionally refuses to track it. Once Hierarchy authority
            // accepts that same object, retry tracking it immediately (each selected object
            // of a multi-selection the same way).
            if (acceptedSelection.Count > 0 && Selection.activeGameObject == activeSelection)
            {
                TrackAcceptedSelection(acceptedSelection);
            }
        }

        internal static void CompleteHierarchyReconciliation(string sceneId, string objectId)
        {
            if (string.IsNullOrWhiteSpace(sceneId) || string.IsNullOrWhiteSpace(objectId))
            {
                return;
            }

            using (FocusOn(TargetFor(sceneId, objectId)))
            {
                if (_selectedObject != null &&
                    _selectedSceneId == sceneId &&
                    _selectedObjectId == objectId &&
                    Baseline.TryGetCanonicalParentObjectId(
                        sceneId,
                        _selectedObject,
                        out var trackedParentObjectId) &&
                    Baseline.MatchesParent(sceneId, objectId, trackedParentObjectId))
                {
                    HierarchyBlockedKeys.Remove(ObjectKey(sceneId, objectId));
                    _selectedParentObjectId = trackedParentObjectId;
                    RestoreTransformConflictBlock();
                    _nextIdentityValidationAt = 0;
                    ValidateTrackedTargetOrSuspend();
                    ClearHierarchyRecovery(sceneId, objectId);
                    return;
                }
            }

            var activeSelection = Selection.activeGameObject;
            if (activeSelection == null ||
                Selection.gameObjects == null ||
                Selection.gameObjects.Length != 1 ||
                !TryGetSceneId(activeSelection, out var activeSceneId) ||
                activeSceneId != sceneId ||
                !Baseline.TryGetCanonicalObjectId(sceneId, activeSelection, out var activeObjectId) ||
                activeObjectId != objectId ||
                !Baseline.TryGetCanonicalParentObjectId(sceneId, activeSelection, out var activeParentObjectId) ||
                !Baseline.MatchesParent(sceneId, objectId, activeParentObjectId))
            {
                // Back in its shared parent, it can be moved when it is selected next.
                if (TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var restored) && restored != null &&
                    Baseline.TryGetCanonicalParentObjectId(sceneId, restored, out var restoredParentObjectId) &&
                    Baseline.MatchesParent(sceneId, objectId, restoredParentObjectId))
                    HierarchyBlockedKeys.Remove(ObjectKey(sceneId, objectId));
                ClearHierarchyRecovery(sceneId, objectId);
                return;
            }

            HierarchyBlockedKeys.Remove(ObjectKey(sceneId, objectId));
            BeginTrackingSelection(_wasConnected);
            ClearHierarchyRecovery(sceneId, objectId);
        }

        internal static void ConfirmHierarchyRecoveryTransform(string sceneId, string objectId, TeamForgeTransformState state)
        {
            var tracked = TargetFor(sceneId, objectId);
            if (tracked != null)
            {
                using (FocusOn(tracked))
                {
                    _lastConfirmedState = state.Clone();
                    _lastObservedState = state.Clone();
                    _stateAtLockRequest = state.Clone();
                    _dirty = false;
                }
            }
            if (_hierarchyRecoverySceneId == sceneId && _hierarchyRecoveryObjectId == objectId)
            {
                _hierarchyRecoveryConfirmedState = state.Clone();
                _hierarchyRecoveryObservedState = state.Clone();
                _hierarchyRecoveryLockRequestState = state.Clone();
            }
            ConfirmSecondaryHierarchyRecoveryPose(sceneId, objectId, state);
        }

        public static bool TryGetSelectedLock(out TeamForgeLockRecord lockState)
        {
            using (FocusOn(PrimaryTarget))
            {
                return Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out lockState);
            }
        }

        public static bool RequestSelectedLock()
        {
            using (FocusOn(PrimaryTarget))
            {
                // An explicit request is the user's retry after a lock-limit refusal.
                _lockLimitRefused = false;
                return SendLockRequest(false);
            }
        }

        public static bool ReleaseSelectedLock()
        {
            using (FocusOn(PrimaryTarget))
            {
                return ReleaseFocusedLock();
            }
        }

        private static bool ReleaseFocusedLock()
        {
            if (_selectedObject == null ||
                string.IsNullOrWhiteSpace(_selectedObjectId) ||
                !Authority.TransformSyncAvailable)
            {
                return false;
            }

            TrySendCurrentTransform(true);
            var message = new LockReleaseMessage
            {
                type = "lock_release",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId,
                sceneId = _selectedSceneId,
                objectId = _selectedObjectId,
            };
            var sent = TeamForgeConnectionService.SendTransform(message, "Lock release");
            if (sent)
            {
                _selectedLockGranted = false;
                _selectedLockExpiresAt = 0;
                _pendingLockRequestId = string.Empty;
                _focus.InitialAdmissionConnection = null;
                SetStatus("Lock release requested.");
            }
            return sent;
        }

        internal static IDisposable SuppressSelectionLock()
        {
            _selectionLockSuppressionDepth += 1;
            return new SelectionLockSuppressionScope();
        }

        private static void OnConnectionChanged()
        {
            TeamForgeHierarchyIdentityRegistry.BeginConnectionIdentityEpoch(
                Authority.IsConnected ? Authority.ConnectionId : string.Empty);
            var connected =
                Authority.IsConnected &&
                Authority.TransformSyncAvailable;
            var wasConnected = _wasConnected;
            if (!connected && wasConnected) EndKeptPoses();
            OnRecoveryConnectionChanged(connected, wasConnected);
            _wasConnected = connected;

            // A large drag may spend several seconds of the old connection's
            // budget. Never delay a new connection's first edit with that debt,
            // or carry an in-flight tick across the transition.
            if (connected != wasConnected)
            {
                ResetOwnedPlaySnapshotProtection();
                _nextSharedTransformTickAt = 0;
                _sharedTransformTickOpen = false;
                _sentOnSharedTransformTick = false;
            }

            if (connected && !wasConnected)
            {
                ClearHierarchyRecovery();
                AppliedOperationIds.Clear();
                AppliedOperationOrder.Clear();
                PendingLocalOperations.Clear();
                PendingOperationByRequestId.Clear();
                LatestObjectRevisions.Clear();
                PlayModeDeferredTransforms.Clear();
                ClosedSceneTransforms.Clear();
                ProtectedConflictKeys.Clear();
                RecoverableTransformConflicts.Clear();
                SnapshotConflictCount = 0;
                BeginInitialTransformSnapshotDirtyTracking();
                CaptureLoadedCleanSceneBaselines();
                BeginTrackingSelection(true);
            }
            else if (!connected && wasConnected)
            {
                ClearHierarchyRecovery();
                ResetAllSelectionTracking();
                AppliedOperationIds.Clear();
                AppliedOperationOrder.Clear();
                PendingLocalOperations.Clear();
                PendingOperationByRequestId.Clear();
                LatestObjectRevisions.Clear();
                PlayModeDeferredTransforms.Clear();
                ClosedSceneTransforms.Clear();
                ProtectedConflictKeys.Clear();
                RecoverableTransformConflicts.Clear();
                ResetInitialTransformSnapshotDirtyTracking();
                SnapshotConflictCount = 0;
                SetStatus(
                    Authority.IsConnected
                        ? "Server does not support Transform Sync."
                        : "Offline");
            }
            else if (!connected &&
                     Authority.IsConnected)
            {
                ResetInitialTransformSnapshotDirtyTracking();
                SetStatus("Server does not support Transform Sync.");
            }

            RefreshNativeHandleVisibility();
            RaiseChanged();
        }

        private static void OnDisconnecting()
        {
            using var batch = TeamForgeConnectionService.BatchRealtime();
            using var checkpoint = SaveRecoveryTogether(); // Ends first.
            PreserveRecoveryBeforeEndingScope();
            FinishTrackingSelection(!TeamForgeConnectionService.DurableSessionRecoveryAvailable);
        }

        private static void OnSelectionChanged()
        {
            if (_finishingRemovedTargets)
            {
                // Redispatch runs after nested scopes have closed. Preserve
                // their restriction against auto-locking a navigation target.
                _deferredSelectionSuppressed = _selectionLockSuppressionDepth > 0 || TeamForgeRemoteApplyScope.IsActive;
                return;
            }
            if (_selectedObject != null && TeamForgeRemoteApplyScope.IsActive) return;

            // One selection change locks or releases every selected object; with a
            // server that negotiated it, those messages share frames (#1143).
            using var batch = TeamForgeConnectionService.BatchRealtime();
            using var checkpoint = SaveRecoveryTogether(); // Ends first.
            var suppressAutomaticLock = _selectionLockSuppressionDepth > 0;

            if (_selectedObject != null && Selection.activeGameObject == _selectedObject &&
                Selection.gameObjects is { Length: 1 } && IsHierarchyReconciliationInProgress())
            {
                // Keep the active object's pending reconciliation, not the
                // locks of objects that just left a multiple selection.
                if (ReferenceEquals(_focus, PrimaryTarget) && !PlayModeActive &&
                    (SecondaryTargets.Count != 0 || UntrackedSelectionNotes.Count != 0))
                {
                    // Sending a final move can synchronously notify listeners.
                    // Finish once, then honor the latest actual selection.
                    var kept = _selectedObject;
                    _deferredSelectionSuppressed = false;
                    _finishingRemovedTargets = true;
                    try
                    {
                        FinishSecondaryTargets(sendFinalTransform: true, changingSelection: true);
                        RaiseChanged();
                    }
                    finally { _finishingRemovedTargets = false; }
                    if (Selection.activeGameObject != kept || Selection.gameObjects is not { Length: 1 })
                    {
                        using var navigation = _deferredSelectionSuppressed ? SuppressSelectionLock() : null;
                        OnSelectionChanged();
                    }
                }
                return;
            }

            var retainedLease = false;
            var pending = suppressAutomaticLock ? null : TakeContinuousLockRequests(out retainedLease);
            if (retainedLease) RebindWithHeldLeases(pending);
            else
            {
                FinishTrackingSelection(changingSelection: true);
                BeginChangedSelection(!suppressAutomaticLock, pending);
            }
            RefreshNativeHandleVisibility();
        }

        private static void OnHierarchyChanged()
        {
            ForEachTrackedTarget(ValidateTrackedTargetAfterHierarchyChange);
        }

        private static void ValidateTrackedTargetAfterHierarchyChange()
        {
            _nextIdentityValidationAt = 0;
            if (_selectedObject == null || IsHierarchyReconciliationInProgress())
            {
                return;
            }
            ValidateTrackedTargetOrSuspend();
        }

        private static void OnSceneGUI(SceneView sceneView)
        {
            RefreshNativeHandleVisibility();
            if (sceneView == null ||
                Event.current == null || Event.current.type != EventType.Repaint ||
                sceneView.position.width < 180f || sceneView.position.height < 110f ||
                !_wasConnected ||
                !TryGetSceneViewForeignLock(out var target, out var owner, out _))
            {
                return;
            }

            // Show two passive cues, including during a protected conflict: a
            // fixed banner and a label at the selected object's pivot. Neither
            // captures SceneView input, disables Unity tools or changes Undo.
            // The separate singleton-only native handle lease remains unchanged.
            var content = new GUIContent(SceneViewForeignLockBanner(target, owner));
            var style = new GUIStyle(EditorStyles.helpBox)
            {
                wordWrap = true,
                fontStyle = FontStyle.Bold,
            };
            var width = Mathf.Max(120f, Mathf.Min(360f, sceneView.position.width - 24f));
            var height = style.CalcHeight(content, width);

            var camera = sceneView.camera;
            var pivot = target.transform.position;
            if (camera != null &&
                Vector3.Dot(camera.transform.forward, pivot - camera.transform.position) > 0f)
            {
                var badgeStyle = new GUIStyle(EditorStyles.helpBox)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold,
                };
                Handles.Label(
                    pivot + camera.transform.up * HandleUtility.GetHandleSize(pivot) * 0.3f,
                    SceneViewForeignLockBadge(owner),
                    badgeStyle);
            }

            Handles.BeginGUI();
            try
            {
                GUI.Label(new Rect(12f, 12f, width, height), content, style);
            }
            finally
            {
                Handles.EndGUI();
            }
        }

        internal static string SceneViewForeignLockBanner(GameObject target, string owner)
        {
            var korean = TeamForgeEditorLanguage.UseKorean();
            // The active target can be locked while another selected object
            // is still movable. Name the affected object in either order.
            if (Selection.count > 1)
            {
                var name = SceneViewLockLabel(target.name, korean ? "선택한 오브젝트" : "A selected object");
                return korean
                    ? $"TeamForge · 보기 전용 · {name} (잠금: {owner})\n이 Transform의 로컬 변경은 되돌려집니다."
                    : $"TeamForge · VIEW ONLY · {name} is locked by {owner}\nLocal edits to this Transform will be reverted.";
            }
            return korean
                ? $"TeamForge · 보기 전용 · 잠금: {owner}\n이 에디터에서 이 Transform을 이동할 수 없습니다. 로컬 변경은 되돌려집니다."
                : $"TeamForge · VIEW ONLY · Locked by {owner}\nThis editor cannot move this Transform. Local edits will be reverted.";
        }

        internal static string SceneViewForeignLockBadge(string owner)
        {
            return TeamForgeEditorLanguage.UseKorean() ? $"보기 전용 · {owner}" : $"VIEW ONLY · {owner}";
        }

        private static string SceneViewLockLabel(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            const int limit = 48;
            if (value.Length > limit)
            {
                var end = char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
                value = value.Substring(0, end) + "…";
            }
            return value.Replace('\r', ' ').Replace('\n', ' ');
        }

        internal static bool TryGetSceneViewForeignLock(
            out GameObject target, out string owner, out bool isSecondary)
        {
            target = null;
            owner = string.Empty;
            isSecondary = false;
            var authority = Authority;
            if (!authority.IsConnected || !authority.TransformSyncAvailable ||
                string.IsNullOrWhiteSpace(authority.ConnectionId))
            {
                return false;
            }

            // Prefer the active object's original cue. A locked secondary can
            // explain a partial group drag without hiding Editor-wide tools.
            StoreFocusedTarget();
            for (var i = 0; i <= SecondaryTargets.Count; i++)
            {
                var tracked = SelectionSlot(i);
                if (tracked.Object == null ||
                    string.IsNullOrWhiteSpace(tracked.SceneId) ||
                    string.IsNullOrWhiteSpace(tracked.ObjectId) ||
                    !authority.Locks.TryGet(tracked.SceneId, tracked.ObjectId, out var record) ||
                    !Selection.Contains(tracked.Object) ||
                    !TryGetForeignLockOwnerLabel(record, authority.ConnectionId, out owner))
                {
                    continue;
                }

                target = tracked.Object;
                isSecondary = i != 0;
                return true;
            }

            owner = string.Empty;
            return false;
        }

        private static bool TryGetForeignLockOwnerLabel(
            TeamForgeLockRecord lockState,
            string localConnectionId,
            out string owner)
        {
            owner = string.Empty;
            // Never present the selected object as foreign-owned without an
            // active, identity-bearing connection and a different owner.
            if (lockState == null ||
                string.IsNullOrWhiteSpace(localConnectionId) ||
                string.IsNullOrWhiteSpace(lockState.ownerConnectionId) ||
                string.Equals(lockState.ownerConnectionId, localConnectionId, StringComparison.Ordinal))
            {
                return false;
            }

            owner = SceneViewLockLabel(lockState.ownerDisplayName, TeamForgeEditorLanguage.UseKorean() ? "다른 팀원" : "another editor");
            return true;
        }

        private static void RefreshNativeHandleVisibility()
        {
            // This suppresses only Unity's built-in Move/Rotate/Scale handles;
            // Inspector, scripts and custom Editor handles remain protected by
            // the existing server authority and reactive Transform recovery.
            // Notifications from a secondary target can arrive synchronously
            // while it is in focus; the Editor-wide flag still belongs to the
            // active selection rather than to that transient focus.
            var primaryFocused = ReferenceEquals(_focus, PrimaryTarget);
            var target = primaryFocused ? _selectedObject : PrimaryTarget.Object;
            var sceneId = primaryFocused ? _selectedSceneId : PrimaryTarget.SceneId;
            var objectId = primaryFocused ? _selectedObjectId : PrimaryTarget.ObjectId;
            var shouldHide = _wasConnected &&
                             Authority.IsConnected &&
                             Authority.TransformSyncAvailable &&
                             !EditorApplication.isPlayingOrWillChangePlaymode &&
                             target != null &&
                             Selection.activeGameObject == target &&
                             !string.IsNullOrWhiteSpace(sceneId) &&
                             !string.IsNullOrWhiteSpace(objectId) &&
                             Authority.Locks.TryGet(sceneId, objectId, out var owner) &&
                             TryGetForeignLockOwnerLabel(owner, Authority.ConnectionId, out _) &&
                             // The lease is Editor-wide, so count all selected objects.
                             Selection.count == 1;
            NativeHandleVisibility.Refresh(shouldHide, GUIUtility.hotControl == 0);
        }

        private static void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (!Baseline.RegisterCleanScene(scene, out var error) && _wasConnected)
            {
                TeamForgeDiagnostics.Warning($"Scene was not added to the Transform baseline: {error}");
            }
            if (!TeamForgeHierarchySyncService.CoordinatesReopenTransform(scene))
            {
                ApplyClosedSceneTransforms(scene);
            }
            OnSelectionChanged();
        }

        private static void OnSceneDirtied(Scene scene)
        {
            if (!_awaitingInitialTransformSnapshot ||
                TeamForgeRemoteApplyScope.IsActive ||
                !scene.IsValid() ||
                !scene.isLoaded)
            {
                return;
            }

            InitialSnapshotLocalDirtyScenes.Add(scene);
        }

        private static void BeginTrackingTarget(GameObject selected, bool requestImmediately,
            Dictionary<GameObject, TrackedTransformTarget> pending = null)
        {
            StopSendingKeptPose(selected);
            ResetSelectionTracking();
            var resolution = ResolveTransformSelectionIdentity(selected);
            if (!resolution.CanTrack)
            {
                if (ReferenceEquals(_focus, PrimaryTarget)
                        ? TryResumeHierarchyRecovery(selected)
                        : TryResumeSecondaryHierarchyRecovery(selected))
                {
                    return;
                }
                ApplySelectionRejection(resolution);
                return;
            }

            _selectedObject = selected;
            _selectedObjectId = resolution.ObjectId;
            _selectedSceneId = resolution.SceneId;
            _selectedParentObjectId = resolution.ParentObjectId;
            var kept = TakeKeptPose(selected);
            _focus.KeptPose = kept != null;
            if (pending != null && pending.TryGetValue(selected, out var prior) &&
                (prior.SelectionLease != null ||
                    (prior.AwaitingColliderScene ? prior.InitialAdmissionConnection : prior.PendingConnectionId) == Authority.ConnectionId) &&
                prior.SceneId == _selectedSceneId &&
                prior.ObjectId == _selectedObjectId && prior.ParentObjectId == _selectedParentObjectId)
            {
                _focus.InitialAdmissionConnection = prior.InitialAdmissionConnection;
                _focus.KeptPose |= prior.KeptPose;
                _awaitingColliderScene = prior.AwaitingColliderScene;
                _pendingLockConnectionId = prior.PendingConnectionId;
                _pendingLockRequestId = prior.PendingLockRequestId;
                _lastObservedState = prior.LastObserved;
                _lastConfirmedState = prior.LastConfirmed;
                _stateAtLockRequest = prior.StateAtLockRequest;
                if (prior.SelectionLease != null) ResumeSelectionLease(prior);
                else SetStatus(prior.Status);
                return;
            }
            _lastObservedState = requestImmediately && pending != null &&
                pending.TryGetValue(selected, out var navigation) && navigation.Object == selected &&
                navigation.SceneId == _selectedSceneId && navigation.ObjectId == _selectedObjectId &&
                navigation.ParentObjectId == _selectedParentObjectId && CanCarryNavigationDrag(navigation)
                ? navigation.LastConfirmed : kept ??
                (TeamForgeAnimationPreview.DrivesPose(selected) ? TeamForgeHierarchySyncService.SharedPoseOf(_selectedSceneId, _selectedObjectId) : null) ??
                TeamForgeTransformState.Capture(selected.transform);
            _lastConfirmedState = _lastObservedState?.Clone();
            _stateAtLockRequest = _lastObservedState?.Clone();
            _dirty = false;
            _syncBlocked = false;
            _nextTransformSendAt = 0;
            _nextIdentityValidationAt = 0;

            if (!Authority.IsConnected ||
                !Authority.TransformSyncAvailable)
            {
                SetStatus("Selected object is ready; connect to a Phase 2 server.");
                return;
            }

            if (requestImmediately)
            {
                if (!SendLockRequest(false) && _awaitingColliderScene &&
                    !Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out _))
                    _focus.InitialAdmissionConnection = Authority.ConnectionId;
            }
            else
            {
                SetStatus("Navigation selection; lock will be requested on edit.");
            }
        }

        internal static TeamForgeTransformSelectionResolution ResolveTransformSelectionIdentity(
            GameObject selected)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return SelectionResolution(selected, TeamForgeTransformSelectionRejection.PlayMode);
            }
            if (selected == null)
            {
                return SelectionResolution(null, TeamForgeTransformSelectionRejection.NoSelection);
            }
            if (Selection.gameObjects != null && Selection.gameObjects.Length > MaximumTrackedSelection && !IsSendingKeptPose)
            {
                return SelectionResolution(selected, TeamForgeTransformSelectionRejection.MultipleSelection);
            }
            if (PrefabStageUtility.GetPrefabStage(selected) != null)
            {
                return SelectionResolution(selected, TeamForgeTransformSelectionRejection.PrefabStage);
            }
            if (Authority.IsConnected &&
                Authority.HierarchySyncAvailable &&
                !TeamForgeHierarchySyncService.SnapshotReady)
            {
                return SelectionResolution(
                    selected,
                    TeamForgeTransformSelectionRejection.AwaitingHierarchySnapshot);
            }
            if (!TryGetSceneId(selected, out var sceneId))
            {
                return SelectionResolution(
                    selected,
                    TeamForgeTransformSelectionRejection.SceneIdentityUnavailable);
            }
            if (!Baseline.TryGetCanonicalObjectId(sceneId, selected, out var objectId))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    string.Empty,
                    string.Empty,
                    TeamForgeTransformSelectionRejection.ObjectIdentityUnavailable);
            }
            if (!Baseline.TryGetCanonicalParentObjectId(sceneId, selected, out var parentObjectId))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    objectId,
                    string.Empty,
                    TeamForgeTransformSelectionRejection.ParentIdentityUnavailable);
            }
            if (HierarchyBlockedKeys.Contains(ObjectKey(sceneId, objectId)))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    objectId,
                    parentObjectId,
                    TeamForgeTransformSelectionRejection.HierarchyBlocked);
            }
            if (!Baseline.Contains(sceneId, objectId))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    objectId,
                    parentObjectId,
                    TeamForgeTransformSelectionRejection.BaselineMissing);
            }
            if (!Baseline.MatchesParent(sceneId, objectId, parentObjectId))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    objectId,
                    parentObjectId,
                    TeamForgeTransformSelectionRejection.ParentMismatch);
            }
            if (ProtectedConflictKeys.Contains(ObjectKey(sceneId, objectId)))
            {
                return new TeamForgeTransformSelectionResolution(
                    selected,
                    sceneId,
                    objectId,
                    parentObjectId,
                    TeamForgeTransformSelectionRejection.ProtectedConflict);
            }
            return new TeamForgeTransformSelectionResolution(
                selected,
                sceneId,
                objectId,
                parentObjectId,
                TeamForgeTransformSelectionRejection.None);
        }

        internal static bool MatchesAuthoritativeSelection(
            string activeSceneId,
            string activeObjectId,
            TeamForgeHierarchyState state)
        {
            return state != null &&
                   !string.IsNullOrWhiteSpace(activeSceneId) &&
                   !string.IsNullOrWhiteSpace(activeObjectId) &&
                   state.SceneId == activeSceneId &&
                   state.ObjectId == activeObjectId;
        }

        private static TeamForgeTransformSelectionResolution SelectionResolution(
            GameObject selected,
            TeamForgeTransformSelectionRejection rejection)
        {
            return new TeamForgeTransformSelectionResolution(
                selected,
                string.Empty,
                string.Empty,
                string.Empty,
                rejection);
        }

        private static void ApplySelectionRejection(
            TeamForgeTransformSelectionResolution resolution)
        {
            switch (resolution.Rejection)
            {
                case TeamForgeTransformSelectionRejection.PlayMode:
                    SetStatus("Transform Sync is disabled in Play Mode.");
                    break;
                case TeamForgeTransformSelectionRejection.NoSelection:
                    SetStatus("No GameObject selected.");
                    break;
                case TeamForgeTransformSelectionRejection.MultipleSelection:
                    SetStatus(
                        $"{Selection.gameObjects?.Length ?? 0} GameObjects are selected, more than the {MaximumTrackedSelection} that can be locked together. " +
                        "What you move is shared a few at a time.");
                    break;
                case TeamForgeTransformSelectionRejection.PrefabStage:
                    SetStatus("Prefab Mode is outside the Phase 2 Transform Sync scope.");
                    break;
                case TeamForgeTransformSelectionRejection.AwaitingHierarchySnapshot:
                    SetStatus("Waiting for the authoritative Hierarchy snapshot before Transform tracking.");
                    break;
                case TeamForgeTransformSelectionRejection.HierarchyBlocked:
                    SetStatus("Hierarchy changed locally; Phase 2 Transform Sync is blocked for this object.");
                    break;
                case TeamForgeTransformSelectionRejection.BaselineMissing:
                    SetStatus(
                        "Object is not in the clean Scene baseline. " +
                        "Save/reload the same Scene in every Editor, then reconnect.");
                    break;
                case TeamForgeTransformSelectionRejection.ParentMismatch:
                    HierarchyBlockedKeys.Add(ObjectKey(resolution.SceneId, resolution.ObjectId));
                    SetStatus(
                        "Parent differs from the clean Scene baseline; Phase 2 Transform Sync is blocked.");
                    break;
                case TeamForgeTransformSelectionRejection.ProtectedConflict:
                    _syncBlocked = true;
                    SetStatus(RecoverableTransformConflicts.IsUnsavedLocal(resolution.SceneId, resolution.ObjectId)
                        ? "This object's unsaved local Transform differs from the shared one. " + UnsavedLocalConflictChoice
                        : "This object has an unresolved local Transform conflict. " +
                          "Review/save or revert it, then disconnect and reconnect.");
                    break;
                default:
                    SetStatus("Save the Scene before synchronizing this object.");
                    break;
            }
        }

        private static void FinishTrackingTarget(bool sendFinalTransform, bool changingSelection = false)
        {
            if (_focus.KeptPose && !_selectedLockGranted && !IsSendingKeptPose)
            {
                WaitWithKeptPose();
                return;
            }
            if (changingSelection) RestoreRefusedFirstDragBeforeReset();
            // If selection beats Update, reject an ordinary view-only preview before
            // checkpointing it over a real draft. A failed revert still gets preserved.
            var restoreFirst = changingSelection && IsPeerLockedPreview();
            if (restoreFirst) RestoreForeignLockedSelectionBeforeReset();
            PreserveCurrentRecoveryIntent(false);
            if (!restoreFirst) RestoreForeignLockedSelectionBeforeReset();
            if (ReferenceEquals(_focus, PrimaryTarget))
            {
                PreserveHierarchyRecovery();
            }
            else if (_selectedObject != null && IsHierarchyReconciliationInProgress())
            {
                PreserveSecondaryHierarchyRecovery();
            }
            if (_selectedObject != null && _selectedLockGranted)
            {
                if (sendFinalTransform)
                {
                    TrySendCurrentTransform(true);
                }
                SendLockReleaseFor(_selectedSceneId, _selectedObjectId, leavingSelection: true);
            }
            NoteUnsentMove();
            ResetSelectionTracking();
        }

        private static void PreserveHierarchyRecovery()
        {
            if (_selectedObject == null || !IsHierarchyReconciliationInProgress())
            {
                return;
            }

            _hierarchyRecoveryObject = _selectedObject;
            _hierarchyRecoverySceneId = _selectedSceneId;
            _hierarchyRecoveryObjectId = _selectedObjectId;
            _hierarchyRecoveryParentObjectId = _selectedParentObjectId;
            _hierarchyRecoveryObservedState = _lastObservedState?.Clone();
            _hierarchyRecoveryConfirmedState = _lastConfirmedState?.Clone();
            _hierarchyRecoveryLockRequestState = _stateAtLockRequest?.Clone();
        }

        private static bool TryResumeHierarchyRecovery(GameObject selected)
        {
            if (selected == null ||
                selected != _hierarchyRecoveryObject ||
                string.IsNullOrWhiteSpace(_hierarchyRecoverySceneId) ||
                string.IsNullOrWhiteSpace(_hierarchyRecoveryObjectId) ||
                !TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                    _hierarchyRecoverySceneId,
                    _hierarchyRecoveryObjectId,
                    selected))
            {
                return false;
            }

            _selectedObject = selected;
            _selectedSceneId = _hierarchyRecoverySceneId;
            _selectedObjectId = _hierarchyRecoveryObjectId;
            _selectedParentObjectId = _hierarchyRecoveryParentObjectId;
            _lastObservedState = _hierarchyRecoveryObservedState?.Clone();
            _lastConfirmedState = _hierarchyRecoveryConfirmedState?.Clone();
            _stateAtLockRequest = _hierarchyRecoveryLockRequestState?.Clone();
            _selectedLockGranted = false;
            _dirty = false;
            RestoreTransformConflictBlock();
            _nextTransformSendAt = 0;
            _nextIdentityValidationAt = 0;
            if (!_syncBlocked) SetStatus("Hierarchy reconciliation in progress; Transform authority is paused.");
            return true;
        }

        private static void ClearHierarchyRecovery(string sceneId = null, string objectId = null)
        {
            ClearSecondaryHierarchyRecoveries(sceneId, objectId);
            if (!string.IsNullOrWhiteSpace(sceneId) &&
                (_hierarchyRecoverySceneId != sceneId || _hierarchyRecoveryObjectId != objectId))
            {
                return;
            }

            _hierarchyRecoveryObject = null;
            _hierarchyRecoverySceneId = string.Empty;
            _hierarchyRecoveryObjectId = string.Empty;
            _hierarchyRecoveryParentObjectId = string.Empty;
            _hierarchyRecoveryObservedState = null;
            _hierarchyRecoveryConfirmedState = null;
            _hierarchyRecoveryLockRequestState = null;
        }

        private static void RestoreForeignLockedSelectionBeforeReset()
        {
            if (_selectedObject == null ||
                _selectedLockGranted ||
                _focus.KeptPose ||
                _lastConfirmedState == null ||
                !Authority.IsConnected ||
                !Authority.TransformSyncAvailable ||
                !Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var knownLock) ||
                knownLock.ownerConnectionId == Authority.ConnectionId ||
                SelectedHasUnsavedTransformChoice())
            {
                return;
            }

            var current = OwnPose();
            if (current == null || _lastConfirmedState.ApproximatelyEquals(current))
            {
                return;
            }

            if (TeamForgeTransformState.ApplyRemote(_selectedObject, _lastConfirmedState))
            {
                _lastObservedState = _lastConfirmedState.Clone();
                _dirty = false;
                SetStatus($"Edit reverted before selection changed: locked by {knownLock.ownerDisplayName}.");
                TeamForgeTeammateNews.Tell($"Local Transform edit was restored before selection changed because {knownLock.ownerDisplayName} owns the lock.",
                    $"{knownLock.ownerDisplayName} 님이 이 오브젝트를 잡고 있어서 내가 옮긴 것을 되돌렸어요.");
            }
        }

        // What an animation preview shows is not the pose of the object. That is
        // still the one seen before it.
        private static TeamForgeTransformState OwnPose() => OwnPose(_selectedObject, _lastObservedState);

        private static TeamForgeTransformState OwnPose(GameObject target, TeamForgeTransformState seen) =>
            seen != null && TeamForgeAnimationPreview.DrivesPose(target) ? seen.Clone() : TeamForgeTransformState.Capture(target.transform);

        private static void ResetSelectionTracking()
        {
            NativeHandleVisibility.Restore();
            _selectedObject = null;
            _selectedSceneId = string.Empty;
            _selectedObjectId = string.Empty;
            _selectedParentObjectId = string.Empty;
            _pendingLockRequestId = string.Empty;
            _pendingLockConnectionId = null;
            _focus.InitialAdmissionConnection = null;
            _focus.Navigation = default;
            _focus.KeptPose = false;
            ClearAdmissionRelease();
            _lastObservedState = null;
            _lastConfirmedState = null;
            _stateAtLockRequest = null;
            _selectedLockGranted = false;
            _dirty = false;
            _awaitingColliderScene = false;
            _syncBlocked = false;
            _lockLimitRefused = false;
            _nextTransformSendAt = 0;
            _nextLockRenewalAt = 0;
            _selectedLockExpiresAt = 0;
            _nextIdentityValidationAt = 0;
        }

        private static bool IsHierarchyReconciliationInProgress()
        {
            return Authority.HierarchySyncAvailable &&
                   TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                       _selectedSceneId,
                       _selectedObjectId,
                       _selectedObject);
        }

        private static bool IsColliderSceneReady()
        {
            if (TeamForgeColliderSyncService.IsSceneEditReady(_selectedSceneId)) return true;
            SetStatus("Waiting for Collider Scene admission/recovery.");
            return false;
        }

        private static bool SelectedHasProtectedConflict() =>
            ProtectedConflictKeys.Contains(ObjectKey(_selectedSceneId, _selectedObjectId));

        private static void RestoreTransformConflictBlock()
        {
            // Hierarchy reconciliation is not a decision about a rejected pose.
            _syncBlocked = SelectedHasProtectedConflict();
            if (_syncBlocked)
                SetStatus("Unresolved local Transform conflict; sending is blocked.");
        }

        private static void Update()
        {
            using var batch = TeamForgeConnectionService.BatchRealtime();
            using var checkpoint = SaveRecoveryTogether(); // Ends first.
            TeamForgeAnimationPreview.Follow();
            // The visibility lease is Editor-wide. Refresh once even when no
            // Transform target remains, before visiting per-object state.
            RefreshNativeHandleVisibility();
            if (!_wasConnected || (TrackedSelectionCount == 0 && KeptPoses.IsIdle))
            {
                return;
            }
            var now = EditorApplication.timeSinceStartup;
            _sharedTransformTickOpen = TeamForgeConnectionService.RealtimeBatchAvailable && now >= _nextSharedTransformTickAt;
            _sentOnSharedTransformTick = false;
            try
            {
                ForEachTrackedTarget(UpdateTrackedTarget);
                SendKeptPoses();
            }
            finally
            {
                if (_sentOnSharedTransformTick) _nextSharedTransformTickAt = now + SharedTransformSendInterval();
                _sharedTransformTickOpen = false;
            }
        }

        private static bool TransformSendDue(double now) =>
            TeamForgeConnectionService.RealtimeBatchAvailable ? _sharedTransformTickOpen : now >= _nextTransformSendAt;

        private static void UpdateTrackedTarget()
        {
            if (!_wasConnected ||
                _selectedObject == null ||
                EditorApplication.isPlayingOrWillChangePlaymode ||
                TeamForgeRemoteApplyScope.IsActive ||
                IsHierarchyReconciliationInProgress())
            {
                return;
            }

            if (!IsColliderSceneReady()) return;
            if (_awaitingColliderScene)
            {
                _awaitingColliderScene = false;
                // Retry a deferred request even if the selection and pose have not changed.
                if (!_selectedLockGranted && string.IsNullOrEmpty(_pendingLockRequestId)) SendLockRequest(false);
            }

            if (_syncBlocked || SelectedHasProtectedConflict())
            {
                _syncBlocked = true;
                TryRecoverSelectedLockRequiredConflict();
                return;
            }

            var now = EditorApplication.timeSinceStartup;
            if (_selectedLockGranted && _selectedLockExpiresAt > 0 && now >= _selectedLockExpiresAt)
            {
                LoseLeaseAtDeadline();
                return;
            }
            if (now >= _nextIdentityValidationAt)
            {
                _nextIdentityValidationAt = now + IdentityValidationIntervalSeconds;
                if (!ValidateTrackedTargetOrSuspend())
                {
                    return;
                }
            }

            var current = OwnPose();
            if (current == null || _lastObservedState == null)
            {
                return;
            }

            var changed = !_lastObservedState.ApproximatelyEquals(current);
            if (!_selectedLockGranted)
            {
                if (!changed)
                {
                    return;
                }

                if (Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var existingLock) &&
                    existingLock.ownerConnectionId != Authority.ConnectionId)
                {
                    if (_focus.KeptPose) return;
                    TeamForgeTransformState.ApplyRemote(_selectedObject, _lastObservedState);
                    SetStatus($"Edit reverted: locked by {existingLock.ownerDisplayName}.");
                    return;
                }

                if (_lockLimitRefused)
                {
                    if (_focus.KeptPose) return;
                    // Without a lock this edit can never be shared; keep the
                    // Scene equal to the confirmed pose instead of diverging.
                    TeamForgeTransformState.ApplyRemote(_selectedObject, _lastObservedState);
                    SetStatus("Edit reverted: the server's lock limit was reached. Select fewer objects, then retry.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(_pendingLockRequestId))
                {
                    _stateAtLockRequest = _lastObservedState.Clone();
                    SendLockRequest(false);
                }
                return;
            }

            if (now >= _nextLockRenewalAt)
            {
                if (string.IsNullOrWhiteSpace(_pendingLockRequestId))
                {
                    SendLockRequest(true);
                }
                // A grant carries the authoritative expiry and will reschedule this.
                // Do not overwrite a pending request ID; lease expiry is authoritative.
                _nextLockRenewalAt = now + 0.25;
            }

            if ((_dirty || changed) && TransformSendDue(now))
            {
                TrySendCurrentTransform(false);
            }
        }

        private static bool TrySendCurrentTransform(bool bypassThrottle)
        {
            if (!_selectedLockGranted ||
                _selectedObject == null ||
                _syncBlocked || SelectedHasProtectedConflict() ||
                !Authority.IsConnected ||
                !Authority.TransformSyncAvailable ||
                IsHierarchyReconciliationInProgress())
            {
                return false;
            }

            if (HasRecoveryReview(_selectedSceneId, _selectedObjectId))
            { SetStatus("A preserved local pose requires explicit review in Session Recovery."); return false; }

            if (!IsColliderSceneReady()) return false;
            if (!ValidateTrackedTargetOrSuspend())
            {
                return false;
            }
            if (_selectedLockExpiresAt > 0 &&
                EditorApplication.timeSinceStartup >= _selectedLockExpiresAt)
            {
                LoseLeaseAtDeadline();
                return false;
            }

            var now = EditorApplication.timeSinceStartup;
            if (!bypassThrottle && !TransformSendDue(now))
            {
                return false;
            }

            var current = OwnPose();
            if (current == null ||
                (_lastObservedState != null && _lastObservedState.ApproximatelyEquals(current)))
            {
                _dirty = false;
                return false;
            }

            if (PendingLocalOperations.Count >= MaximumPendingLocalOperations)
            {
                SetStatus("Transform acknowledgements are delayed; sending is paused.");
                return false;
            }
            var operationId = Guid.NewGuid().ToString("N");
            var requestId = Guid.NewGuid().ToString("N");
            if (!ArchiveTransformIntent(current, operationId, false, out var recoveryKey, out var recoveryError))
            { SetStatus(recoveryError); return false; }
            var update = new TransformUpdateMessage
            {
                type = "transform_update",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                operationId = operationId,
                userId = TeamForgeConnectionService.Settings.UserId,
                sceneId = _selectedSceneId,
                objectId = _selectedObjectId,
                baseRevision = Authority.SessionRevision,
                localPosition = current.PositionDto(),
                localRotation = current.RotationDto(),
                localScale = current.ScaleDto(),
                // Only a server that agreed to UI layouts gets one; any other
                // keeps today's localPosition-only behavior (#1143).
                hasRectLayout = current.HasRectLayout && TeamForgeConnectionService.RectTransformLayoutAvailable,
            };
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "DIAG {0} {1} {2} {3}", "send pose", _selectedObject.name, _selectedObjectId, current.LocalRotation);
            if (update.hasRectLayout)
            {
                update.rectLayout = current.RectLayoutDto();
            }
            PendingLocalOperations.Add(operationId);
            PendingOperationByRequestId[requestId] = new PendingTransformOperation(
                operationId,
                _selectedSceneId,
                _selectedObjectId) { Desired = current.Clone(), LiveAtSend = current.Clone(), RecoveryKey = recoveryKey };
            if (!TeamForgeConnectionService.SendTransform(update, "Transform update"))
            {
                PendingLocalOperations.Remove(operationId);
                PendingOperationByRequestId.Remove(requestId);
                return false;
            }

            _lastObservedState = current;
            _dirty = false;
            _nextTransformSendAt = now + SharedTransformSendInterval();
            _sentOnSharedTransformTick |= _sharedTransformTickOpen;
            SetStatus("Transform pending — awaiting Coordinator acceptance.");
            return true;
        }

        private static UndoPropertyModification[] OnPostprocessModifications(
            UndoPropertyModification[] modifications)
        {
            if (TeamForgeRemoteApplyScope.IsActive || modifications == null)
            {
                return modifications;
            }

            foreach (var tracked in TrackedTargetSnapshot())
            {
                var trackedTransform = tracked.Object.transform;
                foreach (var modification in modifications)
                {
                    var target = modification.currentValue?.target;
                    if (target == trackedTransform || target == tracked.Object)
                    {
                        using (FocusOn(tracked)) _dirty = true;
                        break;
                    }
                }
            }
            return modifications;
        }

        private static void OnUndoRedo()
        {
            if (!TeamForgeRemoteApplyScope.IsActive)
            {
                ForEachTrackedTarget(() => _dirty = true);
            }
        }

        private static void RememberOperation(string operationId)
        {
            if (!AppliedOperationIds.Add(operationId))
            {
                return;
            }

            AppliedOperationOrder.Enqueue(operationId);
            while (AppliedOperationOrder.Count > MaximumRememberedOperations)
            {
                AppliedOperationIds.Remove(AppliedOperationOrder.Dequeue());
            }
        }

        private static bool RemovePendingOperation(string operationId, string requestId)
        {
            var removed = PendingLocalOperations.Remove(operationId);
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                PendingOperationByRequestId.Remove(requestId);
            }

            string matchedRequestId = null;
            foreach (var pair in PendingOperationByRequestId)
            {
                if (pair.Value.OperationId == operationId)
                {
                    matchedRequestId = pair.Key;
                    break;
                }
            }
            if (matchedRequestId != null)
            {
                PendingOperationByRequestId.Remove(matchedRequestId);
            }
            return removed;
        }

        private static bool ValidateTrackedTargetOrSuspend()
        {
            if (_selectedObject == null)
            {
                return false;
            }

            var identityAndSceneValid =
                Baseline.TryGetCanonicalObjectId(
                    _selectedSceneId,
                    _selectedObject,
                    out var currentObjectId) &&
                currentObjectId == _selectedObjectId &&
                TryGetSceneId(_selectedObject, out var currentSceneId) &&
                currentSceneId == _selectedSceneId;
            if (identityAndSceneValid && IsHierarchyReconciliationInProgress())
            {
                return true;
            }

            var valid = identityAndSceneValid &&
                        Baseline.TryGetCanonicalParentObjectId(
                            _selectedSceneId,
                            _selectedObject,
                            out var currentParentObjectId) &&
                        currentParentObjectId == _selectedParentObjectId;
            if (valid)
            {
                return true;
            }

            var previousKey = ObjectKey(_selectedSceneId, _selectedObjectId);
            HierarchyBlockedKeys.Add(previousKey);
            if (Baseline.TryGetCanonicalObjectId(
                    _selectedSceneId,
                    _selectedObject,
                    out currentObjectId) &&
                TryGetSceneId(_selectedObject, out currentSceneId))
            {
                HierarchyBlockedKeys.Add(ObjectKey(currentSceneId, currentObjectId));
            }

            var objectName = _selectedObject.name;
            FinishTrackingTarget(false);
            SetStatus(
                "Hierarchy or Scene ownership changed; Phase 2 did not send the local Transform. " +
                "Synchronize the Hierarchy outside this session and reload the Scene.");
            TeamForgeDiagnostics.Warning(
                $"Transform Sync was suspended for {objectName}: parent or Scene identity changed. " +
                "Phase 2 never sends a final Transform under the stale identity.");
            return false;
        }

        private static bool TryGetSceneId(GameObject target, out string sceneId)
        {
            sceneId = string.Empty;
            return target != null && TryGetSceneIdOfScene(target.scene, out sceneId);
        }

        private static HashSet<Scene> CaptureDirtyScenes()
        {
            var dirtyScenes = new HashSet<Scene>();
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (scene.IsValid() && scene.isLoaded && TeamForgeSceneEdits.CanBeIn(scene))
                {
                    dirtyScenes.Add(scene);
                }
            }
            return dirtyScenes;
        }

        private static void BeginInitialTransformSnapshotDirtyTracking()
        {
            InitialSnapshotLocalDirtyScenes.Clear();
            foreach (var scene in CaptureDirtyScenes())
            {
                InitialSnapshotLocalDirtyScenes.Add(scene);
            }
            _awaitingInitialTransformSnapshot = true;
        }

        private static HashSet<Scene> ConsumeInitialTransformSnapshotDirtyScenes()
        {
            if (!_awaitingInitialTransformSnapshot)
            {
                return CaptureDirtyScenes();
            }

            var dirtyScenes = new HashSet<Scene>(InitialSnapshotLocalDirtyScenes);
            dirtyScenes.RemoveWhere(scene => scene.IsValid() && scene.isDirty && !TeamForgeSceneEdits.CanBeIn(scene));
            ResetInitialTransformSnapshotDirtyTracking();
            return dirtyScenes;
        }

        private static void ResetInitialTransformSnapshotDirtyTracking()
        {
            InitialSnapshotLocalDirtyScenes.Clear();
            _awaitingInitialTransformSnapshot = false;
        }

        private static void CaptureLoadedCleanSceneBaselines()
        {
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!Baseline.RegisterCleanSceneIfMissing(scene, out var error))
                {
                    TeamForgeDiagnostics.Warning(
                        $"Scene '{scene.name}' was not added to the Transform baseline: {error}");
                }
            }
        }

        // Only a reload of the scripts reads it.
        private static void PersistBaseline()
        {
            var snapshot = new BaselineSnapshot
            {
                entries = Baseline.Snapshot().ToArray(),
            };
            SessionState.SetString(BaselineSessionStateKey, JsonUtility.ToJson(snapshot));
        }

        private static void RestoreBaseline()
        {
            var json = SessionState.GetString(BaselineSessionStateKey, string.Empty);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            try
            {
                var snapshot = JsonUtility.FromJson<BaselineSnapshot>(json);
                Baseline.ReplaceAll(snapshot?.entries);
            }
            catch (Exception exception)
            {
                Baseline.Clear();
                TeamForgeDiagnostics.Warning(
                    $"Transform baseline could not be restored after Assembly Reload: {exception.Message}");
            }
        }

        private static string ObjectKey(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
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
                if (char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }

        private static string ShortId(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "—";
            }
            return value.Length <= 24 ? value : value.Substring(value.Length - 24);
        }

        private static void SetStatus(string value)
        {
            if (_selectedLockStatus == value)
            {
                return;
            }

            _selectedLockStatus = value;
            SceneView.RepaintAll();
            RaiseChanged();
        }

        private static void RaiseChanged()
        {
            if (_finishingRemovedTargets && !ReferenceEquals(_focus, PrimaryTarget)) return;
            RefreshNativeHandleVisibility();
            Changed?.Invoke();
        }

        private sealed class ValidatedTransform
        {
            public ValidatedTransform(TransformAppliedMessage message, TeamForgeTransformState state)
            {
                Message = message;
                State = state;
            }

            public TransformAppliedMessage Message { get; }
            public TeamForgeTransformState State { get; }
        }

        private sealed class PendingTransformOperation
        {
            public PendingTransformOperation(string operationId, string sceneId, string objectId)
            {
                OperationId = operationId;
                SceneId = sceneId;
                ObjectId = objectId;
            }

            public string OperationId { get; }
            public string SceneId { get; }
            public string ObjectId { get; }
            public TeamForgeTransformState Desired, LiveAtSend;
            public string RecoveryKey;
            public ReviewedTransformSubmission Review;
        }

        [Serializable]
        private sealed class BaselineSnapshot
        {
            public TeamForgeBaselineEntry[] entries;
        }

        private sealed class SelectionLockSuppressionScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _selectionLockSuppressionDepth = Math.Max(0, _selectionLockSuppressionDepth - 1);
            }
        }
    }
}
