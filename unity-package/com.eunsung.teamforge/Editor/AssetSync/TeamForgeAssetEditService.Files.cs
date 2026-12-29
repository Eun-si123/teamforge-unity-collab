using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Values = System.Collections.Generic.Dictionary<string, EunSung.TeamForge.TeamForgePropertyValue>;

namespace EunSung.TeamForge
{
    // What happens to the values when the file of an asset is written by another
    // program, deleted or brought back (#1143). Unity then reads the file again
    // and forgets what was not saved, which is most of what teammates changed.
    internal static partial class TeamForgeAssetEditService
    {
        // `before` is what an asset has as long as nothing in it is unsaved.
        private static void NoteOnDisk(Entry entry, Values before)
        {
            if (entry.OnDisk == null && before != null && AssetDatabase.Contains(entry.Asset)) entry.OnDisk = new Values(before, StringComparer.Ordinal);
        }

        internal static void NoteSaved(string guid)
        {
            foreach (var entry in EntriesOf(guid)) entry.Value.OnDisk = null;
        }

        // The asset itself and the others in its file.
        private static List<KeyValuePair<string, Entry>> EntriesOf(string guid) =>
            Entries.Where(pair => pair.Key.StartsWith(guid, StringComparison.Ordinal)).ToList();

        private static IEnumerable<(string Reference, Object Asset)> ShareableAt(string path)
        {
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (TeamForgeAssetEdits.IsShareable(asset) && TeamForgeAssetReference.Of(asset) is { } reference) yield return (reference, asset);
        }

        // `isShared` is false for one of too many. Then this Project alone has it like that.
        internal static void NoteWrittenOutside(string path, bool isShared)
        {
            if (_session.Length == 0) return;
            foreach (var (reference, asset) in ShareableAt(path))
            {
                // One that the file did not have is shared as a whole.
                if (!Entries.ContainsKey(reference) && !AssetDatabase.IsMainAsset(asset) && TeamForgeSharedParts.IsNew(reference)) continue;
                var entry = EntryOf(reference, asset);
                var onDisk = entry.OnDisk;
                entry.OnDisk = null;
                var isSent = _inFlight?.Reference == reference;
                if (onDisk != null && entry.Shared != null)
                {
                    var everyones = new Values(entry.Shared, StringComparer.Ordinal);
                    if (isSent) foreach (var value in _inFlight.Values.Values) Put(everyones, value);
                    PutBack(entry, everyones, onDisk);
                }
                if (!isShared)
                {
                    entry.Shared = TeamForgeAssetEdits.Read(asset);
                    entry.Changed = false;
                }
                // Without a connection, teammates' values of the next snapshot count before these.
                else if (entry.Shared == null || isSent) MarkChanged(reference);
                else NoteDifference(reference, entry);
            }
        }

        // One that was deleted here gets what everyone has, which was not in its file yet. Unity gives a new asset
        // at the place of a deleted one the same GUID, and that one stays as its user made it.
        internal static void NoteRestored(string path)
        {
            foreach (var (reference, asset) in ShareableAt(path))
            {
                if (!Entries.TryGetValue(reference, out var entry)) continue;
                entry.Asset = asset;
                var onDisk = entry.OnDisk;
                entry.OnDisk = null;
                if (onDisk != null && entry.Shared != null && TeamForgeAssetEdits.Read(asset) is { } now && now.Count == onDisk.Count &&
                    now.All(pair => onDisk.TryGetValue(pair.Key, out var had) && had.Equals(pair.Value))) PutBack(entry, entry.Shared, onDisk);
            }
        }

        // Its file went to someone who had deleted it, without what was changed in it during the Session.
        // The Session can also have kept another one with that GUID, and `other` is the asset then.
        internal static void ShareAll(string guid, string other)
        {
            if (other != null && !Entries.ContainsKey(other)) Entries[other] = new Entry { Shared = new Values(StringComparer.Ordinal) };
            foreach (var pair in EntriesOf(guid))
            {
                if (pair.Value.Shared == null || pair.Value.Gone != null) continue;
                pair.Value.Shared = null;
                MarkChanged(pair.Key);
            }
        }

        // It is made here anew.
        internal static void Forget(string guid)
        {
            foreach (var pair in EntriesOf(guid)) Entries.Remove(pair.Key);
        }

        // Where the file still has what it had `onDisk`.
        private static void PutBack(Entry entry, Values everyones, Values onDisk)
        {
            if (everyones.Count == 0 || !(TeamForgeAssetEdits.Read(entry.Asset) is { } now)) return;
            bool IsAsBefore(string path) => now.TryGetValue(path, out var value) ? onDisk.TryGetValue(path, out var had) && had.Equals(value) : !onDisk.ContainsKey(path);
            var values = new List<TeamForgeComponentValueDto>();
            foreach (var pair in everyones)
                if (!pair.Value.IsLocal && IsAsBefore(pair.Key) && !(now.TryGetValue(pair.Key, out var here) && here.Equals(pair.Value))) values.Add(DtoOf(pair.Key, pair.Value));
            // Such as a value of a Material Variant that is its parent's again.
            if (entry.Asset is Material) foreach (var pair in now)
                if (!pair.Value.IsLocal && !everyones.ContainsKey(pair.Key) && IsAsBefore(pair.Key))
                    values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = TeamForgeAssetEdits.Gone, value = string.Empty });
            if (values.Count == 0) return;
            NoteOnDisk(entry, now);
            // A list has its size before its elements.
            values = values.OrderBy(value => value.path.EndsWith(".Array.size", StringComparison.Ordinal) ? value.path.Length : int.MaxValue).ToList();
            using (TeamForgeRemoteApplyScope.Enter()) TeamForgeAssetEdits.Write(entry.Asset, values);
        }
    }
}
