using System;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEditor;

namespace EunSung.TeamForge
{
    // From the button to a Session that Guests can join. Each step says itself why it cannot go on.
    public static partial class TeamForgeHostFlow
    {
        // What the steps leave for the ones after them.
        private sealed class HostStart
        {
            internal Process Bridge;
            internal string LaunchPath;
            internal TeamForgeProjectPeerLaunchSettings Settings;
            internal Response Plan;
            // The last hosted Session as the settings had it when the plan was made.
            internal string HostedId;
            internal string HostedHash;
            // Empty for a new Session.
            internal string ContinuedSessionId;
            internal OwnedHostRoute Route;
            internal int PreferredSeedPort;
            internal bool IsExposed;
            internal string JoinCode;
            internal bool ComponentPropertySync;
            internal bool ComponentStructureSync;
            internal bool PrimitiveTemplateSync;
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
                var start = new HostStart();
                if (!await PrepareProjectAsync(start) || !await PlanAsync(start) || !ReviewInteractive(start) || !SettleInteractive(start)) return;
                var ready = await PublishAsync(start);
                if (ready == null) return;
                await LearnControlAsync(start.Bridge);
                if (await AcceptAsync(start, ready)) ShowReady(start, ready);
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

        // The network, the runtime, and a saved Project that compiles.
        private static async Task<bool> PrepareProjectAsync(HostStart start)
        {
            SetState(TeamForgeHostFlowState.Preflighting, T("Checking Host network and access policy…", "네트워크와 액세스 코드를 확인하는 중…"));
            if (!TryPrepareHostNetworkInteractive(out var networkError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, networkError);
                return false;
            }

            SetState(TeamForgeHostFlowState.Preflighting, T("Checking runtime and locked dependencies…", "필요한 파일이 다 있는지 확인하는 중…"));
            await EnsureBridgeForHostStartAsync();
            start.Bridge = _bridge;
            var initial = await SendAsync("inspect", new Arguments());
            if (!await EnsureDependenciesAsync(initial))
            {
                return false;
            }

            if (!TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out var saveError, includeOtherLoadedScenes: true))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                return false;
            }
            AssetDatabase.SaveAssets();
            if (!FixesFileNamesInteractive(out saveError) || !TryCheckSavedScenesForPublish(out saveError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                return false;
            }
            if (!TeamForgeQuickStartUtility.TryEnsureProjectSetup(true, out var setupError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, setupError);
                return false;
            }

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                SetState(TeamForgeHostFlowState.NeedsAction, T("Unity is still compiling or importing. Start again when it is done.", "Unity가 아직 컴파일하거나 가져오는 중입니다. 끝나면 다시 시작하세요."));
                return false;
            }
            if (EditorUtility.scriptCompilationFailed && !ConfirmsCompileErrors())
            {
                SetState(TeamForgeHostFlowState.NeedsAction, T("Fix the compile errors in the Console, then start again.", "Console의 컴파일 오류를 고친 뒤 다시 시작하세요."));
                return false;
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
                    return false;
                }
            }
            return true;
        }

        // What would be sent. Nothing is yet.
        private static async Task<bool> PlanAsync(HostStart start)
        {
            if (!TryWriteLaunchSettings(out start.LaunchPath, out start.Settings, out var setupError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, setupError);
                return false;
            }
            var inspected = await SendAsync("inspect", new Arguments { launchSettingsPath = start.LaunchPath });
            if (!IsIdle(inspected))
            {
                FailFrom(inspected);
                return false;
            }
            SetState(TeamForgeHostFlowState.Preflighting, T("Reading the Project's files. A large Project takes some minutes the first time…", "Project 파일을 읽는 중입니다. 큰 Project는 처음에 몇 분 걸립니다…"));
            var settings = TeamForgeConnectionService.Settings;
            start.HostedId = settings.HostedSessionId;
            start.HostedHash = settings.HostedSessionDescriptorHash;
            var plan = start.Plan = await SendAsync("planHost", new Arguments {
                launchSettingsPath = start.LaunchPath,
                previousHostedSessionId = string.IsNullOrEmpty(start.HostedHash) ? start.HostedId : string.Empty,
            }, HostProjectReadMilliseconds);
            if (!string.Equals(plan.state, "awaiting_publish_confirmation", StringComparison.Ordinal) ||
                plan.review == null)
            {
                FailFrom(plan);
                return false;
            }
            return true;
        }

        // The user sees it and chooses.
        private static bool ReviewInteractive(HostStart start)
        {
            var review = start.Plan.review;
            SetState(TeamForgeHostFlowState.AwaitingPublishConfirmation,
                review.reuseExistingBaseline
                    ? T("Review the existing approved Baseline before starting its verified Seed.", "바뀐 파일이 없습니다. 열린 창에서 시작할지 골라 주세요.")
                    : T("Review the saved source changes before publishing.", "열린 창에서 무엇을 보내는지 확인해 주세요."));
            var lastSessionId = ReviewedHostedSession(start.HostedId, start.HostedHash,
                start.Plan.previousBaselineDescriptorHash, review.firstPublish, start.Plan.verifiedPreviousSessionId);
            start.ContinuedSessionId = string.Empty;
            var legacySession = string.IsNullOrEmpty(start.HostedHash);
            var recoveryText = lastSessionId.Length == 0 ? string.Empty :
                ContinueSessionText(review, TeamForgeAssetEditService.Knows(start.Settings.projectId, lastSessionId));
            if (lastSessionId.Length != 0 && legacySession)
                recoveryText = T("Older settings did not record the original Baseline. A saved Session with this name exists in approved revision ",
                    "이전 설정에는 원래 공유 버전이 기록되어 있지 않습니다. 같은 이름의 저장된 세션이 현재 승인된 버전 ") +
                    start.Plan.previousBaselineRevision + T(". Check that this is the work you want to continue.\n\n",
                        "에 있습니다. 이어서 할 작업이 맞는지 확인하세요.\n\n") + recoveryText;
            var continueTitle = legacySession
                ? T("Continue a saved Session in this Baseline?", "현재 공유 버전의 저장된 세션을 이어서 할까요?")
                : T("Continue the last Session?", "지난 세션을 이어서 할까요?");
            bool approved;
            if (review.lfsMissing > 0 && !review.reuseExistingBaseline)
            {
                // A new Baseline containing unresolved LFS pointers is not
                // publishable. The prior approved Session is independent.
                if (lastSessionId.Length == 0)
                {
                    var recovery = TeamForgeRecoveryUx.FromStableCode("git_lfs_source_unhydrated");
                    var detail = recovery.Message + LfsMissingText(review);
                    SetState(TeamForgeHostFlowState.NeedsAction, detail, "git_lfs_source_unhydrated", detail);
                    EditorUtility.DisplayDialog(recovery.Title, detail, T("OK", "확인"));
                    return false;
                }
                approved = EditorUtility.DisplayDialog(
                    continueTitle,
                    T("A new Baseline cannot be shared until the actual files are downloaded. Continuing uses the last approved Baseline; it does not download or repair these files.\n\n",
                      "실제 파일을 받기 전에는 새 버전을 공유할 수 없습니다. 이어서 하기는 지난 승인된 버전으로 열며, 이 파일을 받거나 복구하지는 않습니다.\n\n") +
                    recoveryText,
                    T("Continue Session", "이어서 하기"), T("Cancel", "취소"));
                if (approved) start.ContinuedSessionId = lastSessionId;
            }
            else if (lastSessionId.Length != 0)
            {
                var choice = EditorUtility.DisplayDialogComplex(continueTitle,
                    recoveryText, T("Continue Session", "이어서 하기"), T("Cancel", "취소"), T("Start New Session", "새 세션 시작"));
                approved = choice != 1;
                if (choice == 0) start.ContinuedSessionId = lastSessionId;
            }
            else
            {
                approved = EditorUtility.DisplayDialog(
                    review.reuseExistingBaseline
                        ? T("TeamForge Existing Baseline Review", "TeamForge: 바뀐 파일 없음")
                        : T("TeamForge Publish Review", "TeamForge: 보낼 파일 확인"),
                    PublishReviewText(review) + (!review.firstPublish &&
                        !string.IsNullOrWhiteSpace(start.HostedId) && lastSessionId.Length == 0
                        ? "\n\n" + T("The last Session could not be verified for this approved Baseline. This does not establish that it was lost. Starting now will not resume it. To recover it, cancel, stop any previous owned Host, use a matching TeamForge Editor and runtime, and review again.",
                            "지난 세션이 현재 승인된 버전과 일치하는지 확인하지 못했습니다. 세션이 사라졌다는 뜻은 아닙니다. 지금 시작하면 이전 세션을 이어서 열지 않습니다. 복구하려면 취소하고 이전 호스트를 종료한 뒤 같은 버전의 TeamForge Editor 패키지와 런타임으로 다시 확인하세요.")
                        : string.Empty),
                    review.reuseExistingBaseline ? T("Start Existing Baseline", "시작") : T("Publish & Start", "공유하고 시작"),
                    T("Cancel", "취소"));
            }
            if (!approved)
            {
                SetState(TeamForgeHostFlowState.Idle, review.reuseExistingBaseline
                    ? T("Host start cancelled; no Coordinator registry was changed.", "취소했습니다. 바뀐 것은 없습니다.")
                    : T("Publish cancelled; no Baseline was sent.", "취소했습니다. 보낸 파일은 없습니다."));
                return false;
            }
            return true;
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

        // The last looks before anything listens.
        private static bool SettleInteractive(HostStart start)
        {
            var currentSettings = TeamForgeConnectionService.Settings;
            currentSettings.EnsureDefaults();
            if (!string.Equals(currentSettings.HostedSessionId, start.HostedId, StringComparison.Ordinal) ||
                !string.Equals(currentSettings.HostedSessionDescriptorHash, start.HostedHash, StringComparison.Ordinal))
            {
                SetState(TeamForgeHostFlowState.NeedsAction,
                    T("The last hosted Session changed during review. Start collaboration again.",
                        "검토 중 지난 호스트 세션 정보가 바뀌었습니다. 다시 협업을 시작하세요."));
                return false;
            }
            if (start.ContinuedSessionId.Length != 0)
            {
                // It has the Project files that it started from. What was saved since goes to
                // teammates like any work done without a connection.
                start.Plan.review.reuseExistingBaseline = true;
                // Not in the launch settings file: the review was for the file as it is.
                start.Settings.sessionId = currentSettings.SessionId = start.ContinuedSessionId;
                currentSettings.SaveSettings();
            }
            start.Route = new OwnedHostRoute(start.Settings.projectId, start.Settings.sessionId,
                start.Settings.realtimePath);
            start.PreferredSeedPort = currentSettings.PreferredSeedPort;

            SetState(TeamForgeHostFlowState.Starting,
                start.Plan.review.reuseExistingBaseline
                    ? T("Starting the verified Coordinator and re-arming it from the signed approved Baseline…", "협업 서버를 켜는 중…")
                    : T("Starting the verified Coordinator, safely re-arming if required, publishing, and starting its Seed…", "협업 서버를 켜고 Project를 공유할 준비를 하는 중…"));
            if (!TeamForgeJoinCode.TryCreateFresh(out start.JoinCode, out var codeError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction,
                    "The realtime session invite could not be prepared before Host start. " + codeError);
                return false;
            }
            // Settings may have changed while the review dialog was open.
            if (!MatchesHostStartConfiguration(start.Bridge) || !start.Route.Matches(currentSettings))
            {
                SetState(TeamForgeHostFlowState.NeedsAction,
                    "Host access or Project/Session configuration changed during review. Start collaboration again.");
                return false;
            }
            // The owned Coordinator enables exactly what this Editor offers,
            // so it never refuses the Host's own connection.
            TeamForgeConnectionService.ResolveComponentOffers(
                out start.ComponentPropertySync, out start.ComponentStructureSync, out start.PrimitiveTemplateSync);
            // The plan reads files on disk. A Scene can become dirty during
            // the asynchronous inspection/review without changing that fingerprint.
            if (!TryCheckSavedScenesForPublish(out var saveError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, saveError);
                return false;
            }
            // Before anything listens. Windows asks about a program that listens without a rule,
            // and closing that question blocks the program, whatever rule comes after it.
            start.IsExposed = TeamForgeHostEndpointPolicy.IsExposedListenHost(currentSettings.CoordinatorListenHost);
            if (!TryPrepareWindowsLanFirewallInteractive(currentSettings.ServerAddress, start.IsExposed, start.PreferredSeedPort, out var firewallError))
            {
                SetState(TeamForgeHostFlowState.NeedsAction, firewallError);
                return false;
            }
            return true;
        }

        // Null when there is no Host that a Guest could use. Both last-hosted values stay
        // unchanged until a new Ready is validated, so an aborted request leaves verified pins
        // intact; unpinned legacy names must be rechecked on the next review.
        private static async Task<Response> PublishAsync(HostStart start)
        {
            var ready = await SendAsync("commitHost", new Arguments
            {
                planId = start.Plan.planId,
                reviewFingerprint = start.Plan.reviewFingerprint,
                confirmation = "PUBLISH",
                realtimeJoinCode = start.JoinCode,
                requireRealtimeBootstrap = true,
                preferredSeedPort = start.PreferredSeedPort,
                componentPropertySync = start.ComponentPropertySync,
                componentStructureSync = start.ComponentStructureSync,
                primitiveTemplateSync = start.PrimitiveTemplateSync,
                continueSessionId = start.ContinuedSessionId,
                onlyThisSession = true,
            }, HostProjectReadMilliseconds / 2);
            if (!string.Equals(ready.state, "host_ready", StringComparison.Ordinal) ||
                ready.server == null || !ready.server.ready || ready.seed == null || !ready.seed.ready ||
                ready.baseline == null || string.IsNullOrWhiteSpace(ready.invite))
            {
                FailFrom(ready);
                return null;
            }
            if (!TeamForgeProjectValidation.TryValidateSha256(ready.baseline.descriptorHash, "Host Ready Baseline", out _) ||
                !string.Equals(ready.baseline.projectUuid, start.Settings.projectUuid, StringComparison.Ordinal) ||
                ((start.ContinuedSessionId.Length != 0 || start.Plan.review.reuseExistingBaseline) &&
                    !string.IsNullOrEmpty(start.Plan.previousBaselineDescriptorHash) &&
                    !string.Equals(ready.baseline.descriptorHash, start.Plan.previousBaselineDescriptorHash, StringComparison.Ordinal)))
            {
                await StopAfterInvalidHostReadyAsync("The Host did not return the expected approved Baseline identity. The last recovery record was preserved.",
                    ready.previousSessionArchived);
                return null;
            }
            if (!LooksLikeCollaborationInvite(ready.bootstrapInvite))
            {
                await StopAfterInvalidHostReadyAsync(
                    "The signed Collaboration Invite was missing. No transfer-only invite was exposed as Host Ready.",
                    ready.previousSessionArchived);
                return null;
            }
            if (ready.seed.port < 1 || ready.seed.port > 65535)
            {
                await StopAfterInvalidHostReadyAsync("The Direct Seed did not report a valid bound TCP port.",
                    ready.previousSessionArchived);
                return null;
            }
            return ready;
        }

        private static async Task LearnControlAsync(Process bridge)
        {
            // Learn the retained-runtime control identity before Ready. A
            // bridge that cannot prove one keeps the pre-existing single-
            // domain lifetime instead of claiming reattach support.
            try
            {
                var controlProbe = await SendAsync("control", new Arguments(), 10000);
                CaptureHostControlIdentity(controlProbe, bridge.Id);
            }
            catch (Exception controlFailure)
            {
                _controlIdentity = null;
                TeamForgeRecoveryUx.Record("host_retention", "control_unavailable",
                    $"Host retention across Assembly Reload is unavailable ({controlFailure.GetType().Name}).");
            }
        }

        // The port that it got, and this Editor's own way to it.
        private static async Task<bool> AcceptAsync(HostStart start, Response ready)
        {
            var currentSettings = TeamForgeConnectionService.Settings;
            if (currentSettings.PreferredSeedPort != ready.seed.port)
            {
                TeamForgeRecoveryUx.Record(
                    "host_collaboration",
                    "seed_port_fallback",
                    $"Preferred TCP {currentSettings.PreferredSeedPort} was unavailable; remembered TCP {ready.seed.port}.");
                currentSettings.PreferredSeedPort = ready.seed.port;
                currentSettings.SaveSettings();
            }

            if (ready.seed.port != start.PreferredSeedPort && !TryPrepareWindowsLanFirewallInteractive(
                    currentSettings.ServerAddress,
                    start.IsExposed,
                    ready.seed.port,
                    out var firewallError))
            {
                await StopAfterInvalidHostReadyAsync(firewallError, ready.previousSessionArchived);
                return false;
            }

            // The owned Host Coordinator was verified using its actual
            // listener. Its published Guest address may require a NAT
            // hairpin or external DNS path that this Editor cannot dial.
            // Keep the signed Invite URL and saved settings unchanged;
            // only this verified Host's in-memory Editor connection uses
            // the same local listener as the Host/Seed control channel.
            if (!TeamForgeConnectionService.TryUseOwnedHostControlAddress(
                    start.Settings.serverAddress,
                    start.Settings.coordinatorListenHost,
                    out var localControlError))
            {
                await StopAfterInvalidHostReadyAsync("Unity did not join the Host: " + localControlError,
                    ready.previousSessionArchived);
                return false;
            }

            if (!MatchesHostStartConfiguration(start.Bridge) || !start.Route.Matches(currentSettings))
            {
                await StopAfterInvalidHostReadyAsync(
                    "Host access or Project/Session configuration changed during startup.", ready.previousSessionArchived);
                return false;
            }
            return true;
        }

        private static void ShowReady(HostStart start, Response ready)
        {
            var currentSettings = TeamForgeConnectionService.Settings;
            _collaborationInvite = ready.bootstrapInvite;
            _baselineRevision = ready.baseline.revision;
            _readyBaseline = ready.baseline;
            _readyLaunchSettingsPath = start.LaunchPath;
            _retainedAccessCode = currentSettings.EffectiveAuthenticationToken;
            _processOwnershipState = ready.server.owned && ready.seed.owned
                ? "verified_owned_coordinator_and_seed"
                : "verified_reusable_teamforge_process";
            _healthIdentity = "protocol_v1_coordinator_and_direct_seed_ready";
            _consecutiveHealthFailures = 0;
            _detailBeforeHealthFailed = null;
            _detailBeforeAddressWent = null;
            _nextHealthCheckAt = EditorApplication.timeSinceStartup + HostHealthIntervalSeconds;
            _runningLanServerAddress = start.Settings.serverAddress?.Trim() ?? string.Empty;
            _runningLanListenHost = start.Settings.coordinatorListenHost?.Trim() ?? string.Empty;
            _runningLanSeedPort = ready.seed.port;
            _ownedHostRoute = start.Route;
            currentSettings.HostedSessionId = start.Settings.sessionId;
            currentSettings.HostedSessionDescriptorHash = ready.baseline.descriptorHash;
            currentSettings.SaveSettings();
            PinCheckpointPreview(start.LaunchPath, ready.baseline, start.Settings.projectUuid);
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
    }
}
