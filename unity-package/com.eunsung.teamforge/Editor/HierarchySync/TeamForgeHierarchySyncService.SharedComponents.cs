using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Receives what the edits of TeamForgeHierarchySyncService.ComponentEdits.cs
    // became for everyone, and brings this Scene to it (#1143).
    public static partial class TeamForgeHierarchySyncService
    {
        // As if the Coordinator had sent the row of each sibling that has another place now.
        private static bool TryAddShiftedRows(HierarchyAppliedMessage message)
        {
            var rows = new List<TeamForgeHierarchyObjectRecord>(message.changedObjects);
            message.Shifted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var shift in message.siblingShifts)
            {
                var count = 0;
                foreach (var sibling in Authoritative.PeekChildren(message.sceneId, shift.parentObjectId ?? string.Empty))
                {
                    if (sibling.SiblingIndex < shift.first || sibling.SiblingIndex >= shift.first + shift.count) continue;
                    var row = sibling.ToRecord();
                    row.siblingIndex += shift.by;
                    row.hierarchyRevision = message.serverRevision;
                    rows.Add(row);
                    message.Shifted.Add(row.objectId);
                    count++;
                }
                if (count == shift.count) continue;
                TeamForgeDiagnostics.Warning($"The Session has {shift.count} objects that moved among their siblings, and here there are {count}.");
                return false;
            }
            message.changedObjects = rows.ToArray();
            return true;
        }

        // Siblings go along by themselves when one before them comes, goes or moves.
        private static bool WentAlong(HierarchyAppliedMessage message, TeamForgeHierarchyState row, Scene scene)
        {
            if (message.Shifted == null || !message.Shifted.Contains(row.ObjectId) ||
                !LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var here) || here == null || here.scene != scene) return false;
            var parent = here.transform.parent;
            return (row.ParentObjectId.Length == 0 ? parent == null
                    : parent != null && LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ParentObjectId), out var shared) && shared == parent.gameObject) &&
                SiblingIndexOf(here.transform) == row.SiblingIndex;
        }

        // The Coordinator confirmed someone's Component values, ours included.
        // Nothing else of the row can have changed.
        private static void HandleComponentEditsApplied(HierarchyAppliedMessage message)
        {
            var isOurs = ComponentEdits.InFlight.Remove(message.requestId ?? string.Empty, out var sent);
            // Of several alike, those behind a removed one have another number now, and what refers to them says that number.
            if (isOurs && sent.Target != null && TeamForgeComponentStructure.HasMoved(sent.Before))
            {
                ComponentEdits.MovedOn.Add(sent.Target);
                ComponentEdits.Gone.UnionWith(Array.FindAll(sent.Before, component => component == null));
            }
            if (message.changedObjects.Length != 1 ||
                !TeamForgeHierarchyState.TryFromRecord(message.changedObjects[0], out var row, out var error))
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Component values from the Coordinator.");
                return;
            }
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG edit applied " + (isOurs ? "own " : "their ") + message.serverRevision + " " + row.Name + " " + row.ObjectId + " camera " + (row.Camera != null) + " " + string.Join("; ", Array.ConvertAll(row.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), one => one.type.Split(',')[0] + (one.whole ? " whole" : "") + " x" + one.count + " " + string.Join(",", Array.ConvertAll(Array.FindAll(one.values ?? Array.Empty<TeamForgeComponentValueDto>(), value => !one.whole || value.path == "title" || value.path == "m_CullingMask" || value.path.StartsWith("<Health>")), value => value.path + "=" + (value.value != null && value.value.Length > 20 ? value.value.Substring(0, 20) : value.value))))));
            var key = Key(row.SceneId, row.ObjectId);
            if (Authoritative.TryGet(row.SceneId, row.ObjectId, out var shared) && row.HierarchyRevision > shared.HierarchyRevision)
            {
                var playEdit = PlayEdits.TryGetValue(key, out var deferred) && deferred.Matches(shared) ? deferred : null;
                shared.ComponentEdits = row.ComponentEdits;
                // Someone may have removed the Component these describe.
                shared.Light = row.Light;
                shared.Camera = row.Camera;
                shared.HierarchyRevision = row.HierarchyRevision;
                Authoritative.Upsert(shared);
                // A name or checkbox held for the end of Play Mode is still the shared one.
                if (playEdit != null) playEdit.Latest = shared;
                if (!isOurs && TracksComponentEdits && !TeamForgeAnimationPreview.IsOn) MergeWhileSent(key, shared);
                ReadSharedComponentEdits(shared);
            }
            _appliedHierarchyRevision = Math.Max(_appliedHierarchyRevision, message.serverRevision);
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
        }

        // True when the refused request was a Component edit. The change stays
        // in this Scene; a passing obstacle only delays it.
        private static bool RefuseComponentEdits(string requestId, string reason, string detail)
        {
            if (requestId == null || !ComponentEdits.InFlight.TryGetValue(requestId, out var sent)) return false;
            ComponentEdits.InFlight.Remove(requestId);
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG edit refused " + (sent.Target != null ? sent.Target.name : "gone") + " " + reason + " " + detail);
            if (!Authoritative.TryPeekByKey(sent.Key, out var state)) return true;
            if (reason == "locked_by_other_user" || reason == "stale_revision" || reason == "component_sync_required" ||
                reason == "hierarchy_component_structure_changed")
            {
                PutBackComponentEdits(sent);
                ComponentEdits.NotBefore[sent.Key] = EditorApplication.timeSinceStartup + RetrySeconds;
                return true;
            }
            KeepRefusedComponentEdits(sent, state, reason, string.IsNullOrEmpty(detail) ? reason : detail);
            return true;
        }

        private static void KeepRefusedComponentEdits(SentComponentEdits sent, TeamForgeHierarchyState state, string reason, string detail)
        {
            if (sent.Edits.Count > 1 && !sent.Alone)
            {
                PutBackComponentEdits(sent);
                ComponentEdits.OneByOne.Add(sent.Key);
                return;
            }
            if (sent.Before != null)
            {
                ComponentEdits.Structure.Restore(sent.Key, sent.Target, sent.Before);
                ComponentEdits.Structure.Differ(sent.Key, sent.Differing);
                foreach (var edit in sent.Edits) ComponentEdits.Refuse(sent.Key, edit.Values.type, edit.Values.count);
            }
            else
                foreach (var edit in sent.Edits)
                    ComponentEdits.Tracker.Refuse(edit, Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(),
                        shared => shared.type == edit.Values.type && shared.index == edit.Values.index));
            NoticeComponentEdit("refused:" + reason + sent.Key, $"Your change to '{state.Name}' stays in this Scene and is not shared: {detail}",
                $"'{state.Name}'에서 바꾼 것은 내 Scene에만 있고 공유되지 않습니다. Session이 받지 않았습니다({reason}).", DifferenceOf(sent.Key, sent.Edits.Count == 0 ? string.Empty : sent.Edits[0].Values.type, sent.Edits.Count == 0 ? 0 : sent.Edits[0].Values.index));
        }

        private static void ApplySharedComponentEdits(string key)
        {
            // An answer is on its way that can change these again.
            if (IsInFlight(key))
            {
                ComponentEdits.ToApply.Add(key);
                return;
            }
            // A closed Scene reads its rows again when it is opened.
            if (!Authoritative.TryPeekByKey(key, out var state) || state.ComponentEdits == null) return;
            if (!PrefabLinks.Outgoing.TryGetValue(key, out var target)) TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out target);
            if (target == null) return;
            var edits = TeamForgeScriptClasses.NowCalled(state.ComponentEdits);
            var failed = BuildSharedComponents(key, state, edits, target, out var unsent);
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG edit write " + target.name + " unsent " + string.Join(",", unsent) + " failed " + string.Join(",", failed.Keys));
            foreach (var shared in edits)
            {
                // This Editor added or removed one meanwhile, which is sent next with the values of all
                // of its type. What a teammate changed in one that is still here has to be among them.
                if (unsent.Contains(shared.type))
                {
                    if (!TeamForgeComponentEdits.IsRemoval(shared) &&
                        ComponentEdits.Structure.Recorded(key, target, shared.type, shared.index, shared.count) is { } still &&
                        TeamForgeComponentProperties.IsShareable(still) && (!ComponentEdits.Tracker.IsChanged(still) || ComponentEdits.Tracker.IsKnown(still)))
                        WriteSharedComponentEdits(still, state.Materials != null && still is Renderer ? WithoutMaterials(shared) : shared);
                    continue;
                }
                Dictionary<string, string> missing = null;
                if (failed.TryGetValue(shared.type, out var reason))
                    missing = new Dictionary<string, string> { [string.Empty] = reason };
                else if (!TeamForgeComponentEdits.IsRemoval(shared))
                {
                    var component = TeamForgeComponentProperties.Find(target, shared.type, shared.index, shared.count);
                    if (component == null || !TeamForgeComponentProperties.IsShareable(component))
                        missing = new Dictionary<string, string> { [string.Empty] = "is missing here or there is another number of them" };
                    // An edit made before this Editor knew the values goes out first.
                    else if (ComponentEdits.Tracker.IsChanged(component) && !ComponentEdits.Tracker.IsKnown(component))
                        ComponentEdits.Waiting.Add(key);
                    else missing = WriteSharedComponentEdits(component, state.Materials != null && component is Renderer ? WithoutMaterials(shared) : shared);
                }
                if (missing == null)
                {
                    if (TeamForgeDifferences.Items.Count != 0) TeamForgeDifferences.Remove("theirs " + DifferenceOf(key, shared.type, shared.index));
                    continue;
                }
                ComponentEdits.Waiting.Add(key);
                foreach (var pair in missing)
                {
                    var name = shared.type.Substring(0, shared.type.IndexOf(','));
                    NoticeComponentEdit("waiting:" + shared.type + pair.Key + pair.Value,
                        $"A teammate changed {name} on '{state.Name}', but {(pair.Key.Length == 0 ? "it" : "'" + pair.Key + "'")} {pair.Value}. " +
                        "It stays as it is here until that is resolved.",
                        $"팀원이 '{state.Name}'의 {name.Substring(name.LastIndexOf('.') + 1)}에서 바꾼 값을 아직 넣지 못했습니다. 넣을 수 있게 되면 저절로 들어갑니다.", "theirs " + DifferenceOf(key, shared.type, shared.index));
                    break;
                }
            }
        }

        // Those in the row's own field are newer.
        private static TeamForgeComponentEditDto WithoutMaterials(TeamForgeComponentEditDto shared) => new TeamForgeComponentEditDto
        {
            type = shared.type, index = shared.index, count = shared.count, whole = shared.whole,
            values = Array.FindAll(shared.values, value => !value.path.StartsWith("m_Materials", StringComparison.Ordinal)),
        };

        // Adds and removes what teammates did. Returns what could not be, by
        // type, and the types of which this Editor has an unsent change itself.
        private static Dictionary<string, string> BuildSharedComponents(
            string key, TeamForgeHierarchyState state, TeamForgeComponentEditDto[] edits, GameObject target, out HashSet<string> unsent)
        {
            var changedHere = ComponentEdits.StructureChanged.Contains(target);
            if (!changedHere && !ComponentEdits.Structure.IsRecorded(key, target)) ComponentEdits.Structure.Record(key, target);
            var pending = unsent = changedHere ? ComponentEdits.Structure.ChangedTypes(key, target) : new HashSet<string>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var shared in edits)
                if (shared.whole && !pending.Contains(shared.type)) counts[shared.type] = shared.count;
            if (counts.Count == 0 || TeamForgeComponentStructure.Matches(target, counts)) return new Dictionary<string, string>();
            var hadLayout = target.transform is RectTransform;
            return ApplyRemotely(() =>
            {
                var had = target.GetComponents<Component>();
                var failed = TeamForgeComponentStructure.Build(target, counts);
                // What waits for one of these can be written now. Not when none came: those that wait
                // for a script would have each other tried again without end.
                if (Array.Exists(target.GetComponents<Component>(), component => component != null && Array.IndexOf(had, component) < 0)) RetryWaitingComponentEdits();
                // Its shared place in the UI had nothing to go into before.
                if (!hadLayout && target.transform is RectTransform && state.Transform?.HasRectLayout == true)
                    TeamForgeTransformState.ApplyRemote(target, state.Transform);
                // One added for another that requires it is not an edit either.
                var known = ComponentEdits.Structure.ChangedTypes(key, target);
                known.ExceptWith(pending);
                // A refused one is still only here, unless everyone has that type now.
                if (ComponentEdits.Refused.TryGetValue(key, out var refused))
                {
                    refused.RemoveWhere(entry => counts.ContainsKey(entry.Type));
                    foreach (var (type, _) in refused) known.Remove(type);
                }
                ComponentEdits.Structure.Accept(key, target, known);
                // A new Renderer starts without the Materials the row has.
                if (state.Materials is ITeamForgeComponentValues materials && materials.FindOn(target) != null)
                {
                    if (materials.FirstMissing() is { } missing) WaitForAsset(MaterialsType, state, MaterialsType.Read(target), missing);
                    else ApplyComponentValues(target, materials);
                }
                Undo.ClearUndo(target);
                EditorSceneManager.MarkSceneDirty(target.scene);
                return failed;
            });
        }

        private static T ApplyRemotely<T>(Func<T> apply)
        {
            var before = _suppressLocalChanges;
            _suppressLocalChanges = true;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter()) return apply();
            }
            finally { _suppressLocalChanges = before; }
        }

        private static Dictionary<string, string> WriteSharedComponentEdits(Component component, TeamForgeComponentEditDto shared) =>
            ApplyRemotely(() => ComponentEdits.Tracker.Apply(component, shared, AfterSharedWrite));

        private static void AfterSharedWrite(Component component)
        {
            // A serialized write can invoke OnValidate, which may remove its target.
            if (component == null) return;
            if (TeamForgeProBuilder.Is(component)) TeamForgeProBuilder.MakeMesh(component);
            Undo.ClearUndo(component);
            var scene = component.gameObject.scene;
            if (scene.IsValid() && scene.isLoaded) EditorSceneManager.MarkSceneDirty(scene);
        }

        private static void MergeWhileSent(string key, TeamForgeHierarchyState shared)
        {
            foreach (var sent in ComponentEdits.InFlight.Values)
                if (sent.Key == key)
                    foreach (var edit in sent.Edits)
                        if (Array.Find(shared.ComponentEdits, other => other.type == edit.Values.type && other.index == edit.Values.index) is { } theirs)
                            ApplyRemotely(() =>
                            {
                                ComponentEdits.Tracker.MergeWhileSent(edit, theirs, AfterSharedWrite);
                                return true;
                            });
        }

        private static void RetryWaitingComponentEdits()
        {
            ComponentEdits.ToApply.UnionWith(ComponentEdits.Waiting);
            ComponentEdits.Waiting.Clear();
        }

        private static void ReadSharedComponentEdits(TeamForgeHierarchyState state)
        {
            if (state.ComponentEdits == null) return;
            var key = Key(state.SceneId, state.ObjectId);
            ComponentEdits.Waiting.Remove(key);
            ComponentEdits.ToApply.Add(key);
        }
    }
}
