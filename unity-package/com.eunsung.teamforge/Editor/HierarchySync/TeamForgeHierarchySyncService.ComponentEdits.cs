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
        // To a server that takes those of many objects together, as after a paste.
        private const int MaximumEditsAtOnce = 16;
        private const int MaximumBatchedEditsInFlight = 64;
        private const double EditIntervalSeconds = 0.05;
        private const double SameObjectIntervalSeconds = 0.1;
        private const double RetrySeconds = 0.5;
        private const double TickBudgetSeconds = 0.004;
        private const double FirstRecordBudgetSeconds = 0.05;
        private const int MinimumRecordsPerTick = 16;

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
            // Objects of which one of several alike has another place now, and what was removed from
            // them: what refers to those is looked for once after many of them.
            internal static readonly HashSet<GameObject> MovedOn = new HashSet<GameObject>();
            internal static readonly HashSet<Component> Gone = new HashSet<Component>();
            internal static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
            internal static double NextSend;
            // Objects of which a message with several Components was refused:
            // only the one that is wrong should stay unshared.
            internal static readonly HashSet<string> OneByOne = new HashSet<string>(StringComparer.Ordinal);
            // Types refused even so, with how many of them the object had. They
            // are not sent again until someone changes one.
            internal static readonly Dictionary<string, HashSet<(string Type, int Count)>> Refused =
                new Dictionary<string, HashSet<(string, int)>>(StringComparer.Ordinal);
            // From before scripts were compiled, until the first snapshot.
            internal static KeptEdits Kept;
            // As of the connection, whose first snapshot has not come yet. Until then nothing tells what an edit is.
            internal static KeptEdits AtConnection;
            // The Session these edits belong to, also while the connection is gone.
            internal static string Session = string.Empty;

            internal static void Refuse(string key, string type, int count)
            {
                if (!Refused.TryGetValue(key, out var types)) Refused[key] = types = new HashSet<(string, int)>();
                types.Add((type, count));
            }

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
                MovedOn.Clear();
                Gone.Clear();
                Notices.Clear();
                OneByOne.Clear();
                Refused.Clear();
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
            internal Dictionary<string, int> Differing;
            internal bool Alone;
        }

        // Also while the connection is gone, until this Editor joins something else.
        private static bool TracksComponentEdits => !IsPlayScene &&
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
            TeamForgeScriptClasses.Look();
            var session = TeamForgeConnectionService.ComponentEditsAvailable ? SessionOfSettings() : string.Empty;
            if (!TeamForgeConnectionService.IsSameSession(session, ComponentEdits.Session)) ComponentEdits.Clear();
            // Who or what refused these may have changed.
            ComponentEdits.Refused.Clear();
            if (ComponentEdits.Kept is { } kept && !TeamForgeConnectionService.IsSameSession(session, kept.session)) ComponentEdits.Kept = null;
            ComponentEdits.Session = session;
            ComponentEdits.AtConnection = LastShared.SceneIds.Count == 0 ? null : CaptureEdits();
        }

        // Without a connection, only a change to what this Editor saw before it
        // can be told from what teammates did meanwhile. The values of a Component
        // need no such record: those that teammates changed win when it is sent.
        private static bool CanTellStructure(GameObject target) => _wasConnected ||
            (TryFindSharedRow(target, out var state) && ComponentEdits.Structure.IsRecorded(Key(state.SceneId, state.ObjectId), target));

        private static void InitializeComponentEdits()
        {
            ObjectChangeEvents.changesPublished += NoteComponentChanges;
            Undo.postprocessModifications += NoteModifiedComponents;
            Selection.selectionChanged += ObserveSelectedComponents;
            PrefabUtility.prefabInstanceUpdated += ForgetPrefabInstance;
            EditorApplication.projectChanged += RetryWaitingComponentEdits;
            InitializeKeptEdits();
            // A stroke of a brush is one edit for Undo. Only what is known can be told from what teammates have.
            TeamForgeTilemapValues.Listen(map =>
            {
                if (TracksComponentEdits && !TeamForgeRemoteApplyScope.IsActive && ComponentEdits.Tracker.IsKnown(map)) ComponentEdits.Tracker.NoteChanged(map);
            });
        }

        // Of an object that gets or loses a Component, also a teammate's, Unity publishes only that and not
        // which values changed in the same frame.
        private static UndoPropertyModification[] NoteModifiedComponents(UndoPropertyModification[] modifications)
        {
            if (!TracksComponentEdits || TeamForgeRemoteApplyScope.IsActive) return modifications;
            Component last = null;
            foreach (var modification in modifications)
            {
                if (!(modification.currentValue?.target is Component component) || component == null || component == last) continue;
                last = component;
                ComponentEdits.Tracker.NoteChanged(component);
            }
            return modifications;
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
                        if (ObjectOf(change) is Component component) ComponentEdits.Tracker.NoteChanged(component);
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
                        // Undo of a deletion that nobody was told of: a value refers to it again, and that is no change of its Component.
                        ComponentEdits.Tracker.RetryLocalValues();
                        break;
                }
            }
        }

#if UNITY_6000_6_OR_NEWER
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectOrComponentPropertiesEventArgs change) => Resources.EntityIdToObject(change.entityId);
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectStructureEventArgs change) => Resources.EntityIdToObject(change.entityId);
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectStructureHierarchyEventArgs change) => Resources.EntityIdToObject(change.entityId);
#else
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectOrComponentPropertiesEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectStructureEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
        internal static UnityEngine.Object ObjectOf(ChangeGameObjectStructureHierarchyEventArgs change) => EditorUtility.InstanceIDToObject(change.instanceId);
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
                if (component != null)
                {
                    ComponentEdits.Tracker.Forget(component);
                    if (TeamForgeTilemapValues.Is(component)) ComponentEdits.ToObserve.Enqueue(component.gameObject);
                }
            // Every Editor's copy of the asset has what this one gained or lost.
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(instance);
            if (PrefabUtility.GetRemovedComponents(instance).Count == 0)
                foreach (var transform in instance.GetComponentsInChildren<Transform>(true))
                    // An object that was only put in there has nothing from the asset.
                    if (PrefabUtility.GetOutermostPrefabInstanceRoot(transform.gameObject) == root &&
                        TryFindSharedRow(transform.gameObject, out var state) && Key(state.SceneId, state.ObjectId) is var key &&
                        ComponentEdits.Structure.IsRecorded(key, transform.gameObject))
                        ComponentEdits.Structure.Record(key, transform.gameObject, component =>
                            ComponentEdits.Structure.Contains(key, component) || !PrefabUtility.IsAddedComponentOverride(component));
            ObserveSelectedComponents();
        }

        // True for a Component whose values are in the row's own field, and
        // for Colliders of Collider collaboration, which gives each its own
        // identity: those of a shared primitive, and Box, Sphere and Capsule
        // Colliders saved in the one Scene that a Session can have it for. Every
        // Editor can tell this alone.
        internal static bool IsSharedApart(GameObject target, Type type)
        {
            var isCollider = typeof(Collider).IsAssignableFrom(type);
            var hasField = type == typeof(Light) || type == typeof(Camera) || type == typeof(Rigidbody) || type == typeof(AudioSource);
            if ((!isCollider && !hasField) || !TryFindSharedRow(target, out var row)) return false;
            if (hasField)
                return (type == typeof(Light) ? row.Light : type == typeof(Camera) ? row.Camera : type == typeof(Rigidbody) ? row.Rigidbody : (object)row.AudioSource) != null;
            if (!string.IsNullOrEmpty(row.PrimitiveTemplate)) return true;
            return TeamForgeConnectionService.ComponentPropertySyncAvailable && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) &&
                TeamForgeConnectionService.RequiredComponentSceneId == row.SceneId &&
                (type == typeof(BoxCollider) || type == typeof(SphereCollider) || type == typeof(CapsuleCollider));
        }

        // A row that has Materials of its own keeps them out of the Renderer's values.
        private static bool SharesMaterialsApart(Component component) => component is Renderer && TeamForgeConnectionService.RendererMaterialsAvailable &&
            TryFindSharedRow(component.gameObject, out var state) && ExpectedValues(MaterialsType, state, component.gameObject) != null;

        private static string SharedIdOf(GameObject target) => TryFindSharedRow(target, out var state) ? state.ObjectId : null;

        private static GameObject SharedObject(string objectId) =>
            TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) && TryFindSharedRow(target, out _) ? target : null;

        internal static GameObject FindShared(string sceneId, string objectId) =>
            LocalObjectByKey.TryGetValue(Key(sceneId, objectId), out var target) ? target : null;

        // The row of an object that is shared and open here. Read only.
        internal static bool TryFindSharedRow(GameObject target, out TeamForgeHierarchyState state)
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
            if (!TracksComponentEdits || TeamForgeAnimationPreview.IsOn) return;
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
            if (ComponentEdits.MovedOn.Count != 0) NoteReferencesToMoved();
            SendComponentEdits(now);
            RecordQueuedComponents(0, end);
        }

        private static void NoteReferencesToMoved()
        {
            // More of them are on their way.
            foreach (var sent in ComponentEdits.InFlight.Values) if (sent.Before != null) return;
            NoteReferencesTo(ComponentEdits.MovedOn, ComponentEdits.Gone);
            ComponentEdits.MovedOn.Clear();
            ComponentEdits.Gone.Clear();
        }

        private static void RecordQueuedComponents(int minimum, double end)
        {
            while (ComponentEdits.ToRecord.Count != 0 && (minimum-- > 0 || EditorApplication.timeSinceStartup < end))
            {
                var key = ComponentEdits.ToRecord.Dequeue();
                // The one that is painted is not always the one that is selected.
                if (LocalObjectByKey.TryGetValue(key, out var target) && target != null && TeamForgeTilemapValues.On(target) is { } map)
                    ComponentEdits.Tracker.Observe(map);
                if (target != null &&
                    !ComponentEdits.StructureChanged.Contains(target) && !ComponentEdits.Structure.IsRecorded(key, target))
                    ComponentEdits.Structure.Record(key, target);
            }
        }

        private static void RecordAllComponents()
        {
            ComponentEdits.ToRecord.Clear();
            RecordComponents(LocalObjectByKey.Keys);
        }

        private static void RecordComponents(IEnumerable<string> keys)
        {
            if (!TracksComponentEdits) return;
            foreach (var key in keys) ComponentEdits.ToRecord.Enqueue(key);
            // Most Scenes at once, and the rest little by little.
            RecordQueuedComponents(0, EditorApplication.timeSinceStartup + FirstRecordBudgetSeconds);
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
            var (atOnce, inFlight) = TeamForgeConnectionService.HierarchyBatchesAvailable
                ? (MaximumEditsAtOnce, MaximumBatchedEditsInFlight) : (1, MaximumEditsInFlight);
            if ((ComponentEdits.Tracker.Changed.Count == 0 && ComponentEdits.StructureChanged.Count == 0) || now < ComponentEdits.NextSend ||
                ComponentEdits.InFlight.Count >= inFlight) return;
            using (TeamForgeConnectionService.BatchRealtime()) SendComponentEdits(now, atOnce, inFlight);
        }

        private static void SendComponentEdits(double now, int atOnce, int inFlight)
        {
            var end = EditorApplication.timeSinceStartup + TickBudgetSeconds;
            var targets = new List<GameObject>();
            foreach (var target in ComponentEdits.StructureChanged) targets.Add(TeamForgeComponentEditTracker.Living(target) ?? target);
            foreach (var component in new List<Component>(ComponentEdits.Tracker.Changed))
                if (TeamForgeComponentEditTracker.Living(component) is { } living) targets.Add(living.gameObject);
                else ComponentEdits.Tracker.ForgetChange(component);
            var seen = new HashSet<GameObject>();
            foreach (var target in targets)
            {
                if (target is null || !seen.Add(target)) continue;
                if (target == null || !TryFindSharedRow(target, out var state))
                {
                    // Its Scene was opened a moment ago, and is still to be compared with the Session.
                    if (target != null && TryGetSceneId(target.scene, out var sceneId) && TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var objectId) &&
                        Authoritative.Contains(sceneId, objectId)) continue;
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
                    NoticeComponentEdit("lock:" + key + held.ownerConnectionId, $"Your change to '{state.Name}' is shared when {held.ownerDisplayName} is done with it.");
                    continue;
                }
                if (SendComponentEditsOf(target, state, key, now) && (--atOnce == 0 || ComponentEdits.InFlight.Count >= inFlight)) return;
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
            if (types.Count != 0 && ComponentEdits.Refused.TryGetValue(key, out var refused))
                types.RemoveWhere(type => Array.FindAll(components, component => TeamForgeComponentProperties.TypeNameOf(component) == type) is var all &&
                    refused.Contains((type, all.Length)) && !Array.Exists(all, ComponentEdits.Tracker.IsChanged));
            var more = alone && types.Count > 1;
            if (more)
            {
                foreach (var type in types)
                {
                    types = new HashSet<string> { type };
                    break;
                }
                ComponentEdits.StructureChanged.Add(target);
            }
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
                TeamForgeComponentProperties.Place(component, out var index, out _);
                var label = $"{component.GetType().Name} on '{state.Name}'";
                var korean = $"'{state.Name}'의 {component.GetType().Name}";
                if (!whole && Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), shared => shared.whole && shared.type == type) is { } known &&
                    Array.FindAll(components, other => TeamForgeComponentProperties.TypeNameOf(other) == type).Length != known.count)
                {
                    ComponentEdits.Tracker.ForgetChange(component);
                    NoticeComponentEdit("count:" + type, $"Your change to {label} is not shared: this object has another number of them for the others.",
                        $"{korean}에서 바꾼 것은 공유되지 않습니다. 팀원에게는 이 Component의 개수가 다릅니다.", DifferenceOf(key, type, index));
                    continue;
                }
                var edit = ComponentEdits.Tracker.Take(component, out var local, out var large, whole,
                    Array.Find(state.ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), shared => shared.type == type && shared.index == index));
                var difference = DifferenceOf(key, type, index);
                // Whatever kept this one here is no longer so.
                if (!large && local == null && !ComponentEdits.Tracker.HasLocalDifference(component)) TeamForgeDifferences.Remove(difference);
                if (large)
                {
                    if (whole) tooLarge.Add(type);
                    NoticeComponentEdit("size:" + component.GetType(), $"{label} has too many values to share. Your changes to it stay in this Scene.",
                        $"{korean}: 값이 너무 많아 바꾼 것을 공유할 수 없습니다.", difference);
                }
                if (local != null)
                    NoticeComponentEdit("local:" + component.GetType() + local,
                        $"'{local}' of {label} is not shared: it refers to something only your Scene has, or is a kind of value TeamForge cannot send.",
                        $"{korean}의 '{local}' 값은 공유되지 않습니다. 내 Scene에만 있는 것을 가리키거나 TeamForge가 보낼 수 없는 값입니다.", difference);
                if (edit != null) edits.Add(edit);
            }
            foreach (var type in tooLarge)
                ComponentEdits.Refuse(key, type, Array.FindAll(components, component => TeamForgeComponentProperties.TypeNameOf(component) == type).Length);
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
            var sent = new SentComponentEdits { Key = key, Target = target, Edits = edits, Alone = alone };
            if (types.Count != 0)
            {
                sent.Differing = ComponentEdits.Structure.TakeDiffering(key, types);
                sent.Before = ComponentEdits.Structure.Accept(key, target, types);
            }
            if (alone && !more && !Array.Exists(components, ComponentEdits.Tracker.IsChanged)) ComponentEdits.OneByOne.Remove(key);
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
            UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG edit sent " + target.name + " " + state.ObjectId + " " + string.Join("; ", Array.ConvertAll(message.componentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), one => one.type.Split(',')[0] + (one.whole ? " whole" : "") + " x" + one.count + " " + string.Join(",", Array.ConvertAll(Array.FindAll(one.values ?? Array.Empty<TeamForgeComponentValueDto>(), value => !one.whole || value.path == "title" || value.path == "m_CullingMask" || value.path.StartsWith("<Health>")), value => value.path + "=" + (value.value != null && value.value.Length > 20 ? value.value.Substring(0, 20) : value.value))))));
            // Someone paints on: a large Tilemap takes a while to read, and that must not be all this Editor does.
            ComponentEdits.NotBefore[key] = now + Math.Max(SameObjectIntervalSeconds, 5 * (EditorApplication.timeSinceStartup - now));
            ComponentEdits.NextSend = now + EditIntervalSeconds;
            return true;
        }

        private static void PutBackComponentEdits(SentComponentEdits sent)
        {
            foreach (var edit in sent.Edits) ComponentEdits.Tracker.PutBack(edit);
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
                foreach (var component in target.GetComponents<Component>())
                {
                    // Its script is not in this Project.
                    if (component == null) continue;
                    // Whatever teammates knew of it was of the object it was before.
                    ComponentEdits.Tracker.ForgetAll(component);
                    ComponentEdits.Tracker.NoteChanged(component);
                }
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
            RestoreKeptEdits(key, target);
            // One a script added or removed raises no event.
            var recorded = ComponentEdits.Structure.IsRecorded(key, target);
            if (!recorded && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId)) return;
            if (!recorded) RecordAsInRow(key, state, target);
            if (ComponentEdits.Structure.ChangedTypes(key, target).Count != 0) ComponentEdits.StructureChanged.Add(target);
        }

        private static void RecordAsInRow(string key, TeamForgeHierarchyState state, GameObject target) =>
            ComponentEdits.Structure.Record(key, target, component => IsBuiltByCreation(state, component) || HasWhole(state, component));

        private static bool HasWhole(TeamForgeHierarchyState state, Component component) => state.ComponentEdits != null &&
            Array.Exists(state.ComponentEdits, shared => shared.whole && shared.type == TeamForgeComponentProperties.TypeNameOf(component));

        private static string DifferenceOf(string key, string type, int index = 0) => "component " + key + " " + type + (index == 0 ? string.Empty : " " + index);

        // Said once for each kind, and listed for each object where teammates have something else.
        private static void NoticeComponentEdit(string key, string message, string korean = null, string difference = null)
        {
            if (difference != null) TeamForgeDifferences.Add(difference, message, korean);
            if (!ComponentEdits.Notices.Add(key)) return;
            SetStatus(message);
            if (difference != null) TeamForgeDiagnostics.Warning(TeamForgeEditorLanguage.UseKorean() ? korean : message);
        }
    }
}
