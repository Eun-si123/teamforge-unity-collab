using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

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
            internal readonly string SceneGuid;
            internal Owner(EntityId entity, string sceneGuid) => (Entity, SceneGuid) = (entity, sceneGuid);
        }

        private static readonly Dictionary<string, Owner> ById = new Dictionary<string, Owner>(StringComparer.Ordinal);
        // Objects whose identity is another's. Known again after compiling.
        private static readonly Dictionary<EntityId, string> Borrowed = new Dictionary<EntityId, string>();

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            AssemblyReloadEvents.afterAssemblyReload += RestoreAfterReload;
        }

        // Prefab instances get new objects for the same parts whenever their
        // asset changes, and Play Mode replaces everything.
        private static bool Applies(GlobalObjectId id) => id.targetObjectId != 0UL && id.targetPrefabId == 0UL && !EditorApplication.isPlaying;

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
                if (IsStillThere(owner) || !WasSceneReadAgain(owner.SceneGuid))
                {
                    Borrowed[entity] = objectId;
                    return false;
                }
            }
            ById[objectId] = new Owner(entity, id.assetGUID.ToString());
            return true;
        }

        // The object that has this identity, if it was seen and is still there.
        internal static bool TryFindOwner(GlobalObjectId id, string objectId, out GameObject target)
        {
            target = Applies(id) && ById.TryGetValue(objectId, out var owner) && IsStillThere(owner) ? Find(owner.Entity) : null;
            return target != null;
        }

        // What is in the file now has an identity of its own.
        internal static void SceneSaved(string sceneGuid)
        {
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

        // Opening the Scene again, or leaving Play Mode, replaces all its
        // objects at once. A deletion leaves the others.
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
        }
    }
}
