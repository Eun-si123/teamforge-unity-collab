using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // A Material, ScriptableObject, Prefab, animation or similar asset someone makes
    // during a Session is made in every teammate's Project too, with the same
    // GUID, so that what uses it works at once (#1143). TeamForgeMediaAssets does
    // the same for images, sounds, models and fonts, whose files are larger, and for scripts.
    // Anything else that is new comes with the next Project Baseline.
    // A Prefab, animation or other file whose values are not shared one by one
    // replaces the same file everywhere when it is changed and saved, but never
    // one that was changed there too. TeamForgeAssetMoves does what is moved.
    // TeamForgeAssetEditService owns the connection and calls this.
    internal static partial class TeamForgeNewAssets
    {
        // An asset pack has this many. More at once is another branch or a whole Project,
        // and a Session does not hold much more than twice this.
        internal const int MaximumAtOnce = 500;
        private const int MaximumFileBytes = 49152;
        // Of a Scene, a Prefab or another file that changes as a whole.
        private const int MaximumWholeFileBytes = 524288;
        private const int MaximumTextBytes = 8388608;
        private const int MaximumPathLength = 200;
        private const int HashLength = 32;
        // Unity's own for every Scene.
        private const string SceneFileId = "102900000";
        private const double TickBudgetSeconds = 0.004;
        private const string PrefabExtension = ".prefab";
        private const string Header = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!";

        private static class Patterns
        {
            // Mirror server/src/asset-files.mjs.
            internal static readonly Regex Values = new Regex(@"\.(?:mat|asset|physicMaterial|physicsMaterial2D|terrainlayer|lighting|signal|guiskin|brush|scenetemplate)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Whole = new Regex(@"\.(?:prefab|anim|controller|overrideController|mask|playable|mixer|renderTexture|preset|shadervariants|flare|fontsettings|giparams)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Scene = new Regex(@"\.unity\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex Segment = new Regex(
                @"\A[^\s.\\/:*?""<>|\p{Cc}](?:[^\\/:*?""<>|\p{Cc}]*[^\s.~\\/:*?""<>|\p{Cc}])?\z", RegexOptions.CultureInvariant);
            internal static readonly Regex Reserved = new Regex(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            internal static readonly Regex YamlObject = new Regex(@"^--- !u!(\S*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            internal static readonly Regex Use = new Regex("guid: ([0-9a-f]{32})", RegexOptions.CultureInvariant);
            internal static readonly Regex PlainName = new Regex(@"\A[A-Za-z0-9_](?:[A-Za-z0-9_ ().+-]*[A-Za-z0-9_)])?\z", RegexOptions.CultureInvariant);
            internal static readonly Regex YamlName = new Regex(@"\A(?:[A-Za-z0-9_][^""']*|""(?:[^""\\]|\\.)*""|'[^']*'|)\z", RegexOptions.CultureInvariant);
            // Components of any type, but no code.
            internal static readonly Regex WholeClass = new Regex(@"\A(?!115\z)[0-9]{1,10}\z", RegexOptions.CultureInvariant);
        }

        private static readonly HashSet<string> Classes = new HashSet<string>(StringComparer.Ordinal)
            { "21", "114", "134", "62", "1953259897", "850595691" };

        // Every asset under Assets this Project had, or got since. Null outside a Session.
        private static HashSet<string> _known;
        private static DateTime _startedUtc;
        // Those that came in this Session, whether teammates have them yet or not.
        private static readonly HashSet<string> Made = new HashSet<string>(StringComparer.Ordinal);
        // One that is made here right now for this user alone.
        private static string _copy;
        // By GUID: such copies, as they were made. One that its user changes or renames is a new asset like any other.
        private static readonly Dictionary<string, string> Copies = new Dictionary<string, string>(StringComparer.Ordinal);
        // New assets, and Prefabs changed since, that teammates do not have like this.
        private static readonly HashSet<string> OnlyHere = new HashSet<string>(StringComparer.Ordinal);
        // Those of a large import, which are not sent until the user picks them.
        private static readonly HashSet<string> DeferredText = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> DeferredMedia = new HashSet<string>(StringComparer.Ordinal);
        private static double _nextQueuedFile;
        // By GUID: what was deleted here and is still to be taken back, one after the other.
        private static readonly List<string> ToTakeBack = new List<string>();
        private static double _nextTakenBack;
        // By GUID: files that went away for someone, and go to everyone again although nothing in them changed.
        private static readonly HashSet<string> Back = new HashSet<string>(StringComparer.Ordinal);
        private const string ShareSelectedMenu = "Assets/TeamForge/Share Selected Bulk Imports";
        // By GUID, in the order they were made.
        private static readonly List<string> ToSend = new List<string>();
        private static readonly List<TeamForgeAssetFileDto> ToMake = new List<TeamForgeAssetFileDto>();
        // By extension: the user was told that teammates do not get these.
        private static readonly HashSet<string> OtherKinds = new HashSet<string>(StringComparer.Ordinal);
        // By GUID: the assets that a teammate who joins later gets.
        private static readonly Dictionary<string, string> Offered = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, (string Guid, string Text, string Contents)> SentByRequest = new Dictionary<string, (string, string, string)>(StringComparer.Ordinal);
        // By GUID: what was sent when the connection was lost. The next snapshot says whether it arrived.
        private static readonly Dictionary<string, (string Hash, string Contents)> Unanswered = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        // The contents behind the hashes in Shared, to tell what each of two people changed since.
        private const string SharedTexts = "Library/TeamForge/Texts";
        // By GUID: the hash of a file that changes as a whole, as everyone has it. Those of the
        // Project Baseline are read little by little after joining.
        private static readonly Dictionary<string, string> Shared = new Dictionary<string, string>(StringComparer.Ordinal);
        // By GUID: the text of a file into which Unity wrote a new name when it was moved as a
        // teammate did, and the version it still is.
        private static readonly Dictionary<string, (string Text, string Version)> Renamed = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        private static readonly Queue<string> ToRead = new Queue<string>();
        // By GUID: the text of a new Scene as its shared objects were read from it.
        private static readonly Dictionary<string, string> Scenes = new Dictionary<string, string>(StringComparer.Ordinal);
        // Prefabs with a model in them that is still on its way to the Coordinator.
        private static readonly List<string> AfterMedia = new List<string>();
        // Prefabs and models with an instance in a shared Scene that is not open here.
        private static readonly HashSet<string> AfterScene = new HashSet<string>(StringComparer.Ordinal);

        // Hierarchy edits wait for these: they can use what is on its way.
        internal static bool HasUnsent => TeamForgeConnectionService.AssetFilesAvailable && (ToSend.Count != 0 || SentByRequest.Count != 0);

        internal static void Clear()
        {
            Forget();
            TeamForgeMediaAssets.Clear();
            try { if (Directory.Exists(SharedTexts)) Directory.Delete(SharedTexts, true); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        private static void KeepText(string guid, string text)
        {
            try
            {
                Directory.CreateDirectory(SharedTexts);
                File.WriteAllText(SharedTexts + "/" + guid, text);
            }
            // Then the next conflict leaves a copy.
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        // The work of both in one file, or null when there is only one or the other.
        private static TeamForgeYamlMerge.Result MergeOf(TeamForgeAssetFileDto file, string here, string version, string theirs)
        {
            var kept = SharedTexts + "/" + GuidOf(file.asset);
            // Only from a version that the teammate had too. Another one was different here before the Session.
            if (version == null || Array.IndexOf(file.replaces ?? Array.Empty<string>(), version) < 0 || !File.Exists(kept)) return null;
            var before = File.ReadAllText(kept);
            if (HashOf(before) != version) return null;
            return (here.EndsWith(".anim", StringComparison.OrdinalIgnoreCase) ? TeamForgeClipMerge.Merge(before, ReadText(here), theirs)
                    : TeamForgeYamlMerge.Merge(before, ReadText(here), theirs)) is { } merged && merged.Text != theirs &&
                IsValid(file.asset, file.path, Pack(merged.Text), out _) ? merged : null;
        }

        private static void Forget()
        {
            _known = null;
            Made.Clear();
            Copies.Clear();
            OnlyHere.Clear();
            DeferredText.Clear();
            DeferredMedia.Clear();
            _nextQueuedFile = 0;
            ToTakeBack.Clear();
            Back.Clear();
            ToSend.Clear();
            ToMake.Clear();
            Offered.Clear();
            SentByRequest.Clear();
            Unanswered.Clear();
            Shared.Clear();
            Renamed.Clear();
            TeamForgeSharedFolders.Clear();
            TeamForgeAssetMoves.Clear();
            TeamForgeSharedDeletes.Clear();
            TeamForgeSharedPackages.Clear();
            TeamForgeSharedParts.Clear();
            TeamForgeDiskEdits.Clear();
            ToRead.Clear();
            Scenes.Clear();
            AfterMedia.Clear();
            AfterScene.Clear();
            OtherKinds.Clear();
        }

        // What was not answered is asked again: the Coordinator keeps one file of a GUID.
        internal static void Lost()
        {
            foreach (var sent in SentByRequest.Values) ToSend.Add(sent.Guid);
            NoteUnanswered();
            SentByRequest.Clear();
            ToMake.Clear();
            TeamForgeSharedFolders.Lost();
            TeamForgeAssetMoves.Lost();
            TeamForgeSharedDeletes.Lost();
            TeamForgeSharedPackages.Lost();
            TeamForgeMediaAssets.Lost();
        }

        // All that the Session has came. What waits to be made is compared with them then.
        internal static void ForgetUnanswered()
        {
            foreach (var guid in new List<string>(Unanswered.Keys))
                if (!ToMake.Exists(file => GuidOf(file.asset) == guid)) Unanswered.Remove(guid);
            TeamForgeAssetMoves.ForgetUnanswered();
            TeamForgeMediaAssets.ForgetUnanswered();
        }

        private static void NoteUnanswered()
        {
            foreach (var sent in SentByRequest.Values) if (sent.Contents != null) Unanswered[sent.Guid] = (sent.Text, sent.Contents);
        }

        // Compiling a script forgets everything here, but the Session goes on.
        [Serializable]
        internal sealed class Kept
        {
            public long startedUtcTicks;
            public List<string> known = new List<string>();
            public List<string> made = new List<string>();
            public List<string> onlyHere = new List<string>();
            public List<string> copies = new List<string>();
            public List<string> copiesAsMade = new List<string>();
            public List<string> deferredText = new List<string>();
            public List<string> deferredMedia = new List<string>();
            public List<string> toSend = new List<string>();
            public List<string> back = new List<string>();
            public List<string> afterScene = new List<string>();
            public List<string> toRead = new List<string>();
            public List<string> shared = new List<string>();
            public List<string> hashes = new List<string>();
            public List<string> renamed = new List<string>();
            public List<string> renamedTexts = new List<string>();
            public List<string> renamedVersions = new List<string>();
            public List<string> scenes = new List<string>();
            public List<string> sceneTexts = new List<string>();
            public List<string> unanswered = new List<string>();
            public List<string> unansweredTexts = new List<string>();
            public TeamForgeSharedFolders.Kept folders;
            public TeamForgeAssetMoves.Kept moves;
            public TeamForgeSharedDeletes.Kept deletes;
            public TeamForgeSharedPackages.Kept packages;
            public TeamForgeSharedParts.Kept parts;
            public TeamForgeMediaAssets.Kept media;
            public TeamForgeDiskEdits.Kept disk;
        }

        internal static Kept Keep()
        {
            var kept = new Kept();
            if (_known == null) return kept;
            kept.startedUtcTicks = _startedUtc.Ticks;
            kept.known.AddRange(_known);
            kept.made.AddRange(Made);
            kept.onlyHere.AddRange(OnlyHere);
            kept.copies.AddRange(Copies.Keys);
            kept.copiesAsMade.AddRange(Copies.Values);
            kept.deferredText.AddRange(DeferredText);
            kept.deferredMedia.AddRange(DeferredMedia);
            foreach (var sent in SentByRequest.Values) kept.toSend.Add(sent.Guid);
            kept.toSend.AddRange(ToSend);
            kept.toSend.AddRange(AfterMedia);
            kept.back.AddRange(Back);
            kept.afterScene.AddRange(AfterScene);
            kept.media = TeamForgeMediaAssets.Keep();
            kept.toRead.AddRange(ToRead);
            kept.shared.AddRange(Shared.Keys);
            kept.hashes.AddRange(Shared.Values);
            foreach (var pair in Renamed)
            {
                kept.renamed.Add(pair.Key);
                kept.renamedTexts.Add(pair.Value.Text);
                kept.renamedVersions.Add(pair.Value.Version);
            }
            kept.scenes.AddRange(Scenes.Keys);
            kept.sceneTexts.AddRange(Scenes.Values);
            NoteUnanswered();
            foreach (var pair in Unanswered)
            {
                kept.unanswered.Add(pair.Key);
                kept.unansweredTexts.Add(pair.Value.Contents);
            }
            kept.folders = TeamForgeSharedFolders.Keep();
            kept.moves = TeamForgeAssetMoves.Keep();
            kept.deletes = TeamForgeSharedDeletes.Keep();
            kept.packages = TeamForgeSharedPackages.Keep();
            kept.parts = TeamForgeSharedParts.Keep();
            kept.disk = TeamForgeDiskEdits.Keep();
            return kept;
        }

        // Before anything is imported, so that nothing made meanwhile is missed.
        internal static void Restore(Kept kept)
        {
            Forget();
            if (kept == null || kept.known.Count == 0) return;
            _known = new HashSet<string>(kept.known, StringComparer.Ordinal);
            _startedUtc = new DateTime(kept.startedUtcTicks, DateTimeKind.Utc);
            if (kept.made != null) Made.UnionWith(kept.made);
            OnlyHere.UnionWith(kept.onlyHere);
            for (var index = 0; index < kept.copies.Count; index++) Copies[kept.copies[index]] = kept.copiesAsMade[index];
            if (kept.deferredText != null) DeferredText.UnionWith(kept.deferredText);
            if (kept.deferredMedia != null) DeferredMedia.UnionWith(kept.deferredMedia);
            ToSend.AddRange(kept.toSend);
            if (kept.back != null) Back.UnionWith(kept.back);
            if (kept.afterScene != null) AfterScene.UnionWith(kept.afterScene);
            foreach (var guid in kept.toRead) ToRead.Enqueue(guid);
            for (var index = 0; index < kept.shared.Count; index++) Shared[kept.shared[index]] = kept.hashes[index];
            for (var index = 0; index < kept.renamed.Count; index++) Renamed[kept.renamed[index]] = (kept.renamedTexts[index], kept.renamedVersions[index]);
            for (var index = 0; index < kept.scenes.Count; index++) Scenes[kept.scenes[index]] = kept.sceneTexts[index];
            for (var index = 0; index < kept.unanswered.Count; index++) Unanswered[kept.unanswered[index]] = (HashOf(kept.unansweredTexts[index]), kept.unansweredTexts[index]);
            TeamForgeSharedFolders.Restore(kept.folders);
            TeamForgeAssetMoves.Restore(kept.moves);
            TeamForgeSharedDeletes.Restore(kept.deletes);
            TeamForgeSharedPackages.Restore(kept.packages);
            TeamForgeSharedParts.Restore(kept.parts);
            TeamForgeMediaAssets.Restore(kept.media);
            TeamForgeDiskEdits.Restore(kept.disk);
        }

        internal static void Start()
        {
            TeamForgeSharedPackages.Start();
            if (_known != null)
            {
                TeamForgeMediaAssets.Resume();
                TakeBackDeleted();
                // It can have been opened without a connection.
                SceneOpened();
                return;
            }
            _known = new HashSet<string>(StringComparer.Ordinal);
            _startedUtc = DateTime.UtcNow;
            TeamForgeMediaAssets.Start();
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                var guid = AssetDatabase.AssetPathToGUID(path);
                _known.Add(guid);
                if (IsWhole(path) && !Shared.ContainsKey(guid)) ToRead.Enqueue(guid);
                TeamForgeMediaAssets.Track(guid, path);
                TeamForgeSharedParts.Track(guid, path);
            }
        }

        private static void ReadFiles()
        {
            for (var end = EditorApplication.timeSinceStartup + TickBudgetSeconds; ToRead.Count != 0 && EditorApplication.timeSinceStartup < end;)
            {
                var guid = ToRead.Dequeue();
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (Shared.ContainsKey(guid) || OnlyHere.Contains(guid) || !(TryReadText(path) is { } text)) continue;
                if (!NoteUnread(guid, path)) Learn(guid, text);
            }
        }

        private static void Learn(string guid, string text)
        {
            Shared[guid] = HashOf(text);
            KeepText(guid, text);
        }

        // Unity is about to save it. In a large Project its turn may not have come yet, and
        // afterwards nobody can tell what was changed in it.
        internal static void ReadBeforeSave(string guid, string path)
        {
            if (!_known.Contains(guid) || OnlyHere.Contains(guid)) return;
            if (!IsWhole(path)) TeamForgeMediaAssets.ReadBeforeSave(guid, path);
            else if (!Shared.ContainsKey(guid) && File.GetLastWriteTimeUtc(path) <= _startedUtc && TryReadText(path) is { } text) Learn(guid, text);
        }

        // What it was before is not known, so nobody can tell what this replaces.
        private static bool NoteUnread(string guid, string path)
        {
            if (File.GetLastWriteTimeUtc(path) <= _startedUtc) return false;
            if (OnlyHere.Add(guid)) NotShared(path, ChangedTooSoon);
            return true;
        }

        // A Scene made in this Session, which teammates do not have.
        internal static bool IsNewScene(string guid, string path) => _known != null && TeamForgeConnectionService.AssetFilesAvailable &&
            path.StartsWith("Assets/", StringComparison.Ordinal) && (!_known.Contains(guid) || OnlyHere.Contains(guid));

        // The text of its saved file, or null when that cannot go to teammates.
        internal static string SceneText(string guid, string path)
        {
            try
            {
                if (new FileInfo(path).Length > MaximumTextBytes) return null;
                var text = ReadText(path);
                return IsValid(SceneReference(guid), path, Pack(text), out _) ? text : null;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return null; }
        }

        // As its objects go out. Teammates open the Scene as it was then, and get what changed since.
        internal static void KeepScene(string guid, string text) => Scenes[guid] = text;

        // Once the Session has its objects.
        internal static void ShareScene(string guid)
        {
            if (!Scenes.ContainsKey(guid) || ToSend.Contains(guid)) return;
            foreach (var sent in SentByRequest.Values) if (sent.Guid == guid) return;
            ToSend.Add(guid);
        }

        // A Prefab or model this text uses and teammates do not have yet. They could not open the Scene with it.
        internal static string MissingIn(string sceneText)
        {
            foreach (var guid in OnlyHere)
                if (sceneText.Contains(guid) && AssetDatabase.GUIDToAssetPath(guid) is { } path && AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(GameObject)) return path;
            return null;
        }

        internal static bool IsFollowing => _known != null;

        // False for a moment after joining. What another program writes before that cannot be shared.
        internal static bool HasReadAll => _known != null && ToRead.Count == 0;

        internal static bool IsOnItsWay(string guid) => ToSend.Contains(guid) ||
            new List<(string Guid, string Text, string Contents)>(SentByRequest.Values).Exists(sent => sent.Guid == guid);

        internal static bool IsOnlyHere(string guid) => OnlyHere.Contains(guid);

        // What this user had, next to a teammate's version of it.
        internal static bool IsCopy(string guid) => Copies.ContainsKey(guid);

        private static string AsMade(string path) => Path.GetFileName(path) + ":" + TeamForgeMediaFiles.StampOf(path);

        private static string SceneReference(string guid) => guid + ":" + SceneFileId;

        // True when teammates could not build what this Prefab builds here.
        internal static bool IsPrefabOnlyHere(string path)
        {
            if (OnlyHere.Count == 0) return false;
            if (OnlyHere.Contains(AssetDatabase.AssetPathToGUID(path))) return true;
            return NestedOnlyHere(path) != null;
        }

        // Its instances may be other than what their rows were made from.
        internal static bool IsChangedInSession(string path) => (Offered.Count != 0 || OnlyHere.Count != 0 || TeamForgeMediaAssets.IsAnyInSession) &&
            Array.Exists(AssetDatabase.GetDependencies(path, true), other => AssetDatabase.AssetPathToGUID(other) is var guid &&
                (Offered.ContainsKey(guid) || OnlyHere.Contains(guid) || TeamForgeMediaAssets.IsInSession(guid)));

        // True while a Hierarchy message uses a model, or a Prefab with one in
        // it, that is not here yet.
        internal static bool IsWaitingFor(string json) => TeamForgeMediaAssets.IsModelWaited(json) ||
            WaitingPrefabs().Exists(json.Contains);

        // Those with a model in them that is not here yet, or with another such Prefab. By GUID.
        private static List<string> WaitingPrefabs()
        {
            var waiting = new List<string>();
            for (var count = -1; count != waiting.Count;)
            {
                count = waiting.Count;
                foreach (var file in ToMake)
                    if (IsPrefab(file.path) && !waiting.Contains(GuidOf(file.asset)) &&
                        (TeamForgeMediaAssets.IsModelWaited(file.uses) || waiting.Exists(file.uses.Contains))) waiting.Add(GuidOf(file.asset));
            }
            return waiting;
        }

        internal static void SetOnlyHere(string guid, bool isOnlyHere)
        {
            if (isOnlyHere) OnlyHere.Add(guid);
            else
            {
                ForgetDeferred(guid);
                if (!OnlyHere.Remove(guid)) return;
            }
            TeamForgeHierarchySyncService.NotePrefabsChanged();
        }

        // Someone deleted it, and now it is back or used again. Who still has it gets nothing new.
        internal static void ShareAgain(string guid)
        {
            if (!IsHere(guid)) return;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (TeamForgeMediaAssets.ShareAgain(guid, path) || !IsNewAssetPath(path) || IsScene(path)) return;
            Back.Add(guid);
            SetOnlyHere(guid, true);
            if (!ToSend.Contains(guid)) ToSend.Add(guid);
        }

        // One waited for a model that is here now.
        internal static void MakeWaiting()
        {
            if (ToMake.Count != 0 && !EditorApplication.isUpdating) Make();
        }

        // A media file reached everyone, or never will by itself.
        internal static void MediaSettled()
        {
            foreach (var guid in AfterMedia) if (!ToSend.Contains(guid)) ToSend.Add(guid);
            AfterMedia.Clear();
        }

        // How its instances there would change is only known with the Scene.
        internal static void WaitForScene(string guid, string path)
        {
            if (AfterScene.Add(guid)) TeamForgeTeammateNews.Tell(
                $"'{path}' is not shared yet: a shared Scene that is not open here has an instance with other parts. Teammates get it once you open that Scene.",
                $"'{path}'은(는) 아직 팀원에게 가지 않았어요. 지금 열려 있지 않은 공유 Scene에 구성이 다른 인스턴스가 있어요. 그 Scene을 열면 팀원에게 가요.");
        }

        internal static void SceneOpened()
        {
            foreach (var guid in AfterScene)
                if (!TeamForgeMediaAssets.SendAgain(guid) && !ToSend.Contains(guid)) ToSend.Add(guid);
            AfterScene.Clear();
        }

        // A Prefab or model inside this Prefab. Without a texture or script it
        // still builds the same objects.
        internal static string DescribeOnlyHere(string path)
        {
            if (string.IsNullOrEmpty(path)) return "-";
            var guid = AssetDatabase.AssetPathToGUID(path);
            var nested = NestedOnlyHere(path);
            return $"own {OnlyHere.Contains(guid)} nested '{nested}' send {ToSend.Contains(guid)} sent {SentByRequest.Count} back {Back.Contains(guid)} shared {(Shared.TryGetValue(guid, out var one) ? one == VersionOf(guid, path) ? "same" : "other" : "no")} " +
                (nested == null ? "" : $"nested send {ToSend.Contains(AssetDatabase.AssetPathToGUID(nested))} shared {(Shared.TryGetValue(AssetDatabase.AssetPathToGUID(nested), out var two) ? two == VersionOf(AssetDatabase.AssetPathToGUID(nested), nested) ? "same" : "other" : "no")}");
        }

        private static string NestedOnlyHere(string path) => Array.Find(AssetDatabase.GetDependencies(path, true), other => other != path &&
            OnlyHere.Contains(AssetDatabase.AssetPathToGUID(other)) && AssetDatabase.GetMainAssetTypeAtPath(other) == typeof(GameObject));

        private sealed class Watcher : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (_known == null) return;
                TeamForgeAssetMoves.Note(moved, movedFrom);
                for (var index = 0; index < moved.Length; index++)
                {
                    TeamForgeDiskEdits.NoteMoved(AssetDatabase.AssetPathToGUID(moved[index]));
                    NoteOwnRename(moved[index], movedFrom[index]);
                }
                // Unity can write the new name into the file. One from outside Assets is new.
                var changed = new HashSet<string>(imported, StringComparer.Ordinal);
                changed.UnionWith(moved);
                // These are shared under the name they get in a moment.
                if (changed.RemoveWhere(TeamForgeFileNames.IsDue) != 0) TeamForgeFileNames.FixSoon();
                Note(changed, deleted);
                TeamForgeHierarchySyncService.NoteAssetsChanged(deleted.Length != 0 || new List<string>(changed).Exists(
                    path => IsScene(path) || AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(GameObject)));
            }
        }

        internal static bool IsScene(string path) => Patterns.Scene.IsMatch(path);

        internal static bool IsWhole(string path) => Patterns.Whole.IsMatch(path);

        private static bool IsPrefab(string path) => path.EndsWith(PrefabExtension, StringComparison.OrdinalIgnoreCase);

        private static void Note(HashSet<string> imported, string[] deleted)
        {
            TeamForgeSharedFolders.Note(imported, deleted);
            var made = new List<string>();
            var written = new List<string>();
            var back = new List<string>();
            foreach (var path in imported)
            {
                if (AssetDatabase.IsValidFolder(path)) continue;
                if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                {
                    if (TeamForgeSharedPackages.PackageOf(path, _startedUtc) is { } package) NoteOther(path, package, OtherPlace);
                    continue;
                }
                var guid = AssetDatabase.AssetPathToGUID(path);
                var isWrittenOutside = Patterns.Values.IsMatch(path) && TeamForgeDiskEdits.IsOutside(guid, path, _startedUtc);
                // What a teammate's move changes in it is not an edit of this user.
                if (TeamForgeAssetMoves.IsPlacing(guid)) continue;
                var isBack = TeamForgeSharedDeletes.NoteBack(guid);
                TeamForgeAssetEditService.NoteBaseline(path, _startedUtc);
                if (path == _copy)
                {
                    _known.Add(guid);
                    OnlyHere.Add(guid);
                    Copies[guid] = AsMade(path);
                    continue;
                }
                if (Copies.TryGetValue(guid, out var copy))
                {
                    if (copy == AsMade(path)) continue;
                    Copies.Remove(guid);
                    _known.Remove(guid);
                }
                var isNew = _known.Add(guid);
                TeamForgeSharedParts.NoteImported(guid, path, isWrittenOutside);
                if (TeamForgeMediaAssets.Note(guid, path, isNew))
                {
                    if (isBack) back.Add(guid);
                    continue;
                }
                if (isNew)
                {
                    Made.Add(guid);
                    OnlyHere.Add(guid);
                    if (Patterns.Values.IsMatch(path) || IsWhole(path)) made.Add(guid);
                    else if (!IsScene(path) && !TeamForgeMediaFiles.IsMedia(path)) NoteOtherKind(path);
                }
                // Those who deleted theirs as well, and who joins later, do not have it any more.
                else if (isBack)
                {
                    back.Add(guid);
                    if (!IsWhole(path)) TeamForgeAssetEditService.NoteRestored(path);
                }
                else if (Shared.TryGetValue(guid, out var shared))
                {
                    // Unity also imports a file again when something it uses changed.
                    if (VersionOf(guid, path) == shared) { ForgetDeferred(guid); OnlyHere.Remove(guid); continue; }
                    OnlyHere.Add(guid);
                    made.Add(guid);
                }
                else if (IsWhole(path)) NoteUnread(guid, path);
                else if (isWrittenOutside && !OnlyHere.Contains(guid)) written.Add(path);
            }
            var isTooMany = back.Count + written.Count > MaximumAtOnce;
            foreach (var path in written) TeamForgeAssetEditService.NoteWrittenOutside(path, !isTooMany);
            if (isTooMany) TeamForgeAssetEditService.Notice("many written", $"{back.Count + written.Count} files were restored or written together, " +
                "and that is not sent to teammates. They get it with the next Project Baseline.",
                $"파일 {back.Count + written.Count}개가 한꺼번에 되돌아오거나 바뀌어서 팀원에게 보내지 않았습니다. Host가 Project를 다시 올리면 전달됩니다.");
            else foreach (var guid in back) ShareAgain(guid);
            TeamForgeMediaAssets.SendNoted();
            AddUnique(ToSend, AdmitImports(made, MaximumAtOnce, Shared.ContainsKey, DeferredText));

            NoteDeleted(deleted);
            if (deleted.Length != 0)
            {
                foreach (var path in deleted)
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    if (guid.Length == 0 || IsHere(guid)) continue;
                    ForgetDeferred(guid);
                    TeamForgeDifferences.Remove(guid);
                    TeamForgeMediaAssets.StopGetting(guid);
                    ForgetUnshared(guid);
                }
                TeamForgeMediaAssets.NoteDeleted();
            }
            if (deleted.Length != 0) TakeBackDeleted();
        }

        // Deleted before teammates got it. Out of the trash again, it is a new one like any other.
        private static void ForgetUnshared(string guid)
        {
            var isText = Made.Contains(guid) && !Shared.ContainsKey(guid) && !Offered.ContainsKey(guid) &&
                !new List<(string Guid, string Text, string Contents)>(SentByRequest.Values).Exists(sent => sent.Guid == guid);
            if (!isText && !TeamForgeMediaAssets.IsUnshared(guid)) return;
            _known.Remove(guid);
            OnlyHere.Remove(guid);
        }

        // Teammates keep theirs; who joins later does not get it any more. Again
        // after a reconnect, for what was deleted while the connection was away.
        private static void TakeBackDeleted()
        {
            var gone = new List<string>();
            foreach (var guid in Offered.Keys) if (!IsHere(guid)) gone.Add(guid);
            AddUnique(ToTakeBack, gone);
        }

        // One at a time: the Coordinator closes a connection that sends hundreds at once.
        private static void TakeBackNext()
        {
            var now = EditorApplication.timeSinceStartup;
            while (ToTakeBack.Count != 0 && now >= _nextTakenBack)
            {
                var guid = ToTakeBack[0];
                if (Offered.TryGetValue(guid, out var asset) && !IsHere(guid) && !ToMake.Exists(file => GuidOf(file.asset) == guid))
                {
                    var message = Message(asset, string.Empty, string.Empty);
                    // Not when a teammate changed it meanwhile.
                    if (Shared.TryGetValue(guid, out var known)) message.changedFrom = known;
                    if (!TeamForgeConnectionService.SendAssetFile(message)) return;
                    Offered.Remove(guid);
                    _nextTakenBack = now + SecondsBetween(TeamForgeConnectionService.ServerRateLimitPerSecond);
                }
                ToTakeBack.RemoveAt(0);
            }
        }

        // Version control deletes files too, and a teammate can be using one right now, so each decides about their own.
        private static void NoteDeleted(string[] deleted)
        {
            var gone = new List<(string Guid, string Path)>();
            foreach (var path in deleted)
                if (TeamForgeSharedDeletes.IsDeletedPath(path) && AssetDatabase.AssetPathToGUID(path) is { Length: 32 } guid && !IsHere(guid) &&
                    // One that was only changed here is there for teammates as it was before.
                    (!OnlyHere.Contains(guid) || Shared.ContainsKey(guid) || Offered.ContainsKey(guid) || TeamForgeMediaAssets.IsShared(guid)))
                    gone.Add((guid, path));
            // While the connection is away too. An older Coordinator cannot tell anyone.
            if (gone.Count == 0 || (TeamForgeConnectionService.State == TeamForgeConnectionState.Connected && !TeamForgeConnectionService.AssetFilesAvailable)) return;
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Connected || TeamForgeConnectionService.AssetDeletesAvailable) TeamForgeSharedDeletes.Note(gone);
            else TeamForgeAssetEditService.Notice("deleted", $"'{gone[0].Path}' was deleted in your Project only. Teammates keep the files you delete until the next Project Baseline.",
                $"'{gone[0].Path}'은(는) 내 프로젝트에서만 지워졌습니다. 지운 파일은 Host가 Project를 다시 올릴 때까지 팀원에게 남아 있습니다.");
        }

        // Teammates got one that was deleted here while it was on its way.
        internal static void NoteArrived(string guid, string path)
        {
            if (IsHere(guid) || !TeamForgeConnectionService.AssetDeletesAvailable || !TeamForgeSharedDeletes.IsDeletedPath(path)) return;
            TeamForgeSharedDeletes.Note(new List<(string Guid, string Path)> { (guid, path) });
            TakeBackDeleted();
        }

        // Count only new candidates. Already shared files keep updating even in a package import.
        // A deferred GUID stays deferred on a later, smaller reimport; the user chooses it explicitly.
        internal static List<string> AdmitImports(List<string> files, int limit, Predicate<string> tracked, HashSet<string> deferred)
        {
            var fresh = 0;
            foreach (var guid in files) if (!tracked(guid) && ++fresh > limit) break;
            var bulk = fresh > limit;
            var newlyDeferred = 0;
            var admitted = new List<string>();
            foreach (var guid in files)
            {
                if (tracked(guid)) { deferred.Remove(guid); admitted.Add(guid); }
                else if (bulk) { if (deferred.Add(guid)) newlyDeferred++; }
                else if (!deferred.Contains(guid)) admitted.Add(guid);
            }
            if (newlyDeferred != 0) NoteTooMany(newlyDeferred);
            return admitted;
        }

        internal static List<string> AdmitMediaImports(List<string> files, int limit, Predicate<string> tracked) =>
            AdmitImports(files, limit, tracked, DeferredMedia);

        private static void AddUnique(List<string> queue, List<string> items)
        {
            if (items.Count == 0) return;
            if (items.Count == 1) { if (!queue.Contains(items[0])) queue.Add(items[0]); return; }
            var queued = new HashSet<string>(queue, StringComparer.Ordinal);
            foreach (var item in items) if (queued.Add(item)) queue.Add(item);
        }

        [MenuItem(ShareSelectedMenu, true)]
        private static bool CanShareSelected() => _known != null && Deferred(Selection.assetGUIDs).Exists(guid =>
            OnlyHere.Contains(guid) && ((TeamForgeConnectionService.AssetFilesAvailable && DeferredText.Contains(guid)) ||
            (TeamForgeConnectionService.AssetMediaAvailable && DeferredMedia.Contains(guid))));

        // Of what is selected and what is in a selected folder, as a whole asset pack is.
        private static List<string> Deferred(string[] selected)
        {
            var deferred = new List<string>();
            var folders = new List<string>();
            foreach (var guid in selected)
                if (AssetDatabase.GUIDToAssetPath(guid) is var path && AssetDatabase.IsValidFolder(path)) folders.Add(path + "/");
            foreach (var held in new[] { DeferredText, DeferredMedia })
                foreach (var guid in held)
                    if (Array.IndexOf(selected, guid) >= 0 || (folders.Count != 0 && AssetDatabase.GUIDToAssetPath(guid) is var path &&
                        folders.Exists(folder => path.StartsWith(folder, StringComparison.Ordinal)))) deferred.Add(guid);
            return deferred;
        }

        [MenuItem(ShareSelectedMenu)]
        private static void ShareSelected()
        {
            var count = QueueSelectedImports(Selection.assetGUIDs);
            if (count != 0) TeamForgeDiagnostics.Info($"Queued {count} selected bulk import(s) for sharing. Other imports stay local.");
            else TeamForgeDiagnostics.Warning("No selected bulk import is ready to share. Select the files or their folder in the Project window.");
        }

        private static void ForgetDeferred(string guid)
        {
            DeferredText.Remove(guid);
            DeferredMedia.Remove(guid);
        }

        internal static int QueueSelectedImports(string[] selected)
        {
            if (_known == null) return 0;
            var text = new List<string>();
            var media = new List<string>();
            // Do not turn a delayed incoming text asset into an outgoing local
            // version while the ordinary conflict/import path still owns it.
            var incoming = new HashSet<string>(ToMake.ConvertAll(file => GuidOf(file.asset)), StringComparer.Ordinal);
            // Retain the held marker until a successful share, so refusal or
            // local validation failure can be retried explicitly without auto-sharing.
            var queued = new HashSet<string>(ToSend, StringComparer.Ordinal);
            queued.UnionWith(AfterMedia);
            foreach (var sent in SentByRequest.Values) queued.Add(sent.Guid);
            TeamForgeMediaAssets.CollectPendingGuids(queued);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var guid in Deferred(selected))
            {
                if (!seen.Add(guid) || queued.Contains(guid) || !OnlyHere.Contains(guid) || !IsHere(guid)) continue;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (TeamForgeConnectionService.AssetFilesAvailable && DeferredText.Contains(guid) && !incoming.Contains(guid) &&
                    IsNewAssetPath(path) && !IsScene(path)) text.Add(guid);
                if (TeamForgeConnectionService.AssetMediaAvailable && DeferredMedia.Contains(guid) &&
                    TeamForgeMediaAssets.CanQueueDeferred(guid, path)) media.Add(guid);
            }
            AddUnique(ToSend, text);
            TeamForgeMediaAssets.QueueImports(media);
            return text.Count + media.Count;
        }

        internal static void NoteRenamed(string guid, string path, string version)
        {
            if (version != null && HashOfFile(path) is { } hash && hash != version) Renamed[guid] = (hash, version);
        }

        // The same for a move by this user, which Unity already made. The new name alone is no edit
        // of the file: teammates get it with the move, and a teammate's edit of it is no conflict.
        private static void NoteOwnRename(string path, string from)
        {
            var guid = AssetDatabase.AssetPathToGUID(path);
            var (name, before) = (Path.GetFileNameWithoutExtension(path), Path.GetFileNameWithoutExtension(from));
            if (name == before || !IsWhole(path) || TeamForgeAssetMoves.IsPlacing(guid)) return;
            try
            {
                if (new FileInfo(path).Length > MaximumTextBytes) return;
                var text = ReadText(path);
                var old = HashOf(text.Replace($"m_Name: {YamlOf(name)}\n", $"m_Name: {YamlOf(before)}\n"));
                if (!Shared.TryGetValue(guid, out var shared))
                {
                    // One of the Project Baseline that was not read yet, and that nobody changed otherwise.
                    if (!_known.Contains(guid) || OnlyHere.Contains(guid)) return;
                    Shared[guid] = shared = old;
                }
                if (old == shared || (Renamed.TryGetValue(guid, out var renamed) && renamed == (old, shared))) Renamed[guid] = (HashOf(text), shared);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        internal static bool IsHere(string guid)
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

        // Keep ordinary small edits unchanged. Once a large text queue starts, pace it until it drains;
        // there is still only one outstanding file request, regardless of frame rate.
        internal static bool CanStartNextFile(int queued, double now, int limit, ref double next)
        {
            if (queued <= MaximumAtOnce && next == 0) return true;
            if (now < next) return false;
            next = now + SecondsBetween(limit);
            return true;
        }

        // A sixth of what the Coordinator takes from one Editor.
        private static double SecondsBetween(int limit) => limit > 0 ? Math.Max(0.05, 6.0 / limit) : 0.1;

        // Outside Play Mode, once this Session's files are known.
        internal static void Update()
        {
            if (EditorApplication.isUpdating) return;
            TeamForgeSharedFolders.Update();
            // First, so that a file whose name Unity changed goes to its new place.
            TeamForgeAssetMoves.Update();
            TeamForgeSharedDeletes.Update();
            TeamForgeSharedPackages.Update();
            TeamForgeSharedParts.Update();
            if (ToRead.Count != 0) ReadFiles();
            if (ToMake.Count != 0) Make();
            if (!TeamForgeConnectionService.AssetFilesAvailable) ToSend.Clear();
            // Each can be used by the next, such as a Material by a Prefab.
            if (ToSend.Count == 0)
            {
                _nextQueuedFile = 0;
                // What this Editor changed itself can still be on its way.
                if (SentByRequest.Count == 0) TakeBackNext();
                return;
            }
            if (SentByRequest.Count != 0 || !CanStartNextFile(ToSend.Count, EditorApplication.timeSinceStartup,
                TeamForgeConnectionService.ServerRateLimitPerSecond, ref _nextQueuedFile)) return;
            var guid = ToSend[0];
            ToSend.RemoveAt(0);
            // Deleted again before it was sent.
            if (!IsHere(guid)) return;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            TeamForgeSharedFolders.ShareFor(path);
            if (Scenes.TryGetValue(guid, out var scene))
            {
                var made = Message(SceneReference(guid), path, Pack(scene));
                if (TeamForgeConnectionService.SendAssetFile(made)) SentByRequest[made.requestId] = (guid, HashOf(scene), null);
                else ToSend.Add(guid);
                return;
            }
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (!CanSend(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) return;
            if (IsPrefab(path) && NestedOnlyHere(path) is { } nested)
            {
                var nestedGuid = AssetDatabase.AssetPathToGUID(nested);
                if (ToSend.Contains(nestedGuid)) ToSend.Add(guid);
                else if (TeamForgeMediaAssets.IsOnItsWay(nestedGuid)) AfterMedia.Add(guid);
                else NotShared(path, ($"it uses '{nested}', which teammates do not have yet", $"팀원에게 아직 없는 '{nested}'을(를) 씁니다"));
                return;
            }
            var text = ReadText(path);
            var hash = HashOf(text);
            if (Shared.TryGetValue(guid, out var shared))
            {
                var isSame = hash == shared || VersionOf(guid, path) == shared;
                if (isSame && !Back.Contains(guid)) return;
                if (!isSame && TeamForgeHierarchySyncService.IsPlacedInClosedScene(path))
                {
                    WaitForScene(guid, path);
                    return;
                }
            }
            var message = Message(reference, path, Pack(text));
            message.changedFrom = shared ?? string.Empty;
            if (!IsValid(message.asset, message.path, message.data, out _))
            {
                if (!TeamForgeMediaAssets.ShareOnce(guid, path)) NotShared(path, ("only a text asset of moderate size can be", "텍스트로 저장된 너무 크지 않은 asset만 공유할 수 있습니다"));
                return;
            }
            TeamForgeSharedDeletes.NoteUse(text);
            if (TeamForgeConnectionService.SendAssetFile(message))
            {
                SentByRequest[message.requestId] = (guid, hash, text);
                TeamForgeSharedParts.NoteSent(guid, path, text);
            }
            else ToSend.Add(guid);
        }

        // Where the user looks, because teammates have none of them.
        internal static void NoteTooMany(int count) => TeamForgeTeammateNews.Tell(TooMany(count, TeamForgeEditorLanguage.UseKorean()), true);

        internal static string TooMany(int count, bool korean) => korean
            ? $"파일 {count}개를 한꺼번에 가져와 팀원에게 보내지 않았습니다. {MaximumAtOnce}개 이하로 나누어 가져오거나 Project 창에서 공유할 파일이나 폴더를 선택한 뒤 Assets > TeamForge > Share Selected Bulk Imports를 실행하세요. Host가 Project를 다시 올릴 수도 있습니다."
            : $"{count} files were imported together and are not sent to teammates. Import {MaximumAtOnce} or fewer at a time, or select the files or their folder in the Project window and choose Assets > TeamForge > Share Selected Bulk Imports. The Host can also upload the Project again.";

        // Such as a library or a file that only another program can open. Once for each kind.
        private static void NoteOtherKind(string path) => NoteOther(path, Path.GetExtension(path).ToLowerInvariant(), OtherKind);

        // Listed for each file, and said once for all that are alike.
        private static void NoteOther(string path, string alike, Func<string, bool, string> text)
        {
            TeamForgeDifferences.Add(AssetDatabase.AssetPathToGUID(path), text(path, false), text(path, true));
            if (OtherKinds.Add(alike)) TeamForgeTeammateNews.Tell(text(path, TeamForgeEditorLanguage.UseKorean()), true);
        }

        internal static string OtherPlace(string path, bool korean) => korean
            ? $"'{path}'은(는) 팀원에게 가지 않습니다. Packages 폴더에 있는 파일은 Session 중에 보내지 않습니다. Host가 Project를 다시 올리면 전달됩니다."
            : $"'{path}' is not sent to teammates: files in the Packages folder are not shared during a Session. They get it once the Host uploads the Project again.";

        internal static string OtherKind(string path, bool korean) => korean
            ? $"'{path}'은(는) 팀원에게 가지 않습니다. TeamForge가 Session 중에 보내지 않는 종류입니다. 팀원이 직접 넣거나 Host가 Project를 다시 올리면 전달됩니다."
            : $"'{path}' is not sent to teammates: TeamForge does not share this kind of file during a Session. They add it themselves, or the Host uploads the Project again.";

        internal static readonly (string English, string Korean) ChangedTooSoon = ("it was changed before TeamForge had read what it replaces", "TeamForge가 바꾸기 전 내용을 읽기 전에 바뀌었습니다");
        internal static readonly (string English, string Korean) NotTaken = ("the Coordinator did not take it", "Session이 받지 않았습니다");

        internal static void NotShared(string path, (string English, string Korean) reason) => TeamForgeDifferences.Warn(AssetDatabase.AssetPathToGUID(path),
            $"'{path}' is not shared yet: {reason.English}. Teammates get it with the next Project Baseline.",
            $"'{path}'은(는) 아직 공유되지 않았습니다. {reason.Korean}. Host가 Project를 다시 올리면 전달됩니다.");

        // Teammates have it at `place`, where another file is here.
        internal static void NoteOtherName(string guid, string place, string path)
        {
            TeamForgeAssetMoves.NoteBeside(guid, place, path);
            TeamForgeDifferences.Warn(guid,
                $"A teammate's '{place}' is '{path}' in your Project, because you have another file there. What looks for it by name finds yours. Rename one of the two.",
                $"팀원의 '{place}'이(가) 내 프로젝트에는 '{path}'(으)로 들어왔습니다. 그 자리에 내 파일이 이미 있습니다. 이름으로 찾는 코드는 내 파일을 찾습니다. 둘 중 하나의 이름을 바꾸세요.");
        }

        // Once, and not for each file of a large pack.
        internal static void NoticeFull(string path) =>
            TeamForgeAssetEditService.Notice("files limit", $"'{path}' and perhaps others are not shared yet: this Session cannot hold more new files. " +
                "Teammates get them with the next Project Baseline.",
                $"'{path}' 등은 아직 공유되지 않았습니다. 이 Session에 새 파일을 더 넣을 수 없습니다. Host가 Project를 다시 올리면 전달됩니다.");

        private static bool CanSend(UnityEngine.Object asset) => TeamForgeAssetEdits.IsShareable(asset) ||
            (asset is GameObject ? PrefabUtility.GetPrefabAssetType(asset) is PrefabAssetType.Regular or PrefabAssetType.Variant
                : asset != null && IsWhole(AssetDatabase.GetAssetPath(asset)));

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_files_snapshot")
            {
                foreach (var file in TeamForgeProtocol.Deserialize<AssetFilesSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetFileDto>())
                    Receive(file);
            }
            else if (TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json) is { } applied)
            {
                if (applied.outcome != "kept" && !string.IsNullOrEmpty(applied.path))
                {
                    TeamForgeSharedDeletes.Returned(GuidOf(applied.asset));
                    // Not taken back any more either.
                    if (applied.connectionId != connection && !IsHere(GuidOf(applied.asset))) Offered.Remove(GuidOf(applied.asset));
                }
                if (applied.connectionId != connection)
                    Receive(new TeamForgeAssetFileDto { asset = applied.asset, path = applied.path, data = applied.data, replaces = applied.replaces });
                else if (SentByRequest.TryGetValue(applied.requestId, out var sent))
                {
                    SentByRequest.Remove(applied.requestId);
                    Unanswered.Remove(sent.Guid);
                    if (Back.Remove(sent.Guid) && !IsWhole(applied.path)) TeamForgeAssetEditService.ShareAll(sent.Guid,
                        Unpack(applied.data) is { } theirs && HashOf(theirs.Replace("\r\n", "\n")) != sent.Text ? applied.asset : null);
                    ForgetDeferred(sent.Guid);
                    TeamForgeDifferences.Remove(sent.Guid);
                    Offered[sent.Guid] = applied.asset;
                    Scenes.Remove(sent.Guid);
                    if (IsWhole(applied.path))
                    {
                        Shared[sent.Guid] = sent.Text;
                        if (sent.Contents != null) KeepText(sent.Guid, sent.Contents);
                    }
                    if (Renamed.TryGetValue(sent.Guid, out var renamed) && renamed.Version != sent.Text) Renamed.Remove(sent.Guid);
                    // Saved again while it was on its way.
                    if (IsWhole(applied.path) && VersionOf(sent.Guid, AssetDatabase.GUIDToAssetPath(sent.Guid)) is { } now && now != sent.Text)
                    {
                        if (!ToSend.Contains(sent.Guid)) ToSend.Add(sent.Guid);
                    }
                    else OnlyHere.Remove(sent.Guid);
                    NoteArrived(sent.Guid, applied.path);
                    TeamForgeHierarchySyncService.NotePrefabsChanged();
                }
            }
            // A Hierarchy row that comes next can be an instance of one.
            if (ToMake.Count != 0 && !EditorApplication.isUpdating) Make();
        }

        // The asset stays in this Project; it is not sent again by itself.
        internal static void OnRefused(ProtocolErrorMessage error)
        {
            TeamForgeAssetMoves.OnRefused(error);
            TeamForgeSharedDeletes.OnRefused(error);
            TeamForgeSharedPackages.OnRefused(error);
            TeamForgeMediaAssets.OnRefused(error);
            if (error?.requestId == null || !SentByRequest.TryGetValue(error.requestId, out var sent)) return;
            SentByRequest.Remove(error.requestId);
            Scenes.Remove(sent.Guid);
            // For the other, the teammate's file came first and took its place.
            if (error.code == "asset_files_limit") NoticeFull(AssetDatabase.GUIDToAssetPath(sent.Guid));
            else if (error.code != "asset_file_outdated") NotShared(AssetDatabase.GUIDToAssetPath(sent.Guid), NotTaken);
        }
    }
}
