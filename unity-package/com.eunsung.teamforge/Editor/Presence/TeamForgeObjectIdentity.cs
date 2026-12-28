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
        // is disposed: for a loop that makes no objects. A new object has an identity that Unity does
        // not know before its Scene is saved, which `isOfNew` looks for too.
        internal static GoneIdentities LookForAll(IEnumerable<string> objectIds, bool isOfNew = false)
        {
            var (names, ids) = (new List<string>(), new List<GlobalObjectId>());
            foreach (var objectId in objectIds)
            {
                if (!(TeamForgeHierarchyIdentityRegistry.SavedIdOf(objectId) is { } saved) || !GlobalObjectId.TryParse(saved, out var id) || id.identifierType == 0 ||
                    (!isOfNew && TeamForgeSavedIdentityOwners.TryFindOwner(id, saved, out _))) continue;
                names.Add(saved);
                ids.Add(id);
            }
            var before = new GoneIdentities(_gone);
            if (ids.Count < 2) return before;
            var found = new UnityEngine.Object[ids.Count];
            GlobalObjectId.GlobalObjectIdentifiersToObjectsSlow(ids.ToArray(), found);
            _gone = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < found.Length; index++) if (found[index] == null) _gone.Add(names[index]);
            return before;
        }

        internal static bool IsKnownGone(string objectId) => _gone != null && _gone.Contains(objectId);

        private static HashSet<string> _gone;

        internal readonly struct GoneIdentities : IDisposable
        {
            private readonly HashSet<string> _before;
            internal GoneIdentities(HashSet<string> before) => _before = before;
            public void Dispose() => _gone = _before;
        }

        internal static bool TryResolveSaved(GlobalObjectId globalObjectId, string objectId, out GameObject gameObject)
        {
            if (TeamForgeSavedIdentityOwners.TryFindOwner(globalObjectId, objectId, out gameObject) && gameObject.scene.isLoaded &&
                TryGetFileObjectId(gameObject, out var current) && current == objectId) return true;
            gameObject = null;
            if (IsKnownGone(objectId)) return false;
            var resolved = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalObjectId);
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
