using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // New objects that the Session has no room for stay in this Scene, and all
    // else goes on being shared.
    public static partial class TeamForgeHierarchySyncService
    {
        private static class NoRoom
        {
            internal const string Difference = "no room for objects";
            // By how many there were in the Session then. An instance that is too
            // large for one message stays until someone unpacks it.
            internal static readonly Dictionary<GameObject, int> Objects = new Dictionary<GameObject, int>();
            internal static readonly HashSet<GameObject> TooLarge = new HashSet<GameObject>();

            internal static void Clear()
            {
                Objects.Clear();
                TooLarge.Clear();
                TeamForgeDifferences.Remove(Difference);
            }
        }

        private static bool HasNoRoom(GameObject target)
        {
            if (target == null) return false;
            if (NoRoom.TooLarge.Contains(target) && PrefabUtility.IsOutermostPrefabInstanceRoot(target)) return true;
            if (!NoRoom.Objects.TryGetValue(target, out var count)) return false;
            if (Authoritative.Count >= count) return true;
            NoRoom.Objects.Remove(target);
            if (NoRoom.Objects.Count == 0) TeamForgeDifferences.Remove(NoRoom.Difference);
            return false;
        }

        // Whether that is all there is to the refusal.
        private static bool StaysForLackOfRoom(TeamForgePendingHierarchyOperation refused, string reason)
        {
            if (_recoveryBlocked || refused.Kind != "create_object" || refused.AuthorityBeforeLocalMutation ||
                !TeamForgeObjectIdentity.TryResolveGameObject(refused.ObjectId, out var target) || target == null) return false;
            if (reason == "missing_parent")
            {
                // It was sent together with the object that it is in.
                if (target.transform.parent == null || !HasNoRoom(target.transform.parent.gameObject)) return false;
            }
            else if (reason == "hierarchy_object_limit" || reason == "hierarchy_snapshot_size_limit")
            {
                NoRoom.Objects[target] = Authoritative.Count;
                TeamForgeDifferences.Add(NoRoom.Difference,
                    $"New objects such as '{target.name}' are NOT shared: this Session holds as many objects as it can ({Authoritative.Count}). " +
                    "They stay in your Scene. When objects are deleted that nobody needs, they are shared.",
                    $"'{target.name}' 같은 새 오브젝트가 공유되지 않습니다. 이 Session에 담을 수 있는 오브젝트가 가득 찼습니다({Authoritative.Count}개). " +
                    "내 Scene에는 그대로 있습니다. 필요 없는 오브젝트를 지우면 그때 공유됩니다.");
            }
            else return false;
            SetStatus($"'{target.name}' stays local: the Session has no room for more objects.");
            _scanScheduled = true;
            RaiseChanged();
            return true;
        }

        private static void NoteTooLarge(string objectId)
        {
            if (!TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null || !NoRoom.TooLarge.Add(target)) return;
            TeamForgeDifferences.Warn("too large " + objectId,
                $"'{target.name}' is NOT shared: a Prefab instance with this many objects does not fit in one message. " +
                "It stays in your Scene. Unpack it to share its objects one by one, or place smaller Prefabs.",
                $"'{target.name}'은(는) 공유되지 않습니다. 안에 오브젝트가 너무 많은 Prefab이라 한 번에 보낼 수 없습니다. " +
                "내 Scene에는 그대로 있습니다. Unpack하면 오브젝트가 하나씩 공유되고, 더 작은 Prefab으로 나눠도 됩니다.");
            _scanScheduled = true;
        }

        private static void NoteSceneNotShared(string sceneId, int objects, string reason)
        {
            var name = TryFindLoadedScene(sceneId, out var scene) ? scene.name : ShortId(sceneId);
            var isFull = reason == "hierarchy_object_limit" || reason == "hierarchy_snapshot_size_limit" || 
                (reason == "invalid_hierarchy_seed" && objects > 8192);
            TeamForgeDifferences.Warn(sceneId,
                $"Scene '{name}' is NOT shared: " + (isFull ? "it has more objects than this Session has room for." : $"the Host refused it ({reason}). Connect again to try once more."),
                $"Scene '{name}'이(가) 공유되지 않습니다. " + (isFull ? "이 Session에 담을 수 있는 것보다 오브젝트가 많습니다." : $"Host가 받지 않았습니다({reason}). 다시 연결하면 한 번 더 시도합니다."));
        }

        // Teammates have the saved Scene, and what is not saved in it would be lost to theirs.
        private static bool KeepsUnsavedWork(List<TeamForgeHierarchyState> states, HashSet<string> sceneIds, out string error)
        {
            error = null;
            foreach (var sceneId in sceneIds)
            {
                if (AuthoritativeSceneIds.Contains(sceneId) || !TryFindLoadedScene(sceneId, out var scene) || !TeamForgeSceneEdits.CanBeIn(scene)) continue;
                TeamForgeHierarchyState posed = null;
                if (!DirtySceneHierarchyMatchesAuthoritative(scene, sceneId, states, default, ref posed, out error)) return true;
            }
            return false;
        }

        private static void NoteUnsavedScene(UnityEngine.SceneManagement.Scene scene, string sceneId)
        {
            if (TeamForgeSceneEdits.CanBeIn(scene))
                TeamForgeDifferences.Add(sceneId, $"Scene '{scene.name}' is NOT shared yet: it had unsaved changes when you connected. Save it to share it.",
                    $"Scene '{scene.name}'은(는) 아직 공유되지 않습니다. 연결할 때 저장하지 않은 변경이 있었습니다. 저장하면 공유됩니다.");
        }
    }
}
