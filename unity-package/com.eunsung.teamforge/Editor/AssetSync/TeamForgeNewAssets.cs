using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // A Material, ScriptableObject, Prefab or similar asset someone makes
    // during a Session is made in every teammate's Project too, with the same
    // GUID, so that what uses it works at once (#1143). Anything else that is
    // new, such as a script or a texture, comes with the next Project Baseline.
    // TeamForgeAssetEditService owns the connection and calls this.
    internal static class TeamForgeNewAssets
    {
        // More at once is an imported package or another folder, not something being made.
        private const int MaximumAtOnce = 20;
        private const int MaximumFileBytes = 49152;
        private const int MaximumTextBytes = 1048576;
        private const int MaximumPathLength = 200;
        private const string PrefabExtension = ".prefab";
        private const string Header = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!";

        private static class Patterns
        {
            // Mirror server/src/asset-files.mjs.
            internal static readonly Regex Extension = new Regex(@"\.(?:mat|asset|prefab|physicMaterial|physicsMaterial2D|terrainlayer|lighting)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Segment = new Regex(
                @"\A[^\s.\\/:*?""<>|\p{Cc}](?:[^\\/:*?""<>|\p{Cc}]*[^\s.~\\/:*?""<>|\p{Cc}])?\z", RegexOptions.CultureInvariant);
            internal static readonly Regex Reserved = new Regex(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex YamlObject = new Regex(@"^--- !u!(\S*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            // Components of any type, but no code.
            internal static readonly Regex PrefabClass = new Regex(@"\A(?!115\z)[0-9]{1,10}\z", RegexOptions.CultureInvariant);
        }

        private static readonly HashSet<string> Classes = new HashSet<string>(StringComparer.Ordinal)
            { "21", "114", "134", "62", "1953259897", "850595691" };

        // Every asset under Assets this Project had, or got since. Null outside a Session.
        private static HashSet<string> _known;
        private static DateTime _startedUtc;
        // New assets, and Prefabs changed since, that teammates do not have like this.
        private static readonly HashSet<string> OnlyHere = new HashSet<string>(StringComparer.Ordinal);
        // By GUID, in the order they were made.
        private static readonly Queue<string> ToSend = new Queue<string>();
        private static readonly List<TeamForgeAssetFileDto> ToMake = new List<TeamForgeAssetFileDto>();
        // By GUID: what a teammate who joins later gets, and what it was then.
        private static readonly Dictionary<string, (string Asset, Hash128 Text)> Offered = new Dictionary<string, (string, Hash128)>(StringComparer.Ordinal);
        private static readonly Dictionary<string, (string Guid, Hash128 Text)> SentByRequest = new Dictionary<string, (string, Hash128)>(StringComparer.Ordinal);

        // Hierarchy edits wait for these: they can use what is on its way.
        internal static bool HasUnsent => TeamForgeConnectionService.AssetFilesAvailable && (ToSend.Count != 0 || SentByRequest.Count != 0);

        internal static void Clear()
        {
            _known = null;
            OnlyHere.Clear();
            ToSend.Clear();
            ToMake.Clear();
            Offered.Clear();
            SentByRequest.Clear();
        }

        // What was not answered is asked again: the Coordinator keeps one file of a GUID.
        internal static void Lost()
        {
            foreach (var sent in SentByRequest.Values) ToSend.Enqueue(sent.Guid);
            SentByRequest.Clear();
            ToMake.Clear();
        }

        internal static void Start()
        {
            if (_known != null) return;
            _known = new HashSet<string>(StringComparer.Ordinal);
            _startedUtc = DateTime.UtcNow;
            foreach (var path in AssetDatabase.GetAllAssetPaths())
                if (path.StartsWith("Assets/", StringComparison.Ordinal)) _known.Add(AssetDatabase.AssetPathToGUID(path));
        }

        // True when teammates could not build what this Prefab builds here.
        internal static bool IsPrefabOnlyHere(string path)
        {
            if (OnlyHere.Count == 0) return false;
            if (OnlyHere.Contains(AssetDatabase.AssetPathToGUID(path))) return true;
            return NestedOnlyHere(path) != null;
        }

        // A Prefab or model inside this Prefab. Without a texture or script it
        // still builds the same objects.
        private static string NestedOnlyHere(string path) => Array.Find(AssetDatabase.GetDependencies(path, true), other => other != path &&
            OnlyHere.Contains(AssetDatabase.AssetPathToGUID(other)) && AssetDatabase.GetMainAssetTypeAtPath(other) == typeof(GameObject));

        private sealed class Watcher : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (_known != null) Note(imported, deleted);
            }
        }

        private static bool IsPrefab(string path) => path.EndsWith(PrefabExtension, StringComparison.OrdinalIgnoreCase);

        private static void Note(string[] imported, string[] deleted)
        {
            var made = new List<string>();
            foreach (var path in imported)
            {
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || AssetDatabase.IsValidFolder(path)) continue;
                var guid = AssetDatabase.AssetPathToGUID(path);
                if (_known.Add(guid))
                {
                    OnlyHere.Add(guid);
                    if (Patterns.Extension.IsMatch(path)) made.Add(guid);
                }
                else if (IsPrefab(path) && !OnlyHere.Contains(guid) && IsChanged(path, guid)) OnlyHere.Add(guid);
            }
            if (made.Count > MaximumAtOnce)
                TeamForgeDiagnostics.Warning($"{made.Count} new assets were imported together. Teammates get them with the next Project Baseline.");
            else foreach (var guid in made) ToSend.Enqueue(guid);

            if (deleted.Length == 0 || Offered.Count == 0) return;
            foreach (var guid in new List<string>(Offered.Keys))
            {
                if (IsHere(guid)) continue;
                // Teammates keep theirs; who joins later does not get it any more.
                if (TeamForgeConnectionService.SendAssetFile(Message(Offered[guid].Asset, string.Empty, string.Empty))) Offered.Remove(guid);
            }
        }

        // Unity also imports a Prefab again when something it uses changed.
        private static bool IsChanged(string path, string guid)
        {
            try
            {
                return Offered.TryGetValue(guid, out var offered)
                    ? Hash128.Compute(File.ReadAllText(path)) != offered.Text : File.GetLastWriteTimeUtc(path) > _startedUtc;
            }
            catch (IOException) { return true; }
        }

        private static bool IsHere(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        private static AssetFileMessage Message(string asset, string path, string data) => new AssetFileMessage
        {
            type = "asset_file",
            protocolVersion = TeamForgeProtocol.Version,
            requestId = Guid.NewGuid().ToString("N"),
            userId = TeamForgeConnectionService.Settings.UserId.Trim(),
            asset = asset,
            path = path,
            data = data,
        };

        // Outside Play Mode, once this Session's files are known.
        internal static void Update()
        {
            if (EditorApplication.isUpdating) return;
            if (ToMake.Count != 0) Make();
            if (!TeamForgeConnectionService.AssetFilesAvailable) ToSend.Clear();
            // Each can be used by the next, such as a Material by a Prefab.
            if (ToSend.Count == 0 || SentByRequest.Count != 0) return;
            var guid = ToSend.Dequeue();
            // Deleted again before it was sent.
            if (!IsHere(guid)) return;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (!CanSend(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) return;
            if (IsPrefab(path) && NestedOnlyHere(path) is { } nested)
            {
                if (ToSend.Contains(AssetDatabase.AssetPathToGUID(nested))) ToSend.Enqueue(guid);
                else NotShared(path, $"it uses '{nested}', which teammates do not have yet");
                return;
            }
            var text = File.ReadAllText(path);
            var message = Message(reference, path, Pack(text));
            if (!IsValid(message.asset, message.path, message.data, out _))
            {
                NotShared(path, "only a text asset of moderate size can be");
                return;
            }
            if (TeamForgeConnectionService.SendAssetFile(message)) SentByRequest[message.requestId] = (guid, Hash128.Compute(text));
            else ToSend.Enqueue(guid);
        }

        private static void NotShared(string path, string reason) =>
            TeamForgeDiagnostics.Warning($"The new asset '{path}' is not shared yet: {reason}. Teammates get it with the next Project Baseline.");

        private static bool CanSend(UnityEngine.Object asset) => TeamForgeAssetEdits.IsShareable(asset) ||
            (asset is GameObject && PrefabUtility.GetPrefabAssetType(asset) is PrefabAssetType.Regular or PrefabAssetType.Variant);

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_files_snapshot")
            {
                foreach (var file in TeamForgeProtocol.Deserialize<AssetFilesSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetFileDto>())
                    Receive(file);
            }
            else if (TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json) is { } applied)
            {
                if (applied.connectionId != connection)
                    Receive(new TeamForgeAssetFileDto { asset = applied.asset, path = applied.path, data = applied.data });
                else if (SentByRequest.TryGetValue(applied.requestId, out var sent))
                {
                    SentByRequest.Remove(applied.requestId);
                    Offered[GuidOf(applied.asset)] = (applied.asset, sent.Text);
                    OnlyHere.Remove(GuidOf(applied.asset));
                }
            }
            // A Hierarchy row that comes next can be an instance of one.
            if (ToMake.Count != 0 && !EditorApplication.isUpdating) Make();
        }

        // The asset stays in this Project; it is not sent again by itself.
        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId == null || !SentByRequest.TryGetValue(error.requestId, out var sent)) return;
            SentByRequest.Remove(error.requestId);
            NotShared(AssetDatabase.GUIDToAssetPath(sent.Guid), "the Coordinator did not take it");
        }

        private static void Receive(TeamForgeAssetFileDto file)
        {
            if (!IsValid(file.asset, file.path, file.data, out _)) TeamForgeDiagnostics.Warning("Rejected an invalid new asset file.");
            else ToMake.Add(file);
        }

        private static string GuidOf(string asset) => asset.Substring(0, 32);

        private static void Make()
        {
            var files = ToMake.FindAll(file => !Offered.ContainsKey(GuidOf(file.asset)));
            ToMake.Clear();
            var paths = new List<string>();
            foreach (var file in files)
            {
                var guid = GuidOf(file.asset);
                var text = Unpack(file.data);
                Offered[guid] = (file.asset, Hash128.Compute(text));
                _known?.Add(guid);
                if (IsHere(guid)) continue;
                try
                {
                    EnsureFolder(file.path.Substring(0, file.path.LastIndexOf('/')));
                    var path = File.Exists(file.path) || File.Exists(file.path + ".meta") ? AssetDatabase.GenerateUniqueAssetPath(file.path) : file.path;
                    var importer = IsPrefab(path) ? "PrefabImporter:\n  externalObjects: {}\n"
                        : $"NativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: {file.asset.Substring(33)}\n";
                    File.WriteAllText(path + ".meta", $"fileFormatVersion: 2\nguid: {guid}\n{importer}");
                    File.WriteAllText(path, text);
                    paths.Add(path);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    TeamForgeDiagnostics.Warning($"A teammate's new asset '{file.path}' could not be written: {exception.Message}");
                }
            }
            if (paths.Count == 0) return;
            AssetDatabase.StartAssetEditing();
            try { foreach (var path in paths) AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport); }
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
                Encoding.UTF8.GetByteCount(JsonUtility.ToJson(new TeamForgeAssetFileDto { asset = asset, path = path, data = data })) > MaximumFileBytes) return false;
            text = Unpack(data);
            if (text == null || !text.StartsWith(Header, StringComparison.Ordinal)) return false;
            foreach (Match match in Patterns.YamlObject.Matches(text))
                if (!(IsPrefab(path) ? Patterns.PrefabClass.IsMatch(match.Groups[1].Value) : Classes.Contains(match.Groups[1].Value))) return false;
            return true;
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
