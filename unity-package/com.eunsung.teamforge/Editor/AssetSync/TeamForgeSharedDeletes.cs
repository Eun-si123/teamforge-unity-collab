using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The files that teammates deleted in the Project window during a Session
    // (#1143). Nothing is deleted here by itself, because version control deletes
    // files too and the user can be using one right now. The TeamForge window
    // lists what is still here, and the user moves it to the trash or keeps it.
    // TeamForgeNewAssets notices what is deleted here and calls this.
    internal static class TeamForgeSharedDeletes
    {
        internal sealed class Offer
        {
            internal string Asset;
            // Where it is in this Project.
            internal string Path;
            internal string By;
        }

        private const int MaximumInMessage = 50;
        // More at once is another branch, or a new order of the whole Project.
        private const int MaximumAtOnce = 1000;
        private const double CheckSeconds = 0.5;
        // Whoever deleted it takes that back when a newer version was on its way to them.
        private const double OfferAfterSeconds = 1.0;

        // By GUID: what someone deleted, as the Session has it, and when that came.
        private static readonly Dictionary<string, (TeamForgeAssetDeleteDto File, double At)> Deleted = new Dictionary<string, (TeamForgeAssetDeleteDto, double)>(StringComparer.Ordinal);
        // By GUID: the path one had, or nothing when it is back.
        private static readonly Dictionary<string, string> ToSend = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly List<TeamForgeAssetDeleteDto> InFlight = new List<TeamForgeAssetDeleteDto>();
        private static string _requestId;
        // Deleted in this Project, by whoever uses it.
        private static readonly HashSet<string> Gone = new HashSet<string>(StringComparer.Ordinal);
        // The user wants to go on with these.
        private static readonly HashSet<string> KeptHere = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Told = new HashSet<string>(StringComparer.Ordinal);
        private static double _nextCheck;

        internal static IReadOnlyList<Offer> Offers { get; private set; } = Array.Empty<Offer>();
        internal static event Action Changed;

        internal static void Clear()
        {
            Lost();
            ToSend.Clear();
            Gone.Clear();
            KeptHere.Clear();
            Told.Clear();
        }

        // What teammates deleted comes again with the next snapshot, and mine is sent again.
        internal static void Lost()
        {
            Queue();
            Deleted.Clear();
        }

        private static void Queue()
        {
            foreach (var sent in InFlight) if (!ToSend.ContainsKey(sent.asset)) ToSend[sent.asset] = sent.path;
            InFlight.Clear();
            _requestId = null;
        }

        [Serializable]
        internal sealed class Kept
        {
            public List<string> toSend = new List<string>();
            public List<string> paths = new List<string>();
            public List<string> gone = new List<string>();
            public List<string> keptHere = new List<string>();
            public List<string> told = new List<string>();
        }

        internal static Kept Keep()
        {
            Queue();
            var kept = new Kept();
            kept.toSend.AddRange(ToSend.Keys);
            kept.paths.AddRange(ToSend.Values);
            kept.gone.AddRange(Gone);
            kept.keptHere.AddRange(KeptHere);
            kept.told.AddRange(Told);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            if (kept == null) return;
            for (var index = 0; index < kept.toSend.Count; index++) ToSend[kept.toSend[index]] = kept.paths[index];
            Gone.UnionWith(kept.gone);
            KeptHere.UnionWith(kept.keptHere);
            Told.UnionWith(kept.told);
        }

        // Mirrors server/src/asset-deletes.mjs. The Project Baseline names its Scene by path, so no Scene.
        internal static bool IsDeletedPath(string path) => TeamForgeAssetMoves.IsMovedPath(path);

        // By GUID and the path each had, without those that only this Project had.
        internal static void Note(List<(string Guid, string Path)> gone)
        {
            foreach (var (guid, _) in gone) Gone.Add(guid);
            if (gone.Count > MaximumAtOnce)
            {
                TeamForgeAssetEditService.Notice("many deleted", $"{gone.Count} files were deleted together in your Project only. Teammates keep them until the next Project Baseline.");
                return;
            }
            // Also one that a teammate deleted first.
            foreach (var (guid, path) in gone)
                if (Deleted.ContainsKey(guid)) ToSend.Remove(guid);
                else ToSend[guid] = path;
        }

        // Undone in the file system, or by version control.
        internal static void NoteBack(string guid)
        {
            if (Gone.Remove(guid)) ToSend[guid] = string.Empty;
        }

        // Someone shared the file itself again.
        internal static void Returned(string guid)
        {
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG del returned " + AssetDatabase.GUIDToAssetPath(guid) + " deleted " + Deleted.ContainsKey(guid) + " inflight " + InFlight.Exists(sent => sent.asset == guid) + " tosend " + ToSend.ContainsKey(guid));
            Gone.Remove(guid);
            Forget(guid);
            // My deletion was of what it was before, and nobody is to delete this one.
            ToSend.Remove(guid);
            if (InFlight.Exists(sent => sent.asset == guid && sent.path.Length != 0)) ToSend[guid] = string.Empty;
        }

        // Deleted here, and nobody shared it again since.
        internal static bool IsGone(string guid) => Gone.Contains(guid);

        private static void Forget(string guid)
        {
            Deleted.Remove(guid);
            KeptHere.Remove(guid);
            Told.Remove(guid);
        }

        // Once this Session's assets are known.
        internal static void Update()
        {
            if (!TeamForgeConnectionService.AssetDeletesAvailable) ToSend.Clear();
            else Send();
        }

        private static void Send()
        {
            if (_requestId != null || ToSend.Count == 0) return;
            var deletes = new List<TeamForgeAssetDeleteDto>();
            foreach (var pair in ToSend)
            {
                if (deletes.Count == MaximumInMessage) break;
                deletes.Add(new TeamForgeAssetDeleteDto { asset = pair.Key, path = pair.Value });
            }
            var message = new AssetDeletesMessage
            {
                type = "asset_deletes",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(),
                deletes = deletes.ToArray(),
            };
            if (!TeamForgeConnectionService.SendAssetDeletes(message)) return;
            _requestId = message.requestId;
            InFlight.AddRange(deletes);
            foreach (var sent in deletes) { ToSend.Remove(sent.asset); UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG del sent " + sent.asset + " " + sent.path); }
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_deletes_snapshot")
            {
                foreach (var file in TeamForgeProtocol.Deserialize<AssetDeletesSnapshotMessage>(json)?.deletes ?? Array.Empty<TeamForgeAssetDeleteDto>()) Receive(file);
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetDeletesAppliedMessage>(json);
            foreach (var file in applied?.deletes ?? Array.Empty<TeamForgeAssetDeleteDto>()) Receive(file);
            if (applied == null || applied.connectionId != connection || applied.requestId != _requestId) return;
            InFlight.Clear();
            _requestId = null;
        }

        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId == null || error.requestId != _requestId) return;
            var path = InFlight.Find(sent => sent.path.Length != 0)?.path;
            InFlight.Clear();
            _requestId = null;
            if (path != null) TeamForgeAssetEditService.Notice("deletes refused", $"Teammates are not told that '{path}' was deleted: " +
                (error.code == "asset_deletes_limit" ? "this Session cannot hold more deleted files." : "the Coordinator did not take it."));
        }

        private static void Receive(TeamForgeAssetDeleteDto file)
        {
            if (!TeamForgeMediaFiles.IsGuid(file?.asset) || file.path == null || (file.path.Length != 0 && !IsDeletedPath(file.path)))
                TeamForgeDiagnostics.Warning("Rejected an invalid deletion of an asset.");
            else if (file.path.Length == 0) { UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG del back " + AssetDatabase.GUIDToAssetPath(file.asset)); Forget(file.asset); }
            else { UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG del told " + file.path + " by " + file.by + " way " + IsOnItsWay(file.asset)); Deleted[file.asset] = (file, EditorApplication.timeSinceStartup); }
        }

        internal static void Refresh()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < _nextCheck) return;
            _nextCheck = now + CheckSeconds;
            var offers = new List<Offer>();
            foreach (var (file, at) in Deleted.Values)
                if (now >= at + OfferAfterSeconds && !KeptHere.Contains(file.asset) && TeamForgeNewAssets.IsHere(file.asset) && !IsOnItsWay(file.asset) && AssetDatabase.GUIDToAssetPath(file.asset) is var path && IsDeletedPath(path))
                    offers.Add(new Offer { Asset = file.asset, Path = path, By = file.by ?? string.Empty });
            offers.Sort((one, other) => string.CompareOrdinal(one.Path, other.Path));
            if (IsSame(offers)) return;
            Offers = offers;
            Changed?.Invoke();
            var isAnyNew = false;
            foreach (var offer in offers) isAnyNew |= Told.Add(offer.Asset);
            if (!isAnyNew) return;
            TeamForgeTeammateNews.Tell(Summary(offers, TeamForgeEditorLanguage.UseKorean()));
        }

        // Changed here since. Once that is shared, everyone has the file again.
        private static bool IsOnItsWay(string guid) => TeamForgeNewAssets.IsOnItsWay(guid) || TeamForgeMediaAssets.IsOnItsWay(guid);

        internal static string Summary(IReadOnlyList<Offer> offers, bool isKorean)
        {
            var who = TeamForgeTeammateNews.Who(offers.Select(offer => offer.By), isKorean);
            var count = offers.Count;
            return isKorean ? $"{who}: 파일 {count}개를 지웠어요. 내 프로젝트에는 그대로 있어요. Window > TeamForge > Collaboration에서 정할 수 있어요."
                : $"{who} deleted {count} file{(count == 1 ? string.Empty : "s")}. Your Project still has {(count == 1 ? "it" : "them")}. Decide in Window > TeamForge > Collaboration.";
        }

        internal static string Describe(Offer offer) => offer.By.Length == 0 ? offer.Path : $"{offer.Path} · {offer.By}";

        // The user goes on with these, and is not asked again.
        internal static void KeepHere(IEnumerable<Offer> offers)
        {
            foreach (var offer in offers) KeptHere.Add(offer.Asset);
            _nextCheck = 0;
            Refresh();
        }

        // Exactly what was shown to the user. To the trash of this computer, unless a test cannot use one.
        internal static void DeleteHere(IEnumerable<Offer> offers, bool isToTrash = true)
        {
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG del here " + string.Join(", ", offers.Select(offer => offer.Path + " " + Deleted.ContainsKey(offer.Asset) + " way " + IsOnItsWay(offer.Asset))));
            var paths = new List<string>();
            var held = new List<string>();
            foreach (var offer in offers)
                if (Deleted.ContainsKey(offer.Asset) && AssetDatabase.GUIDToAssetPath(offer.Asset) == offer.Path && TeamForgeNewAssets.IsHere(offer.Asset) && !IsOnItsWay(offer.Asset))
                    (HasUnsavedChanges(offer.Asset, offer.Path) ? held : paths).Add(offer.Path);
            var failed = new List<string>();
            if (paths.Count != 0 && isToTrash) AssetDatabase.MoveAssetsToTrash(paths.ToArray(), failed);
            else if (paths.Count != 0) AssetDatabase.DeleteAssets(paths.ToArray(), failed);
            foreach (var path in paths) if (!failed.Contains(path)) TeamForgeAssetMoves.RemoveEmptied(path.Substring(0, path.LastIndexOf('/')));
            if (held.Count != 0) TeamForgeDiagnostics.Warning($"Not deleted, because you have unsaved changes in it: {string.Join(", ", held)}");
            if (failed.Count != 0) TeamForgeDiagnostics.Warning($"Unity could not delete: {string.Join(", ", failed)}");
            _nextCheck = 0;
            Refresh();
        }

        // Deletion is not limited to whole-file assets: an unsaved Material,
        // ScriptableObject, subasset or importer change must also be preserved.
        internal static bool HasUnsavedChanges(string guid, string path)
        {
            if (TeamForgeNewAssets.IsDirtyPrefabStage(guid)) return true;
            if (Array.Exists(AssetDatabase.LoadAllAssetsAtPath(path), asset => asset != null && EditorUtility.IsDirty(asset))) return true;
            var importer = AssetImporter.GetAtPath(path);
            return importer != null && EditorUtility.IsDirty(importer);
        }

        private static bool IsSame(List<Offer> offers)
        {
            if (offers.Count != Offers.Count) return false;
            for (var index = 0; index < offers.Count; index++)
                if (offers[index].Asset != Offers[index].Asset || Describe(offers[index]) != Describe(Offers[index])) return false;
            return true;
        }
    }
}
