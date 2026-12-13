using System;
using System.Text;
using static EunSung.TeamForge.TeamForgeEditComparison;

namespace EunSung.TeamForge
{
    // One in-memory checklist for one exact candidate/Scene/selection. No
    // Scene/Launcher actions are performed by this state machine.
    internal sealed class TeamForgeEditComparisonBatch
    {
        internal enum Checkpoint { BeforeEdit, AfterEdit, SavedAndReopened, Reconnected }

        private sealed class Row
        {
            public string Context, LocalConnection, RemoteConnection, PeerCopyId, Hierarchy, Pose, Visual, Collider;
            public long Revision;
        }

        private static readonly string[] Labels =
            { "Before edit", "After edit", "After local save/reopen", "After local reconnect" };

        internal bool Complete => _count == _rows.Length;
        internal Checkpoint Next => (Checkpoint)_count;
        internal string NextLabel => Complete ? string.Empty : Labels[_count];

        private readonly Row[] _rows = new Row[4];
        private string _case;
        private int _count;

        internal bool TryRecord(Checkpoint checkpoint, string caseFingerprint, Receipt local, Receipt peer,
            Func<string, bool> isCurrentPeer, bool observedCleanSceneReopen, out string message)
        {
            if (string.IsNullOrEmpty(caseFingerprint) || (int)checkpoint != _count || _count >= _rows.Length ||
                (_count != 0 && !string.Equals(_case, caseFingerprint, StringComparison.Ordinal)))
            {
                message = "Use the same candidate and selection, and capture the next step in order.";
                return false;
            }
            if (local == null || peer == null || local.SelectionSize != 1 || peer.SelectionSize != 1 || isCurrentPeer == null)
            {
                message = "Both current Editor observations are required.";
                return false;
            }
            if (local.Connection == peer.Connection || !isCurrentPeer(peer.Connection) ||
                local.Context != peer.Context || local.Revision != peer.Revision || !SameObservation(local, peer))
            {
                message = Compare(local, peer, isCurrentPeer);
                return false;
            }
            if (string.IsNullOrEmpty(peer.CopyId))
            {
                message = "Copy a new code from a Test Lab Editor that supports batch observations.";
                return false;
            }
            for (var i = 0; i < _count; i++)
            {
                if (_rows[i].PeerCopyId != peer.CopyId) continue;
                message = "This code was already recorded. Copy a new observation from the other Editor.";
                return false;
            }
            if (checkpoint == Checkpoint.AfterEdit)
            {
                var before = _rows[(int)Checkpoint.BeforeEdit];
                if (local.Context != before.Context || local.Connection != before.LocalConnection ||
                    peer.Connection != before.RemoteConnection || local.Revision <= before.Revision ||
                    !HasObservedChange(local, before))
                {
                    message = "No changed value on this selection was confirmed at a newer revision.";
                    return false;
                }
            }
            if (checkpoint == Checkpoint.SavedAndReopened)
            {
                var after = _rows[(int)Checkpoint.AfterEdit];
                if (!observedCleanSceneReopen || local.Context != after.Context ||
                    local.Connection != after.LocalConnection || peer.Connection != after.RemoteConnection ||
                    local.Revision < after.Revision || !SameObservation(local, after))
                {
                    message = "Reopen the clean Scene on this Editor and compare the same edited state.";
                    return false;
                }
            }
            if (checkpoint == Checkpoint.Reconnected)
            {
                var saved = _rows[(int)Checkpoint.SavedAndReopened];
                if (local.Connection == saved.LocalConnection || local.Connection == saved.RemoteConnection ||
                    peer.Connection != saved.RemoteConnection || local.Context != saved.Context ||
                    local.Revision < saved.Revision || !SameObservation(local, saved))
                {
                    message = "Reconnect this Editor and compare the same edited state with the other Editor.";
                    return false;
                }
            }
            _case = caseFingerprint;
            _rows[_count++] = new Row
            {
                Context = local.Context, LocalConnection = local.Connection, RemoteConnection = peer.Connection, PeerCopyId = peer.CopyId,
                Hierarchy = local.Hierarchy, Pose = local.Pose, Visual = local.Visual, Collider = local.Collider,
                Revision = local.Revision,
            };
            message = "Observation recorded.";
            return true;
        }

        private static bool SameObservation(Receipt a, Receipt b) =>
            a.Hierarchy == b.Hierarchy && a.Pose == b.Pose && a.Visual == b.Visual && a.Collider == b.Collider;
        private static bool SameObservation(Receipt a, Row b) =>
            a.Hierarchy == b.Hierarchy && a.Pose == b.Pose && a.Visual == b.Visual && a.Collider == b.Collider;
        private static bool HasObservedChange(Receipt a, Row b) =>
            a.Hierarchy != b.Hierarchy || a.Pose != b.Pose || a.Visual != b.Visual ||
            (a.Collider != "-" && b.Collider != "-" && a.Collider != b.Collider);

        internal string Summary()
        {
            var text = new StringBuilder("Selected edit comparison — observations only\n");
            for (var i = 0; i < Labels.Length; i++)
            {
                text.Append(Labels[i]).Append(": ").Append(i < _count ? "MATCH OBSERVED" : "NOT RUN");
                if (i < _count && _rows[i].Collider == "-") text.Append(" (Collider configuration not covered)");
                text.Append('\n');
            }
            return text.Append("This is not signed or full release verification.").ToString();
        }
    }
}
