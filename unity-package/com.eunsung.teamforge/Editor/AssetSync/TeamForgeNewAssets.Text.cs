using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The text of an asset file: its hash, the name in it, how it travels, and which ones are taken.
    internal static partial class TeamForgeNewAssets
    {
        // Whichever line endings version control gave the file.
        private static string ReadText(string path) => File.ReadAllText(path).Replace("\r\n", "\n");

        // As the Coordinator names a file.
        internal static string HashOf(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 0, HashLength / 2).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string HashOfFile(string path) => TryReadText(path) is { } text ? HashOf(text) : null;

        private static string TryReadText(string path)
        {
            try { return File.Exists(path) && new FileInfo(path).Length <= MaximumTextBytes ? ReadText(path) : null; }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return null; }
        }

        // The hash of a file that changes as a whole, or null for any other.
        internal static string VersionOf(string guid, string path)
        {
            if (!IsWhole(path) || !(HashOfFile(path) is { } hash)) return null;
            return Renamed.TryGetValue(guid, out var renamed) && renamed.Text == hash ? renamed.Version : hash;
        }

        // Before a teammate's move, which can change the text of one that was not read yet.
        internal static string VersionToMove(string guid, string path)
        {
            var version = VersionOf(guid, path);
            if (version != null && !OnlyHere.Contains(guid) && !Shared.ContainsKey(guid)) Shared[guid] = version;
            return version;
        }

        // A teammate wrote this before the file got its present name, which Unity keeps in the
        // file too. That name is not theirs to change, so the text gets it here.
        internal static string Named(string text, string asset, string path)
        {
            if (IsPrefab(path) || IsScene(path)) return text;
            var start = text.IndexOf($" &{asset.Substring(33)}\n", StringComparison.Ordinal);
            if (start < 0) return text;
            const string Key = "\n  m_Name: ";
            var at = text.IndexOf(Key, start, StringComparison.Ordinal);
            var next = text.IndexOf("\n--- ", start, StringComparison.Ordinal);
            if (at < 0 || (next >= 0 && next < at)) return text;
            at += Key.Length;
            var end = text.IndexOf('\n', at);
            var name = YamlOf(Path.GetFileNameWithoutExtension(path));
            // One that goes on in the next line, or is written in another way, stays.
            if (end < 0 || !Patterns.YamlName.IsMatch(text.Substring(at, end - at)) || string.CompareOrdinal(text, at, name, 0, Math.Max(end - at, name.Length)) == 0) return text;
            return text.Substring(0, at) + name + text.Substring(end);
        }

        // As Unity writes a name.
        internal static string YamlOf(string name)
        {
            if (Patterns.PlainName.IsMatch(name)) return name;
            var quoted = new StringBuilder("\"");
            foreach (var letter in name)
                if (letter == '"' || letter == '\\') quoted.Append('\\').Append(letter);
                else if (letter < ' ' || letter > '~') quoted.Append("\\u").Append(((int)letter).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                else quoted.Append(letter);
            return quoted.Append('"').ToString();
        }

        internal static string Pack(string text)
        {
            using (var packed = new MemoryStream())
            {
                using (var gzip = new GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal))
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    gzip.Write(bytes, 0, bytes.Length);
                }
                return Convert.ToBase64String(packed.ToArray());
            }
        }

        // Null when it is not what Pack makes, or too long.
        internal static string Unpack(string data)
        {
            try
            {
                using (var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(data)), CompressionMode.Decompress))
                using (var text = new MemoryStream())
                {
                    var buffer = new byte[16384];
                    for (int count; (count = gzip.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        text.Write(buffer, 0, count);
                        if (text.Length > MaximumTextBytes) return null;
                    }
                    return new UTF8Encoding(false, true).GetString(text.ToArray());
                }
            }
            catch (Exception exception) when (exception is FormatException || exception is InvalidDataException || exception is IOException || exception is ArgumentException)
            {
                return null;
            }
        }

        // Checked again although the Coordinator did: this is written into the user's own Project.
        internal static bool IsValid(string asset, string path, string data, out string text)
        {
            text = null;
            if (string.IsNullOrEmpty(asset) || !TeamForgeAssetReference.IsValidOrEmpty(asset) || !IsNewAssetPath(path) || string.IsNullOrEmpty(data) ||
                Encoding.UTF8.GetByteCount(JsonUtility.ToJson(new TeamForgeAssetFileDto { asset = asset, path = path, data = data })) >
                (IsWhole(path) || IsScene(path) ? MaximumWholeFileBytes : MaximumFileBytes)) return false;
            text = Unpack(data);
            if (text == null || !text.StartsWith(Header, StringComparison.Ordinal)) return false;
            foreach (Match match in Patterns.YamlObject.Matches(text))
                if (!(IsWhole(path) || IsScene(path) ? Patterns.WholeClass.IsMatch(match.Groups[1].Value) : Classes.Contains(match.Groups[1].Value))) return false;
            return true;
        }

        internal static bool IsNewAssetPath(string path) => IsAssetPath(path) && (Patterns.Values.IsMatch(path) || IsWhole(path) || IsScene(path));

        // Below Assets, and one every computer takes.
        internal static bool IsAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaximumPathLength) return false;
            var names = path.Split('/');
            if (names.Length < 2 || names[0] != "Assets") return false;
            for (var index = 1; index < names.Length; index++)
                if (!Patterns.Segment.IsMatch(names[index]) || Patterns.Reserved.IsMatch(names[index])) return false;
            return true;
        }
    }
}
