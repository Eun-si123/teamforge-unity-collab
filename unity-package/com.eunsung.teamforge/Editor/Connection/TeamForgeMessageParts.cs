using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace EunSung.TeamForge
{
    // A message larger than one WebSocket frame travels as consecutive
    // `message_part` frames that carry slices of its exact JSON text. The
    // receiver joins them and handles the result as the original message, so a
    // Scene is applied all at once or not at all (#1143, #814). This mirrors
    // server/src/message-parts.mjs; only a Hierarchy seed is sent this way and
    // only a Hierarchy snapshot is received this way.
    internal static class TeamForgeMessageParts
    {
        internal const string PartType = "message_part";
        internal const int MinimumPartFrameBytes = 64 * 1024;
        internal const int MaximumParts = 1024;
        // The server never offers a larger assembled budget than this.
        internal const long MaximumAssembledBytes = 16L * 1024 * 1024;

        internal static string NewTransferId() => Guid.NewGuid().ToString("N");

        internal static bool IsTransferId(string value)
        {
            if (value == null || value.Length != 32) return false;
            foreach (var code in value)
                if (!((code >= '0' && code <= '9') || (code >= 'a' && code <= 'f'))) return false;
            return true;
        }

        // Splits `payload` (the complete message's JSON text) into frames of at
        // most `maximumFrameBytes` UTF-8 bytes each. Returns null when the
        // payload fits one frame, or when it would need more parts than allowed.
        internal static List<string> Split(string payload, int maximumFrameBytes, string transferId)
        {
            if (string.IsNullOrEmpty(payload) || maximumFrameBytes < MinimumPartFrameBytes || !IsTransferId(transferId))
                return null;
            // Frame overhead with the largest index and count digits a split can use;
            // it already counts the two quotes around the text.
            var room = maximumFrameBytes - Encoding.UTF8.GetByteCount(Frame(transferId, MaximumParts, MaximumParts, string.Empty));
            var slices = new List<string>();
            var start = 0;
            long bytes = 0;
            for (var index = 0; index < payload.Length;)
            {
                var code = payload[index];
                // A surrogate pair moves whole; it is never split across two parts.
                var pair = char.IsHighSurrogate(code) && index + 1 < payload.Length && char.IsLowSurrogate(payload[index + 1]);
                var size = pair ? 4 : EscapedSize(code);
                if (bytes + size > room)
                {
                    if (index == start || slices.Count + 1 >= MaximumParts) return null;
                    slices.Add(payload.Substring(start, index - start));
                    start = index;
                    bytes = 0;
                    continue;
                }
                bytes += size;
                index += pair ? 2 : 1;
            }
            slices.Add(payload.Substring(start));
            // A message that fits one frame is sent whole, never as parts.
            if (slices.Count < 2) return null;
            var frames = new List<string>(slices.Count);
            for (var index = 0; index < slices.Count; index++)
            {
                var frame = Frame(transferId, index, slices.Count, slices[index]);
                if (Encoding.UTF8.GetByteCount(frame) > maximumFrameBytes) return null;
                frames.Add(frame);
            }
            return frames;
        }

        internal static string Frame(string transferId, int partIndex, int partCount, string text)
        {
            var builder = new StringBuilder(text.Length + 192);
            builder.Append("{\"type\":\"").Append(PartType).Append("\",\"protocolVersion\":")
                .Append(TeamForgeProtocol.Version.ToString(CultureInfo.InvariantCulture))
                .Append(",\"requestId\":\"\",\"transferId\":\"").Append(transferId)
                .Append("\",\"partIndex\":").Append(partIndex.ToString(CultureInfo.InvariantCulture))
                .Append(",\"partCount\":").Append(partCount.ToString(CultureInfo.InvariantCulture))
                .Append(",\"text\":\"");
            AppendEscaped(builder, text);
            return builder.Append("\"}").ToString();
        }

        // Writes `text` as the inside of a JSON string. A lone surrogate becomes
        // U+FFFD, exactly as UTF-8 encoding of the whole message would write it,
        // so a message sent in parts carries the same text as one sent whole.
        private static void AppendEscaped(StringBuilder builder, string text)
        {
            for (var index = 0; index < text.Length; index++)
            {
                var code = text[index];
                if (char.IsHighSurrogate(code) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                {
                    builder.Append(code).Append(text[index + 1]);
                    index++;
                    continue;
                }
                switch (code)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\t': builder.Append("\\t"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\r': builder.Append("\\r"); break;
                    default:
                        if (code < 0x20)
                            builder.Append("\\u").Append(((int)code).ToString("x4", CultureInfo.InvariantCulture));
                        else if (char.IsSurrogate(code)) builder.Append('\uFFFD');
                        else builder.Append(code);
                        break;
                }
            }
        }

        // UTF-8 bytes of one code unit as AppendEscaped writes it.
        private static int EscapedSize(char code)
        {
            if (code == '"' || code == '\\') return 2;
            if (code < 0x20) return code == '\b' || code == '\t' || code == '\n' || code == '\f' || code == '\r' ? 2 : 6;
            if (code < 0x80) return 1;
            if (code < 0x800) return 2;
            // Includes a lone surrogate, written as U+FFFD.
            return 3;
        }
    }

    // Joins the parts of one message, in order, up to a byte budget. Part 0
    // starts a new message and abandons any unfinished one.
    internal sealed class TeamForgeMessagePartAssembler
    {
        private readonly long _maximumBytes;
        private StringBuilder _text;
        private string _transferId;
        private int _partCount;
        private int _nextIndex;
        private long _bytes;

        internal TeamForgeMessagePartAssembler(long maximumBytes) { _maximumBytes = maximumBytes; }

        internal bool Pending => _text != null;

        internal void Reset()
        {
            _text = null;
            _transferId = null;
            _partCount = 0;
            _nextIndex = 0;
            _bytes = 0;
        }

        // Returns false with an error for a part that breaks the rules. When
        // the last part arrives, `complete` holds the joined JSON text.
        internal bool TryAccept(MessagePartMessage part, out string complete, out string error)
        {
            complete = null;
            error = string.Empty;
            if (part == null || !TeamForgeMessageParts.IsTransferId(part.transferId) || part.partCount < 2 ||
                part.partCount > TeamForgeMessageParts.MaximumParts || part.partIndex < 0 ||
                part.partIndex >= part.partCount || string.IsNullOrEmpty(part.text))
            {
                Reset();
                error = "The server sent a malformed message part.";
                return false;
            }
            if (part.partIndex == 0)
            {
                Reset();
                _text = new StringBuilder();
                _transferId = part.transferId;
                _partCount = part.partCount;
            }
            else if (_text == null || part.transferId != _transferId || part.partCount != _partCount ||
                     part.partIndex != _nextIndex)
            {
                Reset();
                error = "The server sent message parts out of order.";
                return false;
            }
            _bytes += Encoding.UTF8.GetByteCount(part.text);
            if (_bytes > _maximumBytes)
            {
                Reset();
                error = $"The server sent a message in parts larger than the negotiated {_maximumBytes}-byte limit.";
                return false;
            }
            _text.Append(part.text);
            _nextIndex = part.partIndex + 1;
            if (_nextIndex < _partCount) return true;
            complete = _text.ToString();
            Reset();
            return true;
        }
    }
}
