using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // An object belongs to whoever has it selected, so the Coordinator refuses
    // to delete one, or to add to its children, for anybody else (#1143). Such a
    // change stays in this Scene and is shared once the object is free. Until
    // then the scan sees the held objects as teammates have them, so everything
    // else is shared at the right place, and what teammates do to them is
    // applied when the change is undone.
    public static partial class TeamForgeHierarchySyncService
    {
        private const double RefusedRetrySeconds = 1.0;

        private static class Held
        {
            // As of the last scan of each Scene:
            // Deleted here, not for teammates.
            internal static readonly HashSet<string> Gone = new HashSet<string>(StringComparer.Ordinal);
            // Moved out of a parent deleted here or into a parent only here, or
            // the shared parent is in it by now.
            internal static readonly HashSet<string> Moves = new HashSet<string>(StringComparer.Ordinal);
            // Parents with other children here than for teammates.
            internal static readonly HashSet<string> Groups = new HashSet<string>(StringComparer.Ordinal);
            // Parents with something only here among their children, where the
            // shared ones still stand in the shared order.
            internal static readonly HashSet<string> InOrder = new HashSet<string>(StringComparer.Ordinal);
            // While a teammate's edit is applied: those of Groups whose shared
            // children were put in another order here, which is still to be sent.
            internal static readonly HashSet<string> Reordered = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly Dictionary<string, GameObject> New = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            // What a teammate has selected.
            internal static readonly HashSet<string> Blockers = new HashSet<string>(StringComparer.Ordinal);
            // What the user was told about.
            internal static readonly HashSet<string> Told = new HashSet<string>(StringComparer.Ordinal);
            // The Coordinator refused these just now, and nothing here says why.
            internal static readonly Dictionary<string, double> Refused = new Dictionary<string, double>(StringComparer.Ordinal);

            // Teammates' rows that could not be applied, because the object or
            // its parent is gone here. True for one that never was here.
            internal static readonly Dictionary<string, bool> Missed = new Dictionary<string, bool>(StringComparer.Ordinal);
            // Rows whose object someone dragged to another Scene.
            internal static readonly Dictionary<string, GameObject> InOtherScene = new Dictionary<string, GameObject>(StringComparer.Ordinal);

            internal static bool IsNeverHere(string key) => Missed.TryGetValue(key, out var never) && never;
            internal static void Miss(string key) => Missed[key] = IsNeverHere(key) || !LocalObjectByKey.ContainsKey(key);

            internal static void ForgetScan(string sceneId)
            {
                bool InScene(string key) => key.StartsWith(sceneId + "\n", StringComparison.Ordinal);
                foreach (var keys in new[] { Gone, Moves, Groups, InOrder, Reordered, Blockers }) keys.RemoveWhere(InScene);
                foreach (var key in new List<string>(New.Keys))
                    if (InScene(key)) New.Remove(key);
            }

            internal static void ForgetScene(string sceneId)
            {
                ForgetScan(sceneId);
                foreach (var key in new List<string>(Missed.Keys))
                    if (SplitKey(key)?.Item1 == sceneId) Missed.Remove(key);
                // What was dragged away before the Scene was saved is not in its file.
                foreach (var key in new List<string>(InOtherScene.Keys))
                    if (SplitKey(key) is { } parts && parts.Item1 == sceneId && (InOtherScene[key] == null ||
                        (TeamForgeObjectIdentity.TryResolveGameObject(parts.Item2, out var target) && target != InOtherScene[key]))) InOtherScene.Remove(key);
            }

            internal static List<string> InOtherSceneFrom(string sceneId)
            {
                var keys = new List<string>();
                foreach (var pair in InOtherScene)
                    if (pair.Value != null && SplitKey(pair.Key)?.Item1 == sceneId) keys.Add(pair.Key);
                return keys;
            }

            internal static bool HasUnsent(string sceneId)
            {
                bool InScene(string key) => key.StartsWith(sceneId + "\n", StringComparison.Ordinal);
                foreach (var keys in new[] { Gone, Moves, Groups })
                    foreach (var key in keys)
                        if (InScene(key)) return true;
                foreach (var key in New.Keys)
                    if (InScene(key)) return true;
                return false;
            }

            // The same Session comes back with the rest.
            internal static void StartConnection()
            {
                BindReturnedObjects();
                foreach (var keys in new[] { Gone, Moves, Groups, InOrder, Reordered, Blockers }) keys.Clear();
                New.Clear();
                Refused.Clear();
            }

            // The first snapshot brought everything else up to date.
            internal static void KeepMissed(List<string> deleted)
            {
                foreach (var key in new List<string>(Missed.Keys))
                    if (deleted?.Contains(key) != true) Missed.Remove(key);
            }

            internal static void Clear()
            {
                foreach (var keys in new[] { Gone, Moves, Groups, InOrder, Reordered, Blockers }) keys.Clear();
                New.Clear();
                Refused.Clear();
                Told.Clear();
                Missed.Clear();
                InOtherScene.Clear();
            }
        }

        private static bool IsSelectedByTeammate(string reason) => reason == "locked_by_other_user" ||
            reason == "parent_locked_by_other_user" || reason == "subtree_locked_by_other_user";

        // Selected by a teammate, or refused as such a moment ago.
        private static bool IsTaken(string sceneId, string objectId)
        {
            if (ParentLockedByOther(sceneId, objectId)) return true;
            var key = Key(sceneId, objectId);
            if (!Held.Refused.TryGetValue(key, out var until)) return false;
            if (EditorApplication.timeSinceStartup < until) return true;
            Held.Refused.Remove(key);
            return false;
        }

        private static string FirstTaken(string sceneId, params string[] objectIds) => Array.Find(objectIds, id => IsTaken(sceneId, id));

        // Each one that is free again is worth one scan, which finds what else waits.
        private static bool HeldChangeCanGo()
        {
            if (Held.Blockers.Count == 0 || EditorApplication.isPlayingOrWillChangePlaymode) return false;
            foreach (var key in Held.Blockers)
            {
                var parts = SplitKey(key);
                if (IsTaken(parts.Item1, parts.Item2)) continue;
                Held.Blockers.Remove(key);
                return true;
            }
            return false;
        }

        private static bool IsHeld(TeamForgeHierarchyState row)
        {
            var key = Key(row.SceneId, row.ObjectId);
            return Held.Gone.Contains(key) || Held.Moves.Contains(key);
        }

        private static bool IsHeldGroup(string sceneId, string parentId) => Held.Groups.Count != 0 && Held.Groups.Contains(Key(sceneId, parentId));

        // A shared object that someone deleted here or dragged to another Scene,
        // or that a teammate made inside such a one.
        private static bool IsGoneHere(string sceneId, string objectId)
        {
            if (string.IsNullOrEmpty(objectId)) return false;
            var key = Key(sceneId, objectId);
            if (!LocalObjectByKey.TryGetValue(key, out var known)) return Held.IsNeverHere(key);
            return known == null && TryFindLoadedScene(sceneId, out _) && (PrefabLinks.Retired.Contains(key) ||
                Held.InOtherScene.ContainsKey(key) || !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out _));
        }

        // Puts what cannot be shared yet back into the captured rows as teammates
        // have it, and leaves out what they cannot have. False when nothing waits.
        private static bool HoldChanges(string sceneId, List<TeamForgeHierarchyState> previous,
            Dictionary<string, TeamForgeHierarchyState> previousById, Dictionary<string, TeamForgeHierarchyState> currentById,
            Dictionary<string, GameObject> currentObjects, ref List<TeamForgeHierarchyState> current)
        {
            Held.ForgetScan(sceneId);
            var waiting = new List<(TeamForgeHierarchyState Row, string By, bool Deleted)>();
            bool IsHere(string id) => string.IsNullOrEmpty(id) || currentById.ContainsKey(id);

            // New objects under a selected parent, with everything new in them.
            var absent = new HashSet<string>(StringComparer.Ordinal);
            if (Authority.Locks.Count != 0 || Held.Refused.Count != 0)
                foreach (var row in current)
                {
                    if (previousById.ContainsKey(row.ObjectId) || !previousById.ContainsKey(row.ParentObjectId) ||
                        !(FirstTaken(sceneId, row.ParentObjectId, row.ObjectId) is { } by) ||
                        !currentObjects.TryGetValue(Key(sceneId, row.ObjectId), out var target) || IsNewInAsset(target)) continue;
                    absent.Add(row.ObjectId);
                    Held.New[Key(sceneId, row.ObjectId)] = target;
                    waiting.Add((row, by, false));
                }
            for (var count = absent.Count; count != 0;)
            {
                foreach (var row in current)
                    if (absent.Contains(row.ParentObjectId) && !previousById.ContainsKey(row.ObjectId)) absent.Add(row.ObjectId);
                if (count == absent.Count) break;
                count = absent.Count;
            }

            // Objects moved into one of those, or out of a parent deleted here.
            // The Coordinator deletes everything a parent has, so it keeps that
            // parent until they are out.
            var placed = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            var missing = new List<TeamForgeHierarchyState>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            // The deleted objects this one is in, or is itself, that have to stay for now.
            void Keep(string id, string by = null)
            {
                var steps = previousById.Count;
                while (steps-- > 0 && previousById.TryGetValue(id, out var row))
                {
                    id = row.ParentObjectId;
                    if (currentById.ContainsKey(row.ObjectId) || !IsHere(row.ParentObjectId) || PrefabLinks.Retired.Contains(Key(sceneId, row.ObjectId))) continue;
                    kept.Add(row.ObjectId);
                    if (by != null) waiting.Add((row, by, true));
                }
            }
            foreach (var row in previous)
            {
                if (!currentById.TryGetValue(row.ObjectId, out var live))
                {
                    missing.Add(row);
                    continue;
                }
                if (live.ParentObjectId == row.ParentObjectId ||
                    (IsHere(row.ParentObjectId) && !absent.Contains(live.ParentObjectId) && !IsIn(row.ParentObjectId, row.ObjectId, currentById))) continue;
                Held.Moves.Add(Key(sceneId, row.ObjectId));
                if (!IsHere(row.ParentObjectId)) Keep(row.ParentObjectId);
                var by = absent.Contains(live.ParentObjectId) ? null : FirstTaken(sceneId, row.ObjectId, row.ParentObjectId, live.ParentObjectId);
                if (by != null) waiting.Add((live, by, false));
                if (by != null || absent.Contains(live.ParentObjectId)) placed.Add(row.ObjectId, row);
            }
            // None can go back into what is in it now, so that goes back too.
            for (var again = placed.Count != 0; again;)
            {
                again = false;
                foreach (var row in previous)
                {
                    if (placed.ContainsKey(row.ObjectId) || !currentById.TryGetValue(row.ObjectId, out var live) ||
                        live.ParentObjectId == row.ParentObjectId || !IsIn(row.ObjectId, row.ObjectId, placed, currentById, previousById)) continue;
                    placed.Add(row.ObjectId, row);
                    Held.Moves.Add(Key(sceneId, row.ObjectId));
                    if (!IsHere(row.ParentObjectId)) Keep(row.ParentObjectId);
                    again = true;
                }
            }
            if (missing.Count != 0)
            {
                foreach (var pair in Held.InOtherScene)
                    if (SplitKey(pair.Key) is { } parts && parts.Item1 == sceneId && pair.Value != null && !IsSharedWhereItIs(pair.Value)) Keep(parts.Item2);
                if (Authority.Locks.Count != 0)
                    foreach (var held in Authority.Locks.Snapshot())
                        if (held.sceneId == sceneId && held.ownerConnectionId != Authority.ConnectionId) Keep(held.objectId, held.objectId);
                foreach (var row in missing)
                {
                    if (!IsHere(row.ParentObjectId)) continue;
                    if (FirstTaken(sceneId, row.ParentObjectId, row.ObjectId) is { } by) Keep(row.ObjectId, by);
                    else if (Held.IsNeverHere(Key(sceneId, row.ObjectId))) Keep(row.ObjectId);
                }
            }
            TellWhatWaits(sceneId, waiting, previousById);
            if (absent.Count == 0 && placed.Count == 0 && kept.Count == 0) return false;

            var groups = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<TeamForgeHierarchyState>();
            var back = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var row in current)
            {
                if (!absent.Contains(row.ParentObjectId) && (absent.Contains(row.ObjectId) || placed.ContainsKey(row.ObjectId))) groups.Add(row.ParentObjectId);
                if (absent.Contains(row.ObjectId)) continue;
                if (placed.TryGetValue(row.ObjectId, out var shared))
                {
                    // Its name and settings are still shared.
                    row.ParentObjectId = shared.ParentObjectId;
                    row.SiblingIndex = shared.SiblingIndex;
                    row.Transform = shared.Transform?.Clone();
                    back.Add(row.ObjectId, row);
                }
                else rows.Add(row);
            }
            foreach (var row in missing)
            {
                var root = row;
                while (!IsHere(root.ParentObjectId) && previousById.TryGetValue(root.ParentObjectId, out var above)) root = above;
                if (!kept.Contains(root.ObjectId)) continue;
                back.Add(row.ObjectId, row.Clone());
                Held.Gone.Add(Key(sceneId, row.ObjectId));
            }
            foreach (var row in back.Values)
                if (IsHere(row.ParentObjectId)) groups.Add(row.ParentObjectId);

            // Each goes behind what it follows for teammates.
            foreach (var parentId in groups)
            {
                Held.Groups.Add(Key(sceneId, parentId));
                var members = rows.FindAll(row => row.ParentObjectId == parentId);
                var order = previous.FindAll(row => row.ParentObjectId == parentId);
                for (var index = 0; index < order.Count; index++)
                {
                    if (!back.TryGetValue(order[index].ObjectId, out var row)) continue;
                    var at = 0;
                    for (var before = index - 1; before >= 0 && at == 0; before--)
                        at = members.FindIndex(member => member.ObjectId == order[before].ObjectId) + 1;
                    members.Insert(at, row);
                }
                for (var index = 0; index < members.Count; index++) members[index].SiblingIndex = index;
            }
            rows.AddRange(back.Values);
            rows.Sort(CompareHierarchyStates);
            current = rows;
            return true;
        }

        // Somewhere below it, by the first of the rows that has each parent.
        private static bool IsIn(string objectId, string aboveId, params Dictionary<string, TeamForgeHierarchyState>[] rows)
        {
            var steps = 0;
            foreach (var known in rows) steps += known.Count;
            for (; steps > 0 && !string.IsNullOrEmpty(objectId); steps--)
            {
                objectId = Array.Find(rows, known => known.ContainsKey(objectId))?[objectId].ParentObjectId;
                if (objectId == aboveId) return true;
            }
            return false;
        }

        // Once for each change, for as long as it waits.
        private static void TellWhatWaits(string sceneId, List<(TeamForgeHierarchyState Row, string By, bool Deleted)> waiting,
            Dictionary<string, TeamForgeHierarchyState> previousById)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            string message = null, korean = null;
            var more = 0;
            foreach (var (row, by, deleted) in waiting)
            {
                Held.Blockers.Add(Key(sceneId, by));
                if (!keys.Add(Key(sceneId, row.ObjectId)) || !Held.Told.Add(Key(sceneId, row.ObjectId))) continue;
                if (message != null)
                {
                    more++;
                    continue;
                }
                TeamForgeHierarchyState selected = null;
                if (Authority.Locks.TryGet(sceneId, by, out var held)) previousById.TryGetValue(by, out selected);
                var who = selected != null ? $"{held.ownerDisplayName} has '{selected.Name}' selected." : "A teammate has an object selected that this concerns.";
                message = who + (deleted
                    ? $" '{row.Name}' stays deleted in your Scene, and is deleted for everyone as soon as it is free."
                    : $" '{row.Name}' stays where you put it, and is shared as soon as it is free.");
                korean = (selected == null ? "팀원이 이와 관련된 오브젝트를 선택하고 있어요." : $"{held.ownerDisplayName} 님이 '{selected.Name}'을(를) 선택하고 있어요.") + (deleted
                    ? $" '{row.Name}'은(는) 내 Scene에서는 지워진 그대로 있고, 선택이 풀리면 모두에게서 지워져요."
                    : $" '{row.Name}'은(는) 내가 옮긴 자리에 그대로 있고, 선택이 풀리면 공유돼요.");
            }
            Held.Told.RemoveWhere(key => key.StartsWith(sceneId + "\n", StringComparison.Ordinal) && !keys.Contains(key));
            if (message == null) return;
            if (more != 0) (message, korean) = (message + $" The same goes for {more} other change(s).", korean + $" 다른 변경 {more}개도 마찬가지예요.");
            SetStatus(message, korean);
            TeamForgeTeammateNews.Tell(message, korean);
        }

        // Undo can bring an object back before its deletion was shared.
        private static void BindReturnedObjects()
        {
            foreach (var key in new List<string>(Held.Gone))
            {
                if (!LocalObjectByKey.TryGetValue(key, out var known) || known is null ||
                    PrefabLinks.Retired.Contains(key) || Held.InOtherScene.ContainsKey(key)) continue;
                var target = Resources.EntityIdToObject(known.GetEntityId()) as GameObject;
                if (target == null) continue;
                LocalObjectByKey[key] = target;
                // Looking for it while it was gone can have dropped its identity.
                var objectId = SplitKey(key).Item2;
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId)) TeamForgeHierarchyIdentityRegistry.BindLogical(objectId, target);
            }
        }

        // What teammates did meanwhile to objects that are back, or in them.
        private static void ApplyMissedRows()
        {
            if (Held.Missed.Count == 0) return;
            var waiting = new List<TeamForgeHierarchyState>();
            foreach (var key in new List<string>(Held.Missed.Keys))
            {
                if (Authoritative.TryPeekByKey(key, out var row) && TryFindLoadedScene(row.SceneId, out _)) waiting.Add(row);
                else Held.Missed.Remove(key);
            }
            var ready = new List<TeamForgeHierarchyState>();
            var readyIds = new HashSet<string>(StringComparer.Ordinal);
            for (var before = -1; before != ready.Count;)
            {
                before = ready.Count;
                foreach (var row in waiting)
                {
                    var key = Key(row.SceneId, row.ObjectId);
                    if (readyIds.Contains(key) || (!Held.IsNeverHere(key) && IsGoneHere(row.SceneId, row.ObjectId)) ||
                        (!readyIds.Contains(Key(row.SceneId, row.ParentObjectId)) && IsGoneHere(row.SceneId, row.ParentObjectId))) continue;
                    ready.Add(row);
                    readyIds.Add(key);
                }
            }
            if (ready.Count == 0) return;
            // None of what a preview holds back of these was here before.
            if (TeamForgeAnimationPreview.IsOn)
                foreach (var row in ready) Previewed.Before[Key(row.SceneId, row.ObjectId)] = null;
            if (!ApplyAuthoritativeSnapshot(ready.ConvertAll(AtItsPlaceHere), Array.Empty<TeamForgeHierarchyTombstoneRecord>(), false, out var error))
            {
                SetStatus("What a teammate changed in an object you brought back could not be applied: " + error,
                    "되살린 오브젝트에 팀원이 그동안 바꾼 것을 넣지 못했어요. 자세한 이유는 고급 창에 있어요.");
                return;
            }
            foreach (var row in ready)
            {
                Held.Missed.Remove(Key(row.SceneId, row.ObjectId));
                Held.Groups.Add(Key(row.SceneId, row.ParentObjectId));
            }
            ArrangeHeldGroups(ready);
        }

        // Rows count what is held, and not what is only here. An object keeps its
        // place among its siblings, or goes last, and is then put in order.
        private static TeamForgeHierarchyState AtItsPlaceHere(TeamForgeHierarchyState row)
        {
            var here = row.Clone();
            var parent = ResolveParent(row);
            here.SiblingIndex = LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var target) && target != null && target.transform.parent == parent
                ? SiblingIndexOf(target.transform)
                : parent != null ? ChildCountOf(parent) : TryFindLoadedScene(row.SceneId, out var scene) ? ChildCountOf(null, scene) : 0;
            return here;
        }

        // A teammate's row, without what it would undo of a change that waits.
        private static TeamForgeHierarchyState WithUnsentPlacement(TeamForgeHierarchyState row)
        {
            var key = Key(row.SceneId, row.ObjectId);
            if (LocalObjectByKey.TryGetValue(key, out var target) && target != null &&
                Authoritative.TryPeekByKey(key, out var shared) && shared.ParentObjectId == row.ParentObjectId &&
                (Held.Moves.Contains(key) || IsGoneHere(row.SceneId, row.ParentObjectId) || IsMovedHere(row, target)))
            {
                var parentId = string.Empty;
                var parent = target.transform.parent;
                // A parent made just now is shared next, before what was put in it.
                if (parent != null && !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(parent.gameObject, out parentId))
                    parentId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(parent.gameObject);
                if (parent == null || !string.IsNullOrEmpty(parentId))
                {
                    var here = row.Clone();
                    here.ParentObjectId = parentId;
                    here.SiblingIndex = SiblingIndexOf(target.transform);
                    here.Transform = TeamForgeTransformState.Capture(target.transform) ?? here.Transform;
                    return here;
                }
            }
            return IsHeldGroup(row.SceneId, row.ParentObjectId) ? AtItsPlaceHere(row) : row;
        }

        // Dragged to another parent here, and not shared yet: one of many still waits for its turn.
        private static bool IsMovedHere(TeamForgeHierarchyState shared, GameObject target) =>
            SnapshotReady && !EditorApplication.isPlayingOrWillChangePlaymode && !ReopenedSceneIds.Contains(shared.SceneId) &&
            target.transform.parent != ResolveParent(shared) && !HasPrefabDefinedPlacement(target);

        // An object that is only in this Scene counts among its siblings here and
        // not for teammates, so what stands behind it has another index here.
        private static bool HasOtherSiblingsHere(TeamForgeHierarchyState row, Transform parent, Scene scene) =>
            ChildCountOf(parent, scene) != Authoritative.ChildCount(row.SceneId, row.ParentObjectId);

        private static void KeepLocalSiblingsInPlace(List<TeamForgeHierarchyState> changed)
        {
            Held.Reordered.Clear();
            var parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in changed)
            {
                if (!parents.Add(row.ParentObjectId)) continue;
                var parent = ResolveParent(row);
                if ((parent == null && !string.IsNullOrEmpty(row.ParentObjectId)) || !TryFindLoadedScene(row.SceneId, out var scene)) continue;
                var key = Key(row.SceneId, row.ParentObjectId);
                if (IsReorderedHere(row, parent)) Held.Reordered.Add(key);
                else if (!HasOtherSiblingsHere(row, parent, scene)) continue;
                Held.Groups.Add(key);
            }
        }

        private static bool IsReorderedHere(TeamForgeHierarchyState row, Transform parent)
        {
            if (!SnapshotReady || EditorApplication.isPlayingOrWillChangePlaymode || ReopenedSceneIds.Contains(row.SceneId)) return false;
            var (lastShared, last, reordered) = (-1, -1, false);
            foreach (var (shared, target) in SharedChildrenHere(row, parent))
            {
                if (HasPrefabDefinedPlacement(target)) return false;
                var place = target.transform.GetSiblingIndex();
                reordered |= place < last && shared > lastShared;
                (lastShared, last) = (shared, place);
            }
            return reordered;
        }

        // The others with the same parent for teammates and here, in the shared order.
        private static List<(int Shared, GameObject Target)> SharedChildrenHere(TeamForgeHierarchyState row, Transform parent)
        {
            var children = new List<(int, GameObject)>();
            foreach (var member in Authoritative.PeekChildren(row.SceneId, row.ParentObjectId))
                if (LocalObjectByKey.TryGetValue(Key(member.SceneId, member.ObjectId), out var target) && target != null &&
                    target.transform.parent == parent) children.Add((member.SiblingIndex, target));
            return children;
        }

        // Right behind the shared object it follows for teammates.
        private static int PlaceBehindShared(TeamForgeHierarchyState row)
        {
            if (row.SiblingIndex == 0) return 0;
            var parent = ResolveParent(row);
            LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var own);
            // Moved down in its own list, what it passes moves up by one.
            var behind = row.SiblingIndex;
            if (Authoritative.TryPeekByKey(Key(row.SceneId, row.ObjectId), out var shared) && shared.ParentObjectId == row.ParentObjectId &&
                shared.SiblingIndex < behind) behind++;
            var children = SharedChildrenHere(row, parent);
            children.RemoveAll(child => child.Target == own);
            var next = children.Find(child => child.Shared >= behind).Target;
            // One that was moved down here, past what comes after this one, does not take this one along.
            var limit = int.MaxValue;
            if (Held.Reordered.Contains(Key(row.SceneId, row.ParentObjectId)))
                foreach (var child in children)
                    if (child.Shared >= behind) limit = Math.Min(limit, SiblingIndexOf(child.Target.transform));
            var before = children.FindLast(child => child.Shared < behind && SiblingIndexOf(child.Target.transform) < limit).Target;
            if (before == null && limit == int.MaxValue) return row.SiblingIndex;
            var place = before != null ? SiblingIndexOf(before.transform) + 1 : SiblingIndexOf(next.transform);
            // Taking it out of the list first moves what stands behind it up.
            return own != null && own.transform.parent == parent && SiblingIndexOf(own.transform) < place ? place - 1 : place;
        }

        private static void NoteSharedOrders(string sceneId, Dictionary<string, TeamForgeHierarchyState> previousById, List<TeamForgeHierarchyState> current)
        {
            HashSet<string> parents = null;
            foreach (var row in current)
                if (!previousById.ContainsKey(row.ObjectId)) (parents ??= new HashSet<string>(StringComparer.Ordinal)).Add(row.ParentObjectId);
            if (parents == null) return;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in current)
            {
                if (!parents.Contains(row.ParentObjectId) || !previousById.TryGetValue(row.ObjectId, out var shared)) continue;
                counts.TryGetValue(row.ParentObjectId, out var place);
                if (shared.ParentObjectId != row.ParentObjectId || shared.SiblingIndex != place) parents.Remove(row.ParentObjectId);
                counts[row.ParentObjectId] = place + 1;
            }
            foreach (var parentId in parents) Held.InOrder.Add(Key(sceneId, parentId));
        }

        // After a teammate's change next to something that waits: the shared
        // objects it placed get the shared order, and each other one stays where it is.
        private static void ArrangeHeldGroups(List<TeamForgeHierarchyState> changed)
        {
            if (Held.Groups.Count == 0) return;
            var arranged = new HashSet<string>(StringComparer.Ordinal);
            var placed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in changed) placed.Add(Key(row.SceneId, row.ObjectId));
            using (TeamForgeRemoteApplyScope.Enter())
                foreach (var row in changed)
                {
                    if (!IsHeldGroup(row.SceneId, row.ParentObjectId) || Held.Reordered.Contains(Key(row.SceneId, row.ParentObjectId)) || !arranged.Add(Key(row.SceneId, row.ParentObjectId))) continue;
                    var parent = ResolveParent(row);
                    if (parent == null && !string.IsNullOrEmpty(row.ParentObjectId)) continue;
                    Transform last = null;
                    foreach (var member in SiblingGroup(Authoritative.SceneSnapshot(row.SceneId), row.SceneId, row.ParentObjectId))
                    {
                        if (!LocalObjectByKey.TryGetValue(Key(member.SceneId, member.ObjectId), out var target) || target == null ||
                            target.transform.parent != parent) continue;
                        if (last != null && SiblingIndexOf(target.transform) < SiblingIndexOf(last) && !HasPrefabDefinedPlacement(target))
                        {
                            // Moved here just now, which is still to be shared.
                            if (!placed.Contains(Key(member.SceneId, member.ObjectId))) continue;
                            SetSiblingIndexOf(target.transform, SiblingIndexOf(last));
                            RecordPrefabOverride(target.transform, target);
                            EditorSceneManager.MarkSceneDirty(target.scene);
                        }
                        last = target.transform;
                    }
                }
        }

        // A snapshot that comes while this Editor is connected, because a
        // teammate shared another Scene, does not undo what waits either.
        private static List<TeamForgeHierarchyState> WithoutHeldChanges(List<TeamForgeHierarchyState> states, out Dictionary<string, GameObject> gone)
        {
            gone = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            foreach (var pair in LocalObjectByKey)
                if (pair.Value == null) gone.Add(pair.Key, pair.Value);
            var rows = new List<TeamForgeHierarchyState>();
            foreach (var row in states)
                if ((ReopenedSceneIds.Contains(row.SceneId) || !IsSharedLikeThis(row)) && !KeepsUnsentDeletion(row)) rows.Add(WithUnsentPlacement(row));
            return rows;
        }

        // Writing it once more would only undo what was done here since, and not sent yet.
        // A Scene that was just opened again still has what its file has, though.
        private static bool IsSharedLikeThis(TeamForgeHierarchyState row)
        {
            if (!Authoritative.TryPeekByKey(Key(row.SceneId, row.ObjectId), out var shared)) return false;
            var (before, now) = (shared.ToRecord(), row.ToRecord());
            before.hierarchyRevision = now.hierarchyRevision;
            return JsonUtility.ToJson(before) == JsonUtility.ToJson(now);
        }

        // Its object is not here to change, or its parent is not here to hold it.
        private static bool KeepsUnsentDeletion(TeamForgeHierarchyState row)
        {
            var key = Key(row.SceneId, row.ObjectId);
            if (!IsGoneHere(row.SceneId, row.ObjectId))
            {
                if (!IsGoneHere(row.SceneId, row.ParentObjectId)) return false;
                // It was moved out here, and only its place stays.
                if (LocalObjectByKey.TryGetValue(key, out var target) && target != null &&
                    Authoritative.TryPeekByKey(key, out var shared) && shared.ParentObjectId == row.ParentObjectId) return false;
            }
            Held.Miss(key);
            return true;
        }

        // A teammate deleted an object that still has something else in it here:
        // what was put there and not shared yet, or, when a snapshot brings the
        // deletion, what the teammate took out first.
        private static void MoveOutOfDeleted(TeamForgeHierarchyTombstoneRecord[] tombstones, List<TeamForgeHierarchyState> states)
        {
            var deleted = new HashSet<GameObject>();
            using (TeamForgeObjectIdentity.LookForAll(tombstones.Select(row => row.objectId))) foreach (var row in tombstones)
                if (!IsRetired(row.sceneId, row.objectId) && TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var target) && target != null &&
                    TryGetSceneId(target.scene, out var sceneId) && sceneId == row.sceneId) deleted.Add(target);
            if (deleted.Count == 0) return;
            var shared = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states) shared[Key(state.SceneId, state.ObjectId)] = state;
            bool TryGetShared(string sceneId, string id, out TeamForgeHierarchyState row) =>
                shared.TryGetValue(Key(sceneId, id), out row) || Authoritative.TryPeekByKey(Key(sceneId, id), out row);
            Transform TopDeletedAbove(Transform target)
            {
                Transform top = null;
                for (; target != null; target = target.parent)
                    if (deleted.Contains(target.gameObject)) top = target;
                return top;
            }
            var parents = new Stack<Transform>();
            foreach (var target in deleted) parents.Push(target.transform);
            while (parents.Count != 0)
            {
                var parent = parents.Pop();
                foreach (var child in SharedChildrenOf(parent, parent.gameObject.scene))
                {
                    var target = child.gameObject;
                    if (deleted.Contains(target)) continue;
                    if (HasPrefabDefinedPlacement(target))
                    {
                        // It goes with its instance, but not what was put in it.
                        parents.Push(child);
                        continue;
                    }
                    TryGetSceneId(target.scene, out var sceneId);
                    var top = TopDeletedAbove(child);
                    var place = top.parent;
                    TeamForgeHierarchyState row = null;
                    if ((TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var id) && TryGetShared(sceneId, id, out row)) ||
                        (TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out id) && TryGetShared(sceneId, id, out row)))
                    {
                        var theirs = ResolveParent(row);
                        if (string.IsNullOrEmpty(row.ParentObjectId) || (theirs != null && !theirs.IsChildOf(child) && TopDeletedAbove(theirs) == null)) place = theirs;
                        LastShared.MovedOut.Add(target);
                    }
                    else TeamForgeTeammateNews.Tell($"A teammate deleted '{top.name}', where you had put '{target.name}'. It was kept, and is now next to where '{top.name}' was.",
                        $"내가 '{target.name}'을(를) 넣어 둔 '{top.name}'을(를) 팀원이 지웠어요. '{target.name}'은(는) 남겨서 '{top.name}'이(가) 있던 자리 옆에 두었어요.");
                    // Also of a new one: undoing its creation takes it from the parent it was made
                    // in, and that breaks the Scene in Unity.
                    ClearLocalUndo(target);
                    child.SetParent(place, true);
                    if (row != null) SetSiblingIndexOf(child, row.SiblingIndex);
                    // Back where teammates have it, and they may have moved it there since.
                    if (row?.Transform != null && _receivedSnapshot && place == ResolveParent(row))
                    {
                        row.Transform.WritePose(child);
                        TeamForgeTransformSyncService.ConfirmHierarchyRecoveryTransform(sceneId, row.ObjectId, row.Transform);
                        TeamForgeTransformSyncService.CompleteHierarchyReconciliation(sceneId, row.ObjectId);
                    }
                    if (PrefabUtility.IsPartOfPrefabInstance(target)) PrefabUtility.RecordPrefabInstancePropertyModifications(child);
                    EditorSceneManager.MarkSceneDirty(target.scene);
                }
            }
        }

        // Undoing the creation of an object takes everything in it along, and
        // deletes it for everyone. What a teammate put there has to stay.
        private static void KeepFromUndo(Transform parent)
        {
            for (; parent != null; parent = parent.parent)
                if (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(parent.gameObject, out _)) Undo.ClearUndo(parent.gameObject);
        }
    }
}
