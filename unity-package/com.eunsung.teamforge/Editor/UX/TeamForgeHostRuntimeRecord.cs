using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Private, per-project notice that a Unity-owned Host runtime outlived the
    // Editor domain that started it. It carries the loopback control secret, so
    // it lives only in the generated Library folder: never in tracked Settings,
    // the Project tree, diagnostics, or a Collaboration Invite.
    [Serializable]
    internal sealed class TeamForgeHostRuntimeRecord
    {
        public int schemaVersion;
        public string protocol;
        public string projectRootHash;
        public string workspaceRootHash;
        public int editorPid;
        public int bridgePid;
        public long bridgeStartedAtUnixMs;
        public int controlPort;
        public string controlSecret;
        public string authenticationFingerprint;
        public bool connectOnReattach;
        public string serverAddress;
        public string coordinatorListenHost;
        public string projectId;
        public string sessionId;
        public string realtimePath;
        public int seedPort;
        public long baselineRevision;
        public string projectUuid;
        public string manifestHash;
        public string descriptorHash;
        public string launchSettingsDigest;
        public string launchSettingsPath;
        public string invite;
        public string ownershipState;
        public long savedAtUnixMs;
    }

    internal static class TeamForgeHostRuntimeRecordStore
    {
        internal const int SchemaVersion = 1;
        internal const string ControlProtocol = "teamforge-host-control-v1";
        internal const string SafeControlSecretPattern = "^[A-Za-z0-9_-]{43}$";
        private const int MaximumRecordBytes = 128 * 1024;

        internal static string RecordPath(string projectRoot)
        {
            return Path.Combine(projectRoot, "Library", "TeamForge", "HostRuntime", "host-runtime.json");
        }

        internal static string RootHash(string absoluteRoot)
        {
            var normalized = NormalizeRoot(absoluteRoot);
            using (var hash = SHA256.Create())
            {
                var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var value in bytes) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        // Keep one spelling per directory so a moved/renamed project or a
        // differently-cased path cannot silently adopt another runtime record.
        private static string NormalizeRoot(string absoluteRoot)
        {
            var full = Path.GetFullPath(absoluteRoot ?? string.Empty);
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Application.platform == RuntimePlatform.WindowsEditor
                ? trimmed.Replace('\\', '/').ToLowerInvariant()
                : trimmed;
        }

        internal static bool TryWrite(string projectRoot, TeamForgeHostRuntimeRecord record, out string error)
        {
            error = string.Empty;
            if (record == null)
            {
                error = "No Host runtime record was supplied.";
                return false;
            }
            record.schemaVersion = SchemaVersion;
            record.protocol = ControlProtocol;
            record.projectRootHash = RootHash(projectRoot);
            record.savedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var json = JsonUtility.ToJson(record);
            if (Encoding.UTF8.GetByteCount(json) > MaximumRecordBytes)
            {
                error = "The Host runtime record exceeds its bounded size.";
                return false;
            }

            var destination = RecordPath(projectRoot);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
                return true;
            }
            catch (Exception exception)
            {
                error = $"The Host runtime record could not be written ({exception.GetType().Name}).";
                return false;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static bool TryRead(string projectRoot, out TeamForgeHostRuntimeRecord record, out string error)
        {
            record = null;
            error = string.Empty;
            var path = RecordPath(projectRoot);
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaximumRecordBytes)
                {
                    error = "The retained Host runtime record has an invalid size.";
                    return false;
                }
                record = JsonUtility.FromJson<TeamForgeHostRuntimeRecord>(File.ReadAllText(path, Encoding.UTF8));
                if (record == null)
                {
                    error = "The retained Host runtime record could not be parsed.";
                    return false;
                }
                return TryValidate(projectRoot, record, out error);
            }
            catch (Exception exception)
            {
                error = $"The retained Host runtime record could not be read ({exception.GetType().Name}).";
                return false;
            }
        }

        internal static bool TryValidate(string projectRoot, TeamForgeHostRuntimeRecord record, out string error)
        {
            error = string.Empty;
            if (record.schemaVersion != SchemaVersion)
            {
                error = "The retained Host runtime record uses an unsupported schema.";
                return false;
            }
            if (!string.Equals(record.protocol, ControlProtocol, StringComparison.Ordinal))
            {
                error = "The retained Host runtime record uses an unsupported control protocol.";
                return false;
            }
            if (!string.Equals(record.projectRootHash, RootHash(projectRoot), StringComparison.Ordinal))
            {
                error = "The retained Host runtime record belongs to a different Project.";
                return false;
            }
            if (record.controlPort < 1 || record.controlPort > 65535 || record.bridgePid < 1 ||
                record.bridgeStartedAtUnixMs <= 0)
            {
                error = "The retained Host runtime record has an invalid control identity.";
                return false;
            }
            if (string.IsNullOrEmpty(record.controlSecret) ||
                !System.Text.RegularExpressions.Regex.IsMatch(record.controlSecret, SafeControlSecretPattern))
            {
                error = "The retained Host runtime record has an invalid control secret.";
                return false;
            }
            return true;
        }

        internal static void Delete(string projectRoot)
        {
            try
            {
                var path = RecordPath(projectRoot);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
