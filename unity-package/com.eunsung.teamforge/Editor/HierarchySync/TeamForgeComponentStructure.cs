using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // Which Components each object had when that was last shared, so that one
    // added or removed since is an edit (#1143).
    internal sealed class TeamForgeComponentStructure
    {
        // `Missing` is how many had no script in this Project.
        private readonly Dictionary<string, (GameObject Target, Component[] Components, int Missing)> _shared =
            new Dictionary<string, (GameObject, Component[], int)>(StringComparer.Ordinal);

        // By type, how many others have, where that differs and the Components
        // they had are not here to be compared with.
        private readonly Dictionary<string, Dictionary<string, int>> _differing = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        internal void Clear()
        {
            _shared.Clear();
            _differing.Clear();
        }

        // How many of each type others have, for after scripts have compiled.
        internal Dictionary<string, int> Counts(string key)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (_shared.TryGetValue(key, out var record))
                foreach (var pair in ByType(record.Components)) counts[pair.Key] = pair.Value.Count;
            if (_differing.TryGetValue(key, out var differing))
                foreach (var pair in differing) counts[pair.Key] = pair.Value;
            return counts;
        }

        // Records the object, with what others had of it then. A type not named
        // was added here only if a new script was: others can have it already,
        // and only this Project did not have its script.
        internal void Record(string key, GameObject target, Dictionary<string, int> counts, bool hasNewScript)
        {
            Record(key, target);
            var differing = new Dictionary<string, int>(StringComparer.Ordinal);
            var now = Counts(key);
            foreach (var pair in counts)
                // One whose script is gone from the Project is still on the object.
                if ((now.TryGetValue(pair.Key, out var count) ? count : 0) != pair.Value && Type.GetType(pair.Key, throwOnError: false) != null)
                    differing[pair.Key] = pair.Value;
            foreach (var type in now.Keys)
                if (hasNewScript && !counts.ContainsKey(type)) differing[type] = 0;
            _differing[key] = differing;
        }

        // Someone added a script here that is not compiled yet.
        internal bool HasNewScript(string key, GameObject target) => _shared.TryGetValue(key, out var record) && MissingOn(target) > record.Missing;

        private static int MissingOn(GameObject target) => Array.FindAll(target.GetComponents<Component>(), component => component == null).Length;

        // False too when the object was built again, as in a reopened Scene.
        internal bool IsRecorded(string key, GameObject target) => _shared.TryGetValue(key, out var record) && record.Target == target;

        // `removed` has Components that others still show on this object.
        internal void Record(string key, GameObject target, Predicate<Component> isShared = null, IEnumerable<Component> removed = null)
        {
            var components = new List<Component>(Array.FindAll(KnownOn(target), isShared ?? (_ => true)));
            if (removed != null) components.AddRange(removed);
            _shared[key] = (target, components.ToArray(), MissingOn(target));
            _differing.Remove(key);
        }

        internal bool Contains(string key, Component component) =>
            _shared.TryGetValue(key, out var record) && Array.IndexOf(record.Components, component) >= 0;

        // One that others know by this place, whatever was added or removed here since. Null when it is
        // gone, or when that is not the record they have.
        internal Component Recorded(string key, GameObject target, string type, int index, int count) =>
            IsRecorded(key, target) && !(_differing.TryGetValue(key, out var differing) && differing.ContainsKey(type)) &&
            ByType(_shared[key].Components).TryGetValue(type, out var all) && all.Count == count
                // One that an instance lacks is recorded as the Prefab has it.
                ? TeamForgeComponentEditTracker.Living(all[index]) is { } living && living.gameObject == target ? living : null : null;

        // Whether one of these is no longer in its place among those of its type.
        internal static bool HasMoved(Component[] before)
        {
            if (before == null) return false;
            foreach (var all in ByType(before).Values)
                for (var index = 0; index < all.Count; index++)
                    if (all[index] != null)
                    {
                        TeamForgeComponentProperties.Place(all[index], out var now, out _);
                        if (now != index) return true;
                    }
            return false;
        }

        // The types of which this object no longer has the same Components.
        // One that was never recorded counts as having shared none.
        internal HashSet<string> ChangedTypes(string key, GameObject target)
        {
            // One that is shared another way now was not removed, or that way says so.
            var before = ByType(IsRecorded(key, target) ? Array.FindAll(_shared[key].Components,
                component => component != null ? IsKnown(component)
                    : !(component is Collider || component is Rigidbody || component is AudioSource) || !TeamForgeHierarchySyncService.IsSharedApart(target, component.GetType())) : Array.Empty<Component>());
            var now = ByType(KnownOn(target));
            var changed = _differing.TryGetValue(key, out var differing) ? new HashSet<string>(differing.Keys) : new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in before)
                // A Light or Camera put in the place of another is a change of values.
                if (!now.TryGetValue(pair.Key, out var current) ||
                    (!SameComponents(pair.Value, current) && TeamForgeComponentProperties.IsShareable(current[0]))) changed.Add(pair.Key);
            foreach (var pair in now)
                if (!before.ContainsKey(pair.Key) && TeamForgeComponentProperties.IsShareable(pair.Value[0])) changed.Add(pair.Key);
            return changed;
        }

        // These types are shared as they are now. Returns the earlier record,
        // for Restore.
        internal Component[] Accept(string key, GameObject target, ICollection<string> types)
        {
            var before = IsRecorded(key, target) ? _shared[key].Components : Array.Empty<Component>();
            var next = new List<Component>(Array.FindAll(before, component => !types.Contains(TeamForgeComponentProperties.TypeNameOf(component))));
            next.AddRange(Array.FindAll(KnownOn(target), component => types.Contains(TeamForgeComponentProperties.TypeNameOf(component))));
            _shared[key] = (target, next.ToArray(), IsRecorded(key, target) ? _shared[key].Missing : MissingOn(target));
            return before;
        }

        internal void Restore(string key, GameObject target, Component[] before) =>
            _shared[key] = (target, before, IsRecorded(key, target) ? _shared[key].Missing : MissingOn(target));

        // Those of these types that Restore does not bring back.
        internal Dictionary<string, int> TakeDiffering(string key, ICollection<string> types)
        {
            if (!_differing.TryGetValue(key, out var differing)) return null;
            var taken = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var type in types)
                if (differing.TryGetValue(type, out var count)) taken[type] = count;
            foreach (var type in taken.Keys) differing.Remove(type);
            if (differing.Count == 0) _differing.Remove(key);
            return taken;
        }

        internal void Differ(string key, Dictionary<string, int> types)
        {
            if (types == null || types.Count == 0) return;
            if (!_differing.TryGetValue(key, out var differing)) _differing[key] = differing = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in types) differing[pair.Key] = pair.Value;
        }

        private static Component[] ShareableOn(GameObject target) =>
            Array.FindAll(target.GetComponents<Component>(), TeamForgeComponentProperties.IsShareable);

        // Also a Light or Camera whose values are in the row's own field: that
        // it was removed is shared this way.
        private static Component[] KnownOn(GameObject target) => Array.FindAll(target.GetComponents<Component>(), IsKnown);

        private static bool IsKnown(Component component) => component is Light || component is Camera || TeamForgeComponentProperties.IsShareable(component);

        private static Dictionary<string, List<Component>> ByType(Component[] components)
        {
            var byType = new Dictionary<string, List<Component>>(StringComparer.Ordinal);
            foreach (var component in components)
            {
                var type = TeamForgeComponentProperties.TypeNameOf(component);
                if (!byType.TryGetValue(type, out var all)) byType[type] = all = new List<Component>();
                all.Add(component);
            }
            return byType;
        }

        // A destroyed Component equals only null, and its record is not null.
        private static bool SameComponents(List<Component> left, List<Component> right)
        {
            if (left.Count != right.Count) return false;
            for (var index = 0; index < left.Count; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        internal static bool Matches(GameObject target, Dictionary<string, int> counts)
        {
            var now = ByType(ShareableOn(target));
            foreach (var pair in counts)
                if ((now.TryGetValue(pair.Key, out var components) ? components.Count : 0) != pair.Value) return false;
            return true;
        }

        // Gives the object as many Components of each type as the shared edits
        // say. Which of several alike goes does not matter: the values of all
        // that stay come with it. Returns by type what could not be done.
        internal static Dictionary<string, string> Build(GameObject target, Dictionary<string, int> counts)
        {
            var failed = new Dictionary<string, string>(StringComparer.Ordinal);
            // One that others on the object require can only go after them.
            for (var progress = true; progress;)
            {
                progress = false;
                var now = ByType(ShareableOn(target));
                foreach (var pair in counts)
                {
                    if (!now.TryGetValue(pair.Key, out var components) || components.Count <= pair.Value) continue;
                    var last = components[components.Count - 1];
                    if (IsRequired(last)) continue;
                    Object.DestroyImmediate(last);
                    // A Prefab instance or a Component of Unity's can refuse.
                    progress |= last == null;
                }
            }
            foreach (var pair in counts)
            {
                if (CountOf(target, pair.Key) < pair.Value)
                {
                    var type = Type.GetType(pair.Key, throwOnError: false);
                    if (type == null || !TeamForgeComponentProperties.IsShareableOn(target, type))
                    {
                        failed[pair.Key] = "is not in your Project yet";
                        continue;
                    }
                    // Adding one can add others it requires.
                    while (CountOf(target, pair.Key) < pair.Value && target.AddComponent(type) != null) { }
                }
                var count = CountOf(target, pair.Key);
                if (count != pair.Value) failed[pair.Key] = count < pair.Value ? "cannot be added to it here" : "cannot be removed from it here";
            }
            return failed;
        }

        private static int CountOf(GameObject target, string type) =>
            Array.FindAll(ShareableOn(target), component => TeamForgeComponentProperties.TypeNameOf(component) == type).Length;

        private static bool IsRequired(Component component)
        {
            var others = Array.FindAll(component.GetComponents<Component>(), other => other != null && other != component);
            foreach (var other in others)
                foreach (RequireComponent rule in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                    foreach (var required in new[] { rule.m_Type0, rule.m_Type1, rule.m_Type2 })
                        if (required != null && required.IsInstanceOfType(component) && !Array.Exists(others, required.IsInstanceOfType)) return true;
            return false;
        }
    }
}
