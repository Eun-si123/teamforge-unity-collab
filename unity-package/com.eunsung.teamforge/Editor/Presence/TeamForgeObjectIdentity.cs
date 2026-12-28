using System;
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

        internal static bool TryResolveSaved(GlobalObjectId globalObjectId, string objectId, out GameObject gameObject)
        {
            if (TeamForgeSavedIdentityOwners.TryFindOwner(globalObjectId, objectId, out gameObject) && gameObject.scene.isLoaded &&
                TryGetFileObjectId(gameObject, out var current) && current == objectId) return true;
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
