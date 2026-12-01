// Shared by the release archive verifiers; no dependency on PowerShell types.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TeamForge.ReleaseValidation
{
    public static class BoundedArchiveRead
    {
        private static void CopyExact(Stream source, Stream destination, long declared, long maximum)
        {
            if (declared < 0 || maximum < 0 || declared > maximum)
                throw new InvalidDataException("ZIP declared entry size exceeds the allowed limit.");

            var buffer = new byte[64 * 1024];
            long remaining = declared;
            while (true)
            {
                // Read at most one byte beyond the declared boundary, including
                // when the declared length is zero. Never write excess bytes.
                int request = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
                int count = source.Read(buffer, 0, request);
                if (count == 0)
                {
                    if (remaining != 0)
                        throw new InvalidDataException("ZIP streamed length is shorter than the declared entry size.");
                    return;
                }
                if (count > remaining)
                    throw new InvalidDataException("ZIP streamed length exceeds the declared entry size.");
                destination.Write(buffer, 0, count);
                remaining -= count;
            }
        }

        public static string ReadText(Stream source, long declared, long maximum)
        {
            using (var output = new MemoryStream())
            {
                CopyExact(source, output, declared, maximum);
                output.Position = 0;
                // Preserve BOM handling of the prior verifier, but only after
                // the entire byte sequence has passed the bounded read.
                using (var reader = new StreamReader(output, Encoding.UTF8, true))
                    return reader.ReadToEnd();
            }
        }

        public static string Sha256(Stream source, long declared, long maximum)
        {
            using (var sha = SHA256.Create())
            using (var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                CopyExact(source, sink, declared, maximum);
                sink.FlushFinalBlock();
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static void VerifyEmpty(Stream source)
        {
            CopyExact(source, Stream.Null, 0, 0);
        }
    }
}
