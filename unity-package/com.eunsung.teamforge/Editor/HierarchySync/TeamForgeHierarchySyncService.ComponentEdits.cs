using System;
using System.Collections.Generic;
using UnityEditor;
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
            // Shared objects whose Components nobody looked at yet, so that one
            // a tool removes from an object that is not selected is known.
            internal static readonly Queue<string> ToRecord = new Queue<string>();
            internal static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
            internal static double NextSend;
            // Objects of which a message with several Components was refused:
            // only the one that is wrong should stay unshared.
            internal static readonly HashSet<string> OneByOne = new HashSet<string>(StringComparer.Ordinal);
            // From before scripts were compiled, until the first snapshot.
            internal static KeptComponentEdits Kept;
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
                ToRecord.Clear();
                Notices.Clear();
                OneByOne.Clear();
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
            internal HashSet<string> Differing;
        }

        // Compiling a script forgets what is not sent yet, and the Scene alone
        // does not say what in it is newer than what teammates have.
        [Serializable]
        private sealed class KeptComponentEdits
        {
            public string session;
            public List<KeptComponent> components = new List<KeptComponent>();
            public List<KeptStructure> structures = new List<KeptStructure>();
            // Shared rows of objects whose Light, Rigidbody or other values of
            // their own kind differ from them.
            public List<TeamForgeHierarchyObjectRecord> rows = new List<TeamForgeHierarchyObjectRecord>();
        }

        [Serializable]
        private sealed class KeptComponent
        {
            public string key;
            public string type;
            public int index;
            public int count;
            // Whether the values from before the change are known: `values`, and
            // `added` for paths that did not exist.
            public bool isKnown;
            public List<TeamForgeComponentValueDto> values = new List<TeamForgeComponentValueDto>();
            public List<string> added = new List<string>();
        }

        [Serializable]
        private sealed class KeptStructure
        {
            public string key;
            public List<string> types = new List<string>();
            public List<int> counts = new List<int>();
        }

        private const string KeptComponentEditsKey = "TeamForge.ComponentEdits.Kept";

        private static void KeepComponentEditsForReload()
        {
            var kept = ComponentEdits.Kept;
            // A second compile before the connection was back.
            if (ComponentEdits.Session.Length == 0 && kept != null) SessionState.SetString(KeptComponentEditsKey, JsonUtility.ToJson(kept));
            if (ComponentEdits.Session.Length == 0) return;
            kept ??= new KeptComponentEdits { session = ComponentEdits.Session };
            foreach (var sent in ComponentEdits.InFlight.Values) PutBackComponentEdits(sent);
            ComponentEdits.InFlight.Clear();
            foreach (var component in ComponentEdits.Tracker.Changed)
            {
                if (component == null || !TryFindSharedRow(component.gameObject, out var state)) continue;
                TeamForgeComponentProperties.Place(component, out var index, out var count);
                var entry = new KeptComponent { key = Key(state.SceneId, state.ObjectId), type = TeamForgeComponentProperties.TypeNameOf(component), index = index, count = count };
                if (ComponentEdits.Tracker.Differences(component) is { } differences)
                {
                    entry.isKnown = true;
                    foreach (var pair in differences)
                        if (pair.Value is { } before) entry.values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = before.Kind, value = before.Text });
                        else entry.added.Add(pair.Key);
                }
                kept.components.Add(entry);
            }
            foreach (var pair in LocalObjectByKey)
            {
                var target = pair.Value;
                if (target != null && Authoritative.TryPeekByKey(pair.Key, out var row) && ComponentValueEditKind(row, target) != null) kept.rows.Add(row.ToRecord());
                // A new script is not a Component before it is compiled.
                if (target == null || !ComponentEdits.Structure.IsRecorded(pair.Key, target) ||
                    (!ComponentEdits.StructureChanged.Contains(target) && Array.IndexOf(target.GetComponents<Component>(), null) < 0)) continue;
                var entry = new KeptStructure { key = pair.Key };
                foreach (var known in ComponentEdits.Structure.Counts(pair.Key))
                {
                    entry.types.Add(known.Key);
                    entry.counts.Add(known.Value);
                }
                kept.structures.Add(entry);
            }
            if (kept.components.Count != 0 || kept.structures.Count != 0 || kept.rows.Count != 0) SessionState.SetString(KeptComponentEditsKey, JsonUtility.ToJson(kept));
        }

        private static bool TryFindRowBeforeReload(string key, out TeamForgeHierarchyState state)
        {
            state = null;
            return ComponentEdits.Kept?.rows.Find(row => Key(row.sceneId, row.objectId) == key) is { } kept &&
                TeamForgeHierarchyState.TryFromRecord(kept, out state, out _);
        }

        // Before anything a teammate did is applied to these objects.
        private static void RestoreKeptComponentEdits(string key, GameObject target)
        {
            if (!(ComponentEdits.Kept is { } kept)) return;
            foreach (var entry in kept.structures)
            {
                if (entry.key != key) continue;
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var index = 0; index < entry.types.Count; index++) counts[entry.types[index]] = entry.counts[index];
                ComponentEdits.Structure.Record(key, target, counts);
                if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
            }
            foreach (var entry in kept.components)
            {
                if (entry.key != key || !(TeamForgeComponentProperties.Find(target, entry.type, entry.index, entry.count) is { } component) || component == null) continue;
                Dictionary<string, TeamForgePropertyValue?> differences = null;
                if (entry.isKnown)
                {
                    differences = new Dictionary<string, TeamForgePropertyValue?>(StringComparer.Ordinal);
                    foreach (var value in entry.values) differences[value.path] = new TeamForgePropertyValue(value.kind, value.value);
                    foreach (var path in entry.added) differences[path] = null;
                }
                ComponentEdits.Tracker.RestoreChange(component, differences);
            }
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
            var session = TeamForgeConnectionService.ComponentEditsAvailable ? SessionOfSettings() : string.Empty;
            if (session != ComponentEdits.Session) ComponentEdits.Clear();
            if (ComponentEdits.Kept?.session != session) ComponentEdits.Kept = null;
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
            AssemblyReloadEvents.beforeAssemblyReload += KeepComponentEditsForReload;
            var kept = SessionState.GetString(KeptComponentEditsKey, string.Empty);
            SessionState.EraseString(KeptComponentEditsKey);
            if (kept.Length != 0) ComponentEdits.Kept = JsonUtility.FromJson<KeptComponentEdits>(kept);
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
            while (ComponentEdits.ToRecord.Count != 0 && EditorApplication.timeSinceStartup < end)
            {
                var key = ComponentEdits.ToRecord.Dequeue();
                if (LocalObjectByKey.TryGetValue(key, out var target) && target != null &&
                    !ComponentEdits.StructureChanged.Contains(target) && !ComponentEdits.Structure.IsRecorded(key, target))
                    ComponentEdits.Structure.Record(key, target);
            }
        }

        private static void RecordAllComponents()
        {
            ComponentEdits.ToRecord.Clear();
            if (!TracksComponentEdits) return;
            foreach (var key in LocalObjectByKey.Keys) ComponentEdits.ToRecord.Enqueue(key);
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
            var alone = ComponentEdits.OneByOne.Contains(key);
            foreach (var component in target.GetComponents<Component>())
                if (component != null && Array.IndexOf(components, component) < 0) ComponentEdits.Tracker.ForgetChange(component);
            var types = added || Array.Exists(components, component => ComponentEdits.Tracker.IsChanged(component) &&
                !ComponentEdits.Structure.Contains(key, component)) ? ComponentEdits.Structure.ChangedTypes(key, target) : new HashSet<string>();
            // The row's Camera also says that the object has an Audio Listener.
            if (state.Camera?.AudioListener == true && types.Contains(TeamForgeComponentProperties.TypeNameOf(typeof(Camera))))
                types.Add(TeamForgeComponentProperties.TypeNameOf(typeof(AudioListener)));
            var edits = new List<TeamForgeComponentEditTracker.Edit>();
            var tooLarge = new HashSet<string>(StringComparer.Ordinal);
            foreach (var component in components)
            {
                var type = TeamForgeComponentProperties.TypeNameOf(component);
                var whole = types.Contains(type);
                // Values go after what was added or removed, so that one that is
                // refused does not take the other with it.
                if (!whole && (!ComponentEdits.Tracker.IsChanged(component) || types.Count != 0)) continue;
                if (alone && !whole && edits.Count != 0) continue;
                var label = $"{component.GetType().Name} on '{state.Name}'";
                if (!whole && Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), shared => shared.whole && shared.type == type) is { } known &&
                    Array.FindAll(components, other => TeamForgeComponentProperties.TypeNameOf(other) == type).Length != known.count)
                {
                    ComponentEdits.Tracker.ForgetChange(component);
                    NoticeComponentEdit("count:" + type, true, $"Your change to {label} is not shared: this object has another number of them for the others.");
                    continue;
                }
                TeamForgeComponentProperties.Place(component, out var index, out _);
                var edit = ComponentEdits.Tracker.Take(component, out var local, out var large, whole,
                    Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), shared => shared.type == type && shared.index == index));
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
            // What a teammate changed before anyone here looked can be shown now.
            if (ComponentEdits.Waiting.Remove(key)) ComponentEdits.ToApply.Add(key);
            if (edits.Count == 0) return false;
            var message = CreateOperation(TeamForgeComponentEdits.OperationKind, state, state);
            message.hasComponentEdits = true;
            message.componentEdits = edits.ConvertAll(edit => edit.Values).ToArray();
            var sent = new SentComponentEdits { Key = key, Target = target, Edits = edits };
            if (types.Count != 0)
            {
                sent.Differing = ComponentEdits.Structure.TakeDiffering(key, types);
                sent.Before = ComponentEdits.Structure.Accept(key, target, types);
            }
            if (alone && !Array.Exists(components, ComponentEdits.Tracker.IsChanged)) ComponentEdits.OneByOne.Remove(key);
            if (TeamForgeComponentEdits.SizeOf(message.componentEdits) > TeamForgeComponentEdits.MaximumRowBytes)
            {
                KeepRefusedComponentEdits(sent, state, "size", "the changed Components have more values than fit");
                return true;
            }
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
            ComponentEdits.Structure.Differ(sent.Key, sent.Differing);
            ComponentEdits.StructureChanged.Add(sent.Target);
        }

        // This Editor created the object and teammates now have it, but only
        // with what its kind of creation builds. The rest follows.
        private static void ShareComponentsOfCreated(TeamForgeHierarchyState state, GameObject target)
        {
            if (!TracksComponentEdits) return;
            var key = Key(state.SceneId, state.ObjectId);
            ComponentEdits.Structure.Record(key, target, component => IsBuiltByCreation(state, component),
                PrefabUtility.IsPartOfPrefabInstance(target)
                    ? PrefabUtility.GetRemovedComponents(PrefabUtility.GetOutermostPrefabInstanceRoot(target))
                        .FindAll(gone => gone.containingInstanceGameObject == target && TeamForgeComponentProperties.IsShareable(gone.assetComponent))
                        .ConvertAll(gone => gone.assetComponent) : null);
            if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
            // Of a placed Prefab, only what this instance overrides is sent.
            if (state.PrefabPart || !string.IsNullOrEmpty(state.PrefabAssetGuid))
                foreach (var component in target.GetComponents<Component>()) ComponentEdits.Tracker.NoteChanged(component);
            ComponentEdits.Tracker.RetryLocalValues();
        }

        private static bool IsBuiltByCreation(TeamForgeHierarchyState state, Component component) =>
            state.PrefabPart || !string.IsNullOrEmpty(state.PrefabAssetGuid) ? !PrefabUtility.IsAddedComponentOverride(component)
            : !string.IsNullOrEmpty(state.PrimitiveTemplate) ? component is MeshFilter || component is MeshRenderer
            : component is Light ? state.Light != null
            : component is Camera ? state.Camera != null
            : component is AudioListener && state.Camera?.AudioListener == true;

        // Scripts can compile, or the connection end, between creating an object
        // and sending its Components. The row of an object made in the Session
        // says all it has, so any other one here is still to be sent.
        private static void FindUnsentComponents(TeamForgeHierarchyState state, GameObject target)
        {
            var key = Key(state.SceneId, state.ObjectId);
            if (!TeamForgeConnectionService.ComponentEditsAvailable) return;
            RestoreKeptComponentEdits(key, target);
            // One a script added or removed raises no event.
            var recorded = ComponentEdits.Structure.IsRecorded(key, target);
            if (!recorded && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) return;
            if (!recorded) ComponentEdits.Structure.Record(key, target, component => IsBuiltByCreation(state, component) ||
                (state.ComponentEdits != null && Array.Exists(state.ComponentEdits,
                    shared => shared.whole && shared.type == TeamForgeComponentProperties.TypeNameOf(component))));
            if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
        }

        private static void NoticeComponentEdit(string key, bool warning, string message)
        {
            if (!ComponentEdits.Notices.Add(key)) return;
            SetStatus(message);
            if (warning) TeamForgeDiagnostics.Warning(message);
        }
    }
}
