using System;
using System.Collections.Generic;

namespace EunSung.TeamForge
{
    // Session-scoped bookkeeping for ordinary Unity Cube/Sphere creations whose
    // transparent share did not complete. It grants no authority, is never loaded
    // from a peer or disk, and cannot invent a Component: it only keeps one
    // unchanged outcome from being resubmitted or re-reported on every Hierarchy
    // scan, while a reply from the Coordinator is remembered until the user
    // retries explicitly or reconnects into a new authority epoch.
    internal sealed class TeamForgeNativePrimitiveShareLedger
    {
        private sealed class Entry
        {
            internal string RefusedReason;
            internal string NoticedReason;
        }

        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        internal int Count => _entries.Count;

        internal static string MakeKey(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
        }

        // The Coordinator refused this exact operation. Automatic resubmission
        // would spend a new operation ID on an answer the authority already gave,
        // so the object waits for an explicit retry or a fresh connection.
        internal void Refuse(string sceneId, string objectId, string reason)
        {
            if (string.IsNullOrEmpty(sceneId) || string.IsNullOrEmpty(objectId))
            {
                return;
            }
            var entry = GetOrCreate(sceneId, objectId);
            entry.RefusedReason = string.IsNullOrWhiteSpace(reason)
                ? "The Coordinator refused the shared primitive."
                : Reason(reason);
            entry.NoticedReason = null;
        }

        internal bool TryGetRefusal(string sceneId, string objectId, out string reason)
        {
            reason = string.Empty;
            if (!_entries.TryGetValue(MakeKey(sceneId, objectId), out var entry) ||
                string.IsNullOrEmpty(entry.RefusedReason))
            {
                return false;
            }
            reason = entry.RefusedReason;
            return true;
        }

        // True only for a reason this object has not reported yet, so an Editor
        // with a permanently unavailable capability reports once per object
        // instead of on every scan. A reported failure does not block a retry:
        // the caller can attempt the share again as soon as its preconditions
        // change.
        internal bool MarkNoticeIssued(string sceneId, string objectId, string reason)
        {
            if (string.IsNullOrEmpty(sceneId) || string.IsNullOrEmpty(objectId) ||
                string.IsNullOrWhiteSpace(reason))
            {
                return false;
            }
            var entry = GetOrCreate(sceneId, objectId);
            var notice = Reason(reason);
            if (string.Equals(entry.NoticedReason, notice, StringComparison.Ordinal))
            {
                return false;
            }
            entry.NoticedReason = notice;
            return true;
        }

        internal void Forget(string sceneId, string objectId)
        {
            _entries.Remove(MakeKey(sceneId, objectId));
        }

        // A new connection is a new authority epoch and identity epoch; a refusal
        // from the previous session is not evidence about this one.
        internal void Clear()
        {
            _entries.Clear();
        }

        private Entry GetOrCreate(string sceneId, string objectId)
        {
            var key = MakeKey(sceneId, objectId);
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries.Add(key, entry = new Entry());
            }
            return entry;
        }

        private static string Reason(string reason)
        {
            var trimmed = reason.Trim();
            return trimmed.Length > 200 ? trimmed.Substring(0, 200) : trimmed;
        }
    }
}
