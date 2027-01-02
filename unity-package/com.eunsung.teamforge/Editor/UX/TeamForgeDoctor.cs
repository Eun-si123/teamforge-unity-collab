using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public enum TeamForgeDoctorLevel
    {
        Pass,
        Warning,
        Fail,
        Info,
    }

    public sealed class TeamForgeDoctorResult
    {
        public TeamForgeDoctorResult(string name, TeamForgeDoctorLevel level, string message, string korean = null)
        {
            Name = name;
            Level = level;
            Message = message;
            Korean = korean;
        }

        public string Name { get; }
        public TeamForgeDoctorLevel Level { get; }
        public string Message { get; }
        // For the window, with what it is about. The report is the same for everyone.
        internal string Korean { get; }
    }

    public static class TeamForgeDoctor
    {
        private const string ProjectPathCheckName = "Project path";
        public static List<TeamForgeDoctorResult> Run()
        {
            var results = new List<TeamForgeDoctorResult>();
            CheckUnity(results);
            CheckPackage(results);
            CheckProjectIdentity(results);
            CheckSceneBaseline(results);
            CheckConnectionSettings(results);
            CheckAuthentication(results);
            results.Add(CaptureProjectPath(Application.dataPath));
            var connectionState = TeamForgeConnectionService.State;
            var transferExpected = TeamForgeProjectService.InvitationRequiresSidecarSignatureVerification;
            CheckConnection(results, connectionState, transferExpected);
            results.Add(CaptureProjectBootstrap(TeamForgeProjectService.State, connectionState, transferExpected,
                TeamForgeProjectService.DescriptorError, TeamForgeProjectService.SyncReason));
            CheckTestLab(results);
            return results;
        }

        public static string BuildReport(IEnumerable<TeamForgeDoctorResult> results)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"TeamForge Doctor · {DateTime.UtcNow:O}");
            builder.AppendLine($"Unity: {Application.unityVersion}");
            builder.AppendLine($"TeamForge: {TeamForgeProjectContract.ProductVersion}");
            foreach (var result in results)
            {
                var message = result.Level == TeamForgeDoctorLevel.Pass &&
                    string.Equals(result.Name, ProjectPathCheckName, StringComparison.Ordinal)
                    ? "Verified; full path omitted."
                    : result.Message;
                builder.AppendLine($"[{result.Level}] {result.Name}: {message}");
            }
            return builder.ToString();
        }

        public static void Count(IEnumerable<TeamForgeDoctorResult> results, out int failures, out int warnings)
        {
            failures = 0;
            warnings = 0;
            foreach (var result in results)
            {
                if (result.Level == TeamForgeDoctorLevel.Fail) failures += 1;
                else if (result.Level == TeamForgeDoctorLevel.Warning) warnings += 1;
            }
        }

        public static string Summary(IEnumerable<TeamForgeDoctorResult> results, bool korean = false)
        {
            Count(results, out var failures, out var warnings);
            if (failures > 0) return korean ? $"문제 {failures}개, 경고 {warnings}개" : $"{failures} problem(s), {warnings} warning(s)";
            if (warnings > 0) return korean ? $"검사 완료 · 확인할 경고 {warnings}개" : $"Checks complete · {warnings} warning(s) to review";
            return korean ? "검사 완료" : "Checks complete";
        }

        // Without them, a number of warnings tells nobody what to look at.
        internal static string ToReview(IEnumerable<TeamForgeDoctorResult> results, bool korean = false)
        {
            var lines = new StringBuilder();
            foreach (var result in results)
                if (result.Level is TeamForgeDoctorLevel.Fail or TeamForgeDoctorLevel.Warning)
                    lines.Append("\n· ").Append(korean && result.Korean != null ? result.Korean : result.Name + ": " + result.Message);
            return lines.ToString();
        }

        public static bool TryAutoFixSafeIssues(out string summary)
        {
            var fixedItems = new List<string>();
            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();
            settings.SaveSettings();

            if (TeamForgeProjectService.Descriptor == null)
            {
                if (!TeamForgeQuickStartUtility.TryEnsureProjectSetup(false, out var setupError))
                {
                    summary = setupError;
                    return false;
                }
                fixedItems.Add("Project identity");
            }
            else if (string.IsNullOrWhiteSpace(settings.ProjectId) ||
                     string.Equals(settings.ProjectId, "default-project", StringComparison.Ordinal) ||
                     string.IsNullOrWhiteSpace(settings.SessionId) ||
                     string.Equals(settings.SessionId, "default-session", StringComparison.Ordinal))
            {
                if (!TeamForgeQuickStartUtility.TryEnsureProjectSetup(false, out var setupError))
                {
                    summary = setupError;
                    return false;
                }
                fixedItems.Add("Project/session defaults");
            }

            var scene = SceneManager.GetActiveScene();
            if (scene.IsValid() && (string.IsNullOrWhiteSpace(scene.path) || scene.isDirty))
            {
                if (!TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out var sceneError))
                {
                    summary = sceneError;
                    return false;
                }
                fixedItems.Add("Saved Scene baseline");
            }

            summary = fixedItems.Count == 0
                ? "No safe automatic fixes were needed."
                : "Fixed: " + string.Join(", ", fixedItems) + ".";
            return true;
        }

        private static void CheckUnity(List<TeamForgeDoctorResult> results)
        {
            results.Add(CaptureUnityCompatibility(Application.unityVersion));
        }

        internal static TeamForgeDoctorResult CaptureUnityCompatibility(string version)
        {
            var experimental = TeamForgeProjectValidation.IsExperimentalUnityVersion(version);
            var pass = TeamForgeProjectValidation.IsCompatibleUnityVersion(version) && !experimental;
            return new TeamForgeDoctorResult(
                "Unity",
                pass ? TeamForgeDoctorLevel.Pass : TeamForgeDoctorLevel.Warning,
                pass ? version : experimental
                    ? $"{version} · experimental Unity 6000.6; verify this exact Editor and workflow before relying on it."
                    : $"{version} · package targets Unity 6000.3; stable Unity 6000.6 is experimental.",
                experimental
                    ? $"Unity {version}: 시험 지원 버전입니다. 중요한 작업 전에 이 버전에서 잘 되는지 확인하세요."
                    : $"Unity {version}: 지원 버전이 아닙니다. 6000.3을 권장합니다.");
        }

        private static void CheckPackage(List<TeamForgeDoctorResult> results)
        {
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TeamForgeDoctor).Assembly);
            var pass = packageInfo != null &&
                       string.Equals(packageInfo.name, "com.eunsung.teamforge", StringComparison.Ordinal) &&
                       string.Equals(packageInfo.version, TeamForgeProjectContract.ProductVersion, StringComparison.Ordinal);
            results.Add(new TeamForgeDoctorResult(
                "Package",
                pass ? TeamForgeDoctorLevel.Pass : TeamForgeDoctorLevel.Fail,
                pass ? $"{packageInfo.name} {packageInfo.version}" : "TeamForge package metadata does not match the running assembly.",
                "Package: 실행 중인 TeamForge가 설치된 Package와 다릅니다. Unity를 다시 시작하세요."));
        }

        private static void CheckProjectIdentity(List<TeamForgeDoctorResult> results)
        {
            if (!string.IsNullOrWhiteSpace(TeamForgeProjectService.DescriptorError))
            {
                results.Add(new TeamForgeDoctorResult(
                    "Project identity",
                    TeamForgeDoctorLevel.Fail,
                    TeamForgeProjectService.DescriptorError));
                return;
            }

            var descriptor = TeamForgeProjectService.Descriptor;
            results.Add(new TeamForgeDoctorResult(
                "Project identity",
                descriptor == null ? TeamForgeDoctorLevel.Warning : TeamForgeDoctorLevel.Pass,
                descriptor == null
                    ? "Not initialized yet. Start Collaboration or use Fix Safe Issues."
                    : $"UUID {descriptor.projectUuid}",
                "Project 정보: 아직 만들지 않았습니다. 협업을 시작하거나 안전한 문제 수정을 누르세요."));
        }

        private static void CheckSceneBaseline(List<TeamForgeDoctorResult> results)
        {
            if (TeamForgeBaselineFingerprint.TryCaptureActiveScene(out var baseline, out var error))
            {
                results.Add(new TeamForgeDoctorResult(
                    "Scene baseline",
                    TeamForgeDoctorLevel.Pass,
                    $"{baseline.scenePath} · {baseline.sha256.Substring(0, 12)}…"));
                return;
            }

            results.Add(new TeamForgeDoctorResult(
                "Scene baseline",
                TeamForgeDoctorLevel.Warning,
                error));
        }

        private static void CheckConnectionSettings(List<TeamForgeDoctorResult> results)
        {
            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();
            if (!TeamForgeUriBuilder.TryBuildWebSocketUri(
                    settings.ServerAddress,
                    settings.RealtimePath,
                    out var uri,
                    out var error) ||
                !TeamForgeInputValidator.TryValidateIdentity(
                    settings.UserName,
                    settings.ProjectId,
                    settings.SessionId,
                    out error))
            {
                results.Add(new TeamForgeDoctorResult("Connection settings", TeamForgeDoctorLevel.Fail, error));
                return;
            }

            results.Add(new TeamForgeDoctorResult(
                "Connection settings",
                TeamForgeDoctorLevel.Pass,
                $"{uri} · project {settings.ProjectId} · session {settings.SessionId}"));
        }

        private static void CheckAuthentication(List<TeamForgeDoctorResult> results)
        {
            var settings = TeamForgeConnectionService.Settings;
            if (!TeamForgeUriBuilder.TryValidateBaseAddress(settings.ServerAddress, out var uri, out _))
            {
                return;
            }

            var hasToken = !string.IsNullOrWhiteSpace(settings.EffectiveAuthenticationToken);
            if (hasToken)
            {
                results.Add(new TeamForgeDoctorResult(
                    "Authentication",
                    TeamForgeDoctorLevel.Pass,
                    "A local Bearer token is configured (value hidden)."));
                return;
            }

            results.Add(new TeamForgeDoctorResult(
                "Authentication",
                uri.IsLoopback ? TeamForgeDoctorLevel.Warning : TeamForgeDoctorLevel.Fail,
                uri.IsLoopback
                    ? "No token configured. Acceptable only for a loopback development server."
                    : "No token configured for a non-loopback server.",
                uri.IsLoopback
                    ? "액세스 코드: 없습니다. 이 PC에서만 쓰는 개발용 서버일 때만 괜찮습니다."
                    : "액세스 코드: 다른 PC에서 접속할 수 있는 서버인데 액세스 코드가 없습니다."));
        }

        internal static TeamForgeDoctorResult CaptureProjectPath(string assetsPath)
        {
            string root;
            try
            {
                root = Directory.GetParent(assetsPath)?.FullName;
            }
            catch (Exception exception)
            {
                return new TeamForgeDoctorResult(
                    ProjectPathCheckName,
                    TeamForgeDoctorLevel.Fail,
                    $"Could not resolve Project path ({exception.GetType().Name}).");
            }

            if (string.IsNullOrEmpty(root))
            {
                return new TeamForgeDoctorResult(
                    ProjectPathCheckName, TeamForgeDoctorLevel.Fail, "Could not resolve Project path from the Editor Assets folder.");
            }

            var level = root.Length >= 120 ? TeamForgeDoctorLevel.Warning : TeamForgeDoctorLevel.Pass;
            return new TeamForgeDoctorResult(
                ProjectPathCheckName,
                level,
                level == TeamForgeDoctorLevel.Warning
                    ? $"{root.Length} chars · a shorter Windows path is safer for managed copies/PackageCache."
                    : root,
                $"Project 경로: {root.Length}자입니다. Windows에서는 짧은 경로가 더 안전합니다.");
        }

        private static void CheckConnection(List<TeamForgeDoctorResult> results,
            TeamForgeConnectionState state, bool transferExpected)
        {
            if (state != TeamForgeConnectionState.Connected)
            {
                results.Add(new TeamForgeDoctorResult(
                    "Realtime",
                    IsStandalone(state, transferExpected) ? TeamForgeDoctorLevel.Info : TeamForgeDoctorLevel.Warning,
                    $"{state} · connect when you are ready to collaborate.",
                    "실시간 연결: 연결되어 있지 않습니다."));
                return;
            }

            results.Add(CaptureConnectedRealtime(
                TeamForgeConnectionService.PresenceAvailable, TeamForgeConnectionService.TransformSyncAvailable,
                TeamForgeConnectionService.HierarchySyncAvailable, TeamForgeConnectionService.ProjectTransferAvailable,
                TeamForgeHierarchySyncService.SnapshotReady, TeamForgeHierarchySyncService.IsSeedReplyDelayed));
        }

        internal static TeamForgeDoctorResult CaptureConnectedRealtime(bool presence, bool transform,
            bool hierarchy, bool transfer, bool snapshotReady, bool seedReplyDelayed)
        {
            // A negotiated capability does not mean this Editor can send Hierarchy edits.
            var hierarchyStatus = !hierarchy ? Flag(false) :
                !snapshotReady ? "not ready; check Hierarchy Sync in Window > TeamForge > Advanced" :
                seedReplyDelayed ? "baseline reply delayed; keep your local changes" : Flag(true);
            var pass = presence && transform && hierarchy && snapshotReady && !seedReplyDelayed;
            return new TeamForgeDoctorResult(
                "Realtime",
                pass ? TeamForgeDoctorLevel.Pass : TeamForgeDoctorLevel.Warning,
                $"Presence {Flag(presence)}, Transform {Flag(transform)}, " +
                $"Hierarchy {hierarchyStatus}, Project Transfer {Flag(transfer)}",
                !presence || !transform || !hierarchy ? "실시간 연결: 서버가 일부 공유 기능을 지원하지 않습니다. 호스트의 TeamForge를 업데이트하세요."
                : !snapshotReady ? "실시간 연결: Hierarchy를 아직 공유할 수 없습니다. 창 > TeamForge > 고급에서 Hierarchy Sync를 확인하세요."
                : "실시간 연결: 씬을 처음 공유하는 응답이 늦어지고 있습니다. 작업한 내용은 그대로 두세요.");
        }

        private static bool IsStandalone(TeamForgeConnectionState state, bool transferExpected)
        {
            return !transferExpected &&
                (state == TeamForgeConnectionState.Disconnected || state == TeamForgeConnectionState.Disconnecting);
        }

        internal static TeamForgeDoctorResult CaptureProjectBootstrap(TeamForgeProjectBootstrapState state,
            TeamForgeConnectionState connectionState, bool transferExpected, string descriptorError = "", string syncReason = "")
        {
            var optionalTransfer = transferExpected ? TeamForgeDoctorLevel.Warning : TeamForgeDoctorLevel.Info;
            var level = state switch
            {
                TeamForgeProjectBootstrapState.Ready => TeamForgeDoctorLevel.Pass,
                TeamForgeProjectBootstrapState.Offline => IsStandalone(connectionState, transferExpected)
                    ? TeamForgeDoctorLevel.Info : TeamForgeDoctorLevel.Warning,
                TeamForgeProjectBootstrapState.CapabilityUnavailable => optionalTransfer,
                TeamForgeProjectBootstrapState.BaselineUnavailable => optionalTransfer,
                TeamForgeProjectBootstrapState.BaselineAvailableNoSeed => optionalTransfer,
                TeamForgeProjectBootstrapState.DescriptorInvalid => TeamForgeDoctorLevel.Fail,
                TeamForgeProjectBootstrapState.ProjectUuidMismatch => TeamForgeDoctorLevel.Fail,
                TeamForgeProjectBootstrapState.InvitationMismatch => TeamForgeDoctorLevel.Fail,
                _ => TeamForgeDoctorLevel.Warning,
            };
            var detail = state == TeamForgeProjectBootstrapState.DescriptorInvalid &&
                !string.IsNullOrWhiteSpace(descriptorError)
                ? TeamForgeQuickStartUtility.FriendlyConnectionError(descriptorError)
                : TeamForgeQuickStartUtility.ProjectBootstrapSummary(state, syncReason);
            return new TeamForgeDoctorResult("Project Bootstrap", level, detail, KoreanBootstrap(state) is { } korean ? "Project 전송: " + korean : null);
        }

        private static string KoreanBootstrap(TeamForgeProjectBootstrapState state) => state switch
        {
            TeamForgeProjectBootstrapState.Offline => "연결하면 Project가 같은지 확인합니다.",
            TeamForgeProjectBootstrapState.CapabilityUnavailable => "서버가 Project 전송을 지원하지 않습니다.",
            TeamForgeProjectBootstrapState.DescriptorMissing => "이 Project에 TeamForge 정보가 없습니다. 호스트에게 받은 Project를 여세요.",
            TeamForgeProjectBootstrapState.WaitingForRegistry => "서버에서 Project 정보를 기다리고 있습니다.",
            TeamForgeProjectBootstrapState.BaselineUnavailable => "호스트가 아직 Project를 올리지 않았습니다.",
            TeamForgeProjectBootstrapState.BaselineAvailableNoSeed => "Project는 같지만, 지금 보내 줄 수 있는 PC가 없습니다.",
            TeamForgeProjectBootstrapState.SyncRequired => "호스트의 Project와 다릅니다. TeamForge Launcher로 새로 받으세요.",
            TeamForgeProjectBootstrapState.ProjectUuidMismatch => "다른 Project입니다. 맞는 Project를 여세요.",
            TeamForgeProjectBootstrapState.InvitationMismatch => "초대와 맞지 않는 Project입니다. 받기와 열기를 막았습니다.",
            _ => null,
        };

        private static void CheckTestLab(List<TeamForgeDoctorResult> results)
        {
            var role = TeamForgeQuickStartUtility.TestLabRole();
            if (string.IsNullOrWhiteSpace(role)) return;
            results.Add(new TeamForgeDoctorResult(
                "Test Lab",
                TeamForgeDoctorLevel.Pass,
                $"This Editor is Test Lab client {role}."));
        }

        private static string Flag(bool value) => value ? "✓" : "–";
    }
}
