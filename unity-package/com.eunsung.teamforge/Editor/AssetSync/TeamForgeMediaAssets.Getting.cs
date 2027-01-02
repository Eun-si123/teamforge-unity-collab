using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // What teammates have sent: asks for it, looks after it and puts it in its place.
    internal static partial class TeamForgeMediaAssets
    {
        // Also where it goes: that can be another assembly.
        private static string VersionOf(Wanted wanted) => wanted.File.asset + ":" + wanted.Hash + ":" + PlaceOf(wanted);

        // A teammate can have moved it since.
        private static string PlaceOf(Wanted wanted) => TeamForgeAssetMoves.PathOf(wanted.File.asset, wanted.File.path);

        // Not one that is the same here already.
        private static bool IsUpToUser(Wanted wanted) => wanted.IsCode && wanted.Own?.Hash != wanted.Hash &&
            !TeamForgeSharedScripts.Taken.Contains(VersionOf(wanted));

        // What the user can take now, by path.
        internal static List<TeamForgeSharedScripts.Offer> Offers()
        {
            var offers = new List<TeamForgeSharedScripts.Offer>();
            foreach (var wanted in ToGet.Values)
            {
                if (!IsUpToUser(wanted)) continue;
                var isHere = TeamForgeNewAssets.IsHere(wanted.File.asset);
                // Being read, to tell what it replaces.
                if (isHere && wanted.Own == null) continue;
                offers.Add(new TeamForgeSharedScripts.Offer { Version = VersionOf(wanted), Asset = wanted.File.asset,
                    CanLook = wanted.File.size <= MaximumSeenBytes, Path = PlaceOf(wanted), By = wanted.File.by ?? string.Empty,
                    IsNew = !isHere, IsChangedHere = isHere && IsChangedHere(wanted), IsBlocked = !isHere && IsPlaceTaken(PlaceOf(wanted)) });
            }
            return offers;
        }

        // Then the teammate did not make theirs from it, and it is kept as a copy.
        private static bool IsChangedHere(Wanted wanted)
        {
            var isShared = Shared.TryGetValue(wanted.File.asset, out var shared) && shared.Here == wanted.Own.Hash;
            // The list of what it replaces ends somewhere, and an offer can wait for long.
            return !(isShared && shared.IsInStep) &&
                Array.IndexOf(wanted.File.replaces ?? Array.Empty<string>(), isShared ? shared.Hash : wanted.Own.Hash) < 0;
        }

        // What an offered script says, before the user decides. None of it goes to a file.
        internal static void Look(string version)
        {
            foreach (var wanted in ToGet.Values)
                if (wanted.Seen == null && wanted.File.size <= MaximumSeenBytes && VersionOf(wanted) == version) wanted.Seen = new MemoryStream();
        }

        // Null while it is on its way, or when it is not offered any more.
        internal static byte[] Seen(string version)
        {
            foreach (var wanted in ToGet.Values)
                if (IsSeen(wanted) && VersionOf(wanted) == version) return wanted.Seen.ToArray();
            return null;
        }

        private static bool IsSeen(Wanted wanted) => wanted.Seen != null && wanted.Seen.Length == wanted.File.size;

        // Under another name it would be the same class twice.
        private static bool IsPlaceTaken(string path) => File.Exists(path) || File.Exists(path + ".meta");

        private static string PartOf(Wanted wanted) => Folder + "/" + wanted.File.sha256;

        private static bool IsCurrent(Wanted wanted) => ToGet.TryGetValue(wanted.File.asset, out var current) && current == wanted;

        // True when a message went out.
        private static bool Get()
        {
            if (_getting != null) return false;
            Wanted next = null;
            foreach (var wanted in ToGet.Values)
            {
                if (wanted.Seen != null && !IsSeen(wanted) && IsUpToUser(wanted)) return Ask(wanted, wanted.Seen.Length, true);
                if (wanted.HasContents || _checked == wanted || IsUpToUser(wanted) || (wanted.Own == null && TeamForgeNewAssets.IsHere(wanted.File.asset))) continue;
                // Only the import settings changed.
                if (wanted.Own?.Sha256 == wanted.File.sha256) wanted.HasContents = true;
                // An object can be waiting for a model.
                else if (next == null || (TeamForgeMediaFiles.IsModel(wanted.File.path) && !TeamForgeMediaFiles.IsModel(next.File.path))) next = wanted;
            }
            if (next == null) return false;
            var part = new FileInfo(PartOf(next));
            var offset = part.Exists && part.Length <= next.File.size ? part.Length : 0;
            if (offset == next.File.size)
            {
                if (_check != null) return false;
                var (path, sha256, name) = (part.FullName, next.File.sha256, next.File.path);
                _checked = next;
                _check = Task.Run(() => TeamForgeMediaFiles.IsComplete(path, sha256, name));
                return false;
            }
            return Ask(next, offset, false);
        }

        private static bool Ask(Wanted wanted, long offset, bool isToSee)
        {
            var message = Message("asset_media_get", new AssetMediaPartMessage { sha256 = wanted.File.sha256, offset = offset, length = Down.Bytes });
            if (!TeamForgeConnectionService.SendAssetMedia(message)) return false;
            _getting = wanted;
            _getRequestId = message.requestId;
            _getOffset = offset;
            _isGettingToSee = isToSee;
            Down.Asked();
            return true;
        }

        private static void FinishCheck()
        {
            if (_check == null || !_check.IsCompleted) return;
            var isComplete = _check.Status == TaskStatus.RanToCompletion && _check.Result;
            var wanted = _checked;
            _check = null;
            _checked = null;
            if (isComplete) wanted.HasContents = true;
            else if (wanted.WasDamaged) GiveUp(wanted, "it arrived damaged");
            else
            {
                wanted.WasDamaged = true;
                Remove(wanted);
            }
        }

        private static void Remove(Wanted wanted)
        {
            foreach (var other in ToGet.Values) if (other != wanted && other.File.sha256 == wanted.File.sha256) return;
            try { File.Delete(PartOf(wanted)); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        // What the user changed meanwhile does not wait for it any more either.
        private static void NoLongerGet(string guid)
        {
            ToGet.Remove(guid);
            TeamForgeAssetEditService.TakeBack("script " + guid);
        }

        private static void GiveUp(Wanted wanted, string reason)
        {
            if (!IsCurrent(wanted)) return;
            NoLongerGet(wanted.File.asset);
            Remove(wanted);
            TeamForgeDifferences.Warn(wanted.File.asset, $"A teammate's '{wanted.File.path}' could not be added: {reason}. You get it with the next Project Baseline.",
                $"팀원의 '{wanted.File.path}'을(를) 넣지 못했습니다. Host가 Project를 다시 올리면 받을 수 있습니다.");
            _isReleaseDue = true;
        }

        private static void TryAgain(Wanted wanted, string reason)
        {
            if (++wanted.Tries >= MaximumTries) GiveUp(wanted, reason);
        }

        // Checked again although the Coordinator did: this is written into the user's own Project.
        internal static bool TryRead(TeamForgeAssetMediaDto file, out string meta, out string hash)
        {
            meta = TeamForgeNewAssets.Unpack(file.meta)?.Replace("\r\n", "\n");
            hash = null;
            if (!TeamForgeMediaFiles.IsGuid(file.asset) || !TeamForgeMediaFiles.IsSha256(file.sha256) || file.size < 1 || file.size > MaximumFileBytes ||
                !TeamForgeMediaFiles.IsMediaPath(file.path) || !TeamForgeMediaFiles.IsValidMeta(meta, file.asset, file.path)) return false;
            hash = TeamForgeMediaFiles.HashOf(file.sha256, meta);
            return true;
        }

        // `isNews` is false for what the Session had before, which may have been deleted here since.
        private static void Receive(TeamForgeAssetMediaDto file, bool isNews = false)
        {
            if (!TryRead(file, out var meta, out var hash))
            {
                TeamForgeDiagnostics.Warning("Rejected an invalid media file.");
                return;
            }
            InSession.Add(file.asset);
            if (ToGet.TryGetValue(file.asset, out var before)) TeamForgeSharedScripts.Taken.Remove(VersionOf(before));
            _isReleaseDue |= ToGet.Remove(file.asset);
            var isMine = Unanswered.Remove(file.asset, out var sent) && sent == hash;
            var isTakenBack = !TeamForgeAssetEditService.IsReady && TakenBack.Remove(file.asset, out var deleted) && deleted == hash && !TeamForgeNewAssets.IsHere(file.asset);
            if (isMine || isTakenBack)
            {
                // It arrived, and what I did to it after that is still to be sent.
                Shared[file.asset] = new SharedFile { Hash = hash, Here = hash, IsInStep = true };
                Fresh.Remove(file.asset);
                if (isMine) TeamForgeNewAssets.NoteArrived(file.asset, file.path);
                NoteDeleted();
                return;
            }
            if (Shared.TryGetValue(file.asset, out var shared) && shared.Hash == hash && (!isNews || TeamForgeNewAssets.IsHere(file.asset))) return;
            ToGet[file.asset] = new Wanted { File = file, Meta = meta, Hash = hash };
            // It may be here already, or have been changed here too.
            if (TeamForgeNewAssets.IsHere(file.asset)) ToRead.Insert(0, file.asset);
            else if (TeamForgeSharedDeletes.IsGoneForBoth(file.asset)) StopGetting(file.asset);
        }

        private static void Take(AssetMediaChunkMessage chunk)
        {
            if (chunk == null || _getting == null || chunk.requestId != _getRequestId) return;
            var wanted = _getting;
            _getting = null;
            Down.Answered();
            if (!IsCurrent(wanted)) return;
            try
            {
                var bytes = Convert.FromBase64String(chunk.data ?? string.Empty);
                if (_isGettingToSee)
                {
                    if (bytes.Length == 0 || wanted.Seen.Length + bytes.Length > wanted.File.size) throw new FormatException("it arrived damaged");
                    wanted.Seen.Write(bytes, 0, bytes.Length);
                    if (!IsSeen(wanted)) return;
                    wanted.Seen.Position = 0;
                    if (TeamForgeMediaFiles.Sha256Of(wanted.Seen) == wanted.File.sha256) return;
                    wanted.Seen = new MemoryStream();
                    throw new FormatException("it arrived damaged");
                }
                Directory.CreateDirectory(Folder);
                using (var part = new FileStream(PartOf(wanted), _getOffset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write))
                {
                    part.Position = _getOffset;
                    part.Write(bytes, 0, bytes.Length);
                }
                wanted.Tries = 0;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is FormatException)
            {
                TryAgain(wanted, exception.Message);
            }
        }

        // Never while a script compiles, in Play Mode or in the middle of a drag.
        private static void Import(double now)
        {
            if (ToGet.Count == 0 || now < _nextImport || GUIUtility.hotControl != 0 || EditorApplication.isPlayingOrWillChangePlaymode ||
                EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (now < _nextImportWhileMoreComes)
                foreach (var wanted in ToGet.Values) if (!wanted.HasContents && !IsUpToUser(wanted)) return;
            var ready = new List<Wanted>();
            foreach (var wanted in ToGet.Values)
                if (!wanted.HasContents) continue;
                else if (LacksPackage(wanted)) TellOfPackage(wanted);
                else if (!HasUnsavedChanges(wanted)) ready.Add(wanted);
            // Scripts use each other, so all that were taken come together and compile once.
            foreach (var wanted in ToGet.Values)
            {
                if (wanted.HasContents || !wanted.IsCode || IsUpToUser(wanted)) continue;
                ready.RemoveAll(other => other.IsCode);
                break;
            }
            if (ready.Count == 0) return;
            // One that gets another name can leave its place to a new one.
            ready.Sort((one, other) => TeamForgeNewAssets.IsHere(other.File.asset).CompareTo(TeamForgeNewAssets.IsHere(one.File.asset)));
            _nextImport = now + RetrySeconds;
            var paths = new List<string>();
            var written = new List<Wanted>();
            var isModelReplaced = false;
            foreach (var wanted in ready)
            {
                try
                {
                    var here = TeamForgeNewAssets.IsHere(wanted.File.asset) ? AssetDatabase.GUIDToAssetPath(wanted.File.asset) : null;
                    if (!TryWrite(wanted, here, paths)) continue;
                    written.Add(wanted);
                    isModelReplaced |= here != null && TeamForgeMediaFiles.IsModel(here);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    TryAgain(wanted, exception.Message);
                }
            }
            _isReleaseDue |= written.Count != 0;
            foreach (var wanted in written)
            {
                var guid = wanted.File.asset;
                Importing.Add(guid);
                NoLongerGet(guid);
                TeamForgeSharedScripts.Taken.Remove(VersionOf(wanted));
                Changed.Remove(guid);
                Fresh.Remove(guid);
                Unknown.Remove(guid);
                ToSend.RemoveAll(file => file.Guid == guid);
                Shared[guid] = new SharedFile { Hash = wanted.Hash, Here = wanted.Hash, IsInStep = true };
                Back.Remove(guid);
                // Newer than the one that was deleted here, and nobody is to delete it.
                if (TeamForgeSharedDeletes.IsGone(guid)) TeamForgeSharedDeletes.Returned(guid, true);
                TeamForgeNewAssets.SetOnlyHere(guid, false);
                TeamForgeDifferences.Remove(guid);
                if (wanted.Renamed is { } other) TeamForgeNewAssets.NoteOtherName(guid, other.Place, other.Path);
            }
            try
            {
                if (paths.Count != 0)
                {
                    foreach (var path in paths) if (TeamForgeMediaFiles.IsData(path)) TeamForgeNewAssets.ForgetUndoOf(path);
                    AssetDatabase.StartAssetEditing();
                    try { foreach (var path in paths) AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
                    finally { AssetDatabase.StopAssetEditing(); }
                }
            }
            finally { Importing.Clear(); }
            // A model uses the picture itself, so only a new one matters. What an .mtl file says is in the imported model.
            foreach (var wanted in written)
                if (TeamForgeMediaFiles.IsPicture(wanted.File.path) ? wanted.Own == null : TeamForgeMediaFiles.IsColors(wanted.File.path))
                    NewToModels.Add(Path.GetFileName(wanted.File.path));
            var done = EditorApplication.timeSinceStartup;
            _nextImportWhileMoreComes = done + Math.Min(LongestImportPause, (done - now) * WorkPerImport);
            foreach (var wanted in written)
            {
                var guid = wanted.File.asset;
                if (wanted.Merged != null) Shared[guid].HasBase = TryKeepBase(BaseOf(guid), PartOf(wanted));
                Remove(wanted);
                // Unity did not take it.
                if (!TeamForgeNewAssets.IsHere(guid)) continue;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                Stamps[guid] = TeamForgeMediaFiles.StampOf(path);
                Shared[guid].Here = TeamForgeMediaFiles.HashOf(wanted.File.sha256, TeamForgeMediaFiles.ReadMeta(path));
                if (wanted.Merged == null) KeepBase(guid, path, Stamps[guid]);
                else
                {
                    // It differs from what everyone has, so it is sent like any other change.
                    Changed.Add(guid);
                    ToRead.Insert(0, guid);
                    TeamForgeNewAssets.SetOnlyHere(guid, true);
                    TeamForgeTeammateNews.TellMerged(path);
                }
            }
            // Saved like any other change, so that everyone gets the work of both.
            foreach (var wanted in written)
                if (wanted.Painted != null && AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(wanted.File.asset)) is { } theirs &&
                    TeamForgeTerrainMerge.Apply(wanted.Painted, theirs)) AssetDatabase.SaveAssetIfDirty(theirs);
            if (isModelReplaced) TeamForgeHierarchySyncService.NoteTeammatesPrefab();
            TeamForgeSceneEnvironment.ShowBakedAgain(paths);
            if (paths.Count != 0) TeamForgeDiagnostics.Info($"Added or updated {paths.Count} asset(s) from a teammate: {string.Join(", ", paths)}");
        }

        private static void TellOfPackage(Wanted wanted)
        {
            if (wanted.IsToldOfPackage) return;
            wanted.IsToldOfPackage = true;
            var path = PlaceOf(wanted);
            TeamForgeDifferences.Warn(wanted.File.asset,
                $"A teammate's '{path}' is not in your Project yet, because the Unity package that reads such files is not. It comes by itself once you have the package: press 'Do the same here' if this window shows it, or install it in the Package Manager.",
                $"팀원의 '{path}'은(는) 아직 들어오지 않았습니다. 이런 파일을 읽는 Unity 패키지가 내 프로젝트에 없습니다. 이 창에 '나도 맞추기'가 있으면 누르고, 없으면 Package Manager에서 설치하세요. 그러면 저절로 들어옵니다.");
        }

        // A model can be here before its pictures, or the .mtl file with its colors. Unity imported it
        // without them then. Once for all that come together, as this reads every model of the Session.
        private static void ImportModelsAgain()
        {
            if (NewToModels.Count == 0 || GUIUtility.hotControl != 0 || EditorApplication.isPlayingOrWillChangePlaymode ||
                EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            foreach (var wanted in ToGet.Values)
                if (!wanted.HasContents && (TeamForgeMediaFiles.IsPicture(wanted.File.path) || TeamForgeMediaFiles.IsColors(wanted.File.path))) return;
            var names = new List<byte[]>();
            foreach (var name in NewToModels) names.Add(Encoding.UTF8.GetBytes(name));
            NewToModels.Clear();
            bool NamesOne(string path)
            {
                if (new FileInfo(path).Length > MaximumNamingBytes) return false;
                var contents = File.ReadAllBytes(path);
                return names.Exists(name => contents.AsSpan().IndexOf(name) >= 0);
            }
            try
            {
                var (models, colors) = (new List<(string Guid, string Path)>(), new List<string>());
                foreach (var guid in InSession)
                {
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!TeamForgeNewAssets.IsHere(guid)) continue;
                    if (TeamForgeMediaFiles.NamesOthers(path)) models.Add((guid, path));
                    else if (TeamForgeMediaFiles.IsColors(path)) colors.Add(path);
                }
                // An .obj only names its .mtl file, and that one names the pictures.
                foreach (var path in colors) if (NamesOne(path)) names.Add(Encoding.UTF8.GetBytes(Path.GetFileName(path)));
                foreach (var (guid, path) in models)
                {
                    if ((AssetImporter.GetAtPath(path) is { } importer && EditorUtility.IsDirty(importer)) || !NamesOne(path)) continue;
                    Importing.Add(guid);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
            finally { Importing.Clear(); }
        }

        // Unity would ask what to do with them. An object that waits for a model cannot wait longer.
        private static bool HasUnsavedChanges(Wanted wanted)
        {
            if (TeamForgeMediaFiles.IsModel(wanted.File.path) || !TeamForgeNewAssets.IsHere(wanted.File.asset)) return false;
            var here = AssetDatabase.GUIDToAssetPath(wanted.File.asset);
            return (AssetImporter.GetAtPath(here) is { } importer && EditorUtility.IsDirty(importer)) ||
                // What is unsaved in a font are values that teammates have, or letters it drew itself.
                (TeamForgeMediaFiles.IsData(here) && !TeamForgeFontAssets.Is(AssetDatabase.LoadMainAssetAtPath(here)) && Array.Exists(AssetDatabase.LoadAllAssetsAtPath(here), part => part != null && EditorUtility.IsDirty(part)));
        }

        // False when it has to wait or cannot be. Adds to `paths` what Unity has to import.
        private static bool TryWrite(Wanted wanted, string here, List<string> paths)
        {
            var file = wanted.File;
            // Baked by a teammate, whatever it was here.
            var isFont = here != null && TeamForgeMediaFiles.IsData(here) && TeamForgeFontAssets.Is(AssetDatabase.LoadMainAssetAtPath(here));
            if (here == null)
            {
                if (wanted.Own != null)
                {
                    // Deleted since it was read.
                    wanted.Own = null;
                    wanted.HasContents = false;
                    return false;
                }
            }
            // One whose values are shared one by one is here already.
            else if (TeamForgeMediaFiles.IsData(file.path) && !isFont && TeamForgeAssetEdits.IsShareable(AssetDatabase.LoadMainAssetAtPath(here))) return true;
            else if (!here.StartsWith("Assets/", StringComparison.Ordinal) ||
                !string.Equals(Path.GetExtension(here), Path.GetExtension(file.path), StringComparison.OrdinalIgnoreCase) || !(isFont || IsMedia(here)))
            {
                GiveUp(wanted, $"'{here}' has the same GUID and is another kind of asset");
                return false;
            }
            else if (wanted.Own == null || TeamForgeMediaFiles.StampOf(here) != wanted.Own.Stamp)
            {
                // Saved since it was read.
                wanted.Own = null;
                wanted.HasContents = false;
                ToRead.Insert(0, file.asset);
                return false;
            }
            var place = PlaceOf(wanted);
            if (TeamForgeMediaFiles.IsBehindLink(here ?? place))
            {
                GiveUp(wanted, "its folder is a link to another place");
                return false;
            }
            if (here == null && wanted.IsCode && IsPlaceTaken(place))
            {
                // Made here since the user took it. The window says so.
                TeamForgeSharedScripts.Taken.Remove(VersionOf(wanted));
                return false;
            }
            if (here == null)
            {
                TeamForgeNewAssets.EnsureFolder(place.Substring(0, place.LastIndexOf('/')));
                var path = File.Exists(place) || File.Exists(place + ".meta") ? AssetDatabase.GenerateUniqueAssetPath(place) : place;
                // One that Unity did not notice yet, which would lose its settings here.
                if (File.Exists(path)) throw new IOException($"'{path}' is another file");
                if (path != place) wanted.Renamed = (place, path);
                File.WriteAllText(path + ".meta", wanted.Meta);
                Put(PartOf(wanted), path);
                paths.Add(path);
                return true;
            }
            var own = wanted.Own;
            if (own.Hash == wanted.Hash) return true;
            var isCode = wanted.IsCode || TeamForgeMediaFiles.IsCode(here, own.Meta);
            // A class is found by the name of its file, which changes with it. Its folder stays as it is here.
            var renamed = here.Substring(0, here.LastIndexOf('/')) + place.Substring(place.LastIndexOf('/'));
            if (isCode && here != renamed && !IsPlaceTaken(renamed) && TeamForgeAssetMoves.MoveHere(file.asset, here, renamed).Length == 0) here = renamed;
            // A dynamic font has no work of this user that teammates do not have, only letters it drew.
            if (wanted.SafeStamp != own.Stamp && !(isFont && !TeamForgeFontAssets.IsBaked(here)) && IsChangedHere(wanted))
            {
                // Only from the version that the teammate began with. Another one was different here before the Session.
                var hasBase = Shared.TryGetValue(file.asset, out var shared) && shared.HasBase && File.Exists(BaseOf(file.asset)) &&
                    (shared.IsInStep || Array.IndexOf(file.replaces ?? Array.Empty<string>(), shared.Hash) >= 0);
                var isText = TeamForgeTextMerge.Takes(here);
                wanted.Merged = hasBase && isText && own.Sha256 != file.sha256
                    ? TeamForgeTextMerge.Merge(File.ReadAllBytes(BaseOf(file.asset)), File.ReadAllBytes(here), File.ReadAllBytes(PartOf(wanted))) : null;
                if (wanted.Merged != null) wanted.MergedMeta = OnlyMineHasOtherSettings(wanted, shared) ? own.Meta : wanted.Meta;
                wanted.Painted = hasBase && !isText ? TeamForgeTerrainMerge.Find(BaseOf(file.asset), AssetDatabase.LoadMainAssetAtPath(here), PartOf(wanted)) : null;
                if (wanted.Merged == null && (wanted.Painted == null || wanted.Painted.HasOverlap)) TeamForgeNewAssets.KeepCopy(here, copy =>
                {
                    // As text: two scripts with the same class would not compile.
                    if (!isCode) File.WriteAllText(copy + ".meta", own.Meta.Replace("guid: " + file.asset, "guid: " + Guid.NewGuid().ToString("N")));
                    File.Copy(here, copy);
                    AssetDatabase.ImportAsset(copy);
                }, isCode ? ".txt" : string.Empty);
            }
            else if (wanted.SafeStamp != own.Stamp) wanted.Merged = null;
            wanted.SafeStamp = own.Stamp;
            if (wanted.Merged != null) Put(temporary => File.WriteAllBytes(temporary, wanted.Merged), here);
            else if (own.Sha256 != file.sha256) Put(PartOf(wanted), here);
            var meta = wanted.Merged != null ? wanted.MergedMeta : wanted.Meta;
            if (own.Meta != meta) File.WriteAllText(here + ".meta", meta);
            paths.Add(here);
            return true;
        }

        // Such as when a script runs before others, or a label. With both, theirs count, as they do without a merge.
        private static bool OnlyMineHasOtherSettings(Wanted wanted, SharedFile shared)
        {
            using var before = File.OpenRead(BaseOf(wanted.File.asset));
            var sha256 = TeamForgeMediaFiles.Sha256Of(before);
            return TeamForgeMediaFiles.HashOf(sha256, wanted.Meta) == shared.Hash && TeamForgeMediaFiles.HashOf(sha256, wanted.Own.Meta) != shared.Here;
        }

        // Nobody is left with half of a file when the disk is full. Unity does not look at a .tmp file.
        private static void Put(string contents, string path) => Put(temporary => File.Copy(contents, temporary, true), path);

        private static void Put(Action<string> write, string path)
        {
            var temporary = path + ".tmp";
            try
            {
                write(temporary);
                if (File.Exists(path)) File.Delete(path);
                File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
