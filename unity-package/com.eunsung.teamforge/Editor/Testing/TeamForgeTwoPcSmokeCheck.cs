using System;
using System.Collections.Generic;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Non-destructive, in-Editor checks. These do NOT assert physical machine identity,
    // actual Transform/Lock mutations, signed Launcher handoff, or file transfer.
    public sealed class TeamForgeTwoPcSmokeResult
    {
        public bool Passed;
        public string Code;
        public string Detail;
        public int RemoteMembers;
        public double? RoundTripMilliseconds;
    }

    // A read-only LOCAL Inspector probe. It intentionally does not classify a primitive by
    // name, compare two Editors, or imply any Component/asset synchronization.
    public sealed class TeamForgeSelectedVisualResult
    {
        public bool HasSelection;
        public bool MeshFilterPresent;
        public bool MeshAssigned;
        public bool MeshRendererPresent;
        public bool RendererEnabled;
        public bool ColliderPresent;
        public string Detail;
    }

    public static class TeamForgeSelectedVisualCheck
    {
        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

        public static TeamForgeSelectedVisualResult Capture(GameObject selected)
        {
            if (selected == null || !selected.scene.IsValid() || !selected.scene.isLoaded)
            {
                return new TeamForgeSelectedVisualResult
                {
                    Detail = T("NOT RUN — select a loaded Scene GameObject (not a Project asset).",
                        "NOT RUN — 열린 Scene에 있는 오브젝트를 선택하세요. Project의 파일은 안 돼요.")
                };
            }

            var filter = selected.GetComponent<MeshFilter>();
            var renderer = selected.GetComponent<MeshRenderer>();
            var collider = selected.GetComponent<Collider>();
            var result = new TeamForgeSelectedVisualResult
            {
                HasSelection = true,
                MeshFilterPresent = filter != null,
                MeshAssigned = filter != null && filter.sharedMesh != null,
                MeshRendererPresent = renderer != null,
                RendererEnabled = renderer != null && renderer.enabled,
                ColliderPresent = collider != null,
            };
            result.Detail =
                T("LOCAL selection — MeshFilter: ", "이 PC에서 선택한 것 — MeshFilter: ") + (result.MeshFilterPresent ? "present" : "missing") +
                "; mesh assigned: " + (result.MeshAssigned ? "yes" : "no") +
                "; MeshRenderer: " + (result.MeshRendererPresent ? "present" : "missing") +
                "; renderer enabled: " + (result.RendererEnabled ? "yes" : "no") +
                "; Collider: " + (result.ColliderPresent ? "present" : "missing") +
                T(". Inspect the same object on both PCs. This is NOT a remote comparison or proof of material/Component synchronization.",
                    ". 두 PC에서 같은 오브젝트를 살펴보세요. 다른 PC와 비교한 결과는 아니에요.");
            return result;
        }
    }

    public static class TeamForgeTwoPcSmokeCheck
    {
        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

        public static TeamForgeTwoPcSmokeResult Capture()
        {
            // Compatibility snapshot for callers inspecting the last measurement.
            // Interactive checks use the request-specific overload below.
            return CaptureWithRoundTrip(TeamForgeConnectionService.LastRoundTripMilliseconds, out _);
        }

        internal static TeamForgeTwoPcSmokeResult Capture(TeamForgeConnectionService.PingProbe probe) =>
            Capture(probe, out _);

        internal static TeamForgeTwoPcSmokeResult Capture(TeamForgeConnectionService.PingProbe probe, out List<PresenceRecord> peers) =>
            CaptureWithRoundTrip(probe != null && probe.IsCurrent ? probe.RoundTripMilliseconds : null, out peers);

        private static TeamForgeTwoPcSmokeResult CaptureWithRoundTrip(double? roundTripMilliseconds, out List<PresenceRecord> peers)
        {
            var state = TeamForgeConnectionService.State;
            peers = TeamForgePresenceService.RemoteMembers();
            var settings = TeamForgeConnectionService.Settings;
            return Evaluate(
                state == TeamForgeConnectionState.Connected,
                TeamForgeConnectionService.PresenceAvailable,
                TeamForgeConnectionService.TransformSyncAvailable,
                TeamForgeConnectionService.HierarchySyncAvailable,
                TeamForgeHierarchySyncService.SnapshotReady,
                roundTripMilliseconds,
                peers.Count,
                !string.IsNullOrWhiteSpace(TeamForgeConnectionService.ConnectionId) &&
                !string.IsNullOrWhiteSpace(settings.ProjectId) &&
                !string.IsNullOrWhiteSpace(settings.SessionId));
        }

        public static TeamForgeTwoPcSmokeResult Evaluate(
            bool connected,
            bool presence,
            bool transform,
            bool hierarchy,
            bool hierarchySnapshot,
            double? roundTripMilliseconds,
            int remoteMembers,
            bool identityPresent)
        {
            var result = new TeamForgeTwoPcSmokeResult
            {
                Passed = false,
                Code = "not_connected",
                Detail = T("Connect both Unity Editors to the same verified TeamForge session first.",
                    "먼저 두 Unity Editor를 같은 TeamForge 세션에 연결하세요."),
                RemoteMembers = Math.Max(0, remoteMembers),
                RoundTripMilliseconds = roundTripMilliseconds,
            };
            if (!connected) return result;
            if (!identityPresent)
            {
                result.Code = "connection_identity_missing";
                result.Detail = T("Connection/session identity is incomplete.",
                    "연결이나 세션 정보가 다 오지 않았어요.");
                return result;
            }
            if (!presence || !transform || !hierarchy)
            {
                result.Code = "collaboration_capability_missing";
                result.Detail = T("Server handshake did not negotiate all collaboration features.",
                    "이 서버에서는 협업 기능이 모두 켜지지 않았어요.");
                return result;
            }
            if (!hierarchySnapshot)
            {
                result.Code = "hierarchy_snapshot_missing";
                result.Detail = T("The authoritative Hierarchy snapshot has not arrived.",
                    "서버의 Hierarchy가 아직 오지 않았어요.");
                return result;
            }
            if (!roundTripMilliseconds.HasValue ||
                double.IsNaN(roundTripMilliseconds.Value) ||
                double.IsInfinity(roundTripMilliseconds.Value) ||
                roundTripMilliseconds.Value < 0)
            {
                result.Code = "roundtrip_missing";
                result.Detail = T("Waiting for an actual server Ping/Pong round trip.",
                    "서버의 응답을 기다리고 있어요.");
                return result;
            }
            if (remoteMembers < 1)
            {
                result.Code = "remote_peer_missing";
                result.Detail = T("Waiting for a different TeamForge user to appear in Presence.",
                    "다른 사람이 접속하기를 기다리고 있어요.");
                return result;
            }

            result.Passed = true;
            result.Code = "smoke_passed";
            result.Detail = T("Connection, negotiated capabilities, server Ping/Pong, Hierarchy snapshot and remote Presence verified. This is NOT full two-PC Transform/Lock or Launcher E2E proof.",
                    "연결, 협업 기능, 서버 응답, Hierarchy, 다른 접속자를 확인했어요. 오브젝트가 실제로 같이 움직이는지와 Launcher는 확인하지 않았어요.");
            return result;
        }
    }
}
