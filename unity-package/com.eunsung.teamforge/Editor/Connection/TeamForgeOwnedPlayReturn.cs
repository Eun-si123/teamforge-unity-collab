using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;

namespace EunSung.TeamForge
{
    // The slot is local to this Editor process. It cannot start a connection
    // or publish. An already verified retained socket consumes it once.
    internal static class TeamForgeOwnedPlayReturn
    {
        private const string SessionKey = "TeamForge.OwnedPlayReturn.v1";
        private static string _verifiedRuntime, _verifiedRoute;
        private static int _attemptEpoch;
        private static (TeamForgeOwnedPlayPoseFence fence, string runtime, string route, string socket) _firstHierarchy;

        internal static (string runtime, string route) Bind(int pid, long started, string workspace,
            string project, string session, string realtimePath)
        {
            if (pid <= 0 || started <= 0 || string.IsNullOrEmpty(workspace) ||
                string.IsNullOrEmpty(project) || string.IsNullOrEmpty(session) || string.IsNullOrEmpty(realtimePath))
                return (null, null);
            static string Hash(params string[] parts)
            {
                var framed = new StringBuilder();
                foreach (var part in parts) framed.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
                using var digest = SHA256.Create();
                return Convert.ToBase64String(digest.ComputeHash(Encoding.UTF8.GetBytes(framed.ToString())));
            }
            return (Hash(pid.ToString(CultureInfo.InvariantCulture), started.ToString(CultureInfo.InvariantCulture), workspace),
                Hash(project, session, realtimePath));
        }

        internal static void OnPlayStateChanged(PlayModeStateChange state, string connectionId, int epoch)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                Clear();
                if (!TeamForgeHostFlow.TryBindOwnedPlayReturn(out var runtime, out var route) ||
                    !TeamForgeHierarchySyncService.TryCaptureOwnedPlayRootPose(runtime, route, connectionId, epoch, out var fence))
                    return;
                var text = fence.ToSessionText();
                if (text.Length != 0) SessionState.SetString(SessionKey, TeamForgeOwnedPlayPoseFence.BeforePlayPrefix + text);
            }
            else if (state == PlayModeStateChange.EnteredPlayMode)
            {
                var marked = TeamForgeOwnedPlayPoseFence.EnteredPlaySessionText(SessionState.GetString(SessionKey, string.Empty));
                if (marked.Length != 0) SessionState.SetString(SessionKey, marked);
                else SessionState.EraseString(SessionKey);
            }
        }

        internal static void VerifiedReattach(string runtime, string route)
        {
            _firstHierarchy = default;
            _verifiedRuntime = runtime;
            _verifiedRoute = route;
            _attemptEpoch = 0;
        }

        internal static void StartSocket(int epoch)
        {
            _firstHierarchy = default;
            if (_attemptEpoch != 0) Clear();
            if (_verifiedRuntime != null && _verifiedRoute != null) _attemptEpoch = epoch;
        }

        internal static bool TakeEditWitness(int epoch, out TeamForgeOwnedPlayPoseFence witness,
            out string runtime, out string route)
        {
            witness = null;
            runtime = _verifiedRuntime;
            route = _verifiedRoute;
            var eligible = epoch > 0 && epoch == _attemptEpoch && runtime != null && route != null &&
                !EditorApplication.isPlayingOrWillChangePlaymode;
            _verifiedRuntime = _verifiedRoute = null;
            _attemptEpoch = 0;
            if (!eligible)
            {
                // The normal successful Hello has no permission to use stale
                // Play data from a previously cancelled transition.
                SessionState.EraseString(SessionKey);
                return false;
            }
            return TeamForgeOwnedPlayPoseFence.TryReadAndEraseAfterPlay(
                () => SessionState.GetString(SessionKey, string.Empty), () => SessionState.EraseString(SessionKey), out witness);
        }

        internal static void ObserveHello(int epoch, string connectionId)
        {
            _firstHierarchy = default;
            if (TakeEditWitness(epoch, out var fence, out var runtime, out var route))
                _firstHierarchy = (fence, runtime, route, connectionId);
        }

        internal static (TeamForgeOwnedPlayPoseFence fence, string runtime, string route) TakeForFirstHierarchy(string connectionId)
        {
            var value = _firstHierarchy;
            _firstHierarchy = default;
            return !string.IsNullOrEmpty(connectionId) && value.socket == connectionId
                ? (value.fence, value.runtime, value.route) : default;
        }

        internal static void Clear()
        {
            _firstHierarchy = default;
            _verifiedRuntime = _verifiedRoute = null;
            _attemptEpoch = 0;
            SessionState.EraseString(SessionKey);
        }
    }
}
