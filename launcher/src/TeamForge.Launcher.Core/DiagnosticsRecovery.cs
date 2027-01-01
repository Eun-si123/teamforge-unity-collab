using System.Text;
using System.Text.RegularExpressions;

namespace TeamForge.Launcher.Core;

public enum RecoveryActionKind
{
    Retry,
    PasteNewInvite,
    EnterAccessCodeAgain,
    UseLatestProject,
    OpenExistingVerifiedProject,
    ChooseUnityExecutable,
    ChooseShorterProjectLocation,
    CopyDiagnostics,
    ReviewProjectUpdateAgain,
    ChooseProjectsFolder,
}

public sealed record DiagnosticContext
{
    public string ProductVersion { get; init; } = "0.5.1";
    public string LauncherVersion { get; init; } = "0.5.1";
    public string PackagedRuntimeVersion { get; init; } = "unknown";
    public string RuntimeManifestIdentity { get; init; } = "unknown";
    public string UnityVersion { get; init; } = "unknown";
    public string Operation { get; init; } = "idle";
    public string StableErrorCode { get; init; } = "none";
    public string DetailedErrorMessage { get; init; } = string.Empty;
    public string Role { get; init; } = "Guest";
    public string ProjectIdentity { get; init; } = "unknown";
    public string InviteProductVersion { get; init; } = string.Empty;
    public long BaselineRevision { get; init; }
    public long ActiveRevision { get; init; }
    public string ActivePath { get; init; } = string.Empty;
    public string ManagedRoot { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string ProcessOwnershipState { get; init; } = "not_applicable_guest";
    public string CoordinatorSeedHealthIdentity { get; init; } = "not_connected";
    public string TransferState { get; init; } = "idle";
    public string StagingPath { get; init; } = string.Empty;
    public string RuntimeVerificationStage { get; init; } = string.Empty;
    public bool PreviousVerifiedActiveAvailable { get; init; }
}

public sealed record RecoveryPresentation(
    string Title,
    string Message,
    IReadOnlyList<RecoveryActionKind> Actions);

public static partial class RecoveryUx
{
    public static RecoveryPresentation Resolve(string code, DiagnosticContext state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var stableCode = string.IsNullOrWhiteSpace(code) ? "teamforge_operation_failed" : code.Trim();
        var actions = new List<RecoveryActionKind>();
        string title;
        string message;

        switch (stableCode)
        {
            case "teamforge_version_mismatch":
                title = "TeamForge version mismatch";
                var inviteVersion = string.IsNullOrWhiteSpace(state.InviteProductVersion) ? "unknown" : state.InviteProductVersion;
                message = $"Invite: TeamForge {inviteVersion}\nLauncher: TeamForge {state.LauncherVersion}\nUse the matching or newer supported Launcher.";
                actions.Add(RecoveryActionKind.PasteNewInvite);
                break;
            case "invalid_bootstrap_invite":
            case "invalid_invite":
            case "invalid_join_code":
            case "invite_file_invalid":
            case "invite_invalid":
                title = "Invite is invalid or damaged";
                message = "Copy a new signed Collaboration Invite from the Host and paste it again.";
                actions.Add(RecoveryActionKind.PasteNewInvite);
                break;
            case "realtime_session_missing":
                title = "This invite is for transfer only";
                message = "Ask the Host to start collaboration and send a new signed Collaboration Invite. Paste the new invite to receive and join the session.";
                actions.Add(RecoveryActionKind.PasteNewInvite);
                AddExistingAction(actions, state);
                break;
            case "session_replaced":
                title = "The Host started a new session";
                message = "This invite is for an earlier session. Ask the Host for the new signed Collaboration Invite and paste it.";
                actions.Add(RecoveryActionKind.PasteNewInvite);
                AddExistingAction(actions, state);
                break;
            case "access_code_missing":
                title = "This Host needs an access code";
                message = "Ask the Host for the access code, which is not part of the invite, and enter it above.";
                actions.Add(RecoveryActionKind.EnterAccessCodeAgain);
                actions.Add(RecoveryActionKind.Retry);
                break;
            case "project_already_open":
                title = "This project is already open in Unity";
                message = "Save your work and close that Unity, then open the project from here again. The received project and the access code are kept.";
                break;
            case "access_code_incorrect":
            case "invalid_authentication_token":
                title = "Access code is incorrect";
                message = "Enter the access code again. TeamForge does not save or echo it.";
                actions.Add(RecoveryActionKind.EnterAccessCodeAgain);
                actions.Add(RecoveryActionKind.Retry);
                break;
            case "coordinator_error":
            case "coordinator_closed":
            case "coordinator_timeout":
            case "host_unreachable":
                title = "Host cannot be reached";
                message = "Check that the Host collaboration is running and reachable, then retry.";
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                if (actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject))
                    message += " If Open existing verified project is available, it opens the local copy and does not join the session.";
                break;
            case "baseline_unavailable":
                title = "The Host Project is not ready to receive";
                message = "Ask the Host to publish the Project if it has not been shared, or keep a verified source online, then retry.";
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                break;
            case "invite_conflict":
            case "untrusted_owner":
            case "guest_trust_project_conflict":
            case "project_uuid_mismatch":
            case "project_identity_mismatch":
                title = "This project belongs to a different collaboration";
                message = "TeamForge kept the existing project binding unchanged. Paste the correct signed Invite.";
                actions.Add(RecoveryActionKind.PasteNewInvite);
                AddExistingAction(actions, state);
                break;
            case "project_updated":
            case "scene_baseline_mismatch":
            case "baseline_revision_mismatch":
                title = stableCode == "scene_baseline_mismatch"
                    ? "Saved Scene does not match the current Host baseline"
                    : "Project has been updated";
                message = "Update or open the latest verified project. TeamForge will not bypass baseline validation.";
                actions.Add(RecoveryActionKind.UseLatestProject);
                AddExistingAction(actions, state);
                break;
            case "publisher_not_trusted":
                title = "Publisher approval declined";
                message = "Retry to view the Publisher fingerprint again. Confirm it with the Host before approving. If this is not the invite you expected, ask for a new signed Collaboration Invite.";
                actions.Add(RecoveryActionKind.Retry);
                actions.Add(RecoveryActionKind.PasteNewInvite);
                AddExistingAction(actions, state);
                break;
            case "project_update_declined":
                title = "Project update declined";
                message = "Your existing project folder was kept. You can review the update again when you're ready.";
                actions.Add(RecoveryActionKind.ReviewProjectUpdateAgain);
                AddExistingAction(actions, state);
                break;
            case "guest_saved_work_changed":
                title = "Saved work changed during review";
                message = "Your existing project folder was kept. Review the current saved work before receiving the update.";
                actions.Add(RecoveryActionKind.ReviewProjectUpdateAgain);
                AddExistingAction(actions, state);
                break;
            case "project_update_stale":
                title = "Project revision changed during review";
                message = "Review the latest changes before receiving the project.";
                actions.Add(RecoveryActionKind.ReviewProjectUpdateAgain);
                AddExistingAction(actions, state);
                break;
            case "matching_copy_picker_unavailable":
                title = "The folder picker could not open";
                message = "Retry without using a copy, or try the folder picker again in Advanced.";
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                break;
            case "matching_copy_path_unavailable":
            case "matching_copy_descriptor_unavailable":
            case "matching_copy_identity_mismatch":
            case "matching_copy_version_mismatch":
            case "matching_copy_identity_changed":
            case "matching_copy_scan_limit":
            case "matching_copy_scan_failed":
                title = "The selected copy could not be reused";
                message = stableCode == "matching_copy_scan_limit"
                    ? "The selected copy exceeds the amount TeamForge can verify. Retry without using the selected copy."
                    : "Retry without using the selected copy, or choose a different copy of this exact published revision in Advanced.";
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                break;
            case "project_destination_name_too_long":
                title = "A Project path is too long for this drive";
                message = "Try a shorter Projects folder. If a file or folder name is too long for this drive, ask the Host to shorten it in Unity and publish again.";
                actions.Add(RecoveryActionKind.ChooseShorterProjectLocation);
                AddExistingAction(actions, state);
                break;
            case "unity_version_probe_timeout":
                title = "Unity version check timed out";
                message = $"The Launcher could not verify Unity {state.UnityVersion} in time. Select its exact Unity.exe again to retry.";
                actions.Add(RecoveryActionKind.ChooseUnityExecutable);
                AddExistingAction(actions, state);
                break;
            case "unity_executable_unavailable":
                title = "Unity Editor could not be checked";
                message = $"Choose an accessible Unity.exe for Unity {state.UnityVersion} and try again.";
                actions.Add(RecoveryActionKind.ChooseUnityExecutable);
                AddExistingAction(actions, state);
                break;
            case "unity_editor_missing":
            case "unity_version_mismatch":
                title = "Unity version is not installed or cannot be found";
                message = $"Install Unity {state.UnityVersion}, or choose its exact Unity.exe.";
                actions.Add(RecoveryActionKind.ChooseUnityExecutable);
                AddExistingAction(actions, state);
                break;
            case "destination_contains_unmanaged_content":
                title = "TeamForge cannot verify this Projects folder";
                message = "Choose a separate empty folder. If this folder contains a TeamForge Project you want to recover, restore that Project from a verified backup before trying again. Do not delete existing files just to continue. " +
                    "If you already have a separate copy of the exact signed Project revision, choose the Projects folder first, then use Advanced > Choose an existing copy and receive. TeamForge checks matching files without changing that copy.";
                actions.Add(RecoveryActionKind.ChooseProjectsFolder);
                break;
            case "destination_is_project_directory":
                title = "Select the TeamForge Projects folder";
                message = "The selected folder is one individual TeamForge Project. Choose its parent TeamForge Projects folder instead.";
                actions.Add(RecoveryActionKind.ChooseProjectsFolder);
                break;
            case "destination_invalid":
            case "unsafe_guest_destination":
            case "invalid_guest_destination":
                title = "TeamForge cannot use this Projects folder";
                message = "Choose an ordinary local folder on this PC, not a drive root, file, or link. Leave existing files untouched.";
                actions.Add(RecoveryActionKind.ChooseProjectsFolder);
                break;
            case "destination_overlaps_runtime":
                title = "Projects folder overlaps the TeamForge Runtime";
                message = "Choose a separate local Projects folder that neither contains nor is inside the TeamForge Runtime or Launcher folders. Leave the existing installation and files untouched.";
                actions.Add(RecoveryActionKind.ChooseProjectsFolder);
                break;
            case "path_length_risk":
                title = "Project path is too long or unsafe";
                message = "TeamForge could not establish a verified short Unity path on this PC. Choose another safe location or retry after checking Technical Details.";
                actions.Add(RecoveryActionKind.ChooseShorterProjectLocation);
                break;
            case "runtime_start_failed":
                title = "TeamForge Runtime could not start";
                message = "Close the Launcher, check that the entire package is extracted, and open it again. If Windows blocks the Runtime, check with your administrator.";
                break;
            case "runtime_integrity_failed":
            case "runtime_missing":
                title = "TeamForge Runtime is damaged";
                message = string.IsNullOrWhiteSpace(state.RuntimeVerificationStage)
                    ? "TeamForge stopped safely. Reinstall this exact Launcher package."
                    : $"Runtime verification stopped at: {state.RuntimeVerificationStage}. Reinstall this exact Launcher package.";
                break;
            case "runtime_protocol_error":
            case "runtime_exited":
                title = "TeamForge Runtime stopped responding";
                message = "Restart TeamForge Launcher and try again. If it happens again, share the technical details with TeamForge support.";
                AddExistingAction(actions, state);
                break;
            case "guest_online_project_superseded":
                title = "The active project version changed";
                message = "Receive the current project before joining collaboration. If this invite is outdated, ask the Host for a new one." +
                    (state.PreviousVerifiedActiveAvailable && !string.IsNullOrWhiteSpace(state.ActivePath)
                        ? " You can still open the earlier verified copy without joining."
                        : "");
                actions.Add(RecoveryActionKind.Retry);
                actions.Add(RecoveryActionKind.PasteNewInvite);
                AddExistingAction(actions, state);
                break;
            case "guest_handoff_write_failed":
                title = "TeamForge kept the verified project but did not open it";
                message = "Check that the Launcher state folder is writable and has enough free space. Retry with the same invite to reuse the verified project.";
                actions.Add(RecoveryActionKind.Retry);
                break;
            case "guest_activation_failed":
                title = "TeamForge could not prepare the project on this PC";
                message = "Check that the TeamForge Projects folder is writable and the drive has enough free space. Then retry. Copy diagnostics if the problem persists." +
                    (!string.IsNullOrWhiteSpace(state.ActivePath) && state.PreviousVerifiedActiveAvailable ? " If the Open existing verified project button is available, you can use it instead." : "");
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                break;
            case "direct_transfer_unavailable":
            case "peer_http_error":
            case "required_revision_download_failed":
                title = "Required project revision could not be downloaded";
                message = state.PreviousVerifiedActiveAvailable
                    ? "Retry will reuse verified downloaded data where supported. Your previous verified project is still safe."
                    : "Keep the Host online and retry. Verified downloaded data will be reused where supported.";
                actions.Add(RecoveryActionKind.Retry);
                AddExistingAction(actions, state);
                break;
            case "active_teamforge_package_missing":
            case "active_teamforge_package_invalid":
            case "active_teamforge_package_incompatible":
                title = "The received revision cannot open with TeamForge";
                message = "Ask the Host to include the matching TeamForge package and publish a new revision.";
                AddExistingAction(actions, state);
                break;
            case "metadata_too_large":
                title = "Project sharing metadata is too large";
                message = "This limit applies to sharing metadata, not the total project size. Share diagnostics with the Host to check this revision and the TeamForge versions in use.";
                AddExistingAction(actions, state);
                break;
            case "invalid_project_metadata":
                title = "The local Project identity is damaged or incompatible";
                message = "Restore that Project's verified backup or select a separate TeamForge Projects folder.";
                break;
            case "unity_startup_unknown":
                title = "Unity startup could not be confirmed";
                message = "Unity may already be starting. Check the existing Unity window and the saved folder. Do not start the same copy or remove its startup record while the outcome is uncertain.";
                break;
            case "unity_startup_unresolved":
                title = "A previous Unity startup needs checking";
                message = "TeamForge did not launch another Unity. Check the existing window and saved folder. The startup record has not established that the previous process ended.";
                break;
            case "port_conflict":
            case "lifecycle_identity_mismatch":
                title = "Collaboration service is already using this port";
                message = "TeamForge did not stop the unknown process. Close the owning application or choose another port, then retry.";
                actions.Add(RecoveryActionKind.Retry);
                break;
            default:
                title = "TeamForge could not finish this operation";
                message = state.PreviousVerifiedActiveAvailable
                    ? "The previous verified project is still safe. Copy diagnostics before retrying."
                    : "Copy diagnostics and retry only after checking the suggested details.";
                AddExistingAction(actions, state);
                break;
        }

        if (LauncherLanguage.IsKorean)
            (title, message) = InKorean(stableCode, state, actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject)) ?? UnknownInKorean(state);
        actions.Add(RecoveryActionKind.CopyDiagnostics);
        return new RecoveryPresentation(title, message, actions.Distinct().ToArray());
    }

    private static void AddExistingAction(List<RecoveryActionKind> actions, DiagnosticContext state)
    {
        if (state.PreviousVerifiedActiveAvailable && !string.IsNullOrWhiteSpace(state.ActivePath))
        {
            actions.Add(RecoveryActionKind.OpenExistingVerifiedProject);
        }
    }
}

public sealed class DiagnosticHistory
{
    private const int MaximumEntries = 32;
    private const int MaximumDetailCharacters = 2048;
    private readonly List<DiagnosticEntry> _entries = new();
    private string _lastOperation = string.Empty;
    private string _lastCode = string.Empty;
    private string _lastDetail = string.Empty;
    private int _lastRepeatCount;

    public IReadOnlyList<DiagnosticEntry> Entries => _entries;

    public void Add(string operation, string code, string detail, params string?[] secrets)
    {
        var safeOperation = Redact(operation, secrets);
        var safeCode = Redact(code, secrets);
        var safeDetail = Redact(detail, secrets);
        if (_entries.Count != 0 && string.Equals(_lastOperation, safeOperation, StringComparison.Ordinal) &&
            string.Equals(_lastCode, safeCode, StringComparison.Ordinal) && string.Equals(_lastDetail, safeDetail, StringComparison.Ordinal))
        {
            _lastRepeatCount++;
            _entries[^1] = new DiagnosticEntry(DateTimeOffset.UtcNow, safeOperation, safeCode, $"{safeDetail} (x{_lastRepeatCount})");
            return;
        }
        _lastOperation = safeOperation;
        _lastCode = safeCode;
        _lastDetail = safeDetail;
        _lastRepeatCount = 1;
        var entry = new DiagnosticEntry(DateTimeOffset.UtcNow, safeOperation, safeCode, safeDetail);
        _entries.Add(entry);
        if (_entries.Count > MaximumEntries)
        {
            _entries.RemoveRange(0, _entries.Count - MaximumEntries);
        }
    }

    public string BuildCopyBundle(DiagnosticContext state, params string?[] secrets)
    {
        ArgumentNullException.ThrowIfNull(state);
        secrets = ShareRedactionValues(state, secrets);
        var builder = new StringBuilder();
        builder.AppendLine("TeamForge Diagnostics (current run, default privacy redaction)");
        builder.Append("Timestamp UTC: ").AppendLine(DateTimeOffset.UtcNow.ToString("O"));
        Field(builder, "TeamForge product", state.ProductVersion, secrets);
        Field(builder, "Launcher", state.LauncherVersion, secrets);
        Field(builder, "Packaged Runtime", state.PackagedRuntimeVersion, secrets);
        Field(builder, "Runtime manifest", state.RuntimeManifestIdentity, secrets);
        Field(builder, "Unity", state.UnityVersion, secrets);
        Field(builder, "Operation", state.Operation, secrets);
        Field(builder, "Stable error code", state.StableErrorCode, secrets);
        Field(builder, "Detailed error", state.DetailedErrorMessage, secrets);
        Field(builder, "Role", state.Role, secrets);
        Field(builder, "Project", ShortIdentity(RedactForShare(state.ProjectIdentity, secrets, MaximumDetailCharacters)), secrets);
        Field(builder, "Current Baseline revision", state.BaselineRevision.ToString(), secrets);
        Field(builder, "Selected Active revision", state.ActiveRevision.ToString(), secrets);
        Field(builder, "Selected Active path", state.ActivePath, secrets);
        Field(builder, "Managed root", state.ManagedRoot, secrets);
        Field(builder, "Endpoint", state.Endpoint, secrets);
        Field(builder, "Process ownership", state.ProcessOwnershipState, secrets);
        Field(builder, "Coordinator / Seed health", state.CoordinatorSeedHealthIdentity, secrets);
        Field(builder, "Transfer / staging state", state.TransferState, secrets);
        Field(builder, "Retained staging path", state.StagingPath, secrets);
        Field(builder, "Previous verified Active available", state.PreviousVerifiedActiveAvailable ? "yes" : "no", secrets);
        Field(builder, "Runtime verification stage", state.RuntimeVerificationStage, secrets);
        builder.AppendLine("History:");
        foreach (var entry in _entries)
        {
            builder.Append(entry.TimestampUtc.ToString("O"))
                .Append(" | ").Append(RedactForShare(entry.Operation, secrets, MaximumDetailCharacters))
                .Append(" | ").Append(RedactForShare(entry.Code, secrets, MaximumDetailCharacters))
                .Append(" | ").AppendLine(RedactForShare(entry.Detail, secrets, MaximumDetailCharacters));
        }
        return Bound(builder.ToString(), 64 * 1024);
    }

    public static string ShortIdentity(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= 13 ? trimmed : $"{trimmed[..8]}…{trimmed[^4..]}";
    }

    public static string Redact(string? value, params string?[] secrets)
    {
        return RedactCore(value, secrets, MaximumDetailCharacters);
    }

    private static string RedactCredentials(string? value, string?[] secrets)
    {
        var result = (value ?? string.Empty).Replace('\0', ' ');
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret)) result = result.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }
        // Authentication schemes beyond Bearer (Basic, Digest, custom) can also carry secrets.
        // Remove the full header value, including comma/space-separated parameters.
        result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])(authorization[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");
        // HTTP Cookie/Set-Cookie headers can carry session credentials, including folded values.
        result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])((?:set-cookie|cookie)[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");
        result = Regex.Replace(result, "(?i)(access(?:[-_ ]?code)?|password|token|secret|private[-_ ]?key|api[-_ ]?key)\\s*[=:]\\s*[^\\s;,]+", "$1=[redacted]");
        return result;
    }

    private static string RedactCore(string? value, string?[] secrets, int maximumCharacters)
    {
        var result = RedactCredentials(value, secrets);
        result = Regex.Replace(result, @"(?i)([A-Z]:\\Users\\)[^\\\r\n]+", "$1[user]");
        return Bound(result, maximumCharacters);
    }

    internal static string?[] ShareRedactionValues(DiagnosticContext state, string?[] secrets) =>
        secrets.Concat(new[] { state.ActivePath, state.ManagedRoot, state.StagingPath, state.Endpoint })
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value!.Length)
            .ToArray();

    internal static string RedactForShare(string? value, string?[] secrets, int maximumCharacters)
    {
        var result = RedactCredentials(value, secrets);
        result = Regex.Replace(result, @"(?i)\b(?:https?|wss?)://[^\s]+", "[url]");
        result = Regex.Replace(result, @"(?i)(?<![A-Z0-9])(?:[A-Z]:\\|\\\\)[^\r\n]+", "[path]");
        result = Regex.Replace(result, @"(?i)(?<![A-Z0-9])/(?:home|Users)/[^\r\n]+", "[path]");
        result = Regex.Replace(result, @"(?i)(?<![A-F0-9:])(?:[A-F0-9]{0,4}:){2,7}(?:(?:\d{1,3}\.){3}\d{1,3}|[A-F0-9]{1,4})?(?:%[A-Za-z0-9_.-]+)?(?![A-F0-9:])",
            match => System.Net.IPAddress.TryParse(match.Value, out var address) &&
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[ip]" : match.Value);
        result = Regex.Replace(result, @"\b(?:\d{1,3}\.){3}\d{1,3}\b", "[ip]");
        result = Regex.Replace(result, @"(?i)\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[email]");
        return Bound(result, maximumCharacters);
    }

    private static string Bound(string value, int maximumCharacters)
    {
        if (value.Length <= maximumCharacters) return value;
        var end = maximumCharacters;
        if (end > 0 && char.IsSurrogatePair(value[end - 1], value[end])) end--;
        return value[..end] + "…";
    }

    private static void Field(StringBuilder builder, string label, string value, string?[] secrets)
    {
        builder.Append(label).Append(": ").AppendLine(RedactForShare(value, secrets, MaximumDetailCharacters));
    }
}

public sealed record DiagnosticEntry(DateTimeOffset TimestampUtc, string Operation, string Code, string Detail);

public sealed record UnityPathRisk(
    bool HighRisk,
    string ExpectedActivePath,
    int ExpectedActivePathLength,
    int EstimatedGeneratedPathLength);

public static class UnityPathBudgetPolicy
{
    public static int UnityPackageCacheHeadroom => PathResilienceContract.Current.UnityPackageCacheHeadroom;
    public static int HighRiskPathLength => PathResilienceContract.Current.WindowsHighRiskPathLength;

    public static UnityPathRisk Assess(string managedRoot, string projectUuid, long expectedRevision = 9_999_999_999)
    {
        var root = Path.GetFullPath(managedRoot);
        var identity = string.IsNullOrWhiteSpace(projectUuid) ? "00000000-0000-0000-0000-000000000000" : projectUuid.Trim();
        var active = Path.GetFullPath(Path.Combine(root, identity, "active", $"{expectedRevision}-000000000000"));
        var assessment = PathBudgetAnalyzer.AssessActivePath(active);
        return new UnityPathRisk(assessment.HighRisk, active, active.Length, assessment.EstimatedGeneratedPathLength);
    }
}
