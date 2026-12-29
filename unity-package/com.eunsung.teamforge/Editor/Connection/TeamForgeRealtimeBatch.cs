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
        // The items per rate unit assumed for a server that does not say:
        // an older server charges one unit per 8 items.
        internal const int ItemsPerRateUnit = 8;
        // Share of the server's message budget a drag may spend on Transform
        // updates. The rest stays free for the lock and release batches a
        // selection change sends, renewals and everything else.
        private const int TransformShareOfRateLimit = 3;
        private const int MaximumRateLimit = 1_000_000;
        // Bounds a server's advertised values before they size anything here.
        internal const int MaximumLocksPerConnection = 10_000;
        internal const int MaximumItemLimit = 2 * MaximumLocksPerConnection;

        private const string HeaderStart = "{\"type\":\"" + BatchType + "\",\"protocolVersion\":";
        private const string HeaderEnd = "\",\"messages\":[";
        private const string Footer = "]}";

        internal static bool IsBatchable(string type) =>
            type == "lock_request" || type == "lock_release" || type == "transform_update";

        // Those that need no answer to the one before.
        internal static bool IsBatchableEdit(string kind) =>
            kind is "create_object" or "delete_object" or "reparent_object" or "rename_object" || kind.StartsWith("set_", StringComparison.Ordinal);

        // The negotiated values from hello_ack are usable only together and
        // within the bounds the server itself keeps.
        internal static bool IsValidAdvertisement(bool enabled, int maximumItems, int maximumLocks)
        {
            if (!enabled) return maximumItems == 0 && maximumLocks == 0;
            return maximumLocks >= 1 && maximumLocks <= MaximumLocksPerConnection &&
                   maximumItems >= MinimumItemLimit && maximumItems <= MaximumItemLimit;
        }

        // The pacing figures arrive together, from a newer server, or not at all.
        internal static bool IsValidPacing(bool enabled, int itemsPerRateUnit, int rateLimitPerSecond, int maximumItems)
        {
            if (itemsPerRateUnit == 0 && rateLimitPerSecond == 0) return true;
            return enabled && itemsPerRateUnit >= 1 && itemsPerRateUnit <= maximumItems &&
                   rateLimitPerSecond >= 1 && rateLimitPerSecond <= MaximumRateLimit;
        }

        // Seconds between shared Transform ticks of a multi-object drag. One
        // object still updates at most updatesPerSecond times a second. A large
        // selection sends all its objects each tick, so the tick slows as the
        // batch costs more rate units. A server that reports its budget lets
        // the drag spend a third of it; otherwise the drag keeps within
        // updatesPerSecond units, which fits every server.
        internal static double SharedSendInterval(int tracked, int updatesPerSecond, bool batched,
            int itemsPerRateUnit, int rateLimitPerSecond)
        {
            var rate = Math.Max(1, updatesPerSecond);
            tracked = Math.Max(1, tracked);
            if (!batched) return tracked / (double)rate;
            var perUnit = itemsPerRateUnit > 0 ? itemsPerRateUnit : ItemsPerRateUnit;
            var units = (tracked + perUnit - 1) / perUnit;
            var budget = rateLimitPerSecond > 0 ? Math.Max(rate, rateLimitPerSecond / TransformShareOfRateLimit) : rate;
            return Math.Max(1.0 / rate, units / (double)budget);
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
