using System;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    public enum TeamForgeLogLevel
    {
        Trace = 0,
        Info = 1,
        Warning = 2,
        Error = 3,
        Off = 4,
    }

    [FilePath("UserSettings/TeamForgeSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class TeamForgeConnectionSettings : ScriptableSingleton<TeamForgeConnectionSettings>
    {
        private const int MaximumTransientAuthenticationTokenLength = 8192;

        [NonSerialized]
        private static string _guestTransientAuthenticationToken = string.Empty;

        // Both Guest credential paths are memory-only and bound to one exact target.
        // A Test Lab override also takes precedence over the persisted manual/Host credential.
        private static bool _testLabGuestOverrideActive;
        private static string _guestTransientServerAddress = string.Empty;
        private static string _guestTransientRealtimePath = string.Empty;
        private static string _guestTransientProjectId = string.Empty;
        private static string _guestTransientSessionId = string.Empty;

        internal static bool HasTestLabGuestAuthenticationOverride => _testLabGuestOverrideActive;

        // True while either memory-only Guest path still holds a code for the pinned target.
        internal static bool HasGuestTransientAuthenticationToken =>
            !string.IsNullOrEmpty(_guestTransientAuthenticationToken);

        public string ServerAddress = "http://127.0.0.1:5080";
        public string CoordinatorListenHost = TeamForgeHostEndpointPolicy.DefaultLanListenHost;
        public string RealtimePath = "ws";
        public string UserName = string.Empty;
        public string UserId = string.Empty;
        public string UserColorHtml = string.Empty;
        // Where the user above was made. A Project folder copied to a teammate brings these settings along.
        public string UserMachine = string.Empty;
        public string ProjectId = "default-project";
        public string SessionId = "default-session";
        // The last Session that this Editor was the Host of.
        public string HostedSessionId = string.Empty;
        // Signed Baseline of the last successfully hosted Session (local UserSettings only).
        public string HostedSessionDescriptorHash = string.Empty;
        // A Host address that is none of this PC's and is meant so, as behind a second router.
        public string KeptHostAddress = string.Empty;
        public string AuthenticationToken = string.Empty;
        public int ConnectionTimeoutSeconds = 10;
        public bool AutoReconnect = true;
        public int MaximumReconnectDelaySeconds = 30;
        public int PresenceUpdatesPerSecond = 5;
        public int PresenceHeartbeatSeconds = 5;
        public int TransformUpdatesPerSecond = 10;
        public int LockRenewalSeconds = 5;
        public int PreferredSeedPort = TeamForgeWindowsFirewall.DefaultSeedPort;
        public bool RemoveLanFirewallRulesOnStop = true;
        public TeamForgeLogLevel LogLevel = TeamForgeLogLevel.Info;

        // Internal hand-off flag used only across a Unity domain/assembly reload.
        public bool ResumeAfterAssemblyReload;

        public string EffectiveAuthenticationToken
        {
            get
            {
                if (_testLabGuestOverrideActive)
                {
                    // A target switch must NOT leak either the approved one-shot code
                    // or the stored credential to a different Host/Project/Session.
                    return MatchesTransientTarget() ? _guestTransientAuthenticationToken : string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(AuthenticationToken))
                {
                    return AuthenticationToken;
                }

                if (!string.IsNullOrEmpty(_guestTransientAuthenticationToken))
                {
                    return MatchesTransientTarget() ? _guestTransientAuthenticationToken : string.Empty;
                }

                if (string.Equals(
                        Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB"),
                        "1",
                        StringComparison.Ordinal))
                {
                    return Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB_AUTH_TOKEN") ?? string.Empty;
                }

                return string.Empty;
            }
        }

        // A fresh Host access code uses 256 bits of OS-backed cryptographic randomness.
        // URL-safe Base64 avoids quoting/whitespace hazards when it is shared separately.
        internal static string GenerateHostAccessCode()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(bytes);
            }
            try
            {
                return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }

        // No automatic rotation: preserve manually configured, test-lab and transient
        // credentials. Caller decides when to save UserSettings after explicit consent.
        internal static bool TryAssignGeneratedHostAccessCodeIfMissing(TeamForgeConnectionSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (!string.IsNullOrWhiteSpace(settings.EffectiveAuthenticationToken)) return false;
            settings.AuthenticationToken = GenerateHostAccessCode();
            return true;
        }

        // Explicit session end (Disconnect, a connection stop that will not be retried,
        // an accepted invitation) ends the one-session Guest authorization. Both
        // memory-only paths are retired together so a Launcher/handoff code cannot
        // outlive the session it was issued for, not only a Test Lab override.
        // Returns true when a transient code was actually discarded; the persisted
        // manual/Host credential is never touched here.
        internal static bool RetireTransientGuestCredentialsOnSessionStop()
        {
            var retired = _testLabGuestOverrideActive || HasGuestTransientAuthenticationToken;
            if (HasGuestTransientAuthenticationToken && !_testLabGuestOverrideActive)
                SessionState.SetString(RetiredGuestTargetKey, TargetOf(_guestTransientServerAddress, _guestTransientRealtimePath,
                    _guestTransientProjectId, _guestTransientSessionId));
            ClearGuestTransientAuthenticationToken();
            return retired;
        }

        private const string RetiredGuestTargetKey = "EunSung.TeamForge.RetiredGuestTarget.v1";

        private static string TargetOf(params string[] parts) => string.Join("\n", parts);

        // The Session that the settings name asked for a code, and that code went
        // when this Editor left. Without it the Host can only refuse.
        internal bool LacksRetiredGuestCode => string.IsNullOrWhiteSpace(EffectiveAuthenticationToken) &&
            SessionState.GetString(RetiredGuestTargetKey, string.Empty) == TargetOf(ServerAddress, RealtimePath, ProjectId, SessionId);

        // Compiling a script and Play Mode reload this class. The connection comes back after
        // them, so a Guest's code goes along (#733 keeps it to one exact target): in the memory
        // of this Editor alone, never in a file, and read once. The Test Lab makes a new one.
        internal static bool CanResumeAfterAssemblyReload(bool connectionDesired, bool autoReconnect)
        {
            return connectionDesired && autoReconnect && !_testLabGuestOverrideActive;
        }

        private const string KeptGuestCodeKey = "EunSung.TeamForge.GuestCode.v1";

        [Serializable]
        private sealed class KeptGuestCode
        {
            public string code, serverAddress, realtimePath, projectId, sessionId;
        }

        internal static void KeepGuestCodeForReload()
        {
            SessionState.EraseString(KeptGuestCodeKey);
            if (_testLabGuestOverrideActive || !HasGuestTransientAuthenticationToken || !instance.MatchesTransientTarget()) return;
            SessionState.SetString(KeptGuestCodeKey, JsonUtility.ToJson(new KeptGuestCode
            {
                code = _guestTransientAuthenticationToken, serverAddress = _guestTransientServerAddress, realtimePath = _guestTransientRealtimePath,
                projectId = _guestTransientProjectId, sessionId = _guestTransientSessionId,
            }));
        }

        internal static void TakeGuestCodeKeptForReload(bool resumes)
        {
            var json = SessionState.GetString(KeptGuestCodeKey, string.Empty);
            SessionState.EraseString(KeptGuestCodeKey);
            if (!resumes || string.IsNullOrEmpty(json)) return;
            var kept = JsonUtility.FromJson<KeptGuestCode>(json);
            _guestTransientAuthenticationToken = kept.code;
            _guestTransientServerAddress = kept.serverAddress;
            _guestTransientRealtimePath = kept.realtimePath;
            _guestTransientProjectId = kept.projectId;
            _guestTransientSessionId = kept.sessionId;
        }

        private bool MatchesTransientTarget()
        {
            return string.Equals(ServerAddress, _guestTransientServerAddress, StringComparison.Ordinal) &&
                   string.Equals(RealtimePath, _guestTransientRealtimePath, StringComparison.Ordinal) &&
                   string.Equals(ProjectId, _guestTransientProjectId, StringComparison.Ordinal) &&
                   string.Equals(SessionId, _guestTransientSessionId, StringComparison.Ordinal);
        }

        internal static bool TrySetGuestTransientAuthenticationToken(string value, out string error) =>
            TrySetGuestTransientAuthenticationToken(instance, value, out error);

        private static bool TrySetGuestTransientAuthenticationToken(
            TeamForgeConnectionSettings settings, string value, out string error)
        {
            ClearGuestTransientAuthenticationToken();
            value = value ?? string.Empty;
            if (value.Length > MaximumTransientAuthenticationTokenLength ||
                value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            {
                _guestTransientAuthenticationToken = string.Empty;
                error = "The one-shot Launcher access code is invalid.";
                return false;
            }

            if (!string.IsNullOrEmpty(value) &&
                (settings == null || string.IsNullOrWhiteSpace(settings.ServerAddress) ||
                 string.IsNullOrWhiteSpace(settings.RealtimePath) ||
                 string.IsNullOrWhiteSpace(settings.ProjectId) ||
                 string.IsNullOrWhiteSpace(settings.SessionId)))
            {
                error = "A verified Guest session target is required before using a one-shot access code.";
                return false;
            }

            _guestTransientAuthenticationToken = value;
            SessionState.EraseString(RetiredGuestTargetKey);
            if (!string.IsNullOrEmpty(value))
            {
                _guestTransientServerAddress = settings.ServerAddress;
                _guestTransientRealtimePath = settings.RealtimePath;
                _guestTransientProjectId = settings.ProjectId;
                _guestTransientSessionId = settings.SessionId;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TrySetTestLabGuestAuthenticationOverride(
            TeamForgeConnectionSettings settings, string value, out string error)
        {
            if (settings == null || string.IsNullOrWhiteSpace(settings.ServerAddress) ||
                string.IsNullOrWhiteSpace(settings.ProjectId) ||
                string.IsNullOrWhiteSpace(settings.SessionId))
            {
                error = "A verified Guest session target is required before using a one-shot access code.";
                return false;
            }
            if (!TrySetGuestTransientAuthenticationToken(settings, value, out error))
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                ClearGuestTransientAuthenticationToken();
                error = "Guest access code is required.";
                return false;
            }

            _testLabGuestOverrideActive = true;
            return true;
        }

        internal static void ClearTestLabGuestAuthenticationOverride()
        {
            if (_testLabGuestOverrideActive) ClearGuestTransientAuthenticationToken();
        }

        internal static void ClearGuestTransientAuthenticationToken()
        {
            _testLabGuestOverrideActive = false;
            _guestTransientAuthenticationToken = string.Empty;
            _guestTransientServerAddress = string.Empty;
            _guestTransientRealtimePath = string.Empty;
            _guestTransientProjectId = string.Empty;
            _guestTransientSessionId = string.Empty;
        }

        public void EnsureDefaults()
        {
            if (string.IsNullOrWhiteSpace(ServerAddress))
            {
                ServerAddress = "http://127.0.0.1:5080";
            }

            if (string.IsNullOrWhiteSpace(CoordinatorListenHost))
            {
                CoordinatorListenHost = TeamForgeHostEndpointPolicy.DefaultLanListenHost;
            }

            if (string.IsNullOrWhiteSpace(RealtimePath))
            {
                RealtimePath = "ws";
            }

            // Two people with one User ID would push each other out of the Session.
            if (!string.IsNullOrEmpty(UserMachine) && UserMachine != ThisMachine)
            {
                UserId = UserName = UserColorHtml = HostedSessionId = HostedSessionDescriptorHash = string.Empty;
            }
            UserMachine = ThisMachine;

            if (string.IsNullOrWhiteSpace(UserName))
            {
                UserName = GetLocalUserName();
            }

            if (string.IsNullOrWhiteSpace(UserId))
            {
                UserId = Guid.NewGuid().ToString("N");
            }

            if (!IsHtmlColor(UserColorHtml))
            {
                UserColorHtml = ColorForUserId(UserId);
            }

            if (string.IsNullOrWhiteSpace(ProjectId))
            {
                ProjectId = "default-project";
            }

            if (string.IsNullOrWhiteSpace(SessionId))
            {
                SessionId = "default-session";
            }

            // Fields added after Phase 1 deserialize as zero in older settings assets.
            if (TransformUpdatesPerSecond <= 0)
            {
                TransformUpdatesPerSecond = 10;
            }
            if (LockRenewalSeconds <= 0)
            {
                LockRenewalSeconds = 5;
            }
            if (PreferredSeedPort < 1 || PreferredSeedPort > 65535)
            {
                PreferredSeedPort = TeamForgeWindowsFirewall.DefaultSeedPort;
            }

            ConnectionTimeoutSeconds = Mathf.Clamp(ConnectionTimeoutSeconds, 1, 120);
            MaximumReconnectDelaySeconds = Mathf.Clamp(MaximumReconnectDelaySeconds, 1, 300);
            PresenceUpdatesPerSecond = Mathf.Clamp(PresenceUpdatesPerSecond, 1, 20);
            PresenceHeartbeatSeconds = Mathf.Clamp(PresenceHeartbeatSeconds, 2, 60);
            TransformUpdatesPerSecond = Mathf.Clamp(TransformUpdatesPerSecond, 1, 30);
            LockRenewalSeconds = Mathf.Clamp(LockRenewalSeconds, 1, 30);
        }

        public void SaveSettings()
        {
            EnsureDefaults();
            Save(true);
        }

        private static string _thisMachine;

        // Only tells two PCs apart. The device's own ID cannot be read from it.
        private static string ThisMachine
        {
            get
            {
                if (_thisMachine != null) return _thisMachine;
                using (var sha = SHA256.Create())
                    return _thisMachine = BitConverter.ToString(sha.ComputeHash(
                        System.Text.Encoding.UTF8.GetBytes("TeamForge user\n" + SystemInfo.deviceUniqueIdentifier)), 0, 8).Replace("-", string.Empty);
            }
        }

        private static string GetLocalUserName()
        {
            try
            {
                var value = Environment.UserName;
                return string.IsNullOrWhiteSpace(value) ? "Unity User" : value.Trim();
            }
            catch
            {
                return "Unity User";
            }
        }

        private static bool IsHtmlColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length != 7 || value[0] != '#')
            {
                return false;
            }

            for (var index = 1; index < value.Length; index += 1)
            {
                if (!Uri.IsHexDigit(value[index]))
                {
                    return false;
                }
            }

            return true;
        }

        private static string ColorForUserId(string userId)
        {
            var palette = new[]
            {
                "#E57373", "#64B5F6", "#81C784", "#FFD54F",
                "#BA68C8", "#4DD0E1", "#FF8A65", "#A1887F",
            };
            unchecked
            {
                uint hash = 2166136261;
                foreach (var character in userId ?? string.Empty)
                {
                    hash ^= character;
                    hash *= 16777619;
                }
                return palette[hash % palette.Length];
            }
        }
    }
}
