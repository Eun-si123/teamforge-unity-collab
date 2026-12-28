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
        // Objects whose identity is another's. Known again after compiling.
        private static readonly Dictionary<EntityId, string> Borrowed = new Dictionary<EntityId, string>();
        // Those that another object has in the saved file by now, while the Session still
        // knows the one before by it: its deletion waits for a teammate.
        private static readonly HashSet<string> Reused = new HashSet<string>(StringComparer.Ordinal);

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            AssemblyReloadEvents.afterAssemblyReload += RestoreAfterReload;
            EditorSceneManager.sceneClosing += (scene, _) => SceneRead(scene);
            EditorSceneManager.sceneOpened += (scene, _) => SceneRead(scene);
            EditorApplication.playModeStateChanged += state =>
            {
                if (state != PlayModeStateChange.ExitingEditMode) return;
                ById.Clear();
                Borrowed.Clear();
            };
        }

        // Prefab instances get new objects for the same parts whenever their
        // asset changes, and Play Mode replaces everything.
        private static bool Applies(GlobalObjectId id) => id.targetObjectId != 0UL && id.targetPrefabId == 0UL &&
            !EditorApplication.isPlayingOrWillChangePlaymode;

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
                if (IsStillThere(owner) || (owner.Scene == target.scene && !WasSceneReadAgain(owner.SceneGuid)))
                {
                    Borrowed[entity] = objectId;
                    return false;
                }
            }
            ById[objectId] = new Owner(target, id.assetGUID.ToString());
            return true;
        }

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
                if (ById.TryGetValue(id.ToString(), out var owner) && owner.Entity != target.GetEntityId() && isShared(id.ToString())) Reused.Add(id.ToString());
        }

        // Each has its identity from the file now, and no new object gets it before the next look.
        internal static void SceneSaved(Scene scene)
        {
            SceneRead(scene);
            foreach (var (target, id) in IdsIn(scene)) ById[id.ToString()] = new Owner(target, id.assetGUID.ToString());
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

        private static bool IsStillThere(Owner owner)
        {
            var target = Find(owner.Entity);
            return target != null && target.scene.isLoaded && AssetDatabase.AssetPathToGUID(target.scene.path) == owner.SceneGuid;
        }

        // Reverting a Scene replaces all its objects at once. A deletion leaves
        // the others.
        private static bool WasSceneReadAgain(string sceneGuid)
        {
            foreach (var owner in ById.Values)
                if (owner.SceneGuid == sceneGuid && IsStillThere(owner)) return false;
            ForgetScene(sceneGuid);
            return true;
        }

        private static void ForgetScene(string sceneGuid)
        {
            foreach (var objectId in new List<string>(ById.Keys))
                if (ById[objectId].SceneGuid == sceneGuid) ById.Remove(objectId);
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
