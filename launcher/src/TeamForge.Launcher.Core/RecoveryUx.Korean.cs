namespace TeamForge.Launcher.Core;

public static partial class RecoveryUx
{
    // What Resolve says, for a Korean Windows. The codes and what can be done are its own.
    // Null for a code it doesn't know.
    internal static (string Title, string Message)? InKorean(string code, DiagnosticContext state, bool canOpenExisting)
    {
        switch (code)
        {
            case "teamforge_version_mismatch":
                var inviteVersion = string.IsNullOrWhiteSpace(state.InviteProductVersion) ? "알 수 없음" : state.InviteProductVersion;
                return ("TeamForge 버전이 다릅니다",
                    $"초대: TeamForge {inviteVersion}\nLauncher: TeamForge {state.LauncherVersion}\n호스트와 같은 버전이나 더 새 버전의 Launcher를 쓰세요.");
            case "invalid_bootstrap_invite":
            case "invalid_invite":
            case "invalid_join_code":
            case "invite_file_invalid":
            case "invite_invalid":
                return ("초대가 올바르지 않습니다", "호스트에게 새 초대를 받아 다시 붙여 넣으세요.");
            case "realtime_session_missing":
                return ("Project를 받기만 하는 초대입니다", "협업에는 참가할 수 없는 초대입니다. 호스트에게 협업을 시작하고 새 초대를 보내 달라고 하세요.");
            case "session_replaced":
                return ("호스트가 새 세션을 시작했습니다", "이 초대는 지난 세션의 것입니다. 호스트에게 새 초대를 받아 붙여 넣으세요.");
            case "access_code_missing":
                return ("액세스 코드가 필요합니다", "액세스 코드는 초대에 들어 있지 않습니다. 호스트에게 물어보고 위에 입력하세요.");
            case "project_already_open":
                return ("이 Project가 이미 Unity에 열려 있습니다",
                    "그 Unity에서 저장하고 닫은 뒤 여기서 다시 여세요. 받은 Project와 액세스 코드는 그대로 있습니다.");
            case "access_code_incorrect":
            case "invalid_authentication_token":
                return ("액세스 코드가 맞지 않습니다", "액세스 코드를 다시 입력하세요. 코드는 저장하거나 화면에 표시하지 않습니다.");
            case "coordinator_error":
            case "coordinator_closed":
            case "coordinator_timeout":
            case "host_unreachable":
                return ("호스트에 접속할 수 없습니다", "호스트가 협업을 켜 두었는지, 같은 네트워크에 있는지 확인하고 다시 시도하세요." +
                    (canOpenExisting ? " '이미 받은 Project 열기'를 누르면 이 PC에 있는 것을 열 수 있지만 협업에는 참가하지 않습니다." : string.Empty));
            case "baseline_unavailable":
                return ("호스트의 Project를 아직 받을 수 없습니다",
                    "호스트가 아직 Project를 공유하지 않았다면 공유해 달라고 하세요. 이미 공유했다면 호스트를 켜 둔 채로 다시 시도하세요.");
            case "invite_conflict":
            case "untrusted_owner":
            case "guest_trust_project_conflict":
            case "project_uuid_mismatch":
            case "project_identity_mismatch":
                return ("다른 협업의 Project입니다", "이미 있는 Project는 바꾸지 않았습니다. 이 Project에 맞는 초대를 붙여 넣으세요.");
            case "project_updated":
            case "scene_baseline_mismatch":
            case "baseline_revision_mismatch":
                return (code == "scene_baseline_mismatch" ? "저장된 Scene이 호스트의 지금 버전과 다릅니다" : "Project가 새 버전으로 바뀌었습니다",
                    "최신 Project를 받거나 여세요. 버전이 다른 채로 참가할 수는 없습니다.");
            case "publisher_not_trusted":
                return ("보낸 사람을 믿지 않는다고 했습니다",
                    "다시 시도하면 보낸 사람의 지문을 다시 볼 수 있습니다. 호스트에게 지문이 맞는지 확인한 뒤 계속하세요. 기다리던 초대가 아니라면 새 초대를 받으세요.");
            case "project_update_declined":
                return ("바뀐 내용을 받지 않았습니다", "이미 있는 Project 폴더는 그대로 있습니다. 준비되면 바뀐 내용을 다시 확인할 수 있습니다.");
            case "guest_saved_work_changed":
                return ("확인하는 사이 저장한 작업이 바뀌었습니다", "이미 있는 Project 폴더는 그대로 있습니다. 받기 전에 지금 저장된 내용으로 다시 확인하세요.");
            case "project_update_stale":
                return ("확인하는 사이 Project가 새 버전으로 바뀌었습니다", "받기 전에 가장 최근에 바뀐 내용을 다시 확인하세요.");
            case "matching_copy_picker_unavailable":
                return ("폴더 선택 창을 열지 못했습니다", "복사본 없이 다시 시도하거나, '고급'에서 폴더를 다시 골라 보세요.");
            case "matching_copy_path_unavailable":
            case "matching_copy_descriptor_unavailable":
            case "matching_copy_identity_mismatch":
            case "matching_copy_version_mismatch":
            case "matching_copy_identity_changed":
            case "matching_copy_scan_limit":
            case "matching_copy_scan_failed":
                return ("고른 복사본을 쓸 수 없습니다", code == "matching_copy_scan_limit"
                    ? "고른 복사본이 너무 커서 확인할 수 없습니다. 복사본 없이 다시 시도하세요."
                    : "복사본 없이 다시 시도하거나, '고급'에서 똑같은 버전의 다른 복사본을 고르세요.");
            case "project_destination_name_too_long":
                return ("이 드라이브에 쓰기에는 경로가 너무 깁니다",
                    "더 짧은 경로의 폴더를 써 보세요. 파일이나 폴더 이름 자체가 너무 길면 호스트에게 Unity에서 이름을 줄이고 다시 공유해 달라고 하세요.");
            case "unity_version_probe_timeout":
                return ("Unity 버전을 확인하는 데 너무 오래 걸립니다",
                    $"Unity {state.UnityVersion}인지 제때 확인하지 못했습니다. 그 버전의 Unity.exe를 다시 골라 주세요.");
            case "unity_executable_unavailable":
                return ("Unity를 확인하지 못했습니다", $"Unity {state.UnityVersion}의 Unity.exe 중 열 수 있는 것을 골라 다시 시도하세요.");
            case "unity_editor_missing":
            case "unity_version_mismatch":
                return ("맞는 버전의 Unity가 없거나 찾을 수 없습니다", $"Unity {state.UnityVersion}을(를) 설치하거나, 그 버전의 Unity.exe를 직접 고르세요.");
            case "destination_contains_unmanaged_content":
                return ("이 폴더에는 저장할 수 없습니다",
                    "TeamForge가 만들지 않은 내용이 들어 있습니다. 비어 있는 다른 폴더를 고르세요. 이 폴더에 되살리고 싶은 TeamForge Project가 있다면 먼저 백업에서 되돌린 뒤 다시 시도하세요. 계속하려고 파일을 지우지는 마세요. " +
                    "같은 버전의 Project 복사본이 따로 있다면, 저장할 폴더를 먼저 고른 뒤 '고급'의 '이미 있는 복사본을 골라서 받기'를 쓰세요. 복사본은 바뀌지 않습니다.");
            case "destination_is_project_directory":
                return ("Project 하나의 폴더를 골랐습니다", "고른 폴더는 TeamForge Project 하나입니다. 그 위에 있는, Project들을 저장하는 폴더를 고르세요.");
            case "destination_invalid":
            case "unsafe_guest_destination":
            case "invalid_guest_destination":
                return ("이 폴더에는 저장할 수 없습니다", "이 PC에 있는 일반 폴더를 고르세요. 드라이브 자체나 파일, 링크는 쓸 수 없습니다. 있던 파일은 그대로 두세요.");
            case "destination_overlaps_runtime":
                return ("TeamForge가 설치된 폴더와 겹칩니다",
                    "TeamForge Launcher가 있는 폴더의 안도 바깥도 아닌 다른 폴더를 고르세요. 설치된 파일은 그대로 두세요.");
            case "path_length_risk":
                return ("Project 경로가 너무 깁니다", "이 PC에서 Unity가 쓸 짧은 경로를 만들지 못했습니다. 다른 폴더를 고르거나 '자세한 정보'를 확인하고 다시 시도하세요.");
            case "runtime_start_failed":
                return ("TeamForge의 내부 프로그램을 시작하지 못했습니다",
                    "창을 닫고, 압축을 전부 풀었는지 확인한 뒤 다시 여세요. Windows가 실행을 막는다면 PC 관리자에게 물어보세요.");
            case "runtime_integrity_failed":
            case "runtime_missing":
                return ("TeamForge에 들어 있는 파일이 손상됐습니다", string.IsNullOrWhiteSpace(state.RuntimeVerificationStage)
                    ? "안전하게 멈췄습니다. 같은 버전의 Launcher를 다시 설치하세요."
                    : $"확인하다 멈춘 곳: {state.RuntimeVerificationStage}. 같은 버전의 Launcher를 다시 설치하세요.");
            case "runtime_protocol_error":
            case "runtime_exited":
                return ("TeamForge의 내부 프로그램이 응답하지 않습니다",
                    "TeamForge Launcher를 껐다 켜고 다시 시도하세요. 또 그러면 '자세한 정보'를 TeamForge 쪽에 알려 주세요.");
            case "guest_online_project_superseded":
                return ("받은 Project가 이제 최신 버전이 아닙니다", "협업에 참가하기 전에 지금 버전을 받으세요. 초대가 오래됐다면 호스트에게 새 초대를 받으세요." +
                    (canOpenExisting ? " 참가하지 않고 전에 받은 것을 열 수도 있습니다." : string.Empty));
            case "guest_handoff_write_failed":
                return ("Project는 받았지만 열지 못했습니다",
                    "Launcher의 데이터 폴더에 쓸 수 있는지, 남은 공간이 충분한지 확인하세요. 같은 초대로 다시 시도하면 받은 Project를 그대로 씁니다.");
            case "guest_activation_failed":
                return ("이 PC에서 Project를 준비하지 못했습니다",
                    "저장할 폴더에 쓸 수 있는지, 남은 공간이 충분한지 확인하고 다시 시도하세요. 계속 안 되면 진단 정보를 복사해 두세요." +
                    (canOpenExisting ? " '이미 받은 Project 열기'가 보이면 그것을 대신 쓸 수도 있습니다." : string.Empty));
            case "direct_transfer_unavailable":
            case "peer_http_error":
            case "required_revision_download_failed":
                return ("필요한 버전을 받지 못했습니다", state.PreviousVerifiedActiveAvailable
                    ? "다시 시도하면 이미 받은 데이터는 되도록 다시 씁니다. 전에 받은 Project는 그대로 있습니다."
                    : "호스트를 켜 둔 채로 다시 시도하세요. 이미 받은 데이터는 되도록 다시 씁니다.");
            case "active_teamforge_package_missing":
            case "active_teamforge_package_invalid":
            case "active_teamforge_package_incompatible":
                return ("받은 Project를 TeamForge로 열 수 없습니다", "호스트에게 같은 버전의 TeamForge 패키지를 Project에 넣고 다시 공유해 달라고 하세요.");
            case "metadata_too_large":
                return ("공유할 때 보내는 목록이 너무 큽니다",
                    "Project 전체 크기가 아니라 파일 목록 크기에 걸린 제한입니다. 진단 정보를 호스트에게 보내 이 버전과 TeamForge 버전을 확인해 달라고 하세요.");
            case "invalid_project_metadata":
                return ("이 PC에 있는 Project의 정보가 손상됐거나 맞지 않습니다", "그 Project를 백업에서 되돌리거나, 저장할 폴더를 다른 곳으로 고르세요.");
            case "unity_startup_unknown":
                return ("Unity 시작을 확인하지 못했습니다", "Unity가 이미 시작 중일 수 있습니다. 기존 Unity 창과 저장 폴더를 확인하세요. 시작 결과를 알 수 없는 동안 같은 사본을 다시 열거나 시작 기록을 지우지 마세요.");
            case "unity_startup_unresolved":
                return ("이전 Unity 시작을 확인해야 합니다", "TeamForge는 새 Unity를 실행하지 않았습니다. 기존 Unity 창과 저장 폴더를 확인하세요. 시작 기록으로 이전 프로세스가 종료됐는지 확인하지 못했습니다.");
            case "port_conflict":
            case "lifecycle_identity_mismatch":
                return ("협업에 쓸 포트를 다른 프로그램이 쓰고 있습니다",
                    "어떤 프로그램인지 알 수 없어서 끄지 않았습니다. 그 프로그램을 닫거나 다른 포트를 고른 뒤 다시 시도하세요.");
            default:
                return null;
        }
    }

    private static (string Title, string Message) UnknownInKorean(DiagnosticContext state) =>
        ("작업을 끝내지 못했습니다", state.PreviousVerifiedActiveAvailable
            ? "전에 받은 Project는 그대로 있습니다. 다시 시도하기 전에 진단 정보를 복사해 두세요."
            : "진단 정보를 복사해 두고, 안내된 내용을 확인한 뒤 다시 시도하세요.");
}
