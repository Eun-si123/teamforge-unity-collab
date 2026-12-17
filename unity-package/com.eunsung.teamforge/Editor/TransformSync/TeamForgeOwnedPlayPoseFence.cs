using System;

namespace EunSung.TeamForge
{
    // This is a one-shot local witness, not authority. Only a verified retained
    // Host reattach can supply the route and runtime bindings. Structural
    // snapshot checks and the no-write/protected-conflict gate remain callers'
    // responsibilities.
    internal sealed class TeamForgeOwnedPlayPoseFence
    {
        private readonly string _runtime, _route, _scene, _object, _parent, _connectionId;
        private readonly long _connectionEpoch;
        private readonly float[] _pose;
        private bool _consumed;

        private TeamForgeOwnedPlayPoseFence(
            string runtime, string route, string scene, string objectId, string parent,
            string connectionId, long connectionEpoch, float[] pose)
        {
            _runtime = runtime; _route = route; _scene = scene; _object = objectId;
            _parent = parent; _connectionId = connectionId; _connectionEpoch = connectionEpoch;
            _pose = (float[])pose.Clone();
        }

        internal static bool TryCapture(string runtime, string route, string scene, string objectId,
            string parent, string connectionId, long connectionEpoch, float[] pose, out TeamForgeOwnedPlayPoseFence result)
        {
            result = null;
            if (!Text(runtime, 512) || !Text(route, 1024) || !Text(scene, 128) ||
                !Text(objectId, 512) || parent == null || (parent.Length > 0 && !Text(parent, 512)) ||
                !Text(connectionId, 128) || connectionEpoch < 1 || !FinitePose(pose))
                return false;
            result = new TeamForgeOwnedPlayPoseFence(runtime, route, scene, objectId, parent, connectionId, connectionEpoch, pose);
            return true;
        }

        internal bool MatchesObject(string sceneId, string objectId) =>
            !_consumed && _scene == sceneId && _object == objectId;

        // The underlying capture owns the original source socket binding.
        // The reattach path must independently supply the verified runtime,
        // immutable route, and the acknowledged new Edit socket identity.
        internal bool TryConsumeVerifiedReturn(string runtime, string route, string sceneId, string objectId,
            string parent, string newConnectionId, float[] pose) =>
            TryConsume(runtime, route, sceneId, objectId, parent, _connectionId, _connectionEpoch,
                newConnectionId, true, pose);

        internal bool TryConsume(string runtime, string route, string scene, string objectId, string parent,
            string originalConnectionId, long originalConnectionEpoch, string newConnectionId,
            bool verifiedOwnedEditReattach, float[] pose)
        {
            if (_consumed) return false;
            _consumed = true;
            if (!verifiedOwnedEditReattach || originalConnectionEpoch != _connectionEpoch || originalConnectionId != _connectionId ||
                !Text(newConnectionId, 128) || newConnectionId == _connectionId ||
                _runtime != runtime || _route != route || _scene != scene || _object != objectId ||
                _parent != parent || !FinitePose(pose))
                return false;
            for (var index = 0; index < _pose.Length; index++)
                if (_pose[index] != pose[index]) return false;
            return true;
        }

        // Store only the local witness across Unity's domain reload, never a
        // lease, a credential, or authorization to publish. Malformed or
        // oversized session data fails closed before a pose can be used.
        private const int MaxSessionText = 8192;
        internal string ToSessionText()
        {
            if (_consumed) return string.Empty;
            var fields = new[]
            {
                "1", _runtime, _route, _scene, _object, _parent, _connectionId,
                _connectionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            var builder = new System.Text.StringBuilder(string.Join("\n", fields));
            foreach (var value in _pose)
                builder.Append('\n').Append(BitConverter.SingleToInt32Bits(value).ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
            return builder.Length <= MaxSessionText ? builder.ToString() : string.Empty;
        }

        internal static bool TryReadAndEraseSessionText(Func<string> read, Action erase, out TeamForgeOwnedPlayPoseFence result)
        {
            result = null;
            string value;
            try { value = read(); }
            finally { erase(); }
            if (string.IsNullOrEmpty(value) || value.Length > MaxSessionText) return false;
            var fields = value.Split('\n');
            if (fields.Length != 18 || fields[0] != "1" ||
                !long.TryParse(fields[7], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var epoch))
                return false;
            var pose = new float[10];
            for (var index = 0; index < pose.Length; index++)
            {
                var encoded = fields[8 + index];
                if (encoded.Length != 8 || !int.TryParse(encoded,
                    System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var bits))
                    return false;
                pose[index] = BitConverter.Int32BitsToSingle(bits);
            }

            return TryCapture(fields[1], fields[2], fields[3], fields[4], fields[5], fields[6], epoch, pose, out result);
        }

        // A cancelled Enter Play has no EnteredPlayMode edge; a plain script
        // reload must not mint a fresh permit. Keep stage and witness together
        // in one slot so a stage cannot outlive its own witness.
        internal const string BeforePlayPrefix = "before-play:";
        internal const string InPlayPrefix = "in-play:";

        internal static string EnteredPlaySessionText(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxSessionText + BeforePlayPrefix.Length)
                return string.Empty;
            if (value.StartsWith(InPlayPrefix, StringComparison.Ordinal)) return value;
            return value.StartsWith(BeforePlayPrefix, StringComparison.Ordinal)
                ? InPlayPrefix + value.Substring(BeforePlayPrefix.Length) : string.Empty;
        }

        internal static bool TryReadAndEraseAfterPlay(Func<string> read, Action erase, out TeamForgeOwnedPlayPoseFence result) =>
            TryReadAndEraseSessionText(() =>
            {
                var value = read();
                return value != null && value.Length <= MaxSessionText + InPlayPrefix.Length &&
                    value.StartsWith(InPlayPrefix, StringComparison.Ordinal)
                    ? value.Substring(InPlayPrefix.Length) : string.Empty;
            }, erase, out result);

        private static bool Text(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length > max || value.Trim() != value) return false;
            foreach (var character in value)
                if (char.IsControl(character)) return false;
            return true;
        }

        private static bool FinitePose(float[] pose)
        {
            // position XYZ, rotation XYZW, scale XYZ. RectTransform is out of scope.
            if (pose == null || pose.Length != 10) return false;
            foreach (var value in pose)
                if (float.IsNaN(value) || float.IsInfinity(value)) return false;
            var rotationSquared = (double)pose[3] * pose[3] + (double)pose[4] * pose[4] +
                (double)pose[5] * pose[5] + (double)pose[6] * pose[6];
            return rotationSquared >= 0.000001d && rotationSquared <= 4d;
        }
    }
}
