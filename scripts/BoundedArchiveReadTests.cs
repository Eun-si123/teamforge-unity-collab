using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TeamForge.ReleaseValidation
{
    public static class BoundedArchiveReadTests
    {
        private sealed class ShortReadStream : MemoryStream
        {
            public ShortReadStream(byte[] bytes) : base(bytes) { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                return base.Read(buffer, offset, Math.Min(count, 3));
            }
        }

        private static void Require(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
        }

        private static void Reject(Action action, string label)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Expected bounded rejection: " + label);
        }

        public static void Run()
        {
            var bytes = Encoding.UTF8.GetBytes("{\"name\":\"한글\"}");
            using (var input = new ShortReadStream(bytes))
                Require(BoundedArchiveRead.ReadText(input, bytes.Length, bytes.Length) == Encoding.UTF8.GetString(bytes), "Exact UTF-8 and short reads");
            using (var input = new MemoryStream(bytes))
                Reject(() => BoundedArchiveRead.ReadText(input, bytes.Length, bytes.Length - 1), "Metadata limit");
            using (var input = new MemoryStream(bytes))
            {
                Reject(() => BoundedArchiveRead.ReadText(input, 2, bytes.Length), "Underdeclared text");
                Require(input.Position == 3, "Reader exceeded declared plus one byte");
            }
            using (var input = new MemoryStream(bytes))
                Reject(() => BoundedArchiveRead.ReadText(input, bytes.Length + 1, bytes.Length + 1), "Overdeclared text");
            using (var input = new MemoryStream(new byte[0]))
                BoundedArchiveRead.VerifyEmpty(input);
            using (var input = new MemoryStream(new byte[] { 1 }))
                Reject(() => BoundedArchiveRead.VerifyEmpty(input), "Nonempty directory");
            var payload = new byte[65537];
            payload[65536] = 42;
            string expected;
            using (var sha = SHA256.Create())
                expected = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "").ToLowerInvariant();
            using (var input = new MemoryStream(payload))
                Require(BoundedArchiveRead.Sha256(input, payload.Length, payload.Length) == expected, "Hash across buffer boundary");
            using (var input = new MemoryStream(payload))
            {
                Reject(() => BoundedArchiveRead.Sha256(input, 65536, payload.Length), "Hash underdeclared by one");
                Require(input.Position == 65537, "Hash consumed excess bytes");
            }
            using (var input = new MemoryStream(payload))
                Reject(() => BoundedArchiveRead.Sha256(input, payload.Length + 1, payload.Length + 1), "Hash overdeclared");
            using (var zipBytes = new MemoryStream())
            {
                using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Create, true))
                using (var entry = zip.CreateEntry("fixture.json").Open())
                    entry.Write(bytes, 0, bytes.Length);
                zipBytes.Position = 0;
                using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Read, true))
                {
                    var entry = zip.GetEntry("fixture.json");
                    using (var input = entry.Open())
                        Require(BoundedArchiveRead.ReadText(input, entry.Length, bytes.Length) == Encoding.UTF8.GetString(bytes), "Actual ZIP stream");
                    using (var input = entry.Open())
                        Reject(() => BoundedArchiveRead.ReadText(input, entry.Length - 1, bytes.Length), "Actual ZIP stream versus smaller declared size");
                    using (var input = entry.Open())
                        Reject(() => BoundedArchiveRead.Sha256(input, entry.Length + 1, bytes.Length + 1), "Actual ZIP stream versus larger declared size");
                }
            }
        }
    }
}
