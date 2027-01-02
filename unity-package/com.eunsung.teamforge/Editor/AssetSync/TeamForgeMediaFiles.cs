using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    // What TeamForge takes for an image, sound, model, font, text, shader, script or data such
    // as a Terrain, and how it reads one (#1143). Mirrors server/src/asset-media.mjs. Uses no Unity API, so that
    // large files can be read on another thread.
    internal static class TeamForgeMediaFiles
    {
        private const int HeadBytes = 4096;
        private const int MaximumMetaBytes = 1048576;
        private const string MetaExtension = ".meta";
        private const string Scripted = "ScriptedImporter";
        private const string Video = "VideoClipImporter";
        private const string Aseprite = "  script: {fileID: 11500000, guid: 62a9f0aa5b59740cfbadc7e5f9823bb0, type: 3}";

        private static class Patterns
        {
            private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            internal static readonly Regex Texture = new Regex(@"\.(?:png|jpe?g|tiff?|psd|exr|hdr|bmp|gif|tga)\z", Options);
            internal static readonly Regex Audio = new Regex(@"\.(?:wav|ogg|aiff?|flac|mp3)\z", Options);
            internal static readonly Regex Model = new Regex(@"\.(?:fbx|obj|dae)\z", Options);
            // Drawn in layers, for the 2D packages.
            internal static readonly Regex Layered = new Regex(@"\.(?:ase|aseprite|psb)\z", Options);
            // Read by Unity's glTFast package. A .gltf needs other files beside it.
            internal static readonly Regex Gltf = new Regex(@"\.glb\z", Options);
            // Also of Materials and settings, which TeamForgeMediaAssets leaves to others.
            internal static readonly Regex Data = new Regex(@"\.asset\z", Options);
            internal static readonly Regex DataText = new Regex(@"\A%YAML 1\.1\r?\n%TAG !u! tag:unity3d\.com,2011:\r?\n--- !u!(?:21|28|43|89|114|117|156|187|238|363|1120) &", RegexOptions.CultureInvariant);
            // A Sprite Atlas, which only names the images in it.
            internal static readonly Regex AtlasText = new Regex(@"\A%YAML 1\.1\r?\n%TAG !u! tag:unity3d\.com,2011:\r?\n--- !u!(?:612988286|687078895) &", RegexOptions.CultureInvariant);
            internal static readonly Regex UnityVersion = new Regex(@"\A[0-9]{1,5}\.[0-9]{1,3}\.[0-9]{1,3}[a-z][0-9]{1,3}\0", RegexOptions.CultureInvariant);
            internal static readonly Regex Font = new Regex(@"\.[to]tf\z", Options);
            internal static readonly Regex Text = new Regex(@"\.(?:txt|json|xml|yaml|csv|md|html?|bytes)\z", Options);
            // The Project Baseline leaves these folders and files out.
            internal static readonly Regex Private = new Regex(@"/(?:(?:secrets|node_modules)/|(?:\.env|credentials)(?:\.[^/]*)?\z|" +
                @"(?:(?:teamforge-)?owner-key(?:\.[^/]*)?|teamforgeproject)\.json\z)|[/_.-](?:bearer|auth|transfer|server)[_-]?(?:token|secret)(?=[_.-][^/]*\z)", Options);
            internal static readonly Regex MetaField = new Regex(@"\A(?:timeCreated: [0-9]{1,13}|licenseType: [A-Za-z]{1,16})\z", RegexOptions.CultureInvariant);
            internal static readonly Regex Unprintable = new Regex(@"[\u0000-\u0009\u000b-\u001f\u007f-\u009f\u2028\u2029]", RegexOptions.CultureInvariant);
            // One setting to a line, as Unity writes them: none is hidden in another or written another way.
            internal static readonly Regex Setting = new Regex(@"\A  (?:[A-Za-z_][A-Za-z0-9_]*:(?: |\z)|- |  )", RegexOptions.CultureInvariant);
            internal static readonly Regex Written = new Regex(@"\A  wrapperCodePath:(?: (?:(?!.*\.\.)[^\s/\\:""'][^\\:""'\p{C}]*\.cs)?)?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            internal static readonly Regex PackageScript = new Regex(@"fileID: 11500000, guid: ([0-9a-f]{32})", RegexOptions.CultureInvariant);
            internal static readonly Regex Sha256 = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
            internal static readonly Regex Guid = new Regex(@"\A(?!0{32}\z)[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        }

        // The importers of other extensions. Those that Unity has in C# are each named by their
        // script, never by one of the Project.
        private static readonly Dictionary<string, string[]> Importers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { ".mp4", new[] { Video } },
            { ".m4v", new[] { Video } },
            { ".mov", new[] { Video } },
            { ".webm", new[] { Video } },
            { ".avi", new[] { Video } },
            { Colors, new[] { "DefaultImporter" } },
            { ".spriteatlasv2", new[] { "SpriteAtlasImporter" } },
            { ".spriteatlas", new[] { "NativeFormatImporter" } },
            { ".shader", new[] { "ShaderImporter" } },
            { ".hlsl", new[] { "ShaderIncludeImporter" } },
            { ".cginc", new[] { "ShaderIncludeImporter" } },
            { ".compute", new[] { "ComputeShaderImporter" } },
            { ".shadergraph", new[] { Scripted, "  script: {fileID: 11500000, guid: 625f186215c104763be7675aa2d941aa, type: 3}" } },
            { ".shadersubgraph", new[] { Scripted, "  script: {fileID: 11500000, guid: 60072b568d64c40a485e0fc55012dc9f, type: 3}" } },
            { ".uxml", new[] { Scripted, "  script: {fileID: 13804, guid: 0000000000000000e000000000000000, type: 0}" } },
            { ".uss", new[] { Scripted, "  script: {fileID: 12385, guid: 0000000000000000e000000000000000, type: 0}" } },
            { ".tss", new[] { Scripted, "  script: {fileID: 12388, guid: 0000000000000000e000000000000000, type: 0}" } },
            { ".svg", new[] { Scripted, "  script: {fileID: 12408, guid: 0000000000000000e000000000000000, type: 0}" } },
            { ".aseprite", new[] { Scripted, Aseprite } },
            { ".ase", new[] { Scripted, Aseprite } },
            { ".psb", new[] { Scripted, "  script: {fileID: 11500000, guid: b2a9591990af98743ba3ff7cf1000886, type: 3}" } },
            { ".glb", new[] { Scripted, "  script: {fileID: 11500000, guid: 715df9372183c47e389bb6e19fbc3b52, type: 3}" } },
            { ".vfx", new[] { "VisualEffectImporter" } },
            { ".cs", new[] { "MonoImporter" } },
            { ".asmdef", new[] { "AssemblyDefinitionImporter" } },
            { ".asmref", new[] { "AssemblyDefinitionReferenceImporter" } },
            { Actions, new[] { Scripted, "  script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}" } },
        };

        // Of an .obj, with the names of its pictures.
        private const string Colors = ".mtl";
        private const string Actions = ".inputactions";
        // Then Unity writes a C# script from it, to a place under Assets that is
        // given from there or from the folder of the file.
        private const string WritesCode = "  generateWrapperCode: 1";

        // One file as it was when it was read.
        internal sealed class Version
        {
            internal string Sha256;
            internal long Size;
            internal string Meta;
            // Names these contents with these settings, for every Editor.
            internal string Hash;
            internal string Stamp;
            internal bool IsKind;
        }

        // Null for any other file.
        private static string ImporterOf(string path) =>
            string.IsNullOrEmpty(path) ? null : Patterns.Texture.IsMatch(path) ? "TextureImporter" : Patterns.Audio.IsMatch(path) ? "AudioImporter"
                : Patterns.Model.IsMatch(path) ? "ModelImporter" : IsData(path) ? "NativeFormatImporter" : Patterns.Font.IsMatch(path) ? "TrueTypeFontImporter"
                : Patterns.Text.IsMatch(path) ? "TextScriptImporter" : Importers.TryGetValue(ExtensionOf(path), out var importer) ? importer[0] : null;

        // The script, by GUID, with which a package reads this kind. Null when Unity itself does.
        internal static string PackageImporterOf(string path) => !IsCopied(path) && Importers.TryGetValue(ExtensionOf(path), out var importer) && importer.Length > 1 &&
            Patterns.PackageScript.Match(importer[1]) is { Success: true } script ? script.Groups[1].Value : null;

        // Also of a path that is none.
        private static string ExtensionOf(string path) => path.Substring(Math.Max(0, path.LastIndexOf('.')));

        // Unity copies what is in here into a build as it is.
        private static bool IsCopied(string path) => path.StartsWith("Assets/StreamingAssets/", StringComparison.Ordinal);

        internal static bool IsMedia(string path) => ImporterOf(path) != null;

        // One that a Scene can have instances of.
        internal static bool IsModel(string path) => Patterns.Model.IsMatch(path) || Patterns.Layered.IsMatch(path) || Patterns.Gltf.IsMatch(path);

        internal static bool IsPicture(string path) => Patterns.Texture.IsMatch(path);
        internal static bool IsColors(string path) => ExtensionOf(path).Equals(Colors, StringComparison.OrdinalIgnoreCase);

        // One that names the pictures and colors beside it, which Unity looks for only when it imports the model.
        internal static bool NamesOthers(string path) => Patterns.Model.IsMatch(path);

        internal static bool IsData(string path) => Patterns.Data.IsMatch(path);

        // It runs on the computer of everyone who has it.
        internal static bool IsCode(string path) =>
            ImporterOf(path) is "MonoImporter" or "AssemblyDefinitionImporter" or "AssemblyDefinitionReferenceImporter";

        // Also when Unity writes that code from it.
        internal static bool IsCode(string path, string meta) => IsCode(path) || (IsActions(path) && Array.IndexOf(meta.Split('\n'), WritesCode) >= 0);

        private static bool IsActions(string path) => ExtensionOf(path).Equals(Actions, StringComparison.OrdinalIgnoreCase);

        internal static bool IsMediaPath(string path) => IsMedia(path) && TeamForgeNewAssets.IsAssetPath(path) && IsPortablePath(path);

        // The same on every computer, and one that the Project Baseline takes too.
        internal static bool IsPortablePath(string path) => !Patterns.Private.IsMatch(path) && path.IsNormalized(NormalizationForm.FormC);

        internal static bool IsGuid(string guid) => guid != null && Patterns.Guid.IsMatch(guid);

        internal static bool IsSha256(string sha256) => sha256 != null && Patterns.Sha256.IsMatch(sha256);

        internal static string HashOf(string sha256, string meta) => TeamForgeNewAssets.HashOf(sha256 + "\n" + meta);

        // Settings of the one importer Unity has for this extension, and nothing else.
        internal static bool IsValidMeta(string meta, string guid, string path)
        {
            if (string.IsNullOrEmpty(meta) || Patterns.Unprintable.IsMatch(meta)) return false;
            var lines = meta.Split('\n');
            if (lines.Length < 2 || lines[0] != "fileFormatVersion: 2" || lines[1] != "guid: " + guid) return false;
            var importer = (IsCopied(path) ? "DefaultImporter" : ImporterOf(path)) + ":";
            // Unity writes none for a script that has the settings of a new one.
            var found = IsCode(path) && !IsCopied(path) && Array.FindIndex(lines, 2, line => line.Length != 0) < 0;
            for (var index = 2; index < lines.Length; index++)
            {
                if (lines[index].Length == 0 || lines[index][0] == ' ') continue;
                if (found || !(lines[index] == importer || Patterns.MetaField.IsMatch(lines[index]))) return false;
                found = lines[index] == importer;
            }
            if (!found || IsCopied(path) || !Importers.TryGetValue(ExtensionOf(path), out var settings) || settings.Length == 1) return found;
            for (int index = Array.IndexOf(lines, importer) + 1, first = index; index < lines.Length; index++)
                if (lines[index].Length != 0 && !(Patterns.Setting.IsMatch(lines[index]) && (index != first || lines[index][2] != ' '))) return false;
            for (var index = 1; index < settings.Length; index++)
            {
                var name = settings[index].Substring(0, settings[index].IndexOf(':') + 1);
                if (Array.IndexOf(lines, settings[index]) < 0 || Array.FindAll(lines, line => line.StartsWith(name, StringComparison.Ordinal)).Length != 1) return false;
            }
            if (!IsActions(path)) return true;
            var writes = Array.FindAll(lines, line => line.StartsWith("  generateWrapperCode:", StringComparison.Ordinal));
            return writes.Length == 1 && (writes[0] == "  generateWrapperCode: 0" || (writes[0] == WritesCode &&
                Array.TrueForAll(lines, line => !line.StartsWith("  wrapperCodePath:", StringComparison.Ordinal) || Patterns.Written.IsMatch(line))));
        }

        // Tells whether a file was written since, without reading it. Empty when it is gone.
        internal static string StampOf(string path)
        {
            var file = new FileInfo(path);
            var meta = new FileInfo(path + MetaExtension);
            return file.Exists && meta.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}:{meta.Length}:{meta.LastWriteTimeUtc.Ticks}" : string.Empty;
        }

        internal static string ReadMeta(string path)
        {
            var file = new FileInfo(path + MetaExtension);
            return file.Exists && file.Length <= MaximumMetaBytes ? File.ReadAllText(file.FullName).Replace("\r\n", "\n") : string.Empty;
        }

        // Null when it is gone or was written meanwhile.
        internal static Version Read(string path)
        {
            try
            {
                var version = new Version { Stamp = StampOf(path), Meta = ReadMeta(path) };
                if (version.Stamp.Length == 0) return null;
                version.IsKind = IsKind(path, ReadPart(path, 0, HeadBytes));
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    version.Size = stream.Length;
                    version.Sha256 = Sha256Of(stream);
                }
                version.Hash = HashOf(version.Sha256, version.Meta);
                return StampOf(path) == version.Stamp ? version : null;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return null; }
        }

        internal static string Sha256Of(Stream stream)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }

        // Whether what arrived is the file `path` that a teammate has.
        internal static bool IsComplete(string file, string sha256, string path)
        {
            try
            {
                using (var stream = File.OpenRead(file)) if (Sha256Of(stream) != sha256) return false;
                return IsKind(path, ReadPart(file, 0, HeadBytes));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return false; }
        }

        internal static byte[] ReadPart(string path, long offset, int length)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = offset;
                var bytes = new byte[Math.Max(0, Math.Min(length, stream.Length - offset))];
                for (int at = 0, count; at < bytes.Length && (count = stream.Read(bytes, at, bytes.Length - at)) > 0;) at += count;
                return bytes;
            }
        }

        // True when something on the way from Assets to there leads elsewhere.
        internal static bool IsBehindLink(string path)
        {
            for (var end = path.IndexOf('/'); ; end = path.IndexOf('/', end + 1))
            {
                var part = end < 0 ? path : path.Substring(0, end);
                if ((File.Exists(part) || Directory.Exists(part)) && TeamForgeLinks.IsLink(part, File.GetAttributes(part))) return true;
                if (end < 0) return false;
            }
        }

        // Unity reads a picture or sound by its contents, whatever its name
        // says, so one kind of picture under another's extension is fine.
        internal static bool IsKind(string path, byte[] head)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            switch (ImporterOf(path))
            {
                case "TextureImporter":
                    return IsPicture(head) || (extension == ".tga" && head.Length > 18 && head[1] <= 1 &&
                        Array.IndexOf(new byte[] { 1, 2, 3, 9, 10, 11 }, head[2]) >= 0 && Array.IndexOf(new byte[] { 8, 15, 16, 24, 32 }, head[16]) >= 0);
                case "AudioImporter":
                    return IsSound(head) || (extension == ".mp3" && IsMp3(head));
                case "ModelImporter":
                    return extension == ".obj" || extension == ".dae" ? Array.IndexOf(head, (byte)0) < 0 : Starts(head, "Kaydara FBX Binary") || Starts(head, "; FBX");
                case Video:
                    return IsVideo(head);
                case "SpriteAtlasImporter":
                case "NativeFormatImporter" when extension == ".spriteatlas":
                    return Patterns.AtlasText.IsMatch(Encoding.ASCII.GetString(head, 0, Math.Min(head.Length, 128)));
                case "NativeFormatImporter":
                    return Patterns.DataText.IsMatch(Encoding.ASCII.GetString(head, 0, Math.Min(head.Length, 128))) ||
                        (head.Length > 64 && Array.Exists(new[] { 20, 48 }, at => Patterns.UnityVersion.IsMatch(Encoding.ASCII.GetString(head, at, Math.Min(32, head.Length - at)))));
                case "TrueTypeFontImporter":
                    return Starts(head, "\0\u0001\0\0") || Starts(head, "true") || Starts(head, "OTTO") || Starts(head, "ttcf");
                case "DefaultImporter":
                case "VisualEffectImporter":
                case "MonoImporter":
                case "AssemblyDefinitionImporter":
                case "AssemblyDefinitionReferenceImporter":
                    return Array.IndexOf(head, (byte)0) < 0;
                case Scripted when extension == ".psb":
                    return Starts(head, "8BPS\0\u0002");
                case Scripted when Patterns.Gltf.IsMatch(path):
                    return Starts(head, "glTF\u0002\0\0\0");
                case Scripted when Patterns.Layered.IsMatch(path):
                    return Starts(head, "\u00e0\u00a5", 4);
                case null:
                    return false;
                // Whatever is in these is only read, by the Project's own scripts or for the graphics card.
                default:
                    return true;
            }
        }

        private static bool IsPicture(byte[] head) => Starts(head, "\u0089PNG\r\n\u001a\n") || Starts(head, "\u00ff\u00d8\u00ff") || Starts(head, "II*\0") ||
            Starts(head, "MM\0*") || Starts(head, "8BPS") || Starts(head, "\u0076\u002f\u0031\u0001") || Starts(head, "#?") || Starts(head, "BM") || Starts(head, "GIF8");

        private static bool IsVideo(byte[] head) => Array.Exists(new[] { "ftyp", "moov", "mdat", "wide", "free", "skip" }, name => Starts(head, name, 4)) ||
            Starts(head, "\u001a\u0045\u00df\u00a3") || (Starts(head, "RIFF") && Starts(head, "AVI ", 8));

        private static bool IsSound(byte[] head) => ((Starts(head, "RIFF") || Starts(head, "RF64")) && Starts(head, "WAVE", 8)) ||
            (Starts(head, "FORM") && (Starts(head, "AIFF", 8) || Starts(head, "AIFC", 8))) || Starts(head, "OggS") || Starts(head, "fLaC");

        private static bool IsMp3(byte[] head)
        {
            if (Starts(head, "ID3")) return true;
            for (var index = 0; index + 1 < head.Length; index++) if (head[index] == 0xff && (head[index + 1] & 0xe0) == 0xe0) return true;
            return false;
        }

        // One byte for each character of `text`.
        private static bool Starts(byte[] head, string text, int at = 0)
        {
            if (head.Length < at + text.Length) return false;
            for (var index = 0; index < text.Length; index++) if (head[at + index] != text[index]) return false;
            return true;
        }
    }
}
