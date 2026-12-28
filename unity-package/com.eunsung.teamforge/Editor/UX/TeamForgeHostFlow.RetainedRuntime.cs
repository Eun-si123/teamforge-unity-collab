using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // A Unity Assembly Reload destroys this Editor domain and every managed pipe,
    // but not the OS processes the Host bridge owns. An owned Host therefore
    // outlives the domain: before the reload the bridge detaches from its pipe and
    // keeps the exact Coordinator/Seed it already verified; the next domain
    // reattaches over a loopback control socket that requires the per-run secret
    // recorded in this Project's private Library. Quit, explicit Stop, an
    // unreachable reattach, the owner-process guard and the bridge's reattach
    // deadline are the only ways that runtime ends, so a reload can never leave
    // duplicate authority or an orphan behind.
    public static partial class TeamForgeHostFlow
    {
        internal const string HostControlSecretVariable = "TEAMFORGE_HOST_CONTROL_SECRET";
        internal const string HostRetainGraceVariable = "TEAMFORGE_HOST_RETAIN_GRACE_MS";
        private const string HostControlUnavailable = "host_control_unavailable";
        private const string HostControlUnauthorized = "host_control_unauthorized";
        private const string HostRetentionIdentityMismatch = "host_retention_identity_mismatch";
        private const int HostControlAttachTimeoutMilliseconds = 6_000;
        private const int HostRetainedHealthTimeoutMilliseconds = 20_000;

        private sealed class HostControlIdentity
        {
            internal int Port;
            internal string Secret;
            internal string WorkspaceRootHash;
            internal int BridgePid;
            internal long BridgeStartedAtUnixMs;
        }

        // Immutable launch inputs, never re-read from editable Settings while recording ownership.
        private readonly struct OwnedHostRoute
        {
            internal OwnedHostRoute(string projectId, string sessionId, string realtimePath)
            {
                ProjectId = projectId;
                SessionId = sessionId;
                RealtimePath = realtimePath;
            }

            internal string ProjectId { get; }
            internal string SessionId { get; }
            internal string RealtimePath { get; }
            internal bool IsKnown => !string.IsNullOrWhiteSpace(ProjectId) &&
                !string.IsNullOrWhiteSpace(SessionId) && !string.IsNullOrWhiteSpace(RealtimePath);

            internal bool Matches(TeamForgeConnectionSettings settings) => IsKnown &&
                string.Equals(ProjectId, settings.ProjectId?.Trim(), StringComparison.Ordinal) &&
                string.Equals(SessionId, settings.SessionId?.Trim(), StringComparison.Ordinal) &&
                string.Equals(RealtimePath, settings.RealtimePath?.Trim(), StringComparison.Ordinal);
        }

        private static OwnedHostRoute _ownedHostRoute;
        private static TeamForgeHostControlClient _control;
        private static HostControlIdentity _controlIdentity;
        private static bool _retainedRuntimeReattachPending;
        private static bool _retainedRuntimeStopRequired;
        private static BaselinePart _readyBaseline;
        private static string _readyLaunchSettingsPath = string.Empty;
        // In-memory only: the access code the retained runtime was started with,
        // retained after its recorded fingerprint matched. Never persisted here.
        private static string _retainedAccessCode;

        internal static bool RetainedRuntimeReattachPending => _retainedRuntimeReattachPending;
        internal static bool RetainedRuntimeStopRequired => _retainedRuntimeStopRequired;
        internal static bool HasRetainedRuntimeControl => _control != null && _control.IsAlive;

        internal static bool TryBindOwnedPlayReturn(out string runtime, out string route)
        {
            runtime = route = null;
            var identity = _controlIdentity;
            if (State != TeamForgeHostFlowState.Ready || _workflowRunning || _retainedRuntimeStopRequired ||
                identity == null || !_ownedHostRoute.Matches(TeamForgeConnectionService.Settings) ||
                !((_control != null && _control.IsAlive) || (_bridge != null && !_bridge.HasExited)))
                return false;
            (runtime, route) = TeamForgeOwnedPlayReturn.Bind(identity.BridgePid, identity.BridgeStartedAtUnixMs,
                identity.WorkspaceRootHash, _ownedHostRoute.ProjectId, _ownedHostRoute.SessionId, _ownedHostRoute.RealtimePath);
            return runtime != null && route != null;
        }

        // SessionState survives domain reloads but not quitting the Editor.
        // Never overwrite the last authenticated on-disk ownership record just
        // to update reconnect intent for an already attached control client.
        private static string RetainedIntentKey(int pid, long started, string workspaceHash) =>
            "TeamForge.HostRetainedIntent." + pid + "." + started + "." + workspaceHash;

        private static void CaptureControlledReloadIntent(int pid, long started, string workspaceHash,
            bool ready, bool ownedConnectionDesired)
        {
            SessionState.SetInt(RetainedIntentKey(pid, started, workspaceHash),
                ready && ownedConnectionDesired ? 1 : 0);
        }

        private static bool ReadControlledReloadIntent(TeamForgeHostRuntimeRecord record)
        {
            var value = SessionState.GetInt(RetainedIntentKey(record.bridgePid,
                record.bridgeStartedAtUnixMs, record.workspaceRootHash), -1);
            return value == 1 || (value == -1 && record.connectOnReattach);
        }

        // Called from the Editor's beforeAssemblyReload callback. Returning true
        // means an owned Host runtime will still be live after this domain
        // unloads, so the connection intent must also be restored.
        internal static bool PrepareOwnedHostAcrossAssemblyReload()
        {
            if (_control != null && _controlIdentity != null)
            {
                // Do not issue another detach or close the live control socket;
                // an actual unload closes it and a cancelled compile can keep it.
                var verifiedReady = !_workflowRunning && _control.IsAlive &&
                    State == TeamForgeHostFlowState.Ready && !_retainedRuntimeStopRequired;
                CaptureControlledReloadIntent(_controlIdentity.BridgePid,
                    _controlIdentity.BridgeStartedAtUnixMs, _controlIdentity.WorkspaceRootHash,
                    verifiedReady, TeamForgeConnectionService.OwnedHostConnectionDesired);
                return verifiedReady;
            }
            var bridge = _bridge;
            if (_workflowRunning || _control != null || State != TeamForgeHostFlowState.Ready ||
                bridge == null || bridge.HasExited || _bridgeRetiring || _bridgePipeSetupFailed)
            {
                return false;
            }
            if (!TryWriteRetainedRuntimeRecord(out _))
            {
                // Without an exact, authenticated reattach record the runtime
                // must not survive unattended; keep the previous shutdown path.
                return false;
            }

            _retainedRuntimeReattachPending = true;
            try
            {
                var request = new Request
                {
                    requestId = Guid.NewGuid().ToString("N"),
                    operation = "detach",
                    arguments = new Arguments(),
                };
                WriteAndCloseEditorShutdownInput(bridge.StandardInput, JsonUtility.ToJson(request));
            }
            catch
            {
                // Closing the pipe still detaches a bridge that already accepted
                // the retained-runtime mode; the owner guard remains the backstop.
            }

            _bridgeMayOwnChildren = true;
            RetireBridge(bridge);
            TeamForgeRecoveryUx.Record("host_retention", "retained_across_assembly_reload",
                "The owned Coordinator and Seed were retained across a script Assembly Reload.");
            SetState(TeamForgeHostFlowState.Ready,
                "Host retained across the pending Assembly Reload; collaboration resumes when the new domain reattaches.");
            // If the reload never happens (for example a cancelled compile), the
            // same domain reattaches immediately instead of stranding the Host.
            EditorApplication.delayCall += TryResumeRetainedRuntimeAfterReload;
            return true;
        }

        private static bool TryWriteRetainedRuntimeRecord(out string error)
        {
            error = string.Empty;
            var identity = _controlIdentity;
            var baseline = _readyBaseline;
            if (identity == null || identity.Port < 1 || string.IsNullOrEmpty(identity.Secret) ||
                baseline == null || !_ownedHostRoute.IsKnown || string.IsNullOrWhiteSpace(_readyLaunchSettingsPath) ||
                string.IsNullOrWhiteSpace(_collaborationInvite))
            {
                error = "The owned Host runtime has no authenticated control identity to record.";
                return false;
            }
            // An intentionally empty access code is a bound value; null is
            // not evidence of which access configuration this runtime received.
            var ownedAccessCode = OwnedHostAccessCode;
            if (ownedAccessCode == null)
            {
                error = "The owned Host runtime has no verified access configuration to record.";
                return false;
            }
            var record = new TeamForgeHostRuntimeRecord
            {
                editorPid = CurrentEditorPid(),
                bridgePid = identity.BridgePid,
                bridgeStartedAtUnixMs = identity.BridgeStartedAtUnixMs,
                workspaceRootHash = identity.WorkspaceRootHash,
                controlPort = identity.Port,
                controlSecret = identity.Secret,
                authenticationFingerprint = AuthenticationFingerprint(ownedAccessCode),
                connectOnReattach = TeamForgeConnectionService.ConnectionDesired,
                serverAddress = _runningLanServerAddress,
                coordinatorListenHost = _runningLanListenHost,
                projectId = _ownedHostRoute.ProjectId,
                sessionId = _ownedHostRoute.SessionId,
                realtimePath = _ownedHostRoute.RealtimePath,
                seedPort = _runningLanSeedPort,
                baselineRevision = _baselineRevision,
                projectUuid = baseline.projectUuid,
                manifestHash = baseline.manifestHash,
                descriptorHash = baseline.descriptorHash,
                launchSettingsDigest = baseline.launchSettingsDigest,
                launchSettingsPath = _readyLaunchSettingsPath,
                invite = _collaborationInvite,
                ownershipState = _processOwnershipState,
            };
            return TeamForgeHostRuntimeRecordStore.TryWrite(CurrentProjectRoot(), record, out error);
        }

        internal static void ForgetRetainedRuntimeRecord()
        {
            TeamForgeHostRuntimeRecordStore.Delete(CurrentProjectRoot());
        }

        // Runs in the new domain (InitializeOnLoad delayCall) and, when a reload
        // was cancelled, in the same domain right after the detach request.
        private static void TryResumeRetainedRuntimeAfterReload()
        {
            if (_bridge != null || _control != null) return;
            var projectRoot = CurrentProjectRoot();
            if (!TeamForgeHostRuntimeRecordStore.TryRead(projectRoot, out var record, out var readError))
            {
                if (string.IsNullOrEmpty(readError)) return;
                TeamForgeHostRuntimeRecordStore.Delete(projectRoot);
                if (TeamForgeConnectionService.Settings.ResumeAfterAssemblyReload)
                {
                    _retainedRuntimeReattachPending = false;
                    TeamForgeConnectionService.CancelResumeAfterRetainedHostReattach();
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        "The retained Host record could not be read, so the Host was not reattached. " +
                        "The Coordinator or Seed may still hold its ports until Unity exits. " + readError,
                        HostControlUnavailable, readError);
                }
                return;
            }

            _retainedRuntimeReattachPending = true;
            _ = AttachRetainedHostRuntimeAsync(record);
        }

        private static async Task AttachRetainedHostRuntimeAsync(TeamForgeHostRuntimeRecord record)
        {
            var sameEditor = record.editorPid == CurrentEditorPid();
            try
            {
                if (!sameEditor)
                {
                    // This record predates the current Editor process: the owner
                    // guard should already have stopped it. Adopt only in order to
                    // stop it, never to report a stale Host Ready.
                    await StopPreviousEditorRetainedRuntimeAsync(record);
                    return;
                }

                var client = await TeamForgeHostControlClient.AttachAsync(
                    "127.0.0.1", record.controlPort, record.controlSecret, HostControlAttachTimeoutMilliseconds);
                if (client.BridgePid != record.bridgePid ||
                    client.BridgeStartedAtUnixMs != record.bridgeStartedAtUnixMs ||
                    !string.Equals(client.WorkspaceRootHash, record.workspaceRootHash, StringComparison.Ordinal))
                {
                    client.Dispose();
                    ForgetRetainedRuntimeRecord();
                    FailRetainedHost(HostRetentionIdentityMismatch,
                        "The retained Host control endpoint did not present the exact bridge identity recorded before the reload, " +
                        "so it was not adopted as this Project's owned Host.", false);
                    return;
                }
                _control = client;
                // A later reload needs the same identity again; the record keeps
                // it, and this domain never held the original spawn object.
                _controlIdentity = new HostControlIdentity
                {
                    Port = record.controlPort,
                    Secret = record.controlSecret,
                    WorkspaceRootHash = record.workspaceRootHash,
                    BridgePid = record.bridgePid,
                    BridgeStartedAtUnixMs = record.bridgeStartedAtUnixMs,
                };

                var settings = TeamForgeConnectionService.Settings;
                settings.EnsureDefaults();
                var verifiedAccessCode = settings.EffectiveAuthenticationToken;
                if (!string.Equals(record.authenticationFingerprint,
                        AuthenticationFingerprint(verifiedAccessCode), StringComparison.Ordinal))
                {
                    FailRetainedHost(HostControlUnauthorized,
                        "The Host access code changed while the Editor reloaded, so the retained runtime cannot be reattached. " +
                        "Use Stop to shut the retained Host down, then start collaboration again.", true);
                    return;
                }
                if (!MatchesRecordedConnectionShape(record, settings, out var shapeError))
                {
                    FailRetainedHost(HostRetentionIdentityMismatch,
                        "The saved Host network identity differs from the retained runtime. " + shapeError, true);
                    return;
                }

                var snapshot = await SendViaControlAsync("snapshot", new Arguments(), HostRetainedHealthTimeoutMilliseconds);
                if (!IsHostReadySnapshot(snapshot))
                {
                    FailRetainedHost(HostControlUnavailable,
                        "The retained Host runtime no longer reports a signed Ready snapshot. It was not shown as Host Ready.", true);
                    return;
                }
                var health = await SendViaControlAsync("health", new Arguments(), HostRetainedHealthTimeoutMilliseconds);
                if (!IsHealthy(snapshot, health))
                {
                    FailRetainedHost(HostControlUnavailable,
                        "The retained Host runtime answered but its Coordinator/Seed health is unproven. It was not shown as Host Ready.", true);
                    return;
                }

                if (!string.Equals(verifiedAccessCode, settings.EffectiveAuthenticationToken, StringComparison.Ordinal))
                {
                    FailRetainedHost(HostControlUnauthorized,
                        "The Host access code changed while the retained runtime was being checked. " +
                        "Use Stop, then start collaboration again with the new settings.", true);
                    return;
                }

                RestoreReadyFromRetainedRuntime(record, snapshot);
                _retainedAccessCode = verifiedAccessCode;
                // A cancelled reload keeps the live Editor connection and its
                // already-registered route; only a fresh domain rejoins.
                var connectionStillLive =
                    TeamForgeConnectionService.State == TeamForgeConnectionState.Connected ||
                    TeamForgeConnectionService.State == TeamForgeConnectionState.Connecting ||
                    TeamForgeConnectionService.State == TeamForgeConnectionState.Handshaking;
                if (!connectionStillLive && !TeamForgeConnectionService.TryUseOwnedHostControlAddress(
                        record.serverAddress, record.coordinatorListenHost, out var routeError))
                {
                    FailRetainedHost(HostRetentionIdentityMismatch,
                        "The retained Host was found, but this Editor cannot use its verified local route. " + routeError, true);
                    return;
                }

                TryWriteRetainedRuntimeRecord(out _);
                TeamForgeRecoveryUx.Record("host_retention", "reattached_after_assembly_reload",
                    "The owned Host runtime was reattached with its recorded control identity after a script Assembly Reload.");
                if (connectionStillLive)
                {
                    TeamForgeConnectionService.CancelResumeAfterRetainedHostReattach();
                }
                else if (ReadControlledReloadIntent(record) && settings.AutoReconnect)
                {
                    var binding = TeamForgeOwnedPlayReturn.Bind(record.bridgePid, record.bridgeStartedAtUnixMs,
                        record.workspaceRootHash, record.projectId, record.sessionId, record.realtimePath);
                    TeamForgeConnectionService.ResumeAfterRetainedHostReattach(binding.runtime, binding.route);
                }
                else
                {
                    TeamForgeConnectionService.CancelResumeAfterRetainedHostReattach();
                }
            }
            catch (TeamForgeRuntimeException exception)
            {
                HandleRetainedAttachFailure(record, exception.Code, exception.Message);
            }
            catch (Exception exception)
            {
                HandleRetainedAttachFailure(record, HostControlUnavailable,
                    $"The retained Host runtime could not be reattached ({exception.GetType().Name}).");
            }
            finally
            {
                _retainedRuntimeReattachPending = false;
            }
        }

        private static void HandleRetainedAttachFailure(
            TeamForgeHostRuntimeRecord record, string code, string detail)
        {
            if (_control != null)
            {
                // The runtime still answers; keep Stop available and report the
                // unproven state instead of pretending the Host ended.
                FailRetainedHost(code, detail, true);
                return;
            }

            var recorded = ReadRecordedBridgeState(record);
            if (recorded == RecordedBridgeState.Gone)
            {
                ForgetRetainedRuntimeRecord();
                var message = "The owned Host runtime ended while the Editor reloaded, so collaboration did not resume.";
                TeamForgeRecoveryUx.Record("host_retention", "retained_runtime_not_found", detail);
                if (State == TeamForgeHostFlowState.Ready || TeamForgeConnectionService.Settings.ResumeAfterAssemblyReload)
                {
                    TeamForgeConnectionService.CancelResumeAfterRetainedHostReattach();
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        message + " Start collaboration again when the Project is ready to host.", code, detail);
                }
                else
                {
                    SetState(TeamForgeHostFlowState.Idle, message);
                }
                return;
            }

            if (recorded == RecordedBridgeState.Unverified)
            {
                FailRetainedHost(code,
                    detail + " The recorded bridge process still exists, but its start time could not be verified on this platform, " +
                    "so a second Host must not start over the same ports. Retry Stop, or quit Unity to let the owner guard stop it. " +
                    DescribeRecordedBridge(record), true);
                return;
            }

            // The recorded process is demonstrably alive but did not accept the
            // authenticated control connection. Do not start a second Host over
            // the same ports; keep the record so a later retry can stop it.
            FailRetainedHost(code,
                detail + " Its Coordinator or Seed may still hold the Host ports, so a new Host must not start. " +
                "Retry Stop, or quit Unity to let the owner guard stop it. " + DescribeRecordedBridge(record), true);
        }

        private static async Task StopPreviousEditorRetainedRuntimeAsync(TeamForgeHostRuntimeRecord record)
        {
            try
            {
                using (var client = await TeamForgeHostControlClient.AttachAsync(
                           "127.0.0.1", record.controlPort, record.controlSecret, HostControlAttachTimeoutMilliseconds))
                {
                    if (client.BridgePid != record.bridgePid ||
                        client.BridgeStartedAtUnixMs != record.bridgeStartedAtUnixMs)
                    {
                        client.Dispose();
                        throw new TeamForgeRuntimeException(HostRetentionIdentityMismatch,
                            "A different runtime answered the previous Editor session's retained control record.");
                    }
                    var requestId = Guid.NewGuid().ToString("N");
                    var json = JsonUtility.ToJson(new Request
                    {
                        requestId = requestId,
                        operation = "stop",
                        arguments = new Arguments(),
                    });
                    await client.RequestAsync(requestId, json, 15_000);
                    TeamForgeRecoveryUx.Record("host_retention", "previous_editor_runtime_stopped",
                        "A retained Host runtime from an earlier Editor process was stopped.");
                }
                ForgetRetainedRuntimeRecord();
            }
            catch (Exception exception)
            {
                // The owner guard stops the runtime once the Editor that started
                // it exits; an unreachable record is stale, not adoptable.
                ForgetRetainedRuntimeRecord();
                if (!(exception is TeamForgeRuntimeException))
                {
                    TeamForgeDiagnostics.Warning(
                        $"A previous Editor session's retained Host record could not be stopped ({exception.GetType().Name}).");
                }
            }
        }

        private static void RestoreReadyFromRetainedRuntime(
            TeamForgeHostRuntimeRecord record, Response snapshot)
        {
            _collaborationInvite = snapshot.bootstrapInvite;
            _baselineRevision = snapshot.baseline.revision;
            _readyBaseline = new BaselinePart
            {
                revision = snapshot.baseline.revision,
                projectUuid = record.projectUuid,
                manifestHash = record.manifestHash,
                descriptorHash = record.descriptorHash,
                launchSettingsDigest = record.launchSettingsDigest,
            };
            _readyLaunchSettingsPath = record.launchSettingsPath;
            _processOwnershipState = string.IsNullOrWhiteSpace(record.ownershipState)
                ? "verified_owned_coordinator_and_seed"
                : record.ownershipState;
            _healthIdentity = "protocol_v1_coordinator_and_direct_seed_ready";
            _consecutiveHealthFailures = 0;
            _detailBeforeHealthFailed = null;
            _nextHealthCheckAt = EditorApplication.timeSinceStartup + HostHealthIntervalSeconds;
            _runningLanServerAddress = record.serverAddress;
            _runningLanListenHost = record.coordinatorListenHost;
            _runningLanSeedPort = snapshot.seed.port;
            _ownedHostRoute = new OwnedHostRoute(record.projectId, record.sessionId, record.realtimePath);
            try
            {
                _bridgeRuntime = TeamForgeRuntimeDiscovery.Resolve();
                PinCheckpointPreview(_readyLaunchSettingsPath, _readyBaseline, record.projectUuid);
            }
            catch (Exception exception)
            {
                // Checkpoint preview simply stays unavailable; Host Ready itself
                // does not depend on a second runtime resolution.
                _bridgeRuntime = null;
                TeamForgeRecoveryUx.Record("host_retention", "checkpoint_preview_unavailable",
                    $"Checkpoint preview was not pinned after the reload ({exception.GetType().Name}).");
            }
            SetState(TeamForgeHostFlowState.Ready,
                $"Host retained across Assembly Reload · Collaboration Invite available · Baseline revision {_baselineRevision}" +
                (snapshot.previousSessionArchived ? " · previous Session archived" : string.Empty));
        }

        private static async Task<Response> SendViaControlAsync(
            string operation, Arguments arguments, int timeoutMilliseconds)
        {
            var control = _control;
            if (control == null)
                throw new TeamForgeRuntimeException(HostControlUnavailable,
                    "The retained Host runtime control channel is not attached.");
            if (!string.Equals(operation, "health", StringComparison.Ordinal) &&
                !string.Equals(operation, "snapshot", StringComparison.Ordinal) &&
                !string.Equals(operation, "stop", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "A retained Host runtime cannot accept '" + operation + "' after an Assembly Reload.");
            }
            var requestId = Guid.NewGuid().ToString("N");
            var json = JsonUtility.ToJson(new Request
            {
                requestId = requestId,
                operation = operation,
                arguments = arguments,
            });
            var line = await control.RequestAsync(requestId, json, timeoutMilliseconds);
            var response = JsonUtility.FromJson<Response>(line);
            if (string.Equals(operation, "stop", StringComparison.Ordinal) && IsIdle(response))
                _bridgeMayOwnChildren = false;
            return response;
        }

        private static bool IsHostReadySnapshot(Response snapshot)
        {
            return snapshot != null && string.Equals(snapshot.state, "host_ready", StringComparison.Ordinal) &&
                   snapshot.server != null && snapshot.server.ready &&
                   snapshot.seed != null && snapshot.seed.ready &&
                   snapshot.seed.port >= 1 && snapshot.seed.port <= 65535 &&
                   snapshot.baseline != null && snapshot.baseline.revision >= 1 &&
                   !string.IsNullOrWhiteSpace(snapshot.bootstrapInvite) &&
                   LooksLikeCollaborationInvite(snapshot.bootstrapInvite);
        }

        private static bool IsHealthy(Response snapshot, Response health)
        {
            return health != null && string.Equals(health.state, "host_ready", StringComparison.Ordinal) &&
                   health.server != null && health.server.ready &&
                   health.seed != null && health.seed.ready && health.seed.port == snapshot.seed.port &&
                   health.baseline != null && health.baseline.revision == snapshot.baseline.revision;
        }

        private static bool MatchesRecordedConnectionShape(
            TeamForgeHostRuntimeRecord record, TeamForgeConnectionSettings settings, out string error)
        {
            error = string.Empty;
            if (!string.Equals(record.serverAddress, settings.ServerAddress?.Trim(), StringComparison.Ordinal) ||
                !string.Equals(record.coordinatorListenHost, settings.CoordinatorListenHost?.Trim(), StringComparison.Ordinal))
            {
                error = "The saved Coordinator address changed after the reload.";
                return false;
            }
            if (!new OwnedHostRoute(record.projectId, record.sessionId, record.realtimePath).Matches(settings))
            {
                error = "The saved Project, Session or realtime path changed after the reload.";
                return false;
            }
            return true;
        }

        private static void FailRetainedHost(string code, string detail, bool keepRecord)
        {
            if (!keepRecord) ForgetRetainedRuntimeRecord();
            // A retained record keeps this Editor responsible for a runtime that
            // still owns the Host ports, so Stop must remain offerable and a new
            // Host must not start over those ports.
            _bridgeMayOwnChildren = keepRecord;
            _retainedRuntimeStopRequired = keepRecord;
            _collaborationInvite = string.Empty;
            _baselineRevision = 0;
            _processOwnershipState = _control == null ? "not_running" : "retained_runtime_health_unproven";
            _healthIdentity = "retained_runtime_unproven";
            _consecutiveHealthFailures = 0;
            _nextHealthCheckAt = 0;
            _runningLanServerAddress = string.Empty;
            _runningLanListenHost = string.Empty;
            _runningLanSeedPort = 0;
            TeamForgeConnectionService.CancelResumeAfterRetainedHostReattach();
            var recovery = TeamForgeRecoveryUx.FromStableCode(code);
            SetState(TeamForgeHostFlowState.NeedsAction,
                $"{recovery.Title}\n{recovery.Message}\n\nCode: {code}", code, detail);
        }

        // Used by an explicit Stop after a failed reattach: replying to the exact
        // recorded control identity is the only way to stop the runtime without
        // starting a second Host over the same ports.
        internal static async Task<bool> TryAttachRetainedControlForStopAsync()
        {
            if (_control != null) return _control.IsAlive;
            if (_bridge != null) return false;
            if (!TeamForgeHostRuntimeRecordStore.TryRead(CurrentProjectRoot(), out var record, out _)) return false;
            if (record.editorPid != CurrentEditorPid()) return false;
            try
            {
                var client = await TeamForgeHostControlClient.AttachAsync(
                    "127.0.0.1", record.controlPort, record.controlSecret, HostControlAttachTimeoutMilliseconds);
                if (client.BridgePid != record.bridgePid ||
                    client.BridgeStartedAtUnixMs != record.bridgeStartedAtUnixMs ||
                    !string.Equals(client.WorkspaceRootHash, record.workspaceRootHash, StringComparison.Ordinal))
                {
                    client.Dispose();
                    return false;
                }
                _control = client;
                _controlIdentity = new HostControlIdentity
                {
                    Port = record.controlPort,
                    Secret = record.controlSecret,
                    WorkspaceRootHash = record.workspaceRootHash,
                    BridgePid = record.bridgePid,
                    BridgeStartedAtUnixMs = record.bridgeStartedAtUnixMs,
                };
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void ReleaseRetainedRuntimeControl()
        {
            var control = _control;
            _control = null;
            _controlIdentity = null;
            _bridgeMayOwnChildren = false;
            _retainedRuntimeStopRequired = false;
            if (control == null) return;
            control.Dispose();
        }

        private enum RecordedBridgeState { Gone, Alive, Unverified }

        private static RecordedBridgeState ReadRecordedBridgeState(TeamForgeHostRuntimeRecord record)
        {
            try
            {
                using (var process = Process.GetProcessById(record.bridgePid))
                {
                    if (process.HasExited) return RecordedBridgeState.Gone;
                    try
                    {
                        // PID reuse must not make a stranger look like our runtime.
                        var started = new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
                        return Math.Abs(started - record.bridgeStartedAtUnixMs) < 5_000
                            ? RecordedBridgeState.Alive
                            : RecordedBridgeState.Gone;
                    }
                    catch (Exception)
                    {
                        return RecordedBridgeState.Unverified;
                    }
                }
            }
            catch
            {
                return RecordedBridgeState.Gone;
            }
        }

        private static string DescribeRecordedBridge(TeamForgeHostRuntimeRecord record)
        {
            return $"Recorded bridge PID {record.bridgePid}, control port {record.controlPort}.";
        }

        private static int CurrentEditorPid()
        {
            using (var process = Process.GetCurrentProcess()) return process.Id;
        }

        internal static string AuthenticationFingerprint(string token)
        {
            using (var hash = SHA256.Create())
            {
                var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(token ?? string.Empty));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var value in bytes) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        // A fresh 256-bit loopback secret per bridge. Only its hash never leaves
        // this machine, and it is deleted with the record on quit or Stop.
        internal static string CreateHostControlSecret()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            try
            {
                return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }

        private static void PublishHostControlEnvironment(ProcessStartInfo start)
        {
            start.EnvironmentVariables.Remove(HostControlSecretVariable);
            start.EnvironmentVariables.Remove(HostRetainGraceVariable);
            if (_controlIdentity == null) return;
            start.EnvironmentVariables[HostControlSecretVariable] = _controlIdentity.Secret;
        }

        private static void CaptureHostControlIdentity(Response response, int bridgePid)
        {
            var identity = _controlIdentity;
            if (identity == null || response == null ||
                !string.Equals(response.state, "control_ready", StringComparison.Ordinal) ||
                response.controlPort < 1 || response.controlPort > 65535 ||
                response.bridgePid != bridgePid || response.bridgeStartedAtUnixMs <= 0 ||
                string.IsNullOrWhiteSpace(response.workspaceRootHash))
            {
                throw new TeamForgeRuntimeException(HostControlUnavailable,
                    "The Host runtime did not present its retained-runtime control identity.");
            }
            identity.Port = response.controlPort;
            identity.BridgePid = response.bridgePid;
            identity.BridgeStartedAtUnixMs = response.bridgeStartedAtUnixMs;
            identity.WorkspaceRootHash = response.workspaceRootHash;
        }
    }
}
