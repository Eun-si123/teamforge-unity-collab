using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace EunSung.TeamForge
{
    // Narrow clipboard format: fixed-width hashes and one non-negative revision.
    // It is a peer observation, not a signature, credentials or release evidence.
    internal static class TeamForgeEditComparison
    {
        internal const int MaxCodeLength = 512;
        internal const int MaxSelection = 16;
        private const string Prefix = "TFEDIT1";

        // Connection IDs are opaque. A digest of a missing ID would still
        // look different from every earlier connection.
        internal static bool UsableConnection(string id) =>
            !string.IsNullOrWhiteSpace(id) && id.Length <= 128 && !id.Any(char.IsControl);

        internal sealed class DisplayStamp
        {
            private readonly string _connection;
            private readonly string _epoch;
            private readonly long _revision;
            private readonly string _peerUserId;
            private readonly string _peerConnection;
            private readonly string[] _selectedScenes;
            private readonly string _catalogScene;

            internal DisplayStamp(string connection, string epoch, long revision, string peerUserId, string peerConnection,
                string[] selectedScenes = null, string readyCatalogScene = null)
            {
                _connection = connection;
                _epoch = epoch;
                _revision = revision;
                _peerUserId = peerUserId;
                _peerConnection = peerConnection;
                _selectedScenes = selectedScenes;
                _catalogScene = ForSelection(readyCatalogScene);
            }

            // Only one Scene has a live Collider catalog, even for a multi-Scene selection.
            private string ForSelection(string scene) => !string.IsNullOrEmpty(scene) && _selectedScenes != null &&
                Array.IndexOf(_selectedScenes, scene) >= 0 ? scene : null;

            internal bool HasSameCatalog(string readyCatalogScene) => _catalogScene == ForSelection(readyCatalogScene);

            internal bool IsCurrent(bool ready, string connection, string epoch, long revision, Func<string, string, bool> isCurrentPeer) =>
                ready && connection == _connection && epoch == _epoch && revision == _revision &&
                (_peerUserId == null || (isCurrentPeer != null && isCurrentPeer(_peerUserId, _peerConnection)));
        }

        internal sealed class Receipt
        {
            internal string Context, Connection, Hierarchy, Pose, Visual, Collider, CopyId;
            internal long Revision;
            internal int SelectionSize = 1;
            internal bool PartialCollider;
            // Local-only coverage. The visual digest binds coverage per selected object.
            internal bool UnverifiedMesh;
        }

        internal static string Fingerprint(params string[] values)
        {
            var input = new StringBuilder();
            foreach (var value in values)
            {
                var part = value ?? string.Empty;
                input.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
            }
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(input.ToString()))).Replace("-", "").ToLowerInvariant();
        }

        internal static bool TryCombine(Receipt[] observations, out Receipt receipt)
        {
            receipt = null;
            if (observations == null || observations.Length < 2 || observations.Length > MaxSelection ||
                observations.Any(item => item == null || item.SelectionSize != 1))
                return false;
            var ordered = observations.OrderBy(item => item.Context, StringComparer.Ordinal).ToArray();
            var first = ordered[0];
            if (ordered.Any(item => item.Connection != first.Connection || item.Revision != first.Revision) ||
                ordered.Select(item => item.Context).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
                return false;
            receipt = new Receipt
            {
                Context = Fingerprint("selection", Fingerprint(ordered.Select(item => item.Context).ToArray())),
                Connection = first.Connection,
                Revision = first.Revision,
                SelectionSize = ordered.Length,
                PartialCollider = ordered.Any(item => item.Collider == "-"),
                UnverifiedMesh = ordered.Any(item => item.UnverifiedMesh),
                Hierarchy = Fingerprint(ordered.Select(item => item.Hierarchy).ToArray()),
                Pose = Fingerprint(ordered.Select(item => item.Pose).ToArray()),
                Visual = Fingerprint(ordered.Select(item => item.Visual).ToArray()),
                Collider = Fingerprint(ordered.Select(item => item.Collider).ToArray()),
            };
            return true;
        }

        internal static string Encode(Receipt receipt)
        {
            var multiple = receipt.SelectionSize > 1;
            var kind = multiple ? "TFEDIT3" : receipt.CopyId == null ? Prefix : "TFEDIT2";
            var observation = string.Join(".", kind, receipt.Context, receipt.Connection,
                receipt.Revision.ToString(CultureInfo.InvariantCulture), receipt.Hierarchy, receipt.Pose, receipt.Visual, receipt.Collider);
            if (multiple)
                return observation + "." + receipt.CopyId + "." + receipt.SelectionSize.ToString(CultureInfo.InvariantCulture) +
                    "." + (receipt.PartialCollider ? "1" : "0");
            return receipt.CopyId == null ? observation : observation + "." + receipt.CopyId;
        }

        internal static bool TryDecode(string code, out Receipt receipt)
        {
            receipt = null;
            if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength) return false;
            var values = code.Trim().Split('.');
            var multiple = values.Length == 11 && values[0] == "TFEDIT3";
            var hasCopyId = multiple || (values.Length == 9 && values[0] == "TFEDIT2");
            var selectionSize = 1;
            if (multiple && (!int.TryParse(values[9], NumberStyles.None, CultureInfo.InvariantCulture, out selectionSize) ||
                selectionSize < 2 || selectionSize > MaxSelection || values[9] != selectionSize.ToString(CultureInfo.InvariantCulture) ||
                (values[10] != "1" && values[10] != "0") || values[7] == "-")) return false;
            if ((!hasCopyId && (values.Length != 8 || values[0] != Prefix)) ||
                !long.TryParse(values[3], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision < 0 ||
                values[3] != revision.ToString(CultureInfo.InvariantCulture)) return false;
            for (var i = 1; i < (hasCopyId ? 9 : 8); i++)
            {
                if (i == 3 || (i == 7 && values[i] == "-")) continue;
                if (values[i].Length != (i == 8 ? 32 : 64)) return false;
                foreach (var c in values[i])
                    if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            }
            receipt = new Receipt { Context = values[1], Connection = values[2], Revision = revision,
                Hierarchy = values[4], Pose = values[5], Visual = values[6], Collider = values[7], CopyId = hasCopyId ? values[8] : null,
                SelectionSize = selectionSize, PartialCollider = multiple && values[10] == "1" };
            return true;
        }

        internal enum Outcome { NotComparable, Different, Match }

        internal static string Compare(Receipt local, Receipt other, Func<string, bool> isRemoteMember) =>
            Compare(local, other, isRemoteMember, out _);

        internal static string Compare(Receipt local, Receipt other, Func<string, bool> isRemoteMember, out Outcome outcome)
        {
            outcome = Outcome.NotComparable;
            if (other.Connection == local.Connection || !isRemoteMember(other.Connection))
                return "NOT COMPARABLE — use a code from a different Editor currently in this session.";
            if (other.Context != local.Context || other.SelectionSize != local.SelectionSize)
                return "NOT COMPARABLE — check the candidate label, Unity/package and Test Lab versions, session, Scene and selected object(s).";
            if (other.Revision != local.Revision)
                return "NOT COMPARABLE — shared revision changed. Wait for the edit to settle and copy a fresh code.";
            var differences = new StringBuilder();
            if (local.Hierarchy != other.Hierarchy) differences.Append(" Hierarchy;");
            if (local.Pose != other.Pose) differences.Append(" Transform;");
            if (local.Visual != other.Visual) differences.Append(" renderer/mesh presence, built-in shape or coverage;");
            var colliderObserved = local.Collider != "-" && other.Collider != "-";
            if (local.PartialCollider != other.PartialCollider) differences.Append(" Collider coverage;");
            else if (colliderObserved && local.Collider != other.Collider) differences.Append(
                local.PartialCollider || other.PartialCollider ? " primitive Collider values or coverage;" : " primitive Collider;");
            if (!colliderObserved && local.Collider != other.Collider) differences.Append(" Collider coverage;");
            var scope = local.SelectionSize == 1 ? string.Empty : " (" + local.SelectionSize.ToString(CultureInfo.InvariantCulture) + " objects)";
            var coverage = !colliderObserved ? " Collider configuration not covered." :
                local.PartialCollider || other.PartialCollider ? " Some Collider configurations are not covered." : string.Empty;
            if (local.UnverifiedMesh || other.UnverifiedMesh) coverage += " Mesh identity not covered for some objects.";
            outcome = differences.Length == 0 ? Outcome.Match : Outcome.Different;
            return (outcome == Outcome.Match ? "MATCH — selected live observation only" + scope + "." : "DIFFERENT —" + differences + scope) + coverage;
        }
    }
}
