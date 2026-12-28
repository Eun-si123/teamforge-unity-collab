using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    public static class TeamForgeObjectIdentity
    {
        private const string NullGlobalObjectId = "GlobalObjectId_V1-0-00000000000000000000000000000000-0-0";

        // The one of its Scene file, and none where the Session still knows another object by it.
        public static bool TryGetGlobalObjectId(GameObject target, out string objectId)
        {
            if (TryGetFileObjectId(target, out objectId) && !TeamForgeSavedIdentityOwners.IsReused(objectId)) return true;
            objectId = string.Empty;
            return false;
        }

        internal static bool TryGetFileObjectId(GameObject target, out string objectId)
        {
            objectId = string.Empty;
            if (target == null || !target.scene.IsValid() || !target.scene.isLoaded)
            {
                return false;
            }

            var globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(target);
            var candidate = globalObjectId.ToString();
            if (TeamForgeSavedIdentityOwners.IsKept(target, globalObjectId, candidate, out objectId)) return true;
            objectId = string.Empty;
            if (globalObjectId.identifierType == 0 || candidate == NullGlobalObjectId ||
                !TeamForgeSavedIdentityOwners.Owns(target, globalObjectId, candidate))
            {
                return false;
            }

            objectId = candidate;
            return true;
        }

        public static bool TryGetCollaborativeObjectId(GameObject target, out string objectId)
        {
            return TryGetCanonicalObjectId(target, null, out objectId);
        }

        internal static bool TryGetCanonicalObjectId(
            GameObject target,
            Func<string, bool> acceptsLogicalId,
            out string objectId)
        {
            if (TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out var logicalId))
            {
                if (acceptsLogicalId == null || acceptsLogicalId(logicalId))
                {
                    objectId = logicalId;
                    return true;
                }

                // The current authority already chose a logical identity for this live
                // object. Falling back to its saved Global ID would split Hierarchy from
                // Transform/Lock under two exact server keys, so reject instead.
                objectId = string.Empty;
                return false;
            }
            return TryGetGlobalObjectId(target, out objectId);
        }

        public static bool TryResolveGameObject(string objectId, out GameObject gameObject)
        {
            gameObject = null;
            if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId))
            {
                return TeamForgeHierarchyIdentityRegistry.TryResolve(objectId, out gameObject);
            }
            if (string.IsNullOrWhiteSpace(objectId) || TeamForgeSavedIdentityOwners.IsReused(objectId) ||
                !GlobalObjectId.TryParse(objectId, out var globalObjectId) ||
                globalObjectId.identifierType == 0)
            {
                return false;
            }

            return TryResolveSaved(globalObjectId, objectId, out gameObject);
        }

        // For each identity that no object has, Unity looks through everything that is open. For all
        // deleted objects of a Session that takes long, so this looks for them once. It holds until it
        // is disposed: for a loop that makes no objects. With `isOfNew` it looks for objects too that
        // were not asked for before.
        internal static LookedFor LookForAll(IEnumerable<string> objectIds, bool isOfNew = false)
        {
            var (names, ids) = (new List<string>(), new List<GlobalObjectId>());
            foreach (var objectId in objectIds)
            {
                if (!(TeamForgeHierarchyIdentityRegistry.SavedIdOf(objectId) is { } saved) || !GlobalObjectId.TryParse(saved, out var id) || id.identifierType == 0 ||
                    (!isOfNew && TeamForgeSavedIdentityOwners.TryFindOwner(id, saved, out _))) continue;
                names.Add(saved);
                ids.Add(id);
            }
            var before = new LookedFor(_found);
            if (ids.Count < 2) return before;
            var found = new UnityEngine.Object[ids.Count];
            GlobalObjectId.GlobalObjectIdentifiersToObjectsSlow(ids.ToArray(), found);
            _found = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
            for (var index = 0; index < found.Length; index++) _found[names[index]] = found[index];
            return before;
        }

        // The object or the Component that has this identity.
        internal static UnityEngine.Object Find(GlobalObjectId id, string objectId) =>
            _found != null && _found.TryGetValue(objectId, out var found) ? found : GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);

        private static Dictionary<string, UnityEngine.Object> _found;

        internal readonly struct LookedFor : IDisposable
        {
            private readonly Dictionary<string, UnityEngine.Object> _before;
            internal LookedFor(Dictionary<string, UnityEngine.Object> before) => _before = before;
            public void Dispose() => _found = _before;
        }

        internal static bool TryResolveSaved(GlobalObjectId globalObjectId, string objectId, out GameObject gameObject)
        {
            if (TeamForgeSavedIdentityOwners.TryFindOwner(globalObjectId, objectId, out gameObject) && gameObject.scene.isLoaded &&
                TryGetFileObjectId(gameObject, out var current) && current == objectId) return true;
            gameObject = null;
            var resolved = Find(globalObjectId, objectId);
            gameObject = resolved as GameObject;
            if (gameObject == null && resolved is Component component)
            {
                gameObject = component.gameObject;
            }

            if (gameObject != null && gameObject.scene.IsValid() && gameObject.scene.isLoaded &&
                TeamForgeSavedIdentityOwners.Owns(gameObject, globalObjectId, objectId)) return true;
            gameObject = null;
            return false;
        }
    }
}
