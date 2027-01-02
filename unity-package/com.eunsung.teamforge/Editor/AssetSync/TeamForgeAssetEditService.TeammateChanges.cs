using System;
using System.Collections.Generic;
using UnityEditor;
using Change = EunSung.TeamForge.TeamForgeTeammateChanges.Change;
using Object = UnityEngine.Object;
using Result = EunSung.TeamForge.TeamForgeHierarchySyncService.TakeBackResult;
using Values = System.Collections.Generic.Dictionary<string, EunSung.TeamForge.TeamForgePropertyValue>;

namespace EunSung.TeamForge
{
    // Notes what teammates change in a Material or another shared asset, and in the
    // settings of the Project and the Scene, and takes it back (#1143, #650).
    internal static partial class TeamForgeAssetEditService
    {
        // Who changed each asset last. Not for what came while this Editor was away.
        private static readonly Dictionary<string, string> Writers = new Dictionary<string, string>(StringComparer.Ordinal);

        private static void NoteTeammatesValues(TeamForgeAssetEditDto edit, Object asset, Values now, List<TeamForgeComponentValueDto> write)
        {
            // A font is drawn again in each Project.
            if (!Writers.TryGetValue(edit.asset, out var userId) || TeamForgeFontAssets.Is(asset) || TeamForgeLayerNames.Is(asset)) return;
            // Two people's lists are merged, so there is no one before.
            var own = write.FindAll(value => !TeamForgeSharedList.Is(edit.asset, value.path) && !TeamForgeSharedList.IsBeside(edit.asset, value.path));
            if (own.Count == 0) return;
            var isNamed = !TeamForgeProjectSettings.IsReference(edit.asset) && !TeamForgeSceneEnvironment.Is(asset);
            var change = TeamForgeHierarchySyncService.NewChange(TeamForgeTeammateChanges.Kind.Asset, userId, string.Empty, edit.asset, isNamed ? asset.name : string.Empty);
            change.Type = TeamForgeComponentProperties.TypeNameOf(asset.GetType());
            var before = new List<TeamForgeComponentValueDto>(TeamForgeTeammateChanges.Replaced(own, now));
            // What was not there goes again, such as a value that a Material Variant overrides.
            if (asset is UnityEngine.Material) foreach (var value in own)
                if (!now.ContainsKey(value.path)) before.Add(new TeamForgeComponentValueDto { path = value.path, kind = TeamForgeAssetEdits.Gone, value = string.Empty });
            change.Before = before.ToArray();
            change.After = own.ToArray();
            TeamForgeTeammateChanges.Add(change);
        }

        // A Scene's own settings are in the Lighting window, and not to be selected.
        internal static Object FindChanged(Change change) => TeamForgeSceneEnvironment.IsReference(change.ObjectId) ? null : Find(change);

        private static Object Find(Change change)
        {
            if (!TeamForgeSceneEnvironment.IsReference(change.ObjectId)) return TryLoad(change.ObjectId, out var asset) ? asset : null;
            NoteEnvironment();
            foreach (var one in OfScene.Values) if (one.Reference == change.ObjectId) return one.Asset;
            return null;
        }

        internal static Result TakeBack(Change change, bool isSure)
        {
            if (!(Find(change) is { } asset) || asset == null)
                return TeamForgeSceneEnvironment.IsReference(change.ObjectId) ? Result.NoScene : Result.NoObject;
            if (TeamForgeComponentProperties.TypeNameOf(asset.GetType()) != change.Type || !(TeamForgeAssetEdits.Read(asset) is { } now)) return Result.Failed;
            if (!isSure && Array.Exists(change.After, value => !Has(now, value))) return Result.ChangedSince;
            var entry = EntryOf(change.ObjectId, asset);
            if (!entry.Changed) NoteOnDisk(entry, entry.Shared ??= now);
            Undo.RegisterCompleteObjectUndo(asset, Undo.GetCurrentGroupName());
            var refused = TeamForgeAssetEdits.Write(asset, Array.FindAll(change.Before, value => value.kind != TeamForgePropertyValue.Local));
            // Shared as an edit of this user's.
            MarkChanged(change.ObjectId);
            return refused.Count == 0 ? Result.Done : Result.Failed;
        }
    }
}
