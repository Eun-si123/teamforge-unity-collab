using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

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
            // The name of an open Scene that uses it, if any.
            internal string UsedIn = string.Empty;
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
        // Of these, those that teammates were not told of, because they were too many.
        private static readonly HashSet<string> Quiet = new HashSet<string>(StringComparer.Ordinal);
        // Deleted in this Project, and a teammate's newer version is on its way here.
        private static readonly HashSet<string> Returning = new HashSet<string>(StringComparer.Ordinal);
        // The user wants to go on with these.
        private static readonly HashSet<string> KeptHere = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Told = new HashSet<string>(StringComparer.Ordinal);
        // Those that this user went on to use, and that went to everyone again.
        private static readonly HashSet<string> Used = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Regex AnyGuid = new Regex("(?<![0-9a-f])[0-9a-f]{32}(?![0-9a-f])", RegexOptions.CultureInvariant);
        private static double _nextCheck;
        private const double LookSeconds = 3.0;
        private static double _nextLook;
        // By path: an open Scene that has it, as of the last look.
        private static readonly Dictionary<string, string> InUse = new Dictionary<string, string>(StringComparer.Ordinal);

        internal static IReadOnlyList<Offer> Offers { get; private set; } = Array.Empty<Offer>();
        internal static event Action Changed;

        internal static void Clear()
        {
            Lost();
            ToSend.Clear();
            Gone.Clear();
            Quiet.Clear();
            KeptHere.Clear();
            Told.Clear();
        }

        // What teammates deleted comes again with the next snapshot, and mine is sent again.
        internal static void Lost()
        {
            Queue();
            Deleted.Clear();
            Used.Clear();
            Returning.Clear();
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
            public List<string> quiet = new List<string>();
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
            kept.quiet.AddRange(Quiet);
            kept.keptHere.AddRange(KeptHere);
            kept.told.AddRange(Told);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            if (kept == null) return;
            for (var index = 0; index < kept.toSend.Count; index++) ToSend[kept.toSend[index]] = kept.paths[index];
            Gone.UnionWith(kept.gone);
            if (kept.quiet != null) Quiet.UnionWith(kept.quiet);
            KeptHere.UnionWith(kept.keptHere);
            Told.UnionWith(kept.told);
        }

        // Mirrors server/src/asset-deletes.mjs. Whoever joins next needs the Scene of the Project Baseline, so no Scene.
        internal static bool IsDeletedPath(string path) => TeamForgeAssetMoves.IsMovedPath(path) && !TeamForgeNewAssets.IsScene(path);

        // By GUID and the path each had, without those that only this Project had.
        internal static void Note(List<(string Guid, string Path)> gone)
        {
            foreach (var (guid, _) in gone) Gone.Add(guid);
            if (gone.Count > MaximumAtOnce)
            {
                foreach (var (guid, _) in gone) Quiet.Add(guid);
                TeamForgeAssetEditService.Notice("many deleted", $"{gone.Count} files were deleted together in your Project only. Teammates keep them until the next Project Baseline.",
                    $"파일 {gone.Count}개를 한꺼번에 지워서 내 프로젝트에서만 지워졌습니다. 팀원에게는 Host가 Project를 다시 올릴 때까지 남아 있습니다.");
                return;
            }
            // Also one that a teammate deleted first.
            foreach (var (guid, path) in gone)
                if (Deleted.ContainsKey(guid)) ToSend.Remove(guid);
                else ToSend[guid] = path;
        }

        // Undone in the file system, or by version control. False for one that no teammate heard of.
        internal static bool NoteBack(string guid)
        {
            if (!Gone.Remove(guid) | Quiet.Remove(guid)) return false;
            ToSend[guid] = string.Empty;
            return true;
        }

        // What goes to teammates names a file that one of them deleted, and they need it again for that.
        internal static void NoteUse(string text)
        {
            if (Deleted.Count == 0 || string.IsNullOrEmpty(text)) return;
            foreach (Match match in AnyGuid.Matches(text)) if (Deleted.ContainsKey(match.Value)) NoteUseOf(AssetDatabase.GUIDToAssetPath(match.Value));
        }

        // The same for an asset with all that it is made of.
        internal static void NoteUseOf(string path)
        {
            if (Deleted.Count == 0 || string.IsNullOrEmpty(path)) return;
            foreach (var used in AssetDatabase.GetDependencies(path, true))
                if (AssetDatabase.AssetPathToGUID(used) is var guid && Deleted.ContainsKey(guid) && TeamForgeNewAssets.IsHere(guid) && !IsOnItsWay(guid) && Used.Add(guid))
                    TeamForgeNewAssets.ShareAgain(guid);
        }

        // Someone shared the file itself again. `isWritten` when a newer version than the one that was deleted here
        // is put into this Project: teammates can have been told of that deletion while it was on its way.
        internal static void Returned(string guid, bool isWritten = false)
        {
            var isTold = (isWritten && Deleted.ContainsKey(guid)) || InFlight.Exists(sent => sent.asset == guid && sent.path.Length != 0);
            if (Gone.Remove(guid) && !TeamForgeNewAssets.IsHere(guid)) Returning.Add(guid);
            Quiet.Remove(guid);
            Forget(guid);
            // My deletion was of what it was before, and nobody is to delete this one.
            ToSend.Remove(guid);
            if (isTold) ToSend[guid] = string.Empty;
        }

        // Deleted here, and nobody shared it again since.
        internal static bool IsGone(string guid) => Gone.Contains(guid);

        // The same, and a teammate deleted theirs too, after the last version that anyone shared.
        internal static bool IsGoneForBoth(string guid) => Gone.Contains(guid) && Deleted.ContainsKey(guid);

        private static void Forget(string guid)
        {
            Deleted.Remove(guid);
            KeptHere.Remove(guid);
            Told.Remove(guid);
            Used.Remove(guid);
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
                // The file itself says that it is back, and whoever deleted theirs gets it with that.
                if (pair.Value.Length == 0 && IsOnItsWay(pair.Key)) continue;
                deletes.Add(new TeamForgeAssetDeleteDto { asset = pair.Key, path = pair.Value });
            }
            if (deletes.Count == 0) return;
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
            foreach (var sent in deletes) ToSend.Remove(sent.asset);
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_deletes_snapshot")
            {
                foreach (var file in TeamForgeProtocol.Deserialize<AssetDeletesSnapshotMessage>(json)?.deletes ?? Array.Empty<TeamForgeAssetDeleteDto>())
                    Receive(file, file?.by == TeamForgeConnectionService.Settings.UserName?.Trim());
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetDeletesAppliedMessage>(json);
            foreach (var file in applied?.deletes ?? Array.Empty<TeamForgeAssetDeleteDto>()) Receive(file, applied.connectionId == connection);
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
                (error.code == "asset_deletes_limit" ? "this Session cannot hold more deleted files." : "the Coordinator did not take it."),
                $"'{path}'을(를) 지운 것은 팀원에게 알리지 못했습니다. " + (error.code == "asset_deletes_limit" ? "이 Session에서 알릴 수 있는 수를 넘었습니다." : "Session이 받지 않았습니다."));
        }

        private static void Receive(TeamForgeAssetDeleteDto file, bool isMine)
        {
            if (!TeamForgeMediaFiles.IsGuid(file?.asset) || file.path == null || (file.path.Length != 0 && !IsDeletedPath(file.path)))
                TeamForgeDiagnostics.Warning("Rejected an invalid deletion of an asset.");
            else if (file.path.Length == 0)
            {
                // Someone took back their own deletion. Mine still holds, and the Session kept only one of the two.
                if (!isMine && IsGoneForBoth(file.asset) && !Quiet.Contains(file.asset) && !TeamForgeNewAssets.IsHere(file.asset) && !ToSend.ContainsKey(file.asset))
                    ToSend[file.asset] = Deleted[file.asset].File.path;
                Forget(file.asset);
            }
            else
            {
                Deleted[file.asset] = (file, EditorApplication.timeSinceStartup);
                if (isMine) return;
                // It is about the newer version, so nothing takes this one back, and that version is not to come here any more.
                if (ToSend.TryGetValue(file.asset, out var path) && path.Length == 0) ToSend.Remove(file.asset);
                if (Returning.Remove(file.asset) && !TeamForgeNewAssets.IsHere(file.asset)) Gone.Add(file.asset);
                if (Gone.Contains(file.asset)) TeamForgeMediaAssets.StopGetting(file.asset);
            }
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
            if (offers.Count != 0) LookForUses(now);
            foreach (var offer in offers) if (InUse.TryGetValue(offer.Path, out var scene)) offer.UsedIn = scene;
            if (IsSame(offers)) return;
            Offers = offers;
            Changed?.Invoke();
            var isAnyNew = false;
            foreach (var offer in offers) isAnyNew |= Told.Add(offer.Asset);
            if (!isAnyNew) return;
            TeamForgeTeammateNews.Tell(Summary(offers, TeamForgeEditorLanguage.UseKorean()));
        }

        // What the files of the open Scenes use, and the Prefabs and models placed in them since.
        private static void LookForUses(double now)
        {
            if (now < _nextLook) return;
            _nextLook = now + LookSeconds;
            InUse.Clear();
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (scene.isLoaded && !string.IsNullOrEmpty(scene.path))
                    foreach (var used in AssetDatabase.GetDependencies(scene.path, true)) InUse[used] = scene.name;
            }
            foreach (var (guid, scene) in TeamForgeHierarchySyncService.PlacedSources())
                if (AssetDatabase.GUIDToAssetPath(guid) is { Length: > 0 } path)
                    foreach (var used in AssetDatabase.GetDependencies(path, true)) InUse[used] = scene;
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

        internal static string Describe(Offer offer, bool isKorean) => (offer.By.Length == 0 ? offer.Path : $"{offer.Path} · {offer.By}") +
            (offer.UsedIn.Length == 0 ? string.Empty : isKorean ? $" · 열린 Scene '{offer.UsedIn}'에서 쓰고 있어요" : $" · used in the open Scene '{offer.UsedIn}'");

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
            var paths = new List<string>();
            var held = new List<string>();
            foreach (var offer in offers)
                if (Deleted.ContainsKey(offer.Asset) && AssetDatabase.GUIDToAssetPath(offer.Asset) == offer.Path && TeamForgeNewAssets.IsHere(offer.Asset) && !IsOnItsWay(offer.Asset))
                    (HasUnsavedChanges(offer.Asset, offer.Path) ? held : paths).Add(offer.Path);
            var failed = new List<string>();
            if (paths.Count != 0 && isToTrash) AssetDatabase.MoveAssetsToTrash(paths.ToArray(), failed);
            else if (paths.Count != 0) AssetDatabase.DeleteAssets(paths.ToArray(), failed);
            foreach (var path in paths) if (!failed.Contains(path)) TeamForgeAssetMoves.RemoveEmptied(path.Substring(0, path.LastIndexOf('/')));
            if (held.Count != 0) TeamForgeTeammateNews.Tell($"Not deleted, because you have unsaved changes in it: {string.Join(", ", held)}",
                $"저장하지 않은 변경이 있어서 지우지 않았어요: {string.Join(", ", held)}");
            if (failed.Count != 0) TeamForgeTeammateNews.Tell($"Unity could not delete: {string.Join(", ", failed)}", $"Unity가 지우지 못했어요: {string.Join(", ", failed)}");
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
                if (offers[index].Asset != Offers[index].Asset || Describe(offers[index], false) != Describe(Offers[index], false)) return false;
            return true;
        }
    }
}
