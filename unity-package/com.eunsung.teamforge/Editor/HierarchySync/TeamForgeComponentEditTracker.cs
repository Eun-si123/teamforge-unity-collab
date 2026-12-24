using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Which Component values were changed in this Editor and are not shared
    // yet (#1143). A baseline holds what a Component showed when it was last
    // known to be shared: when someone selected it, sent it or received it. An
    // edit is what differs from that.
    internal sealed class TeamForgeComponentEditTracker
    {
        private const int MaximumBaselines = 4096;

        // Values taken for sending, and what the baseline said before.
        internal sealed class Edit
        {
            internal Component Component;
            internal TeamForgeComponentEditDto Values;
            internal Dictionary<string, TeamForgePropertyValue?> Before;
        }

        private readonly Dictionary<Component, Dictionary<string, TeamForgePropertyValue>> _baselines =
            new Dictionary<Component, Dictionary<string, TeamForgePropertyValue>>();
        // In the order they changed, so none waits behind a busier one.
        private readonly List<Component> _changed = new List<Component>();
        private readonly HashSet<Component> _isChanged = new HashSet<Component>();
        // Those with a value nobody else could use when it was read, such as a
        // reference to an object that was not shared yet.
        private readonly HashSet<Component> _withLocalValues = new HashSet<Component>();
        private readonly Func<GameObject, string> _sharedIdOf;
        private readonly Func<string, GameObject> _objectOf;
        private readonly Predicate<Component> _sharesMaterialsApart;

        internal TeamForgeComponentEditTracker(Func<GameObject, string> sharedIdOf, Func<string, GameObject> objectOf,
            Predicate<Component> sharesMaterialsApart)
        {
            _sharedIdOf = sharedIdOf;
            _objectOf = objectOf;
            _sharesMaterialsApart = sharesMaterialsApart;
        }

        internal IReadOnlyList<Component> Changed => _changed;

        internal void Clear()
        {
            _baselines.Clear();
            _changed.Clear();
            _isChanged.Clear();
            _withLocalValues.Clear();
        }

        internal bool IsChanged(Component component) => _isChanged.Contains(component);

        internal bool IsKnown(Component component) => _baselines.ContainsKey(component);

        internal void NoteChanged(Component component)
        {
            if (TeamForgeComponentProperties.IsShareable(component) && _isChanged.Add(component)) _changed.Add(component);
        }

        internal void ForgetChange(Component component)
        {
            if (_isChanged.Remove(component)) _changed.Remove(component);
        }

        // Remembers what a Component shows before anyone edits it here.
        internal void Observe(Component component)
        {
            if (!TeamForgeComponentProperties.IsShareable(component) || _baselines.ContainsKey(component) || _isChanged.Contains(component)) return;
            if (_baselines.Count >= MaximumBaselines) Trim();
            if (Read(component) is { } values) _baselines[component] = values;
        }

        // Unity changed it, not the user: an updated Prefab asset, for example.
        internal void Forget(Component component)
        {
            if (!_isChanged.Contains(component)) _baselines.Remove(component);
        }

        private void Trim()
        {
            foreach (var component in new List<Component>(_baselines.Keys))
                if (component == null || (!Selection.Contains(component.gameObject) && !_isChanged.Contains(component)))
                    _baselines.Remove(component);
        }

        private Dictionary<string, TeamForgePropertyValue> Read(Component component, bool onlyOverrides = false) =>
            TeamForgeComponentProperties.Read(component, _sharedIdOf, onlyOverrides, !_sharesMaterialsApart(component));

        // Another object is shared now, and a value may refer to it.
        internal void RetryLocalValues()
        {
            foreach (var component in _withLocalValues) NoteChanged(component);
            _withLocalValues.Clear();
        }

        // The unsent values of a changed Component, which then count as shared.
        // Null when nothing is left to send. `local` names a value that cannot
        // be, and `tooLarge` says the Component has more than fits. `whole` takes
        // every value but a new Component's own, for one nobody else has.
        // `shared` is what others changed in it.
        internal Edit Take(Component component, out string local, out bool tooLarge, bool whole = false,
            TeamForgeComponentEditDto shared = null)
        {
            local = null;
            tooLarge = false;
            ForgetChange(component);
            var current = Read(component);
            if (current == null)
            {
                tooLarge = true;
                return null;
            }
            Dictionary<string, TeamForgePropertyValue> baseline = null;
            var known = !whole && _baselines.TryGetValue(component, out baseline);
            // Changed before anyone looked at it, by a tool or a drop in the
            // Scene view: what a Prefab instance overrides, else every value but
            // those a teammate changed, which are not shown here yet.
            if (!known) baseline = new Dictionary<string, TeamForgePropertyValue>();
            if (!known && !whole && shared != null)
                foreach (var value in shared.values)
                    if (current.TryGetValue(value.path, out var shown)) baseline[value.path] = shown;
            var candidates = known || whole || !PrefabUtility.IsPartOfPrefabInstance(component) ? current : Read(component, onlyOverrides: true);
            var edit = new Edit { Component = component, Before = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal) };
            var values = new List<TeamForgeComponentValueDto>();
            var defaults = whole ? TeamForgeComponentDefaults.Of(component.GetType()) : null;
            foreach (var pair in candidates)
            {
                if (defaults != null && defaults.TryGetValue(pair.Key, out var usual) && usual.Equals(pair.Value)) continue;
                var wasKnown = baseline.TryGetValue(pair.Key, out var before);
                if (wasKnown && before.Equals(pair.Value)) continue;
                if (pair.Value.IsLocal)
                {
                    if (known || whole) local ??= pair.Key;
                    continue;
                }
                edit.Before[pair.Key] = wasKnown ? before : (TeamForgePropertyValue?)null;
                values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            }
            foreach (var value in current.Values)
                if (value.IsLocal) { _withLocalValues.Add(component); break; }
            _baselines[component] = current;
            if (values.Count == 0 && !whole) return null;
            TeamForgeComponentProperties.Place(component, out var index, out var count);
            edit.Values = new TeamForgeComponentEditDto
                { type = TeamForgeComponentProperties.TypeNameOf(component), index = index, count = count, whole = whole, values = values.ToArray() };
            return edit;
        }

        // The Coordinator did not take these now; they are unsent again.
        internal void PutBack(Edit edit)
        {
            if (edit.Component == null || !_baselines.TryGetValue(edit.Component, out var baseline)) return;
            foreach (var value in edit.Values.values)
            {
                // A newer shared value already replaced this one.
                if (!baseline.TryGetValue(value.path, out var now) || !now.Equals(new TeamForgePropertyValue(value.kind, value.value))) continue;
                if (edit.Before[value.path] is { } before) baseline[value.path] = before;
                else baseline.Remove(value.path);
            }
            NoteChanged(edit.Component);
        }

        // Brings a Component to the shared values, except where this Editor has
        // an unsent change of its own: that stays and is sent next. Returns what
        // could not be written, by path, or null when nothing was missing.
        internal Dictionary<string, string> Apply(Component component, TeamForgeComponentEditDto shared, Action<Component> beforeWrite)
        {
            _baselines.TryGetValue(component, out var baseline);
            var write = new List<TeamForgeComponentValueDto>();
            Dictionary<string, TeamForgePropertyValue> current = null;
            foreach (var value in TeamForgeComponentDefaults.Complete(component.GetType(), shared))
            {
                var wanted = new TeamForgePropertyValue(value.kind, value.value);
                if (baseline != null && baseline.TryGetValue(value.path, out var known) && known.Equals(wanted)) continue;
                current ??= Read(component);
                if (current == null) return new Dictionary<string, string> { [value.path] = "is in a Component too large to share" };
                var exists = current.TryGetValue(value.path, out var now);
                if (exists && now.Equals(wanted))
                {
                    if (baseline != null) baseline[value.path] = wanted;
                    continue;
                }
                if (exists && baseline != null && baseline.TryGetValue(value.path, out known) && !known.Equals(now))
                {
                    baseline[value.path] = wanted;
                    NoteChanged(component);
                    continue;
                }
                write.Add(value);
            }
            if (write.Count == 0) return null;

            beforeWrite(component);
            var refused = TeamForgeComponentProperties.Write(component, write, _objectOf);
            // A script's OnValidate can change more than was written.
            var after = Read(component);
            if (after == null) return refused.Count == 0 ? null : refused;
            if (baseline != null)
                foreach (var pair in baseline)
                    if (current.TryGetValue(pair.Key, out var before) && !before.Equals(pair.Value)) after[pair.Key] = pair.Value;
            _baselines[component] = after;
            return refused.Count == 0 ? null : refused;
        }
    }
}
