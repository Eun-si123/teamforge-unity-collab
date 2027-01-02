namespace TeamForge.Launcher.Core;

public static partial class LauncherLanguage
{
    internal static readonly IReadOnlyDictionary<string, string> Korean = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // The window
        ["Join a TeamForge project"] = "TeamForge Project에 참가하기",
        ["Paste the invite from your host. TeamForge will verify it, receive the approved project, and open the exact Unity version."] =
            "호스트에게 받은 초대를 붙여 넣으세요. 초대를 확인하고 Project를 받은 뒤 맞는 버전의 Unity로 엽니다.",
        ["Hosting? Set up an existing Unity project…"] = "호스트인가요? 기존 Unity Project 준비하기…",
        ["Set up a Host project"] = "호스트 Project 준비",
        ["Choose Unity project…"] = "Unity Project 선택…",
        ["Install TeamForge"] = "TeamForge 설치",
        ["Install the verified TeamForge package in an existing Unity project. Close Unity for that project first. Your existing assets and package dependency files will not be replaced."] = "검증된 TeamForge 패키지를 기존 Unity Project에 설치합니다. 먼저 해당 Project를 Unity에서 닫으세요. 기존 에셋과 패키지 의존성 파일은 바꾸지 않습니다.",
        ["Host setup requires the complete packaged TeamForge release. Keep its launcher and unity-package folders together."] = "호스트 준비에는 완전한 TeamForge 배포본이 필요합니다. launcher와 unity-package 폴더를 함께 두세요.",
        ["Checking the release package and selected project…"] = "배포 패키지와 선택한 Project를 확인하는 중…",
        ["This exact TeamForge package is already installed. No files were changed."] = "동일한 TeamForge 패키지가 이미 설치되어 있습니다. 파일을 바꾸지 않았습니다.",
        ["Ready to install. Select Install TeamForge to add the package."] = "설치할 준비가 되었습니다. TeamForge 설치를 누르면 패키지를 추가합니다.",
        ["Review canceled. No files were changed."] = "확인을 취소했습니다. 파일을 바꾸지 않았습니다.",
        ["Verifying and preparing installation…"] = "설치할 패키지를 확인하고 준비하는 중…",
        ["All bytes copied. Checking the package before committing…"] = "모든 파일을 복사했습니다. 설치를 확정하기 전에 패키지를 확인합니다…",
        ["TeamForge was installed and the package verified. Open Unity, wait for import, then use TeamForge Home."] = "TeamForge를 설치하고 패키지를 검증했습니다. Unity를 열어 가져오기가 끝난 뒤 TeamForge Home을 사용하세요.",
        ["The installed package or exact Unity version changed. Review the project again."] = "설치된 패키지나 Unity 버전이 바뀌었습니다. Project를 다시 확인하세요.",
        ["Unity started. Wait for package import to finish, then open TeamForge Home to start hosting."] = "Unity를 켰습니다. 패키지 가져오기가 끝난 뒤 TeamForge Home에서 호스팅을 시작하세요.",
        ["Opening Unity was canceled. The installed package remains."] = "Unity 열기를 취소했습니다. 설치된 패키지는 그대로 있습니다.",
        ["Installation canceled before committing the package. You can review the project again."] = "패키지 설치 확정 전에 취소했습니다. Project를 다시 확인할 수 있습니다.",
        ["Cancellation requested. Waiting for the operation to finish safely…"] = "취소를 요청했습니다. 작업이 안전하게 끝날 때까지 기다리는 중…",
        ["Close Unity for this project before installing TeamForge."] = "TeamForge를 설치하기 전에 해당 Project를 Unity에서 닫으세요.",
        ["The selected project Unity version differs from the packaged Unity line."] = "선택한 Project의 Unity 버전은 이 배포본이 지원하는 버전 계열과 다릅니다.",
        ["The project already references TeamForge. Review that dependency before installation."] = "Project에 이미 TeamForge 의존성이 있습니다. 설치 전에 기존 의존성을 확인하세요.",
        ["Another embedded TeamForge package already exists."] = "다른 내장 TeamForge 패키지가 이미 있습니다.",
        ["The project changed since review. Review the installation again."] = "확인한 이후 Project가 바뀌었습니다. 설치 내용을 다시 확인하세요.",
        ["Package committed, but project metadata changed during installation. Review the project before opening Unity."] = "패키지는 설치했지만 설치 도중 Project 메타데이터가 바뀌었습니다. Unity를 열기 전에 Project를 확인하세요.",
        ["Package committed, but final verification could not complete. Review the project before opening Unity."] = "패키지는 설치했지만 마지막 확인을 끝내지 못했습니다. Unity를 열기 전에 Project를 확인하세요.",
        ["Installation did not commit. Temporary installation files could not be removed."] = "설치는 확정되지 않았고 임시 설치 파일을 정리하지 못했습니다.",
        ["Choose a Unity project separate from the release package."] = "배포 패키지와 별도의 Unity Project를 선택하세요.",
        ["Host package is missing."] = "호스트 패키지 폴더를 찾을 수 없습니다. 배포본을 모두 압축 해제했는지 확인하세요.",
        ["Host package inventory failed its compiled integrity pin."] = "호스트 패키지 목록의 무결성 확인에 실패했습니다.",
        ["Host package file differs from its compiled inventory."] = "호스트 패키지 파일이 배포본의 검증 목록과 다릅니다.",
        ["Host package contains an unlisted file."] = "호스트 패키지에 배포본 목록에 없는 파일이 있습니다.",
        ["An existing embedded package is redirected. Review it before installing TeamForge."] = "기존 내장 패키지가 다른 위치를 가리킵니다. TeamForge 설치 전에 확인하세요.",
        ["Temporary installation files could not be removed."] = "임시 설치 파일을 정리하지 못했습니다.",
        ["Host invite"] = "호스트의 초대",
        ["Open invite file…"] = "초대 파일 열기…",
        ["Paste invite + code…"] = "초대 + 코드 붙여 넣기…",
        ["Imports an explicitly shared, plaintext credential-bearing package from the clipboard. It is not an expiring invite."] =
            "호스트가 액세스 코드까지 함께 복사해 준 내용을 클립보드에서 가져옵니다. 코드가 그대로 들어 있고 저절로 만료되지 않습니다.",
        ["Preview invite"] = "초대 미리 보기",
        ["Verified invite"] = "확인된 초대",
        ["Save project in"] = "Project를 저장할 폴더",
        ["Project storage folder (parent)"] = "Project를 저장할 상위 폴더",
        ["TeamForge creates the received project inside this folder and activates it only after every signed file is verified."] =
            "이 폴더 아래에 받은 Project를 만들고 서명된 파일을 모두 확인한 뒤에만 사용합니다.",
        ["Last project sent to Unity"] = "마지막으로 Unity에 연 Project",
        ["Last earlier project opened without joining"] = "참가 없이 마지막에 연 이전 버전 Project",
        ["Earlier local Unity project folder"] = "이전 로컬 Unity Project 폴더",
        ["This earlier copy is separate from the last current project. This saved path is for finding your local work; it does not reopen or join a session."] =
            "이전 버전 사본은 마지막 현재 버전과 별개입니다. 이 경로는 로컬 작업을 찾기 위한 것이며 Unity를 다시 열거나 세션에 참가하지 않습니다.",
        ["Show earlier project folder"] = "이전 Project 폴더 보기",
        ["Actual local Unity project folder"] = "실제 로컬 Unity Project 폴더",
        ["This remembers the project sent to Unity while it was current. It must still be current to reopen here. Unity may still be loading. TeamForge does not register projects in Unity Hub."] =
            "현재 버전일 때 Unity에 연 Project 폴더를 기억합니다. 이 버튼으로 다시 열려면 여전히 현재 버전이어야 합니다. Unity가 아직 불러오는 중일 수 있습니다. TeamForge는 Unity Hub에 Project를 등록하지 않습니다.",
        ["TeamForge could not remember this folder for the next Launcher session. Copy the path before closing."] = "다음 실행을 위해 폴더를 기억하지 못했습니다. 창을 닫기 전에 경로를 복사하세요.",
        ["Open this local project in Unity"] = "이 로컬 프로젝트를 Unity에서 열기",
        ["Last Unity startup that needed checking"] = "확인이 필요했던 마지막 Unity 시작",
        ["Project folder with unconfirmed startup"] = "시작을 확인하지 못한 Project 폴더",
        ["Check the existing Unity window. If it is open, keep working there and save. This folder may contain your saved edits. Do not delete the startup record or open the same copy manually while its status is uncertain."] =
            "기존 Unity 창을 확인하세요. 열려 있다면 그 창에서 작업을 계속하고 저장하세요. 이 폴더에 저장한 편집 내용이 남아 있을 수 있습니다. 상태를 확인하지 못한 동안 시작 기록을 지우거나 같은 사본을 직접 열지 마세요.",
        ["If there is no usable Unity window, create a separate copy of saved work before trying a fresh receive. Keep the original. The saved copy is not a merge or a collaboration session."] =
            "사용할 Unity 창이 없다면 다시 받기 전에 저장한 작업을 별도로 복사하세요. 원본은 그대로 두세요. 이 사본은 병합하거나 협업하는 세션이 아닙니다.",
        ["Hide reminder (keeps startup record)"] = "안내 숨기기 (시작 기록 보존)",
        ["The reminder could not be removed. The startup record was not changed."] = "안내를 지우지 못했습니다. 시작 기록은 바뀌지 않았습니다.",
        ["Show project folder"] = "Project 폴더 보기",
        ["The last project folder is no longer available at this location."] = "이 위치에서 마지막 Project 폴더를 찾을 수 없습니다.",
        ["Windows could not show the project folder. You can copy its path instead."] = "폴더를 열 수 없습니다. 대신 경로를 복사할 수 있습니다.",
        ["Choose…"] = "선택…",
        ["TeamForge protects existing files and activates the project only after every signed file is verified."] =
            "이미 있는 파일은 건드리지 않고, 받은 파일을 모두 확인한 뒤에만 Project를 씁니다.",
        ["Receive and open in Unity"] = "받아서 Unity로 열기",
        ["Pause"] = "일시 정지",
        ["Resume"] = "계속",
        ["Cancel"] = "취소",
        ["Close"] = "닫기",
        ["Checking the bundled TeamForge runtime…"] = "TeamForge에 들어 있는 파일을 확인하는 중…",
        ["Open existing verified project (without joining)"] = "이미 받은 Project 열기 (참가하지 않음)",
        ["Recover saved work from an older revision…"] = "이전 버전에 저장한 작업 되살리기…",
        ["Cancel recovery"] = "되살리기 취소",
        ["Retry"] = "다시 시도",
        ["Paste new Invite"] = "새 초대 붙여 넣기",
        ["Enter access code again"] = "액세스 코드 다시 입력",
        ["Use latest project"] = "최신 Project 받기",
        ["Review update again"] = "바뀐 내용 다시 확인",
        ["Choose Unity executable"] = "Unity.exe 선택",
        ["Choose a shorter project location"] = "더 짧은 경로의 폴더 선택",
        ["Choose a Projects folder"] = "저장할 폴더 선택",
        ["Copy diagnostics"] = "진단 정보 복사",
        ["Save support bundle…"] = "진단 파일 저장…",
        ["Project files received and verified"] = "Project 파일을 모두 받아 확인했습니다",
        ["Open Unity and wait for loading to finish. Then check the collaboration connection in TeamForge Home."] =
            "Unity를 열고 다 불러올 때까지 기다린 뒤, TeamForge 창에서 협업이 연결됐는지 확인하세요.",
        ["Open exact Unity version"] = "맞는 버전의 Unity로 열기",
        ["Select Unity.exe…"] = "Unity.exe 선택…",
        ["Advanced / Technical Details"] = "고급 / 자세한 정보",
        ["Access code (only if your host supplied one)"] = "액세스 코드 (호스트가 알려 준 경우에만)",
        ["Keep access code for retries until this Launcher closes"] = "이 창을 닫을 때까지 액세스 코드 기억하기",
        ["The code stays only in this running Launcher. Show reveals it temporarily; switching windows hides it. Clear, changing the invite, or unchecking the box forgets it."] =
            "코드는 이 창이 열려 있는 동안에만 기억합니다. '보기'를 누르면 잠시 보이고 다른 창으로 가면 다시 가려집니다. '지우기'를 누르거나 초대를 바꾸거나 위의 체크를 풀면 잊습니다.",
        ["Choose an existing copy and receive…"] = "이미 있는 복사본을 골라서 받기…",
        ["Optional. Choose a separate copy of the exact signed Project revision. TeamForge checks and reuses matching files without changing that copy. This choice applies only to the current receive."] =
            "고르지 않아도 됩니다. 같은 버전의 Project 복사본이 따로 있으면 똑같은 파일은 다시 받지 않고 그 복사본에서 가져옵니다. 복사본은 바뀌지 않고, 이번에 받을 때만 적용됩니다.",
        ["Manually verified Unity Editor"] = "직접 고른 Unity Editor",
        ["Diagnostics"] = "진단 정보",
        ["Support bundles are created locally and are not uploaded automatically. The default bundle excludes raw local paths, raw endpoint addresses, access credentials, private keys, environment variables, invites, and project files."] =
            "진단 파일은 이 PC에만 만들어지고 저절로 올라가지 않습니다. 이 PC의 폴더 경로, 접속 주소, 액세스 코드, 비밀 키, 환경 변수, 초대, Project 파일은 넣지 않습니다.",
        ["Node.js and transfer dependencies are private, verified TeamForge components. No system Node.js, npm, PowerShell, or source workspace is required."] =
            "필요한 프로그램은 TeamForge에 모두 들어 있습니다. Node.js 같은 것을 따로 설치하지 않아도 됩니다.",
        ["Access code"] = "액세스 코드",
        ["Access code (visible)"] = "액세스 코드 (보이는 상태)",
        ["Show"] = "보기",
        ["Hide"] = "가리기",
        ["Clear"] = "지우기",
        ["Show access code"] = "액세스 코드 보기",
        ["Hide access code"] = "액세스 코드 가리기",
        ["Clear access code"] = "액세스 코드 지우기",

        // Whether to trust the Host
        ["Trust this TeamForge project?"] = "이 TeamForge Project를 믿나요?",
        ["Confirm the project publisher"] = "누가 보낸 Project인지 확인하세요",
        ["Only continue if this is the project you expected from the host."] = "호스트에게 받기로 한 Project가 맞을 때만 계속하세요.",
        ["Advanced fingerprint details"] = "지문 자세히 보기",
        ["Trust and continue"] = "믿고 계속",

        // What an update changes
        ["Review project update"] = "Project에서 바뀐 내용 확인",
        ["This is the latest signed revision observed by your Guest, not a guarantee that no newer Host publication exists. Approval applies only to the exact revision shown."] =
            "지금까지 확인된 가장 새 버전입니다. 그사이 호스트가 더 새 버전을 올렸을 수도 있습니다. 여기서 받겠다고 하면 화면에 보이는 이 버전만 받습니다.",
        ["Changed project files"] = "바뀐 Project 파일",
        ["Your current project folder stays in place. Save any unsaved work in Unity before switching. Bring your local edits into the new revision manually."] =
            "지금 쓰는 Project 폴더는 그대로 남습니다. 새 버전으로 바꾸기 전에 Unity에서 저장하세요. 이 PC에서만 바꾼 내용은 새 버전으로 직접 옮겨야 합니다.",
        ["Keep current revision"] = "지금 버전 그대로 쓰기",
        ["Saved local changes could not be compared. They may still exist in the current folder."] =
            "이 PC에 저장한 변경을 비교하지 못했습니다. 지금 폴더에 바꾼 내용이 남아 있을 수 있습니다.",
        ["Review the project update to continue."] = "바뀐 내용을 확인하면 계속합니다.",

        // What it is doing
        ["Starting TeamForge"] = "TeamForge 시작",
        ["Starting the Guest Launcher…"] = "TeamForge를 여는 중…",
        ["TeamForge Launcher startup in progress"] = "TeamForge를 여는 중",
        ["TeamForge could not initialize its Launcher. Close any stuck TeamForge process and try again."] =
            "TeamForge를 시작하지 못했습니다. 멈춰 있는 TeamForge가 있으면 끝내고 다시 여세요.",
        ["Ready. Paste the invite from your host."] = "준비됐습니다. 호스트에게 받은 초대를 붙여 넣으세요.",
        ["Invite not yet verified. Preview it or receive the project."] = "아직 확인하지 않은 초대입니다. 미리 보거나 바로 받으세요.",
        ["Closing TeamForge…"] = "TeamForge를 닫는 중…",
        ["Sensitive share detected. Use 'Paste invite + code…' instead of the invite text box."] =
            "액세스 코드가 함께 들어 있는 내용입니다. 이 칸 대신 '초대 + 코드 붙여 넣기…'를 누르세요.",
        ["Sensitive share detected. For a trusted share, use 'Paste invite + code…' instead."] =
            "액세스 코드가 함께 들어 있는 파일입니다. 믿을 수 있는 사람에게 받았다면 내용을 복사하고 '초대 + 코드 붙여 넣기…'를 누르세요.",
        ["Open TeamForge invite"] = "TeamForge 초대 열기",
        ["TeamForge invite (*.json;*.teamforge)|*.json;*.teamforge|All files (*.*)|*.*"] =
            "TeamForge 초대 (*.json;*.teamforge)|*.json;*.teamforge|모든 파일 (*.*)|*.*",
        ["Invite loaded. Preview it before receiving the project."] = "초대를 불러왔습니다. 받기 전에 미리 보세요.",
        ["This optional share includes a REUSABLE server access code in plaintext, not a single-use/expiring capability. Only import it if you trust the Host and the private channel used to receive it. The signed Project invite will still be verified independently. Continue?"] =
            "여기에는 액세스 코드가 그대로 들어 있습니다. 한 번 쓰면 끝나는 코드가 아니라 계속 쓸 수 있는 코드입니다. 호스트를 믿고, 다른 사람이 볼 수 없는 방법으로 받았을 때만 가져오세요. 초대 자체는 따로 확인합니다. 계속할까요?",
        ["Import sensitive TeamForge share?"] = "액세스 코드가 든 초대를 가져올까요?",
        ["Windows could not read the clipboard. Try ‘Paste invite + code…’ again."] =
            "클립보드를 읽지 못했습니다. '초대 + 코드 붙여 넣기…'를 다시 눌러 주세요.",
        ["Shared invite loaded. Review its verified Publisher before receiving."] = "초대와 코드를 가져왔습니다. 받기 전에 누가 보낸 것인지 확인하세요.",
        ["Invite verified. Review the publisher when TeamForge asks, then receive the project."] =
            "초대를 확인했습니다. 이제 받을 수 있습니다. 보낸 사람이 맞는지 물으면 확인해 주세요.",
        ["Checking the invite and destination folder…"] = "초대와 저장할 폴더를 확인하는 중…",
        ["Receiving the approved project…"] = "Project를 받는 중…",
        ["Checking the selected copy and receiving the approved project…"] = "고른 복사본을 확인하고 Project를 받는 중…",
        ["Choose a separate, existing copy of this Project"] = "이미 있는 이 Project의 복사본 선택",
        ["Receive cancelled. Verified progress is preserved for next time."] = "취소했습니다. 지금까지 받은 것은 다음에 이어서 씁니다.",
        ["Receive cancelled before transfer started. Verified progress is preserved."] = "받기 시작하기 전에 취소했습니다. 전에 받은 것은 그대로 있습니다.",
        ["Receiving paused. Verified progress is preserved."] = "멈췄습니다. 지금까지 받은 것은 그대로 있습니다.",
        ["Receiving resumed."] = "다시 받는 중입니다.",
        ["Pausing receive. Waiting for verified progress to settle…"] = "멈추는 중… 지금 받던 것을 마무리하고 있습니다.",
        ["Resuming receive…"] = "다시 받기 시작하는 중…",
        ["Cancelling receive. Verified progress will be preserved…"] = "취소하는 중… 지금까지 받은 것은 남겨 둡니다.",
        ["Cancellation acknowledged. Waiting for receive to stop…"] = "취소하는 중… 받기가 멈추기를 기다리고 있습니다.",
        ["Project activation is already committing. Cancellation was not accepted; completing the verified receive…"] =
            "이미 다 받아서 마무리하는 중이라 취소할 수 없습니다. 끝날 때까지 기다려 주세요…",
        ["Project received and verified. Opening the exact Unity version…"] = "Project를 받아 확인했습니다. 맞는 버전의 Unity로 여는 중…",
        ["Project received and verified. Automatic Unity opening was cancelled; you can open it when ready."] =
            "Project를 받아 확인했습니다. Unity는 열지 않았습니다. 준비되면 직접 여세요.",
        ["Choose a TeamForge projects folder"] = "Project를 저장할 폴더 선택",
        ["Paste the new signed Collaboration Invite from your Host."] = "호스트에게 받은 새 초대를 붙여 넣으세요.",
        ["Enter the access code again, then retry. It will remain only in memory."] = "액세스 코드를 다시 입력하고 '다시 시도'를 누르세요. 코드는 파일에 저장하지 않습니다.",
        ["Could not copy diagnostics. Retry or save a support bundle instead."] = "진단 정보를 복사하지 못했습니다. 다시 시도하거나 진단 파일로 저장하세요.",
        ["Diagnostics copied. Access codes and credentials were redacted."] = "진단 정보를 복사했습니다. 액세스 코드 같은 비밀은 지웠습니다.",
        ["Save TeamForge support bundle (new file only)"] = "TeamForge 진단 파일 저장 (새 파일만)",
        ["TeamForge support bundle (*.zip)|*.zip"] = "TeamForge 진단 파일 (*.zip)|*.zip",
        ["That destination already exists. Choose a new file name."] = "같은 이름의 파일이 이미 있습니다. 다른 이름을 쓰세요.",

        ["The destination already exists. Choose a new file name and save again."] = "같은 이름의 파일이 이미 있습니다. 다른 이름으로 저장하세요.",
        ["TeamForge could not write to that destination. Choose a writable folder and save again."] = "그 폴더에는 저장할 수 없습니다. 다른 폴더를 고르세요.",
        ["The support bundle could not be saved safely."] = "진단 파일을 저장하지 못했습니다.",

        // Progress
        ["Writing and verifying Project files…"] = "Project 파일을 쓰고 확인하는 중…",
        [" There may not be enough free space to finish writing this Project."] = " 남은 공간이 모자라 끝까지 쓰지 못할 수도 있습니다.",
        ["Finding the Host's project data…"] = "호스트에게서 Project를 찾는 중…",
        ["Receiving project data…"] = "Project를 받는 중…",
        ["Project data received. Verifying files before opening Unity…"] = "다 받았습니다. Unity를 열기 전에 파일을 확인하는 중…",
        ["Waiting for Publisher approval…"] = "보낸 사람을 확인해 주기를 기다리는 중…",
        ["Activating the verified Project…"] = "확인한 Project를 쓸 수 있게 준비하는 중…",
        ["The Host cannot provide the remaining data. Retry to reuse verified progress."] =
            "호스트가 나머지를 보내지 못하고 있습니다. 다시 시도하면 받은 데서부터 이어집니다.",
        ["Project verification stopped. Review the error before retrying."] = "Project를 확인하다 멈췄습니다. 오류를 보고 다시 시도하세요.",
        ["ImportingInvite"] = "초대를 읽는 중…",
        ["Connecting"] = "호스트에 접속하는 중…",
        ["Receiving"] = "Project를 받는 중…",
        ["Complete"] = "다 받았습니다.",

        // Failures that say more than their title
        ["This TeamForge Launcher package supports Windows x64 only."] = "TeamForge Launcher는 64비트 Windows(x64)에서만 쓸 수 있습니다.",
        ["Windows did not provide a safe local TeamForge data folder."] = "TeamForge가 데이터를 저장할 폴더를 Windows에서 얻지 못했습니다.",
        ["TeamForge Runtime is damaged."] = "TeamForge에 들어 있는 파일이 손상됐습니다.",
        ["TeamForge's private runtime is missing, damaged, or incompatible. Reinstall this TeamForge Launcher package."] =
            "TeamForge에 들어 있어야 할 파일이 없거나 손상됐습니다. TeamForge Launcher를 다시 설치하세요.",
        ["Windows could not start the bundled TeamForge Runtime."] = "Windows에서 TeamForge의 내부 프로그램을 시작하지 못했습니다.",
        ["TeamForge's bundled runtime did not report ready."] = "TeamForge의 내부 프로그램이 준비되지 않았습니다.",
        ["That invite file could not be read as text. Save it as UTF-8 or ask the Host for a new invite."] =
            "초대 파일을 글자로 읽지 못했습니다. UTF-8로 저장하거나 호스트에게 새 초대를 받으세요.",
        ["That invite file could not be opened safely."] = "초대 파일을 열지 못했습니다.",
        ["No valid TeamForge shared invite package was found on the clipboard."] = "클립보드에 초대와 코드가 함께 든 내용이 없습니다.",
        ["This invite could not be verified safely."] = "초대를 확인하지 못했습니다.",
        ["The folder picker could not open. Try again, or receive without using a copy."] =
            "폴더 선택 창을 열지 못했습니다. 다시 시도하거나 복사본 없이 받으세요.",
        ["Receive cancelled after invalid publisher trust. Verify project state before retrying."] =
            "보낸 사람 정보가 올바르지 않아 받기를 취소했습니다. 다시 시도하기 전에 Project를 확인하세요.",
        ["Project activation failed after invalid publisher trust. Verify project state before retrying."] =
            "보낸 사람 정보가 올바르지 않아 Project를 준비하지 못했습니다. 다시 시도하기 전에 Project를 확인하세요.",
        ["Receive ended with an error after invalid publisher trust. Verify project state before retrying."] =
            "보낸 사람 정보가 올바르지 않아 받기가 오류로 끝났습니다. 다시 시도하기 전에 Project를 확인하세요.",
        ["Runtime reported completion after invalid publisher trust. No automatic opening. Verify project state."] =
            "보낸 사람 정보가 올바르지 않은데도 받기가 끝났다고 합니다. 자동으로 열지 않았으니 Project를 확인하세요.",
        ["Receive stopped during cancellation. Verify project state before retrying."] =
            "취소하는 도중에 받기가 멈췄습니다. 다시 시도하기 전에 Project를 확인하세요.",
        ["TeamForge stopped before activating the project."] = "Project를 쓸 수 있게 준비하기 전에 멈췄습니다.",
        ["Invalid publisher trust. Requesting cancellation; receive has not stopped yet."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소하는 중이며 아직 멈추지 않았습니다.",
        ["Invalid publisher trust. Cancellation acknowledged; waiting for receive to end."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소했고 받기가 멈추기를 기다리는 중입니다.",
        ["Invalid publisher trust. Cancellation not confirmed; verify project state."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소됐는지 알 수 없으니 Project를 확인하세요.",
        ["Invalid publisher trust. Cancellation failed; verify project state."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소하지 못했으니 Project를 확인하세요.",
        ["Invalid publisher trust. Cancellation timed out; verify project state."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소에 답이 없으니 Project를 확인하세요.",
        ["Invalid publisher trust. Cancellation channel failed; verify project state."] =
            "보낸 사람 정보가 올바르지 않습니다. 취소를 전하지 못했으니 Project를 확인하세요.",
        ["TeamForge received an invalid publisher trust challenge. Cancellation is not yet confirmed."] =
            "보낸 사람 정보가 올바르지 않습니다. 아직 취소되지 않았습니다.",
        ["TeamForge could not confirm cancellation safely."] = "취소됐는지 확인하지 못했습니다.",
        ["TeamForge did not accept the pause/resume request."] = "멈추거나 계속하지 못했습니다.",
        ["TeamForge did not confirm cancellation yet."] = "아직 취소됐다는 답이 없습니다.",
        ["TeamForge did not confirm the pause/resume command."] = "멈추거나 계속했다는 답이 없습니다.",
        ["TeamForge could not confirm the receive control request."] = "요청이 전해졌는지 확인하지 못했습니다.",
        ["Choose a regular local folder for TeamForge projects."] = "이 PC에 있는 일반 폴더를 고르세요.",
        ["This Host needs an access code."] = "이 호스트에 접속하려면 액세스 코드가 필요합니다.",
        ["TeamForge could not finish the project update review safely."] = "바뀐 내용을 확인하는 과정을 끝내지 못했습니다.",

        // Unity
        ["Receive the verified project before selecting Unity."] = "Project를 받은 뒤에 Unity를 고를 수 있습니다.",
        ["TeamForge will check the default Unity Hub location. To use another installation, select Unity.exe."] =
            "Unity Hub의 기본 설치 위치에서 찾습니다. 다른 곳에 설치했다면 Unity.exe를 직접 고르세요.",
        ["Exact Unity Editor verified. You can open the project now."] = "맞는 버전의 Unity입니다. 이제 Project를 열 수 있습니다.",
        ["Exact Unity Editor verified. Open the existing verified project without joining the failed session."] =
            "맞는 버전의 Unity입니다. 세션에 참가하지 않고 이미 받은 Project를 열 수 있습니다.",
        ["Windows denied access to the selected Unity Editor. Choose an accessible Unity.exe."] =
            "고른 Unity를 실행할 권한이 없습니다. 열 수 있는 Unity.exe를 고르세요.",
        ["Windows could not open or inspect the selected Unity Editor. Choose an accessible Unity.exe and try again."] =
            "고른 Unity를 열어 확인하지 못했습니다. 열 수 있는 Unity.exe를 골라 다시 시도하세요.",
        ["Close the Unity that has this project open first."] = "이 Project를 열어 둔 Unity를 먼저 닫으세요.",
        ["No previously verified project is available to open."] = "전에 받아 둔 Project가 없습니다.",
        ["Checking the existing local project before opening Unity…"] = "Unity를 열기 전에 이미 받은 Project를 확인하는 중…",
        ["Preparing the existing project without joining the session…"] = "세션에 참가하지 않고 이미 받은 Project를 준비하는 중…",
        ["Unity could not open the existing verified project safely."] = "이미 받은 Project를 Unity로 열지 못했습니다.",
        ["Checking the received project before opening Unity…"] = "Unity를 열기 전에 받은 Project를 확인하는 중…",
        ["Preparing the received project for Unity…"] = "받은 Project를 Unity로 열 준비를 하는 중…",
        ["Neither the verified Active project drive nor the execution alias drive supports a safe TeamForge execution alias. In Launcher, choose a shorter Projects folder on a local fixed NTFS or ReFS drive and receive the project again. Leave the existing files untouched."] =
            "이 드라이브에서는 긴 경로를 줄여 Unity로 열 수가 없습니다. 이 PC에 달린 NTFS나 ReFS 드라이브에서 경로가 더 짧은 폴더를 고르고 다시 받으세요. 있던 파일은 그대로 두세요.",
        ["The verified Active project drive does not support a safe TeamForge execution alias. In Launcher, choose a shorter Projects folder on a local fixed NTFS or ReFS drive and receive the project again. Leave the existing files untouched."] =
            "이 드라이브에서는 긴 경로를 줄여 Unity로 열 수가 없습니다. 이 PC에 달린 NTFS나 ReFS 드라이브에서 경로가 더 짧은 폴더를 고르고 다시 받으세요. 있던 파일은 그대로 두세요.",
        ["The execution alias drive does not support a safe TeamForge execution alias. Choose a shorter Projects folder in Launcher and receive the project again. Leave the existing files untouched."] =
            "이 PC에서는 긴 경로를 줄여 Unity로 열 수가 없습니다. 경로가 더 짧은 폴더를 고르고 다시 받으세요. 있던 파일은 그대로 두세요.",
        ["This PC does not provide a safe TeamForge execution-alias strategy. Choose a shorter Projects folder in Launcher and receive the project again. Leave the existing files untouched."] =
            "이 PC에서는 긴 경로를 줄여 Unity로 열 수가 없습니다. 경로가 더 짧은 폴더를 고르고 다시 받으세요. 있던 파일은 그대로 두세요.",
        ["This project is no longer the current version. Receive it again to join online."] =
            "이 Project는 이제 최신 버전이 아닙니다. 협업에 참가하려면 다시 받으세요.",
        ["Unity could not open the verified Active project safely. Receive it again before retrying."] =
            "받은 Project를 Unity로 열지 못했습니다. 다시 받은 뒤 시도하세요.",
        ["Unity handoff cleanup could not complete safely. Receive the project again."] =
            "Unity를 열 준비를 정리하지 못했습니다. Project를 다시 받으세요.",
        ["Unity version is not installed or cannot be found."] = "맞는 버전의 Unity가 없거나 찾을 수 없습니다.",

        // Separate copy of a remembered signed revision's saved content
        ["Create copy of saved work…"] = "저장한 작업 사본 만들기…",
        ["Last confirmed saved copy (Unity review required)"] = "마지막으로 확인된 작업 사본 (Unity에서 확인 필요)",
        ["Saved copy project folder"] = "저장한 사본 프로젝트 폴더",
        ["Show saved copy folder"] = "저장한 사본 폴더 열기",
        ["Choose a separate folder for the saved copy"] = "저장한 작업 사본을 만들 폴더 선택",
        ["Save any open Unity work first, if possible. Copy saved Unity project content to a separate folder; unsaved changes, local settings, caches and excluded files are not included. This is not a full backup or merge. The original and startup record stay untouched. Nothing opens or joins automatically."] =
            "가능하면 열려 있는 Unity 작업을 먼저 저장하세요. 저장한 Unity 프로젝트 내용을 별도 폴더에 복사합니다. 저장하지 않은 변경, 로컬 설정, 캐시와 제외된 파일은 들어가지 않습니다. 전체 백업이나 병합이 아닙니다. 원본과 시작 기록은 그대로 두고 Unity를 자동으로 열거나 협업에 참가하지 않습니다.",
        ["Create a separate saved copy"] = "저장한 작업 사본 만들기",
        ["Could not select the saved-copy folders. The original project was not changed."] = "폴더를 고르지 못했습니다. 원래 프로젝트는 바꾸지 않았습니다.",
        ["Creating a separate copy of saved Unity work…"] = "저장한 Unity 작업의 사본을 만드는 중…",
        ["Separate saved copy created. Review it before use; the original project was not changed."] = "작업 사본을 만들었습니다. 사용하기 전에 확인하세요. 원래 프로젝트는 바꾸지 않았습니다.",
        ["This storage could not safely finish the saved copy. No copy was confirmed. Choose another folder or drive; keep the original."] = "이 저장 장치에서 사본을 안전하게 완료하지 못했습니다. 사본 완성을 확인하지 못했으니 다른 폴더나 드라이브를 고르세요. 원본은 그대로 두세요.",
        ["Saved copy could not be confirmed. Inspect the selected folder and keep the original project."] = "사본이 제대로 만들어졌는지 확인하지 못했습니다. 고른 폴더를 확인하고 원래 프로젝트는 그대로 두세요.",

        ["A referenced local Package is not included in the project files that TeamForge can copy. Keep the original. Use a Package folder inside the project outside excluded or generated folders, update the dependency reference, then retry."] =
            "참조하는 로컬 Package가 TeamForge에서 복사할 수 있는 프로젝트 파일에 포함되지 않았습니다. 원본은 그대로 두세요. 제외되거나 자동 생성되는 폴더 밖의 프로젝트 내부 Package 폴더를 사용하고 의존성 경로를 바꾼 뒤 다시 시도하세요.",
        ["This version cannot copy a referenced compressed local Package. Keep the original. Use its unpacked Package folder inside the project and update the dependency reference, then retry."] =
            "현재 버전은 참조하는 압축 로컬 Package를 복사할 수 없습니다. 원본은 그대로 두세요. 프로젝트 안에 압축을 푼 Package 폴더를 사용하고 의존성 경로를 바꾼 뒤 다시 시도하세요.",

        // Saved work of an older revision
        ["Choose the older TeamForge project containing your saved work"] = "저장한 작업이 들어 있는 이전 Project 선택",
        ["Choose a separate folder for the recovery draft"] = "되살린 작업을 만들 폴더 선택",
        ["Save any remaining changes in the older Unity project first. TeamForge will create a separate draft using the current approved revision and saved older changes. Conflicts are preserved separately. Newer local edits and unsaved changes are not included. Neither original is overwritten, and the draft will not open or join Unity automatically."] =
            "이전 Project가 Unity에 열려 있으면 먼저 저장하세요. 지금 버전에 이전에 저장한 변경을 합친 사본을 따로 만듭니다. 서로 겹쳐 합칠 수 없는 파일은 따로 남겨 둡니다. 지금 버전에서 새로 바꾼 것과 저장하지 않은 것은 들어가지 않습니다. 원래 있던 두 Project는 바뀌지 않고, 만든 사본을 저절로 열거나 협업에 연결하지 않습니다.",
        ["Recover saved work"] = "저장한 작업 되살리기",
        ["Could not select the recovery folders. The original projects were not changed."] = "폴더를 고르지 못했습니다. 원래 Project는 바뀌지 않았습니다.",
        ["Finding retained project revisions…"] = "남아 있는 이전 버전을 찾는 중…",
        ["Comparing saved work and creating a separate recovery draft…"] = "저장한 작업을 비교해 사본을 만드는 중…",
        ["The recovery draft was created, but Windows could not open its folder."] = "사본은 만들었지만 폴더를 열지 못했습니다.",
        ["Recovery result could not be confirmed. Inspect the selected output folder; neither original was intentionally changed."] =
            "제대로 만들어졌는지 확인하지 못했습니다. 고른 폴더를 확인해 주세요. 원래 Project는 바꾸지 않았습니다.",
        ["Cancelling recovery…"] = "되살리기를 취소하는 중…",
        ["Cancellation was not accepted. Waiting for the recovery result…"] = "이미 끝나 가서 취소할 수 없습니다. 결과를 기다리는 중…",
        ["Cancellation could not be confirmed. Recovery is still being checked."] = "취소됐는지 알 수 없습니다. 되살리기가 어떻게 됐는지 계속 확인하고 있습니다.",
        ["Review recovered work"] = "되살린 작업 확인",
        ["Start with recovery-review.txt in the review folder. It lists related conflict paths and where to find the preserved work. Neither project was overwritten."] =
            "확인 폴더의 recovery-review.txt부터 보세요. 합치지 못한 파일과 그 내용을 따로 남겨 둔 곳이 적혀 있습니다. 원래 두 Project는 바뀌지 않았습니다.",
        ["Start with recovery-review.json in the review folder. Neither project was overwritten."] =
            "확인 폴더의 recovery-review.json부터 보세요. 원래 두 Project는 바뀌지 않았습니다.",
        ["Open review folder"] = "확인 폴더 열기",
        ["Open candidate folder"] = "만든 사본 열기",
        ["Open preserved files"] = "따로 남긴 파일 열기",
        ["Choose saved work to recover"] = "되살릴 작업 선택",
        ["No verified older revisions were found in this Projects folder."] = "이 폴더에는 이전 버전이 없습니다.",
        ["Choose the older saved project and the current approved revision it will be compared with."] =
            "저장한 작업이 있는 이전 버전과, 그것을 비교할 지금 버전을 고르세요.",
        ["Choose revision"] = "선택",
        ["Show the earlier versions"] = "이전 버전 폴더 열기",
        ["Windows could not open the folder of the earlier versions."] = "이전 버전이 있는 폴더를 열지 못했습니다.",
        ["Browse for folder…"] = "폴더 직접 찾기…",

        // Labels of what an invite says
        ["Project"] = "Project",
        ["Host"] = "호스트",
        ["Approved Baseline"] = "Project 버전",
        ["Publisher fingerprint"] = "보낸 사람의 지문",
        ["Project UUID"] = "Project UUID",
        ["Owner fingerprint"] = "소유자의 지문",
        ["Previous owner"] = "이전 소유자",
        ["Previous publisher"] = "이전에 보낸 사람",
        ["Contains scripts"] = "스크립트 포함",
        ["Contains packages"] = "패키지 포함",
        ["none"] = "없음",
        ["yes"] = "예",
        ["no"] = "아니요",
        ["unknown"] = "알 수 없음",
    };
}
