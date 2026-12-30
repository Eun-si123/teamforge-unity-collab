using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Copying and saving the invitation once the Host is ready.
    public static partial class TeamForgeHostFlow
    {
        public static bool CopyCollaborationInvite(out string error)
        {
            if (!HasCollaborationInvite)
            {
                error = "A signed Collaboration Invite is available only after Host Ready.";
                return false;
            }
            EditorGUIUtility.systemCopyBuffer = _collaborationInvite;
            TeamForgeDiagnostics.Info(
                "Signed Collaboration Invite copied; credentials and private keys were not included.");
            error = string.Empty;
            return true;
        }

        [Serializable]
        private sealed class SensitiveGuestShare
        {
            public string format;
            public string signedInvite;
            public string accessCode;
        }

        // Explicit copy-only convenience option, not a new signed invite schema
        // or a per-Guest capability. Do not save this envelope or log its bytes.
        public static bool CopyCollaborationInviteWithAccessCode(out string error)
        {
            if (!HasCollaborationInvite)
            {
                error = "A signed Collaboration Invite is available only after Host Ready.";
                return false;
            }

            if (!CanCopySensitiveGuestShare)
            {
                error = "A valid Host access code is required for this opt-in sharing option.";
                return false;
            }
            if (!TryBuildSensitiveGuestShare(_collaborationInvite, RunningBridgeAccessCode,
                    out var envelope, out error))
                return false;

            EditorGUIUtility.systemCopyBuffer = envelope;
            TeamForgeDiagnostics.Info("Sensitive Guest share copied after explicit Host confirmation; no credential contents logged.");
            error = string.Empty;
            return true;
        }

        // Pure formatter for isolated NUnit checks; it never touches the
        // system clipboard, current Host, or diagnostic logs. The public copy
        // entry point still requires Host Ready and its running credential.
        internal static bool TryBuildSensitiveGuestShare(string signedInvite, string accessCode,
            out string envelope, out string error)
        {
            envelope = string.Empty;
            if (string.IsNullOrWhiteSpace(signedInvite) ||
                string.IsNullOrWhiteSpace(accessCode) ||
                accessCode.Length > 8192 ||
                accessCode != accessCode.Trim())
            {
                error = "A valid Host access code and signed invite are required.";
                return false;
            }
            foreach (var character in accessCode)
            {
                // GuestShareEnvelope.Parse rejects every Unicode control
                // character, not just CR/LF/NUL. Use the same boundary here.
                if (char.IsControl(character))
                {
                    error = "The Host access code cannot contain control characters.";
                    return false;
                }
            }

            var candidate = JsonUtility.ToJson(new SensitiveGuestShare
            {
                format = "teamforge-guest-share-v1",
                signedInvite = signedInvite,
                accessCode = accessCode,
            });
            if (Encoding.UTF8.GetByteCount(candidate) > 64 * 1024)
            {
                error = "The credential-bearing share package exceeds the Guest input limit.";
                return false;
            }
            envelope = candidate;
            error = string.Empty;
            return true;
        }

        public static bool SaveCollaborationInvite(out string error)
        {
            if (!HasCollaborationInvite)
            {
                error = "A signed Collaboration Invite is available only after Host Ready.";
                return false;
            }
            var selected = EditorUtility.SaveFilePanel(
                "Save Signed TeamForge Collaboration Invite",
                CurrentProjectRoot(),
                "teamforge-collaboration.invite.json",
                "json");
            if (string.IsNullOrWhiteSpace(selected))
            {
                error = string.Empty;
                return false;
            }
            try
            {
                File.WriteAllText(selected, _collaborationInvite + Environment.NewLine, new UTF8Encoding(false));
                TeamForgeDiagnostics.Info(
                    "Signed Collaboration Invite saved to the explicitly selected path.");
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = $"Invite could not be saved ({exception.GetType().Name}).";
                return false;
            }
        }

        internal static bool LooksLikeCollaborationInvite(string source)
        {
            if (string.IsNullOrWhiteSpace(source) || source.Length > 65536)
            {
                return false;
            }

            try
            {
                var header = JsonUtility.FromJson<CollaborationInviteHeader>(source);
                return header != null &&
                       string.Equals(header.format, "teamforge-bootstrap-invite-v1", StringComparison.Ordinal) &&
                       !string.IsNullOrWhiteSpace(header.sessionJoinCode) &&
                       header.sessionJoinCode.StartsWith(TeamForgeJoinCode.Prefix, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        [Serializable]
        private sealed class CollaborationInviteHeader
        {
            public string format;
            public string sessionJoinCode;
        }
    }
}
