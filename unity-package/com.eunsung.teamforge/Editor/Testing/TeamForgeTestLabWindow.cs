using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeTestLabWindow : EditorWindow
    {
        private TextField _destinationField;
        private IntegerField _cloneCountField;
        private Toggle _launchToggle;
        private Toggle _autoConnectToggle;
        private Toggle _keepLastOfflineToggle;
        private Label _status;
        private ScrollView _content;
        private Label _twoPcStatus;
        private Label _twoPcVisualStatus;
        private TextField _twoPcJoinCode;
        private TextField _twoPcAccessCode;
        private bool _twoPcCheckActive;
        private double _twoPcCheckDeadline;
        private double _twoPcNextStatusAt;
        private string _twoPcCheckConnectionId = string.Empty;
        private TeamForgeConnectionService.PingProbe _twoPcPingProbe;
        private TeamForgeConnectionService.PingProbe _twoPcPassedProbe;
        private List<(string UserId, string ConnectionId)> _twoPcPassedPeers;
        private string _twoPcPassedText;

        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

        [MenuItem("Window/TeamForge/Test Lab", priority = 130)]
        public static void Open()
        {
            var window = GetWindow<TeamForgeTestLabWindow>();
            window.titleContent = new GUIContent("TeamForge Test Lab");
            window.minSize = new Vector2(500, 500);
        }

        public void CreateGUI()
        {
            CancelTwoPcCheck();
            rootVisualElement.Clear();
            rootVisualElement.style.paddingLeft = 12;
            rootVisualElement.style.paddingRight = 12;
            rootVisualElement.style.paddingTop = 10;
            rootVisualElement.style.paddingBottom = 10;

            _content = new ScrollView();
            _content.style.flexGrow = 1;
            rootVisualElement.Add(_content);

            var title = new Label("Test Lab");
            title.style.fontSize = 20;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            _content.Add(title);

            AddTwoPcControls();

            var localTitle = new Label(T("Single-PC A/B/C lab", "PC 한 대로 시험 (A/B/C)"));
            localTitle.style.fontSize = 15;
            localTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            localTitle.style.marginTop = 18;
            _content.Add(localTitle);

            var description = new Label(
                T("Make a real A/B/C collaboration lab without hand-copying Projects. B joins automatically; C opens offline for Late Join by default.",
                    "Project를 직접 복사하지 않고 한 PC에서 Editor 세 개로 협업을 시험해요. B는 자동으로 참가하고, C는 나중에 참가하는 상황을 보려고 연결하지 않은 채 열려요."));
            description.style.whiteSpace = WhiteSpace.Normal;
            description.style.marginBottom = 10;
            _content.Add(description);

            var quick = new Button(CreateStandardLab) { text = T("Create Standard A/B/C Lab", "기본 A/B/C 시험 만들기") };
            quick.style.height = 34;
            quick.style.unityFontStyleAndWeight = FontStyle.Bold;
            _content.Add(quick);

            var quickNote = new HelpBox(
                T("One click: save/verify baseline → prepare a session → clone B/C → launch both → auto-connect B → keep C offline for Late Join. On Windows, Test Lab uses robocopy when available and falls back safely to managed copying.",
                    "한 번 누르면 저장하고 확인한 뒤 세션을 준비하고, B와 C로 복사해 둘 다 열고, B만 연결해요."),
                HelpBoxMessageType.Info);
            quickNote.style.marginTop = 6;
            _content.Add(quickNote);

            var folderRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 6 } };
            _content.Add(folderRow);
            AddFlexButton(folderRow, new Button(RevealLastLab) { text = T("Show Last Lab Folder", "마지막 시험 폴더 열기") });
            AddFlexButton(folderRow, new Button(TeamForgeHomeWindow.Open) { text = T("Back to Collaboration", "TeamForge 창으로") });

            var advanced = new Foldout { text = T("Custom lab", "직접 정하기"), value = false };
            advanced.style.marginTop = 10;
            _content.Add(advanced);

            _destinationField = new TextField(T("Clone root", "복사할 폴더"))
            {
                value = TeamForgeTestLab.DefaultDestinationRoot(),
                isDelayed = true,
            };
            advanced.Add(_destinationField);

            _cloneCountField = new IntegerField(T("Additional Editors", "더 열 Editor 수")) { value = 2 };
            _cloneCountField.RegisterValueChangedCallback(evt =>
            {
                _cloneCountField.SetValueWithoutNotify(Mathf.Clamp(evt.newValue, 1, 3));
                RefreshOptionState();
            });
            advanced.Add(_cloneCountField);

            _launchToggle = new Toggle(T("Launch clones after creation", "만든 뒤 바로 열기")) { value = true };
            _autoConnectToggle = new Toggle(T("Auto-connect clones to this session", "이 세션에 자동으로 연결하기")) { value = true };
            _keepLastOfflineToggle = new Toggle(T("Keep last clone offline for Late Join", "마지막 하나는 연결하지 않기 (나중 참가 시험)")) { value = true };
            _autoConnectToggle.RegisterValueChangedCallback(_ => RefreshOptionState());
            advanced.Add(_launchToggle);
            advanced.Add(_autoConnectToggle);
            advanced.Add(_keepLastOfflineToggle);
            RefreshOptionState();

            var create = new Button(CreateCustomLab) { text = T("Create Custom Lab", "정한 대로 만들기") };
            create.style.marginTop = 8;
            advanced.Add(create);

            _status = new Label(T("Ready.", "준비됐어요."));
            _status.style.whiteSpace = WhiteSpace.Normal;
            _status.style.marginTop = 10;
            _content.Add(_status);
        }

        private void AddTwoPcControls()
        {
            var heading = new Label(T("Two-PC Test Lab (inside Unity)", "두 PC 시험 (Unity 안에서)"));
            heading.style.fontSize = 16;
            heading.style.unityFontStyleAndWeight = FontStyle.Bold;
            heading.style.marginTop = 10;
            _content.Add(heading);

            var note = new HelpBox(
                T("Open Test Lab on both PCs. No Git, Node.js or SSH setup is needed for this Editor-only smoke check. " +
                  "Both Editors must have the same saved Host Project/Scene and TeamForge package. " +
                  "Host uses existing verified Publish/Start; Guest joins through TF1 session code " +
                  "and separately shared access code, only if not already connected through the Launcher. " +
                  "Connected Guests can Run checks without another invite. " +
                  "This checks networking/presence, not full Transform/Lock or Launcher E2E.",
                  "두 PC에서 모두 이 창을 여세요. Git, Node.js, SSH는 필요 없어요. " +
                  "두 Editor에 같은 Project와 Scene(저장한 것), 같은 TeamForge 패키지가 있어야 해요. " +
                  "Launcher로 이미 참가한 사람은 초대 코드 없이 바로 3번을 누르면 돼요. " +
                  "아니라면 Host가 준 TF1 코드와 액세스 코드를 따로 받아 넣으세요. " +
                  "여기서는 연결과 접속자만 확인해요. 오브젝트가 실제로 같이 움직이는지는 직접 봐 주세요."),
                HelpBoxMessageType.Info);
            note.style.marginTop = 5;
            _content.Add(note);

            var visualNote = new HelpBox(
                T("The same Hierarchy does not prove that both PCs look the same. " +
                  "Select the same object on each PC and compare what its Inspector shows.",
                  "Hierarchy가 같아도 두 PC의 화면이 똑같다는 뜻은 아니에요. " +
                  "각 PC에서 같은 오브젝트를 선택하고 Inspector에 나오는 내용을 비교해 보세요."),
                HelpBoxMessageType.Warning);
            visualNote.style.marginTop = 5;
            _content.Add(visualNote);

            var hostRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 6 } };
            _content.Add(hostRow);
            AddFlexButton(hostRow, new Button(StartTwoPcHost) { text = T("1. Host: Start", "1. Host: 시작") });
            AddFlexButton(hostRow, new Button(CopyTwoPcSessionCode) { text = T("Copy TF1", "TF1 복사") });
            AddFlexButton(hostRow, new Button(CopyTwoPcHostAccessCode) { text = T("Copy access code", "액세스 코드 복사") });

            _twoPcJoinCode = new TextField(T("2. Guest: TF1 code", "2. Guest: TF1 코드")) { isDelayed = false };
            _twoPcJoinCode.style.marginTop = 6;
            _content.Add(_twoPcJoinCode);
            _twoPcAccessCode = new TextField(T("Guest: access code", "Guest: 액세스 코드"))
            {
                isPasswordField = true,
                isDelayed = false,
                tooltip = T("Share separately from the TF1 session code. Not written to disk or diagnostics by Test Lab.",
                    "TF1 코드와 따로 전하세요. 이 창은 액세스 코드를 디스크나 진단 기록에 남기지 않아요."),
            };
            _content.Add(_twoPcAccessCode);

            var guestRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 5 } };
            _content.Add(guestRow);
            AddFlexButton(guestRow, new Button(() => _twoPcJoinCode.value = EditorGUIUtility.systemCopyBuffer)
            {
                text = T("Paste TF1", "TF1 붙여넣기"),
            });
            AddFlexButton(guestRow, new Button(JoinTwoPcSession) { text = T("Guest: Join & check", "Guest: 참가하고 확인") });
            AddFlexButton(guestRow, new Button(RunTwoPcSmokeCheck) { text = T("3. Run checks", "3. 확인하기") });

            _twoPcStatus = new Label(T("NOT RUN — Start Host on PC A, then join from PC B.", "NOT RUN — PC A에서 Host를 시작하고 PC B에서 참가하세요."));
            _twoPcStatus.style.whiteSpace = WhiteSpace.Normal;
            _twoPcStatus.style.marginTop = 5;
            _content.Add(_twoPcStatus);

            var visualRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 7 } };
            _content.Add(visualRow);
            AddFlexButton(visualRow, new Button(InspectSelectedVisuals)
            {
                text = T("Inspect selected object's visuals (local)", "선택한 오브젝트 살펴보기 (이 PC)")
            });
            AddFlexButton(visualRow, new Button(TeamForgeEditComparisonWindow.Open) { text = T("Compare edits between Editors", "두 Editor의 편집 비교") });
            _twoPcVisualStatus = new Label(T("NOT RUN — select the same Scene object on each PC to compare Inspector components.",
                    "NOT RUN — 각 PC에서 같은 Scene 오브젝트를 선택해 비교하세요."));
            _twoPcVisualStatus.style.whiteSpace = WhiteSpace.Normal;
            _twoPcVisualStatus.style.marginTop = 4;
            _content.Add(_twoPcVisualStatus);
        }

        private void StartTwoPcHost()
        {
            CancelTwoPcCheck();
            if (TeamForgeHostFlow.State == TeamForgeHostFlowState.Ready)
            {
                _twoPcStatus.text = T("Host is already Ready. Copy TF1 and access code separately to the Guest.",
                    "Host가 이미 준비됐어요. TF1과 액세스 코드를 따로 복사해 Guest에게 전하세요.");
                return;
            }
            if (TeamForgeHostFlow.IsBusy)
            {
                _twoPcStatus.text = T("Host preparation is already running. Follow the Publish review dialogs.",
                    "Host를 이미 준비하고 있어요. 나오는 올리기 확인 창을 따라가세요.");
                return;
            }
            if (TeamForgeHostFlow.MustConfirmTimedOutStart)
            {
                _twoPcStatus.text = TeamForgeHostFlow.Detail;
                return;
            }
            _twoPcStatus.text = T("Opening the existing secure Host setup. Approve Publish review to start.", "Host를 준비해요. 올리기 확인 창에서 승인하면 시작돼요.");
            TeamForgeHostFlow.StartCollaboration();
        }

        private void CopyTwoPcSessionCode()
        {
            if (TeamForgeHostFlow.State != TeamForgeHostFlowState.Ready)
            {
                _twoPcStatus.text = T("Host is not Ready. Start Host and finish Publish review first.",
                    "Host가 아직 준비되지 않았어요. 먼저 Host를 시작하고 올리기 확인을 마치세요.");
                return;
            }
            if (!TeamForgeJoinCode.TryCreateFresh(out var code, out var error))
            {
                _twoPcStatus.text = T("Cannot create TF1 code: ", "TF1 코드를 만들지 못했어요: ") + error;
                return;
            }
            EditorGUIUtility.systemCopyBuffer = code;
            _twoPcStatus.text = T("TF1 code copied. Share with Guest, then copy access code separately.",
                    "TF1 코드를 복사했어요. Guest에게 전한 뒤 액세스 코드를 따로 복사하세요.");
        }

        private void CopyTwoPcHostAccessCode()
        {
            if (TeamForgeHostFlow.State != TeamForgeHostFlowState.Ready)
            {
                _twoPcStatus.text = T("Host must be Ready before sharing access code.", "Host가 준비된 뒤에 액세스 코드를 복사할 수 있어요.");
                return;
            }
            var token = TeamForgeConnectionService.Settings.EffectiveAuthenticationToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                _twoPcStatus.text = T("No Host access code. LAN Host setup must enable authentication.",
                    "Host의 액세스 코드가 없어요. LAN으로 Host를 열 때 인증을 켜야 해요.");
                return;
            }
            EditorGUIUtility.systemCopyBuffer = token;
            _twoPcStatus.text = T("Access code copied separately. Treat it like a password; not included in TF1.",
                    "액세스 코드를 복사했어요. TF1에는 들어 있지 않으니 비밀번호처럼 다루세요.");
        }

        private void JoinTwoPcSession()
        {
            CancelTwoPcCheck();
            if (TeamForgeConnectionService.State == TeamForgeConnectionState.Connected)
            {
                // A Launcher-provisioned Guest is already in a verified session;
                // do not demand a second TF1/password or silently switch targets.
                if (!string.IsNullOrWhiteSpace(_twoPcJoinCode.value) ||
                    !string.IsNullOrWhiteSpace(_twoPcAccessCode.value))
                {
                    _twoPcStatus.text = T("Already connected. Use Run checks; disconnect before joining a different session.",
                    "이미 연결돼 있어요. 3번 확인하기를 누르세요. 다른 세션에 참가하려면 먼저 연결을 끊으세요.");
                    return;
                }
                RunTwoPcSmokeCheck();
                return;
            }
            var code = _twoPcJoinCode.value?.Trim() ?? string.Empty;
            var token = _twoPcAccessCode.value ?? string.Empty;
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(token))
            {
                _twoPcStatus.text = T("Guest needs TF1 code AND separate Host access code.", "TF1 코드와 Host의 액세스 코드가 둘 다 필요해요.");
                return;
            }
            var settings = TeamForgeConnectionService.Settings;
            var existingCode = settings.AuthenticationToken;
            var useOneShotOverride = !string.IsNullOrWhiteSpace(existingCode) &&
                !string.Equals(existingCode, token, StringComparison.Ordinal);
            if (useOneShotOverride && !EditorUtility.DisplayDialog(
                    T("Use a one-time Guest access code?", "이번에만 이 액세스 코드를 쓸까요?"),
                    T("A different manual access code is saved for this Unity Project. " +
                      "Use the supplied Host code ONLY for the session being joined? " +
                      "The existing saved credential will remain unchanged. " +
                      "A different target or explicit Disconnect clears the temporary authorization.",
                      "이 Unity Project에는 다른 액세스 코드가 저장돼 있어요. 방금 넣은 코드를 이번 참가에만 쓸까요? " +
                      "저장된 코드는 그대로 남아요. 다른 곳에 연결하거나 연결을 끊으면 방금 넣은 코드는 지워져요."),
                    T("Use for this join", "이번에만 쓰기"), T("Cancel", "취소")))
            {
                _twoPcStatus.text = T("Join cancelled. The saved manual access code was not changed.", "참가를 취소했어요. 저장된 액세스 코드는 그대로예요.");
                return;
            }
            if (!TeamForgeQuickStartUtility.TryJoinCode(code, true, out var error))
            {
                _twoPcStatus.text = T("Join refused (Project/Scene identity must match): ", "참가하지 못했어요 (Project와 Scene이 같아야 해요): ") + error;
                return;
            }
            if (!(useOneShotOverride
                    ? TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(settings, token, out error)
                    : TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(token, out error)))
            {
                _twoPcStatus.text = T("Access code rejected: ", "액세스 코드를 쓸 수 없어요: ") + error;
                return;
            }
            _twoPcAccessCode.SetValueWithoutNotify(string.Empty);
            TeamForgeConnectionService.Connect();
            BeginTwoPcCheck();
        }

        private void RunTwoPcSmokeCheck()
        {
            CancelTwoPcCheck();
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Connected)
            {
                _twoPcStatus.text = T("NOT RUN — connect to a verified Host session first.", "NOT RUN — 먼저 Host의 세션에 연결하세요.");
                return;
            }
            BeginTwoPcCheck();
        }

        private void BeginTwoPcCheck()
        {
            CancelTwoPcCheck();
            _twoPcCheckActive = true;
            _twoPcCheckDeadline = EditorApplication.timeSinceStartup + 90.0;
            _twoPcNextStatusAt = 0;
            _twoPcCheckConnectionId = TeamForgeConnectionService.ConnectionId;
            EditorApplication.update -= UpdateTwoPcCheck;
            EditorApplication.update += UpdateTwoPcCheck;
            _twoPcStatus.text = T("RUNNING — waiting for authenticated connection, snapshot, Ping/Pong and remote peer…",
                    "확인 중: 연결, Hierarchy, 서버 응답, 다른 사람을 기다리고 있어요…");
        }

        private void UpdateTwoPcCheck()
        {
            if (!_twoPcCheckActive) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < _twoPcNextStatusAt) return;
            _twoPcNextStatusAt = now + 0.5;

            if (now >= _twoPcCheckDeadline)
            {
                _twoPcStatus.text = T("FAILED [check_timed_out] — the 90-second check deadline expired; restart check.",
                    "실패 [check_timed_out]: 90초가 지났어요. 다시 확인해 주세요.");
                CancelTwoPcCheck();
                return;
            }

            var currentConnection = TeamForgeConnectionService.ConnectionId;
            if (string.IsNullOrWhiteSpace(_twoPcCheckConnectionId) &&
                !string.IsNullOrWhiteSpace(currentConnection))
            {
                _twoPcCheckConnectionId = currentConnection;
            }
            if (!string.IsNullOrWhiteSpace(_twoPcCheckConnectionId) &&
                !string.Equals(_twoPcCheckConnectionId, currentConnection, StringComparison.Ordinal))
            {
                _twoPcStatus.text = T("FAILED — connection changed during test; restart check.", "실패: 확인하는 동안 연결이 바뀌었어요. 다시 확인해 주세요.");
                CancelTwoPcCheck();
                return;
            }

            if (_twoPcPingProbe != null && !_twoPcPingProbe.IsCurrent)
            {
                _twoPcStatus.text = T("FAILED — connection changed during test; restart check.", "실패: 확인하는 동안 연결이 바뀌었어요. 다시 확인해 주세요.");
                CancelTwoPcCheck();
                return;
            }
            if (_twoPcPingProbe == null && TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                !TeamForgeConnectionService.TryPing(out _twoPcPingProbe))
            {
                _twoPcStatus.text = T("FAILED — could not send server Ping; restart check.", "실패: 서버에 신호를 보내지 못했어요. 다시 확인해 주세요.");
                CancelTwoPcCheck();
                return;
            }

            var report = TeamForgeTwoPcSmokeCheck.Capture(_twoPcPingProbe, out var peers);
            if (report.Passed)
            {
                var passedProbe = _twoPcPingProbe;
                CancelTwoPcCheck();
                _twoPcPassedProbe = passedProbe;
                _twoPcPassedPeers = peers.ConvertAll(peer => (peer.userId, peer.connectionId));
                TeamForgeConnectionService.Changed += InvalidatePassedTwoPcCheck;
                TeamForgePresenceService.Registry.Changed += InvalidatePassedTwoPcCheck;
                _twoPcPassedText = T("PASS (connection smoke only) — ", "통과 (연결만 확인): ") + report.Detail;
                _twoPcStatus.text = _twoPcPassedText;
                return;
            }

            _twoPcStatus.text = T("RUNNING [", "확인 중 [") + report.Code + T("] — ", "]: ") + report.Detail;
        }

        private void InspectSelectedVisuals()
        {
            // Read-only: never repair, create a primitive, or infer its type from its name.
            var report = TeamForgeSelectedVisualCheck.Capture(Selection.activeGameObject);
            _twoPcVisualStatus.text = report.Detail;
        }

        private void InvalidatePassedTwoPcCheck()
        {
            if (_twoPcPassedProbe == null) return;
            var localCurrent = _twoPcPassedProbe.IsCurrent;
            if (localCurrent)
            {
                // A check needs one remote member. A newcomer or a reconnected
                // user cannot inherit a PASS from the original connections.
                var registry = TeamForgePresenceService.Registry;
                var localUser = TeamForgePresenceService.LocalUserId;
                foreach (var observed in _twoPcPassedPeers)
                    if (observed.UserId != localUser &&
                        registry.TryGet(observed.UserId, out var member) && member.connectionId == observed.ConnectionId)
                        return;
            }
            ClearPassedTwoPcCheck();
            // An unrelated action (such as copying an invite) may already
            // have replaced the label; do not overwrite that feedback.
            if (_twoPcStatus != null && _twoPcStatus.text == _twoPcPassedText)
                _twoPcStatus.text = localCurrent
                    ? T("NOT RUN — the remote connections from the last check are no longer in Presence. Run checks again with a peer.",
                    "NOT RUN — 지난번에 확인한 사람이 나갔어요. 다른 사람이 있을 때 다시 확인하세요.")
                    : T("NOT RUN — the connection changed after the last check. Run checks on the current session.",
                    "NOT RUN — 확인한 뒤에 연결이 바뀌었어요. 지금 세션에서 다시 확인하세요.");
        }

        private void ClearPassedTwoPcCheck()
        {
            if (_twoPcPassedProbe == null) return;
            TeamForgeConnectionService.Changed -= InvalidatePassedTwoPcCheck;
            TeamForgePresenceService.Registry.Changed -= InvalidatePassedTwoPcCheck;
            _twoPcPassedPeers = null;
            _twoPcPassedProbe = null;
        }

        private void CancelTwoPcCheck()
        {
            _twoPcCheckActive = false;
            _twoPcPingProbe = null;
            EditorApplication.update -= UpdateTwoPcCheck;
            ClearPassedTwoPcCheck();
        }

        private void OnDisable()
        {
            CancelTwoPcCheck();
            if (_twoPcAccessCode != null) _twoPcAccessCode.SetValueWithoutNotify(string.Empty);
        }

        private void CreateStandardLab()
        {
            if (!EditorUtility.DisplayDialog(
                    T("Create standard TeamForge lab?", "기본 시험을 만들까요?"),
                    T("TeamForge will create new B/C clones in the default lab folder, launch both Editors, auto-connect B, and leave C offline for Late Join. Each run uses new folder names and keeps existing labs.",
                    "기본 폴더에 Project를 B와 C로 복사해 둘 다 열고 B만 연결해요. 매번 새 폴더를 쓰고, 전에 만든 것은 그대로 둬요."),
                    T("Create", "만들기"),
                    T("Cancel", "취소")))
            {
                return;
            }

            _status.text = T("Creating A/B/C lab…", "A/B/C 시험을 만들고 있어요…");
            if (!TeamForgeTestLab.TryCreateStandardLab(out var paths, out var error))
            {
                _status.text = error;
                EditorUtility.DisplayDialog("TeamForge Test Lab", error, "OK");
                return;
            }

            _status.text =
                T($"Ready. B will join automatically; C is intentionally offline. {paths.Count} clone(s) launched.",
                    $"Editor {paths.Count}개를 열었어요. B는 자동으로 참가하고, C는 일부러 연결하지 않았어요.");
        }

        private void CreateCustomLab()
        {
            if (string.IsNullOrWhiteSpace(_destinationField.value))
            {
                _status.text = T("Choose a clone destination.", "복사할 폴더를 정하세요.");
                return;
            }

            var count = Mathf.Clamp(_cloneCountField.value, 1, 3);
            if (!EditorUtility.DisplayDialog(
                    T("Create TeamForge Test Lab?", "시험을 만들까요?"),
                    T($"This will create {count} clean Project clone(s) under:\n{_destinationField.value}\n\nEach run uses new folder names. Existing lab folders and their edits will be kept.",
                        $"이 폴더에 Project를 {count}개 복사해요:\n{_destinationField.value}\n\n매번 새 폴더를 쓰고, 전에 만든 것과 거기서 고친 것은 그대로 둬요."),
                    T("Create", "만들기"),
                    T("Cancel", "취소")))
            {
                return;
            }

            if (!TeamForgeTestLab.TryCreateAndLaunchClones(
                    _destinationField.value,
                    count,
                    _launchToggle.value,
                    _autoConnectToggle.value,
                    _keepLastOfflineToggle.value,
                    out var paths,
                    out var error))
            {
                _status.text = error;
                EditorUtility.DisplayDialog("TeamForge Test Lab", error, "OK");
                return;
            }

            if (_autoConnectToggle.value &&
                (TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected ||
                 TeamForgeConnectionService.State == TeamForgeConnectionState.Faulted))
            {
                TeamForgeConnectionService.Connect();
            }

            var lateJoinText = _autoConnectToggle.value && _keepLastOfflineToggle.value && paths.Count > 1
                ? T(" Last clone is intentionally offline for Late Join.", " 마지막 하나는 일부러 연결하지 않았어요.")
                : string.Empty;
            _status.text =
                T($"Created {paths.Count} clone(s). Session: {TeamForgeConnectionService.Settings.SessionId}.",
                    $"Project를 {paths.Count}개 복사했어요. 세션: {TeamForgeConnectionService.Settings.SessionId}.") + lateJoinText;
        }

        private void RevealLastLab()
        {
            if (!TeamForgeTestLab.TryRevealLastLab(out var error))
            {
                _status.text = error;
            }
        }

        private void RefreshOptionState()
        {
            if (_keepLastOfflineToggle == null || _autoConnectToggle == null || _cloneCountField == null)
            {
                return;
            }
            _keepLastOfflineToggle.SetEnabled(_autoConnectToggle.value && _cloneCountField.value > 1);
        }

        private static void AddFlexButton(VisualElement row, Button button)
        {
            button.style.flexGrow = 1;
            button.style.marginRight = 4;
            row.Add(button);
        }
    }
}
