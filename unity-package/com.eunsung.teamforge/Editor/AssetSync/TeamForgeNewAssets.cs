using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // A Material, ScriptableObject or similar asset someone makes during a
    // Session is made in every teammate's Project too, with the same GUID, so
    // that what uses it works at once (#1143). Anything else that is new, such
    // as a script, a texture or a Prefab, comes with the next Project Baseline.
    // TeamForgeAssetEditService owns the connection and calls this.
    internal static class TeamForgeNewAssets
    {
        // More at once is an imported package or another folder, not something being made.
        private const int MaximumAtOnce = 20;
        private const int MaximumFileBytes = 49152;
        private const int MaximumPathLength = 200;
        private const string Header = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!";

        private static class Patterns
        {
            // Mirror server/src/asset-files.mjs.
            internal static readonly Regex Extension = new Regex(@"\.(?:mat|asset|physicMaterial|physicsMaterial2D|terrainlayer|lighting)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Segment = new Regex(
                @"\A[^\s.\\/:*?""<>|\p{Cc}](?:[^\\/:*?""<>|\p{Cc}]*[^\s.~\\/:*?""<>|\p{Cc}])?\z", RegexOptions.CultureInvariant);
            internal static readonly Regex Reserved = new Regex(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Object = new Regex(@"^--- !u!(\S*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        }

        private static readonly HashSet<string> Classes = new HashSet<string>(StringComparer.Ordinal)
            { "21", "114", "134", "62", "1953259897", "850595691" };

        // Every such asset this Project had, or got since. Null outside a Session.
        private static HashSet<string> _known;
        private static readonly Queue<string> ToSend = new Queue<string>();
        private static readonly List<TeamForgeAssetFileDto> ToMake = new List<TeamForgeAssetFileDto>();
        // By GUID: what a teammate who joins later gets.
        private static readonly Dictionary<string, string> Offered = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> PathByRequest = new Dictionary<string, string>(StringComparer.Ordinal);

        internal static bool HasUnsent => ToSend.Count != 0 || PathByRequest.Count != 0;

        internal static void Clear()
        {
            _known = null;
            ToSend.Clear();
            ToMake.Clear();
            Offered.Clear();
            PathByRequest.Clear();
        }

        // What was not answered is asked again: the Coordinator keeps one file of a GUID.
        internal static void Lost()
        {
            foreach (var path in PathByRequest.Values) ToSend.Enqueue(path);
            PathByRequest.Clear();
            ToMake.Clear();
        }

        internal static void Start()
        {
            if (_known != null) return;
            _known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in AssetDatabase.GetAllAssetPaths())
                if (path.StartsWith("Assets/", StringComparison.Ordinal) && Patterns.Extension.IsMatch(path)) _known.Add(AssetDatabase.AssetPathToGUID(path));
        }

        private sealed class Watcher : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (_known != null) Note(imported, deleted);
            }
        }

        private static void Note(string[] imported, string[] deleted)
        {
            var made = new List<string>();
            foreach (var path in imported)
                if (path.StartsWith("Assets/", StringComparison.Ordinal) && Patterns.Extension.IsMatch(path) &&
                    _known.Add(AssetDatabase.AssetPathToGUID(path))) made.Add(path);
            if (made.Count > MaximumAtOnce)
                TeamForgeDiagnostics.Warning($"{made.Count} new assets were imported together. Teammates get them with the next Project Baseline.");
            else foreach (var path in made) ToSend.Enqueue(path);

            if (deleted.Length == 0 || Offered.Count == 0) return;
            foreach (var guid in new List<string>(Offered.Keys))
            {
                if (IsHere(guid)) continue;
                // Teammates keep theirs; who joins later does not get it any more.
                if (TeamForgeConnectionService.SendAssetFile(Message(Offered[guid], string.Empty, string.Empty))) Offered.Remove(guid);
            }
        }

        private static bool IsHere(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        private static AssetFileMessage Message(string asset, string path, string text) => new AssetFileMessage
        {
            type = "asset_file",
            protocolVersion = TeamForgeProtocol.Version,
            requestId = Guid.NewGuid().ToString("N"),
            userId = TeamForgeConnectionService.Settings.UserId.Trim(),
            asset = asset,
            path = path,
            text = text,
        };

        // Outside Play Mode, once this Session's files are known.
        internal static void Update()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (ToMake.Count != 0) Make();
            if (ToSend.Count == 0 || !TeamForgeConnectionService.AssetFilesAvailable) return;
            var path = ToSend.Dequeue();
            // Renamed or deleted again before it was sent.
            if (!File.Exists(path)) return;
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (!TeamForgeAssetEdits.IsShareable(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) return;
            var message = Message(reference, path, File.ReadAllText(path));
            if (!IsValid(message))
            {
                TeamForgeDiagnostics.Warning($"The new asset '{path}' is not shared yet: only a small text asset can be. Teammates get it with the next Project Baseline.");
                return;
            }
            if (TeamForgeConnectionService.SendAssetFile(message)) PathByRequest[message.requestId] = path;
            else ToSend.Enqueue(path);
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_files_snapshot")
            {
                foreach (var file in TeamForgeProtocol.Deserialize<AssetFilesSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetFileDto>())
                    Receive(file);
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json);
            if (applied == null) return;
            if (applied.connectionId != connection)
                Receive(new TeamForgeAssetFileDto { asset = applied.asset, path = applied.path, text = applied.text });
            else if (PathByRequest.Remove(applied.requestId)) Offered[GuidOf(applied.asset)] = applied.asset;
        }

        // The asset stays in this Project; it is not sent again by itself.
        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId != null) PathByRequest.Remove(error.requestId);
        }

        private static void Receive(TeamForgeAssetFileDto file)
        {
            if (!IsValid(file))
            {
                TeamForgeDiagnostics.Warning("Rejected an invalid new asset file.");
                return;
            }
            Offered[GuidOf(file.asset)] = file.asset;
            ToMake.Add(file);
        }

        private static string GuidOf(string asset) => asset.Substring(0, 32);

        private static void Make()
        {
            var files = ToMake.FindAll(file => !IsHere(GuidOf(file.asset)));
            ToMake.Clear();
            var paths = new List<string>();
            foreach (var file in files)
            {
                try
                {
                    EnsureFolder(file.path.Substring(0, file.path.LastIndexOf('/')));
                    var path = File.Exists(file.path) || File.Exists(file.path + ".meta") ? AssetDatabase.GenerateUniqueAssetPath(file.path) : file.path;
                    _known?.Add(GuidOf(file.asset));
                    // Unity writes the rest of the .meta file itself.
                    File.WriteAllText(path + ".meta", $"fileFormatVersion: 2\nguid: {GuidOf(file.asset)}\nNativeFormatImporter:\n" +
                        $"  externalObjects: {{}}\n  mainObjectFileID: {file.asset.Substring(33)}\n");
                    File.WriteAllText(path, file.text);
                    paths.Add(path);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    TeamForgeDiagnostics.Warning($"A teammate's new asset '{file.path}' could not be written: {exception.Message}");
                }
            }
            if (paths.Count == 0) return;
            AssetDatabase.StartAssetEditing();
            try { foreach (var path in paths) AssetDatabase.ImportAsset(path); }
            finally { AssetDatabase.StopAssetEditing(); }
            TeamForgeDiagnostics.Info($"Added {paths.Count} asset(s) a teammate made: {string.Join(", ", paths)}");
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            var end = folder.LastIndexOf('/');
            if (end < 0) return;
            EnsureFolder(folder.Substring(0, end));
            AssetDatabase.CreateFolder(folder.Substring(0, end), folder.Substring(end + 1));
        }

        // Checked again although the Coordinator did: this is written into the user's own Project.
        internal static bool IsValid(TeamForgeAssetFileDto file) => file != null && IsValid(file.asset, file.path, file.text);

        private static bool IsValid(AssetFileMessage message) => IsValid(message.asset, message.path, message.text);

        private static bool IsValid(string asset, string path, string text)
        {
            if (string.IsNullOrEmpty(asset) || !TeamForgeAssetReference.IsValidOrEmpty(asset) || !IsNewAssetPath(path) ||
                text == null || !text.StartsWith(Header, StringComparison.Ordinal)) return false;
            foreach (Match match in Patterns.Object.Matches(text))
                if (!Classes.Contains(match.Groups[1].Value)) return false;
            return Encoding.UTF8.GetByteCount(JsonUtility.ToJson(new TeamForgeAssetFileDto { asset = asset, path = path, text = text })) <= MaximumFileBytes;
        }

        internal static bool IsNewAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaximumPathLength || !Patterns.Extension.IsMatch(path)) return false;
            var names = path.Split('/');
            if (names.Length < 2 || names[0] != "Assets") return false;
            for (var index = 1; index < names.Length; index++)
                if (!Patterns.Segment.IsMatch(names[index]) || Patterns.Reserved.IsMatch(names[index])) return false;
            return true;
        }
    }
}
