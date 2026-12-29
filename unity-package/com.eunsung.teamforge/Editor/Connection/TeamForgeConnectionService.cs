using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace EunSung.TeamForge
{
    public enum TeamForgeConnectionState
    {
        Disconnected,
        Connecting,
        Handshaking,
        Connected,
        Reconnecting,
        Disconnecting,
        Faulted,
    }

    [InitializeOnLoad]
    public static class TeamForgeConnectionService
    {
        private const int MaximumMainThreadActionsPerUpdate = 256;
        // A teammate who drags 20 objects sends about 200 a second, and an
        // import or a build can take a minute.
        private const int MaximumQueuedMainThreadActions = 16384;

        private static readonly ConcurrentQueue<Action> MainThreadActions = new ConcurrentQueue<Action>();
        private static readonly Dictionary<string, PingProbe> PendingPings = new Dictionary<string, PingProbe>();
        private static readonly TeamForgeWp6ServerChallengeFlow SourceChallenge =
            new TeamForgeWp6ServerChallengeFlow();
        private static readonly IConnectionStrategy ConnectionStrategy = new LegacyServerStrategy();
        private static readonly IRealtimeTransportFactory TransportFactory = new WebSocketTransportFactory();

        private static IRealtimeTransport _transport;
        private static long _maxInboundMessageBytes;
        private static long _maxAssembledMessageBytes;
        private static TeamForgeMessagePartAssembler _messageParts;
        private static int _maxRealtimeBatchItems;
        private static int _realtimeBatchDepth;
        private static int _realtimeBatchEpoch;
        private static readonly List<string> PendingRealtimeBatch = new List<string>();
        private static string _lastHierarchySizeWarning = string.Empty;
        private static int _connectionEpoch;
        private static int _reconnectAttempt;
        // The Host said that it ended. What the tries to reach it again fail with says less.
        private static bool _hostStopped;
        private static bool _connectionDesired;
        private static bool _editorIsShuttingDown;
        private static DateTime _nextReconnectUtc;
        private static DateTime _handshakeDeadlineUtc;
        private static string _helloRequestId = string.Empty;
        private static int _queuedMainThreadActions;
        private static int _mainThreadQueueOverflowed;
        private static bool _resumeAfterAssemblyReloadPending;
        internal static bool WaitingForEditMode { get; private set; }
        // In-memory Host-only route. Never assign this to Settings.ServerAddress:
        // that persisted/advertised URL belongs to signed Guest Invites.
        private static string _ownedHostControlAddress = string.Empty;
        private static string _ownedHostAdvertisedAddress = string.Empty;
        private static string _ownedHostListenHost = string.Empty;
        private static string _ownedHostProjectId = string.Empty;
        private static string _ownedHostSessionId = string.Empty;
        private static string _ownedHostRealtimePath = string.Empty;
        // Explicit Test Lab-only opt-in. Never persisted or carried across assembly reload.
        private static bool _componentPreviewOptInForTestLab;
        private static bool _componentPreviewOffered;
        private static bool _componentPropertyOffered;
        private static bool _componentStructureOffered;
        private static bool _primitiveTemplateOffered;
        private static bool _stockSurfacesOffered;
        private static bool _durableSessionRecoveryOffered;
        private static string _componentPreviewPendingRequestId = string.Empty;
        private static string _componentPreviewPendingSceneId = string.Empty;
        private static DateTime _componentPreviewPendingDeadlineUtc;
        private static long _componentPreviewPendingKnownRevision;
        private static string _componentPreviewPendingKnownFingerprint = string.Empty;
        private static string _componentPreviewCachedSceneId = string.Empty;
        private static long _componentPreviewCachedRevision;
        private static string _componentPreviewCachedFingerprint = string.Empty;
        // These are strictly LOCAL preflight hashes, not server-provided
        // authority. Never reuse a cached remote revision after the saved
        // Scene or .meta has changed under the same Unity Scene GUID.
        private static string _componentPreviewCachedSceneFileSha256 = string.Empty;
        private static string _componentPreviewCachedMetaSha256 = string.Empty;
        private static string _componentPreviewPendingSceneFileSha256 = string.Empty;
        private static string _componentPreviewPendingMetaSha256 = string.Empty;
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _componentPreviewPendingProjectPin;
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _componentPreviewCachedProjectPin;
        // One recently timed-out request can still arrive after another preview starts.
        // Its exact metadata may be ignored; unsolicited/malformed replies remain fatal.
        private static string _componentPreviewExpiredRequestId = string.Empty;
        private static string _componentPreviewExpiredSceneId = string.Empty;
        private static long _componentPreviewExpiredKnownRevision;
        private static string _componentPreviewExpiredKnownFingerprint = string.Empty;

        // A caller can retain its own completed observation without depending on
        // the last RTT displayed by another Ping or a previous connection.
        internal sealed class PingProbe
        {
            private readonly int _epoch;
            private readonly IRealtimeTransport _transport;

            internal string RequestId { get; }
            internal long StartedAtTicks { get; }
            internal double? RoundTripMilliseconds { get; private set; }
            internal bool IsCurrent => State == TeamForgeConnectionState.Connected &&
                                       TeamForgeConnectionService.IsCurrent(_epoch, _transport);

            internal PingProbe(string requestId, int epoch, IRealtimeTransport transport)
            {
                RequestId = requestId;
                StartedAtTicks = Stopwatch.GetTimestamp();
                _epoch = epoch;
                _transport = transport;
            }

            internal void Complete(double milliseconds)
            {
                RoundTripMilliseconds = milliseconds;
            }
        }

        static TeamForgeConnectionService()
        {
            Settings.EnsureDefaults();
            TeamForgeDiagnostics.Configure(Settings.LogLevel);

            EditorApplication.update += Update;
            EditorApplication.quitting += OnEditorQuitting;
            EditorApplication.playModeStateChanged += state =>
                TeamForgeOwnedPlayReturn.OnPlayStateChanged(state, ConnectionId, _connectionEpoch);
            AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;

            TeamForgeConnectionSettings.TakeGuestCodeKeptForReload(Settings.ResumeAfterAssemblyReload);
            if (Settings.ResumeAfterAssemblyReload && ResolvedProfile.Connection.AutoReconnect)
            {
                _resumeAfterAssemblyReloadPending = true;
                Settings.ResumeAfterAssemblyReload = false;
                Settings.SaveSettings();
                EditorApplication.delayCall += ResumeAfterAssemblyReload;
            }
        }

        public static event Action Changed;
        internal static event Action Disconnecting;
        internal static event Action<string, string> PresenceMessageReceived;
        internal static event Action<string, string> TransformMessageReceived;
        internal static event Action<string, string> HierarchyMessageReceived;
        internal static event Action<string, string> ProjectMessageReceived;
        internal static event Action<string, string> ComponentMessageReceived;
        internal static event Action<string, string> AssetMessageReceived;
        internal static event Action<ProtocolErrorMessage> ProtocolErrorReceived;

        public static TeamForgeConnectionSettings Settings => TeamForgeConnectionSettings.instance;
        internal static TeamForgeProfile ResolvedProfile => TeamForgeProfile.ResolveLegacy(Settings);
        public static TeamForgeConnectionState State { get; private set; } = TeamForgeConnectionState.Disconnected;
        public static bool ConnectionDesired => _connectionDesired;
        internal static bool ResumesSoon => _resumeAfterAssemblyReloadPending;
        internal static bool OwnedHostConnectionDesired => _connectionDesired &&
            !string.IsNullOrEmpty(_ownedHostControlAddress);
        public static string CurrentEndpoint { get; private set; } = string.Empty;
        public static string ConnectionId { get; private set; } = string.Empty;
        public static string ServerVersion { get; private set; } = string.Empty;
        public static bool PresenceAvailable { get; private set; }
        public static bool TransformSyncAvailable { get; private set; }
        public static bool HierarchySyncAvailable { get; private set; }
        public static bool ComponentRecoveryPreviewAvailable { get; private set; }
        public static bool ComponentPropertySyncAvailable { get; private set; }
        public static bool ComponentStructureSyncAvailable { get; private set; }
        public static bool PrimitiveTemplateSyncAvailable { get; private set; }
        internal static bool StockSurfacesAvailable { get; private set; }
        internal static bool ExtendedColliderAvailable { get; private set; }
        public static bool DurableSessionRecoveryAvailable { get; private set; }
        public static bool HierarchyRenameRecoveryAvailable { get; private set; }
        public static bool HierarchyReparentRecoveryAvailable { get; private set; }
        public static bool HierarchySiblingRecoveryAvailable { get; private set; }
        public static bool HierarchyActiveStateAvailable { get; private set; }
        public static bool HierarchyObjectSettingsAvailable { get; private set; }
        // A UI object's layout travels beside its Transform (#1143).
        public static bool RectTransformLayoutAvailable { get; private set; }
        // A new UI object with only a RectTransform is shared on creation (#1143).
        public static bool RectTransformCreateAvailable { get; private set; }
        // A new Light from Unity's Light menu is shared with its values (#1143).
        public static bool LightCreateAvailable { get; private set; }
        // Changes to such a Light's values are shared too (#1143).
        public static bool LightEditAvailable { get; private set; }
        // A new Camera from Unity's Camera menu, and changes to a shared
        // Camera's values, are shared (#1143).
        public static bool CameraAvailable { get; private set; }
        // Which Material assets a shared object's Renderer uses is shared (#1143).
        public static bool RendererMaterialsAvailable { get; private set; }
        // A Rigidbody or Audio Source someone adds to a shared object is shared (#1143).
        public static bool RigidbodyAvailable { get; private set; }
        public static bool AudioSourceAvailable { get; private set; }
        // Changed Inspector values of any other Component are shared (#1143).
        public static bool ComponentEditsAvailable { get; private set; }
        // A Prefab instance placed from the shared Project is shared (#1143).
        public static bool PrefabInstanceCreateAvailable { get; private set; }
        internal static bool PrefabSourceOrderAvailable { get; private set; }
        internal static bool PrefabChildScaleAvailable { get; private set; }
        internal static bool PrefabChildActiveAvailable { get; private set; }
        internal static bool PrefabOverridesAvailable { get; private set; }
        internal static bool AssetEditsAvailable { get; private set; }
        internal static bool AssetFilesAvailable { get; private set; }
        internal static bool AssetMediaAvailable { get; private set; }
        internal static bool AssetScriptsAvailable { get; private set; }
        internal static bool AssetMovesAvailable { get; private set; }
        internal static bool AssetDeletesAvailable { get; private set; }
        internal static bool AssetPackagesAvailable { get; private set; }
        internal static long MaxAssetMediaFileBytes { get; private set; }
        internal static int MaxAssetMediaChunkBytes { get; private set; }
        // A Hierarchy larger than one message travels in parts (#1143).
        public static bool MessagePartsAvailable { get; private set; }
        // Many objects' lock and Transform messages share frames (#1143).
        public static bool RealtimeBatchAvailable { get; private set; }
        // The server's lock limit for this connection; 0 when not advertised.
        internal static int MaxLocksPerConnection { get; private set; }
        // 0 from an older server: pace by the Editor's own conservative budget.
        internal static int RealtimeBatchItemsPerRateUnit { get; private set; }
        // Several new objects, or the same change of several, can be sent at once, without waiting for each answer.
        internal static bool HierarchyBatchesAvailable { get; private set; }
        internal static int ServerRateLimitPerSecond { get; private set; }
        public static string AuthorityEpoch { get; private set; } = string.Empty;
        public static string DurableSessionId { get; private set; } = string.Empty;

        // Where work from without a connection belongs. The Host can have another address the next time.
        internal static string SessionIdentity =>
            Settings.ServerAddress + "\n" + Settings.ProjectId + "\n" + Settings.SessionId + "\n" + DurableSessionId;

        internal static bool IsSameSession(string one, string other)
        {
            if (one == other) return true;
            var (before, now) = (one.Split('\n'), other.Split('\n'));
            return before.Length == 4 && now.Length == 4 && before[1] == now[1] && before[2] == now[2] &&
                (before[0] == now[0] || (before[3].Length != 0 && before[3] == now[3]));
        }
        internal static string RequiredComponentStructureSceneId { get; private set; } = string.Empty;
        internal static string RequiredComponentSceneId { get; private set; } = string.Empty;
        // M1-M3 are on by default; the Collider Collaboration window can turn
        // them off for this Editor session.
        public static bool ComponentPropertySyncOptIn => SessionState.GetBool("EunSung.TeamForge.ColliderSync.Enabled.v1", true);
        public static bool ComponentStructureSyncOptIn => SessionState.GetBool("EunSung.TeamForge.ColliderStructureSync.Enabled.v1", true);
        public static bool PrimitiveTemplateSyncOptIn => SessionState.GetBool("EunSung.TeamForge.PrimitiveTemplateSync.Enabled.v1", true);

        // The capabilities this Editor offers in Hello, and the ones its owned
        // Host Coordinator must enable: a Coordinator that requires shared
        // primitives refuses an Editor that cannot offer them. A Project whose
        // custom render pipeline defines no default 3D material therefore omits
        // primitives instead of failing every connection.
        internal static void ResolveComponentOffers(out bool property, out bool structure, out bool primitive)
        {
            property = ComponentPropertySyncOptIn;
            structure = property && ComponentStructureSyncOptIn;
            primitive = structure && PrimitiveTemplateSyncOptIn && TeamForgePrimitiveTemplateRuntime.SupportsRenderPipeline;
        }
        public static bool ComponentRecoveryPreviewOptInForTestLab => _componentPreviewOptInForTestLab;
        public static string ComponentSourceChallengeStatus => SourceChallenge.Status;
        public static string ComponentRecoveryPreviewStatus { get; private set; } =
            "OFF — WP6 read-only recovery preview not requested.";
        public static bool ProjectTransferAvailable { get; private set; }
        public static string LastError { get; private set; } = string.Empty;
        public static double? LastRoundTripMilliseconds { get; private set; }
        public static long MessagesSent { get; private set; }
        public static long MessagesReceived { get; private set; }
        public static int ReconnectAttempt => _reconnectAttempt;

        public static double SecondsUntilReconnect
        {
            get
            {
                if (State != TeamForgeConnectionState.Reconnecting)
                {
                    return 0;
                }

                return Math.Max(0, (_nextReconnectUtc - DateTime.UtcNow).TotalSeconds);
            }
        }

        internal static bool TryUseOwnedHostControlAddress(
            string verifiedAdvertisedAddress, string verifiedListenHost, out string error)
        {
            Settings.EnsureDefaults();
            if (_editorIsShuttingDown || _connectionDesired ||
                (State != TeamForgeConnectionState.Disconnected &&
                 State != TeamForgeConnectionState.Faulted))
            {
                error = "Disconnect the current Unity collaboration before starting an owned Host.";
                return false;
            }
            if (!string.Equals(Settings.ServerAddress, verifiedAdvertisedAddress, StringComparison.Ordinal) ||
                !string.Equals(Settings.CoordinatorListenHost, verifiedListenHost, StringComparison.Ordinal))
            {
                error = "The owned Host network identity changed after Coordinator startup. Review and restart Host.";
                return false;
            }
            if (!TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    verifiedAdvertisedAddress, verifiedListenHost,
                    Settings.EffectiveAuthenticationToken, out error) ||
                !TeamForgeHostEndpointPolicy.TryBuildOwnedHostControlAddress(
                    verifiedAdvertisedAddress, verifiedListenHost,
                    out var localAddress, out error))
            {
                return false;
            }

            _ownedHostControlAddress = localAddress;
            _ownedHostAdvertisedAddress = verifiedAdvertisedAddress;
            _ownedHostListenHost = verifiedListenHost;
            _ownedHostProjectId = Settings.ProjectId;
            _ownedHostSessionId = Settings.SessionId;
            _ownedHostRealtimePath = Settings.RealtimePath;
            error = string.Empty;
            return true;
        }

        internal static void ClearOwnedHostControlAddress()
        {
            _ownedHostControlAddress = string.Empty;
            _ownedHostAdvertisedAddress = string.Empty;
            _ownedHostListenHost = string.Empty;
            _ownedHostProjectId = string.Empty;
            _ownedHostSessionId = string.Empty;
            _ownedHostRealtimePath = string.Empty;
        }

        public static void Connect() => StartConnection(retainedHost: false);

        private static void StartConnection(bool retainedHost)
        {
            if (_editorIsShuttingDown ||
                State == TeamForgeConnectionState.Connecting ||
                State == TeamForgeConnectionState.Handshaking ||
                State == TeamForgeConnectionState.Connected ||
                State == TeamForgeConnectionState.Disconnecting)
            {
                return;
            }

            Settings.SaveSettings();
            ClearPendingReloadResume();
            TeamForgeDiagnostics.Configure(Settings.LogLevel);

            if (!TryValidateSettings(out _, out var error))
            {
                _connectionDesired = false;
                LastError = error;
                SetState(TeamForgeConnectionState.Faulted);
                TeamForgeDiagnostics.Error(error);
                return;
            }
            if (!retainedHost && Settings.LacksRetiredGuestCode)
            {
                _connectionDesired = false;
                LastError = TeamForgeQuickStartUtility.AccessCodeRetired;
                SetState(TeamForgeConnectionState.Faulted);
                TeamForgeDiagnostics.Warning(TeamForgeQuickStartUtility.FriendlyConnectionError(LastError));
                return;
            }

            _connectionDesired = true;
            // A retained Host is already running. This is its automatic Editor
            // rejoin, including when Play starts while the socket is opening.
            _reconnectAttempt = retainedHost ? 1 : 0;
            _hostStopped = false;
            LastError = string.Empty;
            LastRoundTripMilliseconds = null;
            if (retainedHost && PrimitiveOfferRequiresEditMode())
            {
                // Reuse the ordinary retry gate; keep the verified local route
                // and record the intent if another domain reload intervenes.
                _nextReconnectUtc = DateTime.MinValue;
                SetState(TeamForgeConnectionState.Reconnecting);
                return;
            }
            BeginConnect(retainedHost);
        }

        internal static void ReportJoinRefused(string detail)
        {
            if (_connectionDesired || State != TeamForgeConnectionState.Disconnected && State != TeamForgeConnectionState.Faulted) return;
            LastError = detail;
            RaiseChanged();
        }

        public static void Disconnect()
        {
            TeamForgeOwnedPlayReturn.Clear();
            if (DurableSessionRecoveryAvailable) TeamForgeHierarchyIdentityRegistry.PreserveIdentitiesUntilReconnect();
            if (State == TeamForgeConnectionState.Connected && _transport != null)
            {
                try
                {
                    Disconnecting?.Invoke();
                }
                catch (Exception exception)
                {
                    TeamForgeDiagnostics.Error($"Disconnect preflight failed: {exception.Message}");
                }
            }

            _connectionDesired = false;
            // Nothing rejoins by itself after this.
            if (_hostStopped) LastError = string.Empty;
            _hostStopped = false;
            ClearOwnedHostControlAddress();
            // Disconnect is an explicit session end: retire both memory-only Guest paths,
            // not only a Test Lab override, and leave the persisted manual code intact.
            if (TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop())
            {
                TeamForgeDiagnostics.Info(
                    "Disconnect retired the transient Guest access code issued for this session.");
            }
            Settings.ResumeAfterAssemblyReload = false;
            ClearPendingReloadResume();
            Settings.SaveSettings();
            PendingPings.Clear();
            _helloRequestId = string.Empty;
            PresenceAvailable = false;
            TransformSyncAvailable = false;
            HierarchySyncAvailable = false;
            ResetComponentRecoveryPreviewState();
            ProjectTransferAvailable = false;

            var transport = _transport;
            _transport = null;
            var disconnectEpoch = ++_connectionEpoch;

            if (transport == null)
            {
                ConnectionId = string.Empty;
                SetState(TeamForgeConnectionState.Disconnected);
                return;
            }

            SetState(TeamForgeConnectionState.Disconnecting);
            _ = FinishDisconnectAsync(transport, disconnectEpoch);
        }

        public static bool Ping()
        {
            return TryPing(out _);
        }

        internal static bool TryPing(out PingProbe probe)
        {
            probe = null;
            if (State != TeamForgeConnectionState.Connected || _transport == null)
            {
                return false;
            }

            if (PendingPings.Count >= 16)
            {
                PendingPings.Clear();
                TeamForgeDiagnostics.Warning("Pending Ping table was reset after reaching its safety limit.");
            }

            var requestId = Guid.NewGuid().ToString("N");
            probe = new PingProbe(requestId, _connectionEpoch, _transport);
            PendingPings[requestId] = probe;
            var ping = new PingMessage
            {
                type = "ping",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                clientTimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };

            SendMessage(ping, _connectionEpoch, "Ping");
            return true;
        }

        private static void BeginConnect(bool isReconnect)
        {
            if (!_connectionDesired || _editorIsShuttingDown)
            {
                return;
            }

            if (!TryValidateSettings(out var attempts, out var error))
            {
                _connectionDesired = false;
                LastError = error;
                SetState(TeamForgeConnectionState.Faulted);
                TeamForgeDiagnostics.Error(error);
                return;
            }

            _transport?.Dispose();
            var attempt = attempts[0];
            var transport = TransportFactory.Create(attempt);
            var epoch = ++_connectionEpoch;
            TeamForgeOwnedPlayReturn.StartSocket(epoch);
            _transport = transport;
            CurrentEndpoint = attempt.Endpoint.ToString();
            ConnectionId = string.Empty;
            ServerVersion = string.Empty;
            PresenceAvailable = false;
            TransformSyncAvailable = false;
            HierarchySyncAvailable = false;
            ResetComponentRecoveryPreviewState();
            ProjectTransferAvailable = false;

            transport.Connected += () => Enqueue(() => OnTransportConnected(epoch, transport));
            transport.TextReceived += text => Enqueue(() => OnTextReceived(epoch, transport, text));
            transport.Closed += reason => Enqueue(() => OnTransportClosed(epoch, transport, reason));
            transport.Faulted += exception => Enqueue(() => OnTransportFaulted(epoch, transport, exception));

            // Reconnecting means "waiting for the backoff timer". Once an actual socket
            // attempt starts, move to Connecting so Update cannot start overlapping attempts.
            SetState(TeamForgeConnectionState.Connecting);
            TeamForgeDiagnostics.Info(
                isReconnect
                    ? $"Starting reconnect attempt {_reconnectAttempt} to {CurrentEndpoint}."
                    : $"Connecting to {CurrentEndpoint}.");
            _ = ConnectTransportAsync(transport, epoch);
        }

        private static async Task ConnectTransportAsync(IRealtimeTransport transport, int epoch)
        {
            var connectionTimeoutSeconds = ResolvedProfile.Connection.ConnectionTimeoutSeconds;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(connectionTimeoutSeconds)))
            {
                try
                {
                    await transport.ConnectAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    Enqueue(() =>
                        OnConnectAttemptFailed(
                            epoch,
                            transport,
                            $"Connection timed out after {connectionTimeoutSeconds} seconds."));
                }
                catch (Exception exception)
                {
                    Enqueue(() => OnConnectAttemptFailed(epoch, transport, TeamForgeQuickStartUtility.ConnectFailureOf(exception)));
                }
            }
        }

        private static void OnTransportConnected(int epoch, IRealtimeTransport transport)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            SetState(TeamForgeConnectionState.Handshaking);
            _handshakeDeadlineUtc = DateTime.UtcNow.AddSeconds(
                ResolvedProfile.Connection.ConnectionTimeoutSeconds);
            _helloRequestId = Guid.NewGuid().ToString("N");

            _durableSessionRecoveryOffered = true;
            _componentPreviewOffered = _componentPreviewOptInForTestLab;
            ResolveComponentOffers(out _componentPropertyOffered, out _componentStructureOffered,
                out _primitiveTemplateOffered);
            if (_primitiveTemplateOffered && !TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out var primitiveError))
            {
                // An automatic socket can finish opening after Play starts.
                // Keep its normal retry policy, but never downgrade Hello or
                // turn an explicit Connect into a deferred request.
                var retryAfterPlay = _reconnectAttempt > 0 && EditorApplication.isPlayingOrWillChangePlaymode;
                HandleConnectionLoss(epoch, transport, primitiveError, retryAfterPlay);
                return;
            }
            _stockSurfacesOffered = _primitiveTemplateOffered && TeamForgeStockSurface.SupportsPipeline;
            HelloMessage hello = _primitiveTemplateOffered
                ? new PrimitiveTemplateHelloMessage { supportsComponentRecoveryPreview = _componentPreviewOffered,
                    supportsStockSurfaces = _stockSurfacesOffered }
                : _componentPropertyOffered
                ? new ComponentPropertyHelloMessage { supportsComponentRecoveryPreview = _componentPreviewOffered,
                    supportsComponentStructureSync = _componentStructureOffered }
                : _componentPreviewOffered ? new ComponentRecoveryPreviewHelloMessage() : new HelloMessage();
            hello.type = "hello";
            hello.protocolVersion = TeamForgeProtocol.Version;
            hello.requestId = _helloRequestId;
            hello.userName = Settings.UserName.Trim();
            hello.projectId = Settings.ProjectId.Trim();
            hello.sessionId = Settings.SessionId.Trim();
            hello.supportsPresence = true;
            hello.supportsTransformSync = true;
            hello.supportsHierarchySync = true;
            hello.supportsProjectTransfer = true;
            hello.userId = Settings.UserId.Trim();
            hello.userColor = Settings.UserColorHtml.Trim().ToUpperInvariant();

            TeamForgeDiagnostics.Trace("WebSocket open; sending protocol Hello.");
            SendMessage(hello, epoch, "Hello");
        }

        private static void OnTextReceived(int epoch, IRealtimeTransport transport, string text)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            MessagesReceived += 1;
            DispatchReceivedText(epoch, transport, text);
        }

        private static void DispatchReceivedText(int epoch, IRealtimeTransport transport, string text)
        {
            if (!TeamForgeProtocol.TryReadEnvelope(text, out var envelope, out var error))
            {
                HandleConnectionLoss(epoch, transport, error, false);
                return;
            }

            try
            {
                switch (envelope.type)
                {
                    case "hello_ack":
                        HandleHelloAck(epoch, transport, text);
                        break;
                    case TeamForgeMessageParts.PartType:
                        // The joined message raises Changed when it is handled.
                        HandleMessagePart(epoch, transport, text);
                        return;
                    case "pong":
                        HandlePong(text);
                        break;
                    case "component_recovery_preview":
                        HandleComponentRecoveryPreview(epoch, transport, text);
                        break;
                    case "component_source_challenge":
                        HandleComponentSourceChallengeIssued(epoch, transport, text);
                        break;
                    case "component_source_challenge_echo_result":
                        HandleComponentSourceChallengeEchoed(epoch, transport, text);
                        break;
                    case "component_scene_required":
                        HandleComponentSceneRequired(epoch, transport, text);
                        break;
                    case "component_topology_changed":
                    case "component_snapshot":
                    case "component_structure_applied":
                    case "component_property_applied":
                    case "component_property_rejected":
                    case "component_apply_report_ack":
                        if (State != TeamForgeConnectionState.Connected || !ComponentPropertySyncAvailable ||
                            (envelope.type == "component_structure_applied" && !ComponentStructureSyncAvailable) ||
                            (envelope.type == "component_topology_changed" && (!PrimitiveTemplateSyncAvailable || !ComponentStructureSyncAvailable)))
                        {
                            HandleConnectionLoss(epoch, transport,
                                "Server sent Collider data before capability negotiation.", false);
                            return;
                        }
                        if (HoldForAssets(envelope.type, text)) break;
                        ComponentMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "presence_snapshot":
                    case "user_joined":
                    case "presence_updated":
                    case "user_left":
                        if (State != TeamForgeConnectionState.Connected || !PresenceAvailable)
                        {
                            HandleConnectionLoss(
                                epoch,
                                transport,
                                "Server sent Presence data before the capability was negotiated.",
                                false);
                            return;
                        }
                        PresenceMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "transform_snapshot":
                    case "transform_applied":
                    case "lock_granted":
                    case "lock_denied":
                    case "lock_state_changed":
                    case "lock_released":
                        if (State != TeamForgeConnectionState.Connected || !TransformSyncAvailable)
                        {
                            HandleConnectionLoss(
                                epoch,
                                transport,
                                "Server sent Transform data before the capability was negotiated.",
                                false);
                            return;
                        }
                        if (HoldForAssets(envelope.type, text)) break;
                        TransformMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "hierarchy_snapshot":
                    case "hierarchy_seed_accepted":
                    case "hierarchy_applied":
                    case "hierarchy_conflict":
                        if (State != TeamForgeConnectionState.Connected || !HierarchySyncAvailable)
                        {
                            HandleConnectionLoss(
                                epoch,
                                transport,
                                "Server sent Hierarchy data before the capability was negotiated.",
                                false);
                            return;
                        }
                        if (HoldForAssets(envelope.type, text)) break;
                        HierarchyMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "asset_files_snapshot":
                    case "asset_file_applied":
                    case "asset_moves_snapshot":
                    case "asset_moves_applied":
                    case "asset_deletes_snapshot":
                    case "asset_deletes_applied":
                    case "asset_packages_snapshot":
                    case "asset_packages_applied":
                    case "asset_media_snapshot":
                    case "asset_media_applied":
                    case "asset_media_wanted":
                    case "asset_media_chunk":
                    case "asset_edits_snapshot":
                    case "asset_edit_applied":
                        if (State != TeamForgeConnectionState.Connected || !AssetEditsAvailable)
                        {
                            HandleConnectionLoss(epoch, transport, "Server sent asset values before the capability was negotiated.", false);
                            return;
                        }
                        AssetMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "project_registry_snapshot":
                    case "project_peer_joined":
                    case "project_peer_updated":
                    case "project_peer_left":
                    case "project_baseline_changed":
                    case "project_sync_required":
                        if (State != TeamForgeConnectionState.Connected || !ProjectTransferAvailable)
                        {
                            HandleConnectionLoss(
                                epoch,
                                transport,
                                "Server sent Project Coordinator data before the capability was negotiated.",
                                false);
                            return;
                        }
                        ProjectMessageReceived?.Invoke(envelope.type, text);
                        break;
                    case "error":
                        HandleProtocolError(epoch, transport, text);
                        break;
                    default:
                        TeamForgeDiagnostics.Warning($"Ignored unsupported server message type '{envelope.type}'.");
                        break;
                }
            }
            catch (Exception exception)
            {
                HandleConnectionLoss(
                    epoch,
                    transport,
                    $"Server message could not be decoded safely: {exception.Message}",
                    false);
                return;
            }

            RaiseChanged();
        }

        // A Hierarchy or Transform snapshot larger than one message arrives as
        // parts and is handled once whole, exactly as if it had come in one
        // frame (#1143).
        private static void HandleMessagePart(int epoch, IRealtimeTransport transport, string text)
        {
            if (State != TeamForgeConnectionState.Connected || !MessagePartsAvailable || _messageParts == null)
            {
                HandleConnectionLoss(epoch, transport,
                    "Server sent a message in parts before the capability was negotiated.", false);
                return;
            }
            if (!_messageParts.TryAccept(TeamForgeProtocol.Deserialize<MessagePartMessage>(text), out var complete, out var error))
            {
                HandleConnectionLoss(epoch, transport, error, false);
                return;
            }
            if (complete == null) return;
            if (!TeamForgeProtocol.TryReadEnvelope(complete, out var envelope, out error) ||
                (envelope.type != "hierarchy_snapshot" && envelope.type != "transform_snapshot"))
            {
                HandleConnectionLoss(epoch, transport, string.IsNullOrEmpty(error)
                    ? $"Server sent '{envelope?.type}' in parts; only a Hierarchy or Transform snapshot may arrive that way."
                    : error, false);
                return;
            }
            DispatchReceivedText(epoch, transport, complete);
        }

        private static void HandleHelloAck(int epoch, IRealtimeTransport transport, string text)
        {
            var acknowledgement = TeamForgeProtocol.Deserialize<HelloAckMessage>(text);
            if (State != TeamForgeConnectionState.Handshaking ||
                acknowledgement == null ||
                acknowledgement.requestId != _helloRequestId ||
                string.IsNullOrWhiteSpace(acknowledgement.connectionId) ||
                acknowledgement.connectionId.Length > 128 ||
                (acknowledgement.serverVersion?.Length ?? 0) > 64 ||
                ((acknowledgement.presenceEnabled || acknowledgement.projectTransferEnabled) &&
                 acknowledgement.userId != Settings.UserId.Trim()) ||
                (acknowledgement.durableSessionRecoveryEnabled &&
                 (!_durableSessionRecoveryOffered || !TeamForgeDurableSessionWire.IsCanonicalUuid(acknowledgement.authorityEpoch) ||
                  !TeamForgeDurableSessionWire.IsCanonicalUuid(acknowledgement.durableSessionId))) ||
                (!acknowledgement.durableSessionRecoveryEnabled &&
                 (!string.IsNullOrEmpty(acknowledgement.authorityEpoch) || !string.IsNullOrEmpty(acknowledgement.durableSessionId))) ||
                ((acknowledgement.hierarchyRenameRecoveryEnabled || acknowledgement.hierarchyReparentRecoveryEnabled ||
                  acknowledgement.hierarchySiblingRecoveryEnabled) &&
                 (!acknowledgement.durableSessionRecoveryEnabled || !acknowledgement.hierarchySyncEnabled || !acknowledgement.projectTransferEnabled)) ||
                (acknowledgement.hierarchyActiveStateEnabled && !acknowledgement.hierarchySyncEnabled) ||
                (acknowledgement.hierarchyObjectSettingsEnabled && !acknowledgement.hierarchySyncEnabled) ||
                (acknowledgement.rectTransformLayoutEnabled && !acknowledgement.transformSyncEnabled) ||
                (acknowledgement.prefabSourceOrderEnabled && !acknowledgement.prefabInstanceCreateEnabled) ||
                (acknowledgement.prefabChildScaleEnabled && !acknowledgement.prefabSourceOrderEnabled) ||
                (acknowledgement.prefabChildActiveEnabled && (!acknowledgement.prefabChildScaleEnabled || !acknowledgement.hierarchyActiveStateEnabled)) ||
                (acknowledgement.prefabOverridesEnabled && !acknowledgement.prefabChildActiveEnabled) ||
                (acknowledgement.rectTransformCreateEnabled &&
                 (!acknowledgement.rectTransformLayoutEnabled || !acknowledgement.hierarchySyncEnabled)) ||
                (acknowledgement.lightCreateEnabled && !acknowledgement.hierarchySyncEnabled) ||
                (acknowledgement.lightEditEnabled && !acknowledgement.lightCreateEnabled) ||
                (acknowledgement.cameraEnabled && !acknowledgement.hierarchySyncEnabled) ||
                ((acknowledgement.rendererMaterialsEnabled || acknowledgement.rigidbodyEnabled ||
                  acknowledgement.audioSourceEnabled || acknowledgement.anyComponentEnabled) &&
                 !acknowledgement.hierarchySyncEnabled) ||
                (acknowledgement.prefabInstanceCreateEnabled &&
                 (!acknowledgement.rectTransformLayoutEnabled || !acknowledgement.hierarchySyncEnabled)) ||
                (acknowledgement.transformSyncEnabled && !acknowledgement.presenceEnabled) ||
                (acknowledgement.hierarchySyncEnabled &&
                 (!acknowledgement.presenceEnabled || !acknowledgement.transformSyncEnabled)) ||
                (acknowledgement.componentPropertySyncEnabled &&
                 (!_componentPropertyOffered || !acknowledgement.hierarchySyncEnabled ||
                  !acknowledgement.projectTransferEnabled)) ||
                (!string.IsNullOrEmpty(acknowledgement.componentPropertySceneId) &&
                 (!acknowledgement.componentPropertySyncEnabled ||
                  !TeamForgeWp6ComponentIdentity.IsSceneGuid(acknowledgement.componentPropertySceneId))) ||
                (acknowledgement.extendedColliderEnabled &&
                 (!_componentPropertyOffered || !acknowledgement.componentPropertySyncEnabled)) ||
                (acknowledgement.stockSurfacesEnabled && (!_stockSurfacesOffered ||
                    !acknowledgement.primitiveTemplateSyncEnabled || !TeamForgeStockSurface.SupportsPipeline)) ||
                (acknowledgement.primitiveTemplateSyncEnabled &&
                 (!_primitiveTemplateOffered || !acknowledgement.componentStructureSyncEnabled || !acknowledgement.componentPropertySyncEnabled || !acknowledgement.hierarchySyncEnabled)) ||
                (acknowledgement.componentStructureSyncEnabled &&
                 (!_componentStructureOffered || !acknowledgement.componentPropertySyncEnabled)) ||
                (!string.IsNullOrEmpty(acknowledgement.componentStructureSceneId) &&
                 (!TeamForgeWp6ComponentIdentity.IsSceneGuid(acknowledgement.componentStructureSceneId) ||
                  acknowledgement.componentStructureSceneId != acknowledgement.componentPropertySceneId)) ||
                (acknowledgement.componentRecoveryPreviewEnabled &&
                 (!_componentPreviewOffered || !acknowledgement.hierarchySyncEnabled)) ||
                acknowledgement.maxInboundMessageBytes < 0 ||
                (acknowledgement.messagePartsEnabled &&
                 (!acknowledgement.hierarchySyncEnabled || acknowledgement.maxAssembledMessageBytes < 16 * 1024 ||
                  acknowledgement.maxAssembledMessageBytes > TeamForgeMessageParts.MaximumAssembledBytes)) ||
                (!acknowledgement.messagePartsEnabled && acknowledgement.maxAssembledMessageBytes != 0) ||
                (acknowledgement.realtimeBatchEnabled && !acknowledgement.transformSyncEnabled) ||
                !TeamForgeRealtimeBatch.IsValidAdvertisement(acknowledgement.realtimeBatchEnabled,
                    acknowledgement.maxRealtimeBatchItems, acknowledgement.maxLocksPerConnection) ||
                !TeamForgeRealtimeBatch.IsValidPacing(acknowledgement.realtimeBatchEnabled,
                    acknowledgement.realtimeBatchItemsPerRateUnit, acknowledgement.rateLimitPerSecond,
                    acknowledgement.maxRealtimeBatchItems))
            {
                HandleConnectionLoss(epoch, transport, "Invalid or uncorrelated Hello acknowledgement.", false);
                return;
            }

            TeamForgeHierarchyIdentityRegistry.AllowIdentityBinding();
            DurableSessionRecoveryAvailable = _durableSessionRecoveryOffered && acknowledgement.durableSessionRecoveryEnabled;
            HierarchyRenameRecoveryAvailable = DurableSessionRecoveryAvailable && acknowledgement.hierarchyRenameRecoveryEnabled;
            HierarchyReparentRecoveryAvailable = DurableSessionRecoveryAvailable && acknowledgement.hierarchyReparentRecoveryEnabled;
            HierarchySiblingRecoveryAvailable = DurableSessionRecoveryAvailable && acknowledgement.hierarchySiblingRecoveryEnabled;
            HierarchyActiveStateAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.hierarchyActiveStateEnabled;
            HierarchyObjectSettingsAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.hierarchyObjectSettingsEnabled;
            AuthorityEpoch = DurableSessionRecoveryAvailable ? acknowledgement.authorityEpoch : string.Empty;
            DurableSessionId = DurableSessionRecoveryAvailable ? acknowledgement.durableSessionId : string.Empty;
            TeamForgeColliderSyncService.ObserveDurableAuthority(AuthorityEpoch, DurableSessionId);
            ConnectionId = acknowledgement.connectionId;
            TeamForgeOwnedPlayReturn.ObserveHello(epoch, ConnectionId);
            ServerVersion = acknowledgement.serverVersion ?? string.Empty;
            PresenceAvailable = acknowledgement.presenceEnabled;
            TransformSyncAvailable = acknowledgement.transformSyncEnabled;
            HierarchySyncAvailable = acknowledgement.hierarchySyncEnabled;
            MessagePartsAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.messagePartsEnabled;
            _maxInboundMessageBytes = acknowledgement.maxInboundMessageBytes;
            _maxAssembledMessageBytes = MessagePartsAvailable ? acknowledgement.maxAssembledMessageBytes : 0;
            _messageParts = MessagePartsAvailable ? new TeamForgeMessagePartAssembler(_maxAssembledMessageBytes) : null;
            RealtimeBatchAvailable = acknowledgement.transformSyncEnabled && acknowledgement.realtimeBatchEnabled;
            HierarchyBatchesAvailable = RealtimeBatchAvailable && acknowledgement.hierarchySyncEnabled && acknowledgement.realtimeBatchHierarchy;
            RectTransformLayoutAvailable = acknowledgement.transformSyncEnabled && acknowledgement.rectTransformLayoutEnabled;
            RectTransformCreateAvailable = RectTransformLayoutAvailable && acknowledgement.hierarchySyncEnabled &&
                acknowledgement.rectTransformCreateEnabled;
            LightCreateAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.lightCreateEnabled;
            LightEditAvailable = LightCreateAvailable && acknowledgement.lightEditEnabled;
            CameraAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.cameraEnabled;
            RendererMaterialsAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.rendererMaterialsEnabled;
            RigidbodyAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.rigidbodyEnabled;
            AudioSourceAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.audioSourceEnabled;
            ComponentEditsAvailable = acknowledgement.hierarchySyncEnabled && acknowledgement.anyComponentEnabled;
            PrefabInstanceCreateAvailable = RectTransformLayoutAvailable && acknowledgement.hierarchySyncEnabled &&
                acknowledgement.prefabInstanceCreateEnabled;
            PrefabSourceOrderAvailable = PrefabInstanceCreateAvailable && acknowledgement.prefabSourceOrderEnabled;
            PrefabChildScaleAvailable = PrefabSourceOrderAvailable && acknowledgement.prefabChildScaleEnabled;
            PrefabChildActiveAvailable = PrefabChildScaleAvailable && HierarchyActiveStateAvailable && acknowledgement.prefabChildActiveEnabled;
            PrefabOverridesAvailable = PrefabChildActiveAvailable && acknowledgement.prefabOverridesEnabled;
            AssetEditsAvailable = acknowledgement.assetEditsEnabled;
            AssetFilesAvailable = AssetEditsAvailable && acknowledgement.assetFilesEnabled;
            AssetMediaAvailable = AssetFilesAvailable && acknowledgement.assetMediaEnabled && acknowledgement.maxAssetMediaChunkBytes > 0;
            AssetScriptsAvailable = AssetMediaAvailable && acknowledgement.assetScriptsEnabled;
            AssetMovesAvailable = AssetFilesAvailable && acknowledgement.assetMovesEnabled;
            AssetDeletesAvailable = AssetFilesAvailable && acknowledgement.assetDeletesEnabled;
            AssetPackagesAvailable = AssetFilesAvailable && acknowledgement.assetPackagesEnabled;
            MaxAssetMediaFileBytes = AssetMediaAvailable ? acknowledgement.maxAssetMediaFileBytes : 0;
            MaxAssetMediaChunkBytes = AssetMediaAvailable ? acknowledgement.maxAssetMediaChunkBytes : 0;
            _maxRealtimeBatchItems = RealtimeBatchAvailable ? acknowledgement.maxRealtimeBatchItems : 0;
            MaxLocksPerConnection = RealtimeBatchAvailable ? acknowledgement.maxLocksPerConnection : 0;
            RealtimeBatchItemsPerRateUnit = RealtimeBatchAvailable ? acknowledgement.realtimeBatchItemsPerRateUnit : 0;
            ServerRateLimitPerSecond = RealtimeBatchAvailable ? acknowledgement.rateLimitPerSecond : 0;
            ComponentPropertySyncAvailable = _componentPropertyOffered && acknowledgement.componentPropertySyncEnabled;
            ComponentStructureSyncAvailable = _componentStructureOffered && acknowledgement.componentStructureSyncEnabled;
            PrimitiveTemplateSyncAvailable = _primitiveTemplateOffered && acknowledgement.primitiveTemplateSyncEnabled;
            StockSurfacesAvailable = PrimitiveTemplateSyncAvailable && acknowledgement.stockSurfacesEnabled;
            ExtendedColliderAvailable = ComponentPropertySyncAvailable && acknowledgement.extendedColliderEnabled;
            RequiredComponentStructureSceneId = acknowledgement.componentStructureSceneId ?? string.Empty;
            // Pin the requirement before Connected observers can auto-acquire a lock.
            RequiredComponentSceneId = acknowledgement.componentPropertySceneId ?? string.Empty;
            ComponentRecoveryPreviewAvailable = _componentPreviewOffered &&
                acknowledgement.componentRecoveryPreviewEnabled;
            ComponentRecoveryPreviewStatus = ComponentRecoveryPreviewAvailable
                ? "NEGOTIATED — read-only preview enabled; no Inspector edits or Unity Scene changes."
                : _componentPreviewOffered
                    ? "DENIED — server did not enable the experimental recovery preview."
                    : "OFF — WP6 read-only recovery preview not requested.";
            ProjectTransferAvailable = acknowledgement.projectTransferEnabled;
            _helloRequestId = string.Empty;
            _reconnectAttempt = 0;
            _hostStopped = false;
            LastError = string.Empty;
            TeamForgeColliderSyncService.CaptureRetainedStructureSource();
            SetState(TeamForgeConnectionState.Connected);
            TeamForgeDiagnostics.Info($"Connected. Server {ServerVersion}, connection {ConnectionId}.");
            if (!PresenceAvailable)
            {
                TeamForgeDiagnostics.Warning("The connected server did not negotiate Presence; Phase 0 Ping/Pong remains available.");
            }
            else if (!TransformSyncAvailable)
            {
                TeamForgeDiagnostics.Warning("The connected server did not negotiate Transform Sync; Phase 1 Presence remains available.");
            }
            else if (!HierarchySyncAvailable)
            {
                TeamForgeDiagnostics.Warning("The connected server did not negotiate Hierarchy Sync; Phase 0-3 behavior remains available.");
            }
            if (!ProjectTransferAvailable)
            {
                TeamForgeDiagnostics.Warning(
                    "The connected server did not negotiate Project Transfer; Phase 0-2 collaboration remains available.");
            }
            Ping();
        }

        private static void HandleComponentSceneRequired(int epoch, IRealtimeTransport transport, string text)
        {
            if (!IsCurrent(epoch, transport)) return;
            var requirement = TeamForgeProtocol.Deserialize<ComponentSceneRequiredMessage>(text);
            if (State != TeamForgeConnectionState.Connected || !ComponentPropertySyncAvailable ||
                requirement == null || !TeamForgeWp6ComponentIdentity.IsSceneGuid(requirement.sceneId) ||
                requirement.serverRevision < 0 || requirement.serverRevision > 9007199254740991L)
            {
                HandleConnectionLoss(epoch, transport, "Invalid or unnegotiated Collider Scene requirement.", false);
                return;
            }
            RequiredComponentSceneId = requirement.sceneId;
            if (requirement.requiresStructure) RequiredComponentStructureSceneId = requirement.sceneId;
            TeamForgeAuthorityView.ObserveRevision(requirement.serverRevision);
        }

        private static void HandlePong(string text)
        {
            var pong = TeamForgeProtocol.Deserialize<PongMessage>(text);
            if (pong == null || string.IsNullOrWhiteSpace(pong.requestId) ||
                !PendingPings.TryGetValue(pong.requestId, out var probe) || !probe.IsCurrent)
            {
                TeamForgeDiagnostics.Warning("Ignored an uncorrelated Pong.");
                return;
            }

            PendingPings.Remove(pong.requestId);
            var elapsedTicks = Stopwatch.GetTimestamp() - probe.StartedAtTicks;
            LastRoundTripMilliseconds = elapsedTicks * 1000.0 / Stopwatch.Frequency;
            probe.Complete(LastRoundTripMilliseconds.Value);
            TeamForgeDiagnostics.Trace($"Pong received in {LastRoundTripMilliseconds.Value:F2} ms.");
        }

        private static bool IsExpectedComponentPreviewRefusal(string code)
        {
            return code == "component_transaction_unseeded" ||
                   code == "component_recovery_scene_unseeded" ||
                   code == "component_recovery_project_membership_required" ||
                   code == "component_recovery_signed_baseline_required";
        }

        private static void HandleProtocolError(int epoch, IRealtimeTransport transport, string text)
        {
            var protocolError = TeamForgeProtocol.Deserialize<ProtocolErrorMessage>(text);
            // Only the exact expected one-time test nonce request may modify
            // its diagnostic; neither an old refusal nor a malicious report
            // should alter general Presence/Transform connection state.
            if (protocolError != null && State == TeamForgeConnectionState.Connected &&
                SourceChallenge.IgnoreExpired(protocolError.requestId))
                return;
            if (protocolError != null && State == TeamForgeConnectionState.Connected &&
                SourceChallenge.TryRefuse(protocolError.requestId, protocolError.code))
            {
                TeamForgeDiagnostics.Info("WP6 one-time source challenge refused, no Inspector action.");
                ProtocolErrorReceived?.Invoke(protocolError);
                return;
            }
            // A delayed, expected refusal after a preview's timeout must not
            // replace the status of a newer pending request or poison LastError.
            if (protocolError != null &&
                State == TeamForgeConnectionState.Connected &&
                IsExpectedComponentPreviewRefusal(protocolError.code) &&
                !string.IsNullOrEmpty(_componentPreviewExpiredRequestId) &&
                protocolError.requestId == _componentPreviewExpiredRequestId)
            {
                TeamForgeDiagnostics.Info("Ignored delayed refusal for an expired WP6 preview.");
                return;
            }
            var expectedPreviewRefusal = protocolError != null &&
                IsExpectedComponentPreviewRefusal(protocolError.code) &&
                !string.IsNullOrEmpty(_componentPreviewPendingRequestId) &&
                protocolError.requestId == _componentPreviewPendingRequestId &&
                State == TeamForgeConnectionState.Connected;
            if (protocolError != null &&
                !string.IsNullOrEmpty(_componentPreviewPendingRequestId) &&
                protocolError.requestId == _componentPreviewPendingRequestId)
            {
                _componentPreviewPendingRequestId = string.Empty;
                _componentPreviewPendingSceneId = string.Empty;
                _componentPreviewPendingSceneFileSha256 = string.Empty;
                _componentPreviewPendingMetaSha256 = string.Empty;
                _componentPreviewPendingProjectPin = null;
                _componentPreviewPendingDeadlineUtc = default;
                ComponentRecoveryPreviewStatus =
                    "REFUSED — " + (protocolError.code ?? "unknown") +
                    ". Server has not provided authoritative Component data.";
            }
            var message = protocolError == null
                ? "Server returned an unreadable protocol error."
                : $"Server error {protocolError.code}: {protocolError.message}";

            if (expectedPreviewRefusal)
            {
                // An unpublished/rotated signed Project, missing active
                // registration or unseeded Scene is a normal *correlated
                // WP6 diagnostics refusal*, not a Presence/Transform fault.
                // Preserve the user-visible refusal code and do not ACK.
                TeamForgeDiagnostics.Info("WP6 read-only recovery preview refused: current Project/Scene proof unavailable.");
                ProtocolErrorReceived?.Invoke(protocolError);
                return;
            }

            if (protocolError != null && protocolError.code == "component_sync_required" &&
                State == TeamForgeConnectionState.Connected && ComponentPropertySyncAvailable &&
                !string.IsNullOrEmpty(RequiredComponentSceneId))
            {
                // A request already in flight when first admission was announced
                // remains rejected. Let its owner clear/reconcile the pending ID.
                LastError = message;
                TeamForgeDiagnostics.Warning(message + " Join the Collider Scene before editing it.");
            }
            else if (protocolError != null && protocolError.code == "hierarchy_object_deleted")
            {
                TeamForgeDiagnostics.Warning(
                    "A stale edit targeted an object that was already deleted. " +
                    "The authoritative deletion was kept and the stale edit was discarded.");
            }
            else if (protocolError != null && (protocolError.code == "asset_file_outdated" || protocolError.code == "asset_list_outdated" ||
                (protocolError.code != null && (protocolError.code.Contains("asset_media") || protocolError.code.Contains("asset_moves") ||
                    protocolError.code.Contains("asset_deletes") || protocolError.code.Contains("asset_packages")))))
            {
                // For a media file, TeamForgeMediaAssets says what it means, and TeamForgeAssetMoves for a move, and so on.
                // Two people changed one file at once. The user hears of it
                // with the teammate's file, which is on its way or here already.
                TeamForgeDiagnostics.Info(protocolError.message);
            }
            else if (protocolError != null && protocolError.code == "lock_required" && TeamForgeTransformSyncService.IsMoveRequest(protocolError.requestId))
            {
                // A lock that ran out, as after a pause of the connection. The move is kept and
                // sent with the next lock, or the service that sent it warns that it was not.
                TeamForgeDiagnostics.Info(protocolError.message);
            }
            else
            {
                LastError = message;
                TeamForgeDiagnostics.Error(message);
            }
            ProtocolErrorReceived?.Invoke(protocolError);
            if (protocolError != null && protocolError.code == "session_superseded")
            {
                _connectionDesired = false;
                Settings.ResumeAfterAssemblyReload = false;
                Settings.SaveSettings();
                TeamForgeDiagnostics.Warning(
                    "Automatic reconnect was stopped because another Editor is using the same stable User ID.");
            }
            if (State == TeamForgeConnectionState.Handshaking)
            {
                HandleConnectionLoss(epoch, transport, message, false);
            }
        }

        private static void OnConnectAttemptFailed(int epoch, IRealtimeTransport transport, string reason)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            // Asking again without a code gets the same answer.
            var needsCode = TeamForgeQuickStartUtility.IsUnauthorized(reason) && string.IsNullOrWhiteSpace(Settings.EffectiveAuthenticationToken);
            HandleConnectionLoss(epoch, transport, reason, !needsCode);
        }

        private static void OnTransportFaulted(int epoch, IRealtimeTransport transport, Exception exception)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            HandleConnectionLoss(epoch, transport, exception.Message, true);
        }

        private static void OnTransportClosed(int epoch, IRealtimeTransport transport, string reason)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            HandleConnectionLoss(epoch, transport, reason, true);
        }

        // As after a short drop, whatever the setting for those is.
        internal static void Reconnect(string reason)
        {
            if (State == TeamForgeConnectionState.Connected && _transport != null)
                HandleConnectionLoss(_connectionEpoch, _transport, reason, true, isIntended: true);
        }

        private static void HandleConnectionLoss(
            int epoch,
            IRealtimeTransport transport,
            string reason,
            bool allowReconnect,
            bool isIntended = false)
        {
            if (!IsCurrent(epoch, transport))
            {
                return;
            }

            if (DurableSessionRecoveryAvailable) TeamForgeHierarchyIdentityRegistry.PreserveIdentitiesUntilReconnect();
            _transport = null;
            ++_connectionEpoch;
            transport.Dispose();
            PendingPings.Clear();
            _helloRequestId = string.Empty;
            ConnectionId = string.Empty;
            PresenceAvailable = false;
            TransformSyncAvailable = false;
            HierarchySyncAvailable = false;
            ResetComponentRecoveryPreviewState();
            ProjectTransferAvailable = false;
            _hostStopped = allowReconnect && (TeamForgeQuickStartUtility.SaysHostStopped(reason) ||
                _hostStopped && !TeamForgeQuickStartUtility.IsAnswerOfAHost(reason));
            if (string.IsNullOrWhiteSpace(reason)) reason = "Connection ended.";
            LastError = _hostStopped ? TeamForgeQuickStartUtility.HostStopped : reason;
            if (isIntended) TeamForgeDiagnostics.Info(reason);
            else TeamForgeDiagnostics.Warning(reason);

            var connectionPolicy = ResolvedProfile.Connection;
            if (_connectionDesired && allowReconnect && (isIntended || connectionPolicy.AutoReconnect) && !_editorIsShuttingDown)
            {
                _reconnectAttempt += 1;
                var exponent = Math.Min(10, Math.Max(0, _reconnectAttempt - 1));
                var delay = Math.Min(connectionPolicy.MaximumReconnectDelaySeconds, Math.Pow(2, exponent));
                _nextReconnectUtc = DateTime.UtcNow.AddSeconds(delay);
                SetState(TeamForgeConnectionState.Reconnecting);
                TeamForgeDiagnostics.Info($"Reconnect attempt {_reconnectAttempt} scheduled in {delay:F0} seconds.");
            }
            else
            {
                _connectionDesired = false;
                // A stop that will not be retried is a session end as well: the one-session
                // Guest code must not stay usable for a later, differently motivated connect.
                TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop();
                SetState(TeamForgeConnectionState.Faulted);
            }
        }

        private static void SendMessage(object message, int epoch, string operation)
        { TrySendPreparedMessage(message, epoch, operation); }

        private static bool TrySendPreparedMessage(object message, int epoch, string operation)
        {
            var transport = _transport;
            if (transport == null || epoch != _connectionEpoch) return false;
            FlushRealtimeBatch();
            if (!TryPrepareAuthorityCommand(TeamForgeProtocol.Serialize(message), out var json)) return false;
            NoteSent();
            _ = ObserveSendAsync(transport, epoch, json, operation);
            RaiseChanged(); return true;
        }

        internal static bool SendAssetEdit(AssetEditMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetEditsAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Asset values");

        internal static bool SendAssetFile(AssetFileMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetFilesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "New asset file");

        internal static bool SendAssetMedia(ProtocolEnvelope message) => State == TeamForgeConnectionState.Connected &&
            AssetMediaAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Media file");

        internal static bool SendAssetMoves(AssetMovesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetMovesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Moved assets");

        internal static bool SendAssetDeletes(AssetDeletesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetDeletesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Deleted assets");

        internal static bool SendAssetPackages(AssetPackagesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetPackagesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Packages");

        // A shared object can be an instance of a model, or of a Prefab with one
        // in it, that is still on its way here. What the Hierarchy does from
        // then on waits for it, in order. Moves of other objects go on.
        private static class HeldForAssets
        {
            internal static readonly List<(string Type, string Json, long Revision)> Messages = new List<(string, string, long)>();
            internal static readonly Regex SceneId = new Regex("\"sceneId\":\"([^\"\\\\]+)\"", RegexOptions.CultureInvariant);
            internal static readonly Regex ObjectId = new Regex("\"objectId\":\"([^\"\\\\]+)\"", RegexOptions.CultureInvariant);
            internal static readonly Regex ServerRevision = new Regex("\"serverRevision\":([0-9]{1,16})", RegexOptions.CultureInvariant);
            internal static bool Releasing;
            // The newest revision of what went on meanwhile.
            internal static long Passed;
        }

        // An edit made while messages are held must not say that it knows them, or
        // the Coordinator would let it undo a teammate's. So the revision of what
        // went past them counts only once they are handled.
        internal static long KnownRevision(long revision)
        {
            foreach (var held in HeldForAssets.Messages)
            {
                if (held.Revision == 0 || held.Revision > revision) continue;
                HeldForAssets.Passed = Math.Max(HeldForAssets.Passed, revision);
                return held.Revision - 1;
            }
            return revision;
        }

        private static bool HoldForAssets(string type, string json)
        {
            if (HeldForAssets.Releasing) return false;
            var isHierarchy = type.StartsWith("hierarchy_", StringComparison.Ordinal);
            var held = HeldForAssets.Messages;
            if (held.Count == 0)
            {
                if (!isHierarchy || !TeamForgeNewAssets.IsWaitingFor(json)) return false;
            }
            else if (!isHierarchy && !type.StartsWith("component_", StringComparison.Ordinal) && !held.Exists(message => message.Type == "hierarchy_snapshot"))
            {
                var objectId = HeldForAssets.ObjectId.Match(json).Groups[1].Value;
                if (objectId.Length == 0 || !held.Exists(message => message.Json.Contains(objectId))) return false;
                // What this Editor has locked nobody else changes, and the lock would run out here.
                if (type.StartsWith("lock_", StringComparison.Ordinal) &&
                    TeamForgeAuthorityView.Current.Locks.TryGet(HeldForAssets.SceneId.Match(json).Groups[1].Value, objectId, out var own) &&
                    own.ownerConnectionId == ConnectionId) return false;
            }
            held.Add((type, json, long.TryParse(HeldForAssets.ServerRevision.Match(json).Groups[1].Value, out var revision) ? revision : 0));
            return true;
        }

        internal static void ReleaseHeldForAssets()
        {
            var held = HeldForAssets.Messages;
            while (held.Count != 0 && !(held[0].Type.StartsWith("hierarchy_", StringComparison.Ordinal) && TeamForgeNewAssets.IsWaitingFor(held[0].Json)))
            {
                var json = held[0].Json;
                held.RemoveAt(0);
                HeldForAssets.Releasing = true;
                try { DispatchReceivedText(_connectionEpoch, _transport, json); }
                finally { HeldForAssets.Releasing = false; }
                TeamForgeAuthorityView.ObserveRevision(HeldForAssets.Passed);
            }
        }

        internal static bool TryPrepareAuthorityCommand(string json, out string prepared)
        {
            if (TeamForgeDurableSessionWire.TryPrepare(json, DurableSessionRecoveryAvailable, AuthorityEpoch,
                out prepared, out var error)) return true;
            LastError = error;
            TeamForgeDiagnostics.Warning(error);
            return false;
        }

        private static void ResetComponentRecoveryPreviewState()
        {
            ComponentRecoveryPreviewAvailable = false;
            DurableSessionRecoveryAvailable = false;
            HierarchyRenameRecoveryAvailable = false;
            HierarchyReparentRecoveryAvailable = false;
            HierarchySiblingRecoveryAvailable = false;
            HierarchyActiveStateAvailable = false;
            HierarchyObjectSettingsAvailable = false;
            MessagePartsAvailable = false;
            RealtimeBatchAvailable = false;
            HierarchyBatchesAvailable = false;
            RectTransformLayoutAvailable = false;
            RectTransformCreateAvailable = false;
            LightCreateAvailable = false;
            LightEditAvailable = false;
            CameraAvailable = false;
            RendererMaterialsAvailable = false;
            RigidbodyAvailable = false;
            AudioSourceAvailable = false;
            ComponentEditsAvailable = false;
            PrefabInstanceCreateAvailable = false;
            PrefabSourceOrderAvailable = false;
            PrefabChildScaleAvailable = false;
            PrefabChildActiveAvailable = false;
            PrefabOverridesAvailable = false;
            AssetEditsAvailable = false;
            AssetFilesAvailable = false;
            AssetMediaAvailable = false;
            AssetScriptsAvailable = false;
            AssetMovesAvailable = false;
            AssetDeletesAvailable = false;
            AssetPackagesAvailable = false;
            MaxAssetMediaFileBytes = 0;
            MaxAssetMediaChunkBytes = 0;
            HeldForAssets.Messages.Clear();
            HeldForAssets.Passed = 0;
            MaxLocksPerConnection = 0;
            RealtimeBatchItemsPerRateUnit = 0;
            ServerRateLimitPerSecond = 0;
            SentLately.Clear();
            _maxRealtimeBatchItems = 0;
            PendingRealtimeBatch.Clear();
            _maxInboundMessageBytes = 0;
            _maxAssembledMessageBytes = 0;
            _messageParts = null;
            AuthorityEpoch = string.Empty;
            DurableSessionId = string.Empty;
            _durableSessionRecoveryOffered = false;
            ComponentPropertySyncAvailable = false;
            ComponentStructureSyncAvailable = false;
            PrimitiveTemplateSyncAvailable = false;
            StockSurfacesAvailable = _stockSurfacesOffered = false;
            ExtendedColliderAvailable = false;
            _primitiveTemplateOffered = false;
            RequiredComponentStructureSceneId = string.Empty;
            _componentStructureOffered = false;
            RequiredComponentSceneId = string.Empty;
            _componentPreviewOffered = false;
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingDeadlineUtc = default;
            _componentPreviewPendingKnownRevision = 0;
            _componentPreviewPendingKnownFingerprint = string.Empty;
            _componentPreviewExpiredRequestId = string.Empty;
            _componentPreviewExpiredSceneId = string.Empty;
            _componentPreviewExpiredKnownRevision = 0;
            _componentPreviewExpiredKnownFingerprint = string.Empty;
            _componentPreviewCachedSceneId = string.Empty;
            _componentPreviewCachedRevision = 0;
            _componentPreviewCachedFingerprint = string.Empty;
            _componentPreviewCachedSceneFileSha256 = string.Empty;
            _componentPreviewCachedMetaSha256 = string.Empty;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewCachedProjectPin = null;
            SourceChallenge.Reset();
            ComponentRecoveryPreviewStatus = _componentPreviewOptInForTestLab
                ? "ARMED — reconnect to request read-only WP6 preview support."
                : "OFF — WP6 read-only recovery preview not requested.";
        }

        // No runtime setting or automatic reconnect can silently turn this on.
        // Must be selected in the Editor Test Lab while disconnected.
        public static bool TrySetComponentRecoveryPreviewTestOptIn(bool enabled, out string error)
        {
            if (State != TeamForgeConnectionState.Disconnected &&
                State != TeamForgeConnectionState.Faulted)
            {
                error = "Disconnect before changing experimental WP6 Hello opt-in.";
                return false;
            }

            _componentPreviewOptInForTestLab = enabled;
            ComponentRecoveryPreviewStatus = enabled
                ? "ARMED — reconnect to request read-only WP6 preview support."
                : "OFF — WP6 read-only recovery preview not requested.";
            error = string.Empty;
            RaiseChanged();
            return true;
        }

        // Optional, explicit Test Lab-only live Server challenge.
        // Same-socket nonce echo DOES NOT authenticate local Project Peer
        // Scene source nor authorize any Inspector mutation/ACK.
        public static bool RequestComponentSourceChallenge(string sceneId, out string error)
        {
            if (State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable || _transport == null)
            {
                error = "Connect with explicitly negotiated read-only WP6 support first.";
                return false;
            }
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var project, out error) ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    sceneId, out var scene, out error))
                return false;

            if (!SourceChallenge.TryBegin(
                    project, scene, DateTime.UtcNow, out var request, out error))
                return false;
            SendMessage(request, _connectionEpoch, "WP6 source freshness challenge");
            error = string.Empty;
            return true;
        }

        private static bool SameCurrentSourceChallenge()
        {
            return TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                       out var project, out _) &&
                   TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                       SourceChallenge.SceneId, out var scene, out _) &&
                   SourceChallenge.MatchesCurrent(project, scene);
        }

        private static void HandleComponentSourceChallengeIssued(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 8 * 1024 ||
                State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 source challenge.", false);
                return;
            }
            var response = TeamForgeProtocol.Deserialize<ComponentSourceChallengeMessage>(text);
            if (response != null && SourceChallenge.IgnoreExpired(response.requestId)) return;
            // A valid-but-late reply must not poison an otherwise healthy
            // Presence/Transform session merely because Update has not yet
            // run its own expiry pass this Editor frame.
            if (SourceChallenge.Expire(DateTime.UtcNow) &&
                response != null && SourceChallenge.IgnoreExpired(response.requestId))
                return;
            if (!SourceChallenge.Pending)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited WP6 source challenge on a healthy connection.", false);
                return;
            }
            if (!SameCurrentSourceChallenge())
            {
                SourceChallenge.RefuseStale();
                return;
            }
            if (!SourceChallenge.TryAcceptIssued(
                    response, DateTime.UtcNow, out var echo, out _))
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited or invalid WP6 source freshness nonce.", false);
                return;
            }
            SendMessage(echo, epoch, "WP6 one-time challenge echo (unverified)");
        }

        private static void HandleComponentSourceChallengeEchoed(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 8 * 1024 ||
                State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 source challenge result.", false);
                return;
            }
            var response = TeamForgeProtocol.Deserialize<ComponentSourceChallengeEchoResultMessage>(text);
            if (response != null && SourceChallenge.IgnoreExpired(response.requestId)) return;
            // A valid-but-late reply must not poison an otherwise healthy
            // Presence/Transform session merely because Update has not yet
            // run its own expiry pass this Editor frame.
            if (SourceChallenge.Expire(DateTime.UtcNow) &&
                response != null && SourceChallenge.IgnoreExpired(response.requestId))
                return;
            if (!SourceChallenge.Pending)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited WP6 source challenge on a healthy connection.", false);
                return;
            }
            if (!SameCurrentSourceChallenge())
            {
                SourceChallenge.RefuseStale();
                return;
            }
            if (!SourceChallenge.TryAcceptEchoed(response, DateTime.UtcNow, out _))
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited or invalid WP6 challenge echo result.", false);
        }

        // Only a saved Scene GUID may be requested. The response is metadata
        // only; values are never deserialized into or applied to Unity Objects.
        public static bool RequestComponentRecoveryPreview(string sceneId, out string error)
        {
            if (State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable || _transport == null)
            {
                error = "The server and Test Lab must first negotiate read-only WP6 preview support.";
                return false;
            }
            if (string.IsNullOrEmpty(sceneId) || sceneId.Length != 32)
            {
                error = "Select a saved Scene with a 32-character Unity GUID.";
                return false;
            }
            foreach (var character in sceneId)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    error = "Scene GUID must use canonical lowercase hexadecimal.";
                    return false;
                }
            }
            if (!string.IsNullOrEmpty(_componentPreviewPendingRequestId))
            {
                error = "A WP6 preview request is already awaiting a response.";
                return false;
            }

            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var projectPin, out error))
                return false;

            // A real opt-in WebSocket request must first pass the complete
            // local saved-file ↔ loaded Inspector check. This result is
            // local-only; the server still does NOT know the Scene bytes,
            // cannot trust a client-stated digest and grants no write.
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    sceneId, out var localWitness, out error) ||
                !string.Equals(localWitness.SceneGuid, sceneId,
                    StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(error))
                    error = "Local WP6 saved Scene verification failed.";
                return false;
            }

            var requestId = Guid.NewGuid().ToString("N");
            var sameScene = _componentPreviewCachedFingerprint.Length == 64 &&
                _componentPreviewCachedProjectPin != null &&
                _componentPreviewCachedProjectPin.Same(projectPin) &&
                TeamForgeWp6PreviewSourceGate.CanReuseCachedPreview(
                    localWitness, _componentPreviewCachedSceneId,
                    _componentPreviewCachedSceneFileSha256,
                    _componentPreviewCachedMetaSha256);
            var request = new ComponentRecoveryPreviewRequestMessage
            {
                type = "component_recovery_preview_request",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                sceneId = sceneId,
                knownRevision = sameScene ? _componentPreviewCachedRevision : 0,
                knownFingerprint = sameScene ? _componentPreviewCachedFingerprint : string.Empty,
            };
            _componentPreviewPendingRequestId = requestId;
            _componentPreviewPendingSceneId = sceneId;
            _componentPreviewPendingKnownRevision = request.knownRevision;
            _componentPreviewPendingKnownFingerprint = request.knownFingerprint;
            _componentPreviewPendingSceneFileSha256 = localWitness.SceneFileSha256;
            _componentPreviewPendingMetaSha256 = localWitness.MetaSha256;
            _componentPreviewPendingProjectPin = projectPin;
            _componentPreviewPendingDeadlineUtc = DateTime.UtcNow.AddSeconds(15);
            ComponentRecoveryPreviewStatus =
                "REQUESTED — local saved Collider values verified; waiting for server. " +
                "Project Publisher authority and Editor apply are NOT verified.";
            SendMessage(request, _connectionEpoch, "WP6 read-only preview");
            error = string.Empty;
            return true;
        }

        private static bool IsMostRecentlyExpiredPreviewReply(
            ComponentRecoveryPreviewMetadataMessage response)
        {
            return response != null &&
                !string.IsNullOrEmpty(_componentPreviewExpiredRequestId) &&
                response.requestId == _componentPreviewExpiredRequestId &&
                response.type == "component_recovery_preview" &&
                response.protocolVersion == TeamForgeProtocol.Version &&
                response.sceneId == _componentPreviewExpiredSceneId &&
                response.serverRevision >= 0 &&
                (response.status == "local_preview_resnapshot" ||
                 (response.status == "local_preview_unchanged" &&
                  response.serverRevision == _componentPreviewExpiredKnownRevision &&
                  response.fingerprint == _componentPreviewExpiredKnownFingerprint)) &&
                IsCanonicalSha256(response.fingerprint);
        }

        private static void HandleComponentRecoveryPreview(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 96 * 1024)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 recovery preview.", false);
                return;
            }

            var response = TeamForgeProtocol.Deserialize<ComponentRecoveryPreviewMetadataMessage>(text);
            // A late, valid reply from the most recently timed-out request must
            // never tear down an otherwise healthy Presence/Transform session.
            // Check this BEFORE the pending ID: another preview may be in flight.
            if (IsMostRecentlyExpiredPreviewReply(response)) return;
            if (!ComponentRecoveryPreviewAvailable ||
                State != TeamForgeConnectionState.Connected ||
                string.IsNullOrEmpty(_componentPreviewPendingRequestId))
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or unsolicited WP6 recovery preview.", false);
                return;
            }
            if (response == null ||
                response.requestId != _componentPreviewPendingRequestId ||
                response.sceneId != _componentPreviewPendingSceneId ||
                response.serverRevision < 0 ||
                (response.status != "local_preview_resnapshot" &&
                 response.status != "local_preview_unchanged") ||
                !IsCanonicalSha256(response.fingerprint) ||
                (response.status == "local_preview_unchanged" &&
                 (response.serverRevision != _componentPreviewPendingKnownRevision ||
                  response.fingerprint != _componentPreviewPendingKnownFingerprint)))
            {
                HandleConnectionLoss(epoch, transport,
                    "Invalid or uncorrelated WP6 recovery preview.", false);
                return;
            }

            // A validly correlated reply is still NOT evidence that the
            // *current* Editor Scene and Project Baseline equal the state
            // at request time. Recheck both before caching any server digest.
            // A local change should not disconnect healthy realtime peers.
            var currentProjectValid =
                TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var currentProjectPin, out _) &&
                _componentPreviewPendingProjectPin != null &&
                _componentPreviewPendingProjectPin.Same(currentProjectPin);
            var currentSceneValid = currentProjectValid &&
                TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    _componentPreviewPendingSceneId, out var currentScene, out _) &&
                currentScene.SceneFileSha256 == _componentPreviewPendingSceneFileSha256 &&
                currentScene.MetaSha256 == _componentPreviewPendingMetaSha256;
            if (!currentSceneValid)
            {
                RefuseStaleComponentPreview();
                return;
            }

            // The wire response may carry observedProperties, but their shape,
            // Unity owner and reconciliation contract are not yet established.
            // They are deliberately ignored, never trusted/applied or cached.
            _componentPreviewCachedSceneId = response.sceneId;
            _componentPreviewCachedRevision = response.serverRevision;
            _componentPreviewCachedFingerprint = response.fingerprint;
            _componentPreviewCachedSceneFileSha256 = _componentPreviewPendingSceneFileSha256;
            _componentPreviewCachedMetaSha256 = _componentPreviewPendingMetaSha256;
            _componentPreviewCachedProjectPin = currentProjectPin;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingDeadlineUtc = default;
            ComponentRecoveryPreviewStatus = response.status == "local_preview_unchanged"
                ? "UNCHANGED — digest/revision match; no Unity changes."
                : "OBSERVED — server returned a preview; Component values NOT applied to Unity.";
        }

        // A previously correlated server reply became stale because the
        // saved Scene/Inspector or registered Project Baseline changed
        // during flight. Discard the entire WP6 metadata cache without
        // touching the connection, transport, Unity objects or Undo.
        private static void RefuseStaleComponentPreview()
        {
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingKnownRevision = 0;
            _componentPreviewPendingKnownFingerprint = string.Empty;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewPendingDeadlineUtc = default;
            _componentPreviewCachedSceneId = string.Empty;
            _componentPreviewCachedRevision = 0;
            _componentPreviewCachedFingerprint = string.Empty;
            _componentPreviewCachedSceneFileSha256 = string.Empty;
            _componentPreviewCachedMetaSha256 = string.Empty;
            _componentPreviewCachedProjectPin = null;
            ComponentRecoveryPreviewStatus =
                "STALE — Scene or Project baseline changed while the preview was in flight. " +
                "Nothing was applied; request a fresh preview.";
            RaiseChanged();
        }

        private static bool IsCanonicalSha256(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool SendPresence(PresenceUpdateMessage message)
        {
            if (message == null ||
                State != TeamForgeConnectionState.Connected ||
                !PresenceAvailable ||
                _transport == null)
            {
                return false;
            }

            SendMessage(message, _connectionEpoch, "Presence");
            return true;
        }

        internal static bool SendTransform(object message, string operation)
        {
            if (message == null ||
                State != TeamForgeConnectionState.Connected ||
                !TransformSyncAvailable ||
                _transport == null)
            {
                return false;
            }

            if (_realtimeBatchDepth > 0 && RealtimeBatchAvailable &&
                message is ProtocolEnvelope envelope && TeamForgeRealtimeBatch.IsBatchable(envelope.type))
            {
                if (!TryPrepareAuthorityCommand(TeamForgeProtocol.Serialize(message), out var json)) return false;
                AddToRealtimeBatch(json);
                return true;
            }
            return TrySendPreparedMessage(message, _connectionEpoch, operation);
        }

        private static void AddToRealtimeBatch(string json)
        {
            if (PendingRealtimeBatch.Count == 0) _realtimeBatchEpoch = _connectionEpoch;
            PendingRealtimeBatch.Add(json);
        }

        // What is sent inside this scope waits and leaves together in
        // `realtime_batch` frames when the outermost scope ends (#1143): the
        // lock and Transform messages of one Editor tick, and what one paste
        // makes or one edit changes on many objects. Any other message sends
        // what waits first, so the order on the wire is the order of the calls.
        internal static IDisposable BatchRealtime()
        {
            _realtimeBatchDepth += 1;
            return new RealtimeBatchScope();
        }

        private sealed class RealtimeBatchScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _realtimeBatchDepth = Math.Max(0, _realtimeBatchDepth - 1);
                if (_realtimeBatchDepth == 0) FlushRealtimeBatch();
            }
        }

        private static void FlushRealtimeBatch()
        {
            if (PendingRealtimeBatch.Count == 0) return;
            var transport = _transport;
            var epoch = _realtimeBatchEpoch;
            // Messages prepared for a connection that has since ended are
            // dropped; the Transform service re-sends from its own state.
            if (transport == null || epoch != _connectionEpoch || !RealtimeBatchAvailable)
            {
                PendingRealtimeBatch.Clear();
                return;
            }
            var frameLimit = _maxInboundMessageBytes > 0 ? _maxInboundMessageBytes : 1024 * 1024;
            var frames = TeamForgeRealtimeBatch.Frames(PendingRealtimeBatch, _maxRealtimeBatchItems, frameLimit);
            var more = PendingRealtimeBatch.Count / Math.Max(1, RealtimeBatchItemsPerRateUnit);
            PendingRealtimeBatch.Clear();
            foreach (var frame in frames)
            {
                NoteSent(1 + more);
                more = 0;
                _ = ObserveSendAsync(transport, epoch, frame, "Realtime batch");
            }
            RaiseChanged();
        }

        internal static bool SendHierarchy(object message, string operation)
        {
            IsHierarchyTooLarge = false;
            var isBatched = _realtimeBatchDepth > 0 && HierarchyBatchesAvailable && message is HierarchyOperationMessage operationMessage &&
                TeamForgeRealtimeBatch.IsBatchableEdit(operationMessage.kind);
            if (message == null || State != TeamForgeConnectionState.Connected || !HierarchySyncAvailable || _transport == null)
                return false;
            string json;
            if (message is HierarchyOperationMessage hierarchy)
                json = TeamForgePrimitiveHierarchyWire.SerializeOperation(hierarchy);
            else if (message is HierarchySeedMessage seed)
            {
                if (!TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out json)) return false;
                // A Scene that only these values push over the limit is shared
                // without them, as the Coordinator does too (#1143).
                if (json.Length > HierarchyMessageLimit("hierarchy_seed"))
                {
                    foreach (var row in seed.objects) row.hasMaterials = row.hasRigidbody = row.hasAudioSource = false;
                    if (!TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out json)) return false;
                }
            }
            else json = TeamForgeProtocol.Serialize(message);
            return SendHierarchyJson(json, operation, isBatched);
        }

        // Only a seed may be larger than one message, and only to a server
        // that takes it in parts; everything else keeps the one-frame limit.
        private static bool SendsInParts(string type) => type == "hierarchy_seed" && MessagePartsAvailable &&
            _maxInboundMessageBytes >= TeamForgeMessageParts.MinimumPartFrameBytes;

        private static long HierarchyMessageLimit(string type) => SendsInParts(type) ? _maxAssembledMessageBytes : 1024 * 1024;

        // The last one that was to go was not sent, and never can be.
        internal static bool IsHierarchyTooLarge { get; private set; }

        internal static bool SendHierarchyJson(string json, string operation, bool isBatched = false)
        {
            IsHierarchyTooLarge = false;
            if (!isBatched) FlushRealtimeBatch();
            if (State != TeamForgeConnectionState.Connected || !HierarchySyncAvailable || _transport == null ||
                string.IsNullOrEmpty(json) || json.Length > TeamForgeMessageParts.MaximumAssembledBytes ||
                !TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out _) ||
                (envelope.type != "hierarchy_operation" && envelope.type != "hierarchy_seed")) return false;
            var inParts = SendsInParts(envelope.type);
            if (json.Length > HierarchyMessageLimit(envelope.type))
            {
                WarnHierarchyTooLarge(operation, json.Length, HierarchyMessageLimit(envelope.type));
                return false;
            }
            if (!TryPrepareAuthorityCommand(json, out var prepared)) return false;
            if (!inParts && _maxInboundMessageBytes > 0 && prepared.Length > _maxInboundMessageBytes / 3 && Encoding.UTF8.GetByteCount(prepared) is var size && size > _maxInboundMessageBytes)
            {
                WarnHierarchyTooLarge(operation, size, _maxInboundMessageBytes);
                return false;
            }
            TeamForgeSharedDeletes.NoteUse(json);
            _editSentAt = EditorApplication.timeSinceStartup;
            if (isBatched)
            {
                AddToRealtimeBatch(prepared);
                return true;
            }
            if (inParts)
            {
                var bytes = Encoding.UTF8.GetByteCount(prepared);
                if (bytes > _maxAssembledMessageBytes)
                {
                    WarnHierarchyTooLarge(operation, bytes, _maxAssembledMessageBytes);
                    return false;
                }
                if (bytes > _maxInboundMessageBytes)
                {
                    var parts = TeamForgeMessageParts.Split(prepared,
                        (int)Math.Min(_maxInboundMessageBytes, int.MaxValue), TeamForgeMessageParts.NewTransferId());
                    if (parts == null)
                    {
                        WarnHierarchyTooLarge(operation, bytes, _maxInboundMessageBytes);
                        return false;
                    }
                    NoteSent(parts.Count);
                    _ = ObservePartSendsAsync(_transport, _connectionEpoch, parts, operation);
                    return true;
                }
            }
            NoteSent();
            _ = ObserveSendAsync(_transport, _connectionEpoch, prepared, operation);
            return true;
        }

        private static void WarnHierarchyTooLarge(string operation, long size, long limit)
        {
            IsHierarchyTooLarge = true;
            var warning = $"{operation} was not sent: it is {size} bytes, above this connection's {limit}-byte limit." +
                (MessagePartsAvailable ? string.Empty
                    : " Update the TeamForge server to share a Hierarchy larger than one message.");
            if (warning == _lastHierarchySizeWarning) return;
            _lastHierarchySizeWarning = warning;
            TeamForgeDiagnostics.Warning(warning);
        }

        public static bool TrySetComponentPropertySyncOptIn(bool enabled, out string error)
        {
            error = string.Empty;
            if (State == TeamForgeConnectionState.Connected || State == TeamForgeConnectionState.Handshaking ||
                State == TeamForgeConnectionState.Connecting || State == TeamForgeConnectionState.Reconnecting)
            {
                error = "Disconnect before changing Collider collaboration compatibility.";
                return false;
            }
            SessionState.SetBool("EunSung.TeamForge.ColliderSync.Enabled.v1", enabled);
            if (!enabled)
            {
                SessionState.SetBool("EunSung.TeamForge.ColliderStructureSync.Enabled.v1", false);
                SessionState.SetBool("EunSung.TeamForge.PrimitiveTemplateSync.Enabled.v1", false);
            }
            RaiseChanged();
            return true;
        }

        public static bool TrySetComponentStructureSyncOptIn(bool enabled, out string error)
        {
            error = string.Empty;
            if (State == TeamForgeConnectionState.Connected || State == TeamForgeConnectionState.Handshaking ||
                State == TeamForgeConnectionState.Connecting || State == TeamForgeConnectionState.Reconnecting)
            { error = "Disconnect before changing Component lifecycle compatibility."; return false; }
            if (enabled && !ComponentPropertySyncOptIn)
            { error = "Enable Collider collaboration before enabling shared Component add/remove."; return false; }
            SessionState.SetBool("EunSung.TeamForge.ColliderStructureSync.Enabled.v1", enabled);
            if (!enabled) SessionState.SetBool("EunSung.TeamForge.PrimitiveTemplateSync.Enabled.v1", false);
            RaiseChanged(); return true;
        }

        public static bool TrySetPrimitiveTemplateSyncOptIn(bool enabled, out string error)
        {
            error = string.Empty;
            if (State == TeamForgeConnectionState.Connected || State == TeamForgeConnectionState.Handshaking ||
                State == TeamForgeConnectionState.Connecting || State == TeamForgeConnectionState.Reconnecting)
            { error = "Disconnect before changing shared primitive compatibility."; return false; }
            if (enabled && (!ComponentPropertySyncOptIn || !ComponentStructureSyncOptIn))
            { error = "Enable Collider property and Component add/remove collaboration first."; return false; }
            if (enabled && !TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out error)) return false;
            SessionState.SetBool("EunSung.TeamForge.PrimitiveTemplateSync.Enabled.v1", enabled);
            RaiseChanged(); return true;
        }

        // Raw JSON is assembled exclusively by the narrow Collider codec so native
        // boolean/float/vector values retain their wire types with JsonUtility.
        internal static bool SendComponentJson(string json, string operation)
        {
            if (State != TeamForgeConnectionState.Connected || !ComponentPropertySyncAvailable ||
                _transport == null || string.IsNullOrEmpty(json) || json.Length > 1024 * 1024 ||
                !TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out _) ||
                !envelope.type.StartsWith("component_", StringComparison.Ordinal) ||
                (envelope.type == "component_structure_set" && !ComponentStructureSyncAvailable)) return false;
            FlushRealtimeBatch();
            if (!TryPrepareAuthorityCommand(json, out var prepared)) return false;
            NoteSent();
            _ = ObserveSendAsync(_transport, _connectionEpoch, prepared, operation);
            return true;
        }

        internal static void CancelAutomaticResumeForConfigurationChange()
        {
            ClearPendingReloadResume();
            _connectionDesired = false;
            ClearOwnedHostControlAddress();
            Settings.ResumeAfterAssemblyReload = false;
        }

        // When each of the last second was sent, a batch as what it counts for.
        private static readonly Queue<double> SentLately = new Queue<double>();
        private static double _editSentAt;

        private static void NoteSent(int units = 1)
        {
            MessagesSent += 1;
            for (var now = EditorApplication.timeSinceStartup; units > 0; units--) SentLately.Enqueue(now);
        }

        // The Coordinator ends the connection of an Editor that sends more than its limit in
        // a second. Edits that can wait leave half of it for moves, values and answers. While
        // those take more than half, a few edits a second still go.
        internal static bool HasRoomForEdits
        {
            get
            {
                var now = EditorApplication.timeSinceStartup;
                while (SentLately.Count != 0 && now - SentLately.Peek() > 1.0) SentLately.Dequeue();
                return ServerRateLimitPerSecond <= 0 || SentLately.Count < Math.Max(1, ServerRateLimitPerSecond / 2) ||
                    (SentLately.Count < ServerRateLimitPerSecond * 3 / 4 && now - _editSentAt > 0.25);
            }
        }

        private static async Task ObserveSendAsync(
            IRealtimeTransport transport,
            int epoch,
            string json,
            string operation)
        {
            var types = new List<string>();
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(json, "\"(?:type|kind|objectId|propertyPath)\":\"([^\"]{0,90})\"")) if (types.Count < 9) types.Add(match.Groups[1].Value.Length > 40 ? match.Groups[1].Value.Substring(match.Groups[1].Value.Length - 12) : match.Groups[1].Value);
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "[Sent] {0:F3} {1} lately {2} {3}", EditorApplication.timeSinceStartup, json.Length, SentLately.Count, string.Join(" ", types));
            try
            {
                await transport.SendTextAsync(json, CancellationToken.None);
            }
            catch (Exception exception)
            {
                Enqueue(() =>
                {
                    if (IsCurrent(epoch, transport))
                    {
                        HandleConnectionLoss(epoch, transport, $"{operation} send failed: {exception.Message}", true);
                    }
                });
            }
        }

        // Parts go out one after another, so no other part of the same message
        // can come between them. Other messages may; the server allows that.
        private static async Task ObservePartSendsAsync(
            IRealtimeTransport transport,
            int epoch,
            List<string> parts,
            string operation)
        {
            foreach (var part in parts)
            {
                try
                {
                    await transport.SendTextAsync(part, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    Enqueue(() =>
                    {
                        if (IsCurrent(epoch, transport))
                        {
                            HandleConnectionLoss(epoch, transport, $"{operation} send failed: {exception.Message}", true);
                        }
                    });
                    return;
                }
            }
        }

        private static async Task FinishDisconnectAsync(IRealtimeTransport transport, int disconnectEpoch)
        {
            try
            {
                // Give final Transform and lock-release sends queued by Disconnecting a
                // short non-blocking drain window before the close handshake.
                await Task.Delay(100);
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                {
                    await transport.DisconnectAsync(timeout.Token);
                }
            }
            catch (Exception exception)
            {
                TeamForgeDiagnostics.Trace($"Graceful disconnect fallback: {exception.Message}");
            }
            finally
            {
                transport.Dispose();
                Enqueue(() =>
                {
                    if (disconnectEpoch == _connectionEpoch)
                    {
                        ConnectionId = string.Empty;
                        PresenceAvailable = false;
                        TransformSyncAvailable = false;
                        ProjectTransferAvailable = false;
                        SetState(TeamForgeConnectionState.Disconnected);
                        TeamForgeDiagnostics.Info("Disconnected by user.");
                    }
                });
            }
        }

        private static bool TryValidateSettings(
            out RealtimeConnectionAttempt[] attempts,
            out string error)
        {
            Settings.EnsureDefaults();
            var connectionPolicy = ResolvedProfile.Connection;
            var targetAddress = connectionPolicy.ServerAddress;
            if (!string.IsNullOrEmpty(_ownedHostControlAddress))
            {
                if (!string.Equals(Settings.ServerAddress, _ownedHostAdvertisedAddress,
                        StringComparison.Ordinal) ||
                    !string.Equals(connectionPolicy.ServerAddress, _ownedHostAdvertisedAddress,
                        StringComparison.Ordinal) ||
                    !string.Equals(Settings.CoordinatorListenHost, _ownedHostListenHost,
                        StringComparison.Ordinal) ||
                    !string.Equals(Settings.ProjectId, _ownedHostProjectId, StringComparison.Ordinal) ||
                    !string.Equals(Settings.SessionId, _ownedHostSessionId, StringComparison.Ordinal) ||
                    !string.Equals(connectionPolicy.RealtimePath, _ownedHostRealtimePath,
                        StringComparison.Ordinal))
                {
                    ClearOwnedHostControlAddress();
                    attempts = Array.Empty<RealtimeConnectionAttempt>();
                    error = "Owned Host connection identity changed. Review Host before reconnecting.";
                    return false;
                }
                targetAddress = _ownedHostControlAddress;
            }
            if (!ConnectionStrategy.TryCreateAttempts(
                    targetAddress,
                    connectionPolicy.RealtimePath,
                    Settings.EffectiveAuthenticationToken,
                    connectionPolicy.KeepAliveSeconds,
                    out attempts,
                    out error))
            {
                return false;
            }

            if (attempts == null || attempts.Length != 1 || attempts[0] == null)
            {
                attempts = Array.Empty<RealtimeConnectionAttempt>();
                error = "Legacy Server strategy must produce exactly one connection attempt.";
                return false;
            }

            return TeamForgeInputValidator.TryValidateIdentity(
                       Settings.UserName,
                       Settings.ProjectId,
                       Settings.SessionId,
                       out error) &&
                   TeamForgeInputValidator.TryValidatePresenceIdentity(
                       Settings.UserId,
                       Settings.UserColorHtml,
                       out error);
        }

        private static bool IsCurrent(int epoch, IRealtimeTransport transport)
        {
            return epoch == _connectionEpoch && ReferenceEquals(transport, _transport);
        }

        private static void Update()
        {
            if (Interlocked.Exchange(ref _mainThreadQueueOverflowed, 0) != 0)
            {
                var transport = _transport;
                if (transport != null)
                {
                    HandleConnectionLoss(
                        _connectionEpoch,
                        transport,
                        "This Editor was busy for so long that it missed what teammates did. It connects again to get it.",
                        true,
                        true);
                }
            }

            var processed = 0;
            using (TeamForgeTransformSyncService.SaveRecoveryTogether())
                while (processed < MaximumMainThreadActionsPerUpdate && MainThreadActions.TryDequeue(out var action))
                {
                    Interlocked.Decrement(ref _queuedMainThreadActions);
                    processed += 1;
                    try
                    {
                        action();
                    }
                    catch (Exception exception)
                    {
                        TeamForgeDiagnostics.Error($"Main-thread callback failed: {exception}");
                    }
                }

            // An unresponsive preview request must not block future diagnostics.
            // Do not turn this into an unsolicited retry or a Scene operation.
            if (!string.IsNullOrEmpty(_componentPreviewPendingRequestId) &&
                DateTime.UtcNow >= _componentPreviewPendingDeadlineUtc)
            {
                _componentPreviewExpiredRequestId = _componentPreviewPendingRequestId;
                _componentPreviewExpiredSceneId = _componentPreviewPendingSceneId;
                _componentPreviewExpiredKnownRevision = _componentPreviewPendingKnownRevision;
                _componentPreviewExpiredKnownFingerprint = _componentPreviewPendingKnownFingerprint;
                _componentPreviewPendingRequestId = string.Empty;
                _componentPreviewPendingSceneId = string.Empty;
                _componentPreviewPendingSceneFileSha256 = string.Empty;
                _componentPreviewPendingMetaSha256 = string.Empty;
                _componentPreviewPendingProjectPin = null;
                _componentPreviewPendingDeadlineUtc = default;
                ComponentRecoveryPreviewStatus =
                    "TIMEOUT — no correlated preview response; no Unity state changed.";
                RaiseChanged();
            }

            if (SourceChallenge.Expire(DateTime.UtcNow))
                RaiseChanged();

            if (State == TeamForgeConnectionState.Handshaking && DateTime.UtcNow >= _handshakeDeadlineUtc)
            {
                var transport = _transport;
                if (transport != null)
                {
                    HandleConnectionLoss(_connectionEpoch, transport, "Protocol Hello timed out.", true);
                }
            }

            if (_connectionDesired && State == TeamForgeConnectionState.Reconnecting && DateTime.UtcNow >= _nextReconnectUtc)
            {
                if (!PrimitiveOfferRequiresEditMode()) BeginConnect(true);
            }
        }

        internal static bool PrimitiveOfferRequiresEditMode()
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode) return false;
            ResolveComponentOffers(out _, out _, out var primitive);
            return primitive;
        }

        private static void BeforeAssemblyReload()
        {
            // The Editor domain is ending, but an owned Host runtime does not have
            // to end with it. Ask the Host flow to detach the bridge and record the
            // exact runtime it will reattach; the connection intent below stays
            // separate because the Host flow resumes its own Editor connection.
            TeamForgeHostFlow.PrepareOwnedHostAcrossAssemblyReload();
            // A compile or Play exit may reload again before the first delayCall.
            // Preserve the consumed hand-off only while its request is still pending;
            // an ordinary disconnect or configuration change cancels it.
            var requested = State == TeamForgeConnectionState.Disconnected
                ? _resumeAfterAssemblyReloadPending
                : _connectionDesired && State != TeamForgeConnectionState.Faulted;
            Settings.ResumeAfterAssemblyReload = !_editorIsShuttingDown &&
                TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(
                    requested, ResolvedProfile.Connection.AutoReconnect) &&
                string.IsNullOrEmpty(_ownedHostControlAddress);
            Settings.SaveSettings();
            if (Settings.ResumeAfterAssemblyReload) TeamForgeConnectionSettings.KeepGuestCodeForReload();
            ClearOwnedHostControlAddress();

            _editorIsShuttingDown = true;
            ++_connectionEpoch;
            _transport?.Dispose();
            _transport = null;
        }

        private static void ResumeAfterAssemblyReload()
        {
            if (_editorIsShuttingDown || !_resumeAfterAssemblyReloadPending)
            {
                return;
            }

            if (State != TeamForgeConnectionState.Disconnected ||
                !string.IsNullOrEmpty(_ownedHostControlAddress) ||
                !TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(
                    _resumeAfterAssemblyReloadPending, ResolvedProfile.Connection.AutoReconnect))
            {
                ClearPendingReloadResume();
                return;
            }

            // Primitive collaboration is Edit-only. Opening a socket now faults
            // before Hello, while dropping the offer could join with wrong capabilities.
            if (PrimitiveOfferRequiresEditMode())
            {
                if (!WaitingForEditMode)
                {
                    WaitingForEditMode = true;
                    EditorApplication.playModeStateChanged += ResumeOnEnteredEditMode;
                }
                return;
            }

            ClearPendingReloadResume();
            TeamForgeDiagnostics.Info("Restoring the requested connection after Assembly Reload.");
            Connect();
        }

        private static void ResumeOnEnteredEditMode(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredEditMode) return;
            // Keep the latch until the delayed callback actually consumes it:
            // compilation may replace this domain before the next Editor update.
            EditorApplication.delayCall -= ResumeAfterAssemblyReload;
            EditorApplication.delayCall += ResumeAfterAssemblyReload;
        }

        private static void ClearPendingReloadResume()
        {
            _resumeAfterAssemblyReloadPending = false;
            WaitingForEditMode = false;
            EditorApplication.delayCall -= ResumeAfterAssemblyReload;
            EditorApplication.playModeStateChanged -= ResumeOnEnteredEditMode;
        }

        // Called only after a retained owned Host runtime proved its recorded
        // control identity and its local route was registered again.
        internal static void ResumeAfterRetainedHostReattach(string runtime = null, string route = null)
        {
            if (_editorIsShuttingDown || _connectionDesired || !Settings.AutoReconnect ||
                string.IsNullOrEmpty(_ownedHostControlAddress)) return;
            Settings.ResumeAfterAssemblyReload = false;
            TeamForgeOwnedPlayReturn.VerifiedReattach(runtime, route);
            StartConnection(retainedHost: true);
        }

        // A retained runtime that could not be reattached must not make this
        // Editor connect to a stale address or a different listener.
        internal static void CancelResumeAfterRetainedHostReattach()
        {
            TeamForgeOwnedPlayReturn.Clear();
            ClearPendingReloadResume();
            if (!Settings.ResumeAfterAssemblyReload) return;
            Settings.ResumeAfterAssemblyReload = false;
            Settings.SaveSettings();
        }

        private static void OnEditorQuitting()
        {
            _editorIsShuttingDown = true;
            ClearPendingReloadResume();
            _connectionDesired = false;
            ClearOwnedHostControlAddress();
            Settings.ResumeAfterAssemblyReload = false;
            Settings.SaveSettings();
            ++_connectionEpoch;
            _transport?.Dispose();
            _transport = null;
        }

        private static void Enqueue(Action action)
        {
            if (action == null)
            {
                return;
            }

            if (Interlocked.Increment(ref _queuedMainThreadActions) > MaximumQueuedMainThreadActions)
            {
                Interlocked.Decrement(ref _queuedMainThreadActions);
                Interlocked.Exchange(ref _mainThreadQueueOverflowed, 1);
                return;
            }
            MainThreadActions.Enqueue(action);
        }

        private static void SetState(TeamForgeConnectionState state)
        {
            if (State == state)
            {
                RaiseChanged();
                return;
            }

            State = state;
            RaiseChanged();
        }

        private static void RaiseChanged()
        {
            Changed?.Invoke();
        }
    }
}
