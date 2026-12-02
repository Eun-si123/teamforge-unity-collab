using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace EunSung.TeamForge
{
    internal static class TeamForgeHostBridgeOutput
    {
        internal const int BufferBytes = 4096;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // Payload limits exclude LF or CRLF. Decode only a complete frame,
        // including any multibyte sequence split across pipe reads.
        internal static async Task ReadFramesAsync(Stream stream, int maximumBytes, Action<string> onFrame)
        {
            var buffer = new byte[BufferBytes];
            using (var frame = new MemoryStream())
            {
                int count;
                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
                {
                    for (var offset = 0; offset < count;)
                    {
                        var newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                        var size = (newline < 0 ? count : newline) - offset;
                        var length = (int)frame.Length + size;
                        var trailingCr = size > 0 ? buffer[offset + size - 1] == '\r'
                            : frame.Length > 0 && frame.GetBuffer()[(int)frame.Length - 1] == '\r';
                        if (length > maximumBytes + (trailingCr ? 1 : 0))
                            throw new InvalidDataException("The Host runtime response exceeds its UTF-8 frame limit.");

                        if (length > frame.Capacity)
                        {
                            var capacity = Math.Max(BufferBytes, frame.Capacity * 2);
                            frame.Capacity = Math.Min(maximumBytes + 1, Math.Max(length, capacity));
                        }
                        frame.Write(buffer, offset, size);
                        if (newline < 0) break;

                        var payloadLength = length - (trailingCr ? 1 : 0);
                        if (payloadLength > 0) onFrame(StrictUtf8.GetString(frame.GetBuffer(), 0, payloadLength));
                        frame.SetLength(0);
                        offset = newline + 1;
                    }
                }

                if (frame.Length > 0)
                    throw new InvalidDataException("The Host runtime response ended before its frame delimiter.");
            }
        }
    }
}
