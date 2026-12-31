using System;
using System.Collections.Generic;

namespace EunSung.TeamForge
{
    // What FromStableCode says, for whoever has the window in Korean.
    internal static partial class TeamForgeRecoveryUx
    {
        private const string LookAtDetails = "'고급 / 기술 세부 정보'에 ";

        private static readonly Dictionary<string, (string Title, string Message)> Korean = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["scene_baseline_mismatch"] = ("저장된 Scene이 Host가 공유한 것과 다릅니다",
                "지금 작업을 저장하거나 따로 백업한 뒤 Host와 같은 Project를 여세요. Windows에서는 Guest Launcher에 협업 초대를 넣으면 업데이트를 확인하고 받을 수 있습니다. 이 확인은 건너뛸 수 없습니다."),
            ["project_identity_mismatch"] = ("다른 협업의 Project입니다", "Host에게 받은 Project를 여세요. 지금 연 Project는 바뀌지 않았습니다."),
            ["port_conflict"] = ("다른 프로그램이 이 포트를 쓰고 있습니다",
                "TeamForge가 켠 것인지 확인할 수 없어 그 프로그램을 끄지 않았습니다. 그 프로그램을 끄거나 다른 포트를 쓰세요. " +
                "'협업 중지'를 누른 뒤 '수동 연결 설정'에서 호스트 주소의 마지막 콜론 뒤 숫자를 바꾸면 됩니다. 그런 다음 다시 시작하세요."),
            ["durable_store_busy"] = ("세션 저장소를 다른 곳에서 쓰고 있습니다",
                "이 Project로 켜 둔 다른 Host가 있으면 먼저 정상적으로 중지하세요. 포트를 바꿔도 해결되지 않습니다. 세션 파일은 그대로 두고 '협업 시작'을 다시 누르세요."),
            ["lifecycle_identity_mismatch"] = ("협업 서버가 맞는지 확인하지 못했습니다",
                "포트가 겹쳤다는 뜻은 아닙니다. " + LookAtDetails + "무엇을 확인하지 못했는지 나옵니다. 전에 켠 협업 서버가 꺼졌는지 확인한 뒤 다시 시작하세요."),
            ["project_registry_limit"] = ("협업 서버에 Project를 더 등록할 수 없습니다", "이 Project는 등록되지 않았습니다. 진단을 복사해서 서버 관리자에게 보여 주세요."),
            ["access_code_incorrect"] = ("액세스 코드가 맞지 않습니다", "액세스 코드를 다시 입력하세요. 입력한 코드는 진단에 남지 않습니다."),
            ["coordinator_timeout"] = ("협업 서버가 제때 대답하지 않았습니다",
                "Host의 주소와 방화벽을 확인하고, 협업 서버가 켜져 있는지 보세요. 어디에서 막혔는지는 이것만으로 알 수 없으니 진단을 복사해 두세요."),
            ["durable_session_archive_failed"] = ("지난 세션을 보관하지 못했습니다",
                "새로 공유하기 전에 멈췄습니다. 세션 파일은 지우지 마세요. TeamForge Projects 폴더에 쓸 수 있는지, 전에 켠 협업 서버가 꺼졌는지 확인한 뒤 다시 시작하세요."),
            ["case_collision"] = ("Windows에서 이름이 겹치는 파일이 있습니다", "대문자와 소문자만 다른 파일이나 폴더 이름이 있습니다. 하나의 이름을 바꾸고 다시 시작하세요."),
            ["teamforge_package_not_transferable"] = ("이대로는 팀원이 Project를 열 수 없습니다",
                "TeamForge가 팀원에게 같이 가지 않는 방법으로 설치되어 있습니다(Git 주소, 다른 이름의 폴더 등). " +
                "TeamForge 패키지를 이 Project의 Packages/com.eunsung.teamforge 폴더에 넣고 Packages/manifest.json에서 그 줄을 지운 뒤 다시 시작하세요."),
            ["external_local_package"] = ("이 Project 밖에 있는 패키지를 쓰고 있습니다",
                "Packages/manifest.json에 이 PC의 폴더를 가리키는 패키지가 있는데, 팀원에게는 그 폴더가 없습니다. " + LookAtDetails + "이름이 나옵니다. " +
                "그 패키지를 이 Project의 Packages 폴더로 옮기거나 레지스트리나 Git 주소로 설치한 뒤 다시 시작하세요. TeamForge 자신이라면 Packages/com.eunsung.teamforge에 있어야 합니다."),
            ["non_nfc_path"] = NameOfOnePc,
            ["non_portable_path"] = NameOfOnePc,
            ["windows_reserved_path"] = NameOfOnePc,
            ["invalid_path_control"] = NameOfOnePc,
            ["symlink_rejected"] = ("다른 폴더로 가는 링크가 Project에 있습니다",
                "TeamForge는 실제 파일과 폴더만 공유합니다. " + LookAtDetails + "링크 이름이 나옵니다. 링크 대신 파일을 직접 넣고 다시 시작하세요."),
            ["git_lfs_source_unhydrated"] = ("Git LFS 파일을 아직 받지 않았습니다",
                LookAtDetails + "파일 이름이 나옵니다. 사용 중인 Git LFS에서 실제 파일을 받은 뒤 다시 확인하고 협업을 시작하세요. TeamForge는 파일을 덮어쓰지 않았습니다."),
            ["metadata_too_large"] = ("파일 목록이 너무 큽니다",
                "파일 목록에는 에셋 용량과 다른 한도가 따로 있습니다. " + LookAtDetails + "자세한 내용이 나옵니다. 경로가 아주 긴 에셋을 줄이거나 Project를 복사해서 작게 만든 것으로 해 보세요. 원래 Project는 그대로 두세요."),
            ["teamforge_version_mismatch"] = OtherVersion,
            ["incompatible_project_descriptor"] = OtherVersion,
            ["host_direct_peer_unavailable"] = NoTransfer,
            ["host_runtime_exited"] = NoTransfer,
            ["host_commit_reply_timeout"] = ("협업이 시작됐는지 확인하지 못했습니다",
                "아직 시작하는 중일 수 있습니다. 다시 시작하기 전에 '협업 중지'를 눌러 꺼진 것을 확인하세요. 중지할 수 없으면 Unity를 닫기 전에 진단을 복사해 두세요. 네트워크 문제라는 뜻은 아닙니다."),
            ["host_runtime_protocol_error"] = NotSureIfStopped,
            ["host_stop_unconfirmed"] = NotSureIfStopped,
            ["host_control_unauthorized"] = ("켜 둔 협업에 다시 연결하지 못했습니다",
                "Unity가 스크립트를 다시 불러오는 동안 액세스 코드가 바뀌었습니다. 그래서 켜져 있는 협업 서버가 이 Unity의 것인지 확인할 수 없습니다. 먼저 중지한 뒤 다시 시작하세요."),
            ["host_control_unavailable"] = ("켜 둔 협업 서버가 대답하지 않습니다",
                "아직 포트를 쓰고 있을 수 있습니다. 다시 중지해 보거나 Unity를 닫으세요. Unity를 닫으면 켜 둔 서버도 같이 꺼집니다."),
            ["host_retention_identity_mismatch"] = ("켜져 있는 협업 서버가 전과 다릅니다",
                "스크립트를 다시 불러오기 전에 켜 둔 것과 달라서 이어받지 않았습니다. 그 포트를 무엇이 쓰는지 확인한 뒤 다시 시작하세요."),
            ["baseline_unavailable"] = ("전에 공유한 버전을 확인하지 못했습니다",
                "지금 Project와 세션 파일은 그대로 두세요. " + LookAtDetails + "자세한 내용이 나옵니다. 전에 공유한 버전의 온전한 복사본을 쓸 수 있게 한 뒤 다시 시작하세요."),
            ["required_revision_download_failed"] = NotDownloaded,
            ["direct_transfer_unavailable"] = NotDownloaded,
        };

        private static (string, string) NameOfOnePc => ("모든 PC에서 쓸 수 없는 파일 이름이 있습니다",
            LookAtDetails + "그 파일이 나옵니다. Project 창에서 이름을 바꾸고 다시 시작하세요. Mac에서 만든 한글 이름이나 Windows에서 쓸 수 없는 이름이면 이렇게 됩니다.");

        private static (string, string) OtherVersion => ("TeamForge 버전이 다릅니다", "Host와 같은 버전의 Launcher와 Unity 패키지를 쓰세요.");

        private static (string, string) NoTransfer => ("새 팀원이 Project를 받을 수 없습니다",
            "Project를 보내 주는 쪽이 꺼졌습니다. 협업을 다시 시작한 뒤 팀원에게 다시 해 보라고 하세요. 다시 시작하면 켜져 있는 것은 먼저 꺼집니다.");

        private static (string, string) NotSureIfStopped => ("협업 서버가 꺼졌는지 확인하지 못했습니다",
            LookAtDetails + "자세한 내용이 나옵니다. 전에 켠 협업 서버가 꺼질 때까지 기다렸다가 다시 시작하세요.");

        private static (string, string) NotDownloaded => ("필요한 버전의 Project를 받지 못했습니다", "Host가 켜져 있는지 확인하고 다시 받아 보세요.");

        private static TeamForgeRecoveryPresentation InKorean(TeamForgeRecoveryPresentation english, bool previousVerifiedActiveAvailable)
        {
            var code = english.Code == "invalid_authentication_token" ? "access_code_incorrect" : english.Code;
            var (title, message) = Korean.TryGetValue(code, out var found) ? found : ("확인이 필요합니다", "진단을 복사한 뒤 다시 해 보세요.");
            if (previousVerifiedActiveAvailable && (found.Title == null || code == "required_revision_download_failed" || code == "direct_transfer_unavailable"))
                message += " 전에 받은 Project는 그대로 있습니다.";
            return new TeamForgeRecoveryPresentation(english.Code, title, message, english.PrimaryAction);
        }
    }
}
