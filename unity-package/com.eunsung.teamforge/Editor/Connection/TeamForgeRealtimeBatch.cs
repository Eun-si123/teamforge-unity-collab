using System;
using System.Collections.Generic;
using System.Text;

namespace EunSung.TeamForge
{
    // A multi-object selection locks, moves and releases every selected object
    // in one Editor tick. Sent one frame each, a selection of a few dozen
    // objects passed the server's per-connection message rate and the
    // connection was closed. With a server that negotiated realtime batches,
    // those messages travel together in `realtime_batch` frames, and the
    // server handles each item exactly as if it had arrived alone (#1143).
    // See server/src/realtime-batch.mjs for the server's side.
    internal static class TeamForgeRealtimeBatch
    {
        internal const string BatchType = "realtime_batch";
        // The server never offers fewer items per batch than this.
        internal const int MinimumItemLimit = 16;
        // The rate units this Editor assumes per item when pacing. A current
        // server charges one unit per 16 items, an older one per 8; pacing by
        // 8 stays within either, so a move only updates more slowly than the
        // newer server would allow.
        internal const int ItemsPerRateUnit = 8;
        // Bounds a server's advertised values before they size anything here.
        internal const int MaximumLocksPerConnection = 10_000;
        internal const int MaximumItemLimit = 2 * MaximumLocksPerConnection;

        private const string HeaderStart = "{\"type\":\"" + BatchType + "\",\"protocolVersion\":";
        private const string HeaderEnd = "\",\"messages\":[";
        private const string Footer = "]}";

        internal static bool IsBatchable(string type) =>
            type == "lock_request" || type == "lock_release" || type == "transform_update";

        // The negotiated values from hello_ack are usable only together and
        // within the bounds the server itself keeps.
        internal static bool IsValidAdvertisement(bool enabled, int maximumItems, int maximumLocks)
        {
            if (!enabled) return maximumItems == 0 && maximumLocks == 0;
            return maximumLocks >= 1 && maximumLocks <= MaximumLocksPerConnection &&
                   maximumItems >= MinimumItemLimit && maximumItems <= MaximumItemLimit;
        }

        // Groups already prepared messages, in their order, into as few frames
        // as fit both limits. A frame that would hold one message is that
        // message itself, exactly as it would have been sent alone.
        internal static List<string> Frames(IReadOnlyList<string> messages, int maximumItems, long maximumFrameBytes)
        {
            var frames = new List<string>();
            if (messages == null || messages.Count == 0) return frames;
            maximumItems = Math.Max(1, maximumItems);
            var envelopeBytes = Encoding.UTF8.GetByteCount(Header(NewRequestId())) + Footer.Length;
            var index = 0;
            while (index < messages.Count)
            {
                var start = index;
                var bytes = (long)envelopeBytes;
                while (index < messages.Count && index - start < maximumItems)
                {
                    var itemBytes = Encoding.UTF8.GetByteCount(messages[index]) + (index > start ? 1 : 0);
                    if (index > start && bytes + itemBytes > maximumFrameBytes) break;
                    bytes += itemBytes;
                    index += 1;
                }
                frames.Add(index - start == 1 ? messages[start] : Wrap(messages, start, index - start));
            }
            return frames;
        }

        private static string NewRequestId() => Guid.NewGuid().ToString("N");

        private static string Header(string requestId) =>
            HeaderStart + TeamForgeProtocol.Version + ",\"requestId\":\"" + requestId + HeaderEnd;

        private static string Wrap(IReadOnlyList<string> messages, int start, int count)
        {
            var builder = new StringBuilder(Header(NewRequestId()));
            for (var offset = 0; offset < count; offset += 1)
            {
                if (offset > 0) builder.Append(',');
                builder.Append(messages[start + offset]);
            }
            return builder.Append(Footer).ToString();
        }
    }
}
