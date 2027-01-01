using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // An image, sound, model or font someone puts into the Project during a
    // Session, or replaces, or gives other import settings, comes to the same
    // place with the same GUID and settings in every teammate's Project (#1143).
    // Only what a file is travels with the shared state. Its contents go up and
    // come down in chunks, one at a time, so that moves and other edits go in
    // between. A Terrain, NavMesh or other data goes the same way each time it is saved.
    // As with Prefabs, the first version made from another stays, and
    // a file that was changed here too gets the work of both, or is kept as a copy. A script goes the same way,
    // but nothing of a teammate's comes here before the user takes it in TeamForgeSharedScripts.
    // TeamForgeNewAssets notices the files and calls this.
    internal static partial class TeamForgeMediaAssets
    {
        private const int MaximumStateBytes = 49152;
        private const long MaximumFileBytes = 1073741824;
        private const int FilesReadAtOnce = 32;
        private const long BytesReadAtOnce = 33554432;
        private const int SmallestChunk = 16384;
        private const int FirstChunk = 65536;
        private const double QuickSeconds = 0.1;
        private const double SlowSeconds = 0.25;
        private const double RetrySeconds = 1.0;
        // Nobody can work while Unity imports. While more files come, it pauses this many times as long as that took.
        private const double WorkPerImport = 4.0;
        // But what a teammate just saved should not take minutes because a pack is on its way.
        private const double LongestImportPause = 30.0;
        // Another program, such as a virus scanner, can have a file open for a moment.
        private const int MaximumTries = 10;
        internal const int MaximumSeenBytes = 1048576;
        // Of a model that is looked through for the names of its pictures.
        private const long MaximumNamingBytes = 268435456;
        private const int BytesInMegabyte = 1048576;
        // Kept when scripts compile or the connection drops, to go on from there.
        private const string Folder = "Library/TeamForge/Media";
        private const string Discarded = "Library/TeamForge/Discarded-";

        private sealed class SharedFile
        {
            // The version as the Session names it, and as this Project has it:
            // Unity can write a .meta file a little differently here.
            internal string Hash;
            internal string Here;
            // Sent or received in this Session. One that was only read when it began can be another than everyone has.
            internal bool IsInStep;
            // Its contents are kept, to tell later what was painted or written in it since.
            internal bool HasBase;
        }

        private sealed class Sent
        {
            internal string Guid;
            internal string Path;
            internal TeamForgeMediaFiles.Version Version;
            internal string RequestId;
            // Where the Coordinator wants to go on, or -1 while it is its turn.
            internal long Offset = -1;
        }

        private sealed class Wanted
        {
            internal TeamForgeAssetMediaDto File;
            internal string Meta;
            internal string Hash;
            // What this Project has in its place, once it was read.
            internal TeamForgeMediaFiles.Version Own;
            internal bool HasContents;
            internal bool WasDamaged;
            // What there is of it to look at, in memory only, once the user asked.
            internal MemoryStream Seen;
            // The one here whose changes are in a copy already, if it had any.
            internal string SafeStamp;
            // What was painted on the one here, for when this one is in its place.
            internal TeamForgeTerrainMerge.Work Painted;
            // This one with what was written in the one here.
            internal byte[] Merged;
            internal string MergedMeta;
            internal int Tries;
            internal bool IsToldOfPackage;
            // The place it should have, where another file is, and the one it got.
            internal (string Place, string Path)? Renamed;
            internal bool IsCode => TeamForgeMediaFiles.IsCode(File.path, Meta);
        }

        // How large a chunk may be, one way. Larger on a quick connection, and
        // never one that holds up a move for long.
        private sealed class Pace
        {
            private int _bytes = FirstChunk;
            private double _askedAt;

            internal int Bytes => Math.Min(_bytes, TeamForgeConnectionService.MaxAssetMediaChunkBytes);

            internal void Asked() => _askedAt = EditorApplication.timeSinceStartup;

            internal void Answered()
            {
                var seconds = EditorApplication.timeSinceStartup - _askedAt;
                if (seconds < QuickSeconds) _bytes = Math.Max(SmallestChunk, Math.Min(_bytes * 2, TeamForgeConnectionService.MaxAssetMediaChunkBytes));
                else if (seconds > SlowSeconds) _bytes = Math.Max(SmallestChunk, _bytes / 2);
            }
        }

        private static bool _isOn;
        // Scripts too. Also known while the connection is away, as after each compile.
        private static bool _hasScripts;
        // By GUID.
        private static readonly Dictionary<string, SharedFile> Shared = new Dictionary<string, SharedFile>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Stamps = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> InSession = new HashSet<string>(StringComparer.Ordinal);
        // The names of pictures and .mtl files that came, for the models that were here before them.
        private static readonly HashSet<string> NewToModels = new HashSet<string>(StringComparer.Ordinal);
        // Made since this Session began, and not shared yet.
        private static readonly HashSet<string> Fresh = new HashSet<string>(StringComparer.Ordinal);
        // Changed before TeamForge had read what they were.
        private static readonly HashSet<string> Unknown = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Changed = new HashSet<string>(StringComparer.Ordinal);
        // Those that go to everyone again although nothing in them changed.
        private static readonly HashSet<string> Back = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> Noted = new List<string>();
        private static readonly HashSet<string> Importing = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> ToRead = new List<string>();
        private static readonly List<string> ToReadLater = new List<string>();
        private static readonly List<(string Guid, TeamForgeMediaFiles.Version Version)> ToSend = new List<(string, TeamForgeMediaFiles.Version)>();
        private static readonly List<string> ToTakeBack = new List<string>();
        // Without an answer yet, by GUID, the version that was sent, and the one that was deleted.
        // When the connection is lost, the next snapshot says whether it arrived.
        private static readonly Dictionary<string, string> Unanswered = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> TakenBack = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Wanted> ToGet = new Dictionary<string, Wanted>(StringComparer.Ordinal);
        private static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
        private static Task<List<(string Guid, string Path, TeamForgeMediaFiles.Version Version, bool HasBase)>> _reading;
        private static Task<bool> _check;
        private static Wanted _checked;
        private static Sent _sent;
        private static Wanted _getting;
        private static string _getRequestId;
        private static long _getOffset;
        private static bool _isGettingToSee;
        private static bool _isDownloadsTurn;
        private static readonly Pace Up = new Pace();
        private static readonly Pace Down = new Pace();
        private static double _nextMessage;
        private static double _nextRead;
        private static double _nextImport;
        private static double _nextImportWhileMoreComes;
        // One arrived or never will, so what waited for it can go on.
        private static bool _isReleaseDue;

        // Those that change as a whole.
        private static readonly HashSet<string> DataTypes = new HashSet<string>(StringComparer.Ordinal)
            { "TerrainData", "NavMeshData", "Mesh", "Texture2D", "Texture2DArray", "Texture3D", "Cubemap", "LightingDataAsset", "OcclusionCullingData" };

        // By name: a Project can be without the modules of these.
        private static bool IsMedia(string path) => TeamForgeMediaFiles.IsMedia(path) && (!TeamForgeMediaFiles.IsData(path) || IsData(path)) &&
            (_hasScripts || !TeamForgeMediaFiles.IsCode(path));

        internal static bool IsData(string path) => DataTypes.Contains(TypeNameOf(path)) || TeamForgeFontAssets.IsBaked(path);

        // Unity has no C# class for occlusion culling, and then says Object.
        internal static string TypeNameOf(string path) => !(AssetDatabase.GetMainAssetTypeAtPath(path) is { } type) ? string.Empty
            : type != typeof(UnityEngine.Object) ? type.Name
            : AssetDatabase.LoadMainAssetAtPath(path) is { } asset && asset != null ? ObjectNames.GetClassName(asset) : string.Empty;

        internal static bool IsAnyInSession => InSession.Count != 0;
        internal static bool IsInSession(string guid) => InSession.Contains(guid);

        // Teammates have it, in this version or in an earlier one.
        internal static bool IsShared(string guid) => Shared.ContainsKey(guid);
        // Made in this Session, and no teammate has it or is about to.
        internal static bool IsUnshared(string guid) => Fresh.Contains(guid) && !Shared.ContainsKey(guid) && !ToGet.ContainsKey(guid) && _sent?.Guid != guid;
        // To teammates, or a newer one of theirs to here.
        internal static bool IsOnItsWay(string guid) => ToGet.ContainsKey(guid) || Changed.Contains(guid) || Noted.Contains(guid) ||
            _sent?.Guid == guid || ToSend.Exists(file => file.Guid == guid);

        // A bulk selection checks many GUIDs; collect the current queue once.
        internal static void CollectPendingGuids(HashSet<string> pending)
        {
            pending.UnionWith(ToGet.Keys);
            pending.UnionWith(Changed);
            pending.UnionWith(Noted);
            if (_sent != null) pending.Add(_sent.Guid);
            foreach (var file in ToSend) pending.Add(file.Guid);
        }

        internal static bool IsAnyModelOnItsWay
        {
            get
            {
                bool IsModel(string guid) => TeamForgeMediaFiles.IsModel(AssetDatabase.GUIDToAssetPath(guid));
                foreach (var guid in Changed) if (IsModel(guid)) return true;
                return (_sent != null && IsModel(_sent.Guid)) || ToSend.Exists(file => IsModel(file.Guid));
            }
        }

        // True while `text` names a model that is not here yet. Without a
        // texture or sound, a Prefab builds the same objects.
        internal static bool IsModelWaited(string text)
        {
            if (ToGet.Count == 0 || text == null) return false;
            foreach (var wanted in ToGet.Values)
                if (TeamForgeMediaFiles.IsModel(wanted.File.path) && text.Contains(wanted.File.asset) && !LacksPackage(wanted)) return true;
            return false;
        }

        internal static bool IsModelWaited(HashSet<string> guids)
        {
            foreach (var guid in guids) if (ToGet.TryGetValue(guid, out var wanted) && TeamForgeMediaFiles.IsModel(wanted.File.path) && !LacksPackage(wanted)) return true;
            return false;
        }

        // Unity would import it as a file of no kind, and its settings would be lost for everyone once the package is here.
        private static bool LacksPackage(Wanted wanted) => TeamForgeMediaFiles.PackageImporterOf(wanted.File.path) is { } script && AssetDatabase.GUIDToAssetPath(script).Length == 0;

        // The path of a teammate's file that waits for its package. Null when it does not.
        internal static string PathWithoutPackage(string guid) => ToGet.TryGetValue(guid, out var wanted) && LacksPackage(wanted) ? PlaceOf(wanted) : null;

        internal static void Clear()
        {
            Forget();
            try
            {
                if (Directory.Exists(Folder)) Directory.Move(Folder, Discarded + Guid.NewGuid().ToString("N"));
                // It can hold a copy of every script. Nobody waits until those are gone, and what an Editor that closed left goes too.
                var parent = Path.GetFullPath(Path.GetDirectoryName(Folder));
                var name = Path.GetFileName(Discarded) + "*";
                if (Directory.Exists(parent) && Directory.GetDirectories(parent, name).Length != 0)
                    Task.Run(() => { foreach (var left in Directory.GetDirectories(parent, name)) Discard(left); });
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { Discard(Folder); }
        }

        private static void Discard(string folder)
        {
            try { Directory.Delete(folder, true); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        private static void Forget()
        {
            Lost();
            _isOn = false;
            _hasScripts = false;
            TeamForgeSharedScripts.Taken.Clear();
            _reading = null;
            Shared.Clear();
            Stamps.Clear();
            InSession.Clear();
            NewToModels.Clear();
            Fresh.Clear();
            Unknown.Clear();
            Changed.Clear();
            Back.Clear();
            Noted.Clear();
            ToRead.Clear();
            ToReadLater.Clear();
            ToSend.Clear();
            ToTakeBack.Clear();
            Unanswered.Clear();
            TakenBack.Clear();
            Notices.Clear();
        }

        // All that the Session has came. From now on the same file is news again, as when a teammate brings back what both deleted.
        internal static void ForgetUnanswered()
        {
            Unanswered.Clear();
            TakenBack.Clear();
        }

        // What teammates have comes again with the next snapshot.
        internal static void Lost()
        {
            if (_sent != null)
            {
                ToSend.Insert(0, (_sent.Guid, _sent.Version));
                Unanswered[_sent.Guid] = _sent.Version.Hash;
            }
            _sent = null;
            _getting = null;
            _check = null;
            _checked = null;
            ToGet.Clear();
        }

        [Serializable]
        internal sealed class Kept
        {
            public bool isOn;
            public bool hasScripts;
            public List<string> taken = new List<string>();
            public List<string> inStep = new List<string>();
            public List<string> withBase = new List<string>();
            public List<string> toTakeBack = new List<string>();
            public List<string> shared = new List<string>();
            public List<string> hashes = new List<string>();
            public List<string> here = new List<string>();
            public List<string> stamped = new List<string>();
            public List<string> stamps = new List<string>();
            public List<string> inSession = new List<string>();
            public List<string> newToModels = new List<string>();
            public List<string> fresh = new List<string>();
            public List<string> unknown = new List<string>();
            public List<string> changed = new List<string>();
            public List<string> back = new List<string>();
            public List<string> toRead = new List<string>();
            public List<string> unanswered = new List<string>();
            public List<string> unansweredHashes = new List<string>();
            public List<string> takenBack = new List<string>();
            public List<string> takenBackHashes = new List<string>();
        }

        internal static Kept Keep()
        {
            if (_sent != null) Unanswered[_sent.Guid] = _sent.Version.Hash;
            var kept = new Kept { isOn = _isOn, hasScripts = _hasScripts };
            kept.taken.AddRange(TeamForgeSharedScripts.Taken);
            kept.toTakeBack.AddRange(ToTakeBack);
            kept.unanswered.AddRange(Unanswered.Keys);
            kept.unansweredHashes.AddRange(Unanswered.Values);
            kept.takenBack.AddRange(TakenBack.Keys);
            kept.takenBackHashes.AddRange(TakenBack.Values);
            foreach (var pair in Shared)
            {
                kept.shared.Add(pair.Key);
                kept.hashes.Add(pair.Value.Hash);
                kept.here.Add(pair.Value.Here);
                if (pair.Value.IsInStep) kept.inStep.Add(pair.Key);
                if (pair.Value.HasBase) kept.withBase.Add(pair.Key);
            }
            kept.stamped.AddRange(Stamps.Keys);
            kept.stamps.AddRange(Stamps.Values);
            kept.inSession.AddRange(InSession);
            kept.newToModels.AddRange(NewToModels);
            kept.fresh.AddRange(Fresh);
            kept.unknown.AddRange(Unknown);
            kept.changed.AddRange(Changed);
            kept.back.AddRange(Back);
            if (_sent != null) kept.changed.Add(_sent.Guid);
            foreach (var file in ToSend) kept.changed.Add(file.Guid);
            // Also those being read right now.
            foreach (var guid in Stamps.Keys) if (!Shared.ContainsKey(guid)) kept.toRead.Add(guid);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            Forget();
            if (kept == null || !kept.isOn) return;
            _isOn = true;
            _hasScripts = kept.hasScripts;
            TeamForgeSharedScripts.Taken.UnionWith(kept.taken);
            for (var index = 0; index < kept.shared.Count; index++)
                Shared[kept.shared[index]] = new SharedFile { Hash = kept.hashes[index], Here = kept.here[index] };
            foreach (var guid in kept.inStep) Shared[guid].IsInStep = true;
            foreach (var guid in kept.withBase) Shared[guid].HasBase = true;
            ToTakeBack.AddRange(kept.toTakeBack);
            for (var index = 0; index < kept.unanswered.Count; index++) Unanswered[kept.unanswered[index]] = kept.unansweredHashes[index];
            for (var index = 0; index < kept.takenBack.Count; index++) TakenBack[kept.takenBack[index]] = kept.takenBackHashes[index];
            for (var index = 0; index < kept.stamped.Count; index++) Stamps[kept.stamped[index]] = kept.stamps[index];
            InSession.UnionWith(kept.inSession);
            if (kept.newToModels != null) NewToModels.UnionWith(kept.newToModels);
            Fresh.UnionWith(kept.fresh);
            Unknown.UnionWith(kept.unknown);
            Changed.UnionWith(kept.changed);
            if (kept.back != null) Back.UnionWith(kept.back);
            ToRead.AddRange(Changed);
            ToRead.AddRange(kept.toRead);
        }

        internal static void Start()
        {
            _isOn = TeamForgeConnectionService.AssetMediaAvailable;
            _hasScripts = TeamForgeConnectionService.AssetScriptsAvailable;
        }

        // The same Session again, now with a Coordinator that takes scripts.
        internal static void Resume()
        {
            if (!_isOn || _hasScripts || !TeamForgeConnectionService.AssetScriptsAvailable) return;
            _hasScripts = true;
            foreach (var path in AssetDatabase.GetAllAssetPaths())
                if (path.StartsWith("Assets/", StringComparison.Ordinal) && TeamForgeMediaFiles.IsCode(path)) Track(AssetDatabase.AssetPathToGUID(path), path);
        }

        // One this Project had when the Session began. It is read little by
        // little, so that a change can say what it was made from.
        internal static void Track(string guid, string path)
        {
            if (!_isOn || Shared.ContainsKey(guid) || !IsMedia(path)) return;
            Stamps[guid] = TeamForgeMediaFiles.StampOf(path);
            ToRead.Add(guid);
        }

        // A Terrain, for example, that Unity is about to save before its turn came.
        internal static void ReadBeforeSave(string guid, string path)
        {
            if (!_isOn || Shared.ContainsKey(guid) || Changed.Contains(guid) || ToGet.ContainsKey(guid) || Unknown.Contains(guid) || Fresh.Contains(guid) ||
                !Stamps.ContainsKey(guid) || !TeamForgeMediaFiles.IsData(path) || new FileInfo(path).Length > TeamForgeConnectionService.MaxAssetMediaFileBytes) return;
            if (TeamForgeMediaFiles.Read(path) is { } version)
                NoteRead(guid, path, version, KeepsBase(path) && TryKeepBase(BaseOf(guid), path));
        }

        // False for a file that is none of these.
        internal static bool Note(string guid, string path, bool isNew)
        {
            if (Importing.Contains(guid)) return true;
            if (!IsMedia(path)) return false;
            if (!_isOn) return false;
            // Unity also imports a file again for another platform, for example.
            var stamp = TeamForgeMediaFiles.StampOf(path);
            if (!isNew && Stamps.TryGetValue(guid, out var before) && before == stamp) return true;
            Stamps[guid] = stamp;
            if (isNew)
            {
                Fresh.Add(guid);
                // Out of the trash again, it is listed again when it cannot be shared.
                Notices.Remove(guid);
            }
            TeamForgeNewAssets.SetOnlyHere(guid, true);
            if (Fresh.Contains(guid) || Shared.ContainsKey(guid) || ToGet.ContainsKey(guid)) Noted.Add(guid);
            else if (Unknown.Add(guid)) NotShared(guid, path, TeamForgeNewAssets.ChangedTooSoon);
            return true;
        }

        // A new ScriptableObject too large for a message, such as a font for TextMesh Pro. Only
        // this first file goes: its values change one by one after that.
        internal static bool ShareOnce(string guid, string path)
        {
            if (!_isOn || !TeamForgeMediaFiles.IsData(path) || Shared.ContainsKey(guid)) return false;
            Fresh.Add(guid);
            Changed.Add(guid);
            ToRead.Add(guid);
            return true;
        }

        // Someone deleted it, and now it is back or used again, as it is here. False for a file that is none of these.
        internal static bool ShareAgain(string guid, string path)
        {
            if (!_isOn || !IsMedia(path)) return false;
            ToTakeBack.Remove(guid);
            // Otherwise a teammate's newer version is on its way.
            if (ToGet.ContainsKey(guid)) return true;
            Back.Add(guid);
            Changed.Add(guid);
            ToRead.Insert(0, guid);
            TeamForgeNewAssets.SetOnlyHere(guid, true);
            return true;
        }

        // One of these files that had to wait. False for any other.
        internal static bool SendAgain(string guid)
        {
            if (!Shared.ContainsKey(guid)) return false;
            Changed.Add(guid);
            ToRead.Add(guid);
            return true;
        }

        // What this user painted in a Terrain, for example, is still to be sent, also when it was saved just now.
        internal static bool IsUnsentData(string guid, string path) => Shared.TryGetValue(guid, out var shared) && TeamForgeMediaFiles.IsData(path) &&
            TeamForgeMediaFiles.Read(path)?.Hash != shared.Here;

        // As a teammate did.
        internal static void NoteMoved(string guid, string path, string stampBefore)
        {
            if (!Stamps.TryGetValue(guid, out var stamp) || stamp != stampBefore) return;
            Stamps[guid] = TeamForgeMediaFiles.StampOf(path);
            // Unity writes the new name into such a file.
            if (Shared.TryGetValue(guid, out var shared) && TeamForgeMediaFiles.IsData(path) && TeamForgeMediaFiles.Read(path) is { } version) shared.Here = version.Hash;
        }

        internal static void SendNoted()
        {
            var admitted = TeamForgeNewAssets.AdmitMediaImports(Noted, TeamForgeNewAssets.MaximumAtOnce,
                guid => Shared.ContainsKey(guid) || ToGet.ContainsKey(guid));
            // Keep the ordinary path's Changed flag and inbound conflict handling:
            // NoteRead stores a local version instead of sending it while ToGet owns the GUID.
            QueueImports(admitted);
            Noted.Clear();
        }

        internal static bool CanQueueDeferred(string guid, string path) => _isOn && Fresh.Contains(guid) &&
            !ToGet.ContainsKey(guid) && TeamForgeMediaFiles.IsMediaPath(path) && IsMedia(path);

        internal static void QueueImports(List<string> files)
        {
            if (files.Count == 0) return;
            Changed.UnionWith(files);
            ToRead.InsertRange(0, files);
        }

        // The user deleted it while a teammate's newer version was on its way, and that one
        // is not to bring it back. The teammate still has it, and is asked about it.
        internal static void StopGetting(string guid)
        {
            if (!ToGet.TryGetValue(guid, out var wanted) || TeamForgeNewAssets.IsHere(guid)) return;
            NoLongerGet(guid);
            Remove(wanted);
            TeamForgeSharedScripts.Taken.Remove(VersionOf(wanted));
            Shared[guid] = new SharedFile { Hash = wanted.Hash, Here = wanted.Hash, IsInStep = true };
            _isReleaseDue = true;
        }

        // Teammates keep theirs; who joins later does not get it any more. One
        // that never came here was not deleted here either.
        internal static void NoteDeleted()
        {
            foreach (var guid in InSession)
                if (Shared.ContainsKey(guid) && !TeamForgeNewAssets.IsHere(guid) && !ToGet.ContainsKey(guid) && !ToTakeBack.Contains(guid)) ToTakeBack.Add(guid);
        }

        // Once for each file.
        private static void NotShared(string guid, string path, (string English, string Korean) reason)
        {
            if (Notices.Add(guid)) TeamForgeNewAssets.NotShared(path, reason);
        }

        internal static void Update()
        {
            if (!TeamForgeConnectionService.AssetMediaAvailable) return;
            var now = EditorApplication.timeSinceStartup;
            Read(now);
            FinishCheck();
            if (now >= _nextMessage && (_isDownloadsTurn ? Get() || Send() : Send() || Get()))
            {
                _isDownloadsTurn = !_isDownloadsTurn;
                // A tenth of a second by default: a sixth of what the Coordinator takes from one Editor. Half of that while little else goes out.
                var limit = TeamForgeConnectionService.ServerRateLimitPerSecond;
                _nextMessage = now + (limit > 0 ? Math.Max(0.05, (TeamForgeConnectionService.HasRoomForFiles ? 3.0 : 6.0) / limit) : 0.1);
            }
            Import(now);
            ImportModelsAgain();
            if (!_isReleaseDue) return;
            _isReleaseDue = false;
            TeamForgeNewAssets.MediaSettled();
            TeamForgeNewAssets.MakeWaiting();
            TeamForgeConnectionService.ReleaseHeldForAssets();
        }

        private static bool NeedsReading(string guid) => TeamForgeNewAssets.IsHere(guid) &&
            (Changed.Contains(guid) || (ToGet.TryGetValue(guid, out var wanted) ? wanted.Own == null
                : !Shared.ContainsKey(guid) && !Fresh.Contains(guid) && !Unknown.Contains(guid)));

        private static void Read(double now)
        {
            if (_reading != null)
            {
                if (!_reading.IsCompleted) return;
                var done = _reading;
                _reading = null;
                if (done.Status == TaskStatus.RanToCompletion)
                    foreach (var file in done.Result)
                        // Saved while it was read: this is what it was before.
                        if (file.Version != null && Changed.Contains(file.Guid) && TeamForgeMediaFiles.StampOf(file.Path) != file.Version.Stamp) ToRead.Add(file.Guid);
                        else NoteRead(file.Guid, file.Path, file.Version, file.HasBase);
            }
            if (now >= _nextRead)
            {
                _nextRead = now + RetrySeconds;
                ToRead.InsertRange(0, ToReadLater);
                ToReadLater.Clear();
            }
            var files = new List<(string Guid, string Path, bool KeepsBase)>();
            for (long bytes = 0; ToRead.Count != 0 && files.Count < FilesReadAtOnce && bytes < BytesReadAtOnce;)
            {
                var guid = ToRead[0];
                ToRead.RemoveAt(0);
                if (!NeedsReading(guid))
                {
                    // Deleted again before it was read.
                    if (Changed.Remove(guid)) TeamForgeNewAssets.MediaSettled();
                    continue;
                }
                if (files.Exists(file => file.Guid == guid)) continue;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var size = new FileInfo(path).Length;
                // One this large cannot be shared, nor what replaces it told from it.
                if (!Changed.Contains(guid) && !ToGet.ContainsKey(guid) && size > TeamForgeConnectionService.MaxAssetMediaFileBytes) continue;
                files.Add((guid, path, !Changed.Contains(guid) && !ToGet.ContainsKey(guid) && KeepsBase(path)));
                bytes += size;
            }
            if (files.Count == 0) return;
            var project = Directory.GetCurrentDirectory();
            _reading = Task.Run(() => files.ConvertAll(file =>
            {
                var path = Path.Combine(project, file.Path);
                var version = TeamForgeMediaFiles.Read(path);
                return (file.Guid, file.Path, version, version != null && file.KeepsBase &&
                    TryKeepBase(Path.Combine(project, BaseOf(file.Guid)), path) && TeamForgeMediaFiles.StampOf(path) == version.Stamp);
            }));
        }

        // The version of a Terrain or text that this Project and the Session last had in common.
        private static string BaseOf(string guid) => Folder + "/base-" + guid;

        // What two people did to one of these can be put together.
        private static bool KeepsBase(string path) => TeamForgeTextMerge.Takes(path)
            ? new FileInfo(path) is { Exists: true } file && file.Length <= TeamForgeTextMerge.MaximumBytes
            : TypeNameOf(path) == TeamForgeTerrainMerge.TypeName;

        private static bool TryKeepBase(string kept, string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(kept));
                // A copy has the time of what it was made from.
                var (now, before) = (new FileInfo(path), new FileInfo(kept));
                if (!before.Exists || before.Length != now.Length || before.LastWriteTimeUtc != now.LastWriteTimeUtc) File.Copy(path, kept, true);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                return false;
            }
        }

        // After it was sent or received, and before anyone changes it again.
        private static void KeepBase(string guid, string path, string stamp)
        {
            Shared[guid].HasBase = KeepsBase(path) && TeamForgeMediaFiles.StampOf(path) == stamp && TryKeepBase(BaseOf(guid), path);
        }

        private static void NoteRead(string guid, string path, TeamForgeMediaFiles.Version version, bool hasBase)
        {
            if (version == null)
            {
                // Still being written.
                ToReadLater.Add(guid);
                return;
            }
            var isChanged = Changed.Remove(guid);
            var isWanted = ToGet.TryGetValue(guid, out var wanted);
            // Written since the Session began, and Unity did not notice yet. Then it is not what everyone has.
            if (!isWanted && !isChanged && !(Stamps.TryGetValue(guid, out var stamp) && stamp == version.Stamp)) return;
            Stamps[guid] = version.Stamp;
            if (isWanted)
            {
                wanted.Own = version;
                if (isChanged && IsUpToUser(wanted)) TeamForgeAssetEditService.Notice("script " + guid,
                    $"What you change in '{path}' is not sent now, because a teammate's version of it waits in the TeamForge window. When you get it, it has the work of both, or yours is kept as a copy where both changed the same lines.",
                    $"'{path}'에서 바꾼 것은 지금 보내지 않습니다. 팀원이 보낸 버전이 TeamForge 창에서 기다리고 있습니다. 그 버전을 받으면 두 사람이 한 것을 합치고, 같은 줄을 고쳤으면 내 것은 사본으로 남깁니다.");
            }
            else if (!isChanged)
            {
                if (!Shared.ContainsKey(guid) && !Unknown.Contains(guid)) Shared[guid] = new SharedFile { Hash = version.Hash, Here = version.Hash, HasBase = hasBase };
            }
            else if (Shared.TryGetValue(guid, out var shared) && shared.Here == version.Hash && !Back.Contains(guid))
            {
                ToSend.RemoveAll(file => file.Guid == guid);
                if (!IsOnItsWay(guid)) TeamForgeNewAssets.SetOnlyHere(guid, false);
                TeamForgeNewAssets.MediaSettled();
            }
            else if (ReasonNotToShare(guid, path, version) is { } reason)
            {
                NotShared(guid, path, reason);
                TeamForgeNewAssets.MediaSettled();
            }
            else if (Shared.ContainsKey(guid) && TeamForgeMediaFiles.IsModel(path) && TeamForgeHierarchySyncService.IsPlacedInClosedScene(path))
            {
                TeamForgeNewAssets.WaitForScene(guid, path);
                TeamForgeNewAssets.MediaSettled();
            }
            else
            {
                ToSend.RemoveAll(file => file.Guid == guid);
                ToSend.Add((guid, version));
            }
        }

        private static (string English, string Korean)? ReasonNotToShare(string guid, string path, TeamForgeMediaFiles.Version version)
        {
            if (!TeamForgeMediaFiles.IsMediaPath(path)) return ("it has a name or folder that is left out, or that not every computer takes", "공유하지 않는 이름이나 폴더이거나, 모든 컴퓨터에서 쓸 수 있는 이름이 아닙니다");
            if (version.Size > TeamForgeConnectionService.MaxAssetMediaFileBytes) return TooLarge;
            if (version.Size == 0) return ("it is empty", "빈 파일입니다");
            if (!version.IsKind) return ("its contents are not what its name says", "파일 내용이 확장자와 다릅니다");
            if (!_hasScripts && TeamForgeMediaFiles.IsCode(path, version.Meta)) return ("it writes a C# script", "C# 스크립트를 만드는 파일입니다");
            if (!TeamForgeMediaFiles.IsValidMeta(version.Meta, guid, path)) return ("only a file that Unity's own importer imports can be", "Unity 기본 importer로 가져온 파일만 공유할 수 있습니다");
            if (Encoding.UTF8.GetByteCount(JsonUtility.ToJson(FileOf(guid, path, version))) > MaximumStateBytes) return ("it has too many import settings", "import 설정이 너무 많습니다");
            return null;
        }

        private static (string English, string Korean) DiskFull => ("the disk of the Host's computer is almost full", "Host PC의 디스크가 거의 가득 찼습니다");

        private static (string English, string Korean) TooLarge => ($"it is larger than {TeamForgeConnectionService.MaxAssetMediaFileBytes / BytesInMegabyte} MB",
            $"{TeamForgeConnectionService.MaxAssetMediaFileBytes / BytesInMegabyte} MB보다 큽니다");

        private static TeamForgeAssetMediaDto FileOf(string guid, string path, TeamForgeMediaFiles.Version version) => new TeamForgeAssetMediaDto
            { asset = guid, path = path, sha256 = version.Sha256, size = version.Size, meta = TeamForgeNewAssets.Pack(version.Meta) };

        private static T Message<T>(string type, T message) where T : ProtocolEnvelope
        {
            message.type = type;
            message.protocolVersion = TeamForgeProtocol.Version;
            message.requestId ??= Guid.NewGuid().ToString("N");
            return message;
        }

        // True when a message went out.
        private static bool Send()
        {
            // What the Session has comes first: it tells what of mine arrived before.
            if (!TeamForgeAssetEditService.IsReady) return false;
            if (_sent != null) return _sent.Offset >= 0 && SendChunk();
            var userId = TeamForgeConnectionService.Settings.UserId.Trim();
            if (ToTakeBack.Count != 0)
            {
                var gone = ToTakeBack[0];
                ToTakeBack.RemoveAt(0);
                // Or a teammate changed it after that.
                if (TeamForgeNewAssets.IsHere(gone) || ToGet.ContainsKey(gone) || !InSession.Remove(gone)) return false;
                var known = Shared.TryGetValue(gone, out var last) ? last.Hash : string.Empty;
                TakenBack[gone] = known;
                // One that comes back is new for the Session.
                Shared.Remove(gone);
                Stamps.Remove(gone);
                Fresh.Add(gone);
                return TeamForgeConnectionService.SendAssetMedia(Message("asset_media", new AssetMediaMessage
                    { userId = userId, asset = gone, path = string.Empty, sha256 = string.Empty, meta = string.Empty, changedFrom = known }));
            }
            // A script goes once this Project compiles with it: with an error in it, nobody who took it could enter Play Mode.
            var next = EditorApplication.isCompiling || EditorUtility.scriptCompilationFailed
                ? ToSend.FindIndex(waiting => !TeamForgeMediaFiles.IsCode(AssetDatabase.GUIDToAssetPath(waiting.Guid))) : 0;
            if (next < 0 || ToSend.Count == 0) return false;
            var (guid, version) = ToSend[next];
            ToSend.RemoveAt(next);
            // Deleted again before it was sent.
            if (!TeamForgeNewAssets.IsHere(guid))
            {
                TeamForgeNewAssets.MediaSettled();
                return false;
            }
            var path = AssetDatabase.GUIDToAssetPath(guid);
            TeamForgeSharedFolders.ShareFor(path);
            var file = FileOf(guid, path, version);
            var message = Message("asset_media", new AssetMediaMessage { userId = userId, asset = guid, path = path, sha256 = file.sha256, size = file.size,
                meta = file.meta, changedFrom = Shared.TryGetValue(guid, out var shared) ? shared.Hash : string.Empty });
            _sent = new Sent { Guid = guid, Path = path, Version = version, RequestId = message.requestId };
            Up.Asked();
            if (TeamForgeConnectionService.SendAssetMedia(message)) return true;
            _sent = null;
            ToSend.Insert(0, (guid, version));
            return false;
        }

        private static bool SendChunk()
        {
            byte[] bytes = null;
            try
            {
                if (TeamForgeMediaFiles.StampOf(_sent.Path) == _sent.Version.Stamp) bytes = TeamForgeMediaFiles.ReadPart(_sent.Path, _sent.Offset, Up.Bytes);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
            if (bytes == null || bytes.Length == 0)
            {
                // Saved again, or moved, since it was read.
                Changed.Add(_sent.Guid);
                ToReadLater.Add(_sent.Guid);
                _sent = null;
                return false;
            }
            Up.Asked();
            var offset = _sent.Offset;
            _sent.Offset = -1;
            return TeamForgeConnectionService.SendAssetMedia(Message("asset_media_chunk", new AssetMediaChunkMessage
                { requestId = _sent.RequestId, sha256 = _sent.Version.Sha256, offset = offset, data = Convert.ToBase64String(bytes) }));
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            switch (type)
            {
                case "asset_media_snapshot":
                    foreach (var file in TeamForgeProtocol.Deserialize<AssetMediaSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetMediaDto>()) Receive(file);
                    break;
                case "asset_media_applied":
                    var applied = TeamForgeProtocol.Deserialize<AssetMediaAppliedMessage>(json);
                    if (applied == null) break;
                    if (applied.connectionId == connection && string.IsNullOrEmpty(applied.path)) TakenBack.Remove(applied.asset);
                    if (applied.outcome != "kept" && !string.IsNullOrEmpty(applied.path)) TeamForgeSharedDeletes.Returned(applied.asset);
                    if (applied.connectionId != connection)
                        Receive(new TeamForgeAssetMediaDto { asset = applied.asset, path = applied.path, sha256 = applied.sha256, size = applied.size,
                            meta = applied.meta, replaces = applied.replaces, by = applied.by }, true);
                    else if (_sent != null && applied.requestId == _sent.RequestId) Settle();
                    break;
                case "asset_media_wanted":
                    var asked = TeamForgeProtocol.Deserialize<AssetMediaPartMessage>(json);
                    if (asked == null || _sent == null || asked.requestId != _sent.RequestId || asked.offset < 0) break;
                    if (asked.offset > 0) Up.Answered();
                    _sent.Offset = asked.offset;
                    break;
                case "asset_media_chunk":
                    Take(TeamForgeProtocol.Deserialize<AssetMediaChunkMessage>(json));
                    break;
            }
        }

        // Everyone gets what this Editor sent.
        private static void Settle()
        {
            var (guid, path) = (_sent.Guid, _sent.Path);
            Shared[guid] = new SharedFile { Hash = _sent.Version.Hash, Here = _sent.Version.Hash, IsInStep = true };
            Notices.Remove(guid);
            TeamForgeDifferences.Remove(guid);
            if (TeamForgeNewAssets.IsHere(guid)) KeepBase(guid, AssetDatabase.GUIDToAssetPath(guid), _sent.Version.Stamp);
            _sent = null;
            Unanswered.Remove(guid);
            Back.Remove(guid);
            InSession.Add(guid);
            Fresh.Remove(guid);
            // Deleted while the last of it was on its way.
            if (!TeamForgeNewAssets.IsHere(guid)) NoteDeleted();
            if (!IsOnItsWay(guid)) TeamForgeNewAssets.SetOnlyHere(guid, false);
            TeamForgeNewAssets.NoteArrived(guid, path);
            TeamForgeNewAssets.MediaSettled();
        }

        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId == null) return;
            if (_getting != null && error.requestId == _getRequestId)
            {
                var wanted = _getting;
                _getting = null;
                // Otherwise a newer one is on its way.
                GiveUp(wanted, "the Coordinator does not have it any more");
            }
            if (_sent == null || error.requestId != _sent.RequestId) return;
            var (guid, path) = (_sent.Guid, _sent.Path);
            _sent = null;
            Back.Remove(guid);
            // For the other, the teammate's file came first and takes its place.
            if (error.code == "asset_media_limit") TeamForgeNewAssets.NoticeFull(path);
            else if (error.code != "asset_media_outdated")
                NotShared(guid, path, error.code == "asset_media_too_large" ? TooLarge
                    : error.code == "asset_media_disk_full" ? DiskFull : TeamForgeNewAssets.NotTaken);
            TeamForgeNewAssets.MediaSettled();
        }
    }
}
