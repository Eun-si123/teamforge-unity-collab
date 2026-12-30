using System;
using System.Collections.Generic;
using System.Globalization;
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
            // False when nothing said which of the values changed here.
            internal bool HadBaseline;
            internal HashSet<string> Renamed;
            // Deferred reference markers consumed by this outgoing edit, in case
            // a transport refusal returns it before observation is rebuilt.
            internal Dictionary<string, TeamForgePropertyValue?> TrimmedReferences;
            // Of one sent whole: what it was compared with, and whether anything had changed in it.
            internal Dictionary<string, TeamForgePropertyValue> Earlier;
            internal bool WasChanged;
        }

        private readonly Dictionary<Component, Dictionary<string, TeamForgePropertyValue>> _baselines =
            new Dictionary<Component, Dictionary<string, TeamForgePropertyValue>>();
        // In the order they changed, so none waits behind a busier one.
        private readonly List<Component> _changed = new List<Component>();
        private readonly HashSet<Component> _isChanged = new HashSet<Component>();
        // Those with a value nobody else could use when it was read, such as a
        // reference to an object that was not shared yet.
        private readonly HashSet<Component> _withLocalValues = new HashSet<Component>();
        // By path: values changed here that nobody else has, because they cannot be sent.
        private readonly Dictionary<Component, HashSet<string>> _onlyHere = new Dictionary<Component, HashSet<string>>();
        // Values that were refused, by path, with what everyone else has. They
        // stay here, and are not sent again, until someone changes them again.
        private readonly Dictionary<Component, Dictionary<string, TeamForgePropertyValue?>> _refused =
            new Dictionary<Component, Dictionary<string, TeamForgePropertyValue?>>();
        // Only known deferred reference paths, not whole component baselines, survive
        // eviction of unselected observations. Their existing refused state remains authoritative.
        private readonly Dictionary<Component, Dictionary<string, TeamForgePropertyValue?>> _trimmedReferences =
            new Dictionary<Component, Dictionary<string, TeamForgePropertyValue?>>();
        // By path: values that refer to an object teammates know by another name now. They
        // are the same here, also when the baseline was read only after that.
        private readonly Dictionary<Component, HashSet<string>> _renamed = new Dictionary<Component, HashSet<string>>();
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
            _onlyHere.Clear();
            _refused.Clear();
            _trimmedReferences.Clear();
            _renamed.Clear();
        }

        internal bool IsChanged(Component component) => _isChanged.Contains(component);

        // Undo of a deletion brings the same object back, but not what this
        // Editor held of it. Null when it is still gone.
        internal static T Living<T>(T held) where T : UnityEngine.Object =>
            held is null ? null : held != null ? held : Resources.EntityIdToObject(held.GetEntityId()) as T;

        internal bool IsKnown(Component component) => _baselines.ContainsKey(component);

        internal void NoteChanged(Component component)
        {
            if (TeamForgeComponentProperties.IsShareable(component) && _isChanged.Add(component)) _changed.Add(component);
        }

        internal void NoteRenamed(Component component, IEnumerable<string> paths)
        {
            if (!TeamForgeComponentProperties.IsShareable(component)) return;
            // Nothing else of it changed here.
            Observe(component);
            if (!_renamed.TryGetValue(component, out var renamed)) _renamed[component] = renamed = new HashSet<string>(StringComparer.Ordinal);
            renamed.UnionWith(paths);
            NoteChanged(component);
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
            if (!_isChanged.Contains(component))
            {
                _baselines.Remove(component);
                _trimmedReferences.Remove(component);
            }
        }

        // It is another Component for teammates now.
        internal void ForgetAll(Component component)
        {
            ForgetChange(component);
            _baselines.Remove(component);
            _onlyHere.Remove(component);
            _refused.Remove(component);
            _trimmedReferences.Remove(component);
            _renamed.Remove(component);
        }

        private void Trim()
        {
            foreach (var component in new List<Component>(_baselines.Keys))
                if (!(Living(component) is { } living) || (!Selection.Contains(living.gameObject) && !_isChanged.Contains(component)))
                {
                    if (_withLocalValues.Contains(component) && Living(component) != null &&
                        LocalRetryReferences(component) is { Count: > 0 } references)
                        _trimmedReferences[component] = references;
                    _baselines.Remove(component);
                }
            foreach (var component in new List<Component>(_trimmedReferences.Keys))
                if (Living(component) == null) _trimmedReferences.Remove(component);
            foreach (var component in new List<Component>(_refused.Keys))
                if (Living(component) == null) _refused.Remove(component);
            foreach (var component in new List<Component>(_onlyHere.Keys))
                if (Living(component) == null) _onlyHere.Remove(component);
        }

        private Dictionary<string, TeamForgePropertyValue> Read(Component component, bool onlyOverrides = false, TeamForgeComponentEditDto shared = null)
        {
            var values = TeamForgeComponentProperties.Read(component, _sharedIdOf, onlyOverrides, !_sharesMaterialsApart(component));
            if (values == null || !TeamForgeTilemapValues.Is(component)) return values;
            if (_baselines.TryGetValue(component, out var baseline)) TeamForgeTilemapValues.AddEmptied(values, baseline.Keys);
            if (shared != null) TeamForgeTilemapValues.AddEmptied(values, Array.ConvertAll(shared.values, value => value.path));
            return values;
        }

        // Another object is shared now, and a value may refer to it.
        internal void RetryLocalValues()
        {
            foreach (var component in _withLocalValues) NoteChanged(Living(component));
            _withLocalValues.Clear();
        }

        // Something of it is not the same for the others, although nothing is left to send. After a
        // compile nobody knows of which value that was said.
        internal bool HasLocalDifference(Component component) =>
            _onlyHere.TryGetValue(component, out var paths) ? paths.Count != 0 : _withLocalValues.Contains(component);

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
            if (shared != null) shared = TeamForgeScriptFields.NowNamed(component.GetType(), shared);
            var wasChanged = IsChanged(component);
            ForgetChange(component);
            _renamed.Remove(component, out var renamed);
            var current = Read(component, shared: shared);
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
            // A baseline reconstructed after eviction may sample the newly shareable
            // target. Compare just that known deferred path with its prior local state.
            if (!whole && _trimmedReferences.TryGetValue(component, out var trimmed))
                foreach (var pair in trimmed)
                    if (pair.Value is { } localBefore && _refused.TryGetValue(component, out var prior) &&
                        prior.TryGetValue(pair.Key, out var other) && other is { } theirs && theirs.Kind == TeamForgeComponentEdits.Reference &&
                        current.TryGetValue(pair.Key, out var now) && now.Kind == TeamForgeComponentEdits.Reference && !string.IsNullOrEmpty(now.Text))
                        baseline[pair.Key] = localBefore;
            if (known) TeamForgeManagedReferences.ForgetReplaced(baseline, current);
            var candidates = known || whole || !PrefabUtility.IsPartOfPrefabInstance(component) ? current : Read(component, onlyOverrides: true);
            var edit = new Edit { Component = component, HadBaseline = known, Renamed = renamed, Before = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal), WasChanged = wasChanged };
            if (whole) _baselines.TryGetValue(component, out edit.Earlier);
            var values = new List<TeamForgeComponentValueDto>();
            var defaults = whole ? TeamForgeComponentDefaults.Of(component.GetType()) : null;
            foreach (var pair in candidates)
            {
                if (defaults != null && defaults.TryGetValue(pair.Key, out var usual) && usual.Equals(pair.Value)) continue;
                var wasKnown = baseline.TryGetValue(pair.Key, out var before) && renamed?.Contains(pair.Key) != true;
                if (wasKnown && before.Equals(pair.Value)) continue;
                if (pair.Value.IsLocal)
                {
                    // For teammates, who have as many as there are now, it would be another of several alike.
                    if (pair.Value.Text == TeamForgeComponentProperties.Missing && renamed?.Contains(pair.Key) == true)
                    {
                        edit.Before[pair.Key] = null;
                        values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = TeamForgeComponentEdits.Reference, value = string.Empty });
                        continue;
                    }
                    // Not when what it referred to was deleted, which everyone has.
                    if ((known || whole) && !(wasKnown && before.Kind == TeamForgeComponentEdits.Reference && pair.Value.Text == TeamForgeComponentProperties.Missing))
                    {
                        local ??= pair.Key;
                        if (!_onlyHere.TryGetValue(component, out var onlyHere)) _onlyHere[component] = onlyHere = new HashSet<string>(StringComparer.Ordinal);
                        onlyHere.Add(pair.Key);
                    }
                    // Teammates go on with what this was, or with nothing. That comes back with
                    // every later value of the Component, and is no reason to lose it here.
                    if (pair.Value.Text != TeamForgeComponentProperties.Missing && (wasKnown ? !before.IsLocal : defaults?.TryGetValue(pair.Key, out before) == true))
                        NoteNotShared(component, pair.Key, before);
                    continue;
                }
                edit.Before[pair.Key] = wasKnown ? before : (TeamForgePropertyValue?)null;
                // The baseline has what was refused; others still have this.
                if (_refused.TryGetValue(component, out var refused) && refused.TryGetValue(pair.Key, out var others))
                {
                    edit.Before[pair.Key] = others;
                    if (!known && !whole && _trimmedReferences.TryGetValue(component, out var oldReferences) &&
                        oldReferences.TryGetValue(pair.Key, out var oldLocal))
                    {
                        edit.TrimmedReferences ??= new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
                        edit.TrimmedReferences[pair.Key] = oldLocal;
                    }
                    refused.Remove(pair.Key);
                    ForgetTrimmedReference(component, pair.Key);
                }
                values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            }
            foreach (var value in current.Values)
                if (value.IsLocal) { _withLocalValues.Add(component); break; }
            if (_onlyHere.TryGetValue(component, out var paths)) paths.RemoveWhere(path => !current.TryGetValue(path, out var value) || !value.IsLocal);
            if (_trimmedReferences.TryGetValue(component, out var remaining))
                foreach (var path in new List<string>(remaining.Keys))
                    if (!current.TryGetValue(path, out var value) || !value.IsLocal || value.Text == TeamForgeComponentProperties.Missing)
                        ForgetTrimmedReference(component, path);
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
            edit.Component = Living(edit.Component);
            if (edit.Component == null || !_baselines.TryGetValue(edit.Component, out var baseline)) return;
            if (edit.Values.whole)
            {
                // What a teammate changed in it meanwhile can be told from what changed here.
                if (edit.Earlier != null) _baselines[edit.Component] = edit.Earlier;
                else _baselines.Remove(edit.Component);
                if (edit.Earlier != null || edit.WasChanged) NoteChanged(edit.Component);
                return;
            }
            if (edit.Renamed != null) NoteRenamed(edit.Component, edit.Renamed);
            if (!edit.HadBaseline)
            {
                // Else all of them would count as changed here, and replace
                // what a teammate changes meanwhile.
                if (edit.TrimmedReferences != null)
                    foreach (var value in edit.Values.values)
                        if (edit.TrimmedReferences.TryGetValue(value.path, out var local) &&
                            baseline.TryGetValue(value.path, out var shown) && shown.Equals(new TeamForgePropertyValue(value.kind, value.value)))
                        {
                            NoteNotShared(edit.Component, value.path, edit.Before[value.path]);
                            if (!_trimmedReferences.TryGetValue(edit.Component, out var refs))
                                _trimmedReferences[edit.Component] = refs = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
                            refs[value.path] = local;
                            _withLocalValues.Add(edit.Component);
                        }
                _baselines.Remove(edit.Component);
                NoteChanged(edit.Component);
                return;
            }
            foreach (var value in edit.Values.values)
            {
                // A newer shared value already replaced this one.
                if (!baseline.TryGetValue(value.path, out var now) || !now.Equals(new TeamForgePropertyValue(value.kind, value.value))) continue;
                if (edit.Before[value.path] is { } before) baseline[value.path] = before;
                else baseline.Remove(value.path);
            }
            NoteChanged(edit.Component);
        }

        private void NoteNotShared(Component component, string path, TeamForgePropertyValue? others)
        {
            if (!_refused.TryGetValue(component, out var refused))
                _refused[component] = refused = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
            refused[path] = others;
            ForgetTrimmedReference(component, path);
        }

        private void ForgetTrimmedReference(Component component, string path)
        {
            if (!_trimmedReferences.TryGetValue(component, out var references)) return;
            references.Remove(path);
            if (references.Count == 0) _trimmedReferences.Remove(component);
        }

        internal void Refuse(Edit edit, TeamForgeComponentEditDto shared)
        {
            if (edit.Component == null) return;
            // What was shared when this was sent; a value that arrived since is newer.
            foreach (var value in edit.Values.values)
                NoteNotShared(edit.Component, value.path, edit.Before[value.path] ?? (shared != null && Array.Find(shared.values, other => other.path == value.path) is { } known
                    ? new TeamForgePropertyValue(known.kind, known.value) : (TeamForgePropertyValue?)null));
        }

        // What a changed Component has to be compared with once scripts have
        // compiled: by path, what the baseline says where that differs. Null
        // when there is no baseline.
        internal Dictionary<string, TeamForgePropertyValue?> Differences(Component component)
        {
            if (!_baselines.TryGetValue(component, out var baseline) || !(Read(component) is { } current)) return null;
            var differences = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
            foreach (var pair in current)
                if (!baseline.TryGetValue(pair.Key, out var before)) differences[pair.Key] = null;
                else if (!before.Equals(pair.Value)) differences[pair.Key] = before;
            if (_renamed.TryGetValue(component, out var renamed))
                foreach (var path in renamed) if (current.ContainsKey(path)) differences[path] = null;
            return differences;
        }

        internal IEnumerable<Component> WithRefusedValues => _refused.Keys;

        internal Dictionary<string, TeamForgePropertyValue?> RefusedValues(Component component) =>
            _refused.TryGetValue(component, out var refused) ? refused : null;

        // A known reference can stay local until its target is shared. Keep
        // that retry intent and its local baseline through an assembly reload.
        internal Dictionary<string, TeamForgePropertyValue?> LocalRetryReferences(Component component)
        {
            var values = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
            if (!_withLocalValues.Contains(component) || !_refused.TryGetValue(component, out var refused)) return values;
            _baselines.TryGetValue(component, out var baseline);
            _trimmedReferences.TryGetValue(component, out var trimmed);
            foreach (var pair in refused)
            {
                if (!(pair.Value is { } shared) || shared.Kind != TeamForgeComponentEdits.Reference) continue;
                if (baseline != null && baseline.TryGetValue(pair.Key, out var local) && local.IsLocal && local.Text != TeamForgeComponentProperties.Missing)
                    values[pair.Key] = local;
                else if (trimmed != null && trimmed.TryGetValue(pair.Key, out var earlier))
                    values[pair.Key] = earlier;
            }
            return values;
        }

        internal void Restore(Component component, bool isChanged, Dictionary<string, TeamForgePropertyValue?> differences,
            Dictionary<string, TeamForgePropertyValue?> refused, Dictionary<string, TeamForgePropertyValue?> retryReferences = null)
        {
            if (refused.Count != 0) _refused[component] = refused;
            if ((differences != null || retryReferences?.Count > 0) && Read(component) is { } baseline)
            {
                if (retryReferences != null)
                    foreach (var pair in retryReferences)
                    {
                        if (!(pair.Value is { } local) || !local.IsLocal || local.Text == TeamForgeComponentProperties.Missing ||
                            !refused.TryGetValue(pair.Key, out var shared) || !(shared is { } known) || known.Kind != TeamForgeComponentEdits.Reference ||
                            !baseline.TryGetValue(pair.Key, out var now)) continue;
                        if (now.IsLocal && now.Text != TeamForgeComponentProperties.Missing)
                        {
                            _withLocalValues.Add(component);
                            if (!_onlyHere.TryGetValue(component, out var paths)) _onlyHere[component] = paths = new HashSet<string>(StringComparer.Ordinal);
                            paths.Add(pair.Key);
                        }
                        else if (now.Kind == TeamForgeComponentEdits.Reference && !string.IsNullOrEmpty(now.Text))
                        {
                            // It became shareable before restoration; compare against
                            // the actual local value, not a newly sampled shared baseline.
                            baseline[pair.Key] = local;
                            isChanged = true;
                        }
                    }
                if (differences != null)
                    foreach (var pair in differences)
                        if (pair.Value is { } before) baseline[pair.Key] = before;
                        else baseline.Remove(pair.Key);
                _baselines[component] = baseline;
            }
            if (isChanged) NoteChanged(component);
        }

        // Brings a Component to the shared values, except where this Editor has
        // an unsent change of its own: that stays and is sent next. Returns what
        // could not be written, by path, or null when nothing was missing.
        internal Dictionary<string, string> Apply(Component component, TeamForgeComponentEditDto shared, Action<Component> afterWrite)
        {
            _baselines.TryGetValue(component, out var baseline);
            _refused.TryGetValue(component, out var refusedHere);
            var write = new List<TeamForgeComponentValueDto>();
            Dictionary<string, TeamForgePropertyValue> current = null;
            shared = TeamForgeScriptFields.NowNamed(component.GetType(), shared);
            var values = TeamForgeComponentDefaults.Complete(component.GetType(), shared);
            if (shared.whole && TeamForgeTilemapValues.Is(component))
            {
                // Such a one says everything that is painted on it.
                current = Read(component, shared: shared);
                var all = new List<TeamForgeComponentValueDto>(values);
                if (current != null)
                    foreach (var path in current.Keys)
                        if (TeamForgeTilemapValues.IsCells(path) && !Array.Exists(shared.values, value => value.path == path))
                            all.Add(new TeamForgeComponentValueDto { path = path, kind = TeamForgeComponentEdits.Text, value = string.Empty });
                values = all;
            }
            var objects = (Array.Exists(shared.values, value => TeamForgeManagedReferences.IsType(value.path)) ||
                    (baseline != null && TeamForgeManagedReferences.HasAny(baseline))) && (current ??= Read(component, shared: shared)) != null
                    ? TeamForgeManagedReferences.Plan.Of(shared.values, current, baseline, value =>
                        (refusedHere != null && refusedHere.TryGetValue(value.path, out var others) && others is { } theirs &&
                            theirs.Equals(new TeamForgePropertyValue(value.kind, value.value))) ||
                        (baseline != null && (current.TryGetValue(value.path, out var now)
                            ? !(baseline.TryGetValue(value.path, out var known) && known.Equals(now)) : baseline.ContainsKey(value.path)))) : null;
            var additions = baseline != null && IsChanged(component) && (current ??= Read(component, shared: shared)) != null
                ? TeamForgeListAdditions.Of(values, current, baseline) : null;
            foreach (var value in values)
            {
                if (TeamForgeComponentProperties.IsDerived(component, value.path)) continue;
                // All of a new object's values, whatever the one before it had. Where the one
                // put there here stays, all of its own go out with it.
                if (objects?.IsMade(value.path) == true)
                {
                    refusedHere?.Remove(value.path);
                    ForgetTrimmedReference(component, value.path);
                    write.Add(value);
                    continue;
                }
                if (objects?.IsKept(value.path) == true) continue;
                if (additions?.Has(value.path) == true)
                {
                    refusedHere?.Remove(value.path);
                    ForgetTrimmedReference(component, value.path);
                    continue;
                }
                var wanted = new TeamForgePropertyValue(value.kind, value.value);
                if (refusedHere != null && refusedHere.TryGetValue(value.path, out var others))
                {
                    if (others is { } same && same.Equals(wanted)) continue;
                    refusedHere.Remove(value.path);
                    ForgetTrimmedReference(component, value.path);
                }
                if (baseline != null && baseline.TryGetValue(value.path, out var known) && known.Equals(wanted)) continue;
                current ??= Read(component, shared: shared);
                if (current == null) return new Dictionary<string, string> { [value.path] = "is in a Component too large to share" };
                var exists = current.TryGetValue(value.path, out var now);
                if (exists && now.Equals(wanted))
                {
                    if (baseline != null) baseline[value.path] = wanted;
                    continue;
                }
                // That what it referred to is gone is nobody's choice, so a teammate says what it refers to
                // now. Nothing is what it shows already, and Undo can bring back what it was.
                if (exists && now.IsLocal && now.Text == TeamForgeComponentProperties.Missing)
                {
                    if (baseline != null) baseline[value.path] = now;
                    if (value.value.Length == 0) continue;
                }
                // Also an element that someone here added to a list.
                if (exists && baseline != null && (!baseline.TryGetValue(value.path, out known) || !known.Equals(now)))
                {
                    if (value.path.EndsWith(ArraySize, StringComparison.Ordinal)) ForgetElements(baseline, value);
                    // Two people painted in one square of a Tilemap.
                    if (TeamForgeTilemapValues.IsCells(value.path) && !now.IsLocal && !known.IsLocal &&
                        TeamForgeTilemapValues.Merge(known.Text ?? string.Empty, now.Text, value.value) is var both && both != now.Text)
                        write.Add(new TeamForgeComponentValueDto { path = value.path, kind = value.kind, value = both });
                    baseline[value.path] = wanted;
                    NoteChanged(component);
                    continue;
                }
                write.Add(value);
            }
            objects?.AddShared(write);
            if (additions?.Any == true) write.AddRange(additions.Write);
            else additions = null;
            if (write.Count == 0 && additions == null)
            {
                // It shows what is shared, so a later edit can be told from it.
                if (baseline == null && current != null)
                {
                    if (_baselines.Count >= MaximumBaselines) Trim();
                    _baselines[component] = current;
                }
                return null;
            }

            var refused = TeamForgeComponentProperties.Write(component, write, _objectOf, out var changed);
            TeamForgeScriptFields.Forget(refused);
            if (changed) afterWrite(component);
            // Applying serialized values may remove this Component during validation.
            if (component == null) return refused.Count == 0 ? null : refused;
            // A script's OnValidate can change more than was written.
            var after = Read(component, shared: shared);
            if (after == null) return refused.Count == 0 ? null : refused;
            var written = additions == null ? null : new Dictionary<string, TeamForgePropertyValue>(after, StringComparer.Ordinal);
            if (baseline != null)
                foreach (var pair in baseline)
                    if (current.TryGetValue(pair.Key, out var before) && !before.Equals(pair.Value) && objects?.IsMade(pair.Key) != true) after[pair.Key] = pair.Value;
            // A list element that is new here and unsent stays unsent.
            if (baseline != null)
                foreach (var path in current.Keys)
                    if (!baseline.ContainsKey(path) && !write.Exists(value => value.path == path) && objects?.IsMade(path) != true) after.Remove(path);
            _baselines[component] = after;
            if (additions != null)
            {
                additions.SetShared(after, written);
                NoteChanged(component);
            }
            return refused.Count == 0 ? null : refused;
        }

        // Someone painted in a square of a Tilemap that this Editor has sent and
        // that will replace it for everyone. Theirs is taken in here, and goes
        // out again with the next edit.
        internal void MergeWhileSent(Edit edit, TeamForgeComponentEditDto shared, Action<Component> afterWrite)
        {
            if (edit.Component == null || edit.Values.whole || !TeamForgeTilemapValues.Is(edit.Component)) return;
            Dictionary<string, TeamForgePropertyValue> current = null;
            var write = new List<TeamForgeComponentValueDto>();
            foreach (var value in edit.Values.values)
            {
                if (!TeamForgeTilemapValues.IsCells(value.path) || !(Array.Find(shared.values, other => other.path == value.path)?.value is { } theirs)) continue;
                var was = edit.Before[value.path];
                var before = was?.Text ?? string.Empty;
                if (theirs == before) continue;
                current ??= Read(edit.Component, shared: shared);
                if (current == null) return;
                if (!current.TryGetValue(value.path, out var now) || now.IsLocal) continue;
                edit.Before[value.path] = new TeamForgePropertyValue(value.kind, theirs);
                // Nothing says which cells changed here.
                if (!edit.HadBaseline || was?.IsLocal == true) continue;
                var both = TeamForgeTilemapValues.Merge(before, now.Text, theirs);
                if (both != now.Text) write.Add(new TeamForgeComponentValueDto { path = value.path, kind = value.kind, value = both });
            }
            if (write.Count == 0) return;
            TeamForgeComponentProperties.Write(edit.Component, write, _objectOf, out var changed);
            if (changed) afterWrite(edit.Component);
            NoteChanged(edit.Component);
        }

        private const string ArraySize = ".Array.size";

        // Others have fewer elements now. When this Editor's longer list goes
        // out, everything past that end has to go with it.
        private static void ForgetElements(Dictionary<string, TeamForgePropertyValue> baseline, TeamForgeComponentValueDto size)
        {
            var element = size.path.Substring(0, size.path.Length - ArraySize.Length) + ".Array.data[";
            if (!int.TryParse(size.value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return;
            foreach (var path in new List<string>(baseline.Keys))
                if (path.StartsWith(element, StringComparison.Ordinal) && path.IndexOf(']', element.Length) is var end && end > 0 &&
                    int.TryParse(path.Substring(element.Length, end - element.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                    index >= count) baseline.Remove(path);
        }
    }
}
