using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;

namespace EunSung.TeamForge
{
    // A folder that someone makes in the Project window during a Session is there for teammates
    // too, also while it is empty, and it is the same one for everyone (#1143): a Sprite Atlas and
    // version control know a folder by its GUID. The Session has them as the values of an asset
    // that no Project has, as with the settings of the Project: "folder.<GUID>" says where it is.
    // One that someone deletes goes for everyone when nothing is in it, and else stays with its files.
    internal static class TeamForgeSharedFolders
    {
        internal const string Reference = "7eaf0e9e1a9e4a3e8d10000000001143:13";
        internal const string Type = "Folders, TeamForge";
        internal const string Prefix = "folder.";
        private const int MaximumFolders = 2000;
        private const int MaximumInMessage = 100;
        private const double RetrySeconds = 1.0;

        // By GUID: where the Session has it.
        private static readonly Dictionary<string, string> Places = new Dictionary<string, string>(StringComparer.Ordinal);
        // The same with what was sent and not answered yet. Empty for a deleted one.
        private static readonly Dictionary<string, string> Sent = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ToSend = new HashSet<string>(StringComparer.Ordinal);
        // Of those: what was sent when the connection went, and can have arrived.
        private static readonly Dictionary<string, string> SentBefore = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ToPlace = new HashSet<string>(StringComparer.Ordinal);
        // Where teammates deleted one.
        private static readonly HashSet<string> ToRemove = new HashSet<string>(StringComparer.Ordinal);
        private static double _nextTry;

        internal static void Clear()
        {
            Lost();
            Places.Clear();
            ToSend.Clear();
            SentBefore.Clear();
            ToPlace.Clear();
            ToRemove.Clear();
            _nextTry = 0;
        }

        // The next snapshot says what arrived. The rest is sent again.
        internal static void Lost()
        {
            ToSend.UnionWith(Sent.Keys);
            foreach (var sent in Sent) SentBefore[sent.Key] = sent.Value;
            Sent.Clear();
        }

        [Serializable]
        internal sealed class Kept
        {
            public List<string> folders = new List<string>();
            public List<string> places = new List<string>();
            public List<string> toSend = new List<string>();
            public List<string> sentBefore = new List<string>();
            public List<string> sentPlaces = new List<string>();
        }

        internal static Kept Keep()
        {
            var kept = new Kept();
            kept.folders.AddRange(Places.Keys);
            kept.places.AddRange(Places.Values);
            kept.toSend.AddRange(ToSend);
            kept.toSend.AddRange(Sent.Keys);
            foreach (var places in new[] { SentBefore, Sent })
            {
                kept.sentBefore.AddRange(places.Keys);
                kept.sentPlaces.AddRange(places.Values);
            }
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            if (kept == null) return;
            for (var index = 0; index < kept.folders.Count; index++) Places[kept.folders[index]] = kept.places[index];
            ToSend.UnionWith(kept.toSend);
            for (var index = 0; index < kept.sentBefore.Count; index++) SentBefore[kept.sentBefore[index]] = kept.sentPlaces[index];
        }

        // Folders that Unity has just imported, renamed or moved, and paths that are gone.
        internal static void Note(IEnumerable<string> imported, string[] deleted)
        {
            foreach (var path in imported)
                if (AssetDatabase.IsValidFolder(path) && AssetDatabase.AssetPathToGUID(path) is { Length: > 0 } guid) ToSend.Add(guid);
            if (deleted.Length == 0) return;
            var gone = new HashSet<string>(deleted, StringComparer.Ordinal);
            // One can be deleted before the answer to its last name has come.
            foreach (var places in new[] { Places, Sent })
                foreach (var place in places)
                    if (gone.Contains(place.Value) && PlaceHere(place.Key) == null) ToSend.Add(place.Key);
        }

        internal static void Update()
        {
            if (ToSend.Count != 0) Send();
            if (ToRemove.Count != 0) RemoveEmpty();
            if (ToPlace.Count == 0 || EditorApplication.timeSinceStartup < _nextTry) return;
            var made = new List<string>();
            // A folder before those in it.
            var toPlace = new List<string>(ToPlace);
            toPlace.Sort((one, other) => Places[one].Length.CompareTo(Places[other].Length));
            ToPlace.Clear();
            foreach (var guid in toPlace)
            {
                try
                {
                    if (WaitsForParent(Places[guid])) ToPlace.Add(guid);
                    else if (Place(guid, Places[guid])) made.Add(Places[guid]);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    TeamForgeDiagnostics.Warning($"The folder '{Places[guid]}' of a teammate could not be made: {exception.Message}");
                }
            }
            if (ToPlace.Count != 0) _nextTry = EditorApplication.timeSinceStartup + RetrySeconds;
            if (made.Count != 0) TeamForgeDiagnostics.Info($"Made or moved {made.Count} folder(s) as a teammate did: {string.Join(", ", made)}");
        }

        private static void RemoveEmpty()
        {
            var paths = new List<string>();
            foreach (var guid in ToRemove)
                if (PlaceHere(guid) is { } path) paths.Add(path);
            ToRemove.Clear();
            // What is in a folder before the folder.
            paths.Sort((one, other) => other.Length.CompareTo(one.Length));
            foreach (var path in paths)
                if (Directory.Exists(path) && Directory.GetFileSystemEntries(path).Length == 0) AssetDatabase.DeleteAsset(path);
        }

        // Before a file goes to teammates, so that they make its folder with the same GUID.
        internal static void ShareFor(string path)
        {
            for (var end = path.LastIndexOf('/'); end > "Assets".Length; end = path.LastIndexOf('/', end - 1))
                if (AssetDatabase.AssetPathToGUID(path.Substring(0, end)) is { Length: > 0 } guid && !Places.ContainsKey(guid) && !Sent.ContainsKey(guid)) ToSend.Add(guid);
            if (ToSend.Count != 0) Send();
        }

        private static void Send()
        {
            var values = new List<TeamForgeComponentValueDto>();
            foreach (var guid in new List<string>(ToSend))
            {
                var path = PlaceHere(guid);
                Places.TryGetValue(guid, out var known);
                if (Sent.TryGetValue(guid, out var sent)) known = sent;
                if (path != null ? path == known || !IsFolderPath(path) || (known == null && Places.Count + Sent.Count >= MaximumFolders) : string.IsNullOrEmpty(known))
                {
                    ToSend.Remove(guid);
                    continue;
                }
                values.Add(new TeamForgeComponentValueDto { path = Prefix + guid, kind = path != null ? TeamForgeComponentEdits.Text : TeamForgeAssetEdits.Gone, value = path ?? string.Empty });
                if (values.Count == MaximumInMessage) break;
            }
            if (values.Count == 0 || !TeamForgeConnectionService.SendAssetEdit(new AssetEditMessage
            {
                type = "asset_edit",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(),
                asset = Reference,
                assetType = Type,
                values = values.ToArray(),
                listSizes = Array.Empty<TeamForgeComponentValueDto>(),
            })) return;
            foreach (var value in values)
            {
                var guid = value.path.Substring(Prefix.Length);
                Sent[guid] = value.value;
                ToSend.Remove(guid);
                SentBefore.Remove(guid);
            }
        }

        // What the Session has, from a teammate or as the answer to what was sent here.
        internal static void OnShared(TeamForgeAssetEditDto edit, bool isOwn)
        {
            foreach (var value in edit.values)
            {
                if (!value.path.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                var guid = value.path.Substring(Prefix.Length);
                if (!TeamForgeMediaFiles.IsGuid(guid) || (value.kind != TeamForgeAssetEdits.Gone && !IsFolderPath(value.value))) continue;
                if (isOwn && Sent.TryGetValue(guid, out var sent) && sent == value.value) Sent.Remove(guid);
                ToPlace.Remove(guid);
                ToRemove.Remove(guid);
                // Whether that arrived or not, what this user did last goes out. Not when a teammate did something with it since.
                if (!isOwn && SentBefore.Remove(guid, out var arrived) && value.value != arrived &&
                    value.value != (Places.TryGetValue(guid, out var before) ? before : string.Empty)) ToSend.Remove(guid);
                if (value.kind == TeamForgeAssetEdits.Gone) Places.Remove(guid);
                else Places[guid] = value.value;
                // What this user did with it since goes out next, and is what counts then.
                if (isOwn || ToSend.Contains(guid) || Sent.ContainsKey(guid)) continue;
                (value.kind == TeamForgeAssetEdits.Gone ? ToRemove : ToPlace).Add(guid);
            }
        }

        // One that is empty here because its files went elsewhere can still be there for teammates.
        internal static bool IsShared(string folder) => Places.ContainsValue(folder);

        // Whether a folder that it goes into is still at an earlier place here. That one goes with the
        // moves of its files (TeamForgeAssetMoves), and only to where there is nothing yet.
        private static bool WaitsForParent(string path)
        {
            for (var folder = ParentOf(path); folder != "Assets" && !Directory.Exists(folder); folder = ParentOf(folder))
                foreach (var place in Places)
                    if (place.Value == folder && PlaceHere(place.Key) != null) return true;
            return false;
        }

        // Null for one that is not here. Unity still says where a deleted one was, and another can be there now.
        private static string PlaceHere(string guid) => AssetDatabase.GUIDToAssetPath(guid) is { Length: > 0 } path &&
            AssetDatabase.IsValidFolder(path) && AssetDatabase.AssetPathToGUID(path) == guid ? path : null;

        private static string ParentOf(string path) => path.Substring(0, path.LastIndexOf('/'));

        // False when it is there already, or stays as it is here.
        private static bool Place(string guid, string path)
        {
            if (Directory.Exists(path) || File.Exists(path)) return false;
            var here = PlaceHere(guid);
            if (here == null)
            {
                TeamForgeNewAssets.EnsureFolder(path);
                return true;
            }
            // One with files goes with them.
            foreach (var file in Directory.EnumerateFiles(here, "*", SearchOption.AllDirectories))
                if (!file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) return false;
            if (path.StartsWith(here + "/", StringComparison.Ordinal)) return false;
            TeamForgeNewAssets.EnsureFolder(ParentOf(path));
            return AssetDatabase.MoveAsset(here, path).Length == 0;
        }

        // Makes the folder that teammates have at this path. False when there is none, or it is elsewhere here.
        internal static bool TryMake(string folder)
        {
            string guid = null;
            // Two people can have made one at the same time.
            foreach (var place in Places)
                if (place.Value == folder && (guid == null || string.CompareOrdinal(place.Key, guid) < 0)) guid = place.Key;
            if (guid == null || PlaceHere(guid) != null || Directory.Exists(folder) || File.Exists(folder + ".meta")) return false;
            File.WriteAllText(folder + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            Directory.CreateDirectory(folder);
            AssetDatabase.ImportAsset(folder);
            return true;
        }

        private static bool IsFolderPath(string path) => TeamForgeNewAssets.IsAssetPath(path) && TeamForgeMediaFiles.IsPortablePath(path + "/");
    }
}
