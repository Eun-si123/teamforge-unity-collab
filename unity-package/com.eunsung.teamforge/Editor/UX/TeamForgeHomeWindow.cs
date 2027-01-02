using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge
{
    public sealed partial class TeamForgeHomeWindow : EditorWindow
    {
        private const string PendingJoinCodeKey = "EunSung.TeamForge.PendingJoin.Code";
        private const string PendingJoinProjectUuidKey = "EunSung.TeamForge.PendingJoin.ProjectUuid";
        private const string PendingJoinExpiryTicksKey = "EunSung.TeamForge.PendingJoin.ExpiryTicks";
        private static readonly TimeSpan PendingJoinLifetime = TimeSpan.FromMinutes(15);

        private Label _roleLabel;
        private Label _headline;
        private Label _detail;
        private Label _hierarchyDelayNotice;
        private Label _projectValue;
        private Label _sessionValue;
        private Label _membersValue;
        private Label _healthValue;
        private TextField _inviteCodeField;
        private Button _startButton;
        private Button _joinButton;
        private Button _connectCurrentButton;
        private Button _copyInviteButton;
        private Button _copyProjectInviteButton;
        private Button _copyGuestShareButton;
        private Button _saveProjectInviteButton;
        private Button _stopHostButton;
        private VisualElement _checkpointPreviewCard;
        private Button _checkpointPreviewButton;
        private Label _checkpointPreviewSummary;
        private ScrollView _checkpointPreviewFiles;
        private Label _checkpointPreviewPaths;
        private TeamForgeHostFlow.Review _displayedCheckpointReview;
        private TextField _hostAccessCodeField;
        private readonly List<Action<bool>> _configurationRefresh = new List<Action<bool>>();
        private Button _copyHostAccessCodeButton;
        private Button _generateHostAccessCodeButton;
        private bool _editingHostAccessCode;
        private Label _hostFlowStatus;
        private HelpBox _ownershipLockNotice;
        private Button _leaveButton;
        private Button _fixButton;
        private Label _recoveryCodeValue;
        private Button _rejoinButton;
        private Label _technicalDetailValue;
        private string _lastRecoveryCode = "none";
        private string _lastRecoveryDetail = string.Empty;
        private string _lastRecoveryRole = "Guest";
        private string _lastRecoveryOperation = "guest_join";
        private double _nextRefreshAt;
        private double _nextDoctorAt;
        private string _doctorSummary = "Checking…";
        private TeamForgeHostLanDiagnosticsView _lanDiagnostics;

        [MenuItem("Window/TeamForge/Collaboration", priority = 100)]
        public static void Open()
        {
            var window = GetWindow<TeamForgeHomeWindow>();
            window.titleContent = new GUIContent("TeamForge");
            window.minSize = new Vector2(430, 560);
        }

        [InitializeOnLoadMethod]
        private static void RestorePendingInviteWindowAfterProjectSwitch()
        {
            EditorApplication.delayCall += () =>
            {
                if (HasPendingInviteForCurrentProject())
                {
                    Open();
                }
            };
        }

        private void OnEnable()
        {
            TeamForgeConnectionService.Changed += Refresh;
            TeamForgeHierarchySyncService.SeedReplyDelayChanged += RefreshHierarchyDelayNotice;
            TeamForgeProjectService.Changed += Refresh;
            TeamForgePresenceService.Registry.Changed += Refresh;
            TeamForgeHostFlow.Changed += Refresh;
            TeamForgeSharedPackages.Changed += RefreshSharedPackages;
            TeamForgeSharedScripts.Changed += RefreshSharedScripts;
            TeamForgeSharedDeletes.Changed += RefreshSharedDeletes;
            TeamForgeDifferences.Changed += RefreshDifferences;
            TeamForgeHierarchySyncService.StoppedChanged += Refresh;
        }

        private void OnDisable()
        {
            _lanDiagnostics?.Dispose();
            _lanDiagnostics = null;
            TeamForgeConnectionService.Changed -= Refresh;
            TeamForgeHierarchySyncService.SeedReplyDelayChanged -= RefreshHierarchyDelayNotice;
            TeamForgeProjectService.Changed -= Refresh;
            TeamForgePresenceService.Registry.Changed -= Refresh;
            TeamForgeHostFlow.Changed -= Refresh;
            TeamForgeSharedPackages.Changed -= RefreshSharedPackages;
            TeamForgeSharedScripts.Changed -= RefreshSharedScripts;
            TeamForgeSharedDeletes.Changed -= RefreshSharedDeletes;
            TeamForgeDifferences.Changed -= RefreshDifferences;
            TeamForgeHierarchySyncService.StoppedChanged -= Refresh;
        }

        public void CreateGUI()
        {
            _lanDiagnostics?.Dispose();
            _lanDiagnostics = null;
            var retainedInvite = _inviteCodeField?.value ?? string.Empty;
            var restoredPendingInvite = false;
            if (string.IsNullOrWhiteSpace(retainedInvite) && TryTakePendingInviteForCurrentProject(out var pendingInvite))
            {
                retainedInvite = pendingInvite;
                restoredPendingInvite = true;
            }

            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();

            rootVisualElement.Clear();
            _configurationRefresh.Clear();
            rootVisualElement.style.paddingLeft = 12;
            rootVisualElement.style.paddingRight = 12;
            rootVisualElement.style.paddingTop = 10;
            rootVisualElement.style.paddingBottom = 10;

            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexGrow = 1;
            rootVisualElement.Add(scroll);

            AddTitle(scroll);
            AddStatus(scroll);
            AddSharedPackages(scroll);
            AddSharedScripts(scroll);
            AddSharedDeletes(scroll);
            AddDifferences(scroll);

            AddHosting(scroll);
            AddJoining(scroll, retainedInvite);
            AddOwnSession(scroll, settings);
            AddHealth(scroll);
            AddDeveloperShortcuts(scroll);
            AddManualConnection(scroll, settings);

            var security = new HelpBox(
                T(
                    "Invites do not contain Bearer tokens or private keys. A mismatched Project is never forced; TeamForge offers a safe matching-Project/Bootstrap recovery flow before connecting.",
                    "초대 코드에는 Bearer 토큰이나 개인 키가 들어가지 않습니다. 프로젝트가 다르면 정체성을 강제로 바꾸지 않고, 연결 전에 안전한 일치 프로젝트 선택/Bootstrap 복구 절차를 제공합니다."),
                HelpBoxMessageType.Info);
            security.style.marginTop = 8;
            scroll.Add(security);

            RefreshDoctorNow();
            Refresh();
            if (restoredPendingInvite)
            {
                EditorApplication.delayCall += () =>
                {
                    if (this != null)
                    {
                        ShowNotification(new GUIContent(T(
                            "Matching Project opened · invite restored",
                            "일치하는 프로젝트 열림 · 초대 코드 복원됨")));
                    }
                };
            }
        }

        private void AddTitle(VisualElement scroll)
        {
            var header = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            scroll.Add(header);
            var title = new Label("TeamForge");
            title.style.fontSize = 22;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.flexGrow = 1;
            header.Add(title);
            _roleLabel = new Label();
            _roleLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.Add(_roleLabel);

            AddLanguageSelector(scroll);

            var subtitle = new Label(T(
                "Start, invite, and collaborate. Technical settings stay out of the normal path.",
                "세션을 시작하거나 초대 코드로 참가해 협업하세요. 일반 사용에서는 기술 설정을 숨겨 둡니다."));
            subtitle.style.whiteSpace = WhiteSpace.Normal;
            subtitle.style.marginBottom = 10;
            scroll.Add(subtitle);
        }

        private void AddStatus(VisualElement scroll)
        {
            var statusCard = Card(scroll);
            _headline = new Label();
            _headline.style.fontSize = 16;
            _headline.style.whiteSpace = WhiteSpace.Normal;
            _headline.style.unityFontStyleAndWeight = FontStyle.Bold;
            statusCard.Add(_headline);
            _detail = new Label();
            _detail.style.whiteSpace = WhiteSpace.Normal;
            _detail.style.marginTop = 4;
            statusCard.Add(_detail);
            _hierarchyDelayNotice = new Label();
            _hierarchyDelayNotice.style.whiteSpace = WhiteSpace.Normal;
            _hierarchyDelayNotice.style.marginTop = 4;
            statusCard.Add(_hierarchyDelayNotice);
            _rejoinButton = new Button(TeamForgeHierarchySyncService.RejoinNow) { text = T("Connect again", "다시 연결") };
            _rejoinButton.style.marginTop = 6;
            _rejoinButton.style.display = DisplayStyle.None;
            LargeFlexButton(statusCard, _rejoinButton);
            var changes = new Button(TeamForgeTeammateChangesWindow.Open)
            {
                text = T("Teammates' changes", "팀원이 바꾼 것 보기"),
                tooltip = T("Lists who changed what in your open Scenes, and can take it back.", "열어 둔 Scene에서 누가 무엇을 바꿨는지 보고, 되돌릴 수 있습니다."),
                style = { alignSelf = Align.FlexStart, marginTop = 6 },
            };
            statusCard.Add(changes);
        }

        private void AddHosting(VisualElement scroll)
        {
            Section(
                scroll,
                T("Start or join", "시작 또는 참가"),
                T(
                    "Host: Start Collaboration preflights, reviews, explicitly publishes, starts the protected Server/Seed, and copies one signed Collaboration Invite. Guest TF1 session joining remains below.",
                    "호스트: 협업 시작은 보호된 서버/Seed를 시작하고 서명된 협업 초대 하나를 자동으로 복사합니다. 참가자: 아래에 TF1… 초대 코드를 붙여넣고 초대로 참가를 누르세요. 저장된 세션 연결은 초대 코드 입력칸을 사용하지 않습니다."));

            var startRow = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            scroll.Add(startRow);
            _startButton = new Button(StartCollaboration)
            {
                text = T("Start Collaboration", "협업 시작"),
                tooltip = T(
                    "Runs the saved-source Publish Review and starts collaboration only after explicit Publish & Start approval.",
                    "이 프로젝트용 새 세션을 만들고 현재 에디터를 연결한 뒤 안전한 초대 코드를 클립보드에 복사합니다."),
            };
            LargeFlexButton(startRow, _startButton);

            _hostFlowStatus = new Label();
            _hostFlowStatus.style.whiteSpace = WhiteSpace.Normal;
            _hostFlowStatus.style.marginTop = 5;
            scroll.Add(_hostFlowStatus);

            var hostReadyActions = new VisualElement
            {
                style = { flexDirection = FlexDirection.Row, marginTop = 4 },
            };
            scroll.Add(hostReadyActions);
            _copyProjectInviteButton = new Button(CopyProjectTransferInvite)
            {
                text = T("Copy Guest Launcher Invite", "Guest Launcher 초대 복사"),
                tooltip = T(
                    "Copies the one signed Host Ready invite used by the standalone Guest Launcher.",
                    "독립 실행형 Guest Launcher에서 사용하는 Host Ready 서명 초대 하나를 복사합니다."),
            };
            _saveProjectInviteButton = new Button(SaveProjectTransferInvite)
            {
                text = T("Save Guest Launcher Invite", "Guest Launcher 초대 저장"),
                tooltip = T(
                    "Saves the signed, credential-free Collaboration Invite to a selected JSON file.",
                    "서명되고 자격 증명이 없는 협업 초대를 선택한 JSON 파일에 저장합니다."),
            };
            _stopHostButton = new Button(TeamForgeHostFlow.StopCollaboration)
            {
                text = T("Stop Collaboration", "협업 중지"),
                tooltip = T(
                    "Stops only the WP2-owned Seed and Coordinator. Approved metadata and Project data are preserved.",
                    "WP2가 소유한 Seed와 Coordinator만 중지합니다. 승인된 메타데이터와 프로젝트 데이터는 보존됩니다."),
            };
            AddFlexButton(hostReadyActions, _copyProjectInviteButton);
            AddFlexButton(hostReadyActions, _saveProjectInviteButton);
            AddFlexButton(hostReadyActions, _stopHostButton);

            var optionalShareRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 4 } };
            scroll.Add(optionalShareRow);
            _copyGuestShareButton = new Button(CopyGuestShareWithAccessCode)
            {
                text = T("Copy invite + code (sensitive)", "초대 + 코드 함께 복사 (민감)"),
                tooltip = T(
                    "Optional: copies the signed invite and reusable Host access code together in plaintext. A warning and explicit approval are required.",
                    "선택 사항: 서명 초대와 재사용 가능한 호스트 액세스 코드를 평문으로 함께 복사합니다. 경고 및 명시적 동의가 필요합니다."),
            };
            AddFlexButton(optionalShareRow, _copyGuestShareButton);

            AddCheckpointPreview(scroll);
        }

        private void AddJoining(VisualElement scroll, string invite)
        {
            _inviteCodeField = new TextField(T("TF1 session code (Unity Editor)", "TF1 세션 코드 (Unity Editor)"))
            {
                value = invite,
                isDelayed = false,
                tooltip = T(
                    "Paste the TF1… code copied by the host. Invite codes do not contain the Bearer token or private keys.",
                    "호스트가 복사한 TF1… 코드를 붙여넣으세요. 초대 코드에는 Bearer 토큰이나 개인 키가 들어가지 않습니다."),
            };
            _inviteCodeField.style.marginTop = 8;
            scroll.Add(_inviteCodeField);

            var inviteActions = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 4 } };
            scroll.Add(inviteActions);
            var pasteInviteButton = new Button(PasteInviteFromClipboard)
            {
                text = T("Paste", "붙여넣기"),
                tooltip = T(
                    "Copies the current system clipboard into the invite field. This does not connect yet.",
                    "현재 시스템 클립보드 내용을 초대 코드 입력칸에 넣습니다. 이 단계에서는 아직 연결하지 않습니다."),
            };
            // The invite field is already locked while collaboration owns the connection;
            // pasting into it must not stage an invite that the current session cannot use.
            _configurationRefresh.Add(enabled => pasteInviteButton.SetEnabled(enabled));
            _joinButton = new Button(JoinInvite)
            {
                text = T("Join Invite", "초대로 참가"),
                tooltip = T(
                    "Validates the invite, Project identity, and saved Scene baseline before connecting.",
                    "연결 전에 초대 코드, 프로젝트 정체성, 저장된 Scene 기준 상태가 일치하는지 검사합니다."),
            };
            AddFlexButton(inviteActions, pasteInviteButton);
            AddFlexButton(inviteActions, _joinButton);

            var inviteSafety = new HelpBox(
                T(
                    "A session invite connects collaborators; it does not silently replace Project files. If this Editor has a different Project identity, TeamForge will help you choose the matching host Project or open Project Bootstrap guidance.",
                    "세션 초대는 협업 세션에 연결하는 기능이며 프로젝트 파일을 몰래 덮어쓰지 않습니다. 현재 에디터의 프로젝트 정체성이 다르면 TeamForge가 일치하는 호스트 프로젝트를 선택하거나 Project Bootstrap 안내로 이동하도록 도와줍니다."),
                HelpBoxMessageType.Info);
            inviteSafety.style.marginTop = 5;
            scroll.Add(inviteSafety);
        }

        private void AddOwnSession(VisualElement scroll, TeamForgeConnectionSettings settings)
        {
            var connectedActions = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 8 } };
            scroll.Add(connectedActions);
            _connectCurrentButton = new Button(ConnectCurrentSession)
            {
                text = T("Connect Saved Session", "저장된 세션 연결"),
                tooltip = T(
                    "Reconnects using the Project ID and Session ID already saved in this Unity Project. It does NOT read the invite field or clipboard.",
                    "이 Unity 프로젝트에 이미 저장된 Project ID와 Session ID로 다시 연결합니다. 초대 코드 입력칸이나 클립보드는 사용하지 않습니다."),
            };
            _leaveButton = new Button(LeaveSession)
            {
                text = T("Leave", "나가기"),
                tooltip = T("Disconnects this Editor from TeamForge.", "현재 에디터의 TeamForge 연결을 끊습니다."),
            };
            AddFlexButton(connectedActions, _connectCurrentButton);
            AddFlexButton(connectedActions, _leaveButton);

            var userName = new TextField(T("Your name", "내 이름"))
            {
                value = settings.UserName,
                isDelayed = true,
                tooltip = T(
                    "Display name shown to other collaborators in this session. It is sent when this Editor connects.",
                    "이 세션의 다른 협업자에게 표시되는 이름입니다. 이 에디터가 연결할 때 전송됩니다."),
            };
            userName.style.marginTop = 8;
            // The name travels in the connection hello, so a live edit would only desync the
            // field from the name this session already announced. Match the Advanced window,
            // which locks its User Name field for the same reason, and restore late edits.
            RegisterDelayedConfigurationEdit(userName, () => settings.UserName, value =>
            {
                settings.UserName = value;
                settings.SaveSettings();
            });
            TrackConfigurationField(userName, () => settings.UserName);
            scroll.Add(userName);

            Section(
                scroll,
                T("Session", "세션"),
                T(
                    "Shows the local Project identity, saved session, and how many collaborators are connected to this exact session.",
                    "현재 로컬 프로젝트 정체성, 저장된 세션, 그리고 이 정확한 세션에 연결된 협업자 수를 표시합니다."));
            _projectValue = Row(scroll, T("Project", "프로젝트"));
            _sessionValue = Row(scroll, T("Session", "세션"));
            _membersValue = Row(scroll, T("People", "인원"));
        }

        private void AddHealth(VisualElement scroll)
        {
            Section(
                scroll,
                T("Health", "상태 점검"),
                T(
                    "TeamForge Doctor checks safe local prerequisites. Warnings can be inspected without weakening Project or Scene identity checks.",
                    "TeamForge Doctor가 안전한 로컬 사전 조건을 점검합니다. 프로젝트/Scene 정체성 검사를 약화시키지 않고 경고를 확인할 수 있습니다."));
            var healthCard = Card(scroll);
            _healthValue = new Label { enableRichText = false };
            _healthValue.style.whiteSpace = WhiteSpace.Normal;
            healthCard.Add(_healthValue);
            var healthActions = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 6 } };
            healthCard.Add(healthActions);
            _fixButton = new Button(FixSafeIssues)
            {
                text = T("Fix Safe Issues", "안전한 문제 수정"),
                tooltip = T(
                    "Attempts only safe automatic fixes such as missing local defaults. It does not bypass identity validation.",
                    "누락된 로컬 기본값처럼 안전하게 자동 수정할 수 있는 항목만 처리합니다. 정체성 검사를 우회하지 않습니다."),
            };
            AddFlexButton(healthActions, _fixButton);
            AddFlexButton(healthActions, new Button(CopyDoctorReport)
            {
                text = T("Copy Report", "보고서 복사"),
                tooltip = T(
                    "Copies a diagnostic report without stored authentication secrets.",
                    "저장된 인증 비밀정보를 제외한 진단 보고서를 복사합니다."),
            });

            if (TeamForgeWindowsFirewall.IsSupportedPlatform)
            {
                _lanDiagnostics = new TeamForgeHostLanDiagnosticsView(healthCard,
                    TeamForgeHostFlow.CaptureLanDiagnosticTarget,
                    TeamForgeHostFlow.HasPendingLanDiagnosticSettings, T);
            }

            var technicalDetails = new Foldout
            {
                text = T("Advanced / Technical Details", "고급 / 기술 세부 정보"),
                value = false,
                tooltip = T(
                    "Shows stable failure identity and copyable current-run diagnostics. Secrets are redacted.",
                    "안정적인 실패 식별자와 복사 가능한 현재 실행 진단을 표시합니다. 비밀정보는 제거됩니다."),
            };
            technicalDetails.style.marginTop = 8;
            scroll.Add(technicalDetails);
            _recoveryCodeValue = Row(technicalDetails, T("Stable code", "안정 코드"));
            _technicalDetailValue = Row(technicalDetails, T("Current detail", "현재 세부 정보"));
            _technicalDetailValue.style.whiteSpace = WhiteSpace.Normal;
            AddFlexButton(technicalDetails, new Button(CopyRecoveryDiagnostics)
            {
                text = T("Copy diagnostics", "진단 복사"),
                tooltip = T(
                    "Copies bounded current-run diagnostics without access codes, bearer tokens, or private keys.",
                    "액세스 코드, Bearer 토큰, 개인 키를 제외한 제한된 현재 실행 진단을 복사합니다."),
            });
        }

        private void AddDeveloperShortcuts(VisualElement scroll)
        {
            Section(
                scroll,
                T("Developer shortcuts", "개발자 바로가기"),
                T(
                    "Testing and advanced diagnostics. Normal collaborators usually do not need these controls.",
                    "테스트와 고급 진단 기능입니다. 일반 협업자는 보통 사용할 필요가 없습니다."));
            var devActions = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            scroll.Add(devActions);
            AddFlexButton(devActions, new Button(CreateQuickLab)
            {
                text = "Quick A/B/C Lab",
                tooltip = T(
                    "Creates the standard multi-Editor A/B/C test lab, including the late-join setup.",
                    "Late Join 구성을 포함한 표준 다중 에디터 A/B/C 테스트 랩을 만듭니다."),
            });
            AddFlexButton(devActions, new Button(TeamForgeTestLabWindow.Open)
            {
                text = "Test Lab",
                tooltip = T("Opens detailed TeamForge test-lab controls.", "TeamForge 테스트 랩의 상세 제어 화면을 엽니다."),
            });
            AddFlexButton(devActions, new Button(TeamForgeWindow.Open)
            {
                text = T("Advanced", "고급"),
                tooltip = T("Opens the full technical TeamForge window.", "전체 기술 설정이 있는 TeamForge 고급 창을 엽니다."),
            });
        }

        private void AddManualConnection(VisualElement scroll, TeamForgeConnectionSettings settings)
        {
            var advanced = new Foldout
            {
                text = T("Manual connection settings", "수동 연결 설정"),
                value = false,
                tooltip = T(
                    "Low-level saved connection values. Most users should use Start Collaboration or an invite instead.",
                    "저수준 연결 저장값입니다. 대부분의 사용자는 협업 시작 또는 초대 코드 참가를 사용하면 됩니다."),
            };
            advanced.style.marginTop = 10;
            scroll.Add(advanced);
            // A NeedsAction Host can still own a live Seed: explain the lock instead of
            // leaving every field greyed out without a reason.
            _ownershipLockNotice = new HelpBox(T(
                "This Editor may still own a running Host (Seed/Coordinator) whose stop is not confirmed. Confirm Stop Collaboration, or start a new Host after the old one exits, before changing connection settings.",
                "이 에디터가 아직 실행 중인 호스트(Seed/Coordinator)를 소유하고 있고 중지가 확인되지 않았을 수 있습니다. 연결 설정을 바꾸기 전에 협업 중지를 확인하거나, 기존 호스트가 종료된 뒤 새 호스트를 시작하세요."),
                HelpBoxMessageType.Warning);
            _ownershipLockNotice.style.display = DisplayStyle.None;
            advanced.Add(_ownershipLockNotice);
            AddHostAddress(advanced, settings);
            AddDelayedTextField(advanced, T("Coordinator listen address", "Coordinator 수신 주소"), () => settings.CoordinatorListenHost, value => settings.CoordinatorListenHost = value,
                T("0.0.0.0 accepts LAN connections and requires a Server access code. Use 127.0.0.1 only for explicit same-PC testing.", "0.0.0.0은 LAN 연결을 수신하며 서버 액세스 코드가 필요합니다. 명시적인 동일 PC 테스트에만 127.0.0.1을 사용하세요."));
            AddDelayedTextField(advanced, "Realtime Path", () => settings.RealtimePath, value => settings.RealtimePath = value,
                T("WebSocket path used by realtime collaboration.", "실시간 협업에 사용하는 WebSocket 경로입니다."));
            AddDelayedTextField(advanced, "Project ID", () => settings.ProjectId, value => settings.ProjectId = value,
                T("Routing ID for the TeamForge Project. This is not the Project UUID identity.", "TeamForge 프로젝트의 라우팅 ID입니다. 프로젝트 UUID 정체성과는 다른 값입니다."));
            AddDelayedTextField(advanced, "Session ID", () => settings.SessionId, value => settings.SessionId = value,
                T("Exact collaboration session to reconnect to.", "다시 연결할 정확한 협업 세션 ID입니다."));
            AddAccessCode(advanced, settings);
            _copyInviteButton = new Button(CopyInvite)
            {
                text = T("Copy TF1 Session Code (Unity Editor)", "TF1 세션 코드 복사 (Unity Editor)"),
                tooltip = T(
                    "Advanced: copies only the TF1 realtime code for collaborators who already have the exact Project. It is not accepted by the standalone Guest Launcher.",
                    "고급: 정확한 프로젝트가 이미 있는 협업자용 TF1 실시간 코드만 복사합니다. 독립 실행형 Guest Launcher에서는 사용할 수 없습니다."),
            };
            advanced.Add(_copyInviteButton);
            if (TeamForgeWindowsFirewall.IsSupportedPlatform) AddFirewallCleanup(advanced, settings);
        }

        private void AddHostAddress(VisualElement advanced, TeamForgeConnectionSettings settings)
        {
            // This is the Host's advertised endpoint, NOT the Guest computer's IP.
            // Keep the entered value in settings so Host preflight cannot silently use a
            // previously saved endpoint after the user submits a malformed new address.
            var hostAddressField = new TextField(T(
                "Host address (Guests connect here)",
                "호스트 주소 (참가자가 접속할 주소)"))
            {
                value = settings.ServerAddress,
                isDelayed = true,
                tooltip = T(
                    "Use this Host PC's LAN address. Guests connect to it from their PCs; never enter a Guest PC address.",
                    "이 호스트 PC의 LAN 주소를 입력하세요. 참가자 PC의 주소가 아닙니다."),
            };
            var hostAddressError = new HelpBox(string.Empty, HelpBoxMessageType.Error);
            hostAddressError.style.display = DisplayStyle.None;
            RegisterDelayedConfigurationEdit(hostAddressField, () => settings.ServerAddress, value =>
            {
                TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
                settings.ServerAddress = value;
                settings.SaveSettings();
                if (TeamForgeUriBuilder.TryValidateBaseAddress(settings.ServerAddress, out _, out var addressError))
                {
                    hostAddressError.style.display = DisplayStyle.None;
                }
                else
                {
                    hostAddressError.text = addressError;
                    hostAddressError.style.display = DisplayStyle.Flex;
                }
            });
            TrackConfigurationField(hostAddressField, () => settings.ServerAddress);
            advanced.Add(hostAddressField);
            advanced.Add(hostAddressError);

            void SelectHostLanAddress(string selected)
            {
                if (!TrySelectHostLanAddress(settings.ServerAddress, selected, suggested =>
                {
                    TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
                    settings.ServerAddress = suggested;
                    settings.SaveSettings();
                    hostAddressField.SetValueWithoutNotify(suggested);
                    hostAddressError.style.display = DisplayStyle.None;
                    RefreshDoctorNow();
                }, out var selectionError) && !string.IsNullOrEmpty(selectionError))
                {
                    hostAddressError.text = selectionError;
                    hostAddressError.style.display = DisplayStyle.Flex;
                }
            }

            var adapterPicker = new Button(() =>
            {
                if (!CanEditConnectionConfiguration()) return;
                var menu = new GenericMenu();
                if (TeamForgeHostEndpointPolicy.TryDiscoverPreferredLanAddress(
                    out var automatic, out _))
                {
                    menu.AddItem(new GUIContent(T("Auto detect (current route)", "자동 감지 (현재 경로)") +
                        " · " + automatic), false, () => SelectHostLanAddress(automatic));
                }
                else
                {
                    menu.AddDisabledItem(new GUIContent(T(
                        "Automatic route unavailable", "자동 경로 감지 불가")));
                }

                if (TeamForgeHostEndpointPolicy.TryDiscoverLanAddressChoices(
                    out var choices, out var discoveryError))
                {
                    foreach (var choice in choices)
                    {
                        var address = choice.Address;
                        var description = choice.AdapterName + " (" + choice.AdapterType + ") · " + address;
                        menu.AddItem(new GUIContent(description.Replace('/', '／')), false,
                            () => SelectHostLanAddress(address));
                    }
                }
                else
                {
                    menu.AddDisabledItem(new GUIContent(discoveryError));
                }
                menu.ShowAsContext();
            })
            {
                text = T("Detect / choose Host network address", "호스트 네트워크 주소 감지 / 선택"),
                tooltip = T(
                    "Lists this Host PC's active IPv4 adapters, including VPNs. Selection only sets the Host address; it does not prove Guest reachability. An invalid old address resets the port to 5080.",
                    "이 호스트 PC의 활성 IPv4 어댑터(VPN 포함)를 표시합니다. 선택은 호스트 주소만 변경하며 참가자 연결 가능성을 보장하지 않습니다. 이전 주소가 잘못됐다면 포트를 5080으로 초기화합니다."),
            };
            _configurationRefresh.Add(enabled => adapterPicker.SetEnabled(enabled));
            advanced.Add(adapterPicker);
            advanced.Add(new HelpBox(T(
                "Detected addresses belong to this Host PC. Choose the adapter reachable by Guests; VPN and virtual adapters may not be reachable from every Guest.",
                "감지된 주소는 이 호스트 PC의 주소입니다. 참가자들이 연결할 수 있는 어댑터를 고르세요. VPN 및 가상 어댑터는 모든 참가자에게 연결되지 않을 수 있습니다."),
                HelpBoxMessageType.Info));
        }

        private void AddAccessCode(VisualElement advanced, TeamForgeConnectionSettings settings)
        {
            var token = new TextField(T("Server access code (Bearer Token)", "서버 액세스 코드 (Bearer Token)"))
            {
                value = settings.AuthenticationToken,
                isPasswordField = true,
                isDelayed = true,
                tooltip = T(
                    "Stored only in this Project's UserSettings. Join codes never include this value.",
                    "이 프로젝트의 UserSettings에만 저장됩니다. 초대 코드에는 이 값이 절대 포함되지 않습니다."),
            };
            RegisterDelayedConfigurationEdit(token, () => settings.AuthenticationToken, value =>
            {
                TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
                settings.AuthenticationToken = value;
                settings.SaveSettings();
                RefreshDoctorNow();
            });
            advanced.Add(token);
            _hostAccessCodeField = token;
            TrackConfigurationField(token, () => settings.AuthenticationToken);
            token.RegisterCallback<FocusInEvent>(_ => _editingHostAccessCode = true);
            token.RegisterCallback<FocusOutEvent>(_ => _editingHostAccessCode = false);

            var accessActions = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            advanced.Add(accessActions);
            var revealAccessCode = new Toggle(T("Show access code", "액세스 코드 표시"))
            {
                value = false,
                tooltip = T("Only reveals the code in this local Editor window.", "현재 에디터 창에서만 코드를 표시합니다."),
            };
            revealAccessCode.RegisterValueChangedCallback(evt =>
            {
                token.SetValueWithoutNotify(settings.AuthenticationToken);
                token.isPasswordField = !evt.newValue;
            });
            accessActions.Add(revealAccessCode);

            _copyHostAccessCodeButton = new Button(() =>
            {
                if (string.IsNullOrWhiteSpace(settings.AuthenticationToken)) return;
                GUIUtility.systemCopyBuffer = settings.AuthenticationToken;
                EditorUtility.DisplayDialog(T("Host access code copied", "액세스 코드를 복사했습니다"),
                    T("The reusable access code is now on your clipboard. Share it only with intended Guests " +
                        "through a trusted channel. It is not part of the signed invite.",
                        "같이 할 팀원에게만 메신저 같은 믿을 수 있는 방법으로 보내 주세요. 초대에는 이 코드가 들어 있지 않습니다."), T("OK", "확인"));
            })
            {
                text = T("Copy code", "코드 복사"),
                tooltip = T("Copies the reusable secret to the system clipboard on your command.", "직접 누를 때만 재사용 가능한 비밀 코드를 시스템 클립보드에 복사합니다."),
            };
            accessActions.Add(_copyHostAccessCodeButton);

            _generateHostAccessCodeButton = new Button(() =>
            {
                if (!CanEditConnectionConfiguration())
                {
                    EditorUtility.DisplayDialog(T("Leave collaboration first", "협업을 먼저 끝내 주세요"),
                        T("Stop the Host and leave the current session before changing its access code.",
                            "협업을 중지하고 세션에서 나간 뒤에 액세스 코드를 바꿀 수 있습니다."), T("OK", "확인"));
                    return;
                }
                TryRegenerateHostAccessCode(
                    !string.IsNullOrWhiteSpace(settings.AuthenticationToken),
                    () => EditorUtility.DisplayDialog(T("Regenerate Host access code?", "액세스 코드를 다시 만들까요?"),
                        T("This replaces the saved code and invalidates the old code for the next Host start. " +
                            "Guests will need the new code. Continue?",
                            "다음에 협업을 시작할 때부터 지금 코드는 쓸 수 없습니다. 팀원에게 새 코드를 다시 알려 줘야 합니다."), T("Regenerate", "다시 만들기"), T("Cancel", "취소")),
                    code =>
                    {
                        TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
                        settings.AuthenticationToken = code;
                        settings.SaveSettings();
                        token.SetValueWithoutNotify(settings.AuthenticationToken);
                        revealAccessCode.SetValueWithoutNotify(false);
                        token.isPasswordField = true;
                        RefreshDoctorNow();
                    });
            })
            {
                text = T("Generate / regenerate", "생성 / 재생성"),
                tooltip = T("Generate a strong code locally; never replaces an existing code without confirmation.", "강력한 코드를 로컬에서 생성하며 기존 코드 교체 전에는 확인합니다."),
            };
            accessActions.Add(_generateHostAccessCodeButton);
            var accessSafety = new HelpBox(T(
                "The code is kept in Project UserSettings, not in the signed invite. Revealing or copying it exposes a reusable credential. No-code LAN is not enabled.",
                "코드는 프로젝트 UserSettings에 저장되며 서명 초대에는 포함되지 않습니다. 표시하거나 복사하면 재사용 가능한 인증 정보가 노출됩니다. 인증 없는 LAN은 활성화되지 않습니다."),
                HelpBoxMessageType.Info);
            advanced.Add(accessSafety);
        }

        private void AddFirewallCleanup(VisualElement advanced, TeamForgeConnectionSettings settings)
        {
            var cleanupRow = new VisualElement();
            cleanupRow.style.flexDirection = FlexDirection.Row;
            cleanupRow.style.alignItems = Align.Center;

            var cleanupToggle = new Toggle(T(
                "Remove LAN firewall rules when Host stops",
                "호스트 중지 시 LAN 방화벽 규칙 제거"))
            {
                value = settings.RemoveLanFirewallRulesOnStop,
                tooltip = T(
                    "On: stop listeners first, then remove TeamForge's two named LAN rules. Off: keep the narrow Private/LocalSubnet rules for faster restart.",
                    "켜짐: 수신 리스너를 먼저 중지한 뒤 TeamForge의 이름 있는 LAN 규칙 두 개를 제거합니다. 꺼짐: 빠른 재시작을 위해 좁은 Private/LocalSubnet 규칙을 유지합니다."),
            };
            cleanupToggle.style.flexGrow = 1;
            cleanupToggle.RegisterValueChangedCallback(evt =>
            {
                settings.RemoveLanFirewallRulesOnStop = evt.newValue;
                settings.SaveSettings();
            });
            cleanupRow.Add(cleanupToggle);

            var cleanupInfo = new Button(ShowWindowsLanFirewallCleanupInfo)
            {
                text = "ⓘ",
                tooltip = T(
                    "Explain the security and UAC trade-off for firewall cleanup on Host stop.",
                    "호스트 중지 시 방화벽 정리의 보안/UAC 차이를 설명합니다."),
            };
            cleanupInfo.style.width = 30;
            cleanupInfo.style.minWidth = 30;
            cleanupInfo.style.marginLeft = 4;
            cleanupRow.Add(cleanupInfo);
            advanced.Add(cleanupRow);

            advanced.Add(new Button(RemoveWindowsLanFirewallRules)
            {
                text = T("Remove TeamForge LAN firewall rules", "TeamForge LAN 방화벽 규칙 제거"),
                tooltip = T(
                    "After stopping Host collaboration, removes only the two named TeamForge Coordinator/Seed LAN rules. Administrator approval is required when rules are present.",
                    "호스트 협업을 중지한 뒤 TeamForge가 만든 Coordinator/Seed LAN 규칙 두 개만 제거합니다. 규칙이 있으면 관리자 승인이 필요합니다."),
            });
        }

        private void Update()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now >= _nextDoctorAt)
            {
                _nextDoctorAt = now + 2.0;
                RefreshDoctorNow();
            }
            if (now < _nextRefreshAt) return;
            _nextRefreshAt = now + 0.5;
            Refresh();
        }

        private void AddLanguageSelector(VisualElement parent)
        {
            var languageRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.FlexEnd,
                    marginTop = 2,
                    marginBottom = 6,
                },
            };
            parent.Add(languageRow);

            var info = InfoLabel(T(
                "This is the language of the Collaboration home, its dialogs and what TeamForge says while you work. Auto follows the operating-system language when Korean is detected; otherwise it uses English.",
                "Collaboration 홈과 확인 창, 작업 중에 뜨는 알림에 쓰는 언어입니다. 자동은 운영체제가 한국어면 한국어를 사용하고, 그 외에는 영어를 사용합니다."));
            info.style.marginRight = 6;
            languageRow.Add(info);

            var choices = new List<string> { "Auto", "English", "한국어" };
            var saved = EditorPrefs.GetString(TeamForgeEditorLanguage.PreferenceKey, "Auto");
            var index = string.Equals(saved, "English", StringComparison.Ordinal) ? 1 :
                string.Equals(saved, "Korean", StringComparison.Ordinal) ? 2 : 0;
            var language = new PopupField<string>(T("Language", "언어"))
            {
                choices = choices,
                tooltip = T(
                    "Choose Auto, English, or Korean for the TeamForge home, its dialogs and notices.",
                    "TeamForge 홈과 확인 창, 알림의 언어를 자동, 영어, 한국어 중에서 선택합니다."),
            };
            language.SetValueWithoutNotify(choices[index]);
            language.style.minWidth = 170;
            language.RegisterValueChangedCallback(evt =>
            {
                var preference = evt.newValue == "한국어" ? "Korean" : evt.newValue == "English" ? "English" : "Auto";
                EditorPrefs.SetString(TeamForgeEditorLanguage.PreferenceKey, preference);
                SceneView.RepaintAll();
                EditorApplication.delayCall += RebuildLocalizedUi;
            });
            languageRow.Add(language);
        }

        private void RebuildLocalizedUi()
        {
            if (this == null) return;
            CreateGUI();
        }

        private void RefreshDoctorNow()
        {
            try
            {
                var results = TeamForgeDoctor.Run();
                _doctorSummary = TeamForgeDoctor.Summary(results, UseKorean()) + TeamForgeDoctor.ToReview(results, UseKorean());
            }
            catch (Exception exception)
            {
                _doctorSummary = T(
                    $"Doctor could not run ({exception.GetType().Name}).",
                    $"Doctor를 실행할 수 없습니다 ({exception.GetType().Name}).");
            }
            Refresh();
        }

        private void RefreshHierarchyDelayNotice()
        {
            if (_hierarchyDelayNotice == null) return;
            var show = TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                       TeamForgeHierarchySyncService.IsSeedReplyDelayed;
            _hierarchyDelayNotice.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            _hierarchyDelayNotice.text = show ? T(
                "The Hierarchy baseline reply is delayed. New Hierarchy edits are not being sent yet; keep your local changes.",
                "Hierarchy의 초기 상태에 대한 응답이 늦어지고 있습니다. 새 Hierarchy 변경은 아직 전송되지 않으니 로컬 변경을 보존하세요.") : string.Empty;
        }

        // Host readiness covers the Coordinator and Seed. The local Editor
        // can still be joining, have left, or be unable to share edits.
        internal static string ReadyHostHeadline(TeamForgeConnectionState state,
            bool hierarchyAndTransformAvailable, bool snapshotReady, bool korean)
        {
            if (state == TeamForgeConnectionState.Connected && hierarchyAndTransformAvailable && snapshotReady)
                return korean ? "✓ 호스트 준비 완료" : "✓ Host Ready";

            var editor = state switch
            {
                TeamForgeConnectionState.Connecting or TeamForgeConnectionState.Handshaking =>
                    korean ? "에디터 연결 중" : "Editor connecting",
                TeamForgeConnectionState.Reconnecting => korean ? "에디터 재연결 중" : "Editor reconnecting",
                TeamForgeConnectionState.Disconnecting => korean ? "에디터 연결 해제 중" : "Editor disconnecting",
                TeamForgeConnectionState.Faulted => korean ? "에디터 연결 실패" : "Editor connection failed",
                TeamForgeConnectionState.Connected when hierarchyAndTransformAvailable =>
                    korean ? "Hierarchy 준비 안 됨" : "Hierarchy not ready",
                TeamForgeConnectionState.Connected => korean ? "에디터 동기화 제한" : "Editor sync limited",
                _ => korean ? "에디터 오프라인" : "Editor offline",
            };
            return (korean ? "호스트 준비 완료 · " : "Host Ready · ") + editor;
        }

        internal static (string Headline, string Detail) ConnectedGuestStatus(
            bool hierarchyAvailable, bool transformAvailable, bool snapshotReady, string hierarchyStatus, bool korean)
        {
            string headline;
            if (!hierarchyAvailable || !transformAvailable)
                headline = korean ? "⚠ 연결됨 · 에디터 동기화 제한" : "⚠ Connected · Editor sync limited";
            else if (!snapshotReady)
                headline = korean ? "⚠ 협업 일부 준비됨" : "⚠ Collaboration partially ready";
            else
                headline = korean ? "● 협업 활성화됨" : "● Collaboration active";

            var unavailable = korean ? "사용 불가" : "unavailable";
            var hierarchy = hierarchyAvailable ? hierarchyStatus : unavailable;
            var transform = transformAvailable ? (korean ? "준비됨" : "ready") : unavailable;
            var prefix = hierarchyAvailable && !snapshotReady
                ? (korean ? "실시간: 연결됨 · " : "Realtime: connected · ") : string.Empty;
            return (headline, $"{prefix}Hierarchy: {hierarchy} · Transform: {transform}");
        }

        internal static (string Headline, string Detail) GuestConnectionProgress(
            TeamForgeConnectionState state, string lastError, bool korean)
        {
            // Leaving is intentional. A previous error must not look like a new connection attempt.
            if (state == TeamForgeConnectionState.Disconnecting)
                return korean
                    ? ("◐ 연결 해제 중…", "TeamForge가 협업 세션에서 나가고 있습니다.")
                    : ("◐ Disconnecting…", "TeamForge is leaving the collaboration session.");

            var reconnecting = state == TeamForgeConnectionState.Reconnecting;
            var headline = reconnecting
                ? (korean ? "◐ 재연결 대기 중…" : "◐ Waiting to reconnect…")
                : (korean ? "◐ 연결 중…" : "◐ Connecting…");
            if (!string.IsNullOrWhiteSpace(lastError))
                return (headline, TeamForgeQuickStartUtility.FriendlyConnectionError(lastError, korean));

            return (headline, reconnecting
                ? (korean ? "TeamForge가 협업 세션에 다시 연결할 때까지 기다리고 있습니다." : "TeamForge is waiting to retry the connection to the collaboration session.")
                : (korean ? "TeamForge가 협업 세션에 연결하고 있습니다." : "TeamForge is establishing the collaboration session."));
        }

        private void Refresh()
        {
            if (_headline == null) return;
            RefreshHierarchyDelayNotice();
            _lanDiagnostics?.Refresh();

            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();
            var descriptor = TeamForgeProjectService.Descriptor;
            var state = TeamForgeConnectionService.State;
            var connected = state == TeamForgeConnectionState.Connected;
            var busy = state == TeamForgeConnectionState.Connecting ||
                       state == TeamForgeConnectionState.Handshaking ||
                       state == TeamForgeConnectionState.Disconnecting ||
                       state == TeamForgeConnectionState.Reconnecting;

            var role = TeamForgeQuickStartUtility.TestLabRole();
            _roleLabel.text = string.IsNullOrWhiteSpace(role)
                ? string.Empty
                : T($"Test Lab · {role}", $"테스트 랩 · {role}");

            var isStopped = connected && TeamForgeHierarchySyncService.IsStopped;
            if (_rejoinButton != null) _rejoinButton.style.display = isStopped ? DisplayStyle.Flex : DisplayStyle.None;
            if (isStopped)
            {
                _headline.text = T("⚠ Objects are not shared now", "⚠ 오브젝트 공유가 멈췄습니다");
                _detail.text = TeamForgeHierarchySyncService.WhyStopped(UseKorean());
            }
            else if (TeamForgeHostFlow.State == TeamForgeHostFlowState.Ready)
            {
                _headline.text = ReadyHostHeadline(state,
                    TeamForgeConnectionService.HierarchySyncAvailable && TeamForgeConnectionService.TransformSyncAvailable,
                    connected && TeamForgeHierarchySyncService.SnapshotReady, UseKorean());
                // Below is the same detail of the Host.
                _detail.text = (connected && TeamForgeHierarchySyncService.SnapshotReady ? TeamForgeHierarchySyncService.StatusForUser(UseKorean()) : null) ??
                    TeamForgeHostFlow.Detail;
            }
            else if (TeamForgeHostFlow.IsBusy)
            {
                _headline.text = T("… Preparing Host", "… 호스트 준비 중");
                _detail.text = TeamForgeHostFlow.Detail;
            }
            else if (TeamForgeHostFlow.State == TeamForgeHostFlowState.NeedsAction)
            {
                _headline.text = T("⚠ Host needs attention", "⚠ 호스트 확인 필요");
                _detail.text = TeamForgeHostFlow.Detail;
            }
            else if (connected)
            {
                var status = ConnectedGuestStatus(
                    TeamForgeConnectionService.HierarchySyncAvailable, TeamForgeConnectionService.TransformSyncAvailable,
                    TeamForgeHierarchySyncService.SnapshotReady, TeamForgeHierarchySyncService.StatusSummary, UseKorean());
                _headline.text = status.Headline;
                _detail.text = TeamForgeConnectionService.HierarchySyncAvailable && TeamForgeConnectionService.TransformSyncAvailable &&
                    TeamForgeHierarchySyncService.SnapshotReady
                        ? TeamForgeHierarchySyncService.StatusForUser(UseKorean()) ??
                            T("What you change goes to your teammates right away.", "바꾸는 내용이 팀원에게 바로 전해집니다.") : status.Detail;
            }
            else if (busy)
            {
                var progress = GuestConnectionProgress(state, TeamForgeConnectionService.LastError, UseKorean());
                _headline.text = progress.Headline;
                _detail.text = progress.Detail;
            }
            else if (!string.IsNullOrWhiteSpace(TeamForgeConnectionService.LastError))
            {
                _headline.text = T("⚠ Needs attention", "⚠ 확인 필요");
                _detail.text = TeamForgeQuickStartUtility.FriendlyConnectionError(TeamForgeConnectionService.LastError, UseKorean());
            }
            else if (descriptor == null)
            {
                _headline.text = T("○ Ready to start", "○ 시작 준비됨");
                _detail.text = T(
                    "Start Collaboration will set up this Project automatically.",
                    "협업 시작을 누르면 이 프로젝트를 자동으로 설정합니다.");
            }
            else
            {
                _headline.text = T("○ Ready", "○ 준비됨");
                _detail.text = T(
                    "Start a new session, join with an invite code, or reconnect the saved session.",
                    "새 세션을 시작하거나 초대 코드로 참가하거나 저장된 세션에 다시 연결할 수 있습니다.");
            }

            _projectValue.text = descriptor == null
                ? T("Will be created automatically", "자동으로 생성 예정")
                : $"{settings.ProjectId} · {TeamForgeQuickStartUtility.ShortProjectIdentity()}";
            _sessionValue.text = string.IsNullOrWhiteSpace(settings.SessionId) ? "—" : settings.SessionId;
            _membersValue.text = connected
                ? T(
                    $"{TeamForgePresenceService.RemoteMembers().Count + 1} connected",
                    $"{TeamForgePresenceService.RemoteMembers().Count + 1}명 연결됨")
                : T("Offline", "오프라인");
            _healthValue.text = _doctorSummary;
            // Always show the *current* Host failure. An earlier Guest recovery action must
            // not mask it, and a retry/Ready transition must not retain an obsolete Host code.
            var hostState = TeamForgeHostFlow.State;
            if (hostState == TeamForgeHostFlowState.NeedsAction)
            {
                _lastRecoveryRole = "Host";
                _lastRecoveryOperation = "host_collaboration";
                _lastRecoveryCode = TeamForgeHostFlow.ErrorCode;
                _lastRecoveryDetail = string.IsNullOrWhiteSpace(TeamForgeHostFlow.DiagnosticDetail)
                    ? TeamForgeHostFlow.Detail
                    : TeamForgeHostFlow.DiagnosticDetail;
            }
            else if (ShouldClearPreviousRecovery(hostState, _lastRecoveryRole))
            {
                _lastRecoveryRole = "Host";
                _lastRecoveryOperation = "host_collaboration";
                _lastRecoveryCode = "none";
                _lastRecoveryDetail = string.Empty;
            }
            _recoveryCodeValue.text = string.IsNullOrWhiteSpace(_lastRecoveryCode) ? "none" : _lastRecoveryCode;
            _technicalDetailValue.text = string.IsNullOrWhiteSpace(_lastRecoveryDetail) ? "—" : _lastRecoveryDetail;

            if (_hostFlowStatus != null)
            {
                var isIdle = hostState == TeamForgeHostFlowState.Idle;
                _hostFlowStatus.text = isIdle && TeamForgeHostFlow.Detail == TeamForgeHostFlow.NothingHosted
                    ? T("Start Collaboration shares this Project from this computer.", "협업 시작을 누르면 이 컴퓨터에서 이 프로젝트를 공유합니다.") : TeamForgeHostFlow.Detail;
                _hostFlowStatus.style.display = isIdle && connected ? DisplayStyle.None : DisplayStyle.Flex;
            }

            _startButton.SetEnabled(!connected && !busy && !TeamForgeHostFlow.IsBusy &&
                                    TeamForgeHostFlow.State != TeamForgeHostFlowState.Ready &&
                                    !TeamForgeHostFlow.MustConfirmTimedOutStart);
            var configurationEnabled = CanEditConnectionConfiguration();
            if (_ownershipLockNotice != null)
            {
                _ownershipLockNotice.style.display =
                    TeamForgeHostFlow.MayOwnLiveHostChildren ? DisplayStyle.Flex : DisplayStyle.None;
            }
            _joinButton.SetEnabled(configurationEnabled);
            if (_inviteCodeField != null)
            {
                _inviteCodeField.SetEnabled(configurationEnabled);
            }
            _connectCurrentButton.SetEnabled(configurationEnabled && descriptor != null &&
                !string.IsNullOrWhiteSpace(settings.SessionId));
            _copyInviteButton.SetEnabled(descriptor != null && !string.IsNullOrWhiteSpace(settings.SessionId));
            _leaveButton.SetEnabled(connected || busy || TeamForgeConnectionService.ConnectionDesired);
            _fixButton.SetEnabled(!busy);
            _copyProjectInviteButton?.SetEnabled(TeamForgeHostFlow.HasCollaborationInvite);
            _saveProjectInviteButton?.SetEnabled(TeamForgeHostFlow.HasCollaborationInvite);
            _copyGuestShareButton?.SetEnabled(TeamForgeHostFlow.CanCopySensitiveGuestShare);
            _stopHostButton?.SetEnabled(TeamForgeHostFlow.CanStopCollaboration);
            RefreshCheckpointPreview();
            if (_hostAccessCodeField != null && !_editingHostAccessCode &&
                _hostAccessCodeField.value != settings.AuthenticationToken)
            {
                // Reflect code generated during Host startup without overwriting a user edit.
                _hostAccessCodeField.SetValueWithoutNotify(settings.AuthenticationToken);
            }
            _copyHostAccessCodeButton?.SetEnabled(!string.IsNullOrWhiteSpace(settings.AuthenticationToken));
            foreach (var refresh in _configurationRefresh) refresh(configurationEnabled);
            _generateHostAccessCodeButton?.SetEnabled(configurationEnabled);
        }

        // No historical Host/Guest error may appear as the current result of a new Host
        // attempt; when Host is idle, preserve genuine Guest failure diagnostics instead.
        internal static bool ShouldClearPreviousRecovery(TeamForgeHostFlowState hostState, string previousRole)
        {
            return hostState == TeamForgeHostFlowState.Preflighting ||
                   hostState == TeamForgeHostFlowState.AwaitingPublishConfirmation ||
                   hostState == TeamForgeHostFlowState.Starting ||
                   hostState == TeamForgeHostFlowState.Stopping ||
                   (hostState != TeamForgeHostFlowState.NeedsAction &&
                    string.Equals(previousRole, "Host", StringComparison.Ordinal));
        }

        private void StartCollaboration()
        {
            TeamForgeHostFlow.StartCollaboration();
            Refresh();
        }

        private void AddCheckpointPreview(VisualElement parent)
        {
            _checkpointPreviewCard = Card(parent);
            _checkpointPreviewCard.style.marginTop = 6;
            _checkpointPreviewButton = new Button(() =>
            {
                if (TeamForgeHostFlow.CheckpointPreviewState == TeamForgeCheckpointPreviewState.Scanning)
                    TeamForgeHostFlow.CancelCheckpointPreview();
                else TeamForgeHostFlow.BeginCheckpointPreview();
            })
            {
                tooltip = T("Compares saved files with the running Host's approved revision.",
                    "저장된 파일을 실행 중인 호스트의 승인 리비전과 비교합니다."),
            };
            _checkpointPreviewCard.Add(_checkpointPreviewButton);
            _checkpointPreviewSummary = new Label { enableRichText = false };
            _checkpointPreviewSummary.style.whiteSpace = WhiteSpace.Normal;
            _checkpointPreviewCard.Add(_checkpointPreviewSummary);

            _checkpointPreviewFiles = new ScrollView(ScrollViewMode.Vertical);
            _checkpointPreviewFiles.style.maxHeight = 176;
            _checkpointPreviewPaths = new Label { enableRichText = false };
            _checkpointPreviewPaths.style.whiteSpace = WhiteSpace.Normal;
            _checkpointPreviewFiles.Add(_checkpointPreviewPaths);
            _checkpointPreviewCard.Add(_checkpointPreviewFiles);
            _displayedCheckpointReview = null;
        }

        private void RefreshCheckpointPreview()
        {
            if (_checkpointPreviewCard == null) return;
            var available = TeamForgeHostFlow.HasCheckpointPreviewContext;
            _checkpointPreviewCard.style.display = available ? DisplayStyle.Flex : DisplayStyle.None;
            var state = TeamForgeHostFlow.CheckpointPreviewState;
            var scanning = state == TeamForgeCheckpointPreviewState.Scanning;
            _checkpointPreviewButton.text = scanning ? T("Cancel preview", "미리보기 취소") :
                T("Review saved changes", "저장된 변경 검토");
            _checkpointPreviewButton.SetEnabled(scanning || TeamForgeHostFlow.CanBeginCheckpointPreview);

            var review = TeamForgeHostFlow.CheckpointPreviewResult;
            if (review == null)
            {
                _checkpointPreviewSummary.text = state switch
                {
                    TeamForgeCheckpointPreviewState.Scanning => T("Comparing saved files…", "저장된 파일을 비교하는 중…"),
                    TeamForgeCheckpointPreviewState.Cancelling => T("Cancelling preview…", "미리보기를 취소하는 중…"),
                    TeamForgeCheckpointPreviewState.Cancelled => T("Preview cancelled.", "미리보기를 취소했습니다."),
                    TeamForgeCheckpointPreviewState.Unavailable => T("This Host runtime could not start the preview.", "현재 호스트 런타임에서 미리보기를 시작하지 못했습니다."),
                    TeamForgeCheckpointPreviewState.TimedOut => T("Preview timed out. Try again after the project finishes saving.",
                        "미리보기 시간이 초과되었습니다. 프로젝트 저장이 끝나면 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.SourceChanged => T("Files changed during the check. Wait for saving to finish, then try again.",
                        "검토 중에 파일이 변경되었습니다. 저장이 끝나면 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.BaselineChanged => T("The approved revision changed. Check Host status before reviewing again.",
                        "승인 리비전이 변경되었습니다. 호스트 상태를 확인한 뒤 다시 검토하세요."),
                    TeamForgeCheckpointPreviewState.CaseCollision => T("Two paths conflict on Windows. Rename one of the files or folders that differ only by case, then review again.",
                        "Windows에서 경로가 겹칩니다. 대소문자만 다른 파일이나 폴더 중 하나의 이름을 바꾼 뒤 다시 검토하세요."),
                    TeamForgeCheckpointPreviewState.FileListTooLarge => T("The saved project file list is too large to publish. Keep your project files and copy diagnostics to report the limit.",
                        "저장된 프로젝트의 파일 목록이 너무 커서 게시할 수 없습니다. 프로젝트 파일은 그대로 두고 진단 정보를 복사해 한도 문제를 알려주세요."),
                    TeamForgeCheckpointPreviewState.MissingPackageManifest => T("Check that Packages/manifest.json exists as a regular file, then try again.",
                        "Packages/manifest.json이 일반 파일로 있는지 확인한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.MissingPackageLock => T("Check that Packages/packages-lock.json exists as a regular file, then try again.",
                        "Packages/packages-lock.json이 일반 파일로 있는지 확인한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.InvalidPackageManifest => T("Check that Packages/manifest.json contains a readable JSON object, then try again.",
                        "Packages/manifest.json에 올바른 JSON 객체가 저장되어 있는지 확인한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.InvalidPackageLock => T("Check that Packages/packages-lock.json contains a readable JSON object, then try again.",
                        "Packages/packages-lock.json에 올바른 JSON 객체가 저장되어 있는지 확인한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.InvalidLocalPackage => T("Check that each local package has a readable package.json with a valid name and version, then try again.",
                        "각 로컬 패키지의 package.json을 읽을 수 있고 이름과 버전이 올바른지 확인한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.PackageManifestBom => T("Save Packages/manifest.json as UTF-8 without BOM, then try again.",
                        "Packages/manifest.json을 BOM 없는 UTF-8로 저장한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.PackageLockBom => T("Save Packages/packages-lock.json as UTF-8 without BOM, then try again.",
                        "Packages/packages-lock.json을 BOM 없는 UTF-8로 저장한 뒤 다시 시도하세요."),
                    TeamForgeCheckpointPreviewState.Failed => T("Could not compare saved files with this Host's approved revision.",
                        "저장된 파일을 이 호스트의 승인 리비전과 비교하지 못했습니다."),
                    _ => string.Empty,
                };
            }
            else
            {
                var revision = TeamForgeHostFlow.BaselineRevision;
                _checkpointPreviewSummary.text = review.reuseExistingBaseline
                    ? T($"No saved changes since approved revision {revision}.", $"승인 리비전 {revision} 이후 저장된 변경이 없습니다.")
                    : T($"Since approved revision {revision} · {review.added} added · {review.changed} changed · {review.deleted} deleted",
                        $"승인 리비전 {revision} 이후 · 추가 {review.added} · 변경 {review.changed} · 삭제 {review.deleted}");
                if (review.requiresCompactGuest)
                    _checkpointPreviewSummary.text += "\n" + T(TeamForgeHostFlow.CompactGuestNotice,
                        "이전 게스트는 이 리비전의 파일 목록이 너무 크다고 표시할 수 있습니다. 간결한 파일 목록 형식을 지원하는 게스트 버전을 사용하세요. 프로젝트 파일을 지울 필요는 없습니다.");
            }
            _checkpointPreviewSummary.style.display = string.IsNullOrEmpty(_checkpointPreviewSummary.text) ? DisplayStyle.None : DisplayStyle.Flex;

            if (!ReferenceEquals(review, _displayedCheckpointReview))
            {
                _displayedCheckpointReview = review;
                var lines = new List<string>();
                if (review != null)
                {
                    var assets = TeamForgeHostFlow.CheckpointAssetReviewResult;
                    if (assets != null)
                    {
                        lines.Add(T($"Changed paths: {assets.metaFiles} metadata · {assets.codeFiles} script/executable · {assets.packageFiles} package · {assets.settingsFiles} project settings",
                            $"변경 경로: 메타데이터 {assets.metaFiles} · 스크립트/실행 파일 {assets.codeFiles} · 패키지 {assets.packageFiles} · 프로젝트 설정 {assets.settingsFiles}"));
                        if (assets.codeFiles > 0 || assets.packageFiles > 0)
                            lines.Add(T("Review trust before receiving changes that can execute code.", "코드를 실행할 수 있는 변경은 수신 전에 신뢰 여부를 검토하세요."));
                        if (assets.moveCount > 0)
                        {
                            lines.Add(T($"Possible asset moves/renames (identical asset and .meta bytes): {assets.moveCount}",
                                $"에셋 이동/이름 변경 후보 (에셋 및 .meta 바이트 동일): {assets.moveCount}"));
                            foreach (var move in assets.moves) lines.Add("  " + move.from + " → " + move.to);
                            if (assets.moves.Length < assets.moveCount)
                                lines.Add(T("Some move candidates are omitted from this preview.", "일부 이동 후보는 미리보기에서 생략됩니다."));
                        }
                    }
                    AddCheckpointPaths(lines, T("Added", "추가"), review.addedPreview);
                    AddCheckpointPaths(lines, T("Changed", "변경"), review.changedPreview);
                    AddCheckpointPaths(lines, T("Deleted", "삭제"), review.deletedPreview);
                    if (review.previewTruncated)
                        lines.Add(T("Some paths are omitted from this preview.", "이 미리보기에서는 일부 경로가 생략됩니다."));
                }
                _checkpointPreviewPaths.text = string.Join("\n", lines);
            }
            _checkpointPreviewFiles.style.display = string.IsNullOrEmpty(_checkpointPreviewPaths.text) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        private static void AddCheckpointPaths(List<string> lines, string heading, string[] paths)
        {
            if (paths.Length == 0) return;
            lines.Add(heading);
            foreach (var path in paths) lines.Add("  " + path);
        }

        private void CopyProjectTransferInvite()
        {
            if (!TeamForgeHostFlow.CopyCollaborationInvite(out var error))
            {
                if (!string.IsNullOrWhiteSpace(error)) EditorUtility.DisplayDialog("TeamForge Host", error, "OK");
                return;
            }
            ShowNotification(new GUIContent(T("Signed Collaboration Invite copied", "서명된 협업 초대 복사됨")));
        }

        private void CopyGuestShareWithAccessCode()
        {
            if (!EditorUtility.DisplayDialog(
                    T("Copy reusable access code?", "재사용 가능한 액세스 코드를 복사할까요?"),
                    T(
                        "This optional clipboard package contains BOTH the signed invite and the reusable Server access code in PLAIN TEXT. Anyone who gets it may reuse the Server code until you rotate it. Send only privately; do not post it or save it to public logs. This does not create a single-use or expiring invite.",
                        "이 선택적 클립보드 패키지에는 서명 초대와 재사용 가능한 서버 액세스 코드가 평문으로 함께 포함됩니다. 이를 얻은 사람은 코드를 교체하기 전까지 재사용할 수 있습니다. 비공개로만 전달하고 공개 글이나 로그에 저장하지 마세요. 일회용 또는 만료되는 초대가 아닙니다."),
                    T("Copy sensitive share", "민감한 초대 복사"),
                    T("Cancel", "취소")))
            {
                return;
            }

            if (!TeamForgeHostFlow.CopyCollaborationInviteWithAccessCode(out var error))
            {
                if (!string.IsNullOrWhiteSpace(error)) EditorUtility.DisplayDialog("TeamForge Host", error, "OK");
                return;
            }
            ShowNotification(new GUIContent(T("Sensitive Guest share copied", "민감한 참가자 초대 복사됨")));
        }

        private void SaveProjectTransferInvite()
        {
            if (!TeamForgeHostFlow.SaveCollaborationInvite(out var error) && !string.IsNullOrWhiteSpace(error))
            {
                EditorUtility.DisplayDialog("TeamForge Host", error, "OK");
            }
        }

        private void PasteInviteFromClipboard()
        {
            if (_inviteCodeField == null || !CanEditConnectionConfiguration()) return;
            _inviteCodeField.value = EditorGUIUtility.systemCopyBuffer ?? string.Empty;
            _inviteCodeField.Focus();
            ShowNotification(new GUIContent(T("Invite pasted · review and join", "초대 코드 붙여넣음 · 확인 후 참가하세요")));
        }

        private void JoinInvite()
        {
            if (!CanEditConnectionConfiguration())
            {
                EditorUtility.DisplayDialog(
                    "TeamForge",
                    T("Stop the Host or leave the current session before joining another one.",
                        "다른 세션에 참가하려면 호스트를 중지하거나 현재 세션에서 먼저 나가세요."),
                    "OK");
                return;
            }

            var code = _inviteCodeField?.value?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(code))
            {
                EditorUtility.DisplayDialog(
                    T("TeamForge Invite", "TeamForge 초대"),
                    T("Paste an invite code into the Invite code field first.", "먼저 초대 코드 입력칸에 초대 코드를 붙여넣으세요."),
                    "OK");
                return;
            }

            JoinCode(code);
        }

        private void JoinCode(string code)
        {
            if (TeamForgeHostFlow.LooksLikeCollaborationInvite(code))
            {
                EditorUtility.DisplayDialog(
                    T("Wrong Invite Type", "초대 형식이 다릅니다"),
                    T(
                        "This looks like a Guest Launcher Collaboration Invite. The Unity Editor field accepts only a TF1 session code for collaborators who already have the matching Project. Ask the host to copy the TF1 Session Code (Unity Editor) instead.",
                        "이 값은 Guest Launcher용 협업 초대로 보입니다. Unity Editor 입력칸은 이미 일치하는 프로젝트를 가진 협업자용 TF1 세션 코드만 받습니다. 호스트에게 TF1 세션 코드 (Unity Editor)를 복사해 달라고 요청하세요."),
                    "OK");
                return;
            }

            if (!TeamForgeJoinCode.TryParse(code, out var payload, out var parseError))
            {
                ShowRecovery("invalid_join_code", parseError);
                return;
            }

            var projectCompatibility = TeamForgeJoinCode.EvaluateProjectCompatibility(
                payload,
                TeamForgeProjectService.Descriptor);
            if (projectCompatibility != TeamForgeJoinProjectCompatibility.Compatible)
            {
                ShowProjectCompatibilityAssistant(payload, code, projectCompatibility);
                return;
            }

            TryBeginHomeSessionAction(
                () => EditorUtility.DisplayDialog(
                    T("Join TeamForge Session?", "TeamForge 세션에 참가할까요?"),
                    DescribeInvite(payload),
                    T("Join", "참가"),
                    T("Cancel", "취소")),
                () => JoinConfirmedCode(code));
        }

        private void JoinConfirmedCode(string code)
        {
            if (!TeamForgeQuickStartUtility.TryJoinCode(
                    code, true, CanEditConnectionConfiguration, out var error, out var failureCode))
            {
                ShowRecovery(failureCode, error);
                RefreshDoctorNow();
                return;
            }

            TeamForgeConnectionService.Connect();
            ShowNotification(new GUIContent(T("Joining TeamForge session…", "TeamForge 세션 참가 중…")));
            RefreshDoctorNow();
        }

        private void ShowProjectCompatibilityAssistant(
            TeamForgeJoinCodePayload payload,
            string code,
            TeamForgeJoinProjectCompatibility compatibility)
        {
            var localDescriptor = TeamForgeProjectService.Descriptor;
            var localIdentity = localDescriptor == null
                ? T("not configured", "설정되지 않음")
                : ShortIdentity(localDescriptor.projectUuid);
            var hostIdentity = ShortIdentity(payload?.projectUuid);
            var reason = compatibility == TeamForgeJoinProjectCompatibility.LocalProjectIdentityMissing
                ? T(
                    "This Unity Project has no matching TeamForge Project identity yet.",
                    "현재 Unity 프로젝트에는 일치하는 TeamForge 프로젝트 정체성이 아직 없습니다.")
                : T(
                    "This Unity Project belongs to a different TeamForge Project.",
                    "현재 Unity 프로젝트는 다른 TeamForge 프로젝트입니다.");

            var message = T(
                $"The invite itself is valid, but TeamForge will not force Project identity or overwrite this open Project.\n\n{reason}\nHost Project: {hostIdentity}\nCurrent Project: {localIdentity}\n\nIf you already have a copy/sync of the host Project, choose it now. If you do not have it yet, open the transfer guide.",
                $"초대 코드 자체는 정상입니다. 하지만 TeamForge는 프로젝트 정체성을 강제로 바꾸거나 현재 열린 프로젝트를 덮어쓰지 않습니다.\n\n{reason}\n호스트 프로젝트: {hostIdentity}\n현재 프로젝트: {localIdentity}\n\n호스트 프로젝트의 복사본/동기화본이 이미 있다면 지금 선택하세요. 아직 없다면 프로젝트 받기 안내를 여세요.");

            var action = EditorUtility.DisplayDialogComplex(
                T("Host Project Required", "호스트 프로젝트가 필요합니다"),
                message,
                T("Choose Matching Project", "일치하는 프로젝트 선택"),
                T("Cancel", "취소"),
                T("Get Host Project", "호스트 프로젝트 받기"));

            if (action == 0)
            {
                ChooseAndOpenMatchingProject(payload, code);
            }
            else if (action == 2)
            {
                ShowProjectTransferGuide(payload);
            }
        }

        private void ChooseAndOpenMatchingProject(TeamForgeJoinCodePayload payload, string code)
        {
            if (payload == null || string.IsNullOrWhiteSpace(payload.projectUuid))
            {
                EditorUtility.DisplayDialog(
                    T("TeamForge Invite", "TeamForge 초대"),
                    T("This invite does not contain a Project identity to match.", "이 초대 코드에는 확인할 프로젝트 정체성이 없습니다."),
                    "OK");
                return;
            }

            if (!CanEditConnectionConfiguration()) return;
            var folder = EditorUtility.OpenFolderPanel(
                T("Choose the host Unity Project", "호스트 Unity 프로젝트 선택"),
                string.Empty,
                string.Empty);
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            if (!TrySwitchToMatchingProject(folder, payload.projectUuid,
                    EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo, () =>
                    {
                        // Do not dispatch log callbacks between final validation and OpenProject.
                        StorePendingInvite(code, payload.projectUuid);
                        EditorApplication.OpenProject(folder);
                    }, out var error) && !string.IsNullOrEmpty(error))
                EditorUtility.DisplayDialog(T("Project not opened", "프로젝트를 열지 않았습니다"), error, "OK");
        }

        internal static bool TrySwitchToMatchingProject(string folder, string projectUuid,
            Func<bool> confirmSceneSave, Action switchProject, out string error)
        {
            // A folder picker or save callback can outlive the original idle state.
            if (!CanSwitch(out error)) return false;
            var promptedScenes = TeamForgeBaselineFingerprint.CaptureDirtyLoadedScenes();
            if (!confirmSceneSave()) return false;

            // Re-read the selected folder before replacing any pending invite.
            if (!CanSwitch(out error)) return false;
            if (TeamForgeBaselineFingerprint.HasDirtyLoadedScenes(promptedScenes))
            {
                error = T("Another Scene has new unsaved changes. Review them before switching Projects.",
                    "다른 씬에 저장하지 않은 변경 사항이 생겼습니다. 프로젝트를 전환하기 전에 확인하세요.");
                return false;
            }

            switchProject();
            return true;

            bool CanSwitch(out string message)
            {
                if (!CanEditConnectionConfiguration() || EditorApplication.isPlayingOrWillChangePlaymode ||
                    EditorApplication.isPlaying)
                {
                    message = T("Finish the current operation or leave Play Mode before switching Projects.",
                        "진행 중인 작업을 마치거나 플레이 모드를 종료한 뒤 프로젝트를 전환하세요.");
                    return false;
                }
                if (TeamForgeJoinProjectLocator.TryValidateMatchingProjectFolder(folder, projectUuid, out _, out message))
                    return true;
                message = T(
                    $"{message}\n\nChoose the actual copy/sync of the host Project. Do not edit ProjectSettings/TeamForgeProject.json to bypass this check.",
                    $"{message}\n\n실제 호스트 프로젝트의 복사본/동기화본을 선택하세요. 이 검사를 우회하려고 ProjectSettings/TeamForgeProject.json을 수정하면 안 됩니다.");
                return false;
            }
        }

        private void ShowProjectTransferGuide(TeamForgeJoinCodePayload payload)
        {
            var project = payload == null || string.IsNullOrWhiteSpace(payload.projectId)
                ? T("the host Project", "호스트 프로젝트")
                : payload.projectId.Trim();
            var message = T(
                $"The TF1 session invite intentionally does not contain Project files.\n\nTo join {project}:\n1. Get a trusted copy/sync of the host Unity Project, OR use TeamForge Project Transfer (Publish → Project Invite → Sync).\n2. Keep ProjectSettings/TeamForgeProject.json from the host Project unchanged.\n3. Open that downloaded/copied Project in Unity.\n4. Paste the same TF1 invite and join.\n\nThe Advanced window contains Project Bootstrap controls for the transfer workflow.",
                $"TF1 세션 초대에는 의도적으로 프로젝트 파일이 들어있지 않습니다.\n\n{project}에 참가하려면:\n1. 신뢰할 수 있는 호스트 Unity 프로젝트 복사본/동기화본을 받거나 TeamForge Project Transfer(Publish → Project Invite → Sync)를 사용합니다.\n2. 호스트 프로젝트의 ProjectSettings/TeamForgeProject.json을 그대로 유지합니다.\n3. 받은 프로젝트를 Unity에서 엽니다.\n4. 같은 TF1 초대 코드를 붙여넣고 참가합니다.\n\n고급 창의 Project Bootstrap에서 프로젝트 전송 절차를 사용할 수 있습니다.");

            var action = EditorUtility.DisplayDialogComplex(
                T("Get the Host Project", "호스트 프로젝트 받기"),
                message,
                T("Open Project Bootstrap", "Project Bootstrap 열기"),
                T("Close", "닫기"),
                T("Copy Steps", "절차 복사"));
            if (action == 0)
            {
                TeamForgeWindow.Open();
            }
            else if (action == 2)
            {
                EditorGUIUtility.systemCopyBuffer = message;
                ShowNotification(new GUIContent(T("Project transfer steps copied", "프로젝트 받기 절차 복사됨")));
            }
        }

        private static string ShortIdentity(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "—";
            var trimmed = value.Trim();
            return trimmed.Length <= 12 ? trimmed : trimmed.Substring(0, 8) + "…" + trimmed.Substring(trimmed.Length - 4);
        }

        private static void StorePendingInvite(string code, string projectUuid)
        {
            ClearPendingInvite();
            EditorPrefs.SetString(PendingJoinCodeKey, code ?? string.Empty);
            EditorPrefs.SetString(PendingJoinProjectUuidKey, projectUuid ?? string.Empty);
            EditorPrefs.SetString(
                PendingJoinExpiryTicksKey,
                DateTime.UtcNow.Add(PendingJoinLifetime).Ticks.ToString());
        }

        private static bool HasPendingInviteForCurrentProject()
        {
            if (!TryReadPendingInvite(out _, out var expectedProjectUuid))
            {
                return false;
            }

            var descriptor = TeamForgeProjectService.Descriptor;
            return descriptor != null &&
                   string.Equals(descriptor.projectUuid, expectedProjectUuid, StringComparison.Ordinal);
        }

        private static bool TryTakePendingInviteForCurrentProject(out string code)
        {
            code = string.Empty;
            if (!TryReadPendingInvite(out var candidate, out var expectedProjectUuid))
            {
                return false;
            }

            var descriptor = TeamForgeProjectService.Descriptor;
            if (descriptor == null ||
                !string.Equals(descriptor.projectUuid, expectedProjectUuid, StringComparison.Ordinal))
            {
                return false;
            }

            code = candidate;
            ClearPendingInvite();
            return true;
        }

        private static bool TryReadPendingInvite(out string code, out string projectUuid)
        {
            code = EditorPrefs.GetString(PendingJoinCodeKey, string.Empty);
            projectUuid = EditorPrefs.GetString(PendingJoinProjectUuidKey, string.Empty);
            var expiryText = EditorPrefs.GetString(PendingJoinExpiryTicksKey, string.Empty);
            if (string.IsNullOrWhiteSpace(code) ||
                string.IsNullOrWhiteSpace(projectUuid) ||
                !long.TryParse(expiryText, out var expiryTicks) ||
                expiryTicks <= DateTime.UtcNow.Ticks)
            {
                ClearPendingInvite();
                code = string.Empty;
                projectUuid = string.Empty;
                return false;
            }

            if (!TeamForgeJoinCode.TryParse(code, out var payload, out _) ||
                payload == null ||
                !string.Equals(payload.projectUuid, projectUuid, StringComparison.Ordinal))
            {
                ClearPendingInvite();
                code = string.Empty;
                projectUuid = string.Empty;
                return false;
            }

            return true;
        }

        private static void ClearPendingInvite()
        {
            EditorPrefs.DeleteKey(PendingJoinCodeKey);
            EditorPrefs.DeleteKey(PendingJoinProjectUuidKey);
            EditorPrefs.DeleteKey(PendingJoinExpiryTicksKey);
        }

        private string DescribeInvite(TeamForgeJoinCodePayload payload)
        {
            if (payload == null)
            {
                return T("Unknown TeamForge session", "알 수 없는 TeamForge 세션");
            }

            var host = string.IsNullOrWhiteSpace(payload.hostDisplayName)
                ? T("TeamForge host", "TeamForge 호스트")
                : payload.hostDisplayName.Trim();
            var scene = payload.sceneBaseline == null || string.IsNullOrWhiteSpace(payload.sceneBaseline.scenePath)
                ? T("Scene baseline not included", "Scene 기준 상태가 포함되지 않음")
                : payload.sceneBaseline.scenePath;
            return T(
                $"Host: {host}\nProject: {payload.projectId}\nSession: {payload.sessionId}\nScene: {scene}\nServer: {payload.serverAddress}",
                $"호스트: {host}\n프로젝트: {payload.projectId}\n세션: {payload.sessionId}\nScene: {scene}\n서버: {payload.serverAddress}");
        }

        private void ConnectCurrentSession() =>
            TryBeginHomeSessionAction(null, ConnectSavedSession);

        private void ConnectSavedSession()
        {
            if (!TeamForgeQuickStartUtility.TryEnsureProjectSetup(false, out var error))
            {
                EditorUtility.DisplayDialog("TeamForge", error, "OK");
                return;
            }
            TeamForgeConnectionService.Connect();
            ShowNotification(new GUIContent(T("Connecting to saved session…", "저장된 세션에 연결 중…")));
        }

        private void CopyInvite()
        {
            if (!TeamForgeJoinCode.TryCreate(out var code, out var error))
            {
                EditorUtility.DisplayDialog(T("TeamForge Invite", "TeamForge 초대"), error, "OK");
                return;
            }
            EditorGUIUtility.systemCopyBuffer = code;
            ShowNotification(new GUIContent(T("Session-only TF1 code copied", "세션 전용 TF1 코드 복사됨")));
            TeamForgeDiagnostics.Info(
                "Advanced session-only TF1 code copied. It does not contain Project transfer authority or Launcher bootstrap data.");
        }

        private void ShowWindowsLanFirewallCleanupInfo()
        {
            EditorUtility.DisplayDialog(
                T("Firewall cleanup when Host stops", "호스트 중지 시 방화벽 정리"),
                T(
                    "On (recommended): TeamForge first stops its owned Coordinator/Seed listeners, then removes only the two named TeamForge inbound LAN rules. Windows administrator approval may appear, and the next Host start may ask again to recreate the rules.\n\nOff: the listeners still stop, but the exact Private + LocalSubnet rules remain for faster restart. Nothing in TeamForge listens on those ports after a clean stop, but another program that later binds the same port could benefit from that inbound allowance.\n\nIf Unity or Windows terminates abruptly, automatic cleanup cannot run; use the manual Remove TeamForge LAN firewall rules button after reopening if needed.",
                    "켜짐(권장): TeamForge가 자신이 소유한 Coordinator/Seed 리스너를 먼저 중지한 뒤 TeamForge 이름으로 만든 인바운드 LAN 규칙 두 개만 제거합니다. Windows 관리자 승인이 나타날 수 있고, 다음 호스트 시작 때 규칙을 다시 만들기 위해 다시 승인을 요청할 수 있습니다.\n\n꺼짐: 리스너는 그대로 중지되지만 빠른 재시작을 위해 정확한 Private + LocalSubnet 규칙은 남겨둡니다. 정상 중지 후 TeamForge가 해당 포트를 수신하지는 않지만, 나중에 다른 프로그램이 같은 포트를 바인드하면 그 인바운드 허용의 영향을 받을 수 있습니다.\n\nUnity나 Windows가 갑자기 종료되면 자동 정리를 실행할 수 없으므로 필요하면 다시 연 뒤 수동 방화벽 규칙 제거 버튼을 사용하세요."),
                "OK");
        }

        private void RemoveWindowsLanFirewallRules()
        {
            if (TeamForgeHostFlow.State == TeamForgeHostFlowState.Ready || TeamForgeHostFlow.IsBusy)
            {
                EditorUtility.DisplayDialog(
                    T("Stop Host first", "먼저 호스트를 중지하세요"),
                    T(
                        "Stop Collaboration before removing its Windows LAN firewall rules.",
                        "Windows LAN 방화벽 규칙을 제거하기 전에 협업 중지를 눌러 호스트를 중지하세요."),
                    "OK");
                return;
            }
            if (!EditorUtility.DisplayDialog(
                    T("Remove TeamForge LAN firewall rules?", "TeamForge LAN 방화벽 규칙을 제거할까요?"),
                    T(
                        "This removes only the named TeamForge Coordinator and Seed inbound rules. The remembered Seed port is kept for the next start.",
                        "TeamForge 이름으로 만든 Coordinator 및 Seed 인바운드 규칙만 제거합니다. 다음 시작을 위해 기억한 Seed 포트는 유지합니다."),
                    T("Remove Rules", "규칙 제거"),
                    T("Cancel", "취소")))
            {
                return;
            }
            if (!TeamForgeWindowsFirewall.TryRemoveLanRules(out var error))
            {
                EditorUtility.DisplayDialog("TeamForge — Windows LAN Firewall", error, "OK");
                return;
            }
            TeamForgeRecoveryUx.Record(
                "host_collaboration",
                "lan_firewall_removed",
                "Named TeamForge Coordinator/Seed LAN firewall rules removed by explicit user action.");
            ShowNotification(new GUIContent(T(
                "TeamForge LAN firewall rules removed",
                "TeamForge LAN 방화벽 규칙 제거됨")));
        }

        private void LeaveSession()
        {
            TeamForgeConnectionService.Disconnect();
            var message = TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected
                ? T("Left TeamForge session", "TeamForge 세션에서 나감")
                : T("Leaving TeamForge session…", "TeamForge 세션에서 나가는 중…");
            ShowNotification(new GUIContent(message));
        }

        private void FixSafeIssues()
        {
            if (!TeamForgeDoctor.TryAutoFixSafeIssues(out var summary))
            {
                EditorUtility.DisplayDialog("TeamForge Doctor", summary, "OK");
                RefreshDoctorNow();
                return;
            }
            ShowNotification(new GUIContent(summary));
            RefreshDoctorNow();
        }

        private void CopyDoctorReport()
        {
            var results = TeamForgeDoctor.Run();
            _lanDiagnostics?.AppendToReport(results);
            EditorGUIUtility.systemCopyBuffer = TeamForgeDoctor.BuildReport(results);
            TeamForgeDiagnostics.Info("TeamForge Doctor report copied to clipboard. Secrets are not included.");
        }

        private void ShowRecovery(string code, string technicalDetail)
        {
            // A Host update can refresh the window while the modal is open.
            // Copy the failure the user actually chose, not a later status.
            var reason = string.IsNullOrWhiteSpace(code) ? "teamforge_operation_failed" : code;
            var detail = TeamForgeRecoveryUx.SanitizeDiagnosticText(technicalDetail ?? string.Empty);
            _lastRecoveryRole = "Guest";
            _lastRecoveryOperation = "guest_join";
            _lastRecoveryCode = reason;
            _lastRecoveryDetail = detail;
            TeamForgeRecoveryUx.Record("guest_join", reason, detail);
            var windowsEditor = Application.platform == RuntimePlatform.WindowsEditor;
            var action = TeamForgeRecoveryUx.PromptGuestJoin(reason, windowsEditor, T,
                EditorUtility.DisplayDialog, EditorUtility.DisplayDialogComplex);
            if (action == TeamForgeRecoveryUx.GuestJoinAction.SwitchToLauncher)
            {
                if (TeamForgeGuestLauncherActivation.TryActivateExistingGuestLauncher(windowsEditor))
                {
                    ShowNotification(new GUIContent(T(
                        "Guest Launcher activation requested. If it does not appear, switch to it manually.",
                        "Guest Launcher 창 열기를 요청했습니다. 창이 나타나지 않으면 직접 전환하세요.")));
                }
                else
                {
                    EditorUtility.DisplayDialog(
                        T("Review the Project update", "프로젝트 업데이트 검토"),
                        T("Save or back up your local work. On Windows, open the standalone Guest Launcher, paste a signed Collaboration Invite from the Host, preview it, and choose Receive and open in Unity. Review any update before accepting it. This does not close the current Scene.",
                            "로컬 작업을 저장하거나 백업하세요. Windows에서 독립 실행형 Guest Launcher를 열고 Host가 보낸 서명된 협업 초대를 붙여넣으세요. 미리보기 후 Unity에서 받기 및 열기를 선택하고 업데이트를 검토한 뒤 승인하세요. 이 안내는 현재 씬을 닫지 않습니다."),
                        T("Close", "닫기"));
                }
            }
            else if (action == TeamForgeRecoveryUx.GuestJoinAction.OpenProjectTools)
            {
                TeamForgeWindow.Open();
            }
            else if (action == TeamForgeRecoveryUx.GuestJoinAction.CopyDiagnostics)
            {
                CopyDiagnosticsFor("Guest", "guest_join", reason, detail);
            }
            Refresh();
        }

        private void CopyRecoveryDiagnostics() =>
            CopyDiagnosticsFor(_lastRecoveryRole, _lastRecoveryOperation, _lastRecoveryCode, _lastRecoveryDetail);

        private void CopyDiagnosticsFor(string role, string operation, string code, string detail)
        {
            EditorGUIUtility.systemCopyBuffer = TeamForgeRecoveryUx.BuildCopyDiagnostics(
                role, operation, code, detail, false);
            ShowNotification(new GUIContent(T("Diagnostics copied · secrets redacted", "진단 복사됨 · 비밀정보 제거됨")));
        }

        private void CreateQuickLab()
        {
            if (!TeamForgeTestLab.TryCreateStandardLab(out var paths, out var error))
            {
                EditorUtility.DisplayDialog("TeamForge Quick Lab", error, "OK");
                return;
            }
            ShowNotification(new GUIContent(T(
                $"Test Lab ready · {paths.Count + 1} Editors",
                $"테스트 랩 준비됨 · 에디터 {paths.Count + 1}개")));
        }

        private static VisualElement Card(VisualElement parent)
        {
            var card = new VisualElement();
            card.style.paddingLeft = 10;
            card.style.paddingRight = 10;
            card.style.paddingTop = 8;
            card.style.paddingBottom = 8;
            card.style.marginBottom = 8;
            card.style.borderBottomWidth = 1;
            card.style.borderTopWidth = 1;
            card.style.borderLeftWidth = 1;
            card.style.borderRightWidth = 1;
            parent.Add(card);
            return card;
        }

        private static void Section(VisualElement parent, string text, string tooltip)
        {
            var row = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    marginTop = 10,
                    marginBottom = 4,
                },
            };
            var label = new Label(text);
            label.style.fontSize = 14;
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.flexGrow = 1;
            row.Add(label);
            row.Add(InfoLabel(tooltip));
            parent.Add(row);
        }

        private static Label InfoLabel(string tooltip)
        {
            var info = new Label("ⓘ") { tooltip = tooltip };
            info.style.fontSize = 14;
            info.style.unityFontStyleAndWeight = FontStyle.Bold;
            info.style.minWidth = 22;
            info.style.unityTextAlign = TextAnchor.MiddleCenter;
            return info;
        }

        private static Label Row(VisualElement parent, string name)
        {
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            var key = new Label(name);
            key.style.minWidth = 72;
            key.style.unityFontStyleAndWeight = FontStyle.Bold;
            row.Add(key);
            var value = new Label();
            value.style.flexGrow = 1;
            value.style.whiteSpace = WhiteSpace.Normal;
            row.Add(value);
            parent.Add(row);
            return value;
        }

        private static void LargeFlexButton(VisualElement row, Button button)
        {
            button.style.flexGrow = 1;
            button.style.height = 36;
            button.style.marginRight = 4;
            button.style.unityFontStyleAndWeight = FontStyle.Bold;
            row.Add(button);
        }

        private static void AddFlexButton(VisualElement row, Button button)
        {
            button.style.flexGrow = 1;
            button.style.marginRight = 4;
            // In a narrow window the last ones go below.
            row.style.flexWrap = Wrap.Wrap;
            row.Add(button);
        }

        internal static bool CanEditConnectionConfiguration(
            TeamForgeConnectionState connectionState, bool connectionDesired,
            TeamForgeHostFlowState hostState, bool hostBusy, bool hostMayOwnLiveChildren = false) =>
            !connectionDesired && !hostBusy && !hostMayOwnLiveChildren &&
            (connectionState == TeamForgeConnectionState.Disconnected || connectionState == TeamForgeConnectionState.Faulted) &&
            (hostState == TeamForgeHostFlowState.Idle || hostState == TeamForgeHostFlowState.NeedsAction);

        internal static bool CanEditConnectionConfiguration() =>
            CanEditConnectionConfiguration(TeamForgeConnectionService.State, TeamForgeConnectionService.ConnectionDesired,
                TeamForgeHostFlow.State, TeamForgeHostFlow.IsBusy, TeamForgeHostFlow.MayOwnLiveHostChildren);

        internal static bool TryBeginHomeSessionAction(Func<bool> confirm, Action apply)
        {
            if (!CanEditConnectionConfiguration()) return false;
            // Host and reconnect state can change while the Join confirmation is open.
            if (confirm != null && (!confirm() || !CanEditConnectionConfiguration())) return false;
            apply();
            return true;
        }

        internal static bool TrySelectHostLanAddress(
            string configuredAddress, string selected, Action<string> apply, out string selectionError)
        {
            selectionError = string.Empty;
            // Recheck on selection: the native menu can outlive the idle state in which it opened.
            if (!CanEditConnectionConfiguration()) return false;

            // Recover a malformed manually typed Host address using the existing default port.
            var origin = TeamForgeUriBuilder.TryValidateBaseAddress(configuredAddress, out _, out _)
                ? configuredAddress : "http://127.0.0.1:5080";
            if (!TeamForgeHostEndpointPolicy.TryBuildAdvertisedAddress(
                origin, selected, out var suggested, out selectionError))
                return false;

            apply(suggested);
            return true;
        }

        internal static bool TryRegenerateHostAccessCode(
            bool replacingExistingCode, Func<bool> confirm, Action<string> apply) =>
            (!replacingExistingCode || confirm != null) &&
            TryBeginHomeSessionAction(replacingExistingCode ? confirm : null,
                () => apply(TeamForgeConnectionSettings.GenerateHostAccessCode()));

        private void TrackConfigurationField(TextField field, Func<string> getter)
        {
            _configurationRefresh.Add(enabled =>
            {
                field.SetEnabled(enabled);
                if (!enabled) field.SetValueWithoutNotify(getter() ?? string.Empty);
            });
        }

        private static void RegisterDelayedConfigurationEdit(
            TextField field, Func<string> savedValue, Action<string> commit)
        {
            field.RegisterValueChangedCallback(evt =>
                ApplyDelayedConfigurationEdit(field, savedValue, commit, evt.newValue));
        }

        internal static void ApplyDelayedConfigurationEdit(
            TextField field, Func<string> savedValue, Action<string> commit, string pendingValue)
        {
            // UI Toolkit may deliver a delayed value after the field's last
            // enabled refresh, when Host or reconnect already owns the settings.
            if (!CanEditConnectionConfiguration())
            {
                field.SetValueWithoutNotify(savedValue() ?? string.Empty);
                return;
            }
            commit(pendingValue ?? string.Empty);
        }

        private void AddDelayedTextField(
            VisualElement parent,
            string label,
            Func<string> getter,
            Action<string> setter,
            string tooltip)
        {
            var field = new TextField(label) { value = getter(), isDelayed = true, tooltip = tooltip };
            RegisterDelayedConfigurationEdit(field, getter, value =>
            {
                TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
                setter(value);
                TeamForgeConnectionService.Settings.SaveSettings();
            });
            TrackConfigurationField(field, getter);
            parent.Add(field);
        }

        private static bool UseKorean()
        {
            return TeamForgeEditorLanguage.UseKorean();
        }

        private static string T(string english, string korean)
        {
            return UseKorean() ? korean : english;
        }
    }
}
