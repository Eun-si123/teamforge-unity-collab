using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Component changes that are not sent yet when scripts compile (#1143).
    // Compiling forgets them, and the Scene alone does not say what in it is
    // newer than what teammates have. They are written down before, and compared
    // with again in the first snapshot after.
    public static partial class TeamForgeHierarchySyncService
    {
        private const string KeptEditsKey = "TeamForge.ComponentEdits.Kept";

        [Serializable]
        private sealed class KeptEdits
        {
            public string session;
            public List<KeptComponent> components = new List<KeptComponent>();
            public List<KeptStructure> structures = new List<KeptStructure>();
            public List<KeptRow> rows = new List<KeptRow>();

            internal bool IsEmpty => components.Count == 0 && structures.Count == 0 && rows.Count == 0;

            // The Scene shows its file again, without these changes.
            internal void Forget(string sceneId)
            {
                bool IsIn(string key) => key.StartsWith(sceneId + "\n", StringComparison.Ordinal);
                components.RemoveAll(entry => IsIn(entry.key));
                structures.RemoveAll(entry => IsIn(entry.key));
                rows.RemoveAll(entry => entry.shared.sceneId == sceneId);
            }
        }

        // A Component of which some values differ from what others have.
        [Serializable]
        private sealed class KeptComponent
        {
            public string key;
            public string type;
            public int index;
            public int count;
            public bool isChanged;
            // Whether the others' values are known: `values`, where one with no
            // kind is a value they do not have.
            public bool isKnown;
            public List<TeamForgeComponentValueDto> values;
            public List<TeamForgeComponentValueDto> refused;
            public List<TeamForgeComponentValueDto> retryReferences;
        }

        // How many Components of each type others have on an object.
        [Serializable]
        private sealed class KeptStructure
        {
            public string key;
            public List<string> types = new List<string>();
            public List<int> counts = new List<int>();
            public bool hasNewScript;
            // Something was added or removed before anyone looked at what others have.
            public bool isUnknown;
        }

        // The shared row of an object, and the kinds of values of which it
        // shows others here, such as those of its Light.
        [Serializable]
        private sealed class KeptRow
        {
            public TeamForgeHierarchyObjectRecord shared;
            public List<string> kinds;
        }

        private static void InitializeKeptEdits()
        {
            AssemblyReloadEvents.beforeAssemblyReload += KeepEditsForReload;
            var kept = SessionState.GetString(KeptEditsKey, string.Empty);
            SessionState.EraseString(KeptEditsKey);
            if (kept.Length != 0) ComponentEdits.Kept = JsonUtility.FromJson<KeptEdits>(kept);
        }

        private static void KeepEditsForReload()
        {
            var kept = KeptScenes.EditsBeforePlay ?? (_wasConnected && !_receivedSnapshot ? ComponentEdits.AtConnection ?? ComponentEdits.Kept : CaptureEdits());
            if (kept?.IsEmpty == false) SessionState.SetString(KeptEditsKey, JsonUtility.ToJson(kept));
        }

        private static KeptEdits CaptureEdits()
        {
            var kept = new KeptEdits { session = ComponentEdits.Session };
            // Compiled again before the first snapshot: what was kept still holds.
            if (ComponentEdits.Kept is { } before)
            {
                kept.session = before.session;
                kept.components.AddRange(before.components);
                kept.structures.AddRange(before.structures);
                kept.rows.AddRange(before.rows);
            }
            if (ComponentEdits.Session.Length == 0) return kept;
            if (!_receivedSnapshot) FollowObjectsDraggedOffline();
            foreach (var sent in ComponentEdits.InFlight.Values) PutBackComponentEdits(sent);
            ComponentEdits.InFlight.Clear();
            NoteReferencesToRenewed();
            KeepComponents(kept);
            foreach (var pair in LocalObjectByKey)
                if (pair.Value != null) KeepObject(kept, pair.Key, pair.Value);
            return kept;
        }

        // Without a Scene, of all of them.
        private static void KeepComponents(KeptEdits kept, Scene only = default)
        {
            var tracker = ComponentEdits.Tracker;
            var components = new HashSet<Component>(tracker.Changed);
            components.UnionWith(tracker.WithRefusedValues);
            foreach (var held in components)
            {
                var component = TeamForgeComponentEditTracker.Living(held);
                if (component == null || (only.IsValid() && component.gameObject.scene != only) || !TryFindSharedRow(component.gameObject, out var state)) continue;
                TeamForgeComponentProperties.Place(component, out var index, out var count);
                var differences = tracker.Differences(component);
                kept.components.Add(new KeptComponent
                {
                    key = Key(state.SceneId, state.ObjectId), type = TeamForgeComponentProperties.TypeNameOf(component), index = index, count = count,
                    isChanged = tracker.IsChanged(component), isKnown = differences != null,
                    values = ToKept(differences), refused = ToKept(tracker.RefusedValues(component)),
                    retryReferences = ToKept(tracker.LocalRetryReferences(component)),
                });
            }
        }

        private static void KeepObject(KeptEdits kept, string key, GameObject target)
        {
            if (Authoritative.TryPeekByKey(key, out var row) && UnsentValueKinds(row, target) is var kinds && kinds.Count != 0)
                kept.rows.Add(new KeptRow { shared = row.ToRecord(), kinds = kinds });
            if (!ComponentEdits.Structure.IsRecorded(key, target))
            {
                if (ComponentEdits.StructureChanged.Contains(target)) kept.structures.Add(new KeptStructure { key = key, isUnknown = true });
                return;
            }
            // One that was refused is unsent too. A new script is not a
            // Component before it is compiled.
            var changed = ComponentEdits.Structure.ChangedTypes(key, target);
            var structure = new KeptStructure { key = key, hasNewScript = ComponentEdits.Structure.HasNewScript(key, target) };
            if (changed.Count == 0 && !structure.hasNewScript) return;
            var counts = ComponentEdits.Structure.Counts(key);
            foreach (var type in changed)
                if (!counts.ContainsKey(type)) counts[type] = 0;
            foreach (var known in counts)
            {
                structure.types.Add(known.Key);
                structure.counts.Add(known.Value);
            }
            kept.structures.Add(structure);
        }

        // Without a connection nothing can be edited for others, but what was
        // shared before still tells an edit.
        private static List<string> UnsentValueKinds(TeamForgeHierarchyState row, GameObject target)
        {
            var kinds = new List<string>();
            foreach (var type in ComponentValueTypes.All)
                if ((type.OnRow(row) != null || (type.AnyRow && type.Absent == null) || type.IsFor(row)) && ExpectedValues(type, row, target) is { } expected &&
                    type.Read(target) is { } current && !expected.SameAs(current)) kinds.Add(type.Kind);
            return kinds;
        }

        private static TeamForgeHierarchyState RowBeforeReload(string key, ComponentValueType type) =>
            ComponentEdits.Kept?.rows.Find(row => row.kinds.Contains(type.Kind) && Key(row.shared.sceneId, row.shared.objectId) == key) is { } kept &&
            TeamForgeHierarchyState.TryFromRecord(kept.shared, out var state, out _) ? state : null;

        // Before anything a teammate did is applied to these Components.
        private static void RestoreKeptEdits(string key, GameObject target)
        {
            if (!(ComponentEdits.Kept is { } kept)) return;
            foreach (var entry in kept.structures)
            {
                if (entry.key != key) continue;
                if (entry.isUnknown)
                {
                    ComponentEdits.StructureChanged.Add(target);
                    continue;
                }
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var index = 0; index < entry.types.Count; index++) counts[entry.types[index]] = entry.counts[index];
                ComponentEdits.Structure.Record(key, target, counts, entry.hasNewScript);
                if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
            }
            foreach (var entry in kept.components)
                if (entry.key == key && TeamForgeComponentProperties.Find(target, entry.type, entry.index, entry.count) is { } component && component != null)
                    ComponentEdits.Tracker.Restore(component, entry.isChanged, entry.isKnown ? FromKept(entry.values) : null, FromKept(entry.refused),
                        entry.retryReferences == null ? null : FromKept(entry.retryReferences));
        }

        private static List<TeamForgeComponentValueDto> ToKept(Dictionary<string, TeamForgePropertyValue?> values)
        {
            var kept = new List<TeamForgeComponentValueDto>();
            if (values != null)
                foreach (var pair in values)
                    kept.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value?.Kind ?? string.Empty, value = pair.Value?.Text ?? string.Empty });
            return kept;
        }

        private static Dictionary<string, TeamForgePropertyValue?> FromKept(List<TeamForgeComponentValueDto> kept)
        {
            var values = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
            foreach (var value in kept)
                values[value.path] = value.kind.Length == 0 ? (TeamForgePropertyValue?)null : new TeamForgePropertyValue(value.kind, value.value);
            return values;
        }
    }
}
