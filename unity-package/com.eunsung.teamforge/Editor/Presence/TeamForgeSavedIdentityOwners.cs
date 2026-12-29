using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // An object that is not saved yet already has the identity its Scene file
    // would give it. Unity can choose the one of an object that was just
    // deleted, and an object dragged to another Scene brings along one that an
    // object there can have as well. Neither is that other object, so its
    // identity stays with the one seen first, until the Scene is saved or read
    // again (#1143).
    internal static class TeamForgeSavedIdentityOwners
    {
        private readonly struct Owner
        {
            internal readonly EntityId Entity;
            internal readonly Scene Scene;
            internal readonly string SceneGuid;
            internal Owner(GameObject target, string sceneGuid) => (Entity, Scene, SceneGuid) = (target.GetEntityId(), target.scene, sceneGuid);
        }

        private static readonly Dictionary<string, Owner> ById = new Dictionary<string, Owner>(StringComparer.Ordinal);
        private static readonly Dictionary<EntityId, string> IdOf = new Dictionary<EntityId, string>();
        // Objects whose identity is another's. Known again after compiling.
        private static readonly Dictionary<EntityId, string> Borrowed = new Dictionary<EntityId, string>();
        // Those that another object has in the saved file by now, while the Session still
        // knows the one before by it: its deletion waits for a teammate.
        private static readonly HashSet<string> Reused = new HashSet<string>(StringComparer.Ordinal);

        // Owners that a user deleted, so that what has their identity now was made after them.
        private static readonly HashSet<EntityId> Deleted = new HashSet<EntityId>();

        private static bool _isInitialized;
        private static bool _isLeavingEditMode;

        // Whoever asks for identities at such a moment calls this first, so that they are known by then.
        [InitializeOnLoadMethod]
        internal static void Initialize()
        {
            if (_isInitialized) return;
            _isInitialized = true;
            AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            AssemblyReloadEvents.afterAssemblyReload += RestoreAfterReload;
            ObjectChangeEvents.changesPublished += NoteDeleted;
            EditorSceneManager.sceneClosing += (scene, _) => SceneRead(scene);
            EditorSceneManager.sceneOpened += (scene, _) => SceneSaved(scene);
            // What is there now was there before anything that is dragged in later.
            EditorApplication.delayCall += () =>
            {
                for (var index = 0; index < SceneManager.sceneCount; index++)
                    if (SceneManager.GetSceneAt(index) is { isLoaded: true } scene)
                        foreach (var (target, id) in IdsIn(scene)) Owns(target, id, id.ToString());
            };
        }

        // Play Mode replaces everything.
        internal static void LeaveEditMode(Action withIdentities)
        {
            _isLeavingEditMode = true;
            try { withIdentities(); }
            finally { _isLeavingEditMode = false; }
            ById.Clear();
            IdOf.Clear();
            Borrowed.Clear();
            Deleted.Clear();
        }

        // Unity tells only of the topmost one, but all of the Scene that are gone by now went with
        // it or before it: one that was known to the end was there since the Scene was read.
        private static void NoteDeleted(ref ObjectChangeEventStream stream)
        {
            HashSet<string> scenes = null;
            for (var index = 0; index < stream.length; index++)
            {
                if (stream.GetEventType(index) != ObjectChangeKind.DestroyGameObjectHierarchy) continue;
                stream.GetDestroyGameObjectHierarchyEvent(index, out var deletion);
#if UNITY_6000_6_OR_NEWER
                EntityId entity = deletion.entityId;
#else
                EntityId entity = deletion.instanceId;
#endif
                if (IdOf.TryGetValue(entity, out var objectId) && ById.TryGetValue(objectId, out var owner))
                    (scenes ??= new HashSet<string>(StringComparer.Ordinal)).Add(owner.SceneGuid);
            }
            if (scenes == null) return;
            foreach (var owner in ById.Values)
                if (scenes.Contains(owner.SceneGuid) && Find(owner.Entity) == null) Deleted.Add(owner.Entity);
        }

        private static bool Applies(GlobalObjectId id) => id.targetObjectId != 0UL && (_isLeavingEditMode || !EditorApplication.isPlayingOrWillChangePlaymode);

        // Prefab instances get new objects for the same parts whenever their
        // asset changes. Only another instance is another object then.
        private static bool IsAnother(GameObject owner, GameObject target, GlobalObjectId id) => owner != target &&
            (id.targetPrefabId == 0UL || (owner != null && PrefabUtility.GetOutermostPrefabInstanceRoot(owner) is var root && root != null &&
                root != PrefabUtility.GetOutermostPrefabInstanceRoot(target)));

        internal static bool Owns(GameObject target, GlobalObjectId id, string objectId)
        {
            if (!Applies(id)) return true;
            var entity = target.GetEntityId();
            if (Borrowed.TryGetValue(entity, out var borrowed))
            {
                if (borrowed == objectId) return false;
                Borrowed.Remove(entity);
            }
            if (ById.TryGetValue(objectId, out var owner))
            {
                if (owner.Entity == entity) return true;
                if (IsStillThere(owner) ? IsAnother(Find(owner.Entity), target, id)
                    : id.targetPrefabId == 0UL && owner.Scene == target.scene &&
                        ((target.scene.isDirty && Deleted.Contains(owner.Entity)) || !WasSceneReadAgain(owner.SceneGuid)))
                {
                    Borrowed[entity] = objectId;
                    return false;
                }
            }
            SetOwner(objectId, new Owner(target, id.assetGUID.ToString()));
            return true;
        }

        private static void SetOwner(string objectId, Owner owner)
        {
            Remove(objectId);
            ById[objectId] = owner;
            IdOf[owner.Entity] = objectId;
        }

        private static void Remove(string objectId)
        {
            if (!ById.TryGetValue(objectId, out var owner)) return;
            ById.Remove(objectId);
            Deleted.Remove(owner.Entity);
            if (IdOf.TryGetValue(owner.Entity, out var current) && current == objectId) IdOf.Remove(owner.Entity);
        }

        // Where two in a Scene have the same one, Unity can already give the first another
        // before the Scene is saved. In the file, and for teammates, it is still what it was.
        internal static bool IsKept(GameObject target, GlobalObjectId id, string candidate, out string kept) =>
            IdOf.TryGetValue(target.GetEntityId(), out kept) && kept != candidate && Applies(id) && IsRenumbered(kept, id) && !IsReused(kept) &&
            ById.TryGetValue(kept, out var owner) && owner.SceneGuid == id.assetGUID.ToString() && IsStillThere(owner);

        // After compiling or Play Mode, for one that had this identity before.
        internal static void Rebind(GameObject target, string objectId)
        {
            var id = GlobalObjectId.GetGlobalObjectIdSlow(target);
            if (Applies(id) && id.ToString() != objectId && GlobalObjectId.TryParse(objectId, out var before) &&
                before.assetGUID.Equals(id.assetGUID) && IsRenumbered(objectId, id)) SetOwner(objectId, new Owner(target, id.assetGUID.ToString()));
        }

        // One that was unpacked, or placed from another Prefab, has another identity indeed.
        private static bool IsRenumbered(string kept, GlobalObjectId id) => GlobalObjectId.TryParse(kept, out var before) &&
            (id.targetPrefabId == 0UL ? before.targetPrefabId == 0UL : before.targetPrefabId != 0UL && before.targetObjectId == id.targetObjectId);

        // The object that has this identity, if it was seen and is still there.
        internal static bool TryFindOwner(GlobalObjectId id, string objectId, out GameObject target)
        {
            target = Applies(id) && ById.TryGetValue(objectId, out var owner) && IsStillThere(owner) ? Find(owner.Entity) : null;
            return target != null;
        }

        internal static string Diag(string objectId, string name)
        {
            GlobalObjectId.TryParse(objectId, out var id);
            var resolved = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            var text = "DIAG owner " + (ById.TryGetValue(objectId, out var owner) ? Find(owner.Entity)?.name + " " + owner.Entity + " there " + IsStillThere(owner) : "none") + " Unity finds " + (resolved == null ? "nothing" : resolved.name + " " + resolved.GetEntityId());
            for (var index = 0; index < UnityEngine.SceneManagement.SceneManager.sceneCount; index++)
                foreach (var root in UnityEngine.SceneManagement.SceneManager.GetSceneAt(index).GetRootGameObjects())
                    foreach (var item in root.GetComponentsInChildren<Transform>(true))
                    {
                        var own = GlobalObjectId.GetGlobalObjectIdSlow(item.gameObject).ToString();
                        if (own == objectId || item.name == name) text += "\n  DIAG is " + item.name + " " + item.gameObject.GetEntityId() + " in " + item.gameObject.scene.name + " id " + own + " borrowed " + (Borrowed.TryGetValue(item.gameObject.GetEntityId(), out var other) ? other : "no") + " known " + (TeamForgeHierarchyIdentityRegistry.TryGetKnownId(item.gameObject, out var known) ? known : "none");
                    }
            return text;
        }

        internal static bool IsReused(string objectId) => Reused.Count != 0 && Reused.Contains(objectId);
        internal static void NoteReused(string objectId) => Reused.Add(objectId);
        internal static void ForgetReused() => Reused.Clear();

        // Right after it was saved. `isShared` is whether the Session has an object by that identity.
        internal static void NoteReused(Scene scene, Func<string, bool> isShared)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || WasSceneReadAgain(AssetDatabase.AssetPathToGUID(scene.path))) return;
            foreach (var (target, id) in IdsIn(scene))
                if (ById.TryGetValue(id.ToString(), out var owner) && IsAnother(Find(owner.Entity), target, id) && isShared(id.ToString())) Reused.Add(id.ToString());
        }

        // Each has its identity from the file now, and no new object gets it before the next look.
        internal static void SceneSaved(Scene scene)
        {
            SceneRead(scene);
            foreach (var (target, id) in IdsIn(scene)) SetOwner(id.ToString(), new Owner(target, id.assetGUID.ToString()));
        }

        private static List<(GameObject Target, GlobalObjectId Id)> IdsIn(Scene scene)
        {
            var targets = new List<GameObject>();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var item in root.GetComponentsInChildren<Transform>(true)) targets.Add(item.gameObject);
            var ids = new GlobalObjectId[targets.Count];
            GlobalObjectId.GetGlobalObjectIdsSlow(targets.ToArray(), ids);
            var found = new List<(GameObject, GlobalObjectId)>();
            for (var index = 0; index < ids.Length; index++)
                if (Applies(ids[index])) found.Add((targets[index], ids[index]));
            return found;
        }

        // What is in the file has an identity of its own: after saving it, and
        // after reading it, which makes other objects.
        internal static void SceneRead(Scene scene)
        {
            var sceneGuid = AssetDatabase.AssetPathToGUID(scene.path);
            ForgetScene(sceneGuid);
            foreach (var entity in new List<EntityId>(Borrowed.Keys))
                if (GlobalObjectId.TryParse(Borrowed[entity], out var id) && id.assetGUID.ToString() == sceneGuid) Borrowed.Remove(entity);
        }

        private static GameObject Find(EntityId entity) => Resources.EntityIdToObject(entity) as GameObject;

        private static bool IsStillThere(Owner owner) => IsIn(owner.SceneGuid, Find(owner.Entity));

        private static bool IsIn(string sceneGuid, GameObject target) =>
            target != null && target.scene.isLoaded && AssetDatabase.AssetPathToGUID(target.scene.path) == sceneGuid;

        // Reverting a Scene replaces all its objects at once. A deletion leaves
        // the others, or what was made after everything was deleted.
        private static bool WasSceneReadAgain(string sceneGuid)
        {
            foreach (var owner in ById.Values)
                if (owner.SceneGuid == sceneGuid && IsStillThere(owner)) return false;
            foreach (var entity in Borrowed.Keys)
                if (IsIn(sceneGuid, Find(entity))) return false;
            ForgetScene(sceneGuid);
            return true;
        }

        private static void ForgetScene(string sceneGuid)
        {
            foreach (var objectId in new List<string>(ById.Keys))
                if (ById[objectId].SceneGuid == sceneGuid) Remove(objectId);
        }

        private static void KeepForReload()
        {
            var kept = TeamForgeKeptObjects.instance;
            kept.Borrowers.Clear();
            kept.BorrowedIds.Clear();
            kept.ReusedIds = new List<string>(Reused);
            foreach (var pair in Borrowed)
            {
                var target = Find(pair.Key);
                if (target == null) continue;
                kept.Borrowers.Add(target);
                kept.BorrowedIds.Add(pair.Value);
            }
        }

        private static void RestoreAfterReload()
        {
            var kept = TeamForgeKeptObjects.instance;
            for (var index = 0; index < kept.Borrowers.Count && index < kept.BorrowedIds.Count; index++)
                if (kept.Borrowers[index] != null) Borrowed[kept.Borrowers[index].GetEntityId()] = kept.BorrowedIds[index];
            kept.Borrowers.Clear();
            kept.BorrowedIds.Clear();
            Reused.UnionWith(kept.ReusedIds);
        }
    }
}
