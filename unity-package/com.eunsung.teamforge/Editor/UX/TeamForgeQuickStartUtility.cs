using System;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public static class TeamForgeQuickStartUtility
    {
        public static bool TryEnsureProjectSetup(bool createNewSession, out string error)
        {
            if (!TeamForgeProjectService.TryEnsureCurrentProjectDescriptor(out var descriptor, out error))
            {
                return false;
            }

            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();

            if (string.IsNullOrWhiteSpace(settings.ProjectId) ||
                string.Equals(settings.ProjectId.Trim(), "default-project", StringComparison.Ordinal))
            {
                settings.ProjectId = "project-" + descriptor.projectUuid.Substring(0, 8);
            }

            if (createNewSession ||
                string.IsNullOrWhiteSpace(settings.SessionId) ||
                string.Equals(settings.SessionId.Trim(), "default-session", StringComparison.Ordinal))
            {
                settings.SessionId = NewSessionId();
            }

            settings.SaveSettings();
            error = string.Empty;
            return true;
        }

        public static bool TryPrepareHost(out string joinCode, out string error)
        {
            joinCode = string.Empty;
            if (!EnsureSavedActiveSceneInteractive(out error))
            {
                return false;
            }
            if (!TryEnsureProjectSetup(true, out error))
            {
                return false;
            }
            if (!TeamForgeJoinCode.TryCreate(out joinCode, out error))
            {
                return false;
            }
            return true;
        }

        public static bool TryJoinCode(string code, bool allowOpenExpectedScene, out string error)
        {
            return TryJoinCode(code, allowOpenExpectedScene, out error, out _);
        }

        public static bool TryJoinCode(
            string code,
            bool allowOpenExpectedScene,
            out string error,
            out string failureCode) =>
            TryJoinCode(code, allowOpenExpectedScene, null, out error, out failureCode);

        internal static bool TryJoinCode(
            string code,
            bool allowOpenExpectedScene,
            Func<bool> canContinue,
            out string error,
            out string failureCode)
        {
            failureCode = string.Empty;
            if (!TeamForgeJoinCode.TryParse(code, out var payload, out error))
            {
                failureCode = "invalid_join_code";
                return false;
            }

            if (!TeamForgeJoinCode.TryApply(code, allowOpenExpectedScene, canContinue, out error, out failureCode))
            {
                return false;
            }

            TeamForgeDiagnostics.Info(
                $"Join settings applied for {payload.projectId}/{payload.sessionId}. Credentials were not imported from the join code.");
            return true;
        }

        public static bool EnsureSavedActiveSceneInteractive(out string error) =>
            EnsureSavedActiveSceneInteractive(out error, includeOtherLoadedScenes: false);

        internal static bool EnsureSavedActiveSceneInteractive(out string error, bool includeOtherLoadedScenes,
            Func<bool> confirmSave = null)
        {
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                error = "Open a Scene before starting TeamForge.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(scene.path) || scene.isDirty ||
                (includeOtherLoadedScenes && TeamForgeBaselineFingerprint.HasDirtyLoadedProjectScenes()))
            {
                if (!(confirmSave ?? EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo)())
                {
                    error = "TeamForge needs a saved Scene baseline. Setup was cancelled.";
                    return false;
                }
                scene = SceneManager.GetActiveScene();
            }

            if (!scene.IsValid() || string.IsNullOrWhiteSpace(scene.path) || scene.isDirty)
            {
                error = "Save the active Scene before starting TeamForge.";
                return false;
            }

            error = string.Empty;
            return true;
        }

        public static string NewSessionId()
        {
            return $"session-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}".Substring(0, 38);
        }

        public static string ShortProjectIdentity()
        {
            var descriptor = TeamForgeProjectService.Descriptor;
            if (descriptor == null || string.IsNullOrEmpty(descriptor.projectUuid))
            {
                return "Not set up";
            }
            return descriptor.projectUuid.Length <= 12
                ? descriptor.projectUuid
                : descriptor.projectUuid.Substring(0, 12) + "…";
        }

        public static string TestLabRole()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB"), "1", StringComparison.Ordinal))
            {
                return string.Empty;
            }
            return (Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB_ROLE") ?? string.Empty).Trim();
        }

        internal static string ProjectBootstrapSummary(TeamForgeProjectBootstrapState state, string syncReason)
        {
            switch (state)
            {
                case TeamForgeProjectBootstrapState.Offline:
                    return "Offline · connect to check the Project baseline.";
                case TeamForgeProjectBootstrapState.CapabilityUnavailable:
                    return "Server has no Project Transfer capability.";
                case TeamForgeProjectBootstrapState.DescriptorMissing:
                    return "Local descriptor missing · open a verified Project copy.";
                case TeamForgeProjectBootstrapState.DescriptorInvalid:
                    return "Local descriptor rejected · current Project is protected.";
                case TeamForgeProjectBootstrapState.WaitingForRegistry:
                    return "Waiting for Project registry snapshot.";
                case TeamForgeProjectBootstrapState.BaselineUnavailable:
                    return "No verified baseline has been published.";
                case TeamForgeProjectBootstrapState.BaselineAvailableNoSeed:
                    return "Local baseline metadata matches · no direct Seed is online for Project Transfer.";
                case TeamForgeProjectBootstrapState.Ready:
                    return "Local baseline metadata matches · a direct Seed is advertised.";
                case TeamForgeProjectBootstrapState.SyncRequired:
                    return string.IsNullOrWhiteSpace(syncReason)
                        ? "Managed staging sync required."
                        : $"Managed staging sync required · {syncReason}";
                case TeamForgeProjectBootstrapState.ProjectUuidMismatch:
                    return "Project UUID mismatch · open the correct Project copy.";
                case TeamForgeProjectBootstrapState.InvitationMismatch:
                    return "Invitation identity mismatch · download and activation are blocked.";
                default:
                    return "Unknown Project Bootstrap state.";
            }
        }

        // Recognize a standalone code or a transport status, not digits embedded
        // in an object identifier, address, port, or project path.
        private static readonly Regex HttpUnauthorizedStatus = new Regex(
            @"(?:\A\s*401(?:\s+Unauthorized\.?)?\s*\z|\b(?:HTTP(?:/[0-9.]+)?|status(?:\s+code)?)\s*(?:[:=]\s*)?['""]?401\b|\(401\)\s+Unauthorized\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal const string HostStopped = "host_stopped";
        internal const string AccessCodeRetired = "access_code_retired";

        // The outer message only says that no connection came about, also when the
        // Host answered and refused it. What it answered is in one of the inner ones.
        internal static string ConnectFailureOf(Exception exception)
        {
            for (var inner = exception; inner != null; inner = inner.InnerException)
                if (IsAnswerOfAHost(inner.Message)) return inner.Message;
            return exception.Message;
        }

        internal static bool IsUnauthorized(string error) => HttpUnauthorizedStatus.IsMatch(error ?? string.Empty) ||
            string.Equals((error ?? string.Empty).Trim().TrimEnd('.'), "unauthorized", StringComparison.OrdinalIgnoreCase);

        internal static bool SaysHostStopped(string reason) =>
            (reason ?? string.Empty).StartsWith("Remote close: ", StringComparison.Ordinal) && reason.EndsWith(" " + HostStopped, StringComparison.Ordinal);

        // A wrong code, a full Session or a refusal comes from a Host that runs again.
        internal static bool IsAnswerOfAHost(string reason)
        {
            var value = reason ?? string.Empty;
            return !SaysHostStopped(value) && (value.StartsWith("Remote close: ", StringComparison.Ordinal) ||
                value.StartsWith("Server error ", StringComparison.Ordinal) || HttpUnauthorizedStatus.IsMatch(value) || value.Contains("status code '"));
        }

        public static string FriendlyConnectionError(string error) => FriendlyConnectionError(error, false);

        internal static string FriendlyConnectionError(string error, bool korean)
        {
            var value = error ?? string.Empty;
            if (value == HostStopped || SaysHostStopped(value))
            {
                return korean
                    ? "호스트가 협업을 끝냈습니다. 씬을 저장하세요. 호스트가 같은 세션을 다시 시작하면 자동으로 이어집니다. 호스트가 새 초대를 보내면 이 Unity를 닫고 TeamForge Launcher에서 여세요."
                    : "The Host ended the collaboration. Save your Scene. If the Host continues the same Session, this Editor rejoins by itself. If the Host sends you a new invitation, close this Unity and open it in the TeamForge Launcher.";
            }
            if (value == AccessCodeRetired)
            {
                return korean
                    ? "세션에서 나갈 때 액세스 코드도 이 Editor에서 지워졌습니다. '수동 연결 설정'에 서버 액세스 코드를 넣고 연결하거나, 저장하고 이 Unity를 닫은 뒤 TeamForge Launcher에서 호스트의 초대를 다시 여세요."
                    : "The access code left this Editor together with the Session. Enter the Server access code in Manual connection settings and connect, or save, close this Unity and open the Host's invitation again in the TeamForge Launcher.";
            }
            if (value.StartsWith("Server error session_replaced:", StringComparison.Ordinal))
            {
                return korean
                    ? "호스트가 새 세션을 시작했습니다. 씬을 저장한 뒤, 호스트에게 새 초대를 받아 참가하세요. 이 Editor에서 한 작업은 새 세션에 자동으로 들어가지 않습니다."
                    : "The Host started a new Session. Save your Scene, then join with a new invitation from the Host. Work done in this Editor is not added to the new Session by itself.";
            }
            // The editor may see the protocol error first or only the
            // WebSocket close reason. Treat either representation alike.
            if (string.Equals(value, "session_superseded", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Remote close: 4001 session_superseded", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("Server error session_superseded:", StringComparison.OrdinalIgnoreCase))
            {
                return korean
                    ? "같은 TeamForge 사용자 ID로 새 연결이 생겨서 이 연결이 끊겼습니다. 다른 쪽 TeamForge 연결을 끊은 뒤 여기서 다시 연결하세요."
                    : "A newer connection with the same TeamForge User ID replaced this one. " +
                      "Disconnect the other TeamForge connection, then reconnect here.";
            }
            if (value.IndexOf("hierarchy_object_deleted", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return korean
                    ? "여기서 고치던 오브젝트가 그 전에 이미 지워졌습니다. 지운 것을 그대로 두고, 늦게 도착한 수정은 버렸습니다."
                    : "An object was deleted while this Editor still had an older local edit. The server kept the deletion and discarded the stale edit.";
            }
            if (value.IndexOf("Project registry requires a Project UUID", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("non-empty Project registry requires a Project UUID", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return korean
                    ? "Project를 주고받는 데 필요한 정보가 다 있지 않습니다. 호스트가 협업을 다시 시작한 뒤, 새 초대로 Project를 다시 받으세요."
                    : "Project transfer metadata is incomplete. Re-create or re-sync the Project baseline before using Project Bootstrap.";
            }
            if (value.IndexOf("GlobalObjectId", StringComparison.OrdinalIgnoreCase) >= 0 &&
                value.IndexOf("missing locally", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return korean
                    ? "이 Editor의 저장된 Scene이 세션이 시작된 것과 다릅니다. TeamForge Launcher에서 호스트의 Project를 다시 받은 뒤 참가하세요."
                    : "This Editor is not on the same saved Scene baseline as the session. Use the host Project copy/sync before joining.";
            }
            if (value.StartsWith(TeamForgeConnectionService.UnusableMessage, StringComparison.Ordinal))
            {
                return korean
                    ? "팀원이 바꾼 것을 여기에 넣다가 오류가 되풀이되어 연결을 끊었습니다. Scene을 저장한 뒤 다시 연결하세요. 초대로 참가했다면 이 Unity를 닫고 TeamForge Launcher에서 초대를 다시 여세요. 자세한 내용은 Console에 있습니다."
                    : "Something went wrong again and again with what teammates did, so this Editor left the Session. Save your Scene, then connect again. If you joined with an invitation, close this Unity and open it again in the TeamForge Launcher. The Console says more.";
            }
            if (IsUnauthorized(value))
            {
                return korean
                    ? "호스트가 액세스 코드를 받아들이지 않았습니다. '수동 연결 설정'에서 서버 액세스 코드를 확인하거나, 저장하고 이 Unity를 닫은 뒤 TeamForge Launcher에서 호스트의 초대를 다시 여세요."
                    : "Authentication failed. The Host did not accept the access code. Check the Server access code in Manual connection settings, or save, close this Unity and open the Host's invitation again in the TeamForge Launcher.";
            }
            if (korean && value == "Unable to connect to the remote server")
                return "호스트에 연결하지 못했습니다. 호스트가 협업 중인지, 두 PC가 같은 네트워크에 있는지, 호스트 PC의 방화벽이 막지 않는지 확인하세요.";
            if (korean && value == "Protocol Hello timed out.")
                return "호스트에 닿았지만 답이 오지 않았습니다. 잠시 뒤 다시 연결합니다.";
            return value;
        }
    }
}
