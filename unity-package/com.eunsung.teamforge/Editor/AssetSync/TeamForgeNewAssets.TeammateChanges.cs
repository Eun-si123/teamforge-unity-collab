using System.IO;
using UnityEditor;
using Change = EunSung.TeamForge.TeamForgeTeammateChanges.Change;
using Result = EunSung.TeamForge.TeamForgeHierarchySyncService.TakeBackResult;

namespace EunSung.TeamForge
{
    // Notes which Prefabs, animations and other files a teammate changed as a whole,
    // with what was in them before, and puts that back (#1143, #650).
    internal static partial class TeamForgeNewAssets
    {
        private const int MaximumKeptCharacters = 1000000;

        private static void NoteTeammatesFile(string userId, string guid, string path, string before)
        {
            var change = TeamForgeHierarchySyncService.NewChange(TeamForgeTeammateChanges.Kind.File, userId, string.Empty, guid, Path.GetFileName(path));
            // A larger one is listed, and nothing is kept of it.
            if (Pack(before) is { Length: <= MaximumKeptCharacters } packed) change.Before = TeamForgeHierarchySyncService.One("file", packed);
            change.After = TeamForgeHierarchySyncService.One("version", VersionOf(guid, path) ?? string.Empty);
            TeamForgeTeammateChanges.Add(change);
        }

        // It is shared as if the user had saved it so.
        internal static Result TakeBack(Change change, bool isSure)
        {
            var guid = change.ObjectId;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!IsHere(guid) || !IsWhole(path)) return Result.NoObject;
            if (IsBeingEdited(guid, path)) return Result.Unsaved;
            if (!isSure && VersionOf(guid, path) != change.After[0].value) return Result.ChangedSince;
            if (!(Unpack(change.Before[0].value) is { } text)) return Result.Failed;
            ForgetUndoOf(path);
            // It can have another name by now.
            File.WriteAllText(path, AssetDatabase.LoadMainAssetAtPath(path) is { } main && TeamForgeAssetReference.Of(main) is { } asset ? Named(text, asset, path) : text);
            AssetDatabase.ImportAsset(path);
            return Result.Done;
        }
    }
}
