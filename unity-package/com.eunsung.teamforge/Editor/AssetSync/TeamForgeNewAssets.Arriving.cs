using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Makes teammates' files in this Project, and keeps a copy where this user changed the same one.
    internal static partial class TeamForgeNewAssets
    {
        private static void Receive(TeamForgeAssetFileDto file)
        {
            if (!IsValid(file.asset, file.path, file.data, out file.text)) TeamForgeDiagnostics.Warning("Rejected an invalid new asset file.");
            else
            {
                file.uses = new HashSet<string>(StringComparer.Ordinal);
                if (IsPrefab(file.path)) foreach (Match use in Patterns.Use.Matches(file.text)) file.uses.Add(use.Groups[1].Value);
                ToMake.Add(file);
            }
        }

        private static string GuidOf(string asset) => asset.Substring(0, 32);

        // `now` also takes one that has unsaved changes here.
        private static void Make(bool now = false)
        {
            var waiting = WaitingPrefabs();
            var files = now ? new List<TeamForgeAssetFileDto>(ToMake) : ToMake.FindAll(file => !IsBeingEdited(GuidOf(file.asset), file.path) && !waiting.Contains(GuidOf(file.asset)));
            if (files.Count == 0) return;
            ToMake.RemoveAll(files.Contains);
            var paths = new List<string>();
            var replaced = false;
            foreach (var file in files)
            {
                var guid = GuidOf(file.asset);
                var isWhole = IsWhole(file.path);
                var text = file.text.Replace("\r\n", "\n");
                var hash = HashOf(text);
                if (Unanswered.Remove(guid, out var mine) && mine.Hash == hash)
                {
                    // It arrived, and what I did to it after that is still to be sent.
                    if (isWhole)
                    {
                        Shared[guid] = hash;
                        KeepText(guid, text);
                    }
                    if (!IsHere(guid))
                    {
                        Offered[guid] = file.asset;
                        NoteArrived(guid, file.path);
                        continue;
                    }
                }
                if (!isWhole && Offered.ContainsKey(guid)) continue;
                var isNews = !Shared.TryGetValue(guid, out var before) || before != hash;
                Offered[guid] = file.asset;
                // Deleted here while the connection was away, and it is still what it was then. Or deleted by a teammate as well.
                if (!IsHere(guid) && TeamForgeSharedDeletes.IsGone(guid) && (!(isWhole && isNews) || TeamForgeSharedDeletes.IsGoneForBoth(guid)))
                {
                    if (isWhole) Shared[guid] = hash;
                    if (!ToTakeBack.Contains(guid)) ToTakeBack.Add(guid);
                    continue;
                }
                if (isWhole) Shared[guid] = hash;
                _known?.Add(guid);
                if (IsHere(guid) && !isWhole) continue;
                try
                {
                    if (IsHere(guid))
                    {
                        var here = AssetDatabase.GUIDToAssetPath(guid);
                        if (!here.StartsWith("Assets/", StringComparison.Ordinal) ||
                            !string.Equals(Path.GetExtension(here), Path.GetExtension(file.path), StringComparison.OrdinalIgnoreCase))
                        {
                            TeamForgeDiagnostics.Warning($"Rejected a file for '{here}', which is another kind of asset.");
                            continue;
                        }
                        var own = HashOf(ReadText(here));
                        // What differs from what everyone has already was changed here, and is still to be sent.
                        if (own != hash && !isNews) continue;
                        var version = VersionOf(guid, here);
                        Renamed.Remove(guid);
                        ForgetDeferred(guid);
                        if (OnlyHere.Remove(guid)) TeamForgeDifferences.Remove(guid);
                        ToSend.Remove(guid);
                        var isEdited = IsBeingEdited(guid, here);
                        if (own == hash && !isEdited) continue;
                        var isChangedHere = Array.IndexOf(file.replaces ?? Array.Empty<string>(), version) < 0;
                        var merged = isChangedHere && !isEdited ? MergeOf(file, here, before, text) : null;
                        if (isEdited || (isChangedHere && merged?.HasOverlap != false)) KeepCopy(here, isEdited);
                        KeepText(guid, text);
                        ForgetUndoOf(here);
                        var was = file.by != null || before != null ? ReadText(here) : null;
                        if (merged == null) WriteNamed(here, file.asset, text, hash);
                        else
                        {
                            // It differs from what everyone has, so it is sent like any other change.
                            File.WriteAllText(here, Named(merged.Text, file.asset, here));
                            TeamForgeTeammateNews.TellMerged(here);
                        }
                        if (was != null) NoteTeammatesFile(file.by, guid, here, was);
                        paths.Add(here);
                        replaced |= IsPrefab(here);
                        continue;
                    }
                    // Changed by a teammate since it was deleted here, and nobody is to delete that.
                    if (TeamForgeSharedDeletes.IsGone(guid)) TeamForgeSharedDeletes.Returned(guid, true);
                    if (!isWhole) TeamForgeAssetEditService.Forget(guid);
                    // Moved since. A new name comes after that: Unity writes it into the file.
                    var place = TeamForgeAssetMoves.PathOf(guid, file.path);
                    var folder = place.Substring(0, place.LastIndexOf('/'));
                    var path = folder + file.path.Substring(file.path.LastIndexOf('/'));
                    if (path != place) TeamForgeAssetMoves.PlaceLater(guid);
                    EnsureFolder(folder);
                    if (File.Exists(path) || File.Exists(path + ".meta"))
                    {
                        place = path;
                        path = AssetDatabase.GenerateUniqueAssetPath(path);
                        NoteOtherName(guid, place, path);
                    }
                    var importer = IsPrefab(path) ? "PrefabImporter:\n  externalObjects: {}\n"
                        : IsScene(path) ? "DefaultImporter:\n  externalObjects: {}\n"
                        : $"NativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: {file.asset.Substring(33)}\n";
                    File.WriteAllText(path + ".meta", $"fileFormatVersion: 2\nguid: {guid}\n{importer}");
                    TeamForgeSharedParts.NoteFile(guid, path, text);
                    if (isWhole) KeepText(guid, text);
                    WriteNamed(path, file.asset, text, hash);
                    TeamForgeDiskEdits.NoteWritten(guid);
                    paths.Add(path);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    TeamForgeTeammateNews.Tell($"A teammate's asset '{file.path}' could not be written: {exception.Message}",
                        $"팀원의 에셋 '{file.path}'을(를) 저장하지 못했어요: {exception.Message}");
                }
            }
            if (paths.Count == 0) return;
            AssetDatabase.StartAssetEditing();
            try { foreach (var path in paths) AssetDatabase.ImportAsset(path); }
            finally { AssetDatabase.StopAssetEditing(); }
            if (replaced) TeamForgeHierarchySyncService.NoteTeammatesPrefab();
            TeamForgeDiagnostics.Info($"Added or updated {paths.Count} asset(s) from a teammate: {string.Join(", ", paths)}");
        }

        // Undo of a brush stroke or a new state brings back all of the asset as it was before, without what a teammate did since.
        internal static void ForgetUndoOf(string path)
        {
            foreach (var part in AssetDatabase.LoadAllAssetsAtPath(path)) if (part != null) Undo.ClearUndo(part);
        }

        private static void WriteNamed(string path, string asset, string text, string hash)
        {
            var named = Named(text, asset, path);
            File.WriteAllText(path, named);
            if (IsWhole(path) && named != text) Renamed[GuidOf(asset)] = (HashOf(named), hash);
        }

        // Everyone has the teammate's file then, and what was changed here is
        // not lost. The copy stays in this Project.
        private static void KeepCopy(string path, bool isEdited)
        {
            KeepCopy(path, copy =>
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (isEdited && stage != null && stage.assetPath == path)
                {
                    PrefabUtility.SaveAsPrefabAsset(stage.prefabContentsRoot, copy);
                    stage.ClearDirtiness();
                }
                else
                {
                    if (isEdited) AssetDatabase.SaveAssetIfDirty(new GUID(AssetDatabase.AssetPathToGUID(path)));
                    File.Copy(path, copy);
                    // Unity keeps the name in the file too, and does not correct it for a copy.
                    if (IsWhole(path) && AssetDatabase.LoadMainAssetAtPath(path) is { } main && TeamForgeAssetReference.Of(main) is { } asset)
                        File.WriteAllText(copy, Named(ReadText(path), asset, copy));
                    AssetDatabase.ImportAsset(copy);
                }
            });
        }

        // `make` makes and imports the copy, with another extension after its own if one is given.
        internal static void KeepCopy(string path, Action<string> make, string extension = "")
        {
            var name = path + extension;
            var copy = AssetDatabase.GenerateUniqueAssetPath(name.Insert(name.LastIndexOf('.'), " (mine)"));
            _copy = copy;
            try { make(copy); }
            finally { _copy = null; }
            TeamForgeTeammateNews.Tell($"A teammate changed '{path}', which you changed too. It has their version now, and yours is in '{copy}'. Teammates get that copy when you change or rename it.",
                $"'{path}'을(를) 팀원도 바꿨어요. 지금은 팀원이 바꾼 내용이고, 내가 바꾼 것은 '{copy}'에 있어요. 그 사본을 고치거나 이름을 바꾸면 팀원에게도 가요.");
        }

        // A shared instance was made from a version that waits for unsaved
        // changes here. It cannot wait any longer.
        internal static bool TakeWaiting(string guid)
        {
            if (ToMake.Count == 0) return false;
            var needed = new HashSet<string>(StringComparer.Ordinal) { guid };
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(path)) foreach (var other in AssetDatabase.GetDependencies(path, true)) needed.Add(AssetDatabase.AssetPathToGUID(other));
            if (!ToMake.Exists(file => needed.Contains(GuidOf(file.asset)))) return false;
            Make(now: true);
            return true;
        }

        internal static bool IsDirtyPrefabStage(string guid) =>
            PrefabStageUtility.GetCurrentPrefabStage() is { } stage && stage.scene.isDirty &&
            AssetDatabase.AssetPathToGUID(stage.assetPath) == guid;

        // Unity would ask what to do with the unsaved changes.
        internal static bool IsBeingEdited(string guid, string path)
        {
            if (IsDirtyPrefabStage(guid)) return true;
            var here = AssetDatabase.GUIDToAssetPath(guid);
            return IsWhole(path) && !IsPrefab(path) && !string.IsNullOrEmpty(here) &&
                Array.Exists(AssetDatabase.LoadAllAssetsAtPath(here), part => part != null && EditorUtility.IsDirty(part));
        }

        internal static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            var end = folder.LastIndexOf('/');
            if (end < 0) return;
            EnsureFolder(folder.Substring(0, end));
            if (!TeamForgeSharedFolders.TryMake(folder)) AssetDatabase.CreateFolder(folder.Substring(0, end), folder.Substring(end + 1));
        }
    }
}
