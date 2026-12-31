using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    public enum TeamForgeHostFlowState
    {
        Idle,
        Preflighting,
        AwaitingPublishConfirmation,
        Starting,
        Ready,
        Stopping,
        NeedsAction,
    }

    [InitializeOnLoad]
    public static partial class TeamForgeHostFlow
    {
        [Serializable]
        private sealed class Request
        {
            public string requestId;
            public string operation;
            public Arguments arguments;
        }

        [Serializable]
        private sealed class Arguments
        {
            public string launchSettingsPath;
            public bool confirmed;
            public string planId;
            public string reviewFingerprint;
            public string confirmation;
            public string realtimeJoinCode;
            public bool requireRealtimeBootstrap;
            public int preferredSeedPort;
            public bool componentPropertySync;
            public bool componentStructureSync;
            public bool primitiveTemplateSync;
            public string continueSessionId;
            public string previousHostedSessionId;
            public bool onlyThisSession;
        }

        [Serializable]
        private sealed class Failure
        {
            public string kind;
            public string rawCode;
            public string message;
            public bool recoverable;
            public string action;
            public string stage;
            public bool previousSessionArchived;
        }

        [Serializable]
        internal sealed class Review
        {
            public bool firstPublish;
            public bool requiresCompactGuest;
            public bool reuseExistingBaseline;
            public int added;
            public int changed;
            public int deleted;
            public int unchanged;
            public int totalFiles;
            public long totalBytes;
            public int totalChunks;
            public string[] addedPreview;
            public string[] changedPreview;
            public string[] deletedPreview;
            public bool previewTruncated;
            // What Unity has imported here and Guests do not get, by its name.
            public int omitted;
            public int lfsMissing;
            public string[] lfsMissingPreview;
            public int lfsUnverified;
            public string[] lfsUnverifiedPreview;
            public string[] omittedPreview;

            // Local-only checkpoint freshness pin, populated only by the
            // bounded checkpoint preview decoder. It is not publish approval.
            internal string ReviewedManifestHash { get; set; }
        }

        [Serializable]
        private sealed class ReadyPart
        {
            public bool ready;
            public bool owned;
            public int port;
        }

        [Serializable]
        internal sealed class BaselinePart
        {
            public long revision;
            public string projectUuid;
            public string manifestHash;
            public string descriptorHash;
            public string launchSettingsDigest;
        }

        [Serializable]
        private sealed class Response
        {
            public string requestId;
            public string operation;
            public string state;
            public string planId;
            public string reviewFingerprint;
            public string previousBaselineDescriptorHash;
            public long previousBaselineRevision;
            public string verifiedPreviousSessionId;
            public Review review;
            public Failure failure;
            public Failure[] failures;
            public ReadyPart server;
            public ReadyPart seed;
            public BaselinePart baseline;
            public string invite;
            public string invitePath;
            public string bootstrapInvite;
            public bool previousSessionArchived;
            // Retained-runtime control identity; present only on the bounded
            // "control" reply that the Editor records before a domain reload.
            public string controlProtocol;
            public int controlPort;
            public int bridgePid;
            public long bridgeStartedAtUnixMs;
            public string workspaceRootHash;
        }

        // Match the local Node Host bridge input limit for response payloads.
        private const int MaximumHostBridgeFrameBytes = 1_048_576;
        private const string HostProtocolError = "host_runtime_protocol_error";
        private const string HostStopUnconfirmed = "host_stop_unconfirmed";
        private const string HostCommitReplyTimeout = "host_commit_reply_timeout";
        private static string PreviousSessionArchiveNotice => T("The previous collaboration Session was archived, not deleted. " +
            "Starting again will not automatically reopen that archived Session.",
            "지난 세션은 지우지 않고 따로 보관했습니다. 다시 시작해도 그 세션이 저절로 열리지는 않습니다.");
        private const string HostAuthenticationVariable = "TEAMFORGE_AUTH_TOKEN";
        // Editor shutdown asks once for a cooperative Stop, then releases the
        // owned handles only when that child is proven exited. The bound keeps
        // quit/reload responsive without ever disposing a live owner.
        private const int HostShutdownExitWaitMilliseconds = 2000;
        private const double HostHealthIntervalSeconds = 3.0;
        private const int HostHealthFailuresBeforeRevoke = 2;
        // After this PC slept, the Seed reads the whole Project again before it is ready. A runtime that
        // does not answer at all gets less time.
        internal const double HostHealthRecoverySeconds = 300.0;
        internal const double HostHealthSilenceSeconds = 45.0;
        // They read every file, some more than once. The Editor stays usable meanwhile.
        private const int HostProjectReadMilliseconds = 20 * 60 * 1000;
        private static readonly ConcurrentDictionary<string, TaskCompletionSource<string>> Pending =
            new ConcurrentDictionary<string, TaskCompletionSource<string>>();
        private static readonly object BridgeGate = new object();
        private static Process _bridge;
        // The exact effective authentication token captured when the current
        // bridge started. Editable Settings and ProcessStartInfo can both change
        // while a Host is Ready, so bridge reuse is decided against this
        // immutable copy and never against a live re-read of either one. Cleared
        // with the Process so a retired bridge leaves no credential behind.
        private static string _bridgeAuthenticationToken;
        private static StreamReader _bridgeOutput;
        private static StreamReader _bridgeError;
        private static TeamForgeRuntimeException _bridgeResponseFailure;
        private static bool _bridgeReportedStandardError;
        private static bool _bridgePipeSetupFailed;
        private static bool _bridgeMayOwnChildren;
        private static bool _bridgeRetiring;
        private static TeamForgeRuntimeResolution _bridgeRuntime;
        private static SynchronizationContext _unitySynchronizationContext;
        private static bool _workflowRunning;
        private static bool _editorShuttingDown;
        private static bool _healthCheckRunning;
        private static int _consecutiveHealthFailures;
        private static double _healthFailingSince;
        private static string _detailBeforeHealthFailed;
        private const double AddressCheckIntervalSeconds = 30.0;
        private static double _nextAddressCheckAt;
        private static string _detailBeforeAddressWent;
        private static double _nextHealthCheckAt;
        private static string _collaborationInvite = string.Empty;
        internal const string NothingHosted = "Ready to preflight.";
        private static string _detail = NothingHosted;
        private static string _diagnosticDetail = string.Empty;
        private static string _errorCode = "none";
        private static string _processOwnershipState = "idle";
        private static string _healthIdentity = "not_started";
        private static long _baselineRevision;
        private static long _failureGeneration;
        private static long _lanDiagnosticGeneration;
        private static string _runningLanServerAddress = string.Empty;
        private static string _runningLanListenHost = string.Empty;
        private static int _runningLanSeedPort;

        static TeamForgeHostFlow()
        {
            _unitySynchronizationContext = SynchronizationContext.Current;
            // The Editor domain lifetime and the owned Host runtime lifetime are
            // separate: host-orchestrator-cli.mjs keeps the verified Coordinator
            // and Seed after this domain's pipe closes, and the next domain
            // reattaches through its authenticated loopback control socket.
            // TeamForgeConnectionService.BeforeAssemblyReload calls
            // PrepareOwnedHostAcrossAssemblyReload so the detach and the saved
            // Editor connection intent are decided together.
            EditorApplication.quitting += StopForEditorShutdown;
            EditorApplication.update += PollHostHealth;
            EditorApplication.delayCall += TryResumeRetainedRuntimeAfterReload;
        }

        public static event Action Changed;
        public static TeamForgeHostFlowState State { get; private set; } = TeamForgeHostFlowState.Idle;
        public static string Detail => _detail;
        internal static string DiagnosticDetail => BuildHostDiagnosticDetail(_diagnosticDetail, StandardErrorSnapshot());
        public static string ErrorCode => _errorCode;
        public static string ProcessOwnershipState => _processOwnershipState;
        public static string HealthIdentity => _healthIdentity;
        public static long BaselineRevision => _baselineRevision;
        internal static long FailureGeneration => _failureGeneration;
        internal static TeamForgeHostLanTarget CaptureLanDiagnosticTarget()
        {
            var settings = TeamForgeConnectionService.Settings;
            var active = State == TeamForgeHostFlowState.Ready && _runningLanSeedPort > 0;
            // Settings are mutable while a Host is running. Retain the exported
            // configuration and actual Seed port rather than mixing two runs.
            var context = (settings.ServerAddress ?? string.Empty) + "\n" +
                          (settings.CoordinatorListenHost ?? string.Empty) + "\n" +
                          settings.PreferredSeedPort;
            return new TeamForgeHostLanTarget(
                active ? _runningLanServerAddress : settings.ServerAddress,
                active ? _runningLanListenHost : settings.CoordinatorListenHost,
                active ? _runningLanSeedPort : 0,
                active, _lanDiagnosticGeneration, context);
        }

        internal static bool HasPendingLanDiagnosticSettings()
        {
            if (State != TeamForgeHostFlowState.Ready || _runningLanSeedPort <= 0) return false;
            var settings = TeamForgeConnectionService.Settings;
            return !string.Equals(settings.ServerAddress?.Trim(), _runningLanServerAddress,
                       StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(settings.CoordinatorListenHost?.Trim(), _runningLanListenHost,
                       StringComparison.OrdinalIgnoreCase) ||
                   settings.PreferredSeedPort != _runningLanSeedPort;
        }
        public static bool HasCollaborationInvite => State == TeamForgeHostFlowState.Ready &&
                                                     !string.IsNullOrWhiteSpace(_collaborationInvite);

        // Read the token actually passed to the running Host bridge, not the
        // editable settings value (which may change while a Host is Ready).
        // Never persist this value or include it in normal signed invites.
        // After an Assembly Reload the bridge pipe is gone, so the reattached
        // runtime trusts the access code only after its fingerprint matched the
        // one recorded before the reload.
        private static string OwnedHostAccessCode =>
            _bridge != null ? _bridgeAuthenticationToken
                : HasRetainedRuntimeControl ? _retainedAccessCode : null;

        private static string RunningBridgeAccessCode =>
            State == TeamForgeHostFlowState.Ready ? OwnedHostAccessCode ?? string.Empty : string.Empty;

        public static bool CanCopySensitiveGuestShare =>
            HasCollaborationInvite && !string.IsNullOrWhiteSpace(RunningBridgeAccessCode);
        public static bool IsBusy => _workflowRunning || State == TeamForgeHostFlowState.Preflighting ||
                                     State == TeamForgeHostFlowState.AwaitingPublishConfirmation ||
                                     State == TeamForgeHostFlowState.Starting ||
                                     State == TeamForgeHostFlowState.Stopping;

        // A Host is not always owned only in the Ready state. After a transport failure,
        // an unconfirmed stop, or a revoked health proof, State becomes NeedsAction while
        // the owned Seed/Coordinator may still be serving Guests. CanStopCollaboration
        // accepts the same ownership to let the original owner retry the stop, so
        // connection settings must stay locked until a new bridge or a confirmed stop
        // releases it.
        internal static bool MayOwnLiveHostChildren => _bridgeMayOwnChildren;

        internal static bool MustConfirmTimedOutStart =>
            State == TeamForgeHostFlowState.NeedsAction && _errorCode == HostCommitReplyTimeout &&
            _bridgeMayOwnChildren && _bridge is Process waitingBridge && !waitingBridge.HasExited;

        internal static bool TryCheckSavedScenesForPublish(out string error)
        {
            if (TeamForgeBaselineFingerprint.HasDirtyLoadedProjectScenes())
            {
                error = "An open Scene has unsaved changes. Save the modified Scenes and review the Project again. Nothing was published.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public static async void StartCollaboration()
        {
            if (_workflowRunning || State == TeamForgeHostFlowState.Ready || MustConfirmTimedOutStart)
            {
                return;
            }
            if (_retainedRuntimeStopRequired)
            {
                // The recorded runtime still owns the Host ports. Starting again
                // would create duplicate authority over the same Seed.
                SetState(TeamForgeHostFlowState.NeedsAction,
                    "A retained Host runtime must be stopped before starting collaboration again.",
                    HostControlUnavailable,
                    "An earlier retained runtime is still recorded as owning the Host ports.");
                return;
            }
            if (State == TeamForgeHostFlowState.NeedsAction && CanStopCollaboration)
            {
                // It takes no new start before it was stopped.
                await StopCollaborationAsync(isStartingAgain: true);
                if (State != TeamForgeHostFlowState.Idle) return;
            }
            _workflowRunning = true;
            ClearStandardError();
            try
            {
                SetState(TeamForgeHostFlowState.Preflighting, T("Checking Host network and access policy…", "네트워크와 액세스 코드를 확인하는 중…"));
                if (!TryPrepareHostNetworkInteractive(out var networkError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, networkError);
                    return;
                }

                SetState(TeamForgeHostFlowState.Preflighting, T("Checking runtime and locked dependencies…", "필요한 파일이 다 있는지 확인하는 중…"));
                await EnsureBridgeForHostStartAsync();
                var startBridge = _bridge;
                var initial = await SendAsync("inspect", new Arguments());
                if (!await EnsureDependenciesAsync(initial))
                {
                    return;
                }

                if (!TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out var saveError, includeOtherLoadedScenes: true))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                    return;
                }
                AssetDatabase.SaveAssets();
                if (!TryCheckSavedScenesForPublish(out saveError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                    return;
                }
                if (!TeamForgeQuickStartUtility.TryEnsureProjectSetup(true, out var setupError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, setupError);
                    return;
                }

                if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, T("Unity is still compiling or importing. Start again when it is done.", "Unity가 아직 컴파일하거나 가져오는 중입니다. 끝나면 다시 시작하세요."));
                    return;
                }
                if (EditorUtility.scriptCompilationFailed && !ConfirmsCompileErrors())
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, T("Fix the compile errors in the Console, then start again.", "Console의 컴파일 오류를 고친 뒤 다시 시작하세요."));
                    return;
                }

                if (!TeamForgeProjectService.CurrentProjectSeedSourceSelected)
                {
                    var accepted = EditorUtility.DisplayDialog(
                        T("Use Current Project as Host Source?", "이 Project로 협업을 시작할까요?"),
                        T("TeamForge will create a local Publish draft for this saved Project. Nothing is published " +
                            "until you review the exact change summary and choose Publish & Start.",
                            "저장된 이 Project를 팀원에게 보낼 준비를 합니다. 다음 창에서 무엇을 보내는지 확인하고 '공유하고 시작'을 누르기 전에는 아무것도 보내지 않습니다."),
                        T("Use Current Project", "이 Project로 하기"),
                        T("Cancel", "취소"));
                    if (!accepted || !TeamForgeProjectService.TrySelectCurrentProjectAsSeedSource(out setupError))
                    {
                        SetState(TeamForgeHostFlowState.NeedsAction,
                            accepted ? setupError : "Host setup was cancelled before Publish review.");
                        return;
                    }
                }

                if (!TryWriteLaunchSettings(out var launchPath, out var exportedSettings, out setupError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, setupError);
                    return;
                }
                var inspected = await SendAsync("inspect", new Arguments { launchSettingsPath = launchPath });
                if (!IsIdle(inspected))
                {
                    FailFrom(inspected);
                    return;
                }
                SetState(TeamForgeHostFlowState.Preflighting, T("Reading the Project's files. A large Project takes some minutes the first time…", "Project 파일을 읽는 중입니다. 큰 Project는 처음에 몇 분 걸립니다…"));
                var originalHostSettings = TeamForgeConnectionService.Settings;
                var originalHostedId = originalHostSettings.HostedSessionId;
                var originalHostedHash = originalHostSettings.HostedSessionDescriptorHash;
                var plan = await SendAsync("planHost", new Arguments {
                    launchSettingsPath = launchPath,
                    previousHostedSessionId = string.IsNullOrEmpty(originalHostedHash) ? originalHostedId : string.Empty,
                }, HostProjectReadMilliseconds);
                if (!string.Equals(plan.state, "awaiting_publish_confirmation", StringComparison.Ordinal) ||
                    plan.review == null)
                {
                    FailFrom(plan);
                    return;
                }

                SetState(TeamForgeHostFlowState.AwaitingPublishConfirmation,
                    plan.review.reuseExistingBaseline
                        ? T("Review the existing approved Baseline before starting its verified Seed.", "바뀐 파일이 없습니다. 열린 창에서 시작할지 골라 주세요.")
                        : T("Review the saved source changes before publishing.", "열린 창에서 무엇을 보내는지 확인해 주세요."));
                var lastSessionId = ReviewedHostedSession(originalHostedId, originalHostedHash,
                    plan.previousBaselineDescriptorHash, plan.review.firstPublish, plan.verifiedPreviousSessionId);
                var continuedSessionId = string.Empty;
                var legacySession = string.IsNullOrEmpty(originalHostedHash);
                var recoveryText = lastSessionId.Length == 0 ? string.Empty :
                    ContinueSessionText(plan.review, TeamForgeAssetEditService.Knows(exportedSettings.projectId, lastSessionId));
                if (lastSessionId.Length != 0 && legacySession)
                    recoveryText = T("Older settings did not record the original Baseline. A saved Session with this name exists in approved revision ",
                        "이전 설정에는 원래 공유 버전이 기록되어 있지 않습니다. 같은 이름의 저장된 세션이 현재 승인된 버전 ") +
                        plan.previousBaselineRevision + T(". Check that this is the work you want to continue.\n\n",
                            "에 있습니다. 이어서 할 작업이 맞는지 확인하세요.\n\n") + recoveryText;
                var continueTitle = legacySession
                    ? T("Continue a saved Session in this Baseline?", "현재 공유 버전의 저장된 세션을 이어서 할까요?")
                    : T("Continue the last Session?", "지난 세션을 이어서 할까요?");
                bool approved;
                if (plan.review.lfsMissing > 0 && !plan.review.reuseExistingBaseline)
                {
                    // A new Baseline containing unresolved LFS pointers is not
                    // publishable. The prior approved Session is independent.
                    if (lastSessionId.Length == 0)
                    {
                        var recovery = TeamForgeRecoveryUx.FromStableCode("git_lfs_source_unhydrated");
                        var detail = recovery.Message + LfsMissingText(plan.review);
                        SetState(TeamForgeHostFlowState.NeedsAction, detail, "git_lfs_source_unhydrated", detail);
                        EditorUtility.DisplayDialog(recovery.Title, detail, T("OK", "확인"));
                        return;
                    }
                    approved = EditorUtility.DisplayDialog(
                        continueTitle,
                        T("A new Baseline cannot be shared until the actual files are downloaded. Continuing uses the last approved Baseline; it does not download or repair these files.\n\n",
                          "실제 파일을 받기 전에는 새 버전을 공유할 수 없습니다. 이어서 하기는 지난 승인된 버전으로 열며, 이 파일을 받거나 복구하지는 않습니다.\n\n") +
                        recoveryText,
                        T("Continue Session", "이어서 하기"), T("Cancel", "취소"));
                    if (approved) continuedSessionId = lastSessionId;
                }
                else if (lastSessionId.Length != 0)
                {
                    var choice = EditorUtility.DisplayDialogComplex(continueTitle,
                        recoveryText, T("Continue Session", "이어서 하기"), T("Cancel", "취소"), T("Start New Session", "새 세션 시작"));
                    approved = choice != 1;
                    if (choice == 0) continuedSessionId = lastSessionId;
                }
                else
                {
                    approved = EditorUtility.DisplayDialog(
                        plan.review.reuseExistingBaseline
                            ? T("TeamForge Existing Baseline Review", "TeamForge: 바뀐 파일 없음")
                            : T("TeamForge Publish Review", "TeamForge: 보낼 파일 확인"),
                        PublishReviewText(plan.review) + (!plan.review.firstPublish &&
                            !string.IsNullOrWhiteSpace(originalHostedId) && lastSessionId.Length == 0
                            ? "\n\n" + T("The last Session could not be verified for this approved Baseline. This does not establish that it was lost. Starting now will not resume it. To recover it, cancel, stop any previous owned Host, use a matching TeamForge Editor and runtime, and review again.",
                                "지난 세션이 현재 승인된 버전과 일치하는지 확인하지 못했습니다. 세션이 사라졌다는 뜻은 아닙니다. 지금 시작하면 이전 세션을 이어서 열지 않습니다. 복구하려면 취소하고 이전 호스트를 종료한 뒤 같은 버전의 TeamForge Editor 패키지와 런타임으로 다시 확인하세요.")
                            : string.Empty),
                        plan.review.reuseExistingBaseline ? T("Start Existing Baseline", "시작") : T("Publish & Start", "공유하고 시작"),
                        T("Cancel", "취소"));
                }
                if (!approved)
                {
                    SetState(TeamForgeHostFlowState.Idle, plan.review.reuseExistingBaseline
                        ? T("Host start cancelled; no Coordinator registry was changed.", "취소했습니다. 바뀐 것은 없습니다.")
                        : T("Publish cancelled; no Baseline was sent.", "취소했습니다. 보낸 파일은 없습니다."));
                    return;
                }

                var currentSettings = TeamForgeConnectionService.Settings;
                currentSettings.EnsureDefaults();
                if (!string.Equals(currentSettings.HostedSessionId, originalHostedId, StringComparison.Ordinal) ||
                    !string.Equals(currentSettings.HostedSessionDescriptorHash, originalHostedHash, StringComparison.Ordinal))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        T("The last hosted Session changed during review. Start collaboration again.",
                            "검토 중 지난 호스트 세션 정보가 바뀌었습니다. 다시 협업을 시작하세요."));
                    return;
                }
                if (continuedSessionId.Length != 0)
                {
                    // It has the Project files that it started from. What was saved since goes to
                    // teammates like any work done without a connection.
                    plan.review.reuseExistingBaseline = true;
                    // Not in the launch settings file: the review was for the file as it is.
                    exportedSettings.sessionId = currentSettings.SessionId = continuedSessionId;
                    currentSettings.SaveSettings();
                }
                var launchRoute = new OwnedHostRoute(exportedSettings.projectId, exportedSettings.sessionId,
                    exportedSettings.realtimePath);
                var preferredSeedPort = currentSettings.PreferredSeedPort;

                SetState(TeamForgeHostFlowState.Starting,
                    plan.review.reuseExistingBaseline
                        ? T("Starting the verified Coordinator and re-arming it from the signed approved Baseline…", "협업 서버를 켜는 중…")
                        : T("Starting the verified Coordinator, safely re-arming if required, publishing, and starting its Seed…", "협업 서버를 켜고 Project를 공유할 준비를 하는 중…"));
                if (!TeamForgeJoinCode.TryCreateFresh(out var realtimeJoinCode, out setupError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        "The realtime session invite could not be prepared before Host start. " + setupError);
                    return;
                }
                // Settings may have changed while the review dialog was open.
                if (!MatchesHostStartConfiguration(startBridge) || !launchRoute.Matches(currentSettings))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        "Host access or Project/Session configuration changed during review. Start collaboration again.");
                    return;
                }
                // The owned Coordinator enables exactly what this Editor offers,
                // so it never refuses the Host's own connection.
                TeamForgeConnectionService.ResolveComponentOffers(
                    out var componentPropertySync, out var componentStructureSync, out var primitiveTemplateSync);
                // The plan reads files on disk. A Scene can become dirty during
                // the asynchronous inspection/review without changing that fingerprint.
                if (!TryCheckSavedScenesForPublish(out saveError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                    return;
                }
                // Before anything listens. Windows asks about a program that listens without a rule,
                // and closing that question blocks the program, whatever rule comes after it.
                var exposedHost = TeamForgeHostEndpointPolicy.IsExposedListenHost(currentSettings.CoordinatorListenHost);
                if (!TryPrepareWindowsLanFirewallInteractive(currentSettings.ServerAddress, exposedHost, preferredSeedPort, out var firewallError))
                {
                    SetState(TeamForgeHostFlowState.NeedsAction, firewallError);
                    return;
                }
                // Keep both last-hosted values unchanged until a new Ready is
                // validated. An aborted request leaves verified pins intact;
                // unpinned legacy names must be rechecked on the next review.
                var ready = await SendAsync("commitHost", new Arguments
                {
                    planId = plan.planId,
                    reviewFingerprint = plan.reviewFingerprint,
                    confirmation = "PUBLISH",
                    realtimeJoinCode = realtimeJoinCode,
                    requireRealtimeBootstrap = true,
                    preferredSeedPort = preferredSeedPort,
                    componentPropertySync = componentPropertySync,
                    componentStructureSync = componentStructureSync,
                    primitiveTemplateSync = primitiveTemplateSync,
                    continueSessionId = continuedSessionId,
                    onlyThisSession = true,
                }, HostProjectReadMilliseconds / 2);
                if (!string.Equals(ready.state, "host_ready", StringComparison.Ordinal) ||
                    ready.server == null || !ready.server.ready || ready.seed == null || !ready.seed.ready ||
                    ready.baseline == null || string.IsNullOrWhiteSpace(ready.invite))
                {
                    FailFrom(ready);
                    return;
                }
                if (!TeamForgeProjectValidation.TryValidateSha256(ready.baseline.descriptorHash, "Host Ready Baseline", out _) ||
                    !string.Equals(ready.baseline.projectUuid, exportedSettings.projectUuid, StringComparison.Ordinal) ||
                    ((continuedSessionId.Length != 0 || plan.review.reuseExistingBaseline) &&
                        !string.IsNullOrEmpty(plan.previousBaselineDescriptorHash) &&
                        !string.Equals(ready.baseline.descriptorHash, plan.previousBaselineDescriptorHash, StringComparison.Ordinal)))
                {
                    await StopAfterInvalidHostReadyAsync("The Host did not return the expected approved Baseline identity. The last recovery record was preserved.",
                        ready.previousSessionArchived);
                    return;
                }
                if (!LooksLikeCollaborationInvite(ready.bootstrapInvite))
                {
                    await StopAfterInvalidHostReadyAsync(
                        "The signed Collaboration Invite was missing. No transfer-only invite was exposed as Host Ready.",
                        ready.previousSessionArchived);
                    return;
                }
                if (ready.seed.port < 1 || ready.seed.port > 65535)
                {
                    await StopAfterInvalidHostReadyAsync("The Direct Seed did not report a valid bound TCP port.",
                        ready.previousSessionArchived);
                    return;
                }

                // Learn the retained-runtime control identity before Ready. A
                // bridge that cannot prove one keeps the pre-existing single-
                // domain lifetime instead of claiming reattach support.
                try
                {
                    var controlProbe = await SendAsync("control", new Arguments(), 10000);
                    CaptureHostControlIdentity(controlProbe, startBridge.Id);
                }
                catch (Exception controlFailure)
                {
                    _controlIdentity = null;
                    TeamForgeRecoveryUx.Record("host_retention", "control_unavailable",
                        $"Host retention across Assembly Reload is unavailable ({controlFailure.GetType().Name}).");
                }

                if (currentSettings.PreferredSeedPort != ready.seed.port)
                {
                    TeamForgeRecoveryUx.Record(
                        "host_collaboration",
                        "seed_port_fallback",
                        $"Preferred TCP {currentSettings.PreferredSeedPort} was unavailable; remembered TCP {ready.seed.port}.");
                    currentSettings.PreferredSeedPort = ready.seed.port;
                    currentSettings.SaveSettings();
                }

                if (ready.seed.port != preferredSeedPort && !TryPrepareWindowsLanFirewallInteractive(
                        currentSettings.ServerAddress,
                        exposedHost,
                        ready.seed.port,
                        out firewallError))
                {
                    await StopAfterInvalidHostReadyAsync(firewallError, ready.previousSessionArchived);
                    return;
                }

                // The owned Host Coordinator was verified using its actual
                // listener. Its published Guest address may require a NAT
                // hairpin or external DNS path that this Editor cannot dial.
                // Keep the signed Invite URL and saved settings unchanged;
                // only this verified Host's in-memory Editor connection uses
                // the same local listener as the Host/Seed control channel.
                if (!TeamForgeConnectionService.TryUseOwnedHostControlAddress(
                        exportedSettings.serverAddress,
                        exportedSettings.coordinatorListenHost,
                        out var localControlError))
                {
                    await StopAfterInvalidHostReadyAsync("Unity did not join the Host: " + localControlError,
                        ready.previousSessionArchived);
                    return;
                }

                if (!MatchesHostStartConfiguration(startBridge) || !launchRoute.Matches(currentSettings))
                {
                    await StopAfterInvalidHostReadyAsync(
                        "Host access or Project/Session configuration changed during startup.", ready.previousSessionArchived);
                    return;
                }

                _collaborationInvite = ready.bootstrapInvite;
                _baselineRevision = ready.baseline.revision;
                _readyBaseline = ready.baseline;
                _readyLaunchSettingsPath = launchPath;
                _retainedAccessCode = currentSettings.EffectiveAuthenticationToken;
                _processOwnershipState = ready.server.owned && ready.seed.owned
                    ? "verified_owned_coordinator_and_seed"
                    : "verified_reusable_teamforge_process";
                _healthIdentity = "protocol_v1_coordinator_and_direct_seed_ready";
                _consecutiveHealthFailures = 0;
                _detailBeforeHealthFailed = null;
                _detailBeforeAddressWent = null;
                _nextHealthCheckAt = EditorApplication.timeSinceStartup + HostHealthIntervalSeconds;
                _runningLanServerAddress = exportedSettings.serverAddress?.Trim() ?? string.Empty;
                _runningLanListenHost = exportedSettings.coordinatorListenHost?.Trim() ?? string.Empty;
                _runningLanSeedPort = ready.seed.port;
                _ownedHostRoute = launchRoute;
                currentSettings.HostedSessionId = exportedSettings.sessionId;
                currentSettings.HostedSessionDescriptorHash = ready.baseline.descriptorHash;
                currentSettings.SaveSettings();
                PinCheckpointPreview(launchPath, ready.baseline, exportedSettings.projectUuid);
                if (ready.previousSessionArchived)
                {
                    TeamForgeRecoveryUx.Record(
                        "host_collaboration",
                        "previous_session_archived",
                        "The previous collaboration Session was archived, not deleted, before the new Baseline started.");
                }
                SetState(TeamForgeHostFlowState.Ready,
                    T("Host Ready · Collaboration Invite copied · ", "준비됨 · 초대를 복사했습니다 · ") +
                    (string.IsNullOrWhiteSpace(currentSettings.EffectiveAuthenticationToken) ? string.Empty
                        : T("Guests also need the access code · ", "팀원에게 액세스 코드도 알려 주세요 · ")) +
                    T("Baseline revision ", "공유한 버전 ") + _baselineRevision +
                    (ready.previousSessionArchived ? T(" · previous Session archived", " · 지난 세션은 따로 보관함") : string.Empty));
                EditorGUIUtility.systemCopyBuffer = _collaborationInvite;
                TeamForgeConnectionService.Connect();
                TeamForgeDiagnostics.Info(
                    $"Host Ready at Baseline revision {_baselineRevision}. " +
                    "The signed Collaboration Invite was copied; credentials and private keys were not included.");
            }
            catch (TeamForgeRuntimeException exception)
            {
                TeamForgeConnectionService.ClearOwnedHostControlAddress();
                if (exception.Code == HostProtocolError || exception.Code == HostStopUnconfirmed)
                {
                    PresentHostTransportFailure(exception);
                    return;
                }
                if (exception.Code == HostCommitReplyTimeout)
                {
                    var recovery = TeamForgeRecoveryUx.FromStableCode(exception.Code);
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        $"{recovery.Title}\n{recovery.Message}", exception.Code, exception.Message);
                    return;
                }
                var message = $"{exception.Message} [{exception.Code}]";
                SetState(
                    TeamForgeHostFlowState.NeedsAction,
                    message,
                    exception.Code,
                    exception.Message);
                EditorUtility.DisplayDialog("TeamForge Host — Runtime", message, "OK");
            }
            catch (Exception exception)
            {
                TeamForgeConnectionService.ClearOwnedHostControlAddress();
                var message = $"Host flow failed ({exception.GetType().Name}). {exception.Message}";
                SetState(
                    TeamForgeHostFlowState.NeedsAction,
                    message,
                    null,
                    $"{exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                _workflowRunning = false;
                Changed?.Invoke();
            }
        }

        internal static string ReviewedHostedSession(string sessionId, string pinnedHash,
            string previousHash, bool firstPublish, string verifiedPreviousSessionId)
        {
            if (firstPublish || string.IsNullOrWhiteSpace(sessionId) ||
                !TeamForgeProjectValidation.TryValidateSha256(previousHash, "Previous Baseline", out _))
                return string.Empty;
            // An unpinned legacy name is only usable with actual prior Session
            // evidence from the exact approved generation, not merely its hash.
            return string.Equals(pinnedHash, previousHash, StringComparison.Ordinal) ||
                (string.IsNullOrEmpty(pinnedHash) && string.Equals(sessionId.Trim(), verifiedPreviousSessionId, StringComparison.Ordinal))
                ? sessionId.Trim() : string.Empty;
        }

        internal static bool CanStopCollaboration
        {
            get
            {
                // A recoverable Stop failure must not strand the original owner.
                // A missing or unusable bridge cannot acknowledge a retry; a
                // reattached runtime is stopped through its control channel.
                var bridge = _bridge;
                var controlAvailable = _control != null && _control.IsAlive;
                var bridgeUsable = bridge != null && !bridge.HasExited && !_bridgeRetiring &&
                                   !_bridgePipeSetupFailed && _bridgeResponseFailure == null;
                // A retained runtime with no attached channel is retried through
                // its recorded control identity, never by starting a second Host.
                var retainedRetry = _bridge == null && _control == null && _bridgeMayOwnChildren;
                return !_workflowRunning &&
                    (State == TeamForgeHostFlowState.Ready ||
                     (State == TeamForgeHostFlowState.NeedsAction && _bridgeMayOwnChildren)) &&
                    (controlAvailable || bridgeUsable || retainedRetry);
            }
        }

        public static async void StopCollaboration()
        {
            if (CanStopCollaboration) await StopCollaborationAsync(isStartingAgain: false);
        }

        private static async Task StopCollaborationAsync(bool isStartingAgain)
        {
            _workflowRunning = true;
            ClearStandardError();
            SetState(TeamForgeHostFlowState.Stopping, T("Stopping the owned Seed and Coordinator cooperatively…", "협업 서버를 끄는 중…"));
            try
            {
                if (_bridge == null && _control == null && !await TryAttachRetainedControlForStopAsync())
                {
                    SetState(TeamForgeHostFlowState.NeedsAction,
                        "The retained Host runtime could not be reached to stop it. Its Coordinator or Seed may still " +
                        "hold the Host ports. Quit Unity to let the owner guard stop it, then start collaboration again.",
                        HostControlUnavailable,
                        "No authenticated retained-runtime control channel answered this Editor's own record.");
                    return;
                }
                var stopped = await SendAsync("stop", new Arguments(), 15000);
                if (!IsIdle(stopped))
                {
                    FailFrom(stopped);
                    return;
                }

                var firewallCleanupError = string.Empty;
                var settings = TeamForgeConnectionService.Settings;
                settings.EnsureDefaults();
                if (!isStartingAgain && TeamForgeWindowsFirewall.IsSupportedPlatform && settings.RemoveLanFirewallRulesOnStop)
                {
                    if (TeamForgeWindowsFirewall.TryRemoveLanRules(out var firewallError))
                    {
                        TeamForgeRecoveryUx.Record(
                            "host_collaboration",
                            "lan_firewall_removed_on_stop",
                            "Named TeamForge Coordinator/Seed LAN firewall rules removed after owned listeners stopped.");
                    }
                    else
                    {
                        firewallCleanupError = string.IsNullOrWhiteSpace(firewallError)
                            ? "Windows Firewall cleanup did not complete."
                            : firewallError;
                        TeamForgeRecoveryUx.Record(
                            "host_collaboration",
                            "lan_firewall_cleanup_failed",
                            firewallCleanupError);
                    }
                }

                TeamForgeConnectionService.Disconnect();
                _collaborationInvite = string.Empty;
                _baselineRevision = 0;
                _readyBaseline = null;
                _readyLaunchSettingsPath = string.Empty;
                _retainedAccessCode = null;
                ForgetRetainedRuntimeRecord();
                ReleaseRetainedRuntimeControl();
                _consecutiveHealthFailures = 0;
                _nextHealthCheckAt = 0;
                if (string.IsNullOrEmpty(firewallCleanupError))
                {
                    SetState(TeamForgeHostFlowState.Idle,
                        T("Collaboration stopped. Approved metadata and Project data were preserved.", "협업을 중지했습니다. Project 파일은 그대로 있습니다."));
                }
                else
                {
                    SetState(TeamForgeHostFlowState.Idle,
                        T("Collaboration stopped, but Windows LAN firewall cleanup needs attention.", "협업은 중지했지만 Windows 방화벽 규칙을 지우지 못했습니다."));
                    EditorUtility.DisplayDialog(
                        T("TeamForge — Windows LAN Firewall", "TeamForge: Windows 방화벽"),
                        T("Host collaboration is stopped, but its LAN firewall rules could not be removed automatically. A retained rule may still allow another listener on the same port. ",
                            "협업은 중지했지만 방화벽 규칙은 자동으로 지우지 못했습니다. 남은 규칙 때문에 같은 포트를 쓰는 다른 프로그램이 접속을 받을 수 있습니다. ") +
                        firewallCleanupError,
                        T("OK", "확인"));
                }
            }
            catch (TeamForgeRuntimeException exception) when (exception.Code == HostProtocolError ||
                                                               exception.Code == HostStopUnconfirmed)
            {
                PresentHostTransportFailure(exception);
            }
            catch (Exception exception)
            {
                var message = $"Cooperative stop needs attention ({exception.GetType().Name}).";
                SetState(
                    TeamForgeHostFlowState.NeedsAction,
                    message,
                    null,
                    $"{exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                _workflowRunning = false;
                Changed?.Invoke();
            }
        }

        private static bool TryPrepareHostNetworkInteractive(out string error)
        {
            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();
            if (!TeamForgeHostEndpointPolicy.TryValidateListenHost(settings.CoordinatorListenHost, out error))
            {
                return false;
            }

            var listenExposed = TeamForgeHostEndpointPolicy.IsExposedListenHost(settings.CoordinatorListenHost);
            if (listenExposed && string.IsNullOrWhiteSpace(settings.EffectiveAuthenticationToken))
            {
                if (!EditorUtility.DisplayDialog(
                        T("Generate a Host access code?", "액세스 코드를 만들까요?"),
                        T("This Host will accept LAN connections, which require authentication. " +
                            "Generate a unique access code locally? It will be saved only in this Project's " +
                            "UserSettings, and must be shared separately from the signed invitation. " +
                            "You can copy, show, or regenerate it under Manual connection settings.",
                            "다른 PC에서 접속하려면 액세스 코드가 필요합니다. 이 PC에서 새로 만들어 이 Project의 UserSettings에만 저장합니다. " +
                            "초대에는 들어가지 않으니 팀원에게 따로 알려 주세요. '수동 연결 설정'에서 언제든 보고 복사하거나 다시 만들 수 있습니다."),
                        T("Generate & Continue", "만들고 계속"),
                        T("Cancel", "취소")))
                {
                    error = "Host LAN start was cancelled. An access code is required for exposed listeners; " +
                            "use explicit loopback on both addresses for same-PC testing.";
                    return false;
                }
                if (TeamForgeConnectionSettings.TryAssignGeneratedHostAccessCodeIfMissing(settings))
                {
                    settings.SaveSettings();
                    TeamForgeDiagnostics.Info("A new Host access code was generated locally; the value is never logged.");
                }
            }

            if (listenExposed &&
                TeamForgeUriBuilder.TryValidateBaseAddress(settings.ServerAddress, out var current, out _) &&
                (TeamForgeHostEndpointPolicy.IsLoopbackHost(current.Host) ||
                 TeamForgeHostEndpointPolicy.IsWildcardHost(current.Host)))
            {
                if (!TeamForgeHostEndpointPolicy.TryDiscoverPreferredLanAddress(out var lanAddress, out error) ||
                    !TeamForgeHostEndpointPolicy.TryBuildAdvertisedAddress(
                        settings.ServerAddress,
                        lanAddress,
                        out var suggested,
                        out error))
                {
                    return false;
                }

                if (!EditorUtility.DisplayDialog(
                        T("Use this Host address for Guests?", "팀원이 접속할 주소로 쓸까요?"),
                        T("The saved Host address is local-only and Guests on a second PC cannot reach it. " +
                            $"TeamForge found {suggested}. Use it in the signed Collaboration Invite?\n\n",
                            $"저장된 주소는 이 PC에서만 통해서 다른 PC의 팀원이 접속할 수 없습니다. 이 PC의 주소 {suggested}을(를) 초대에 넣을까요?\n\n") +
                        OtherAddressesText(lanAddress) +
                        T("The Coordinator and direct Seed will listen for LAN connections, protected by the separately shared access code. " +
                            "This does not add Internet/NAT traversal.",
                            "같은 네트워크에 있고 액세스 코드를 아는 사람만 접속할 수 있습니다. 인터넷 너머의 팀원은 VPN 같은 방법이 따로 필요합니다."),
                        T("Use LAN Address", "이 주소 쓰기"),
                        T("Cancel", "취소")))
                {
                    error = "LAN Host start was cancelled before changing the advertised Host address.";
                    return false;
                }

                settings.ServerAddress = suggested;
                settings.SaveSettings();
            }
            else if (listenExposed && !TryReplaceFormerAddressInteractive(settings, out error))
            {
                return false;
            }

            if (!TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    settings.ServerAddress,
                    settings.CoordinatorListenHost,
                    settings.EffectiveAuthenticationToken,
                    out error))
            {
                return false;
            }

            return true;
        }

        // With a VPN on, the first one found can be the VPN's.
        private static string OtherAddressesText(string found)
        {
            if (!TeamForgeHostEndpointPolicy.TryDiscoverLanAddressChoices(out var choices, out _) || choices.Count < 2) return string.Empty;
            return T($"This PC has more than one:\n{ListOf(choices)}\n\nGuests must be in the same network as {found}. " +
                    "To use another one, for example without your VPN, cancel and choose it in Manual connection settings.\n\n",
                    $"이 PC에는 주소가 여러 개 있습니다.\n{ListOf(choices)}\n\n팀원은 {found}와(과) 같은 네트워크에 있어야 합니다. " +
                    "VPN이 아닌 주소처럼 다른 것을 쓰려면 취소하고 '수동 연결 설정'에서 고르세요.\n\n");
        }

        private static string ListOf(List<TeamForgeLanAddressChoice> choices) =>
            string.Join("\n", choices.ConvertAll(choice => $"{choice.Address}  ({choice.AdapterName})"));

        // This Editor reaches its own Host in any case. Only Guests would find
        // that the invitation names an address of yesterday's network.
        private static bool TryReplaceFormerAddressInteractive(TeamForgeConnectionSettings settings, out string error)
        {
            error = string.Empty;
            if (!TeamForgeUriBuilder.TryValidateBaseAddress(settings.ServerAddress, out var current, out _) ||
                current.Host == settings.KeptHostAddress ||
                !TeamForgeHostEndpointPolicy.TryDiscoverLanAddressChoices(out var choices, out _) ||
                !TeamForgeHostEndpointPolicy.IsNoLongerOfThisPc(current.Host, choices) ||
                !TeamForgeHostEndpointPolicy.TryDiscoverPreferredLanAddress(out var address, out _) ||
                !TeamForgeHostEndpointPolicy.TryBuildAdvertisedAddress(settings.ServerAddress, address, out var suggested, out _))
                return true;
            var answer = EditorUtility.DisplayDialogComplex(
                T("The Host address has changed", "이 PC의 주소가 바뀌었습니다"),
                T($"This PC no longer has the address {current.Host} that Guests would get. Its addresses now are:\n\n{ListOf(choices)}\n\n" +
                    $"Use {address}? To use another one, cancel and choose it in Manual connection settings.\n\n" +
                    "Everyone needs the new invitation then, also Guests who are still in the Session.",
                    $"팀원에게 알려 줄 주소 {current.Host}이(가) 이제 이 PC에 없습니다. 지금 있는 주소는 다음과 같습니다.\n\n{ListOf(choices)}\n\n" +
                    $"{address}을(를) 쓸까요? 다른 주소를 쓰려면 취소하고 '수동 연결 설정'에서 고르세요.\n\n" +
                    "주소를 바꾸면 지금 세션에 있는 팀원까지 모두 새 초대가 필요합니다."),
                T("Use " + address, address + " 쓰기"), T("Cancel", "취소"), T("Keep " + current.Host, current.Host + " 그대로"));
            if (answer == 1)
            {
                error = "Host start was cancelled before changing the Host address.";
                return false;
            }
            if (answer == 0) settings.ServerAddress = suggested;
            else settings.KeptHostAddress = current.Host;
            settings.SaveSettings();
            return true;
        }

        private static bool TryPrepareWindowsLanFirewallInteractive(
            string serverAddress,
            bool listenExposed,
            int seedPort,
            out string error)
        {
            error = string.Empty;
            if (!listenExposed || !TeamForgeWindowsFirewall.IsSupportedPlatform)
            {
                return true;
            }
            if (!TeamForgeUriBuilder.TryValidateBaseAddress(serverAddress, out var server, out error))
            {
                return false;
            }

            var coordinatorPort = server.Port;
            // Firewall rule installation is NOT proof that the selected LAN interface
            // uses the Private profile; detect mismatch before advertising Host Ready.
            if (System.Net.IPAddress.TryParse(server.Host, out var advertisedIp) &&
                advertisedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                if (TeamForgeWindowsFirewall.TryReadHostNetworkCategory(
                        advertisedIp.ToString(), out var category, out var categoryError))
                {
                    if (TeamForgeWindowsFirewall.IsPrivateRuleProfileMismatch(category))
                    {
                        TeamForgeRecoveryUx.Record(
                            "host_collaboration", "firewall_profile_mismatch",
                            "The advertised Host interface does not match TeamForge Private-only LAN rules.");
                        error = category == "Public"
                            ? "Host network is Public; TeamForge's Private/LocalSubnet firewall rules will not apply. " +
                              "On a trusted home/LAN network, change only this network in Windows Settings > Network & internet " +
                              "> Ethernet/Wi-Fi > Network profile type > Private, then Start Host again. " +
                              "Do not change untrusted public Wi-Fi to Private."
                            : "The selected Host interface is DomainAuthenticated, not Private. " +
                              "TeamForge's Private-only LAN rules do not apply; ask the network administrator " +
                              "for an approved connection method. No Public/Domain firewall exception was created.";
                        EditorUtility.DisplayDialog(T("TeamForge — Host network profile mismatch", "TeamForge: 네트워크 종류 때문에 팀원이 접속할 수 없습니다"),
                            category != "Public" ? error : T(error,
                                "지금 네트워크가 Windows에 '공용'으로 되어 있어 TeamForge의 방화벽 규칙이 적용되지 않습니다. 집이나 사무실처럼 믿을 수 있는 네트워크라면 " +
                                "Windows 설정 > 네트워크 및 인터넷 > 이더넷(또는 Wi-Fi) > 네트워크 프로필 유형을 '개인'으로 바꾸고 다시 시작하세요. " +
                                "카페 같은 공공 Wi-Fi는 '개인'으로 바꾸지 마세요."), T("OK", "확인"));
                        return false;
                    }
                }
                else
                {
                    // Unknown is not proof of open connectivity or a firewall block.
                    var proceed = EditorUtility.DisplayDialog(
                        T("TeamForge — Cannot verify Host network profile", "TeamForge: 네트워크 종류를 확인하지 못했습니다"),
                        T("Windows could not verify the network category of the advertised Host interface. " +
                            "TeamForge only creates Private/LocalSubnet rules; Guest connectivity remains unverified. " +
                            "Check the selected Host IP, VPN routes and active Windows network profile before sharing an invite. " +
                            categoryError + "\n\nContinue with Private-only firewall onboarding?",
                            "이 네트워크가 '개인'인지 '공용'인지 Windows에서 알아내지 못했습니다. TeamForge의 방화벽 규칙은 '개인' 네트워크에만 적용되므로 팀원이 접속하지 못할 수 있습니다. " +
                            "초대를 보내기 전에 주소, VPN, 네트워크 프로필을 확인해 주세요. " + categoryError + "\n\n그래도 계속할까요?"),
                        T("Continue", "계속"), T("Cancel Host", "취소"));
                    if (!proceed)
                    {
                        error = "Host start cancelled because the advertised interface profile was unverified.";
                        return false;
                    }
                }
            }

            var probeSucceeded = TeamForgeWindowsFirewall.TryProbeLanRules(
                coordinatorPort, seedPort, out var configured, out var probeError);
            if (probeSucceeded && configured)
            {
                return true;
            }

            var probeDetail = string.IsNullOrWhiteSpace(probeError)
                ? string.Empty
                : $"\n\nRule inspection detail: {probeError}";
            var choice = EditorUtility.DisplayDialogComplex(
                T("TeamForge — Windows LAN Firewall", "TeamForge: Windows 방화벽"),
                T($"LAN hosting uses TCP {coordinatorPort} for the Coordinator and TCP {seedPort} for direct Seed transfer.\n\n" +
                    "TeamForge can create two persistent inbound Windows Firewall rules limited to the Private profile and LocalSubnet. " +
                    "It does not use the bundled Node executable path, open the Public profile, or open a port range.\n\n" +
                    "Administrator approval is required once. TeamForge will not change your Windows network category.",
                    $"팀원이 이 PC에 접속하려면 TCP {coordinatorPort}번과 {seedPort}번 포트가 열려 있어야 합니다.\n\n" +
                    "TeamForge가 이 두 포트만 여는 방화벽 규칙을 만들 수 있습니다. '개인' 네트워크의 같은 서브넷에서 오는 접속만 받습니다.\n\n" +
                    "관리자 승인이 한 번 필요하고, Windows의 네트워크 종류는 바꾸지 않습니다.") + probeDetail,
                T("Configure Rules", "규칙 만들기"),
                T("Cancel Host", "취소"),
                T("Continue Without Changes", "그냥 계속"));

            if (choice == 0)
            {
                if (TeamForgeWindowsFirewall.TryInstallLanRules(coordinatorPort, seedPort, out error))
                {
                    TeamForgeRecoveryUx.Record("host_collaboration", "lan_firewall_configured",
                        $"Private/LocalSubnet TCP {coordinatorPort},{seedPort}");
                    return true;
                }
                error = "Windows LAN firewall rules were not configured. " + error;
                return false;
            }
            if (choice == 2)
            {
                TeamForgeRecoveryUx.Record("host_collaboration", "lan_firewall_skipped",
                    "User continued without TeamForge-managed Windows Firewall rules.");
                return true;
            }

            error = "LAN Host start was cancelled before Windows Firewall onboarding.";
            return false;
        }

        private static async Task StopAfterInvalidHostReadyAsync(string reason, bool previousSessionArchived)
        {
            TeamForgeConnectionService.ClearOwnedHostControlAddress();
            var confirmed = false;
            var cleanupDetail = "The original Host runtime did not report an idle Stop.";
            try
            {
                var stopped = await SendAsync("stop", new Arguments(), 15000);
                confirmed = stopped?.operation == "stop" && IsIdle(stopped) && !_bridgeMayOwnChildren;
            }
            catch (Exception exception)
            {
                // Do not replace the startup failure or expose raw transport details.
                cleanupDetail = $"The Host Stop request failed ({exception.GetType().Name}).";
            }

            _processOwnershipState = confirmed ? "idle" : "owned_runtime_cleanup_unconfirmed";
            _healthIdentity = confirmed ? "not_started" : "host_runtime_unavailable";
            var guidance = confirmed
                ? "The Host runtime confirmed Stop. Correct the startup problem before trying again."
                : "Host Stop was not confirmed. The Coordinator or Seed may still be running. " +
                  "Use Stop Collaboration if available. Otherwise copy diagnostics before closing this Editor; " +
                  "verify the previous Host stopped before starting again.";
            // Stop only shuts down the new runtime. It does not undo the archive reported by commitHost.
            var notice = previousSessionArchived ? "\n\n" + PreviousSessionArchiveNotice : string.Empty;
            SetState(TeamForgeHostFlowState.NeedsAction, $"{reason}\n\n{guidance}{notice}",
                diagnosticDetail: (confirmed ? reason : $"{reason}\n{HostStopUnconfirmed}: {cleanupDetail}") + notice);
        }

        private static async Task<bool> EnsureDependenciesAsync(Response inspection)
        {
            if (IsIdle(inspection))
            {
                return true;
            }
            var failure = FirstFailure(inspection);
            if (failure == null || !string.Equals(failure.action, "repair_dependencies", StringComparison.Ordinal))
            {
                FailFrom(inspection);
                return false;
            }
            if (!EditorUtility.DisplayDialog(
                    T("TeamForge Dependencies", "TeamForge에 필요한 파일이 빠져 있습니다"),
                    T("The locked Server/Project Peer dependencies are not ready. Repair uses the committed lockfiles " +
                        "and does not start a Server or Seed.",
                        "협업 서버를 켜는 데 필요한 파일이 없거나 맞지 않습니다. 정해진 버전 그대로 다시 받을까요? 이 단계에서는 서버를 켜지 않습니다."),
                    T("Repair Dependencies", "다시 받기"),
                    T("Cancel", "취소")))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, "Dependency repair was cancelled.");
                return false;
            }
            var repaired = await SendAsync("repairDependencies", new Arguments { confirmed = true }, 120000);
            if (!IsIdle(repaired))
            {
                FailFrom(repaired);
                return false;
            }
            return true;
        }

        private static bool TryWriteLaunchSettings(
            out string destination, out TeamForgeProjectPeerLaunchSettings exportedSettings, out string error)
        {
            exportedSettings = null;
            destination = Path.Combine(CurrentProjectRoot(), "teamforge-project-peer.launch.json");
            if (!TeamForgeProjectService.TryBuildLaunchSettingsJson(out var json, out error))
            {
                return false;
            }
            try
            {
                if (File.Exists(destination))
                {
                    var existing = File.ReadAllText(destination, Encoding.UTF8);
                    if (!SameButForTheSession(existing, json) &&
                        !EditorUtility.DisplayDialog(
                            T("Update TeamForge Launch Settings?", "시작 설정 파일을 새로 쓸까요?"),
                            T("The existing secret-free launch settings differ from the current saved Project/session. " +
                                "Replace them before planning this Host Publish?",
                                "Project 폴더의 시작 설정 파일이 지금 설정과 다릅니다. 지금 설정으로 바꾸고 계속할까요? 이 파일에는 비밀 정보가 없습니다."),
                            T("Update Settings", "바꾸고 계속"),
                            T("Cancel", "취소")))
                    {
                        error = "Launch-settings update was cancelled.";
                        return false;
                    }
                }
                File.WriteAllText(destination, json + Environment.NewLine, new UTF8Encoding(false));
                exportedSettings = JsonUtility.FromJson<TeamForgeProjectPeerLaunchSettings>(json);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = $"Launch settings could not be written ({exception.GetType().Name}).";
                return false;
            }
        }

        // Every start names a new Session. That alone is nothing to ask about.
        internal static bool SameButForTheSession(string existing, string json)
        {
            if (string.Equals(existing.Trim(), json.Trim(), StringComparison.Ordinal)) return true;
            const string sessionId = "(\"sessionId\"\\s*:\\s*)\"[^\"\\\\]*\"";
            return string.Equals(Regex.Replace(existing.Trim(), sessionId, "$1\"\""), Regex.Replace(json.Trim(), sessionId, "$1\"\""), StringComparison.Ordinal);
        }

        private static void PollHostHealth()
        {
            if (_editorShuttingDown || State != TeamForgeHostFlowState.Ready) return;
            var bridge = _bridge;
            if (_control == null && bridge == null) return;
            if (bridge != null && bridge.HasExited)
            {
                MarkUnexpectedBridgeExit(bridge);
                return;
            }
            if (_workflowRunning || _healthCheckRunning ||
                EditorApplication.timeSinceStartup < _nextHealthCheckAt)
            {
                return;
            }

            _nextHealthCheckAt = EditorApplication.timeSinceStartup + HostHealthIntervalSeconds;
            _ = PollHostHealthAsync();
        }

        private static async Task PollHostHealthAsync()
        {
            _healthCheckRunning = true;
            try
            {
                // Backend health can spend up to the frozen 10 s Coordinator deadline after
                // proving the owned Seed. Keep the UI deadline outside that bound.
                var response = await SendAsync("health", new Arguments(), 15000);
                var healthy = string.Equals(response?.state, "host_ready", StringComparison.Ordinal) &&
                              response.server != null && response.server.ready &&
                              response.seed != null && response.seed.ready &&
                              response.baseline != null && response.baseline.revision == _baselineRevision;
                if (healthy)
                {
                    _consecutiveHealthFailures = 0;
                    if (_detailBeforeHealthFailed != null) SetState(TeamForgeHostFlowState.Ready, _detailBeforeHealthFailed);
                    _detailBeforeHealthFailed = null;
                    _healthIdentity = "protocol_v1_coordinator_and_direct_seed_ready";
                    await NoteFormerAddressAsync();
                    return;
                }

                if (!IsHealthLost(HostHealthRecoverySeconds)) return;

                var failure = FirstFailure(response);
                var code = string.IsNullOrWhiteSpace(failure?.rawCode)
                    ? "host_direct_peer_unavailable"
                    : failure.rawCode;
                var detail = string.IsNullOrWhiteSpace(failure?.message)
                    ? "Host health no longer proves the exact Direct Seed advertisement."
                    : failure.message;
                RevokeStaleReady(code, detail);
            }
            catch (TeamForgeRuntimeException exception) when (exception.Code == HostProtocolError)
            {
                if (State == TeamForgeHostFlowState.Ready) PresentHostTransportFailure(exception);
            }
            catch (Exception exception)
            {
                if (IsHealthLost(HostHealthSilenceSeconds))
                {
                    RevokeStaleReady(
                        "host_direct_peer_unavailable",
                        $"Host health check failed ({exception.GetType().Name}). {exception.Message}");
                }
            }
            finally
            {
                _healthCheckRunning = false;
            }
        }

        // A PC that slept or changed its network can have another address. This Editor does not notice,
        // and Guests only see that nobody answers.
        private static async Task NoteFormerAddressAsync()
        {
            if (EditorApplication.timeSinceStartup < _nextAddressCheckAt) return;
            _nextAddressCheckAt = EditorApplication.timeSinceStartup + AddressCheckIntervalSeconds;
            var settings = TeamForgeConnectionService.Settings;
            if (!TeamForgeUriBuilder.TryValidateBaseAddress(settings.ServerAddress, out var current, out _) || current.Host == settings.KeptHostAddress) return;
            var host = current.Host;
            // Windows takes a while to list its adapters.
            var isGone = await Task.Run(() => TeamForgeHostEndpointPolicy.TryDiscoverLanAddressChoices(out var choices, out _) &&
                TeamForgeHostEndpointPolicy.IsNoLongerOfThisPc(host, choices));
            if (State != TeamForgeHostFlowState.Ready || isGone == (_detailBeforeAddressWent != null)) return;
            var before = _detailBeforeAddressWent;
            _detailBeforeAddressWent = isGone ? Detail : null;
            SetState(TeamForgeHostFlowState.Ready, !isGone ? before : TeamForgeEditorLanguage.UseKorean()
                ? $"이 PC의 주소가 바뀌어 팀원이 접속할 수 없습니다. 팀원은 {host}(으)로 접속하는데, 이 PC에는 이제 그 주소가 없습니다. " +
                  "원래 네트워크로 돌아가거나, 협업을 멈췄다가 다시 시작해서 새 초대를 보내세요."
                : $"This PC has another address now, so teammates cannot reach it: they connect to {host}. " +
                  "Go back to the former network, or stop the collaboration, start it again and send the new invitation.");
        }

        private static bool IsHealthLost(double seconds)
        {
            var now = EditorApplication.timeSinceStartup;
            if (++_consecutiveHealthFailures == 1) _healthFailingSince = now;
            if (_consecutiveHealthFailures < HostHealthFailuresBeforeRevoke) return false;
            if (now - _healthFailingSince >= seconds) return true;
            if (_detailBeforeHealthFailed == null && State == TeamForgeHostFlowState.Ready)
            {
                _detailBeforeHealthFailed = _detail;
                SetState(TeamForgeHostFlowState.Ready, T("The Host is checking the Project's files again, as after this PC slept. " +
                    "You can go on working. New Guests can receive the Project once this is done.",
                    "PC가 절전에서 깬 뒤처럼 Project 파일을 다시 확인하고 있습니다. 작업은 계속해도 됩니다. 새 팀원은 확인이 끝난 뒤 Project를 받을 수 있습니다."));
            }
            return false;
        }

        private static void RevokeStaleReady(string code, string diagnosticDetail)
        {
            if (State != TeamForgeHostFlowState.Ready) return;
            _detailBeforeHealthFailed = null;
            _collaborationInvite = string.Empty;
            _baselineRevision = 0;
            _processOwnershipState = "owned_runtime_health_unproven";
            _healthIdentity = "direct_seed_unavailable";
            TeamForgeConnectionService.Disconnect();
            var recovery = TeamForgeRecoveryUx.FromStableCode(code);
            SetState(
                TeamForgeHostFlowState.NeedsAction,
                $"{recovery.Title}\n{recovery.Message}\n\n{T("Code", "코드")}: {code}",
                code,
                diagnosticDetail);
        }

        private static Failure FirstFailure(Response response)
        {
            if (HasFailureIdentity(response?.failure)) return response.failure;
            if (response?.failures != null)
            {
                foreach (var candidate in response.failures)
                {
                    if (HasFailureIdentity(candidate)) return candidate;
                }
            }
            if (response?.failure != null) return response.failure;
            return response?.failures != null && response.failures.Length > 0 ? response.failures[0] : null;
        }

        private static bool HasFailureIdentity(Failure failure)
        {
            return failure != null &&
                   (!string.IsNullOrWhiteSpace(failure.rawCode) ||
                    !string.IsNullOrWhiteSpace(failure.kind) ||
                    !string.IsNullOrWhiteSpace(failure.message) ||
                    !string.IsNullOrWhiteSpace(failure.action));
        }

        private static bool IsIdle(Response response)
        {
            return response != null && string.Equals(response.state, "idle", StringComparison.Ordinal);
        }

        private static void FailFrom(Response response)
        {
            var failure = FirstFailure(response);
            var code = string.IsNullOrWhiteSpace(failure?.rawCode)
                ? "host_operation_failed"
                : failure.rawCode;
            var recovery = TeamForgeRecoveryUx.FromStableCode(code);
            var message = failure == null
                ? recovery.Message
                : $"{recovery.Title}\n{recovery.Message}\n\n{T("Code", "코드")}: {code}";
            if (failure != null && string.Equals(failure.kind, "source_changed", StringComparison.Ordinal))
            {
                message += T(" Start Collaboration again to create and approve a fresh review.", " '협업 시작'을 다시 눌러 바뀐 내용을 확인하세요.");
            }
            if (string.Equals(code, "port_conflict", StringComparison.Ordinal) ||
                string.Equals(code, "lifecycle_identity_mismatch", StringComparison.Ordinal))
            {
                _processOwnershipState = "unknown_listener_not_terminated";
                _healthIdentity = "unverified_or_incompatible_listener";
            }
            if (failure?.previousSessionArchived == true)
            {
                message += "\n\n" + PreviousSessionArchiveNotice;
            }
            var backendDetail = FormatHostFailureDetail(failure);
            SetState(
                TeamForgeHostFlowState.NeedsAction,
                message,
                code,
                backendDetail);
            EditorUtility.DisplayDialog("TeamForge Host", message, T("OK", "확인"));
        }

        private static string FormatHostFailureDetail(Failure failure)
        {
            var message = string.IsNullOrWhiteSpace(failure?.message)
                ? "Host orchestrator did not provide a failure message."
                : failure.message;
            // Only show fixed known identifiers from this same operation. Do
            // not echo arbitrary remote input as an apparently trusted stage.
            switch (failure?.stage)
            {
                case "validate_approved_review":
                case "prepare_host_endpoint":
                case "start_coordinator":
                case "read_coordinator_baseline":
                case "restore_approved_baseline":
                case "verify_existing_baseline":
                case "start_or_publish_seed":
                case "verify_seed_registration":
                case "create_collaboration_invite":
                case "finalize_host_ready":
                    return "Host stage: " + failure.stage + "\n" + message;
                default:
                    return message;
            }
        }

        internal static string BuildHostDiagnosticDetail(string backendDetail, string bridgeStandardError)
        {
            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(backendDetail))
            {
                builder.Append(backendDetail.Trim());
            }
            if (!string.IsNullOrWhiteSpace(bridgeStandardError))
            {
                if (builder.Length > 0) builder.AppendLine();
                builder.AppendLine("Bridge stderr:");
                builder.Append(bridgeStandardError.Trim());
            }
            return TeamForgeRecoveryUx.SanitizeDiagnosticText(builder.ToString());
        }

        private static void SetState(
            TeamForgeHostFlowState state,
            string detail,
            string code = null,
            string diagnosticDetail = null)
        {
            if (State != state) _lanDiagnosticGeneration += 1;
            if (state != TeamForgeHostFlowState.Ready)
            {
                ClearCheckpointPreview();
                _ownedHostRoute = default;
                _runningLanServerAddress = string.Empty;
                _runningLanListenHost = string.Empty;
                _runningLanSeedPort = 0;
            }
            State = state;
            _detail = detail ?? string.Empty;
            if (state == TeamForgeHostFlowState.NeedsAction)
            {
                _errorCode = string.IsNullOrWhiteSpace(code) ? "host_needs_action" : code;
                _diagnosticDetail = TeamForgeRecoveryUx.SanitizeDiagnosticText(
                    string.IsNullOrWhiteSpace(diagnosticDetail) ? _detail : diagnosticDetail);
                _failureGeneration += 1;
            }
            else
            {
                _errorCode = "none";
                _diagnosticDetail = string.Empty;
            }
            TeamForgeRecoveryUx.Record("host_" + state, _errorCode, _detail);
            Changed?.Invoke();
        }

        private static string CurrentProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }
    }
}
