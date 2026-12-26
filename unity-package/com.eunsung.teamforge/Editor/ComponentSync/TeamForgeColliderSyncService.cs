using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Owns the live Editor boundary. Saved signed Scene provenance admits the
    // initial identities; all later dirty-Scene edits use the server ledger.
    // The recovery inbox holds local work before any targeted reconciliation.
    [InitializeOnLoad]
    internal static partial class TeamForgeColliderSyncService
    {
        private const string StateKey = "EunSung.TeamForge.ColliderSync.Session.v1";
        private const int MaximumRecovery = TeamForgeColliderContract.MaximumProperties;
        private const int MaximumCheckpointBytes = 2 * 1024 * 1024;
        private const int MaximumSendAttempts = 3;
        private static readonly Dictionary<string, TeamForgeColliderProperty> Authoritative =
            new Dictionary<string, TeamForgeColliderProperty>(StringComparer.Ordinal);
        private static readonly Dictionary<string, TeamForgeColliderProperty> Recovery =
            new Dictionary<string, TeamForgeColliderProperty>(StringComparer.Ordinal);
        // This receipt is transient. Never infer ownership from a matching
        // number in a reload, compensation, or manually reviewed draft.
        private sealed class UnlockedEdit
        {
            internal static readonly ConditionalWeakTable<TeamForgeColliderProperty, UnlockedEdit> Drafts =
                new ConditionalWeakTable<TeamForgeColliderProperty, UnlockedEdit>();
            internal TeamForgeColliderProperty Before;
            internal EntityId? Target;
            private readonly Scene scene = SharedScene;
            private readonly int admission = _admissionEpoch;
            internal TeamForgeLockRecord RetypeLease()
            {
                if (!Target.HasValue || admission != _admissionEpoch || scene != SharedScene ||
                    !Authoritative.TryGetValue(Before.Key, out var current) || !Current(current) ||
                    !TeamForgeColliderComponentBindings.TryResolve(Before.SceneId, Before.ObjectId,
                        Before.ComponentId, Before.TypeName, out var target, out _) ||
                    target.GetEntityId() != Target.Value ||
                    target.gameObject.scene != scene || Selection.activeGameObject != target.gameObject) return null;
                return TeamForgeTransformSyncService.LiveColliderLease(Before.SceneId, Before.ObjectId, target.gameObject);
            }
            private readonly string connection = _joinedConnection, epoch = _epoch;
            private readonly long topology = _structureRevision;
            internal bool Current(TeamForgeColliderProperty before) => Before == before &&
                connection == _joinedConnection && epoch == _epoch && topology == _structureRevision;
        }

        // One fresh, selected Inspector correction can repeat a value rolled
        // back before the lock arrived. Neither the grant nor a matching poll
        // is a gesture. Keep the draft until authority acknowledges the retry.
        private static (TeamForgeColliderProperty Draft, TeamForgeLockRecord Lease) _retyped;

        // Local observation only, never permission to send or apply. A
        // transport change alone doesn't make reopened disk values a new
        // edit. Keep only held keys for the lifetime of these exact rows.
        private sealed class ReopenedInbox
        {
            internal Scene Scene;
            internal readonly Dictionary<string, (EntityId Target, TeamForgeColliderProperty Before, TeamForgeColliderProperty Opened)> Rows =
                new Dictionary<string, (EntityId, TeamForgeColliderProperty, TeamForgeColliderProperty)>(StringComparer.Ordinal);
            private readonly TeamForgeComponentSource source = _source;
            private readonly string project = _stateProjectId, session = _stateSessionId;

            internal bool Current() => Scene.IsValid() && Scene.isLoaded && Scene.path == _scenePath &&
                AssetDatabase.AssetPathToGUID(Scene.path) == _sceneId && project == _stateProjectId && session == _stateSessionId &&
                (source == _source || (SourceMatches(source) && source.sceneFileSha256 == _source.sceneFileSha256 &&
                    source.sceneMetaSha256 == _source.sceneMetaSha256));
        }
        private static ReopenedInbox _reopenedInbox;
        private static readonly List<string> RowOrder = new List<string>();
        private static readonly List<OwnOperation> Undoable = new List<OwnOperation>();
        private static readonly List<OwnOperation> Redoable = new List<OwnOperation>();
        private static readonly HashSet<string> ReceivedOperations = new HashSet<string>(StringComparer.Ordinal);
        private static string _stateProjectId = string.Empty;
        private static string _stateSessionId = string.Empty;
        private static string _sceneId = string.Empty;
        // Where its file is here. The Coordinator goes on with the one of the source.
        private static string _scenePath = string.Empty;
        private static string _epoch = string.Empty;
        private static string _durableSessionId = string.Empty;
        private static string _snapshotHash = string.Empty;
        private static TeamForgeComponentSource _source;
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _pin;
        private static string _joinedConnection = string.Empty;
        // Closing or switching away does not end the server's admission on this socket.
        // This one-use receipt authorizes only a snapshot, never a new seed.
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _closedPin;
        private static Scene _reopenedScene;
        private static (TeamForgeWp6PreviewSourceGate.ProjectPin Pin, string Epoch, int Admission) _privatePlay;
        private enum PlayReturn { None, Playing, Exiting, Closing, Opened, Waiting }
        private static PlayReturn _playReturn;
        private static string _snapshotRequest = string.Empty;
        private static string _reportRequest = string.Empty;
        private static long _reportedRevision;
        private static string _reportedEpoch = string.Empty;
        private static bool _rejoinRequested;
        private static bool _manualRetryRequired;
        // Only Play Mode paused a joined Scene. Afterwards it is joined again as
        // after a reconnect, whether it had unsaved changes or not.
        private static bool _pausedForPlay;
        private static string _rejectedCheckpointPath;
        private const string RestoreFailedStatus = "Local Collider session could not be restored. Existing Scene values and the checkpoint file were preserved.";
        // Ordinary users never open the Collider window: a connected Editor
        // joins its clean saved active Scene by itself. Each connection, Scene
        // and save/open is tried once; only admission races are retried.
        internal static bool AutomaticAdmission = true;
        // Every Collider goes with the other Components: in every Scene, with all
        // of its values, and however it was added or removed. Only a Session that
        // an earlier version began, or someone in the Collider window, has those
        // of one Scene apart from them.
        internal static bool SharesWithOtherComponents =>
            TeamForgeConnectionService.ComponentEditsAvailable && string.IsNullOrEmpty(TeamForgeConnectionService.RequiredComponentSceneId);
        private const int MaximumJoinRetries = 5;
        private static string _automaticAdmissionKey = string.Empty;
        // The admission key of the Scene the in-flight join was sent for. A
        // refusal marks that Scene as tried, not whichever Scene is active when
        // the refusal arrives (the user may have switched Scenes meanwhile).
        private static string _joinAdmissionKey = string.Empty;
        private static string _extendedAdmissionWaitingKey = string.Empty;
        private static int _admissionEpoch;
        private static int _joinRetries;
        private static double _nextJoinAttempt;
        private static PendingOperation _pending;
        // One in-flight property at a time. This handoff lives only until
        // the next normal poll; the draft itself stays in the checkpoint.
        private static (PendingOperation Sent, TeamForgeColliderProperty Shared, TeamForgeColliderProperty Local) _continued;
        private static bool _ready;
        private static bool _awaitingJoinSnapshot;
        private static bool _wasConnected;
        private static double _nextObservation;
        private static double _requestDeadline;
        private static long _revision;
        internal static string Status { get; private set; } = "Local only — Collider collaboration is off.";
        internal static string EditorApplyStatus { get; private set; } = "No server state applied.";
        internal static string ReportStatus { get; private set; } = "No Editor apply report acknowledged.";
        internal static bool Ready => _ready;
        internal static int RecoveryCount => Recovery.Count;
        internal static bool Pending => _pending != null || _structurePending != null;
        internal static bool CanUndo => _ready && !Pending && Undoable.Count > 0;
        internal static bool CanRedo => _ready && !Pending && Redoable.Count > 0;
        internal static string SceneId => _sceneId;
        internal static event Action Changed;

        private sealed class OwnOperation
        {
            internal TeamForgeColliderProperty Before;
            internal TeamForgeColliderProperty After;
            internal long RestoredRevision;
            internal string EditorConnection;
            internal long TopologyRevision;
            internal string OperationId;
            internal string StructureKind;
            internal TeamForgeColliderComponentCatalogRow Component;
            internal long StructureOperationRevision;
        }
        private sealed class PendingOperation
        {
            internal string RequestId;
            internal string OperationId;
            internal TeamForgeColliderProperty Before;
            internal TeamForgeColliderProperty Desired;
            internal TeamForgeColliderProperty LiveAtSend;
            internal TeamForgeLockRecord InspectorLease;
            internal EntityId InspectorTarget;
            internal bool SameInspector() => InspectorLease != null &&
                TeamForgeColliderComponentBindings.TryResolve(Before.SceneId, Before.ObjectId, Before.ComponentId,
                    Before.TypeName, out var target, out _) && target.GetEntityId() == InspectorTarget &&
                TeamForgeTransformSyncService.LiveColliderLease(Before.SceneId, Before.ObjectId, target.gameObject) == InspectorLease;
            internal TeamForgeColliderProperty HeldNativeUndo;
            internal bool ReviewedResubmission;
            internal TeamForgeColliderProperty HeldResubmitUndo;
            // Never change the outgoing operation or its original before-image.
            internal (TeamForgeColliderProperty Display, TeamForgeColliderProperty Intent, TeamForgeColliderProperty Held) AfterPeer;
            internal string Compensates;
            internal int HistoryDirection;
            internal double SentAt;
            internal int SendAttempts;
            internal string Json;
        }
        [Serializable]
        private sealed class SavedState
        {
            public string sceneId;
            public string scenePath;
            public string projectId;
            public string sessionId;
            public string projectUuid;
            public string epoch;
            public string durableSessionId;
            public TeamForgeComponentSource source;
            public string[] properties;
            public string[] recovery;
            public bool manualRetryRequired;
            public bool pausedForPlay;
            public int structureVersion;
            public long structureRevision;
            public TeamForgeColliderComponentCatalogRow[] components;
            public TeamForgeColliderComponentCatalogRow[] tombstones;
            public SavedStructureIntent[] structureRecovery;
        }

        static TeamForgeColliderSyncService()
        {
            Restore();
            TeamForgeConnectionService.ComponentMessageReceived += OnMessage;
            TeamForgeConnectionService.ProtocolErrorReceived += OnError;
            TeamForgeConnectionService.PresenceMessageReceived += OnPresenceForColliderAdmission;
            TeamForgeConnectionService.Changed += OnConnectionChanged;
            TeamForgeConnectionService.Disconnecting += PreserveBeforeDisconnect;
            EditorApplication.update += Update;
            ObjectChangeEvents.changesPublished += OnInspectorStructureChange;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += PreserveBeforeDisconnect;
            EditorApplication.quitting += PreserveBeforeDisconnect;
            ObjectFactory.componentWasAdded += ObserveInspectorAddition;
            Undo.undoRedoEvent += OnUndoRedo;
            Undo.postprocessModifications += ObserveInspectorRetry;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            EditorSceneManager.sceneOpened += OnColliderSceneOpened;
            EditorSceneManager.sceneClosing += OnColliderSceneClosing;
        }

        private static bool CanRetainScene(Scene scene) =>
            AutomaticAdmission && _ready && !Pending && !_manualRetryRequired &&
            !EditorApplication.isPlayingOrWillChangePlaymode && !scene.isDirty &&
            !EditorSceneManager.IsPreviewScene(scene) && _source != null && _pin != null &&
            _pin.ConnectionId == _joinedConnection && _joinedConnection == TeamForgeConnectionService.ConnectionId &&
            AssetDatabase.AssetPathToGUID(scene.path) == _sceneId;

        private static void OnColliderSceneClosing(Scene scene, bool removingScene)
        {
            FollowSceneFile();
            if (scene.path != _scenePath) return;
            // Even with fast Play, Unity can close the runtime Scene while
            // restoring the Editor backup. Only this single transition can
            // retain the pre-Play receipt, never an ordinary close/reopen.
            if (_playReturn == PlayReturn.Exiting && _privatePlay.Pin != null &&
                _privatePlay.Admission == _admissionEpoch && scene == _reopenedScene)
            {
                _playReturn = PlayReturn.Closing;
                return;
            }
            var pin = CanRetainScene(scene) ? _pin : null;
            var wasJoined = _ready && _joinedConnection == TeamForgeConnectionService.ConnectionId;
            PreserveBeforeDisconnect();
            _reopenedInbox = null;
            // Closed with changes that were not saved: once it is open again, it is joined as after a reconnect.
            _rejoinRequested = pin == null && wasJoined && !_manualRetryRequired && Recovery.Count == 0 && StructureRecovery.Count == 0;
            if (pin == null || Recovery.Count != 0 || StructureRecovery.Count != 0) return;
            _closedPin = pin;
            _reopenedScene = default;
            SetStatus("Shared Collider Scene closed. Reopening the same saved Scene will check the current shared state.");
        }

        // The joined Scene, whichever open Scene is the active one.
        private static Scene SharedScene => string.IsNullOrEmpty(_scenePath) ? default : SceneManager.GetSceneByPath(_scenePath);

        // Someone here renamed the file of the Scene or moved it to another folder.
        private static void FollowSceneFile()
        {
            if (string.IsNullOrEmpty(_sceneId) || string.IsNullOrEmpty(_scenePath)) return;
            var path = AssetDatabase.GUIDToAssetPath(_sceneId);
            if (path != _scenePath && AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) == _sceneId) _scenePath = path;
        }

        // A Session has Colliders in one Scene, and that one is joined again.
        private static bool IsJoinedForGood => !string.IsNullOrEmpty(_sceneId) && TeamForgeConnectionService.RequiredComponentSceneId == _sceneId;

        private static Scene SceneToJoin => IsJoinedForGood && SharedScene is var shared && shared.isLoaded ? shared : SceneManager.GetActiveScene();

        private static void OnColliderSceneOpened(Scene scene, OpenSceneMode mode)
        {
            var restoring = _playReturn == PlayReturn.Closing && _privatePlay.Pin != null &&
                _privatePlay.Admission == _admissionEpoch;
            _admissionEpoch++;
            FollowSceneFile();
            if (scene.path != _scenePath || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) return;
            if (restoring)
            {
                _privatePlay.Admission = _admissionEpoch;
                _playReturn = PlayReturn.Opened;
                _reopenedScene = scene;
                return;
            }
            if (_closedPin != null) _reopenedScene = scene;
            _reopenedInbox = null;
            if (Recovery.Count == 0 || _source == null || _ready || _pin != null || Pending || scene.isDirty ||
                EditorApplication.isPlayingOrWillChangePlaymode || AssetDatabase.AssetPathToGUID(scene.path) != _sceneId) return;
            var inbox = new ReopenedInbox { Scene = scene };
            foreach (var key in Recovery.Keys)
                if (Authoritative.TryGetValue(key, out var row) &&
                    TeamForgeColliderProperty.TryRead(row, out var local, out _) &&
                    TeamForgeColliderComponentBindings.TryResolve(row.SceneId, row.ObjectId, row.ComponentId,
                        row.TypeName, out var target, out _) && target.gameObject.scene == scene)
                    inbox.Rows[key] = (target.GetEntityId(), row, local);
            if (!scene.isDirty && inbox.Rows.Count != 0 && inbox.Current()) _reopenedInbox = inbox;
        }

        private static void CancelAutomaticRefresh()
        {
            // Losing the receipt before an exact reply must keep the
            // persisted pause even on a new epoch of the same Session.
            if (_privatePlay.Pin != null) { _manualRetryRequired = true; _rejoinRequested = false; }
            _privatePlay = default;
            _playReturn = PlayReturn.None;
            _closedPin = null;
        }

        private static bool CanRefreshClosedScene() =>
            !_manualRetryRequired && !EditorApplication.isPlayingOrWillChangePlaymode &&
            CanRefreshUnchangedScene(_closedPin) && (_privatePlay.Pin == null || SamePrivatePlayAdmission());

        private static bool CanRefreshUnchangedScene(TeamForgeWp6PreviewSourceGate.ProjectPin pin) =>
            !TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId) && UnchangedColliderScene(pin);

        private static bool UnchangedColliderScene(TeamForgeWp6PreviewSourceGate.ProjectPin pin)
        {
            var scene = SharedScene;
            if (!AutomaticAdmission || Pending || Recovery.Count != 0 || StructureRecovery.Count != 0 ||
                _source == null || pin == null || EditorApplication.isPlaying ||
                !scene.IsValid() || !scene.isLoaded || scene.isDirty || scene != _reopenedScene ||
                scene.path != _scenePath || EditorSceneManager.IsPreviewScene(scene) ||
                !TeamForgeHierarchySyncService.SnapshotReady ||
                !TeamForgeConnectionService.ComponentPropertySyncAvailable ||
                (!string.IsNullOrEmpty(TeamForgeConnectionService.RequiredComponentSceneId) &&
                    TeamForgeConnectionService.RequiredComponentSceneId != _sceneId) ||
                (!string.IsNullOrEmpty(TeamForgeConnectionService.RequiredComponentStructureSceneId) &&
                    (TeamForgeConnectionService.RequiredComponentStructureSceneId != _sceneId || _structureVersion != 1)) ||
                (_structureVersion == 1 && !TeamForgeConnectionService.ComponentStructureSyncAvailable) ||
                pin.ConnectionId != TeamForgeConnectionService.ConnectionId ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var current, out _) ||
                !pin.Same(current) || !SameProject(current, _source) ||
                TeamForgeConnectionService.DurableSessionRecoveryAvailable != !string.IsNullOrEmpty(_durableSessionId) ||
                (TeamForgeConnectionService.DurableSessionRecoveryAvailable &&
                    (TeamForgeConnectionService.AuthorityEpoch != _epoch || TeamForgeConnectionService.DurableSessionId != _durableSessionId)) ||
                AssetDatabase.AssetPathToGUID(_scenePath) != _sceneId ||
                !TeamForgeWp6PreviewSourceGate.TryHashSafeMeta(_scenePath, _sceneId, out var meta) ||
                meta != _source.sceneMetaSha256) return false;
            // Compare to the last confirmed LOCAL baseline, not to a peer's
            // edits made while this Scene was closed. Never promote a draft.
            foreach (var row in Authoritative.Values)
                if (!TeamForgeColliderProperty.TryRead(row, out var actual, out _) || !actual.SameValue(row)) return false;
            return true;
        }

        private static void RefreshClosedScene()
        {
            if (_closedPin == null || !string.IsNullOrEmpty(_snapshotRequest) || !_reopenedScene.IsValid() ||
                !_reopenedScene.isLoaded ||
                TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId)) return;
            if (!CanRefreshClosedScene())
            {
                if (TryRejoinReopenedScene()) return;
                CancelAutomaticRefresh();
                SetStatus("Automatic Collider refresh paused. Review the reopened Scene and use Join Scene to retry.");
                return;
            }
            _pin = _closedPin;
            _joinedConnection = _pin.ConnectionId;
            RequestSnapshot();
        }

        // What teammates did meanwhile was written to it, or someone here edits
        // it already. It is joined as after a reconnect, which keeps both.
        private static bool TryRejoinReopenedScene()
        {
            if (_privatePlay.Pin != null || _manualRetryRequired || Pending || Recovery.Count != 0 || StructureRecovery.Count != 0) return false;
            CancelAutomaticRefresh();
            _pin = null; _joinedConnection = string.Empty;
            _snapshotRequest = string.Empty; _requestDeadline = 0;
            _rejoinRequested = true;
            return true;
        }

        internal static bool IsSceneEditReady(string sceneId)
        {
            if (!TeamForgeConnectionService.ComponentPropertySyncAvailable || string.IsNullOrEmpty(sceneId)) return true;
            // What is known of another Session's Scene holds nothing here, except while someone joins it.
            if (SharesWithOtherComponents && string.IsNullOrEmpty(_snapshotRequest)) return true;
            var projectId = (TeamForgeConnectionService.Settings.ProjectId ?? string.Empty).Trim();
            var sessionId = (TeamForgeConnectionService.Settings.SessionId ?? string.Empty).Trim();
            var knownSource = _source != null && _sceneId == sceneId &&
                _stateProjectId == projectId &&
                _stateSessionId == sessionId;
            if (!knownSource && TeamForgeConnectionService.RequiredComponentSceneId != sceneId) return true;
            if (TeamForgeConnectionService.RequiredComponentStructureSceneId == sceneId &&
                (!TeamForgeConnectionService.ComponentStructureSyncAvailable || _structureVersion != 1)) return false;
            return _ready && _sceneId == sceneId &&
                _joinedConnection == TeamForgeConnectionService.ConnectionId &&
                _stateProjectId == projectId &&
                _stateSessionId == sessionId &&
                !EditorApplication.isPlayingOrWillChangePlaymode;
        }

        private static bool CanJoinExtendedColliderScene(TeamForgeWp6SceneInventory.Snapshot inventory, bool continuing, out string error)
        {
            error = string.Empty;
            if (TeamForgeConnectionService.ExtendedColliderAvailable) return true;
            bool RequiresUpgrade(string type) => type == TeamForgeColliderContract.Capsule;
            if (inventory != null)
                foreach (var observation in inventory.Observations)
                    if (RequiresUpgrade(observation.TypeName))
                    { error = "Update the Coordinator to share this Scene's Capsule Collider state."; return false; }
            if (continuing)
            {
                foreach (var row in Authoritative.Values)
                    if (RequiresUpgrade(row.TypeName))
                    { error = "Update the Coordinator to recover this Scene's Capsule Collider state."; return false; }
                foreach (var row in Tombstones.Values)
                    if (RequiresUpgrade(row.typeName))
                    { error = "Update the Coordinator to recover this Scene's Capsule Collider state."; return false; }
            }
            return true;
        }

        internal static bool JoinActiveScene(out string error)
        {
            error = string.Empty;
            if (!TeamForgeConnectionService.ComponentPropertySyncAvailable ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Connected)
            { error = "Enable Collider collaboration while disconnected, then connect to a compatible server."; return false; }
            if (_source != null && !string.IsNullOrEmpty(_durableSessionId) &&
                _durableSessionId != TeamForgeConnectionService.DurableSessionId)
            {
                error = "This is a different durable Session. Review or export the previous recovery inbox, disconnect, and leave its shared Scene before joining the new Session.";
                return false;
            }
            if (Pending)
            { error = "A Collider operation is awaiting acceptance. Wait for its result or disconnect before rejoining."; return false; }
            if (!string.IsNullOrEmpty(_snapshotRequest) && EditorApplication.timeSinceStartup < _requestDeadline) return true;
            CancelAutomaticRefresh();
            _rejoinRequested = false;
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out error)) return false;
            var scene = SceneToJoin;
            var guid = scene.IsValid() ? AssetDatabase.AssetPathToGUID(scene.path) : string.Empty;
            if (TeamForgeConnectionService.RequiredComponentStructureSceneId == guid &&
                !TeamForgeConnectionService.ComponentStructureSyncAvailable)
            { error = "This Scene requires shared Component add/remove compatibility. Disconnect and enable it before joining."; return false; }
            var structureAvailable = TeamForgeConnectionService.ComponentStructureSyncAvailable;
            var continuing = guid == _sceneId && _source != null && SameProject(pin, _source) &&
                (structureAvailable ? _structureVersion == 1 : Authoritative.Count > 0) &&
                _stateProjectId == pin.ProjectId && _stateSessionId == pin.SessionId;
            // Runtime logical Components deliberately have different local saved
            // IDs in each Editor. They are never submitted as a new saved seed.
            var runtimeRecovery = continuing && structureAvailable;
            TeamForgeWp6SceneInventory.Snapshot inventory = null;
            if (!continuing)
            {
                if (Recovery.Count > 0 || StructureRecovery.Count > 0)
                { error = "Resolve the previous Scene's recovery inbox before joining a different source."; return false; }
                if (!TryUseRetainedStructureSource(scene, pin, out var verified) &&
                    !TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(guid, out verified, out error)) return false;
                inventory = verified.Inventory;
                if (!CanJoinExtendedColliderScene(inventory, false, out error)) return false;
                if (inventory.Observations.Count == 0 && !structureAvailable)
                { error = "The saved Scene needs a supported Collider, or negotiated shared Component add/remove."; return false; }
                _source = new TeamForgeComponentSource
                {
                    projectUuid = pin.ProjectUuid, baselineRevision = pin.BaselineRevision,
                    manifestHash = pin.ManifestHash, descriptorHash = pin.DescriptorHash,
                    scenePath = scene.path, sceneFileSha256 = verified.SceneFileSha256, sceneMetaSha256 = verified.MetaSha256,
                };
                Authoritative.Clear(); ClearStructureState();
                foreach (var observation in inventory.Observations)
                    foreach (var property in observation.Properties)
                    {
                        var row = TeamForgeColliderProperty.FromObservation(observation, property);
                        Authoritative.Add(row.Key, row);
                    }
                _epoch = string.Empty;
                Undoable.Clear(); Redoable.Clear(); ReceivedOperations.Clear();
            }
            else
            {
                if (!runtimeRecovery && !TeamForgeWp6SceneInventory.TryCapture(scene, out inventory, out error)) return false;
                if (!runtimeRecovery && inventory.Observations.Count == 0)
                { error = "The saved Scene needs a supported Collider."; return false; }
                if (!CanJoinExtendedColliderScene(inventory, true, out error)) return false;
                CaptureUnconfirmedChanges();
            }
            _stateProjectId = pin.ProjectId; _stateSessionId = pin.SessionId;
            _sceneId = guid; _scenePath = scene.path; _pin = pin;
            var join = new TeamForgeComponentJoin
            {
                type = "component_scene_join", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), sceneId = guid, scenePath = _source.scenePath,
                baseRevision = TeamForgeAuthorityView.Current.SessionRevision,
                sceneFileSha256 = _source.sceneFileSha256, sceneMetaSha256 = _source.sceneMetaSha256,
            };
            var identities = new StringBuilder(); var properties = new StringBuilder();
            if (inventory != null)
                foreach (var observation in inventory.Observations)
                {
                    if (identities.Length > 0) identities.Append(',');
                    identities.Append(JsonUtility.ToJson(new TeamForgeComponentIdentityRow
                    { objectId = observation.ObjectId, componentId = observation.ComponentId, typeName = observation.TypeName }));
                    foreach (var property in observation.Properties)
                    {
                        if (properties.Length > 0) properties.Append(',');
                        properties.Append(TeamForgeColliderProperty.FromObservation(observation, property).ToWireJson(false));
                    }
                }
            var json = Append(JsonUtility.ToJson(join), "\"components\":[" + identities + "],\"properties\":[" + properties + "]");
            _joinAdmissionKey = AdmissionKey(scene);
            _snapshotRequest = join.requestId; _awaitingJoinSnapshot = true; _ready = false;
            if (!TeamForgeConnectionService.SendComponentJson(json, "Join Collider Scene"))
            { error = "Collider Scene admission could not be sent."; PauseRequests(error); return false; }
            _manualRetryRequired = false;
            _joinedConnection = TeamForgeConnectionService.ConnectionId;
            _requestDeadline = EditorApplication.timeSinceStartup + 15;
            SetStatus("Joining saved Collider Scene — server verification pending.");
            Save(); return true;
        }

        private static bool SameProject(TeamForgeWp6PreviewSourceGate.ProjectPin pin, TeamForgeComponentSource source)
        {
            return pin != null && source != null && pin.ProjectUuid == source.projectUuid &&
                pin.BaselineRevision == source.baselineRevision && pin.ManifestHash == source.manifestHash &&
                pin.DescriptorHash == source.descriptorHash;
        }
        private static bool SourceMatches(TeamForgeComponentSource source)
        {
            return source != null && _source != null && source.projectUuid == _source.projectUuid &&
                source.baselineRevision == _source.baselineRevision && source.manifestHash == _source.manifestHash &&
                source.descriptorHash == _source.descriptorHash && source.scenePath == _source.scenePath && Hash(source.sceneFileSha256) && Hash(source.sceneMetaSha256) &&
                (_awaitingJoinSnapshot || source.sceneFileSha256 == _source.sceneFileSha256 &&
                 source.sceneMetaSha256 == _source.sceneMetaSha256);
        }
        private static bool CurrentContext()
        {
            FollowSceneFile();
            var scene = SharedScene;
            return !EditorApplication.isPlayingOrWillChangePlaymode && _pin != null && scene.IsValid() && scene.isLoaded && scene.path == _scenePath &&
                AssetDatabase.AssetPathToGUID(scene.path) == _sceneId &&
                TeamForgeConnectionService.ConnectionId == _joinedConnection &&
                TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out _) && _pin.Same(pin);
        }

        // Never interpret a different saved file, Scene admission or socket
        // as a return to our clean Editor Scene. No receipt survives reload.
        private static bool SamePrivatePlayAdmission() =>
            _pin != null && _pin == _privatePlay.Pin && _joinedConnection == _pin.ConnectionId &&
            _epoch == _privatePlay.Epoch && _admissionEpoch == _privatePlay.Admission &&
            SameSavedScene();

        private static bool SameSavedScene() =>
            TeamForgeBaselineFingerprint.TryCaptureActiveScene(out var saved, out _) &&
            saved.sceneGuid == _sceneId && saved.scenePath == _scenePath && saved.sha256 == _source.sceneFileSha256;

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (_privatePlay.Pin != null && _closedPin == null)
            {
                if (state == PlayModeStateChange.EnteredPlayMode) _playReturn = PlayReturn.Playing;
                if (state == PlayModeStateChange.ExitingPlayMode && _playReturn == PlayReturn.Playing &&
                    SceneManager.GetActiveScene() == _reopenedScene) _playReturn = PlayReturn.Exiting;
                if (state == PlayModeStateChange.EnteredEditMode)
                {
                    // Some restores have no sceneOpened notification. A
                    // replacement handle is eligible only after the exact
                    // runtime Scene closed while Unity was leaving Play.
                    if (_playReturn == PlayReturn.Closing) _reopenedScene = SceneManager.GetActiveScene();
                    ResumePrivatePlay();
                    return;
                }
            }
            if (state != PlayModeStateChange.ExitingEditMode) return;
            CancelAutomaticRefresh();
            if (!_ready && !Pending && string.IsNullOrEmpty(_snapshotRequest)) return;
            _reopenedScene = SceneManager.GetActiveScene();
            var pin = _pin;
            var epoch = _epoch;
            var admission = _admissionEpoch;
            bool resume;
            try
            {
                resume = _ready && !_manualRetryRequired && pin != null && pin.ConnectionId == _joinedConnection &&
                    !string.IsNullOrEmpty(epoch) && string.IsNullOrEmpty(_snapshotRequest) &&
                    CanRefreshUnchangedScene(pin) && SameSavedScene();
            }
            finally
            {
                if (!_manualRetryRequired && pin != null && pin.ConnectionId == _joinedConnection) _pausedForPlay = true;
                PauseRequests("Collider collaboration paused before entering Play Mode.");
            }
            if (resume) _privatePlay = (pin, epoch, admission);
        }

        private static void ResumePrivatePlay()
        {
            if (!_manualRetryRequired || _ready || !string.IsNullOrEmpty(_snapshotRequest) ||
                EditorApplication.isPlayingOrWillChangePlaymode ||
                !UnchangedColliderScene(_privatePlay.Pin) || !SamePrivatePlayAdmission())
            { CancelAutomaticRefresh(); return; }
            // sceneOpened defers Hierarchy reconciliation to Update. Never
            // dispatch while it owns this Scene; recheck everything afterward.
            if (TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId))
            {
                if (_playReturn != PlayReturn.Closing && _playReturn != PlayReturn.Opened)
                { CancelAutomaticRefresh(); return; }
                _playReturn = PlayReturn.Waiting;
                _requestDeadline = EditorApplication.timeSinceStartup + 15;
                return;
            }
            _playReturn = PlayReturn.None;
            // Keep the pause on disk until an exact reply. The existing
            // close/reopen path checks all live values again at dispatch.
            _closedPin = _privatePlay.Pin;
            _manualRetryRequired = false;
            RequestSnapshot();
        }

        internal static void ObserveDurableAuthority(string authorityEpoch, string durableSessionId)
        {
            var enabled = !string.IsNullOrEmpty(authorityEpoch) || !string.IsNullOrEmpty(durableSessionId);
            if (enabled && (!TeamForgeDurableSessionWire.IsCanonicalUuid(authorityEpoch) ||
                !TeamForgeDurableSessionWire.IsCanonicalUuid(durableSessionId))) return;
            var sameLocalScope = string.IsNullOrEmpty(_stateProjectId) ||
                (_stateProjectId == (TeamForgeConnectionService.Settings.ProjectId ?? string.Empty).Trim() &&
                 _stateSessionId == (TeamForgeConnectionService.Settings.SessionId ?? string.Empty).Trim());
            if (sameLocalScope && _durableSessionId == (durableSessionId ?? string.Empty) &&
                (!enabled || _epoch == authorityEpoch)) return;
            CancelAutomaticRefresh();
            var differentLineage = sameLocalScope && _source != null && !string.IsNullOrEmpty(_durableSessionId) &&
                _durableSessionId != (durableSessionId ?? string.Empty);
            // Preserve intent under the previous verified aliases before
            // discarding every active cursor and immutable in-flight request.
            CaptureUnconfirmedChanges(); PreservePendingLocal(); PreservePendingStructure();
            _pending = null; _structurePending = null; _ready = false;
            _snapshotRequest = string.Empty; _reportRequest = string.Empty; _requestDeadline = 0;
            _joinedConnection = string.Empty; _pin = null; _awaitingJoinSnapshot = false;
            Undoable.Clear(); Redoable.Clear(); ReceivedOperations.Clear();
            TeamForgeColliderComponentBindings.ClearContext();
            if (differentLineage) { _manualRetryRequired = true; _rejoinRequested = false; _pausedForPlay = false; }
            else if (sameLocalScope) _durableSessionId = durableSessionId ?? string.Empty;
            if (!Save()) { SetStatus(RestoreFailedStatus); return; }
            SetStatus(differentLineage
                ? "A different durable Session was detected. Previous work remains quarantined for explicit review; disconnect and leave the previous shared Scene before joining."
                : "Authority context changed. Confirmed state requires a fresh snapshot; unconfirmed work remains in the recovery inbox and is never automatically replayed.");
        }

        private static void OnConnectionChanged()
        {
            var connected = TeamForgeConnectionService.State == TeamForgeConnectionState.Connected;
            if (!connected && _wasConnected) PreserveBeforeDisconnect();
            if (connected && !_wasConnected && TeamForgeConnectionService.ComponentPropertySyncAvailable &&
                !string.IsNullOrEmpty(_sceneId)) { _nextObservation = 0; _rejoinRequested = !_manualRetryRequired && !SharesWithOtherComponents; }
            _wasConnected = connected;
            RaiseChanged();
        }
        private static void PreserveBeforeDisconnect()
        {
            CancelAutomaticRefresh();
            InspectorAdditions.Clear();
            _retainedStructureSource = null;
            _extendedAdmissionWaitingKey = string.Empty;
            CaptureUnconfirmedChanges();
            PreservePendingLocal(); PreservePendingStructure();
            _structurePending = null;
            _ready = false; _pending = null; _snapshotRequest = string.Empty; _reportRequest = string.Empty;
            _rejoinRequested = false; _joinedConnection = string.Empty; _pin = null;
            if (!Save()) { SetStatus(RestoreFailedStatus); return; }
            SetStatus("Disconnected — unconfirmed Collider work is preserved in the recovery inbox.");
        }
        private static void CaptureUnconfirmedChanges()
        {
            _retyped = default;
            _continued = default;
            // Exiting Edit Mode still owns real editor objects. Once Play is
            // active, an Undo, disconnect or reload must not save runtime values.
            if (EditorApplication.isPlaying) return;
            foreach (var pair in Authoritative)
                if (TeamForgeColliderProperty.TryRead(pair.Value, out var actual, out _) &&
                    !actual.SameValue(pair.Value)) KeepObservedChange(actual);
        }
        private static TeamForgeColliderProperty PendingRecoveryValue()
        {
            if (_pending == null || _pending.Desired == null) return null;
            // UI recovery/Undo submits a desired value without changing the
            // Inspector first. An unchanged live before-image is not a newer
            // edit and must not erase that still-unconfirmed outgoing intent.
            if (!EditorApplication.isPlaying && TeamForgeColliderProperty.TryRead(_pending.Desired, out var actual, out _))
                return ObservePendingIntent(actual);
            if (_pending.AfterPeer.Intent != null) return _pending.AfterPeer.Intent;
            return Recovery.TryGetValue(_pending.Desired.Key, out var recovered) ? recovered : _pending.Desired;
        }
        private static TeamForgeColliderProperty ObservePendingIntent(TeamForgeColliderProperty actual)
        {
            if (_pending.AfterPeer.Display == null)
                return _pending.LiveAtSend != null && actual.SameValue(_pending.LiveAtSend)
                    ? _pending.Desired : actual;
            // The peer's automatic Inspector write is not a personal edit.
            // A later observed change (even back to LiveAtSend) is.
            if (!actual.SameValue(_pending.AfterPeer.Display))
                _pending.AfterPeer = (actual, actual, _pending.AfterPeer.Held);
            return _pending.AfterPeer.Intent;
        }
        private static void PreservePendingLocal()
        {
            var intent = PendingRecoveryValue();
            // Save still checkpoints the pending request until its own reply.
            // A confirmed peer match is not itself an unresolved local edit.
            if (intent != null && Authoritative.TryGetValue(intent.Key, out var current) &&
                current == _pending.AfterPeer.Display && current.SameValue(intent)) return;
            Keep(intent);
        }
        private static void KeepObservedChange(TeamForgeColliderProperty local)
        {
            // A second close, disconnect or join snapshot is not a new edit.
            // A different observed value or an explicit pending intent still wins.
            if (!_ready && _reopenedInbox != null && _reopenedInbox.Rows.TryGetValue(local.Key, out var held))
            {
                if (!_reopenedInbox.Current()) _reopenedInbox = null;
                else if (Recovery.ContainsKey(local.Key) && held.Opened.SameValue(local) &&
                    Authoritative.TryGetValue(local.Key, out var before) && before == held.Before &&
                    TeamForgeColliderComponentBindings.TryResolve(local.SceneId, local.ObjectId, local.ComponentId,
                        local.TypeName, out var target, out _) && target.gameObject.scene == _reopenedInbox.Scene &&
                    target.GetEntityId() == held.Target) return;
            }
            Keep(local);
        }

        private static void Keep(TeamForgeColliderProperty local)
        {
            if (local == null || !local.IsValid || Recovery.Count >= MaximumRecovery && !Recovery.ContainsKey(local.Key)) return;
            _reopenedInbox?.Rows.Remove(local.Key);
            UnlockedEdit.Drafts.Remove(local);
            Recovery[local.Key] = local;
        }

        private static void Update()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            FollowSceneFile();
            var now = EditorApplication.timeSinceStartup;
            if (!_ready)
            {
                if (_playReturn == PlayReturn.Waiting)
                {
                    var active = SceneManager.GetActiveScene();
                    if (now > _requestDeadline || active != _reopenedScene || !active.IsValid() ||
                        !active.isLoaded || active.isDirty || _privatePlay.Admission != _admissionEpoch)
                        CancelAutomaticRefresh();
                    else if (!TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId)) ResumePrivatePlay();
                    return;
                }
                RefreshClosedScene();
                if (_pausedForPlay && _privatePlay.Pin == null && string.IsNullOrEmpty(_snapshotRequest) &&
                    !TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId))
                {
                    _pausedForPlay = false; _manualRetryRequired = false; _rejoinRequested = true;
                }
                TryAutomaticAdmission(now);
                if (!_manualRetryRequired && _rejoinRequested && string.IsNullOrEmpty(_snapshotRequest) && now >= _nextJoinAttempt &&
                    TeamForgeConnectionService.ComponentPropertySyncAvailable &&
                    // Not before its Scene is open, with what its file did not have.
                    (!IsJoinedForGood || (SharedScene.isLoaded && !TeamForgeHierarchySyncService.IsAwaitingReopenTransform(_sceneId))) &&
                    TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out _, out _))
                {
                    _rejoinRequested = false;
                    if (!JoinActiveScene(out var rejoinError) && !AbandonUnadmittedJoin(rejoinError))
                        SetStatus("Automatic Collider recovery paused: " + rejoinError);
                }
                if (!string.IsNullOrEmpty(_snapshotRequest) && now > _requestDeadline)
                {
                    PauseRequests("Collider admission/snapshot timed out; its server outcome is unconfirmed.");
                }
                return;
            }
            _pausedForPlay = false;
            if (!CurrentContext())
            {
                PreserveBeforeDisconnect(); SetStatus("Scene or signed Project changed — join the intended Scene again."); return;
            }
            if (_structurePending != null)
            { TickPendingStructure(now); return; }
            if (_pending != null)
            {
                TickPendingRequest(now);
                return;
            }
            if (SubmitInspectorAddition()) return;
            if (now < _nextObservation) return;
            _nextObservation = now + 0.25;
            if (TryFindColliderEdit(out var before, out var desired)) Send(before, desired, string.Empty, 0);
            else ObserveRemovalTargets();
        }

        private static UndoPropertyModification[] ObserveInspectorRetry(UndoPropertyModification[] modifications)
        {
            _nextObservation = 0;
            _retyped = default;
            if (!_ready || Pending || Recovery.Count == 0 || Undo.isProcessing || TeamForgeRemoteApplyScope.IsActive ||
                modifications == null || modifications.Length != 1) return modifications;
            var previous = modifications[0].previousValue;
            var current = modifications[0].currentValue;
            if (!(current?.target is Collider collider) || collider == null || previous?.target != collider ||
                current.propertyPath != previous.propertyPath || !CurrentContext()) return modifications;
            var id = collider.GetEntityId();
            foreach (var draft in Recovery.Values)
            {
                if (!UnlockedEdit.Drafts.TryGetValue(draft, out var origin) || origin.Target != id ||
                    !MatchesRetype(origin.Before, draft, previous, current)) continue;
                var lease = origin.RetypeLease();
                if (lease == null) continue;
                _retyped = (draft, lease);
                break;
            }
            return modifications;
        }

        // Do not promote a vector assembled from other unsent axis changes.
        private static bool MatchesRetype(TeamForgeColliderProperty before, TeamForgeColliderProperty draft,
            PropertyModification previous, PropertyModification current)
        {
            if (before.SameValue(draft)) return false;
            if (draft.Kind == "boolean")
                return current.propertyPath == draft.Path && previous.value == (before.Boolean ? "1" : "0") &&
                    current.value == (draft.Boolean ? "1" : "0");
            if (!float.TryParse(previous.value, NumberStyles.Float, CultureInfo.InvariantCulture, out var from) ||
                !float.TryParse(current.value, NumberStyles.Float, CultureInfo.InvariantCulture, out var to)) return false;
            if (draft.Kind != "vector3")
                return current.propertyPath == draft.Path && before.Number == from && draft.Number == to;
            var a = before.Vector;
            var b = draft.Vector;
            return current.propertyPath == draft.Path + ".x" && a.x == from && b.x == to && a.y == b.y && a.z == b.z ||
                current.propertyPath == draft.Path + ".y" && a.y == from && b.y == to && a.x == b.x && a.z == b.z ||
                current.propertyPath == draft.Path + ".z" && a.z == from && b.z == to && a.x == b.x && a.y == b.y;
        }

        private static bool TryFindColliderEdit(out TeamForgeColliderProperty before, out TeamForgeColliderProperty desired)
        {
            const string outside = "A Collider value is outside the shared bounds. Correct it in the Inspector to resume sharing that field.";
            before = desired = null;
            var retry = _retyped;
            _retyped = default;
            var next = _continued;
            _continued = default;
            if (next.Sent != null && Authoritative.TryGetValue(next.Shared.Key, out var shared) && shared == next.Shared &&
                Recovery.TryGetValue(shared.Key, out var held) && held == next.Local && next.Sent.SameInspector() &&
                TeamForgeColliderProperty.TryRead(shared, out var latest, out _))
            {
                Recovery.Remove(shared.Key);
                RecordPropertyReceipt(next.Sent, shared);
                // The first ACK restored its own confirmed display. Do not
                // overwrite any newer Inspector input made since that ACK.
                before = shared;
                desired = latest.SameValue(shared) ? held : latest;
                return true;
            }
            else if (next.Sent != null && Recovery.ContainsKey(next.Local.Key))
                SetStatus("Newer Collider edit kept for review because the target, lock or local work changed.");
            var skipped = false;
            foreach (var pair in Authoritative)
            {
                if (!TeamForgeColliderProperty.TryObserve(pair.Value, out var actual, out var error, out var failure))
                {
                    if (TeamForgeHierarchySyncService.IsDeletedHere(pair.Value.SceneId, pair.Value.ObjectId)) continue;
                    if (_structureVersion == 1 && failure == TeamForgeColliderProperty.ObservationFailure.OutsideBounds)
                    {
                        // Only this exact field is unshareable. Recheck on the next
                        // poll, without inventing a removal or blocking other edits.
                        skipped = true;
                        continue;
                    }
                    if (_structureVersion == 1 && failure == TeamForgeColliderProperty.ObservationFailure.Unreadable)
                        PauseRequests("The Collider is still present. " + error);
                    else if (_structureVersion == 1)
                    {
                        if (!AwaitRemovalEvent(pair.Value)) ObserveMissingStructureTarget(pair.Value, error);
                    }
                    else { _ready = false; SetStatus("Collider identity changed: " + error + " Use shared Component controls or repair the local target before rejoining."); }
                    return false;
                }
                if (actual.SameValue(pair.Value)) continue;
                if (Recovery.TryGetValue(pair.Key, out var heldDraft) &&
                    (retry.Draft != heldDraft || !actual.SameValue(heldDraft) || retry.Lease == null ||
                     !UnlockedEdit.Drafts.TryGetValue(heldDraft, out var origin) || origin.RetypeLease() != retry.Lease))
                {
                    // Typing another value while holding the lock replaces the
                    // draft. The same value can be one that only came back.
                    if (actual.SameValue(heldDraft) || !OwnsLock(pair.Value)) continue;
                    Recovery.Remove(pair.Key);
                }
                before = pair.Value; desired = actual;
                return true;
            }
            if (skipped && Status != outside) SetStatus(outside);
            else if (!skipped && Status == outside) SetStatus("Collider values are within shared bounds again.");
            return false;
        }

        private static void OnPresenceForColliderAdmission(string type, string json)
        {
            if (type != "user_left" || string.IsNullOrEmpty(_extendedAdmissionWaitingKey) ||
                !AutomaticAdmission || _manualRetryRequired || Pending ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Connected) return;
            var departure = TeamForgeProtocol.Deserialize<PresenceLeftMessage>(json);
            if (string.IsNullOrEmpty(departure?.connectionId) ||
                departure.connectionId == TeamForgeConnectionService.ConnectionId) return;
            var blockedKey = _extendedAdmissionWaitingKey;
            _extendedAdmissionWaitingKey = string.Empty;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded || AdmissionKey(scene) != blockedKey ||
                _automaticAdmissionKey != blockedKey || !string.IsNullOrEmpty(_sceneId)) return;
            // Only a correlated compatibility rejection can arm this retry. A
            // burst of departures coalesces; another attempt waits for its reply.
            _automaticAdmissionKey = string.Empty;
            _nextJoinAttempt = EditorApplication.timeSinceStartup + 0.5;
        }

        private static void TryAutomaticAdmission(double now)
        {
            if (!AutomaticAdmission || now < _nextJoinAttempt || !string.IsNullOrEmpty(_sceneId) || _manualRetryRequired ||
                Pending || !string.IsNullOrEmpty(_snapshotRequest) ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Connected ||
                !TeamForgeConnectionService.ComponentPropertySyncAvailable || !TeamForgeHierarchySyncService.SnapshotReady) return;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrEmpty(scene.path)) return;
            // The Session has this for another Scene, or for none.
            var required = TeamForgeConnectionService.RequiredComponentSceneId;
            if (string.IsNullOrEmpty(required) ? SharesWithOtherComponents : required != AssetDatabase.AssetPathToGUID(scene.path)) return;
            var key = AdmissionKey(scene);
            if (key == _automaticAdmissionKey) return;
            _nextJoinAttempt = now + 1;
            // The Project registry may still be settling; check again shortly.
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out _, out _)) return;
            _automaticAdmissionKey = key; _joinRetries = 0;
            if (!JoinActiveScene(out var error))
                SetStatus("Collider collaboration is waiting for this Scene: " + error + " It is tried again after the Scene is saved or reopened.");
        }
        // Another Editor admitting this Scene changes the key, so a refused
        // Editor tries once more instead of staying behind the server requirement.
        private static string AdmissionKey(Scene scene) => TeamForgeConnectionService.ConnectionId + "|" +
            AssetDatabase.AssetPathToGUID(scene.path) + "|" + _admissionEpoch + "|" + TeamForgeConnectionService.RequiredComponentSceneId;

        // Another Editor's admission in flight, or a shared edit that moved the
        // revision between snapshot and join, is a race rather than a verdict.
        // A recovery snapshot refusal still pauses: retrying it would loop.
        private static bool RetryRacedJoin(string error)
        {
            if (!_awaitingJoinSnapshot || _joinRetries >= MaximumJoinRetries ||
                error != "component_admission_busy" && error != "component_property_stale_revision") return false;
            _joinRetries++;
            _snapshotRequest = string.Empty; _awaitingJoinSnapshot = false; _requestDeadline = 0;
            _rejoinRequested = true; _nextJoinAttempt = EditorApplication.timeSinceStartup + _joinRetries;
            SetStatus("Collider Scene join raced another shared change (" + error + "); retrying in " + _joinRetries + " s.");
            return true;
        }

        // A join that never received an accepted snapshot (no epoch) never
        // entered the server ledger. Return to the unjoined state so ordinary
        // edits are not held behind a Collider source the server never accepted;
        // the server still enforces any admission another Editor makes. Local
        // Collider work keeps the pause and its recovery inbox.
        private static bool AbandonUnadmittedJoin(string error)
        {
            if (_source == null || !string.IsNullOrEmpty(_epoch) || _structureVersion != 0 || Pending ||
                Recovery.Count > 0 || StructureRecovery.Count > 0) return false;
            Authoritative.Clear(); RowOrder.Clear(); ClearStructureState(); TeamForgeColliderComponentBindings.ClearContext();
            _sceneId = string.Empty; _scenePath = string.Empty; _source = null; _pin = null; _joinedConnection = string.Empty;
            _snapshotRequest = string.Empty; _awaitingJoinSnapshot = false; _requestDeadline = 0; _ready = false;
            _manualRetryRequired = false; _rejoinRequested = false;
            _automaticAdmissionKey = _joinAdmissionKey; _joinAdmissionKey = string.Empty;
            var waitsForPeer = error == "extended_collider_editor_required";
            _extendedAdmissionWaitingKey = waitsForPeer ? _automaticAdmissionKey : string.Empty;
            Save();
            SetStatus(waitsForPeer
                ? "Collider collaboration is waiting for compatible Editors. Other editing continues; TeamForge retries when another Editor leaves."
                : "Collider collaboration could not start for this Scene (" + error + "). Other editing continues; " +
                  "it is tried again after the Scene is saved or reopened, or another Editor shares it.");
            return true;
        }

        private static void TickPendingRequest(double now)
        {
            if (_pending == null || now - _pending.SentAt <= 3) return;
            // Lost ACKs may retry the exact immutable operation, but a missing
            // result must not consume resources indefinitely or imply success.
            if (_pending.SendAttempts >= MaximumSendAttempts)
            { PauseRequests("Collider acceptance was not confirmed after three send attempts."); return; }
            if (!TeamForgeConnectionService.SendComponentJson(_pending.Json, "Retry Collider operation"))
            { PauseRequests("The Collider retry could not be sent."); return; }
            _pending.SendAttempts += 1;
            _pending.SentAt = now;
        }

        private static void PauseRequests(string reason)
        {
            CancelAutomaticRefresh();
            CaptureUnconfirmedChanges();
            PreservePendingLocal(); PreservePendingStructure();
            _structurePending = null;
            _pending = null; _ready = false;
            _snapshotRequest = string.Empty; _awaitingJoinSnapshot = false; _requestDeadline = 0;
            _reportRequest = string.Empty; _rejoinRequested = false; _manualRetryRequired = true;
            Save();
            SetStatus(reason + " Supported local values are preserved. Correct the Scene, connection, or server state, then use Join Scene to retry.");
        }

        private static void OnUndoRedo(in UndoRedoInfo info)
        {
            _retyped = default;
            _continued = default;
            if (_pending != null) _pending.InspectorLease = null;
            if (EditorApplication.isPlaying) return;
            if (!info.isRedo && _structurePending?.Addition is { } addition && addition.Target == null)
                addition.Undone = true;
            if (!_ready) { CaptureUnconfirmedChanges(); Save(); return; }
            OwnOperation compensation = null;
            // Undo and Redo can both restore the same value (0 -> 1 -> 0).
            // Use Unity's direction rather than guessing from the before-image.
            var history = info.isRedo ? Redoable : Undoable;
            // Unity's native Undo may restore a whole Component, including fields
            // changed remotely since its Undo record. Classify every shared delta
            // before the polling observer may interpret any as a fresh edit.
            foreach (var before in Authoritative.Values)
            {
                if (!TeamForgeColliderProperty.TryRead(before, out var actual, out _)) continue;
                if (_pending != null && before.Key == _pending.Desired.Key)
                {
                    // An unrelated native Undo must not roll back an in-flight
                    // Collider just because it differs from the last server value.
                    var display = _pending.AfterPeer.Display ?? _pending.LiveAtSend;
                    if (display == null || !actual.SameValue(display))
                    {
                        // A native Undo/Redo also writes its submitted value before
                        // sending. Its opposite gesture may be reversed before ACK.
                        // Do not adopt an older draft or an unapplied UI request.
                        var submitted = _pending.AfterPeer.Display == null && display != null &&
                            display.SameTarget(_pending.Desired) && display.SameValue(_pending.Desired);
                        if (_pending.HistoryDirection != 0 && submitted &&
                            Recovery.TryGetValue(before.Key, out var held) &&
                            held != _pending.HeldNativeUndo) continue;
                        // A reviewed resubmission still displays the shared value.
                        // Track only this request's transient native gesture, never
                        // an older draft, a peer write or UI Undo/Redo.
                        if (_pending.ReviewedResubmission && _pending.AfterPeer.Display == null &&
                            display != null && display.SameTarget(before) && display.SameValue(before))
                        {
                            if (Recovery.TryGetValue(before.Key, out var draft) && draft != _pending.HeldResubmitUndo) continue;
                            _pending.HeldResubmitUndo = actual;
                        }
                        Keep(actual);
                        if (submitted) _pending.HeldNativeUndo = actual;
                    }
                    continue;
                }
                if (actual.SameValue(before)) continue;
                if (!Pending && compensation == null && CanNativeCompensate(history, before, actual))
                { compensation = history[history.Count - 1]; continue; }
                Keep(actual);
                if (!TeamForgeColliderProperty.TryApply(actual, before, out _))
                { _ready = false; SetStatus("Native Undo overlaps a shared field that could not be restored. Local work is preserved."); }
            }
            if (_ready && compensation != null) Compensate(compensation, info.isRedo ? 1 : -1);
            Save(); _nextObservation = EditorApplication.timeSinceStartup + 0.25;
            RaiseChanged();
        }
        private static bool SamePropertyContext(OwnOperation op) =>
            !string.IsNullOrEmpty(_joinedConnection) && op.EditorConnection == _joinedConnection &&
            op.TopologyRevision == _structureRevision;
        private static bool MatchesReceipt(OwnOperation op, TeamForgeColliderProperty current) =>
            op.After != null && current.SameTarget(op.After) && current.SameValue(op.After) &&
            (op.RestoredRevision == 0 ? current.Revision == op.After.Revision :
                SamePropertyContext(op) && current.Revision == op.RestoredRevision);
        private static bool CanNativeCompensate(List<OwnOperation> history,
            TeamForgeColliderProperty current, TeamForgeColliderProperty observed)
        {
            if (history.Count == 0) return false;
            var op = history[history.Count - 1];
            return MatchesReceipt(op, current) && observed.SameTarget(op.Before) && observed.SameValue(op.Before);
        }
        private static bool OwnsLock(TeamForgeColliderProperty row)
        {
            return TeamForgeAuthorityView.Current.Locks.TryGet(row.SceneId, row.ObjectId, out var lease) &&
                lease.ownerConnectionId == TeamForgeConnectionService.ConnectionId;
        }
        private static void RecoverWithoutLock(TeamForgeColliderProperty before, TeamForgeColliderProperty desired,
            int historyDirection, bool reviewedResubmission)
        {
            var ordinary = historyDirection == 0 && !reviewedResubmission && !Recovery.ContainsKey(desired.Key);
            Keep(desired);
            if (TeamForgeColliderProperty.TryApply(desired, before, out _) && ordinary &&
                Recovery.TryGetValue(desired.Key, out var held) && held == desired)
            {
                var origin = new UnlockedEdit { Before = before };
                if (!TeamForgeAuthorityView.Current.Locks.TryGet(before.SceneId, before.ObjectId, out _) &&
                    TeamForgeColliderComponentBindings.TryResolve(before.SceneId, before.ObjectId, before.ComponentId,
                        before.TypeName, out var target, out _)) origin.Target = target.GetEntityId();
                UnlockedEdit.Drafts.Add(desired, origin);
            }
        }
        private static bool Send(TeamForgeColliderProperty before, TeamForgeColliderProperty desired,
            string compensates, int historyDirection, bool reviewedResubmission = false)
        {
            if (!_ready || Pending || !CurrentContext()) return false;
            if (!OwnsLock(before))
            {
                RecoverWithoutLock(before, desired, historyDirection, reviewedResubmission);
                Save(); SetStatus("Collider edit refused locally — select its GameObject and acquire its shared lock. Work preserved.");
                return false;
            }
            if (!TeamForgeColliderProperty.TryRead(desired, out var liveAtSend, out _))
            {
                Keep(desired);
                PauseRequests("The exact local Collider before-image could not be captured for this send.");
                return false;
            }
            var metadata = new TeamForgeComponentSet
            {
                type = "component_property_set", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                epoch = _epoch, sceneId = _sceneId,
                baseRevision = TeamForgeAuthorityView.Current.SessionRevision,
                expectedRevision = before.Revision, compensatesOperationId = compensates ?? string.Empty,
            };
            var rowJson = desired.ToWireJson(false);
            var expected = before.ToWireJson(false);
            // The codec emits the value last. Extract through its typed writer,
            // rather than accepting arbitrary JSON from an Editor text field.
            var valueIndex = expected.LastIndexOf("\"value\":", StringComparison.Ordinal);
            var expectedValue = expected.Substring(valueIndex + 8, expected.Length - valueIndex - 9);
            var json = Append(JsonUtility.ToJson(metadata), rowJson.Substring(1, rowJson.Length - 2) +
                ",\"expectedValue\":" + expectedValue);
            _pending = new PendingOperation
            {
                RequestId = metadata.requestId, OperationId = metadata.operationId,
                Before = before, Desired = desired, LiveAtSend = liveAtSend, Compensates = compensates,
                ReviewedResubmission = reviewedResubmission,
                HistoryDirection = historyDirection, SentAt = EditorApplication.timeSinceStartup, SendAttempts = 1, Json = json,
            };
            _continued = default;
            if (historyDirection == 0 && !reviewedResubmission &&
                !Recovery.ContainsKey(before.Key) &&
                TeamForgeColliderComponentBindings.TryResolve(before.SceneId, before.ObjectId, before.ComponentId,
                    before.TypeName, out var target, out _))
            {
                _pending.InspectorLease = TeamForgeTransformSyncService.LiveColliderLease(before.SceneId, before.ObjectId, target.gameObject);
                _pending.InspectorTarget = target.GetEntityId();
            }
            if (!TeamForgeConnectionService.SendComponentJson(json, "Collider property edit"))
            { Keep(desired); _pending = null; Save(); return false; }
            Save(); SetStatus("Sending Collider edit — server acceptance pending."); return true;
        }

        internal static bool UndoOwnEdit()
        {
            return CanUndo && Compensate(Undoable[Undoable.Count - 1], -1);
        }
        internal static bool RedoOwnEdit()
        {
            return CanRedo && Compensate(Redoable[Redoable.Count - 1], 1);
        }
        private static bool Compensate(OwnOperation op, int direction)
        {
            if (!string.IsNullOrEmpty(op.StructureKind)) return CompensateStructure(op, direction);
            if (!Authoritative.TryGetValue(op.After.Key, out var current) ||
                !MatchesReceipt(op, current))
            { SetStatus("Shared Undo/Redo refused: another operation changed this property."); return false; }
            return Send(current, op.Before, op.OperationId, direction);
        }
        private static void RecordPropertyReceipt(PendingOperation pending, TeamForgeColliderProperty row)
        {
            var history = new OwnOperation
            {
                Before = pending.Before, After = row, OperationId = pending.OperationId,
                EditorConnection = _joinedConnection, TopologyRevision = _structureRevision,
            };
            if (pending.HistoryDirection == 0)
            {
                Undoable.Add(history);
                if (Undoable.Count > 256) Undoable.RemoveAt(0);
                return;
            }
            var undo = pending.HistoryDirection == -1;
            var stack = undo ? Undoable : Redoable;
            if (stack.Count == 0) return;
            var used = stack[stack.Count - 1];
            if (used.OperationId != pending.Compensates || !MatchesReceipt(used, pending.Before) ||
                !row.SameTarget(used.Before) || !row.SameValue(used.Before)) return;
            stack.RemoveAt(stack.Count - 1);
            (undo ? Redoable : Undoable).Add(history);
            // Restore only the immediately preceding own receipt on this
            // field. A peer or an intervening ordinary edit that merely came
            // back to the same value must not reconnect the chain.
            if (!SamePropertyContext(used)) return;
            for (var i = stack.Count - 1; i >= 0; i--)
            {
                var prior = stack[i];
                if (!row.SameTarget(prior.After)) continue;
                if (SamePropertyContext(prior) && MatchesReceipt(prior, used.Before))
                    prior.RestoredRevision = row.Revision;
                break;
            }
        }

        // IMGUI re-reads the inbox on every event. Keep the ordered, immutable
        // property rows and the exact queued intents shown before the click.
        // A modal dialog may even pump another repaint: never refresh this receipt in place.
        internal sealed class RecoveryReview
        {
            private readonly (string, string, string) scope = (_stateProjectId, _stateSessionId, _sceneId);
            private readonly (string, string, string, int) admission = (_durableSessionId, _joinedConnection, _epoch, _admissionEpoch);
            private readonly (long, bool, bool, bool) availability = (_structureRevision, Ready, StructureReady, Pending);
            private readonly long revision = _revision;
            private readonly List<(TeamForgeColliderProperty Local, TeamForgeColliderProperty Shared)> rows = new(Recovery.Count);
            private readonly List<SavedStructureIntent> intents = new(StructureRecovery);

            private RecoveryReview()
            {
                foreach (var pair in Recovery)
                {
                    Authoritative.TryGetValue(pair.Key, out var shared);
                    rows.Add((pair.Value, shared));
                }
            }

            internal static RecoveryReview Paint(RecoveryReview previous, EventType type, int hotControl)
            {
                if (type != EventType.Repaint || hotControl != 0 || previous?.Current() == true) return previous;
                return Recovery.Count == 0 && StructureRecovery.Count == 0 ? null : new RecoveryReview();
            }

            internal bool Current()
            {
                if (scope != (_stateProjectId, _stateSessionId, _sceneId) ||
                    admission != (_durableSessionId, _joinedConnection, _epoch, _admissionEpoch) ||
                    availability != (_structureRevision, Ready, StructureReady, Pending) ||
                    rows.Count != Recovery.Count || intents.Count != StructureRecovery.Count ||
                    (intents.Count != 0 && revision != _revision)) return false;
                for (var i = 0; i < intents.Count; i++)
                    if (intents[i] != StructureRecovery[i]) return false;
                var index = 0;
                foreach (var pair in Recovery)
                {
                    Authoritative.TryGetValue(pair.Key, out var shared);
                    if (rows[index++] != (pair.Value, shared)) return false;
                }
                return true;
            }
        }

        internal static bool ResubmitRecovery(string selectedKey = null)
        {
            if (!_ready || Pending || Recovery.Count == 0) return false;
            foreach (var pair in Recovery)
            {
                if (selectedKey != null && pair.Key != selectedKey) continue;
                if (!Authoritative.TryGetValue(pair.Key, out var current)) continue;
                var desired = pair.Value;
                if (current.SameValue(desired)) { Recovery.Remove(pair.Key); Save(); RaiseChanged(); return true; }
                if (!OwnsLock(current))
                { SetStatus("Select the recovery item's GameObject and acquire its shared lock before resubmitting."); return false; }
                Recovery.Remove(pair.Key);
                var sent = Send(current, desired, string.Empty, 0, reviewedResubmission: true);
                if (!sent) Keep(desired);
                Save(); return sent;
            }
            SetStatus("Recovery target no longer exists in this Scene. Export or keep the local Scene before discarding.");
            return false;
        }
        internal static bool LeaveScene(bool discardRecovery, out string error)
        {
            error = string.Empty;
            if (TeamForgeConnectionService.State == TeamForgeConnectionState.Connected ||
                TeamForgeConnectionService.State == TeamForgeConnectionState.Connecting ||
                TeamForgeConnectionService.State == TeamForgeConnectionState.Handshaking ||
                TeamForgeConnectionService.State == TeamForgeConnectionState.Reconnecting)
            { error = "Disconnect before leaving a shared Collider Scene."; return false; }
            CaptureUnconfirmedChanges(); PreservePendingLocal(); PreservePendingStructure();
            if ((Recovery.Count > 0 || StructureRecovery.Count > 0) && !discardRecovery)
            { error = "Local Collider work remains in the recovery inbox. Export or explicitly discard it first."; return false; }
            CancelAutomaticRefresh();
            _reopenedInbox = null;
            Recovery.Clear(); Authoritative.Clear(); RowOrder.Clear(); Undoable.Clear(); Redoable.Clear(); ReceivedOperations.Clear();
            ClearStructureState(); TeamForgeColliderComponentBindings.ClearContext();
            _pending = null; _ready = false; _sceneId = string.Empty; _scenePath = string.Empty;
            _epoch = string.Empty; _durableSessionId = string.Empty; _source = null; _pin = null; _joinedConnection = string.Empty; _snapshotRequest = string.Empty;
            _awaitingJoinSnapshot = false; _manualRetryRequired = false; _rejoinRequested = false; _pausedForPlay = false; _requestDeadline = 0;
            Save(); SetStatus("Left shared Collider Scene. Current local Scene values are preserved."); return true;
        }

        internal static void DiscardRecovery()
        {
            _continued = default;
            _reopenedInbox = null;
            Recovery.Clear(); StructureRecovery.Clear(); Save(); SetStatus("Recovery inbox cleared explicitly. Shared server state retained.");
        }
        internal static bool ExportRecovery(string path, out string error)
        {
            error = string.Empty;
            try
            {
                var rows = new List<string>();
                foreach (var row in Recovery.Values) rows.Add(row.ToWireJson());
                File.WriteAllText(path, Append(JsonUtility.ToJson(new SceneName { sceneId = _sceneId }),
                    "\"properties\":[" + string.Join(",", rows) + "],\"componentIntents\":" +
                    JsonUtility.ToJson(new ExportedStructureIntents { intents = StructureRecoveryForSave() })), new UTF8Encoding(false));
                return true;
            }
            catch (Exception) { error = "Collider recovery export could not be written. The inbox remains preserved."; return false; }
        }
        [Serializable] private sealed class SceneName { public string sceneId; }

        internal static string RecoverySummary()
        {
            var text = new StringBuilder();
            foreach (var row in Recovery.Values)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(row.TypeName).Append(" · ").Append(row.Path).Append(" · ").Append(row.ComponentId)
                    .Append("\nLocal: ").Append(ValueText(row)).Append(" · Shared: ")
                    .Append(Authoritative.TryGetValue(row.Key, out var shared) ? ValueText(shared) : "target unavailable");
            }
            return text.ToString();
        }

        internal static IReadOnlyList<TeamForgeColliderProperty> RecoveryRows() =>
            new List<TeamForgeColliderProperty>(Recovery.Values).AsReadOnly();
        internal static string SharedValueText(TeamForgeColliderProperty row) =>
            Authoritative.TryGetValue(row.Key, out var shared) ? ValueText(shared) : "target unavailable";
        internal static string ValueText(TeamForgeColliderProperty row)
        {
            if (row.Kind == "boolean") return row.Boolean ? "true" : "false";
            if (row.Kind == "float") return row.Number.ToString("R", CultureInfo.InvariantCulture);
            if (row.Kind == "int32") return ((int)row.Number).ToString(CultureInfo.InvariantCulture);
            return "(" + row.Vector.x.ToString("R", CultureInfo.InvariantCulture) + ", " +
                row.Vector.y.ToString("R", CultureInfo.InvariantCulture) + ", " + row.Vector.z.ToString("R", CultureInfo.InvariantCulture) + ")";
        }
        internal static bool SelectRecoveryTarget(TeamForgeColliderProperty row)
        {
            if (!TeamForgeColliderComponentBindings.TryResolve(row.SceneId, row.ObjectId, row.ComponentId, row.TypeName, out var component, out _)) return false;
            Selection.activeGameObject = component.gameObject;
            EditorGUIUtility.PingObject(component);
            return true;
        }

        private static void OnMessage(string type, string json)
        {
            // A paused Scene may still receive broadcasts on the shared socket.
            // They cannot restart recovery or repeatedly rewrite its checkpoint.
            if (_manualRetryRequired && string.IsNullOrEmpty(_reportRequest)) return;
            // Closing drops the live pin. A late broadcast must not recapture
            // stale reopened disk values over the previous recovery inbox.
            if (!_ready && _source != null && _pin == null && !Pending &&
                string.IsNullOrEmpty(_snapshotRequest) && string.IsNullOrEmpty(_reportRequest)) return;
            if (_closedPin != null && type != "component_snapshot" && type != "component_property_rejected") return;
            var message = JsonUtility.FromJson<TeamForgeComponentMessage>(json);
            if (message == null) { PauseRequests("Collider response could not be decoded safely."); return; }
            if (_closedPin != null)
            {
                if (message.requestId != _snapshotRequest || message.sceneId != _sceneId) return;
                // Edits or asset replacement can
                // happen after the request. Never overwrite that newer work.
                if (!CanRefreshClosedScene())
                {
                    if (!TryRejoinReopenedScene()) PauseRequests("The reopened Collider Scene changed before refresh completed.");
                    return;
                }
                _privatePlay = default; _closedPin = null;
            }
            if (!CurrentContext())
            {
                PauseRequests("Collider response arrived for a changed Scene/Project connection."); return;
            }
            if (message.sceneId != _sceneId) return; // Late traffic for a former Scene cannot cancel the current request.
            // Rejections belong to requests, and a rejected join may report an
            // epoch this connection never joined. Correlate before epoch checks.
            if (type == "component_property_rejected") { HandleRejection(message); return; }
            if (_manualRetryRequired && type != "component_apply_report_ack") return;
            if (type == "component_snapshot")
            {
                if (!string.IsNullOrEmpty(_snapshotRequest) && message.requestId == _snapshotRequest)
                    ApplySnapshot(message, json);
                return;
            }
            if (type == "component_apply_report_ack")
            { HandleApplyReportAck(message); return; }
            if (message.epoch != _epoch)
            { PauseRequests("Collider Session epoch changed."); return; }
            if (type == "component_structure_applied") ApplyStructureOperation(message, json);
            else if (type == "component_topology_changed") ApplyHierarchyTopology(message, json);
            else if (type == "component_property_applied") ApplyOperation(message, json);
        }
        private static void HandleRejection(TeamForgeComponentMessage message)
        {
            if (message == null || string.IsNullOrEmpty(message.requestId)) return;
            if (!string.IsNullOrEmpty(_reportRequest) && message.requestId == _reportRequest)
            {
                _reportRequest = string.Empty;
                ReportStatus = "Server did not accept the Editor report: " + message.error + ". Scene disk save remains separate.";
                RaiseChanged(); return;
            }
            var requestRejected = !string.IsNullOrEmpty(_snapshotRequest) && message.requestId == _snapshotRequest;
            var operationRejected = _pending != null && message.requestId == _pending.RequestId &&
                message.operationId == _pending.OperationId;
            if (_structurePending != null && message.requestId == _structurePending.Intent.requestId &&
                message.operationId == _structurePending.Intent.operationId)
            { HandleStructureRejection(message); return; }
            if (!requestRejected && !operationRejected) return; // An expired refusal cannot cancel a newer request.
            if (requestRejected)
            {
                if (RetryRacedJoin(message.error) || _awaitingJoinSnapshot && AbandonUnadmittedJoin(message.error)) return;
                PauseRequests("Collider Scene join/snapshot rejected: " + message.error + ".");
                return; // Retrying recovery after a recovery refusal forms a request loop.
            }
            PreservePendingLocal(); _pending = null; _ready = false;
            if (message.epoch != _epoch || !CanRecoverPropertyRejection(message.error))
            { PauseRequests("Collider edit rejected: " + message.error + "."); return; }
            Save();
            SetStatus("Collider edit rejected: " + message.error + ". Requesting one current server snapshot; local intent is preserved.");
            RequestSnapshot();
        }
        private static bool CanRecoverPropertyRejection(string error)
        {
            return error == "component_property_stale_revision" || error == "component_property_conflict" ||
                error == "component_compensation_conflict" || error == "component_property_lock_required" ||
                error == "component_property_lock_invalid" || error == "component_property_locked_by_other" ||
                error == "component_property_lock_expired";
        }

        private static void ApplySnapshot(TeamForgeComponentMessage message, string json)
        {
            if (message.structureVersion == 1) { ApplyStructureSnapshot(message, json, true); return; }
            if (message.structureVersion != 0 || _structureVersion == 1 ||
                TeamForgeConnectionService.RequiredComponentStructureSceneId == _sceneId)
            { PauseRequests("Collider snapshot omitted required Component structure metadata."); return; }
            if (message.requestId != _snapshotRequest || string.IsNullOrEmpty(message.epoch) ||
                !Guid.TryParse(message.epoch, out var parsedEpoch) || parsedEpoch.ToString("D") != message.epoch ||
                (TeamForgeConnectionService.DurableSessionRecoveryAvailable && message.epoch != TeamForgeConnectionService.AuthorityEpoch) ||
                message.serverRevision < 0 || (!_awaitingJoinSnapshot && (message.serverRevision < _revision || message.epoch != _epoch)) ||
                !Hash(message.snapshotHash) ||
                !SourceMatches(message.source) ||
                !TeamForgeColliderProperty.TryParseRows(json, out var rows, out var error) || rows.Count != Authoritative.Count)
            { PauseRequests("Collider snapshot refused: source, identity, or revision validation failed."); return; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
                if (row.SceneId != _sceneId || row.Revision > message.serverRevision || !seen.Add(row.Key) ||
                    (row.TypeName == TeamForgeColliderContract.Capsule && !TeamForgeConnectionService.ExtendedColliderAvailable) ||
                    !Authoritative.ContainsKey(row.Key))
                { PauseRequests("Collider snapshot contains a missing, duplicate, or foreign target."); return; }
            if (TeamForgeColliderSnapshotDigest.Compute(message.source, message.epoch, message.sceneId,
                message.serverRevision, rows) != message.snapshotHash)
            { PauseRequests("Collider snapshot digest mismatch. No Scene values changed."); return; }
            TeamForgeColliderComponentBindings.ClearContext();
            // Validate every live target and capture local values before the
            // first Scene write. A failed batch rolls back only its own fields.
            var localRows = new List<TeamForgeColliderProperty>(rows.Count);
            foreach (var row in rows)
            {
                if (!TeamForgeColliderProperty.TryRead(Authoritative[row.Key], out var local, out _))
                { PauseRequests("Collider snapshot refused: a saved target no longer resolves. No fields changed."); return; }
                localRows.Add(local);
                if (!local.SameValue(Authoritative[row.Key]) && !local.SameValue(row)) KeepObservedChange(local);
            }
            var conflicts = 0;
            var changed = new List<int>();
            for (var index = 0; index < rows.Count; index++)
            {
                if (localRows[index].SameValue(rows[index])) continue;
                if (!TeamForgeColliderProperty.TryApply(localRows[index], rows[index], out _))
                {
                    conflicts++;
                    for (var undoIndex = changed.Count - 1; undoIndex >= 0; undoIndex--)
                    {
                        var appliedIndex = changed[undoIndex];
                        if (!TeamForgeColliderProperty.TryApply(rows[appliedIndex], localRows[appliedIndex], out _)) conflicts++;
                    }
                    break;
                }
                changed.Add(index);
            }
            if (conflicts == 0)
                foreach (var row in rows)
                {
                    Authoritative[row.Key] = row;
                    if (Recovery.TryGetValue(row.Key, out var recovered) && recovered.SameValue(row)) Recovery.Remove(row.Key);
                }
            _source = message.source;
            if (conflicts == 0)
            {
                _reopenedInbox = null;
                RowOrder.Clear();
                foreach (var row in rows) RowOrder.Add(row.Key);
            }
            _awaitingJoinSnapshot = false;
            if (_epoch != message.epoch) { Undoable.Clear(); Redoable.Clear(); ReceivedOperations.Clear(); }
            _epoch = message.epoch; _durableSessionId = TeamForgeConnectionService.DurableSessionRecoveryAvailable ? TeamForgeConnectionService.DurableSessionId : string.Empty;
            _revision = message.serverRevision; _snapshotHash = message.snapshotHash;
            _snapshotRequest = string.Empty; _requestDeadline = 0; _pending = null; _ready = conflicts == 0;
            _manualRetryRequired = conflicts > 0; _rejoinRequested = false; _joinRetries = 0;
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            EditorApplyStatus = conflicts == 0 ? "Collider snapshot applied in this Editor at revision " + _revision + "." :
                "Collider snapshot has " + conflicts + " unresolved Editor targets.";
            Report(conflicts == 0 ? "applied" : "conflict");
            Save(); SetStatus(conflicts == 0 ? "Shared Collider state ready. Select a GameObject to acquire its lock, then edit Inspector." :
                "Editor apply conflict — local work preserved; repair identities and Join Scene again.");
        }
        private static void ApplyOperation(TeamForgeComponentMessage message, string json)
        {
            if (!_ready || message.structureVersion != _structureVersion ||
                (_structureVersion == 1 && message.structureRevision != _structureRevision) ||
                message.serverRevision < 1 || message.baseRevision >= message.serverRevision ||
                !Hash(message.snapshotHash) || string.IsNullOrEmpty(message.operationId) ||
                !TeamForgeColliderProperty.TryParseRow(json, out var row, out _) || row.Revision != message.serverRevision ||
                !Authoritative.TryGetValue(row.Key, out var before))
            { _ready = false; SetStatus("Collider operation validation failed. Request current server snapshot."); RequestSnapshot(); return; }
            if (ReceivedOperations.Contains(message.operationId)) return;
            var ownPending = _pending != null && _pending.OperationId == message.operationId ? _pending : null;
            if (ownPending != null && (string.IsNullOrEmpty(message.requestId) ||
                message.requestId != ownPending.RequestId ||
                message.userId != TeamForgeConnectionService.Settings.UserId.Trim() ||
                !row.SameTarget(ownPending.Desired) || !row.SameValue(ownPending.Desired) ||
                (message.compensatesOperationId ?? string.Empty) != (ownPending.Compensates ?? string.Empty)))
            { PauseRequests("Collider acknowledgement does not match the sending Editor operation."); return; }
            // A replay older than the accepted snapshot confirms an operation;
            // it never replaces a newer property or generates another Undo step.
            if (row.Revision <= before.Revision)
            {
                if (ownPending != null) { PreservePendingLocal(); _pending = null; Save(); }
                return;
            }
            var candidateRows = new List<TeamForgeColliderProperty>(RowOrder.Count);
            foreach (var key in RowOrder) candidateRows.Add(key == row.Key ? row : Authoritative[key]);
            if (candidateRows.Count != Authoritative.Count ||
                ComputeCurrentSnapshotDigest(message, candidateRows) != message.snapshotHash)
            { _ready = false; SetStatus("Collider operation digest mismatch. No Scene values changed."); RequestSnapshot(); return; }
            if (message.baseRevision < _revision || !TeamForgeColliderProperty.TryRead(before, out var local, out _))
            { _ready = false; RequestSnapshot(); return; }
            // An Inspector edit can return to the previous server value while
            // our first edit is in flight. Unlike an unapplied UI resubmission,
            // that is a newer local choice, not an untouched before-image.
            var changedAfterSend = ownPending?.LiveAtSend != null && local.SameTarget(ownPending.LiveAtSend) &&
                !local.SameValue(ownPending.LiveAtSend);
            var localConflict = !local.SameValue(row) && (!local.SameValue(before) || changedAfterSend);
            // During a continuous Inspector edit, our own ACK may arrive
            // after the same leased field has advanced again. A replay,
            // competing write, native Undo draft or review stays explicit.
            var continued = localConflict && changedAfterSend && !message.replayed && ownPending.SendAttempts == 1 &&
                ownPending.Before == before && ownPending.AfterPeer.Display == null && !Recovery.ContainsKey(row.Key) &&
                Recovery.Count < MaximumRecovery && ownPending.SameInspector();
            if (localConflict) Keep(local);
            var displaced = ownPending == null && !message.replayed && string.IsNullOrEmpty(message.requestId) &&
                row.SameTarget(_pending?.Desired) ? _pending : null;
            var applied = local.SameValue(row) || TeamForgeColliderProperty.TryApply(local, row, out _);
            // A peer's first fresh write can already satisfy the ordinary
            // edit we rolled back without sending. Do not block the next edit.
            if (applied && !Pending && !message.replayed && string.IsNullOrEmpty(message.requestId) &&
                local.SameValue(before) && !local.SameValue(row) &&
                Recovery.TryGetValue(row.Key, out var unsent) && unsent.SameValue(row) &&
                UnlockedEdit.Drafts.TryGetValue(unsent, out var origin) && origin.Current(before))
                Recovery.Remove(row.Key);
            if (applied && displaced != null && displaced == _pending)
            {
                // A competing broadcast can arrive before the refusal of our
                // stale request. Preserve what this exact write displaced.
                var intent = ObservePendingIntent(local);
                var matches = intent.SameValue(row);
                if (!matches) Keep(intent);
                else if (Recovery.TryGetValue(row.Key, out var held) &&
                    (held == displaced.AfterPeer.Held || held == displaced.HeldNativeUndo ||
                     // A peer can commit our reviewed value first. Only retire
                     // the reverted gesture on the exact unchanged before-image.
                     held == displaced.HeldResubmitUndo && before == displaced.Before && local.SameValue(before)))
                    Recovery.Remove(row.Key);
                displaced.AfterPeer = (row, intent, matches ? null : intent);
            }
            Authoritative[row.Key] = row;
            _revision = message.serverRevision; _snapshotHash = message.snapshotHash;
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            if (ownPending != null)
            {
                _pending = null;
                // A confirmed fresh edit ends the old Redo branch even when
                // a newer local value prevents recording this receipt.
                if (ownPending.HistoryDirection == 0 && !message.replayed) Redoable.Clear();
                // A lost acknowledgement can leave a transient native Undo in
                // recovery after Redo restored the submitted Inspector value.
                // An exact retry at the current revision may retire only that
                // request's own draft; it never creates new shared history.
                var currentRetry = ownPending.SendAttempts > 1 && message.currentServerRevision == row.Revision;
                if (applied && !localConflict && (!message.replayed || currentRetry) &&
                    before.SameTarget(ownPending.Before) && before.SameValue(ownPending.Before) &&
                    before.Revision == ownPending.Before.Revision)
                {
                    if (Recovery.TryGetValue(row.Key, out var recovered) &&
                        ((!message.replayed && (recovered.SameValue(row) ||
                            recovered == ownPending.HeldResubmitUndo && local.SameValue(before))) ||
                         (recovered == ownPending.HeldNativeUndo && local.SameValue(row))))
                        Recovery.Remove(row.Key);
                    if (!message.replayed && !Recovery.ContainsKey(row.Key)) RecordPropertyReceipt(ownPending, row);
                }
            }
            if (ReceivedOperations.Count >= 4096) ReceivedOperations.Clear();
            ReceivedOperations.Add(message.operationId);
            _ready = applied;
            EditorApplyStatus = applied ? "Collider property applied in this Editor at revision " + _revision + "." :
                "Server committed revision " + _revision + "; this Editor could not apply it.";
            Report(applied ? "applied" : "conflict");
            if (SaveColliderCheckpoint(out var persisted) && persisted && continued && applied && !Pending && CurrentContext())
                _continued = (ownPending, row, local);
            if (applied && !localConflict && !Pending) ObserveRemovalTargets();
            SetStatus("Server accepted Collider operation at revision " + _revision +
                (!applied ? ". Editor apply failed; local work remains preserved for review." :
                 displaced != null && displaced == _pending ? ". This Editor's Collider edit is still awaiting its own reply." :
                 continued && _continued.Local == local ? ". A newer Inspector value is still local." :
                 Recovery.Count > 0 ? ". Local work awaits recovery review." : ". Shared state synchronized."));
        }
        private static void RequestSnapshot()
        {
            if (_manualRetryRequired || !string.IsNullOrEmpty(_snapshotRequest)) return;
            if (string.IsNullOrEmpty(_epoch) || !CurrentContext())
            { PauseRequests("Collider recovery cannot use the current Scene/Session context."); return; }
            var request = new TeamForgeComponentRequest
            {
                type = "component_snapshot_request", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), sceneId = _sceneId, epoch = _epoch,
            };
            _snapshotRequest = request.requestId; _awaitingJoinSnapshot = false;
            _requestDeadline = EditorApplication.timeSinceStartup + 15;
            if (!TeamForgeConnectionService.SendComponentJson(JsonUtility.ToJson(request), "Collider resnapshot"))
                PauseRequests("The Collider recovery snapshot request could not be sent.");
        }
        private static void Report(string status)
        {
            var report = new TeamForgeComponentApplyReport
            {
                type = "component_apply_report", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), sceneId = _sceneId, epoch = _epoch,
                serverRevision = _revision, snapshotHash = _snapshotHash, status = status,
            };
            _reportRequest = report.requestId; _reportedRevision = report.serverRevision; _reportedEpoch = report.epoch;
            TeamForgeConnectionService.SendComponentJson(JsonUtility.ToJson(report), "Collider Editor apply report");
            ReportStatus = "Editor reported " + status + " at revision " + _revision + "; server acknowledgement pending.";
        }
        private static void OnError(ProtocolErrorMessage error)
        {
            if (error == null || string.IsNullOrEmpty(error.requestId)) return;
            if (!string.IsNullOrEmpty(_reportRequest) && error.requestId == _reportRequest)
            {
                _reportRequest = string.Empty;
                ReportStatus = "Server did not accept the Editor report: " + error.code + ". Scene disk save remains separate.";
                RaiseChanged(); return;
            }
            if (error.requestId != _snapshotRequest && (_pending == null || error.requestId != _pending.RequestId) &&
                (_structurePending == null || error.requestId != _structurePending.Intent.requestId)) return;
            PauseRequests("Collider request refused: " + error.code + ".");
        }
        private static bool Hash(string text)
        {
            if (text == null || text.Length != 64) return false;
            foreach (var c in text) if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }
        private static string Append(string json, string fields)
        { return json.Substring(0, json.Length - 1) + "," + fields + "}"; }

        // False means a rejected checkpoint still owns this exact slot. Undo,
        // disconnect, quit, reload or a join request alone cannot replace it.
        private static bool Save() => SaveColliderCheckpoint(out _);

        // Saving the Editor session and replacing the disk checkpoint
        // have different outcomes. Only the latter survives a cold restart.
        private static bool SaveColliderCheckpoint(out bool persisted)
        {
            persisted = false;
            var path = LocalStatePath();
            if (_rejectedCheckpointPath == path && !_ready && !Pending &&
                Recovery.Count == 0 && StructureRecovery.Count == 0) return false;
            var properties = new List<string>(); var recovery = new List<string>();
            foreach (var row in Authoritative.Values) properties.Add(Append(row.ToWireJson(), "\"serverRevision\":" + row.Revision));
            var persistedRecovery = new Dictionary<string, TeamForgeColliderProperty>(Recovery, StringComparer.Ordinal);
            var pendingRecovery = PendingRecoveryValue();
            if (pendingRecovery != null) persistedRecovery[pendingRecovery.Key] = pendingRecovery;
            foreach (var row in persistedRecovery.Values)
                recovery.Add(Append(row.ToWireJson(), "\"serverRevision\":" + row.Revision));
            var savedJson = JsonUtility.ToJson(new SavedState
            {
                sceneId = _sceneId, scenePath = _scenePath,
                projectId = string.IsNullOrEmpty(_stateProjectId) ? TeamForgeConnectionService.Settings.ProjectId : _stateProjectId,
                sessionId = string.IsNullOrEmpty(_stateSessionId) ? TeamForgeConnectionService.Settings.SessionId : _stateSessionId,
                projectUuid = _source?.projectUuid, source = _source, epoch = _epoch, durableSessionId = _durableSessionId,
                properties = properties.ToArray(), recovery = recovery.ToArray(),
                manualRetryRequired = _manualRetryRequired || _privatePlay.Pin != null, pausedForPlay = _pausedForPlay,
                structureVersion = _structureVersion, structureRevision = _structureRevision,
                components = CopyCatalog(Catalog).ToArray(), tombstones = CopyCatalog(Tombstones).ToArray(),
                structureRecovery = StructureRecoveryForSave(),
            });
            SessionState.SetString(StateKey + Path.GetFileName(path), savedJson);
            if (_rejectedCheckpointPath == path) _rejectedCheckpointPath = null;
            var directory = Path.GetDirectoryName(path);
            var library = Path.GetDirectoryName(directory);
            string ownedTemporary = null;
            try
            {
                // A UTF-8 file must fit the same byte budget the cold reader enforces.
                var utf8 = new UTF8Encoding(false);
                if (utf8.GetByteCount(savedJson) > MaximumCheckpointBytes)
                    throw new IOException("Local recovery state exceeds its bounded file budget.");
                if (!SafeDirectory(library, true) || !SafeDirectory(directory, true))
                    throw new IOException("Local recovery directory is redirected.");
                if (File.Exists(path) && (new FileInfo(path).Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Local recovery file is redirected.");
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownedTemporary = temporary;
                    using (var writer = new StreamWriter(stream, utf8)) writer.Write(savedJson);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                persisted = true;
            }
            catch (Exception)
            {
                EditorApplyStatus = "Local recovery is retained for this Editor session; writing the project Library recovery file failed.";
            }
            finally
            {
                // Delete only the file this attempt actually created. A failed
                // cleanup must not mask the original checkpoint failure.
                if (!persisted && ownedTemporary != null)
                    try
                    {
                        if (SafeDirectory(library, false) && SafeDirectory(directory, false) &&
                            File.Exists(ownedTemporary) && (File.GetAttributes(ownedTemporary) & FileAttributes.ReparsePoint) == 0)
                            File.Delete(ownedTemporary);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (System.Security.SecurityException) { }
            }
            return true;
        }
        private static string LocalStatePath()
        {
            var key = (string.IsNullOrEmpty(_stateProjectId) ? TeamForgeConnectionService.Settings.ProjectId : _stateProjectId) + "\n" +
                (string.IsNullOrEmpty(_stateSessionId) ? TeamForgeConnectionService.Settings.SessionId : _stateSessionId);
            using (var sha = SHA256.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", string.Empty);
                return Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "ColliderRecovery-" + hash + ".json");
            }
        }
        private static bool SafeDirectory(string path, bool create)
        {
            var directory = new DirectoryInfo(path);
            if (!directory.Exists && create) directory.Create();
            return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        private static Dictionary<string, TeamForgeColliderProperty> ReadCheckpointRows(string[] values, string sceneId)
        {
            var rows = new Dictionary<string, TeamForgeColliderProperty>(StringComparer.Ordinal);
            foreach (var json in values)
            {
                if (!TeamForgeColliderProperty.TryParseRow(json, out var row, out _) || row.SceneId != sceneId || rows.ContainsKey(row.Key))
                    throw new InvalidOperationException("Invalid local Collider property checkpoint.");
                rows.Add(row.Key, row);
            }
            return rows;
        }
        private static void Restore()
        {
            string path = null;
            try
            {
                path = LocalStatePath();
                var json = SessionState.GetString(StateKey + Path.GetFileName(path), string.Empty);
                var file = new FileInfo(path);
                if (string.IsNullOrEmpty(json) && file.Exists &&
                    SafeDirectory(file.Directory.Parent.FullName, false) && SafeDirectory(file.Directory.FullName, false) &&
                    (file.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        // An unreadable file is not an empty slot. Preserve it
                        // through passive Undo, disconnect and reload callbacks.
                        var expected = stream.Length;
                        if (expected < 1 || expected > MaximumCheckpointBytes)
                            throw new IOException("Invalid local recovery file size.");
                        var bytes = new byte[(int)expected]; var length = 0; int count;
                        while (length < bytes.Length && (count = stream.Read(bytes, length, bytes.Length - length)) > 0) length += count;
                        if (length != expected || stream.Length != expected)
                            throw new IOException("Local recovery file size changed during restore.");
                        json = new UTF8Encoding(false, true).GetString(bytes, 0, length);
                    }
                }
                if (string.IsNullOrEmpty(json)) return;
                // Keep the existing character limit for in-session recovery:
                // a multibyte value can still be available after a failed disk write.
                if (json.Length > 2 * 1024 * 1024) throw new InvalidOperationException("Local recovery state is too large.");
                var saved = JsonUtility.FromJson<SavedState>(json);
                if (saved == null || saved.projectId != TeamForgeConnectionService.Settings.ProjectId ||
                    saved.sessionId != TeamForgeConnectionService.Settings.SessionId) return;
                if (saved.properties == null || saved.recovery == null ||
                    saved.properties.Length > MaximumRecovery || saved.recovery.Length > MaximumRecovery)
                    throw new InvalidOperationException("Incomplete local Collider property checkpoint.");
                // A pending local edit and its confirmed value may share a key,
                // but neither list can contain it twice. Stage both before use.
                var rows = ReadCheckpointRows(saved.properties, saved.sceneId);
                var recovery = ReadCheckpointRows(saved.recovery, saved.sceneId);
                foreach (var pair in rows) Authoritative.Add(pair.Key, pair.Value);
                foreach (var pair in recovery) Recovery.Add(pair.Key, pair.Value);
                _manualRetryRequired = saved.manualRetryRequired; _pausedForPlay = saved.pausedForPlay;
                _stateProjectId = saved.projectId; _stateSessionId = saved.sessionId;
                _sceneId = saved.sceneId; _scenePath = saved.scenePath; _source = saved.source; _epoch = saved.epoch;
                if (!string.IsNullOrEmpty(saved.durableSessionId) && !TeamForgeDurableSessionWire.IsCanonicalUuid(saved.durableSessionId))
                    throw new InvalidOperationException("Invalid durable Session checkpoint identity.");
                _durableSessionId = saved.durableSessionId ?? string.Empty;
                RestoreStructureState(saved);
                Status = "Collider session restored locally — Join Scene to confirm server state. Recovery items are never auto-submitted.";
            }
            catch (Exception)
            {
                // A torn/invalid checkpoint must not leave a valid-looking
                // prefix of its catalog or properties in the live service.
                Authoritative.Clear(); Recovery.Clear(); RowOrder.Clear(); ClearStructureState();
                _source = null; _sceneId = string.Empty; _scenePath = string.Empty; _epoch = string.Empty; _durableSessionId = string.Empty;
                _ready = false; _manualRetryRequired = true;
                _rejectedCheckpointPath = path;
                Status = RestoreFailedStatus;
            }
        }
        private static void SetStatus(string status) { Status = status; RaiseChanged(); }
        private static void RaiseChanged() { Changed?.Invoke(); }
    }
}
