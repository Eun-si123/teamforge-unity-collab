using System;
using System.Collections.Generic;
using System.Text;
using static EunSung.TeamForge.TeamForgeEditComparison;

namespace EunSung.TeamForge
{
    // Window-local sequence for save/open events on the selected Scene.
    // Opening again without a fresh save is not new evidence.
    internal sealed class TeamForgeEditComparisonReopenEvidence
    {
        private long _sequence;
        private bool _saved;
        internal long Current { get; private set; }

        internal void Saved()
        {
            _saved = true;
            Current = 0;
        }

        internal void Opened(bool clean)
        {
            Current = _saved && clean ? ++_sequence : 0;
            _saved = false;
        }

        internal void Invalidate()
        {
            _saved = false;
            Current = 0;
        }
    }

    // One in-memory checklist for one exact candidate/Scene/selection. No
    // Scene/Launcher actions are performed by this state machine.
    internal sealed class TeamForgeEditComparisonBatch
    {
        internal enum Checkpoint { BeforeEdit, AfterEdit, SavedAndReopened, Reconnected }

        [Flags]
        private enum EditGroups { None = 0, Hierarchy = 1, Transform = 2, Collider = 4 }

        private sealed class Row
        {
            public string Context, LocalConnection, RemoteConnection, Hierarchy, Pose, Visual, Collider;
            public string LastDifference;
            public bool PartialCollider, UnverifiedMesh;
            public long Revision;
        }

        private static readonly string[] Labels =
            { "Before edit", "After edit", "After local save/reopen", "After local reconnect" };

        internal string CandidateKey { get; private set; }

        internal bool HasObservations => _consumed.Count > 0;
        internal bool Complete => _count == _rows.Length;
        internal Checkpoint Next => (Checkpoint)_count;
        internal string NextLabel => Complete ? string.Empty : Labels[_count];

        private readonly Row[] _rows = new Row[4];
        // Only consumed codes count, never invalid input or missing prerequisites.
        private readonly HashSet<string> _consumed = new HashSet<string>(StringComparer.Ordinal);
        private string _case;
        private int _count;
        private int _selectionSize;
        private EditGroups _observedEdit;
        private long _rejectedReopenEvidence;
        private HashSet<string> _rejectedReconnects;

        internal bool TryRecord(Checkpoint checkpoint, string caseFingerprint, Receipt local, Receipt peer,
            Func<string, bool> isCurrentPeer, long cleanSceneReopenEvidence, out string message, string candidateKey)
        {
            if (!TeamForgeEditComparisonReport.IsCandidateKey(candidateKey) ||
                string.IsNullOrEmpty(caseFingerprint) || (int)checkpoint != _count || _count >= _rows.Length ||
                (_case != null && (!string.Equals(_case, caseFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(CandidateKey, candidateKey, StringComparison.Ordinal))))
            {
                message = "Use the same candidate and selection, and capture the next step in order, or reset the batch.";
                return false;
            }
            if (local == null || peer == null || !UsableConnection(local.Connection) || !UsableConnection(peer.Connection) ||
                local.SelectionSize < 1 || local.SelectionSize > MaxSelection || peer.SelectionSize != local.SelectionSize || isCurrentPeer == null)
            {
                message = "Both current Editor observations are required.";
                return false;
            }
            message = Compare(local, peer, isCurrentPeer, out var outcome);
            if (outcome == Outcome.NotComparable) return false;
            if (string.IsNullOrEmpty(peer.CopyId))
            {
                message = "Copy a new code from a Test Lab Editor that supports batch observations.";
                return false;
            }
            if (_consumed.Contains(peer.CopyId))
            {
                message = "This code was already recorded. Copy a new observation from the other Editor.";
                return false;
            }

            // A mismatch can be recorded only for the actual checkpoint. A
            // missing save, stale revision or unrelated peer is not a difference.
            var previous = _count == 0 ? null : _rows[_count - 1];
            var pin = _rows[_count] ?? previous;
            if (pin != null && (local.Context != pin.Context || peer.Connection != pin.RemoteConnection ||
                local.Revision < pin.Revision ||
                (checkpoint != Checkpoint.Reconnected && local.Connection != pin.LocalConnection)))
            {
                message = "Use the same authority, peer and current state, or reset the batch.";
                return false;
            }
            var changes = checkpoint == Checkpoint.AfterEdit ? ObservedChanges(local, previous) : EditGroups.None;
            if (checkpoint == Checkpoint.AfterEdit && (local.Revision == previous.Revision ||
                (outcome == Outcome.Match && changes == EditGroups.None)))
            {
                message = "No changed Hierarchy, Transform or fully covered Collider value was observed at a newer revision.";
                return false;
            }
            if (checkpoint == Checkpoint.SavedAndReopened && cleanSceneReopenEvidence <= _rejectedReopenEvidence)
            {
                message = "Save and reopen the clean Scene on this Editor and compare the same edited state.";
                return false;
            }
            if (checkpoint == Checkpoint.Reconnected &&
                (local.Connection == previous.LocalConnection || local.Connection == previous.RemoteConnection))
            {
                message = "Reconnect this Editor and compare the same edited state with the other Editor.";
                return false;
            }

            if (checkpoint == Checkpoint.Reconnected && _rejectedReconnects?.Contains(local.Connection) == true)
            {
                message = "This connection already showed a different local value. Reconnect again to record the edit, or compare the current selection.";
                return false;
            }

            if (_consumed.Count >= 128)
            {
                message = "This batch contains 128 observations. Copy the summary and reset the batch.";
                return false;
            }
            _consumed.Add(peer.CopyId);
            if (_case == null) _selectionSize = local.SelectionSize;
            _case = caseFingerprint;
            CandidateKey = candidateKey;
            var row = _rows[_count] ??= new Row();
            row.Context = local.Context;
            row.LocalConnection = local.Connection;
            row.RemoteConnection = peer.Connection;
            row.Revision = local.Revision;
            // A correction after observing a different local value cannot
            // demonstrate that the edit survived that same reopen or reconnect.
            var localChanged = (checkpoint == Checkpoint.SavedAndReopened || checkpoint == Checkpoint.Reconnected) &&
                !SameObservation(local, previous);
            if (localChanged)
            {
                if (checkpoint == Checkpoint.SavedAndReopened) _rejectedReopenEvidence = cleanSceneReopenEvidence;
                else (_rejectedReconnects ??= new HashSet<string>(StringComparer.Ordinal)).Add(local.Connection);
            }
            if (outcome == Outcome.Different)
            {
                row.LastDifference = message;
                return false;
            }
            if (localChanged)
            {
                message = "STATE CHANGED — both Editors agree, but not on the recorded edit.";
                row.LastDifference = message;
                return false;
            }
            if (checkpoint == Checkpoint.AfterEdit) _observedEdit = changes;
            row.Hierarchy = local.Hierarchy;
            row.Pose = local.Pose;
            row.Visual = local.Visual;
            row.UnverifiedMesh = local.UnverifiedMesh;
            row.Collider = local.Collider;
            row.PartialCollider = local.PartialCollider;
            _count++;
            message = "Observation recorded.";
            return true;
        }

        private static bool SameObservation(Receipt a, Row b) =>
            a.Hierarchy == b.Hierarchy && a.Pose == b.Pose && a.Visual == b.Visual && a.Collider == b.Collider && a.PartialCollider == b.PartialCollider;
        // A visual change alone can be local to both Editors while an unrelated
        // edit advances the revision. Still require visual continuity on return.
        private static EditGroups ObservedChanges(Receipt a, Row b)
        {
            var changes = EditGroups.None;
            if (a.Hierarchy != b.Hierarchy) changes |= EditGroups.Hierarchy;
            if (a.Pose != b.Pose) changes |= EditGroups.Transform;
            if (a.Collider != "-" && b.Collider != "-" && !a.PartialCollider && !b.PartialCollider && a.Collider != b.Collider)
                changes |= EditGroups.Collider;
            return changes;
        }

        internal string Summary()
        {
            var text = new StringBuilder("Selected edit comparison — observations only\n");
            text.Append("Visual scope: renderer/mesh presence, renderer enabled and recognized built-in mesh references, not geometry.\n");
            // Count the selection, not the number of edited objects. Only a matching
            // AfterEdit confirms which groups changed relative to BeforeEdit.
            if (HasObservations) text.Append("Selected objects: ").Append(_selectionSize).Append('\n');
            if (_observedEdit != EditGroups.None) text.Append("Observed edit groups: ").Append(_observedEdit).Append('\n');
            for (var i = 0; i < Labels.Length; i++)
            {
                var row = _rows[i];
                text.Append(Labels[i]).Append(": ");
                if (i < _count)
                {
                    text.Append("MATCH OBSERVED");
                    if (row.Collider == "-") text.Append(" (Collider configuration not covered)");
                    else if (row.PartialCollider) text.Append(" (some Collider configurations not covered)");
                    if (row.UnverifiedMesh) text.Append(" (mesh identity not covered for some objects)");
                    if (row.LastDifference != null) text.Append(" (last discrepancy before retry: ").Append(row.LastDifference).Append(')');
                }
                else text.Append(row?.LastDifference ?? "NOT RUN");
                text.Append('\n');
            }
            return text.Append("This is not signed or full release verification.").ToString();
        }
    }

    // Kept summaries contain no observation codes, names or machine identifiers.
    internal sealed class TeamForgeEditComparisonReport
    {
        internal const int MaxBatches = 16;
        private readonly List<string> _summaries = new List<string>();
        internal int Count => _summaries.Count;
        internal string CandidateKey { get; private set; }
        internal bool IsLegacy => Count > 0 && CandidateKey == null;

        // The operator's label identifies a report group, not a checked binary.
        internal static string KeyForLabel(string label)
        {
            var trimmed = label?.Trim();
            return string.IsNullOrEmpty(trimmed) || trimmed.Length > 80 ? null :
                Fingerprint("kept edit batch candidate", trimmed);
        }

        internal static bool IsCandidateKey(string key)
        {
            if (key == null || key.Length != 64) return false;
            foreach (var c in key)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }

        internal string[] Export() => _summaries.ToArray();

        internal bool TryRestore(string[] summaries, string candidateKey)
        {
            if (summaries == null || summaries.Length > MaxBatches ||
                (!string.IsNullOrEmpty(candidateKey) && !IsCandidateKey(candidateKey))) return false;
            foreach (var summary in summaries)
                if (string.IsNullOrEmpty(summary) || summary.Length > 4096 ||
                    !summary.StartsWith("Selected edit comparison — observations only\n", StringComparison.Ordinal) ||
                    !summary.EndsWith("This is not signed or full release verification.", StringComparison.Ordinal))
                    return false;
            _summaries.Clear();
            _summaries.AddRange(summaries);
            CandidateKey = Count == 0 || string.IsNullOrEmpty(candidateKey) ? null : candidateKey;
            return true;
        }

        internal bool CanKeep(TeamForgeEditComparisonBatch batch) =>
            batch != null && batch.HasObservations && Count < MaxBatches && IsCandidateKey(batch.CandidateKey) &&
            (Count == 0 || CandidateKey == batch.CandidateKey);

        internal bool TryKeep(TeamForgeEditComparisonBatch batch)
        {
            if (!CanKeep(batch)) return false;
            CandidateKey = batch.CandidateKey;
            _summaries.Add(batch.Summary());
            return true;
        }

        internal void Clear()
        {
            _summaries.Clear();
            CandidateKey = null;
        }

        internal string Summary()
        {
            var text = new StringBuilder("TeamForge Test Lab — selected edit batches (observations only)");
            for (var i = 0; i < Count; i++)
                text.Append("\n\nBatch ").Append(i + 1).Append('\n').Append(_summaries[i]);
            return text.ToString();
        }
    }
}
