using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EunSung.TeamForge
{
    // Narrow clipboard format: fixed-width hashes and one non-negative revision.
    // It is a peer observation, not a signature, credentials or release evidence.
    internal static class TeamForgeEditComparison
    {
        internal const int MaxCodeLength = 512;
        private const string Prefix = "TFEDIT1";

        internal sealed class Receipt
        {
            internal string Context, Connection, Hierarchy, Pose, Visual, Collider, CopyId;
            internal long Revision;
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

        internal static string Encode(Receipt receipt)
        {
            var observation = string.Join(".", receipt.CopyId == null ? Prefix : "TFEDIT2", receipt.Context, receipt.Connection,
                receipt.Revision.ToString(CultureInfo.InvariantCulture), receipt.Hierarchy, receipt.Pose, receipt.Visual, receipt.Collider);
            return receipt.CopyId == null ? observation : observation + "." + receipt.CopyId;
        }

        internal static bool TryDecode(string code, out Receipt receipt)
        {
            receipt = null;
            if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength) return false;
            var values = code.Trim().Split('.');
            var hasCopyId = values.Length == 9 && values[0] == "TFEDIT2";
            if ((!hasCopyId && (values.Length != 8 || values[0] != Prefix)) ||
                !long.TryParse(values[3], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision < 0 ||
                values[3] != revision.ToString(CultureInfo.InvariantCulture)) return false;
            for (var i = 1; i < values.Length; i++)
            {
                if (i == 3 || (i == 7 && values[i] == "-")) continue;
                if (values[i].Length != (i == 8 ? 32 : 64)) return false;
                foreach (var c in values[i])
                    if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            }
            receipt = new Receipt { Context = values[1], Connection = values[2], Revision = revision,
                Hierarchy = values[4], Pose = values[5], Visual = values[6], Collider = values[7], CopyId = hasCopyId ? values[8] : null };
            return true;
        }

        internal static string Compare(Receipt local, Receipt other, Func<string, bool> isRemoteMember)
        {
            if (other.Connection == local.Connection || !isRemoteMember(other.Connection))
                return "NOT COMPARABLE — use a code from a different Editor currently in this session.";
            if (other.Context != local.Context)
                return "NOT COMPARABLE — check the candidate label, Unity/package version, session, Scene and selected object.";
            if (other.Revision != local.Revision)
                return "NOT COMPARABLE — shared revision changed. Wait for the edit to settle and copy a fresh code.";
            var differences = new StringBuilder();
            if (local.Hierarchy != other.Hierarchy) differences.Append(" Hierarchy;");
            if (local.Pose != other.Pose) differences.Append(" Transform;");
            if (local.Visual != other.Visual) differences.Append(" renderer/mesh presence;");
            var colliderObserved = local.Collider != "-" && other.Collider != "-";
            if (colliderObserved && local.Collider != other.Collider) differences.Append(" primitive Collider;");
            if (!colliderObserved && local.Collider != other.Collider) differences.Append(" Collider coverage;");
            return (differences.Length == 0 ? "MATCH — selected live observation only." : "DIFFERENT —" + differences) +
                (colliderObserved ? "" : " Collider configuration not covered.");
        }
    }
}
