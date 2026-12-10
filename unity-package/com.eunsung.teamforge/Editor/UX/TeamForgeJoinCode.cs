using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace EunSung.TeamForge
{
    public enum TeamForgeJoinProjectCompatibility
    {
        Compatible = 0,
        LocalProjectIdentityMissing = 1,
        ProjectIdentityMismatch = 2,
    }

    [Serializable]
    public sealed class TeamForgeJoinCodePayload
    {
        public string format = TeamForgeJoinCode.Format;
        public string serverAddress = string.Empty;
        public string realtimePath = string.Empty;
        public string projectId = string.Empty;
        public string sessionId = string.Empty;
        public string projectUuid = string.Empty;
        public string productVersion = string.Empty;
        public string hostDisplayName = string.Empty;
        public string createdUtc = string.Empty;
        public TeamForgeSceneBaseline sceneBaseline;
    }

    public static class TeamForgeJoinCode
    {
        public const string Format = "teamforge-join-v1";
        public const string Prefix = "TF1.";

        public static bool TryCreate(out string code, out string error)
        {
            return TryCreateCore(false, out code, out error);
        }

        internal static bool TryCreateFresh(out string code, out string error)
        {
            return TryCreateCore(true, out code, out error);
        }

        private static bool TryCreateCore(bool requireFreshSceneBaseline, out string code, out string error)
        {
            code = string.Empty;
            var settings = TeamForgeConnectionService.Settings;
            settings.EnsureDefaults();

            if (!TeamForgeUriBuilder.TryBuildWebSocketUri(
                    settings.ServerAddress,
                    settings.RealtimePath,
                    out _,
                    out error) ||
                !TeamForgeInputValidator.TryValidateIdentity(
                    settings.UserName,
                    settings.ProjectId,
                    settings.SessionId,
                    out error))
            {
                return false;
            }

            var descriptor = TeamForgeProjectService.Descriptor;
            var projectUuid = descriptor?.projectUuid ?? string.Empty;
            TeamForgeSceneBaseline sceneBaseline = null;
            string createdUtc = string.Empty;
            var capturedFresh = false;
            if (requireFreshSceneBaseline ||
                !TeamForgeInviteCache.TryGet(settings.SessionId.Trim(), projectUuid, out sceneBaseline, out createdUtc))
            {
                if (!TeamForgeBaselineFingerprint.TryCaptureActiveScene(out sceneBaseline, out error))
                {
                    return false;
                }
                createdUtc = DateTime.UtcNow.ToString("O");
                capturedFresh = true;
            }

            // A locally generated TF1 code must satisfy the same Scene boundary as
            // an imported code. Refuse invalid cached/captured data before caching it.
            if (!IsValidSceneBaseline(sceneBaseline))
            {
                error = "The active Scene baseline is invalid for a TeamForge join code.";
                return false;
            }
            if (capturedFresh)
            {
                TeamForgeInviteCache.Store(settings.SessionId.Trim(), projectUuid, sceneBaseline, createdUtc);
            }

            var payload = new TeamForgeJoinCodePayload
            {
                serverAddress = settings.ServerAddress.Trim(),
                realtimePath = settings.RealtimePath.Trim(),
                projectId = settings.ProjectId.Trim(),
                sessionId = settings.SessionId.Trim(),
                projectUuid = projectUuid,
                productVersion = TeamForgeProjectContract.ProductVersion,
                hostDisplayName = settings.UserName.Trim(),
                createdUtc = createdUtc,
                sceneBaseline = sceneBaseline,
            };

            var json = JsonUtility.ToJson(payload, false);
            code = Prefix + ToBase64Url(Encoding.UTF8.GetBytes(json));
            error = string.Empty;
            return true;
        }

        public static bool TryParse(string code, out TeamForgeJoinCodePayload payload, out string error)
        {
            payload = null;
            var candidate = code?.Trim() ?? string.Empty;
            if (!candidate.StartsWith(Prefix, StringComparison.Ordinal) || candidate.Length > 8192)
            {
                error = "This is not a supported TeamForge join code.";
                return false;
            }

            try
            {
                var encoded = candidate.Substring(Prefix.Length);
                var json = Encoding.UTF8.GetString(FromBase64Url(encoded));
                // Unity's JSON decoder can discard an escaped NUL before field validation.
                // Reject it at the untrusted JSON boundary instead of accepting a changed label.
                if (HasRawNullEscape(json))
                {
                    error = "The TeamForge join code contains invalid control characters.";
                    return false;
                }
                payload = JsonUtility.FromJson<TeamForgeJoinCodePayload>(json);
            }
            catch (Exception)
            {
                payload = null;
                error = "The TeamForge join code is damaged or incomplete.";
                return false;
            }

            if (payload == null || !string.Equals(payload.format, Format, StringComparison.Ordinal))
            {
                payload = null;
                error = "The TeamForge join code format is not supported.";
                return false;
            }

            // The version is untrusted TF1 JSON and is echoed in mismatch diagnostics.
            // Match the bounded ASCII token accepted by the Project Peer before displaying it.
            if (!IsSafeProductVersion(payload.productVersion))
            {
                payload = null;
                error = "The TeamForge join code product version is invalid.";
                return false;
            }

            if (!string.Equals(payload.productVersion, TeamForgeProjectContract.ProductVersion, StringComparison.Ordinal))
            {
                var targetVersion = payload.productVersion;
                payload = null;
                error = $"This join code targets TeamForge {targetVersion ?? "unknown"}; this package is {TeamForgeProjectContract.ProductVersion}.";
                return false;
            }

            if (!TeamForgeUriBuilder.TryBuildWebSocketUri(
                    payload.serverAddress,
                    payload.realtimePath,
                    out _,
                    out error) ||
                !TeamForgeInputValidator.TryValidateText(payload.projectId, "Project ID", 128, out error) ||
                !TeamForgeInputValidator.TryValidateText(payload.sessionId, "Session ID", 128, out error))
            {
                payload = null;
                return false;
            }

            // TF1 is pasteable untrusted input. Display labels must not inject
            // new lines into the Host/Project/Session/Scene/Server review.
            if (payload.hostDisplayName == null || payload.hostDisplayName.Length > 128 ||
                HasDisplayControls(payload.hostDisplayName))
            {
                payload = null;
                error = "The join code contains an invalid Host display name.";
                return false;
            }

            if (!string.IsNullOrEmpty(payload.projectUuid) &&
                !TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(payload.projectUuid, out error))
            {
                payload = null;
                return false;
            }

            if (payload.sceneBaseline != null)
            {
                if (!IsValidSceneBaseline(payload.sceneBaseline))
                {
                    payload = null;
                    error = "The join code contains an invalid Scene baseline fingerprint.";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        public static TeamForgeJoinProjectCompatibility EvaluateProjectCompatibility(
            TeamForgeJoinCodePayload payload,
            TeamForgeProjectDescriptor descriptor)
        {
            if (payload == null || string.IsNullOrWhiteSpace(payload.projectUuid))
            {
                return TeamForgeJoinProjectCompatibility.Compatible;
            }

            if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.projectUuid))
            {
                return TeamForgeJoinProjectCompatibility.LocalProjectIdentityMissing;
            }

            return string.Equals(descriptor.projectUuid, payload.projectUuid, StringComparison.Ordinal)
                ? TeamForgeJoinProjectCompatibility.Compatible
                : TeamForgeJoinProjectCompatibility.ProjectIdentityMismatch;
        }

        public static bool TryApply(string code, out string error)
        {
            return TryApply(code, false, out error, out _);
        }

        public static bool TryApply(string code, bool allowOpenExpectedScene, out string error)
        {
            return TryApply(code, allowOpenExpectedScene, out error, out _);
        }

        public static bool TryApply(
            string code,
            bool allowOpenExpectedScene,
            out string error,
            out string failureCode) =>
            TryApply(code, allowOpenExpectedScene, null, out error, out failureCode);

        internal static bool TryApply(
            string code,
            bool allowOpenExpectedScene,
            Func<bool> canContinue,
            out string error,
            out string failureCode)
        {
            failureCode = string.Empty;
            if (!TryParse(code, out var payload, out error))
            {
                failureCode = "invalid_join_code";
                return false;
            }

            bool CanContinue() =>
                !TeamForgeConnectionService.ConnectionDesired &&
                (TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected ||
                 TeamForgeConnectionService.State == TeamForgeConnectionState.Faulted) &&
                (canContinue == null || canContinue());

            if (!CanContinue())
            {
                error = "Stop the Host or disconnect TeamForge before applying a join code.";
                failureCode = "collaboration_already_connected";
                return false;
            }

            var descriptor = TeamForgeProjectService.Descriptor;
            switch (EvaluateProjectCompatibility(payload, descriptor))
            {
                case TeamForgeJoinProjectCompatibility.LocalProjectIdentityMissing:
                    error =
                        "This local Unity Project has no TeamForge baseline identity. " +
                        "Open a copy/sync of the host Project, then use the join code again.";
                    failureCode = "project_identity_mismatch";
                    return false;
                case TeamForgeJoinProjectCompatibility.ProjectIdentityMismatch:
                    error =
                        "This local Unity Project does not match the host Project baseline. " +
                        "Use a copy/sync of the host Project instead of forcing the identity.";
                    failureCode = "project_identity_mismatch";
                    return false;
            }

            if (!TeamForgeBaselineFingerprint.TryValidateLocalScene(
                    payload.sceneBaseline,
                    allowOpenExpectedScene,
                    CanContinue,
                    out error,
                    out failureCode))
            {
                return false;
            }

            // Opening a Scene can dispatch Editor callbacks before returning.
            return TryCommitJoinSettings(CanContinue, () =>
            {
                var settings = TeamForgeConnectionService.Settings;
                ApplyAcceptedConnectionTarget(payload, settings);
                settings.SaveSettings();
                TeamForgeInviteCache.Store(payload.sessionId, payload.projectUuid, payload.sceneBaseline, payload.createdUtc);
                TeamForgeConnectionService.CancelAutomaticResumeForConfigurationChange();
            }, out error, out failureCode);
        }

        internal static bool TryCommitJoinSettings(
            Func<bool> canContinue, Action applySettings, out string error, out string failureCode)
        {
            if (!canContinue())
            {
                error = "TeamForge started another operation while you were joining. Stop the Host or disconnect before trying again.";
                failureCode = "collaboration_already_connected";
                return false;
            }
            applySettings();
            error = string.Empty;
            failureCode = string.Empty;
            return true;
        }

        internal static void ApplyAcceptedConnectionTarget(
            TeamForgeJoinCodePayload payload, TeamForgeConnectionSettings settings)
        {
            var targetChanged = !string.Equals(settings.ServerAddress, payload.serverAddress, StringComparison.Ordinal) ||
                !string.Equals(settings.RealtimePath, payload.realtimePath, StringComparison.Ordinal) ||
                !string.Equals(settings.ProjectId, payload.projectId, StringComparison.Ordinal) ||
                !string.Equals(settings.SessionId, payload.sessionId, StringComparison.Ordinal);
            // A successful target change ends the ordinary Launcher credential's
            // lifetime. Merely hiding it could make it usable after a later switch back.
            // Explicit Test Lab overrides retain their separately managed lifetime.
            if (targetChanged && !TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride)
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();

            settings.ServerAddress = payload.serverAddress;
            settings.RealtimePath = payload.realtimePath;
            settings.ProjectId = payload.projectId;
            settings.SessionId = payload.sessionId;
        }

        public static string Describe(TeamForgeJoinCodePayload payload)
        {
            if (payload == null)
            {
                return "Unknown TeamForge session";
            }

            var host = string.IsNullOrWhiteSpace(payload.hostDisplayName) ? "TeamForge host" : payload.hostDisplayName.Trim();
            var scene = payload.sceneBaseline == null || string.IsNullOrWhiteSpace(payload.sceneBaseline.scenePath)
                ? "Scene baseline not included"
                : payload.sceneBaseline.scenePath;
            return $"Host: {host}\nProject: {payload.projectId}\nSession: {payload.sessionId}\nScene: {scene}\nServer: {payload.serverAddress}";
        }

        private static bool IsSafeProductVersion(string version)
        {
            if (string.IsNullOrEmpty(version) || version.Length > 64)
            {
                return false;
            }

            for (var index = 0; index < version.Length; index += 1)
            {
                var character = version[index];
                var asciiLetter = (character >= 'A' && character <= 'Z') ||
                                  (character >= 'a' && character <= 'z');
                var asciiDigit = character >= '0' && character <= '9';
                if (!asciiLetter && !asciiDigit &&
                    (index == 0 || (character != '.' && character != '_' &&
                                    character != '+' && character != '-')))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsHex(string value, int length)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length != length)
            {
                return false;
            }

            for (var index = 0; index < value.Length; index += 1)
            {
                if (!Uri.IsHexDigit(value[index]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasRawNullEscape(string json)
        {
            if (json.IndexOf('\0') >= 0) return true;
            for (var index = 0; index + 5 < json.Length; index++)
            {
                if (json[index] != '\\') continue;
                if (json[index + 1] == '\\')
                {
                    index += 1; // Escaped backslash is literal text, not a JSON Unicode escape.
                    continue;
                }
                if (json[index + 1] == 'u' &&
                    string.Equals(json.Substring(index + 2, 4), "0000", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasDisplayControls(string value)
        {
            foreach (var character in value)
            {
                if (char.IsControl(character) || character == '\u2028' || character == '\u2029') return true;
            }
            return false;
        }

        private static bool IsValidSceneBaseline(TeamForgeSceneBaseline baseline)
        {
            return baseline != null &&
                !string.IsNullOrWhiteSpace(baseline.scenePath) &&
                baseline.scenePath.Length <= 1024 &&
                !HasDisplayControls(baseline.scenePath) &&
                IsHex(baseline.sceneGuid, 32) &&
                IsHex(baseline.sha256, 64);
        }

        private static string ToBase64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static byte[] FromBase64Url(string value)
        {
            var normalized = (value ?? string.Empty)
                .Replace('-', '+')
                .Replace('_', '/');
            switch (normalized.Length % 4)
            {
                case 2:
                    normalized += "==";
                    break;
                case 3:
                    normalized += "=";
                    break;
                case 1:
                    throw new FormatException("Invalid base64url length.");
            }
            return Convert.FromBase64String(normalized);
        }
    }

    public static class TeamForgeJoinProjectLocator
    {
        private const long MaximumDescriptorBytes = 65536;

        public static bool TryValidateMatchingProjectFolder(
            string projectRoot,
            string expectedProjectUuid,
            out TeamForgeProjectDescriptor descriptor,
            out string error)
        {
            descriptor = null;
            if (string.IsNullOrWhiteSpace(projectRoot))
            {
                error = "No Unity Project folder was selected.";
                return false;
            }

            if (!TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(expectedProjectUuid, out error))
            {
                return false;
            }

            try
            {
                var root = new DirectoryInfo(Path.GetFullPath(projectRoot));
                if (!root.Exists)
                {
                    error = "The selected folder does not exist.";
                    return false;
                }
                if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "The selected Project root cannot be a symbolic link or reparse point.";
                    return false;
                }

                if (!Directory.Exists(Path.Combine(root.FullName, "Assets")) ||
                    !File.Exists(Path.Combine(root.FullName, "Packages", "manifest.json")) ||
                    !File.Exists(Path.Combine(root.FullName, "ProjectSettings", "ProjectVersion.txt")))
                {
                    error = "The selected folder is not a complete Unity Project root.";
                    return false;
                }

                var descriptorPath = Path.Combine(
                    root.FullName,
                    TeamForgeProjectContract.DescriptorRelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(descriptorPath))
                {
                    error =
                        "The selected Unity Project has no TeamForge Project identity. " +
                        "Choose a copy/sync of the host Project that contains ProjectSettings/TeamForgeProject.json.";
                    return false;
                }

                var descriptorInfo = new FileInfo(descriptorPath);
                if ((descriptorInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    descriptorInfo.Length <= 0 ||
                    descriptorInfo.Length > MaximumDescriptorBytes)
                {
                    error = "The selected TeamForge Project descriptor is not safe to read.";
                    return false;
                }

                var json = File.ReadAllText(descriptorPath, Encoding.UTF8);
                descriptor = JsonUtility.FromJson<TeamForgeProjectDescriptor>(json);
                if (!TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error))
                {
                    descriptor = null;
                    return false;
                }

                if (!string.Equals(descriptor.projectUuid, expectedProjectUuid, StringComparison.Ordinal))
                {
                    descriptor = null;
                    error =
                        "That Unity Project is also a different TeamForge Project. " +
                        "Choose the host Project copy/sync instead of changing either UUID.";
                    return false;
                }

                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                descriptor = null;
                error = $"The selected Unity Project could not be checked safely ({exception.GetType().Name}).";
                return false;
            }
        }
    }

}
