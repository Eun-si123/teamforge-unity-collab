using System;

namespace EunSung.TeamForge
{
    // The read-only preview of Component recovery that the Test Lab can ask for.
    public static partial class TeamForgeConnectionService
    {
        private static readonly TeamForgeWp6ServerChallengeFlow SourceChallenge =
            new TeamForgeWp6ServerChallengeFlow();
        // Explicit Test Lab-only opt-in. Never persisted or carried across assembly reload.
        private static bool _componentPreviewOptInForTestLab;
        private static bool _componentPreviewOffered;

        private static string _componentPreviewPendingRequestId = string.Empty;
        private static string _componentPreviewPendingSceneId = string.Empty;
        private static DateTime _componentPreviewPendingDeadlineUtc;
        private static long _componentPreviewPendingKnownRevision;
        private static string _componentPreviewPendingKnownFingerprint = string.Empty;
        private static string _componentPreviewCachedSceneId = string.Empty;
        private static long _componentPreviewCachedRevision;
        private static string _componentPreviewCachedFingerprint = string.Empty;
        // These are strictly LOCAL preflight hashes, not server-provided
        // authority. Never reuse a cached remote revision after the saved
        // Scene or .meta has changed under the same Unity Scene GUID.
        private static string _componentPreviewCachedSceneFileSha256 = string.Empty;
        private static string _componentPreviewCachedMetaSha256 = string.Empty;
        private static string _componentPreviewPendingSceneFileSha256 = string.Empty;
        private static string _componentPreviewPendingMetaSha256 = string.Empty;
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _componentPreviewPendingProjectPin;
        private static TeamForgeWp6PreviewSourceGate.ProjectPin _componentPreviewCachedProjectPin;
        // One recently timed-out request can still arrive after another preview starts.
        // Its exact metadata may be ignored; unsolicited/malformed replies remain fatal.
        private static string _componentPreviewExpiredRequestId = string.Empty;
        private static string _componentPreviewExpiredSceneId = string.Empty;
        private static long _componentPreviewExpiredKnownRevision;
        private static string _componentPreviewExpiredKnownFingerprint = string.Empty;

        public static bool ComponentRecoveryPreviewOptInForTestLab => _componentPreviewOptInForTestLab;
        public static string ComponentSourceChallengeStatus => SourceChallenge.Status;
        public static string ComponentRecoveryPreviewStatus { get; private set; } =
            "OFF — WP6 read-only recovery preview not requested.";

        private static bool IsExpectedComponentPreviewRefusal(string code)
        {
            return code == "component_transaction_unseeded" ||
                   code == "component_recovery_scene_unseeded" ||
                   code == "component_recovery_project_membership_required" ||
                   code == "component_recovery_signed_baseline_required";
        }

        private static void ResetRecoveryPreview()
        {
            ComponentRecoveryPreviewAvailable = false;
            _componentPreviewOffered = false;
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingDeadlineUtc = default;
            _componentPreviewPendingKnownRevision = 0;
            _componentPreviewPendingKnownFingerprint = string.Empty;
            _componentPreviewExpiredRequestId = string.Empty;
            _componentPreviewExpiredSceneId = string.Empty;
            _componentPreviewExpiredKnownRevision = 0;
            _componentPreviewExpiredKnownFingerprint = string.Empty;
            _componentPreviewCachedSceneId = string.Empty;
            _componentPreviewCachedRevision = 0;
            _componentPreviewCachedFingerprint = string.Empty;
            _componentPreviewCachedSceneFileSha256 = string.Empty;
            _componentPreviewCachedMetaSha256 = string.Empty;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewCachedProjectPin = null;
            SourceChallenge.Reset();
            ComponentRecoveryPreviewStatus = _componentPreviewOptInForTestLab
                ? "ARMED — reconnect to request read-only WP6 preview support."
                : "OFF — WP6 read-only recovery preview not requested.";
        }

        // No runtime setting or automatic reconnect can silently turn this on.
        // Must be selected in the Editor Test Lab while disconnected.
        public static bool TrySetComponentRecoveryPreviewTestOptIn(bool enabled, out string error)
        {
            if (State != TeamForgeConnectionState.Disconnected &&
                State != TeamForgeConnectionState.Faulted)
            {
                error = "Disconnect before changing experimental WP6 Hello opt-in.";
                return false;
            }

            _componentPreviewOptInForTestLab = enabled;
            ComponentRecoveryPreviewStatus = enabled
                ? "ARMED — reconnect to request read-only WP6 preview support."
                : "OFF — WP6 read-only recovery preview not requested.";
            error = string.Empty;
            RaiseChanged();
            return true;
        }

        // Optional, explicit Test Lab-only live Server challenge.
        // Same-socket nonce echo DOES NOT authenticate local Project Peer
        // Scene source nor authorize any Inspector mutation/ACK.
        public static bool RequestComponentSourceChallenge(string sceneId, out string error)
        {
            if (State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable || _transport == null)
            {
                error = "Connect with explicitly negotiated read-only WP6 support first.";
                return false;
            }
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var project, out error) ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    sceneId, out var scene, out error))
                return false;

            if (!SourceChallenge.TryBegin(
                    project, scene, DateTime.UtcNow, out var request, out error))
                return false;
            SendMessage(request, _connectionEpoch, "WP6 source freshness challenge");
            error = string.Empty;
            return true;
        }

        private static bool SameCurrentSourceChallenge()
        {
            return TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                       out var project, out _) &&
                   TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                       SourceChallenge.SceneId, out var scene, out _) &&
                   SourceChallenge.MatchesCurrent(project, scene);
        }

        private static void HandleComponentSourceChallengeIssued(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 8 * 1024 ||
                State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 source challenge.", false);
                return;
            }
            var response = TeamForgeProtocol.Deserialize<ComponentSourceChallengeMessage>(text);
            if (response != null && SourceChallenge.IgnoreExpired(response.requestId)) return;
            // A valid-but-late reply must not poison an otherwise healthy
            // Presence/Transform session merely because Update has not yet
            // run its own expiry pass this Editor frame.
            if (SourceChallenge.Expire(DateTime.UtcNow) &&
                response != null && SourceChallenge.IgnoreExpired(response.requestId))
                return;
            if (!SourceChallenge.Pending)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited WP6 source challenge on a healthy connection.", false);
                return;
            }
            if (!SameCurrentSourceChallenge())
            {
                SourceChallenge.RefuseStale();
                return;
            }
            if (!SourceChallenge.TryAcceptIssued(
                    response, DateTime.UtcNow, out var echo, out _))
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited or invalid WP6 source freshness nonce.", false);
                return;
            }
            SendMessage(echo, epoch, "WP6 one-time challenge echo (unverified)");
        }

        private static void HandleComponentSourceChallengeEchoed(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 8 * 1024 ||
                State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 source challenge result.", false);
                return;
            }
            var response = TeamForgeProtocol.Deserialize<ComponentSourceChallengeEchoResultMessage>(text);
            if (response != null && SourceChallenge.IgnoreExpired(response.requestId)) return;
            // A valid-but-late reply must not poison an otherwise healthy
            // Presence/Transform session merely because Update has not yet
            // run its own expiry pass this Editor frame.
            if (SourceChallenge.Expire(DateTime.UtcNow) &&
                response != null && SourceChallenge.IgnoreExpired(response.requestId))
                return;
            if (!SourceChallenge.Pending)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited WP6 source challenge on a healthy connection.", false);
                return;
            }
            if (!SameCurrentSourceChallenge())
            {
                SourceChallenge.RefuseStale();
                return;
            }
            if (!SourceChallenge.TryAcceptEchoed(response, DateTime.UtcNow, out _))
                HandleConnectionLoss(epoch, transport,
                    "Unsolicited or invalid WP6 challenge echo result.", false);
        }

        // Only a saved Scene GUID may be requested. The response is metadata
        // only; values are never deserialized into or applied to Unity Objects.
        public static bool RequestComponentRecoveryPreview(string sceneId, out string error)
        {
            if (State != TeamForgeConnectionState.Connected ||
                !ComponentRecoveryPreviewAvailable || _transport == null)
            {
                error = "The server and Test Lab must first negotiate read-only WP6 preview support.";
                return false;
            }
            if (string.IsNullOrEmpty(sceneId) || sceneId.Length != 32)
            {
                error = "Select a saved Scene with a 32-character Unity GUID.";
                return false;
            }
            foreach (var character in sceneId)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    error = "Scene GUID must use canonical lowercase hexadecimal.";
                    return false;
                }
            }
            if (!string.IsNullOrEmpty(_componentPreviewPendingRequestId))
            {
                error = "A WP6 preview request is already awaiting a response.";
                return false;
            }

            if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var projectPin, out error))
                return false;

            // A real opt-in WebSocket request must first pass the complete
            // local saved-file ↔ loaded Inspector check. This result is
            // local-only; the server still does NOT know the Scene bytes,
            // cannot trust a client-stated digest and grants no write.
            if (!TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    sceneId, out var localWitness, out error) ||
                !string.Equals(localWitness.SceneGuid, sceneId,
                    StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(error))
                    error = "Local WP6 saved Scene verification failed.";
                return false;
            }

            var requestId = Guid.NewGuid().ToString("N");
            var sameScene = _componentPreviewCachedFingerprint.Length == 64 &&
                _componentPreviewCachedProjectPin != null &&
                _componentPreviewCachedProjectPin.Same(projectPin) &&
                TeamForgeWp6PreviewSourceGate.CanReuseCachedPreview(
                    localWitness, _componentPreviewCachedSceneId,
                    _componentPreviewCachedSceneFileSha256,
                    _componentPreviewCachedMetaSha256);
            var request = new ComponentRecoveryPreviewRequestMessage
            {
                type = "component_recovery_preview_request",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                sceneId = sceneId,
                knownRevision = sameScene ? _componentPreviewCachedRevision : 0,
                knownFingerprint = sameScene ? _componentPreviewCachedFingerprint : string.Empty,
            };
            _componentPreviewPendingRequestId = requestId;
            _componentPreviewPendingSceneId = sceneId;
            _componentPreviewPendingKnownRevision = request.knownRevision;
            _componentPreviewPendingKnownFingerprint = request.knownFingerprint;
            _componentPreviewPendingSceneFileSha256 = localWitness.SceneFileSha256;
            _componentPreviewPendingMetaSha256 = localWitness.MetaSha256;
            _componentPreviewPendingProjectPin = projectPin;
            _componentPreviewPendingDeadlineUtc = DateTime.UtcNow.AddSeconds(15);
            ComponentRecoveryPreviewStatus =
                "REQUESTED — local saved Collider values verified; waiting for server. " +
                "Project Publisher authority and Editor apply are NOT verified.";
            SendMessage(request, _connectionEpoch, "WP6 read-only preview");
            error = string.Empty;
            return true;
        }

        private static bool IsMostRecentlyExpiredPreviewReply(
            ComponentRecoveryPreviewMetadataMessage response)
        {
            return response != null &&
                !string.IsNullOrEmpty(_componentPreviewExpiredRequestId) &&
                response.requestId == _componentPreviewExpiredRequestId &&
                response.type == "component_recovery_preview" &&
                response.protocolVersion == TeamForgeProtocol.Version &&
                response.sceneId == _componentPreviewExpiredSceneId &&
                response.serverRevision >= 0 &&
                (response.status == "local_preview_resnapshot" ||
                 (response.status == "local_preview_unchanged" &&
                  response.serverRevision == _componentPreviewExpiredKnownRevision &&
                  response.fingerprint == _componentPreviewExpiredKnownFingerprint)) &&
                IsCanonicalSha256(response.fingerprint);
        }

        private static void HandleComponentRecoveryPreview(
            int epoch, IRealtimeTransport transport, string text)
        {
            if (text == null || text.Length > 96 * 1024)
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or oversized WP6 recovery preview.", false);
                return;
            }

            var response = TeamForgeProtocol.Deserialize<ComponentRecoveryPreviewMetadataMessage>(text);
            // A late, valid reply from the most recently timed-out request must
            // never tear down an otherwise healthy Presence/Transform session.
            // Check this BEFORE the pending ID: another preview may be in flight.
            if (IsMostRecentlyExpiredPreviewReply(response)) return;
            if (!ComponentRecoveryPreviewAvailable ||
                State != TeamForgeConnectionState.Connected ||
                string.IsNullOrEmpty(_componentPreviewPendingRequestId))
            {
                HandleConnectionLoss(epoch, transport,
                    "Unexpected or unsolicited WP6 recovery preview.", false);
                return;
            }
            if (response == null ||
                response.requestId != _componentPreviewPendingRequestId ||
                response.sceneId != _componentPreviewPendingSceneId ||
                response.serverRevision < 0 ||
                (response.status != "local_preview_resnapshot" &&
                 response.status != "local_preview_unchanged") ||
                !IsCanonicalSha256(response.fingerprint) ||
                (response.status == "local_preview_unchanged" &&
                 (response.serverRevision != _componentPreviewPendingKnownRevision ||
                  response.fingerprint != _componentPreviewPendingKnownFingerprint)))
            {
                HandleConnectionLoss(epoch, transport,
                    "Invalid or uncorrelated WP6 recovery preview.", false);
                return;
            }

            // A validly correlated reply is still NOT evidence that the
            // *current* Editor Scene and Project Baseline equal the state
            // at request time. Recheck both before caching any server digest.
            // A local change should not disconnect healthy realtime peers.
            var currentProjectValid =
                TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(
                    out var currentProjectPin, out _) &&
                _componentPreviewPendingProjectPin != null &&
                _componentPreviewPendingProjectPin.Same(currentProjectPin);
            var currentSceneValid = currentProjectValid &&
                TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(
                    _componentPreviewPendingSceneId, out var currentScene, out _) &&
                currentScene.SceneFileSha256 == _componentPreviewPendingSceneFileSha256 &&
                currentScene.MetaSha256 == _componentPreviewPendingMetaSha256;
            if (!currentSceneValid)
            {
                RefuseStaleComponentPreview();
                return;
            }

            // The wire response may carry observedProperties, but their shape,
            // Unity owner and reconciliation contract are not yet established.
            // They are deliberately ignored, never trusted/applied or cached.
            _componentPreviewCachedSceneId = response.sceneId;
            _componentPreviewCachedRevision = response.serverRevision;
            _componentPreviewCachedFingerprint = response.fingerprint;
            _componentPreviewCachedSceneFileSha256 = _componentPreviewPendingSceneFileSha256;
            _componentPreviewCachedMetaSha256 = _componentPreviewPendingMetaSha256;
            _componentPreviewCachedProjectPin = currentProjectPin;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingDeadlineUtc = default;
            ComponentRecoveryPreviewStatus = response.status == "local_preview_unchanged"
                ? "UNCHANGED — digest/revision match; no Unity changes."
                : "OBSERVED — server returned a preview; Component values NOT applied to Unity.";
        }

        // A previously correlated server reply became stale because the
        // saved Scene/Inspector or registered Project Baseline changed
        // during flight. Discard the entire WP6 metadata cache without
        // touching the connection, transport, Unity objects or Undo.
        private static void RefuseStaleComponentPreview()
        {
            _componentPreviewPendingRequestId = string.Empty;
            _componentPreviewPendingSceneId = string.Empty;
            _componentPreviewPendingKnownRevision = 0;
            _componentPreviewPendingKnownFingerprint = string.Empty;
            _componentPreviewPendingSceneFileSha256 = string.Empty;
            _componentPreviewPendingMetaSha256 = string.Empty;
            _componentPreviewPendingProjectPin = null;
            _componentPreviewPendingDeadlineUtc = default;
            _componentPreviewCachedSceneId = string.Empty;
            _componentPreviewCachedRevision = 0;
            _componentPreviewCachedFingerprint = string.Empty;
            _componentPreviewCachedSceneFileSha256 = string.Empty;
            _componentPreviewCachedMetaSha256 = string.Empty;
            _componentPreviewCachedProjectPin = null;
            ComponentRecoveryPreviewStatus =
                "STALE — Scene or Project baseline changed while the preview was in flight. " +
                "Nothing was applied; request a fresh preview.";
            RaiseChanged();
        }

        private static bool IsCanonicalSha256(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
