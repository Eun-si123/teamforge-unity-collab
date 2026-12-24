using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Shares Inspector values of any Component on a shared object, the user's
    // own scripts included (#1143). Unlike the typed values, these are not part
    // of the scan: Unity says which Component changed, only its changed values
    // are sent, and several objects can be on their way at once. A refused edit
    // stays in this Scene; nothing is undone.
    public static partial class TeamForgeHierarchySyncService
    {
        private const int MaximumEditsInFlight = 8;
        private const double EditIntervalSeconds = 0.05;
        private const double SameObjectIntervalSeconds = 0.1;
        private const double RetrySeconds = 0.5;
        private const double TickBudgetSeconds = 0.004;

        // Its state, cleared as one.
        private static class ComponentEdits
        {
            internal static readonly TeamForgeComponentEditTracker Tracker =
                new TeamForgeComponentEditTracker(SharedIdOf, SharedObject, SharesMaterialsApart);
            internal static readonly TeamForgeComponentStructure Structure = new TeamForgeComponentStructure();
            // Objects someone here may have added a Component to or removed one from.
            internal static readonly HashSet<GameObject> StructureChanged = new HashSet<GameObject>();
            // By request; one at a time for each object.
            internal static readonly Dictionary<string, SentComponentEdits> InFlight =
                new Dictionary<string, SentComponentEdits>(StringComparer.Ordinal);
            internal static readonly Dictionary<string, double> NotBefore = new Dictionary<string, double>(StringComparer.Ordinal);
            // Rows whose values this Scene may not show yet, and those that
            // need something it does not have.
            internal static readonly HashSet<string> ToApply = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly HashSet<string> Waiting = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly Queue<GameObject> ToObserve = new Queue<GameObject>();
            internal static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
            internal static double NextSend;
            // The Session these edits belong to, also while the connection is gone.
            internal static string Session = string.Empty;

            internal static void Clear()
            {
                Tracker.Clear();
                Structure.Clear();
                StructureChanged.Clear();
                InFlight.Clear();
                NotBefore.Clear();
                ToApply.Clear();
                Waiting.Clear();
                ToObserve.Clear();
                Notices.Clear();
                NextSend = 0;
                Session = string.Empty;
            }
        }

        private sealed class SentComponentEdits
        {
            internal string Key;
            internal GameObject Target;
            internal List<TeamForgeComponentEditTracker.Edit> Edits;
            // What the object had, when Components were added or removed.
            internal Component[] Before;
        }

        // Also while the connection is gone, until this Editor joins something else.
        private static bool TracksComponentEdits => !EditorApplication.isPlayingOrWillChangePlaymode &&
            (_wasConnected ? TeamForgeConnectionService.ComponentEditsAvailable : ComponentEdits.Session.Length != 0);

        // What was not answered or not sent when the connection went is sent
        // once the same Session is back. Its snapshot is applied around it.
        private static void CarryComponentEdits(bool connected)
        {
            foreach (var sent in ComponentEdits.InFlight.Values) PutBackComponentEdits(sent);
            ComponentEdits.InFlight.Clear();
            ComponentEdits.NotBefore.Clear();
            ComponentEdits.ToApply.Clear();
            ComponentEdits.Waiting.Clear();
            ComponentEdits.Notices.Clear();
            ComponentEdits.NextSend = 0;
            if (!connected) return;
            var settings = TeamForgeConnectionService.Settings;
            var session = TeamForgeConnectionService.ComponentEditsAvailable
                ? settings.ServerAddress + "\n" + settings.ProjectId + "\n" + settings.SessionId : string.Empty;
            if (session != ComponentEdits.Session) ComponentEdits.Clear();
            ComponentEdits.Session = session;
        }

        // Without a connection, only a change to what this Editor saw before it
        // can be told from what teammates did meanwhile.
        private static bool CanTellChange(Component component) => _wasConnected || ComponentEdits.Tracker.IsKnown(component);

        private static bool CanTellStructure(GameObject target) => _wasConnected ||
            (TryFindSharedRow(target, out var state) && ComponentEdits.Structure.IsRecorded(Key(state.SceneId, state.ObjectId), target));

        private static void InitializeComponentEdits()
        {
            ObjectChangeEvents.changesPublished += NoteComponentChanges;
            Selection.selectionChanged += ObserveSelectedComponents;
            PrefabUtility.prefabInstanceUpdated += ForgetPrefabInstance;
            EditorApplication.projectChanged += RetryWaitingComponentEdits;
        }

        private static void NoteComponentChanges(ref ObjectChangeEventStream stream)
        {
            if (!TracksComponentEdits) return;
            for (var index = 0; index < stream.length; index++)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
                        if (ObjectOf(change) is Component component && CanTellChange(component)) ComponentEdits.Tracker.NoteChanged(component);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(index, out var structure);
                        if (ObjectOf(structure) is GameObject target && CanTellStructure(target)) ComponentEdits.StructureChanged.Add(target);
                        // What a waiting value needs may be here now.
                        RetryWaitingComponentEdits();
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        // Overrides reverted together, for example.
                        stream.GetChangeGameObjectStructureHierarchyEvent(index, out var tree);
                        if (ObjectOf(tree) is GameObject root) NoteKnownComponents(root);
                        RetryWaitingComponentEdits();
                        break;
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        RetryWaitingComponentEdits();
                        break;
                }
            }
        }

#if UNITY_6000_6_OR_NEWER
        private static UnityEngine.Object ObjectOf(ChangeGameObjectOrComponentPropertiesEventArgs change) => Resources.EntityIdToObject(change.entityId);
        private static UnityEngine.Object ObjectOf(ChangeGameObjectStructureEventArgs change) => Resources.EntityIdToObject(change.entityId);
        private static UnityEngine.Object ObjectOf(ChangeGameObjectStructureHierarchyEventArgs change) => Resources.EntityIdToObject(change.entityId);
#else
        private static UnityEngine.Object ObjectOf(ChangeGameObjectOrComponentPropertiesEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
        private static UnityEngine.Object ObjectOf(ChangeGameObjectStructureEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
        private static UnityEngine.Object ObjectOf(ChangeGameObjectStructureHierarchyEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
#endif

        private static void NoteKnownComponents(GameObject root)
        {
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                if (TryFindSharedRow(transform.gameObject, out var state) &&
                    ComponentEdits.Structure.IsRecorded(Key(state.SceneId, state.ObjectId), transform.gameObject))
                    ComponentEdits.StructureChanged.Add(transform.gameObject);
                foreach (var component in transform.GetComponents<Component>())
                    if (component != null && ComponentEdits.Tracker.IsKnown(component)) ComponentEdits.Tracker.NoteChanged(component);
            }
        }

        // An Inspector shows what is selected, so this is what an edit starts from.
        private static void ObserveSelectedComponents()
        {
            if (!TracksComponentEdits) return;
            foreach (var target in Selection.gameObjects) ComponentEdits.ToObserve.Enqueue(target);
        }

        private static void ForgetPrefabInstance(GameObject instance)
        {
            if (!TracksComponentEdits || instance == null) return;
            foreach (var component in instance.GetComponentsInChildren<Component>(true))
                if (component != null) ComponentEdits.Tracker.Forget(component);
            // Every Editor's copy of the asset has what this one gained or lost.
            if (PrefabUtility.GetRemovedComponents(instance).Count == 0)
                foreach (var transform in instance.GetComponentsInChildren<Transform>(true))
                    if (TryFindSharedRow(transform.gameObject, out var state) && Key(state.SceneId, state.ObjectId) is var key &&
                        ComponentEdits.Structure.IsRecorded(key, transform.gameObject))
                        ComponentEdits.Structure.Record(key, transform.gameObject, component =>
                            ComponentEdits.Structure.Contains(key, component) || !PrefabUtility.IsAddedComponentOverride(component));
            ObserveSelectedComponents();
        }

        // True for a Light or Camera whose values are in the row's own field, and
        // for Colliders of Collider collaboration, which gives each its own
        // identity: Box, Sphere and Capsule Colliders saved in a Scene and those
        // of a shared primitive. Every Editor can tell this from the row alone.
        internal static bool IsSharedApart(GameObject target, Type type)
        {
            var isCollider = typeof(Collider).IsAssignableFrom(type);
            if ((!isCollider && type != typeof(Light) && type != typeof(Camera)) || !TryFindSharedRow(target, out var row)) return false;
            if (!isCollider) return type == typeof(Light) ? row.Light != null : row.Camera != null;
            if (!string.IsNullOrEmpty(row.PrimitiveTemplate)) return true;
            return TeamForgeConnectionService.ComponentPropertySyncAvailable && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) &&
                (type == typeof(BoxCollider) || type == typeof(SphereCollider) || type == typeof(CapsuleCollider));
        }

        // A row that has Materials of its own keeps them out of the Renderer's values.
        private static bool SharesMaterialsApart(Component component) => component is Renderer && TeamForgeConnectionService.RendererMaterialsAvailable &&
            TryFindSharedRow(component.gameObject, out var state) && ExpectedValues(MaterialsType, state, component.gameObject) != null;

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

        private static string SharedIdOf(GameObject target) => TryFindSharedRow(target, out var state) ? state.ObjectId : null;

        private static GameObject SharedObject(string objectId) =>
            TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) && TryFindSharedRow(target, out _) ? target : null;

        // The row of an object that is shared and open here. Read only.
        private static bool TryFindSharedRow(GameObject target, out TeamForgeHierarchyState state)
        {
            state = null;
            return target != null && TryGetSceneId(target.scene, out var sceneId) && !IsPrefabModeObject(target) &&
                TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var objectId) &&
                Authoritative.TryPeekByKey(Key(sceneId, objectId), out state) &&
                LocalObjectByKey.TryGetValue(Key(sceneId, objectId), out var known) &&
                // Play Mode without a domain reload builds every object again.
                (known == target || known == null);
        }

        // Runs on an Editor tick with nothing else of the Hierarchy to send.
        private static void TickComponentEdits()
        {
            // An animation preview is not an edit; it is put back when it ends.
            if (!TracksComponentEdits || AnimationMode.InAnimationMode()) return;
            var now = EditorApplication.timeSinceStartup;
            var end = now + TickBudgetSeconds;
            if (ComponentEdits.ToApply.Count != 0)
                foreach (var key in new List<string>(ComponentEdits.ToApply))
                {
                    ComponentEdits.ToApply.Remove(key);
                    ApplySharedComponentEdits(key);
                    if (EditorApplication.timeSinceStartup >= end) return;
                }
            if (!ObserveQueuedComponents(end)) return;
            SendComponentEdits(now);
        }

        // False when there was no time for all of them.
        private static bool ObserveQueuedComponents(double end)
        {
            while (ComponentEdits.ToObserve.Count != 0)
            {
                var target = ComponentEdits.ToObserve.Dequeue();
                if (target != null && TryFindSharedRow(target, out var state))
                {
                    foreach (var component in target.GetComponents<Component>()) ComponentEdits.Tracker.Observe(component);
                    var key = Key(state.SceneId, state.ObjectId);
                    if (!ComponentEdits.StructureChanged.Contains(target) && !ComponentEdits.Structure.IsRecorded(key, target))
                        ComponentEdits.Structure.Record(key, target);
                }
                if (EditorApplication.timeSinceStartup >= end) return false;
            }
            return true;
        }

        private static void SendComponentEdits(double now)
        {
            if ((ComponentEdits.Tracker.Changed.Count == 0 && ComponentEdits.StructureChanged.Count == 0) || now < ComponentEdits.NextSend ||
                ComponentEdits.InFlight.Count >= MaximumEditsInFlight) return;
            var end = EditorApplication.timeSinceStartup + TickBudgetSeconds;
            var targets = new List<GameObject>(ComponentEdits.StructureChanged);
            foreach (var component in new List<Component>(ComponentEdits.Tracker.Changed))
                if (component == null) ComponentEdits.Tracker.ForgetChange(component);
                else targets.Add(component.gameObject);
            var seen = new HashSet<GameObject>();
            foreach (var target in targets)
            {
                if (target is null || !seen.Add(target)) continue;
                if (target == null || !TryFindSharedRow(target, out var state))
                {
                    // A new object's Components are sent once it is shared.
                    ComponentEdits.StructureChanged.Remove(target);
                    if (target != null)
                        foreach (var component in target.GetComponents<Component>()) ComponentEdits.Tracker.ForgetChange(component);
                    continue;
                }
                var key = Key(state.SceneId, state.ObjectId);
                if (ComponentEdits.NotBefore.TryGetValue(key, out var earliest) && now < earliest) continue;
                if (IsInFlight(key) || !TeamForgeColliderSyncService.IsSceneEditReady(state.SceneId)) continue;
                if (Authority.Locks.TryGet(state.SceneId, state.ObjectId, out var held) && held.ownerConnectionId != Authority.ConnectionId)
                {
                    ComponentEdits.NotBefore[key] = now + RetrySeconds;
                    NoticeComponentEdit("lock:" + key + held.ownerConnectionId, false,
                        $"Your change to '{state.Name}' is shared when {held.ownerDisplayName} is done with it.");
                    continue;
                }
                if (SendComponentEditsOf(target, state, key, now)) return;
                if (EditorApplication.timeSinceStartup >= end) return;
            }
        }

        private static bool IsInFlight(string key)
        {
            foreach (var sent in ComponentEdits.InFlight.Values)
                if (sent.Key == key) return true;
            return false;
        }

        // Sends every changed Component of one object together, and all of a
        // type of which one was added or removed.
        private static bool SendComponentEditsOf(GameObject target, TeamForgeHierarchyState state, string key, double now)
        {
            var added = ComponentEdits.StructureChanged.Remove(target);
            if (!added && !ComponentEdits.Structure.IsRecorded(key, target)) ComponentEdits.Structure.Record(key, target);
            var components = Array.FindAll(target.GetComponents<Component>(), TeamForgeComponentProperties.IsShareable);
            foreach (var component in target.GetComponents<Component>())
                if (component != null && Array.IndexOf(components, component) < 0) ComponentEdits.Tracker.ForgetChange(component);
            var types = added || Array.Exists(components, component => ComponentEdits.Tracker.IsChanged(component) &&
                !ComponentEdits.Structure.Contains(key, component)) ? ComponentEdits.Structure.ChangedTypes(key, target) : new HashSet<string>();
            var edits = new List<TeamForgeComponentEditTracker.Edit>();
            var tooLarge = new HashSet<string>(StringComparer.Ordinal);
            foreach (var component in components)
            {
                var type = TeamForgeComponentProperties.TypeNameOf(component);
                var whole = types.Contains(type);
                if (!whole && !ComponentEdits.Tracker.IsChanged(component)) continue;
                var label = $"{component.GetType().Name} on '{state.Name}'";
                if (!whole && Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), shared => shared.whole && shared.type == type) is { } known &&
                    Array.FindAll(components, other => TeamForgeComponentProperties.TypeNameOf(other) == type).Length != known.count)
                {
                    ComponentEdits.Tracker.ForgetChange(component);
                    NoticeComponentEdit("count:" + type, true, $"Your change to {label} is not shared: this object has another number of them for the others.");
                    continue;
                }
                var edit = ComponentEdits.Tracker.Take(component, out var local, out var large, whole);
                if (large)
                {
                    if (whole) tooLarge.Add(type);
                    NoticeComponentEdit("size:" + component.GetType(), true, $"{label} has too many values to share. Your changes to it stay in this Scene.");
                }
                if (local != null)
                    NoticeComponentEdit("local:" + component.GetType() + local, true,
                        $"'{local}' of {label} is not shared: it refers to something only your Scene has, or is a kind of value TeamForge cannot send.");
                if (edit != null) edits.Add(edit);
            }
            types.ExceptWith(tooLarge);
            edits.RemoveAll(edit => tooLarge.Contains(edit.Values.type));
            foreach (var type in types)
                if (!edits.Exists(edit => edit.Values.type == type))
                    edits.Add(new TeamForgeComponentEditTracker.Edit { Values = TeamForgeComponentEdits.RemovalOf(type) });
            if (edits.Count == 0) return false;
            var message = CreateOperation(TeamForgeComponentEdits.OperationKind, state, state);
            message.hasComponentEdits = true;
            message.componentEdits = edits.ConvertAll(edit => edit.Values).ToArray();
            var sent = new SentComponentEdits { Key = key, Target = target, Edits = edits };
            if (types.Count != 0) sent.Before = ComponentEdits.Structure.Accept(key, target, types);
            if (!TeamForgeConnectionService.SendHierarchy(message, "Component edit"))
            {
                PutBackComponentEdits(sent);
                ComponentEdits.NotBefore[key] = now + RetrySeconds;
                return true;
            }
            ComponentEdits.InFlight[message.requestId] = sent;
            ComponentEdits.NotBefore[key] = now + SameObjectIntervalSeconds;
            ComponentEdits.NextSend = now + EditIntervalSeconds;
            return true;
        }

        private static void PutBackComponentEdits(SentComponentEdits sent)
        {
            foreach (var edit in sent.Edits)
                if (!edit.Values.whole) ComponentEdits.Tracker.PutBack(edit);
            if (sent.Before == null) return;
            ComponentEdits.Structure.Restore(sent.Key, sent.Target, sent.Before);
            ComponentEdits.StructureChanged.Add(sent.Target);
        }

        // This Editor created the object and teammates now have it, but only
        // with what its kind of creation builds. The rest follows.
        private static void ShareComponentsOfCreated(TeamForgeHierarchyState state, GameObject target)
        {
            if (!TracksComponentEdits) return;
            var key = Key(state.SceneId, state.ObjectId);
            ComponentEdits.Structure.Record(key, target, component => IsBuiltByCreation(state, component));
            if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
            ComponentEdits.Tracker.RetryLocalValues();
        }

        private static bool IsBuiltByCreation(TeamForgeHierarchyState state, Component component) =>
            state.PrefabPart || !string.IsNullOrEmpty(state.PrefabAssetGuid) ? !PrefabUtility.IsAddedComponentOverride(component)
            : !string.IsNullOrEmpty(state.PrimitiveTemplate) ? component is MeshFilter || component is MeshRenderer
            : component is AudioListener && state.Camera?.AudioListener == true;

        // Scripts can compile, or the connection end, between creating an object
        // and sending its Components. The row of an object made in the Session
        // says all it has, so any other one here is still to be sent.
        private static void FindUnsentComponents(TeamForgeHierarchyState state, GameObject target)
        {
            var key = Key(state.SceneId, state.ObjectId);
            if (!TeamForgeConnectionService.ComponentEditsAvailable || !TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId) ||
                ComponentEdits.Structure.IsRecorded(key, target)) return;
            ComponentEdits.Structure.Record(key, target, component => IsBuiltByCreation(state, component) ||
                (state.ComponentEdits != null && Array.Exists(state.ComponentEdits,
                    shared => shared.whole && shared.type == TeamForgeComponentProperties.TypeNameOf(component))));
            if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
        }

        // The Coordinator confirmed someone's Component values, ours included.
        // Nothing else of the row can have changed.
        private static void HandleComponentEditsApplied(HierarchyAppliedMessage message)
        {
            ComponentEdits.InFlight.Remove(message.requestId ?? string.Empty);
            if (message.changedObjects.Length != 1 ||
                !TeamForgeHierarchyState.TryFromRecord(message.changedObjects[0], out var row, out var error))
            {
                TeamForgeDiagnostics.Warning("Rejected invalid Component values from the Coordinator.");
                return;
            }
            var key = Key(row.SceneId, row.ObjectId);
            if (Authoritative.TryGet(row.SceneId, row.ObjectId, out var shared) && row.HierarchyRevision > shared.HierarchyRevision)
            {
                var playEdit = PlayEdits.TryGetValue(key, out var deferred) && deferred.Matches(shared) ? deferred : null;
                shared.ComponentEdits = row.ComponentEdits;
                shared.HierarchyRevision = row.HierarchyRevision;
                Authoritative.Upsert(shared);
                // A name or checkbox held for the end of Play Mode is still the shared one.
                if (playEdit != null) playEdit.Latest = shared;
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
            if (!Authoritative.TryPeekByKey(sent.Key, out var state)) return true;
            if (reason == "locked_by_other_user" || reason == "stale_revision" || reason == "component_sync_required" ||
                reason == "hierarchy_component_structure_changed")
            {
                PutBackComponentEdits(sent);
                ComponentEdits.NotBefore[sent.Key] = EditorApplication.timeSinceStartup + RetrySeconds;
                return true;
            }
            if (sent.Before != null) ComponentEdits.Structure.Restore(sent.Key, sent.Target, sent.Before);
            NoticeComponentEdit("refused:" + reason, true,
                $"Your change to '{state.Name}' stays in this Scene and is not shared: {(string.IsNullOrEmpty(detail) ? reason : detail)}");
            return true;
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
            if (!Authoritative.TryPeekByKey(key, out var state) || state.ComponentEdits == null ||
                !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) || target == null) return;
            var failed = BuildSharedComponents(key, state, target, out var unsent);
            foreach (var shared in state.ComponentEdits)
            {
                // This Editor added or removed one meanwhile, which is sent next.
                if (unsent.Contains(shared.type)) continue;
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
                if (missing == null) continue;
                ComponentEdits.Waiting.Add(key);
                foreach (var pair in missing)
                {
                    var name = shared.type.Substring(0, shared.type.IndexOf(','));
                    NoticeComponentEdit("waiting:" + shared.type + pair.Key + pair.Value, true,
                        $"A teammate changed {name} on '{state.Name}', but {(pair.Key.Length == 0 ? "it" : "'" + pair.Key + "'")} {pair.Value}. " +
                        "It stays as it is here until that is resolved.");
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
            string key, TeamForgeHierarchyState state, GameObject target, out HashSet<string> unsent)
        {
            var changedHere = ComponentEdits.StructureChanged.Contains(target);
            if (!changedHere && !ComponentEdits.Structure.IsRecorded(key, target)) ComponentEdits.Structure.Record(key, target);
            var pending = unsent = changedHere ? ComponentEdits.Structure.ChangedTypes(key, target) : new HashSet<string>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var shared in state.ComponentEdits)
                if (shared.whole && !pending.Contains(shared.type)) counts[shared.type] = shared.count;
            if (counts.Count == 0 || TeamForgeComponentStructure.Matches(target, counts)) return new Dictionary<string, string>();
            return ApplyRemotely(() =>
            {
                var failed = TeamForgeComponentStructure.Build(target, counts);
                // One added for another that requires it is not an edit either.
                var known = ComponentEdits.Structure.ChangedTypes(key, target);
                known.ExceptWith(pending);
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
            ApplyRemotely(() => ComponentEdits.Tracker.Apply(component, shared, written =>
            {
                Undo.ClearUndo(written);
                EditorSceneManager.MarkSceneDirty(written.gameObject.scene);
            }));

        private static void NoticeComponentEdit(string key, bool warning, string message)
        {
            if (!ComponentEdits.Notices.Add(key)) return;
            SetStatus(message);
            if (warning) TeamForgeDiagnostics.Warning(message);
        }
    }
}
