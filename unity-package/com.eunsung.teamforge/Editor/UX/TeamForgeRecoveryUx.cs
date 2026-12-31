using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    internal sealed class TeamForgeRecoveryPresentation
    {
        public TeamForgeRecoveryPresentation(string code, string title, string message, string primaryAction)
        {
            Code = string.IsNullOrWhiteSpace(code) ? "teamforge_operation_failed" : code;
            Title = title ?? "TeamForge needs attention";
            Message = message ?? string.Empty;
            PrimaryAction = primaryAction ?? string.Empty;
        }

        public string Code { get; }
        public string Title { get; }
        public string Message { get; }
        public string PrimaryAction { get; }
    }

    internal static partial class TeamForgeRecoveryUx
    {
        private const int MaximumHistory = 32;
        private static readonly Queue<string> History = new Queue<string>();

        public static TeamForgeRecoveryPresentation FromStableCode(
            string code,
            bool previousVerifiedActiveAvailable = false)
        {
            var english = InEnglish(code, previousVerifiedActiveAvailable);
            return TeamForgeEditorLanguage.UseKorean() ? InKorean(english, previousVerifiedActiveAvailable) : english;
        }

        private static TeamForgeRecoveryPresentation InEnglish(string code, bool previousVerifiedActiveAvailable)
        {
            switch (code ?? string.Empty)
            {
                case "scene_baseline_mismatch":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Saved Scene does not match the current Host baseline",
                        "Save or back up your local work, then use the matching verified Project. On Windows, use a signed Collaboration Invite in the standalone Guest Launcher to review an update. TeamForge will not bypass Scene baseline validation.",
                        "Switch to Guest Launcher");
                case "project_identity_mismatch":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "This project belongs to a different collaboration",
                        "Open the matching verified Host project. TeamForge did not change this Project identity.",
                        "Choose Matching Project");
                case "port_conflict":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Collaboration service is already using this port",
                        "The listener was not terminated because TeamForge could not prove ownership. Close its owning application, or choose another port: press Stop Collaboration, then change the number after the last colon of the Host address in Manual connection settings (수동 연결 설정). Then retry.",
                        "Retry");
                case "durable_store_busy":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Session storage is busy",
                        "If a previous Host is still using this Project, stop that Host normally. " +
                        "Changing ports does not release the storage. Keep the Session files and choose Start Collaboration again to review and retry.",
                        "Retry");
                case "lifecycle_identity_mismatch":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "TeamForge could not verify the Host service",
                        "This does not confirm a port conflict. Check Technical Details to see which service or Project baseline could not be verified. " +
                        "Verify that the previous Host service has stopped before retrying.",
                        "Copy Diagnostics");
                case "project_registry_limit":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Coordinator Project registry is full",
                        "The Coordinator did not register this Project. Copy diagnostics and ask its administrator to review capacity before retrying.",
                        "Copy Diagnostics");
                case "access_code_incorrect":
                case "invalid_authentication_token":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Access code is incorrect",
                        "Enter the access code again. TeamForge will not display or store the supplied code in diagnostics.",
                        "Enter Access Code Again");
                case "coordinator_timeout":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Coordinator did not respond in time",
                        "Check the Host's advertised address, Coordinator listener and firewall, then copy diagnostics to identify the failed step. " +
                        "A timeout alone does not prove which endpoint or operation failed.",
                        "Copy Diagnostics");
                case "durable_session_archive_failed":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Previous Session could not be archived",
                        "TeamForge stopped before publishing a new Baseline. Keep the existing Session files. " +
                        "Verify that the TeamForge Projects folder is writable and that the previous Coordinator has stopped, then start collaboration again.",
                        "Copy Diagnostics");
                case "case_collision":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Project paths conflict on Windows",
                        "Check for file or folder names that differ only by case. Rename one and review the project again.",
                        "Copy Diagnostics");
                case "teamforge_package_not_transferable":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Guests could not open this Project",
                        "TeamForge is installed here in a way that does not go along to Guests, for example by a Git URL or in a folder of another name. " +
                        "Put the TeamForge package into the folder Packages/com.eunsung.teamforge of this Project, remove its line from Packages/manifest.json, then start again.",
                        "Copy Diagnostics");
                case "external_local_package":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "A package is outside this Project",
                        "Packages/manifest.json adds a package from a folder on this PC that Guests do not have. It can be TeamForge itself. Technical Details names it. " +
                        "Move that package into the Packages folder of this Project, or install it from a registry or Git URL, then start again. TeamForge itself has to be in Packages/com.eunsung.teamforge.",
                        "Copy Diagnostics");
                case "non_nfc_path":
                case "non_portable_path":
                case "windows_reserved_path":
                case "invalid_path_control":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "A file name does not work on every PC",
                        "Technical Details names the file. Rename it in the Project window, then start again. " +
                        "This happens with some names made on a Mac, such as Korean ones, and with names that Windows does not allow.",
                        "Copy Diagnostics");
                case "symlink_rejected":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "The Project contains a link to another folder",
                        "TeamForge shares only real files and folders. Technical Details names the link. Replace it with the files themselves, then start again.",
                        "Copy Diagnostics");
                case "git_lfs_source_unhydrated":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Git LFS files have not been downloaded",
                        "Technical Details names the missing file. Download the actual asset with your existing Git LFS client, then review and start collaboration again. TeamForge did not replace your files.",
                        "Copy Diagnostics");
                case "metadata_too_large":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Project sharing metadata is too large",
                        "The sharing information, which includes the project file list, has a separate limit from total asset size. " +
                        "Check Technical Details. If the file list is too large, review long asset paths or try a smaller project copy. " +
                        "Keep your original project.",
                        "Copy Diagnostics");
                case "teamforge_version_mismatch":
                case "incompatible_project_descriptor":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "TeamForge version mismatch",
                        "Use the Launcher and Unity package version that matches the signed Collaboration Invite.",
                        "Copy Diagnostics");
                case "host_direct_peer_unavailable":
                case "host_runtime_exited":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Host Project transfer is no longer available",
                        "TeamForge can no longer prove the exact Direct Seed is advertised. Start collaboration again before asking Guests to retry. The running Host is stopped first.",
                        "Restart Host");
                case "host_commit_reply_timeout":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "The Editor did not receive a Host start result",
                        "Host start may still be running. Use Stop Collaboration (협업 중지) in TeamForge to confirm the original runtime is idle before starting again. " +
                        "If Stop is unavailable, copy diagnostics before closing this Editor. This does not confirm a Coordinator or network failure.",
                        "Copy Diagnostics");
                case "host_runtime_protocol_error":
                case "host_stop_unconfirmed":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Host runtime could not confirm its state",
                        "Check Technical Details and wait for the current runtime to exit before starting Host collaboration again. " +
                        "Verify that the previous Seed and Coordinator have stopped.",
                        "Copy Diagnostics");
                case "host_control_unauthorized":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "The retained Host could not be reattached",
                        "The Host access code changed while Unity reloaded, so this Editor cannot prove it owns the running " +
                        "Coordinator/Seed. Stop the retained Host before starting collaboration again.",
                        "Stop Host");
                case "host_control_unavailable":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "The retained Host runtime is unreachable",
                        "The owned Coordinator or Seed may still hold the Host ports. Retry Stop, or quit Unity so the " +
                        "owner guard stops the recorded runtime before a new Host starts.",
                        "Retry Stop");
                case "host_retention_identity_mismatch":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "The retained Host identity did not match",
                        "The recorded runtime did not present the exact identity captured before the reload, so it was not " +
                        "adopted as this Project's owned Host. Verify the Host ports before starting collaboration again.",
                        "Copy Diagnostics");
                case "baseline_unavailable":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Previous shared version could not be verified",
                        "Keep your current Project and Session files. Check Technical Details, then make a verified copy " +
                        "of the previously approved version available before retrying.",
                        "Copy Diagnostics");
                case "required_revision_download_failed":
                case "direct_transfer_unavailable":
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "Required project revision could not be downloaded",
                        previousVerifiedActiveAvailable
                            ? "Retry the update. The previous verified project is still safe."
                            : "Keep the Host online and retry the project update.",
                        "Retry");
                default:
                    return new TeamForgeRecoveryPresentation(
                        code,
                        "TeamForge needs attention",
                        previousVerifiedActiveAvailable
                            ? "The previous verified project is still safe. Copy diagnostics before retrying."
                            : "Copy diagnostics before retrying.",
                        "Copy Diagnostics");
            }
        }

        internal enum GuestJoinAction { Close, CopyDiagnostics, OpenProjectTools, SwitchToLauncher }

        // A failed join has two choices unless there is a real Project or
        // Scene recovery action. Never dispatch by comparing translated labels.
        internal static GuestJoinAction PromptGuestJoin(
            string code, bool windowsEditor, Func<string, string, string> text,
            Func<string, string, string, string, bool> prompt,
            Func<string, string, string, string, string, int> choose)
        {
            var recovery = FromStableCode(code);
            var title = recovery.Title;
            var message = recovery.Message;
            switch (recovery.Code)
            {
                case "invalid_join_code":
                    title = text("Check the session code", "세션 코드를 확인하세요");
                    message = text("Ask the Host for the complete Unity Editor session code and check that your TeamForge versions match.",
                        "호스트에게 Unity Editor용 세션 코드 전체를 받고 TeamForge 버전이 같은지 확인하세요.");
                    break;
                case "scene_unsaved_changes":
                    title = text("The active Scene has unsaved changes", "현재 씬에 저장하지 않은 변경 사항이 있습니다");
                    message = text("Back up your local edits. Before joining, use a saved Scene that matches the Host’s version.",
                        "로컬 변경 사항을 백업하세요. 참가하려면 호스트와 일치하는 저장된 씬을 사용하세요.");
                    break;
                case "scene_open_cancelled":
                    title = text("Join cancelled", "참가 취소됨");
                    message = text("The session was not joined. Finish any pending work in Unity before trying again.",
                        "세션에 참가하지 않았습니다. Unity에서 진행 중인 작업을 마친 뒤 다시 시도하세요.");
                    break;
                case "scene_baseline_unreadable":
                case "scene_not_open":
                case "scene_open_failed":
                    title = text("Check the Host Scene", "호스트 씬을 확인하세요");
                    message = text("Check that you can open the matching saved Scene in Unity. See Technical Details before retrying.",
                        "Unity에서 호스트와 일치하는 저장된 씬을 열 수 있는지 확인하세요. 다시 시도하기 전에 기술 세부 정보를 확인하세요.");
                    break;
                case "collaboration_already_connected":
                    title = text("Another session or operation is active", "다른 세션 또는 작업이 진행 중입니다");
                    message = text("Wait for the current operation to finish or leave the current session before joining another.",
                        "다른 세션에 참가하려면 진행 중인 작업이 끝날 때까지 기다리거나 현재 세션에서 나가세요.");
                    break;
                case "scene_baseline_mismatch":
                    title = text(title, "저장된 씬이 호스트의 기준 버전과 다릅니다");
                    message = text(message, "로컬 작업을 저장하거나 백업한 뒤 일치하는 프로젝트를 사용하세요. Windows에서는 서명된 협업 초대로 Guest Launcher에서 업데이트를 검토할 수 있습니다. 씬 기준 버전 검사는 생략할 수 없습니다.");
                    break;
                case "project_identity_mismatch":
                    title = text(title, "다른 협업 프로젝트입니다");
                    message = text(message, "호스트와 일치하는 검증된 프로젝트를 여세요. 현재 프로젝트의 식별자는 변경되지 않았습니다.");
                    break;
            }

            var copy = text("Copy diagnostics", "진단 복사");
            var close = text("Close", "닫기");
            message += text("\n\nCode: ", "\n\n코드: ") + recovery.Code;
            var sceneMismatch = recovery.Code == "scene_baseline_mismatch";
            if (!sceneMismatch && recovery.Code != "project_identity_mismatch")
                return prompt(title, message, copy, close) ? GuestJoinAction.CopyDiagnostics : GuestJoinAction.Close;

            var useLauncher = sceneMismatch && windowsEditor;
            var primary = useLauncher ? text("Switch to Guest Launcher", "Guest Launcher로 전환")
                : text("Open Project Tools", "프로젝트 도구 열기");
            return choose(title, message, primary, close, copy) switch
            {
                0 => useLauncher ? GuestJoinAction.SwitchToLauncher : GuestJoinAction.OpenProjectTools,
                2 => GuestJoinAction.CopyDiagnostics,
                _ => GuestJoinAction.Close,
            };
        }

        public static void Record(string operation, string code, string detail)
        {
            var line = $"{DateTime.UtcNow:O} | {Safe(operation)} | {Safe(code)} | {Safe(detail)}";
            History.Enqueue(line);
            while (History.Count > MaximumHistory) History.Dequeue();
        }

        internal static string SanitizeDiagnosticText(string value)
        {
            return Safe(value);
        }

        public static string BuildCopyDiagnostics(
            string role,
            string operation,
            string code,
            string detail,
            bool previousVerifiedActiveAvailable)
        {
            var settings = TeamForgeConnectionService.Settings;
            var descriptor = TeamForgeProjectService.Descriptor;
            var endpoint = settings?.ServerAddress ?? string.Empty;
            string Share(string value) => SafeForShare(value, endpoint);
            var builder = new StringBuilder();
            builder.AppendLine("TeamForge Diagnostics (current run, default privacy redaction)");
            builder.AppendLine($"Timestamp UTC: {DateTime.UtcNow:O}");
            builder.AppendLine($"TeamForge product: {TeamForgeProjectContract.ProductVersion}");
            builder.AppendLine($"Role: {Share(role)}");
            builder.AppendLine($"Operation: {Share(operation)}");
            builder.AppendLine($"Stable error code: {Share(code)}");
            builder.AppendLine($"Detailed error: {Share(detail)}");
            builder.AppendLine($"Project: {ShortIdentity(Share(descriptor?.projectUuid))}");
            builder.AppendLine($"Current Baseline revision: {descriptor?.baselineRevision ?? 0}");
            builder.AppendLine($"Endpoint: {Share(settings?.ServerAddress)}");
            builder.AppendLine($"Process ownership: {Share(TeamForgeHostFlow.ProcessOwnershipState)}");
            builder.AppendLine($"Coordinator / Seed health: {Share(TeamForgeHostFlow.HealthIdentity)}");
            builder.AppendLine($"Previous verified Active available: {(previousVerifiedActiveAvailable ? "yes" : "no")}");
            builder.AppendLine("History:");
            foreach (var entry in History) builder.AppendLine(Share(entry));
            return Bound(builder.ToString());
        }

        private static string ShortIdentity(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            var trimmed = value.Trim();
            return trimmed.Length <= 13 ? trimmed : trimmed.Substring(0, 8) + "…" + trimmed.Substring(trimmed.Length - 4);
        }

        private static string RedactCredentials(string value)
        {
            var result = (value ?? string.Empty).Replace('\0', ' ');
            var token = TeamForgeConnectionService.Settings?.EffectiveAuthenticationToken ?? string.Empty;
            if (!string.IsNullOrEmpty(token)) result = result.Replace(token, "[redacted]");
            // Authentication schemes beyond Bearer (Basic, Digest, custom) can also carry secrets.
            // Remove the full header value, including comma/space-separated parameters.
            result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])(authorization[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");
            // HTTP Cookie/Set-Cookie headers can carry session credentials, including folded values.
            result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])((?:set-cookie|cookie)[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");
            result = Regex.Replace(result, "(?i)(access(?:[-_ ]?code)?|password|token|secret|private[-_ ]?key|api[-_ ]?key)\\s*[=:]\\s*[^\\s;,]+", "$1=[redacted]");
            return result;
        }

        private static string Safe(string value) => Bound(RedactCredentials(value));

        private static string SafeForShare(string value, string endpoint)
        {
            // The configured address can be a bare hostname, without a URL scheme.
            var result = value ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(endpoint)) result = result.Replace(endpoint, "[redacted]");
            result = RedactCredentials(result);
            result = Regex.Replace(result, @"(?i)\b(?:https?|wss?)://[^\s]+", "[url]");
            result = Regex.Replace(result, @"(?i)(?<![A-Z0-9])(?:[A-Z]:\\|\\\\)[^\r\n]+", "[path]");
            result = Regex.Replace(result, @"(?i)(?<![A-Z0-9])/(?:home|Users)/[^\r\n]+", "[path]");
            result = Regex.Replace(result, @"(?i)(?<![A-F0-9:])(?:[A-F0-9]{0,4}:){2,7}(?:(?:\d{1,3}\.){3}\d{1,3}|[A-F0-9]{1,4})?(?:%[A-Za-z0-9_.-]+)?(?![A-F0-9:])",
                match => System.Net.IPAddress.TryParse(match.Value, out var address) &&
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[ip]" : match.Value);
            result = Regex.Replace(result, @"\b(?:\d{1,3}\.){3}\d{1,3}\b", "[ip]");
            result = Regex.Replace(result, @"(?i)\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[email]");
            return Bound(result);
        }

        private static string Bound(string value) =>
            value.Length <= 65536 ? value : value.Substring(0, 65536) + "…";
    }
}
