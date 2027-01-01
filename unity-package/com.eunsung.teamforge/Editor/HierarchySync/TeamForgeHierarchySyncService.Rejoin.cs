using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A connection that drops for a moment comes back to a Session that went
    // on, while someone here did too (#1143). What both last agreed on tells
    // the two apart: where this Scene still shows it, the Session's newer value
    // is taken; where only this Scene changed, it stays, and the next scan
    // shares it as if it had been changed just now. The Session keeps what both
    // changed. Compiling scripts and Play Mode end a connection too; KeptScenes
    // keeps that record meanwhile. Without it, a Scene with unsaved changes is
    // still only accepted when it matches the Session.
    public static partial class TeamForgeHierarchySyncService
    {
        // Its state, cleared as one.
        private static class LastShared
        {
            // The rows of the Scenes that were open here when the connection ended.
            internal static readonly Dictionary<string, TeamForgeHierarchyState> Rows =
                new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            internal static readonly HashSet<string> SceneIds = new HashSet<string>(StringComparer.Ordinal);
            // Those of them that were read with their file, perhaps days later.
            internal static readonly HashSet<string> FromFile = new HashSet<string>(StringComparer.Ordinal);
            // Opened from a file that nothing is known of: everything that the Session has is newer.
            internal static readonly HashSet<string> Unrecorded = new HashSet<string>(StringComparer.Ordinal);
            // Of these, the rows are what the file has: all of it was shared before.
            internal static readonly HashSet<string> AsInFile = new HashSet<string>(StringComparer.Ordinal);
            // The Session of the current or last connection.
            internal static string Session = string.Empty;
            internal static RejoinPlan Plan;
            // What this Editor was deleting when the connection ended.
            internal static readonly HashSet<string> OwnDeletions = new HashSet<string>(StringComparer.Ordinal);
            // And what it was creating, with every part of an instance. The Session can have
            // it, and what of that is not here any more was deleted here.
            internal static readonly HashSet<string> OwnCreation = new HashSet<string>(StringComparer.Ordinal);
            // And what it was changing, by object. Where the Session has just that, it is no teammate's.
            internal static readonly Dictionary<string, HierarchyOperationMessage> OwnEdits = new Dictionary<string, HierarchyOperationMessage>(StringComparer.Ordinal);
            // Its undo came before the answer: these are new objects now.
            internal static readonly HashSet<GameObject> BroughtBack = new HashSet<GameObject>();
            // Taken out of what a teammate deleted, not moved by this user.
            internal static readonly HashSet<GameObject> MovedOut = new HashSet<GameObject>();

            internal static void Clear()
            {
                Rows.Clear();
                SceneIds.Clear();
                FromFile.Clear();
                Unrecorded.Clear();
                AsInFile.Clear();
                MovedOut.Clear();
                Plan = null;
                OwnDeletions.Clear();
                OwnCreation.Clear();
                OwnEdits.Clear();
            }
        }

        // What a first snapshot does to Scenes that this Editor knew before.
        private sealed class RejoinPlan
        {
            internal readonly HashSet<string> SceneIds = new HashSet<string>(StringComparer.Ordinal);
            // The Session's rows, with this Scene's values where only it changed.
            internal readonly List<TeamForgeHierarchyState> Rows = new List<TeamForgeHierarchyState>();
            internal readonly List<string> DeletedKeys = new List<string>();
            internal readonly List<(string SceneId, string ParentId, List<string> ObjectIds)> Orders =
                new List<(string, string, List<string>)>();
            internal readonly List<(TeamForgeHierarchyState Shared, GameObject Target)> Poses =
                new List<(TeamForgeHierarchyState, GameObject)>();
            internal readonly List<string> Overruled = new List<string>();

            internal List<TeamForgeHierarchyState> RowsFor(List<TeamForgeHierarchyState> states)
            {
                if (SceneIds.Count == 0) return states;
                var rows = states.FindAll(state => !SceneIds.Contains(state.SceneId));
                rows.AddRange(Rows);
                return rows;
            }
        }

        private static bool RejoinsScene(string sceneId) => !_receivedSnapshot &&
            (LastShared.SceneIds.Contains(sceneId) || LastShared.Plan?.SceneIds.Contains(sceneId) == true);


        private const double SecondsBetweenMissedChanges = 10d;
        private static bool _missesChange;
        private static double _nextRejoinForMissedChangeAt;

        // What a teammate did cannot be done here beside an edit that is still
        // on its way, such as one object put into the other by each. Once that
        // is answered, joining again merges both.
        private static string SessionOfSettings() => TeamForgeConnectionService.SessionIdentity;

        private static void RejoinForMissedChange()
        {
            if (!_missesChange || _pendingOperation != null || PendingSeeds.Count != 0 || _recoveryBlocked || IsPlayScene ||
                EditorApplication.timeSinceStartup < _nextRejoinForMissedChangeAt) return;
            _missesChange = false;
            _nextRejoinForMissedChangeAt = EditorApplication.timeSinceStartup + SecondsBetweenMissedChanges;
            TeamForgeConnectionService.Reconnect("A teammate's change could not be made here at once. The shared Scene is brought up to date.");
        }

        private const int MaximumRejoinsAfterPause = 3;
        private const double RejoinAfterPauseSeconds = 2d;
        private const double ForgetPauseSeconds = 600d;
        private static readonly Queue<double> RejoinsAfterPause = new Queue<double>();
        private static double _rejoinAfterPauseAt;
        // What is in the Scene is then no edit of it.
        private static bool _isPauseFinal;

        // The Prefab or model of a shared object, and the name of that object: it was deleted here, or
        // needs a package that only teammates have. Joining again is of no use before it is there.
        private static (string Guid, string Name) _missingSource;
        // Unity left something in its place in an open Scene. Whoever deletes that too means to delete the object.
        private static bool _hasRemains;
        private static string _givenUpSource;
        // A Prefab or model came, changed or went since the last look at the Scenes.
        private static bool _sourcesChanged;
        private const int GuidLength = 32;
        private static double _nextSourceCheckAt;

        private static string MissesSource(TeamForgeHierarchyState root, string guid)
        {
            _missingSource = (guid, root.Name);
            _hasRemains = false;
            return WhatIsMissing(false);
        }

        private static bool IsSourceHere(string guid) => AssetDatabase.GUIDToAssetPath(guid) is { Length: > 0 } path && AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;

        private static readonly Regex NestedSource = new Regex(@"m_SourcePrefab: \{fileID: -?[0-9]+, guid: ([0-9a-f]{32})", RegexOptions.CultureInvariant);

        // That of the Prefab itself, or of what is nested in it. Null when everything is here. Without a part of it,
        // what this Editor builds is less than what teammates have, and is not to take the place of that.
        private static string MissingSourceIn(string guid) =>
            PrefabLinks.Missing.TryGetValue(guid, out var known) ? known : PrefabLinks.Missing[guid] = FindMissingSource(guid);

        private static string FindMissingSource(string guid)
        {
            if (!IsSourceHere(guid)) return guid;
            foreach (var path in AssetDatabase.GetDependencies(AssetDatabase.GUIDToAssetPath(guid), true))
            {
                if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) continue;
                foreach (Match nested in NestedSource.Matches(File.ReadAllText(path)))
                    if (!IsSourceHere(nested.Groups[1].Value)) return nested.Groups[1].Value;
            }
            return null;
        }

        // When the file of a Prefab goes, Unity takes what its instances had and leaves one broken object
        // for each. Nobody deleted those instances, so they stay for teammates. Says it when one of `missing` is of these.
        private static bool LostSource(string sceneId, IEnumerable<TeamForgeHierarchyState> missing, out string error)
        {
            error = null;
            if (!TryFindLoadedScene(sceneId, out var scene)) return false;
            HashSet<ulong> remains = null;
            foreach (var root in scene.GetRootGameObjects())
                foreach (var node in root.GetComponentsInChildren<Transform>(true))
                    if (PrefabUtility.IsPrefabAssetMissing(node.gameObject))
                        (remains ??= new HashSet<ulong>()).Add(GlobalObjectId.GetGlobalObjectIdSlow(node.gameObject).targetPrefabId);
            if (remains == null) return false;
            foreach (var row in missing)
            {
                var top = row;
                while (top.PrefabPart && Authoritative.TryPeekByKey(Key(sceneId, top.ParentObjectId), out var parent)) top = parent;
                var guid = !string.IsNullOrEmpty(top.PrefabAssetGuid) ? top.PrefabAssetGuid
                    : PrefabLinks.ByKey.TryGetValue(Key(sceneId, row.ObjectId), out var link) && link.Length >= GuidLength ? link.Substring(0, GuidLength) : string.Empty;
                // The link is not known when the file went before this Session.
                var isInFile = GlobalObjectId.TryParse(row.ObjectId, out var id) && id.targetPrefabId != 0 && remains.Contains(id.targetPrefabId);
                if (guid.Length != 0 ? IsSourceHere(guid) : !isInFile) continue;
                error = MissesSource(row, guid.Length != 0 ? guid : SourceInFile(scene.path, id.targetPrefabId));
                _hasRemains = true;
                return true;
            }
            return false;
        }

        // By the number of the instance in the file of its Scene. Empty when it does not say.
        private static string SourceInFile(string path, ulong instance)
        {
            try
            {
                var found = Regex.Match(File.ReadAllText(path), $@"^--- !u!1001 &{instance}\b(?:(?!^---).)*?m_SourcePrefab: \{{fileID: -?[0-9]+, guid: ([0-9a-f]{{32}})",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);
                return found.Groups[1].Value;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return string.Empty; }
        }

        private static bool HasRemains()
        {
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (SceneManager.GetSceneAt(index) is { isLoaded: true } scene)
                    foreach (var root in scene.GetRootGameObjects())
                        foreach (var node in root.GetComponentsInChildren<Transform>(true))
                            if (PrefabUtility.IsPrefabAssetMissing(node.gameObject)) return true;
            return false;
        }

        private static string WhatIsMissing(bool isKorean)
        {
            var (path, waiting) = (AssetDatabase.GUIDToAssetPath(_missingSource.Guid), TeamForgeMediaAssets.PathWithoutPackage(_missingSource.Guid));
            if (waiting != null) path = waiting;
            return waiting != null || (!string.IsNullOrEmpty(path) && File.Exists(path)) ? isKorean
                ? $"이 프로젝트가 '{path}'을(를) 열지 못합니다. 팀원이 그것으로 만든 '{_missingSource.Name}'이(가) Scene에 있습니다. 팀원에게만 있는 패키지가 필요할 수 있습니다. 이 창에 '나도 맞추기'가 있으면 누르세요."
                : $"This Project cannot read '{path}', and a shared Scene has '{_missingSource.Name}' made from it. It may need a package that only your teammates have: press 'Do the same here' in the TeamForge window if it is there."
                : isKorean
                ? $"공유 Scene에 있는 '{_missingSource.Name}'에 쓰인 Prefab이나 모델 파일이 이 프로젝트에 없습니다. 지웠다면 휴지통에서 되살리거나, 팀원에게서도 지우려면 Scene에 남은 것을 지우세요. 아니면 팀원이 그 파일을 다시 저장하거나 Host가 Project를 다시 올리면 받을 수 있습니다."
                : $"A Prefab or model that '{_missingSource.Name}' in a shared Scene is made from is not in this Project. If you deleted it, take it out of the trash again, or delete what is left of the object in the Scene to delete it for everyone. Otherwise you get it when a teammate saves it again or the Host uploads the Project again.";
        }

        // Something did not fit together, so nothing more is shared of the Hierarchy.
        // What was shared until then is known, and joining again merges with that,
        // as after a drop. When it only comes up again, the user has to know.
        private static void NotePause(bool canRejoin)
        {
            _isPauseFinal |= !canRejoin;
            if (_recoveryBlocked && canRejoin) return;
            var now = EditorApplication.timeSinceStartup;
            while (RejoinsAfterPause.Count != 0 && now - RejoinsAfterPause.Peek() > ForgetPauseSeconds) RejoinsAfterPause.Dequeue();
            var isOver = _isPauseFinal || _missingSource.Guid != null || RejoinsAfterPause.Count >= MaximumRejoinsAfterPause;
            _rejoinAfterPauseAt = isOver ? 0 : now + RejoinAfterPauseSeconds;
            SetStopped(isOver);
        }

        private static void RejoinAfterPause()
        {
            if (IsStopped && _missingSource.Guid != null)
            {
                var now = EditorApplication.timeSinceStartup;
                if (now < _nextSourceCheckAt || IsPlayScene || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
                _nextSourceCheckAt = now + 1d;
                if (IsSourceHere(_missingSource.Guid)) TeamForgeConnectionService.Reconnect("What was missing is here now. The shared Scene is brought up to date.");
                else if (_hasRemains && !HasRemains())
                {
                    _givenUpSource = _missingSource.Guid;
                    TeamForgeConnectionService.Reconnect("What was left of the missing Prefab is deleted. The shared Scene is brought up to date.");
                }
                return;
            }
            if (!_recoveryBlocked || _rejoinAfterPauseAt == 0 || IsPlayScene || EditorApplication.timeSinceStartup < _rejoinAfterPauseAt) return;
            _rejoinAfterPauseAt = 0;
            RejoinsAfterPause.Enqueue(EditorApplication.timeSinceStartup);
            TeamForgeConnectionService.Reconnect("Something did not fit together. The shared Scene is brought up to date.");
        }

        // The user asks for it after the last one. Leaving would forget the access code of an invitation.
        internal static void RejoinNow()
        {
            if (!IsStopped) return;
            RejoinsAfterPause.Clear();
            TeamForgeConnectionService.Reconnect("Joining again as asked.");
        }

        internal static int PausedLately => RejoinsAfterPause.Count;

        // No more of the Hierarchy is shared, until the user does something about it.
        internal static bool IsStopped { get; private set; }
        internal static event Action StoppedChanged;

        private static void SetStopped(bool isStopped)
        {
            if (IsStopped == isStopped) return;
            IsStopped = isStopped;
            if (isStopped) TeamForgeTeammateNews.Tell(WhyStopped(TeamForgeEditorLanguage.UseKorean()), true);
            StoppedChanged?.Invoke();
        }

        internal static string WhyStopped(bool isKorean) => _missingSource.Guid != null ? WhatIsMissing(isKorean) + (isKorean
                ? " 그때까지 오브젝트 공유가 멈추고, 파일이 생기면 저절로 이어집니다. 지금 Scene에서 바꾸는 것은 그때 팀원에게 갑니다."
                : " Sharing of objects stops until then, and goes on by itself once the file is there. What you change in the Scene now goes to teammates then.")
            : isKorean
            ? "오브젝트 공유가 멈췄습니다. 지금 Scene에서 바꾸는 것은 팀원에게 가지 않습니다. TeamForge 창에서 '다시 연결'을 누르세요. " +
              "그래도 멈추면 저장하지 않은 작업을 따로 남겨 둔 뒤 Scene을 다시 열고 한 번 더 누르세요. 자세한 이유는 Console에 있습니다."
            : "Sharing of objects has stopped. What you change in the Scene now does not go to teammates. Press 'Connect again' in the TeamForge window. " +
              "If it stops again, keep a copy of what you have not saved, open the Scene again and press it once more. The Console says more.";

        private static void CarryLastShared(bool connected)
        {
            _missesChange = false;
            _rejoinAfterPauseAt = 0;
            _missingSource = default;
            SetStopped(false);
            if (connected)
            {
                _isPauseFinal = false;
                RestoreKeptScenes();
                var session = SessionOfSettings();
                if (!TeamForgeConnectionService.IsSameSession(session, LastShared.Session))
                {
                    LastShared.Clear();
                    LastShared.BroughtBack.Clear();
                    RejoinsAfterPause.Clear();
                    PrefabLinks.Clear();
                    Held.Clear();
                    TeamForgeSavedIdentityOwners.ForgetReused();
                }
                else FollowObjectsDraggedOffline();
                LastShared.Session = session;
                TakeSavedScenes();
                return;
            }
            // A connection that ended before its snapshot agreed on nothing.
            if (!_receivedSnapshot) return;
            NoteReferencesToRenewed();
            LastShared.Clear();
            // Play Mode's objects are not those of the Scene. What was agreed on
            // before it is kept until it ends.
            if (IsPlayScene || KeptScenes.RejoinsAfterPlay) return;
            KeptScenes.Kept = null;
            NoteLastShared();
        }

        private static void NoteLastShared()
        {
            // Differences that wait for review are not all changes someone made here.
            if (_recoveryBlocked && _isPauseFinal) return;
            foreach (var sceneId in AuthoritativeSceneIds)
            {
                if (ReopenedSceneIds.Contains(sceneId) || !TryFindLoadedScene(sceneId, out _)) continue;
                LastShared.SceneIds.Add(sceneId);
                // What waits for Edit Mode is not in the Scene yet, and this user did not undo it.
                foreach (var state in Authoritative.SceneSnapshot(sceneId))
                    LastShared.Rows[Key(sceneId, state.ObjectId)] = PlayEdits.TryGetValue(Key(sceneId, state.ObjectId), out var waits) ? waits.Before : state;
            }
            foreach (var pending in AllPending())
            {
                if (pending.Kind == "delete_object" && !pending.AuthorityBeforeLocalMutation && LastShared.SceneIds.Contains(pending.SceneId))
                    LastShared.OwnDeletions.Add(Key(pending.SceneId, pending.ObjectId));
                if (pending.Edit is { } edit && LastShared.SceneIds.Contains(edit.sceneId)) LastShared.OwnEdits[Key(edit.sceneId, edit.objectId)] = edit;
                if (pending.Kind != "create_object" || pending.AuthorityBeforeLocalMutation || !LastShared.SceneIds.Contains(pending.SceneId)) continue;
                LastShared.OwnCreation.Add(Key(pending.SceneId, pending.ObjectId));
                foreach (var partId in pending.PartIds) LastShared.OwnCreation.Add(Key(pending.SceneId, partId));
            }
        }

        // Undoing a deletion while its answer was still on its way leaves an
        // object that the Session deleted because of this Editor alone. That
        // deletion must not take away what the user brought back.
        private static TeamForgeHierarchyTombstoneRecord[] WithoutUndoneDeletion(TeamForgeHierarchyTombstoneRecord[] tombstones)
        {
            if (LastShared.OwnDeletions.Count == 0) return tombstones;
            var tree = new HashSet<string>(LastShared.OwnDeletions, StringComparer.Ordinal);
            for (var count = 0; count != tree.Count;)
            {
                count = tree.Count;
                foreach (var row in LastShared.Rows.Values)
                    if (tree.Contains(Key(row.SceneId, row.ParentObjectId))) tree.Add(Key(row.SceneId, row.ObjectId));
            }
            var undone = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            foreach (var row in tombstones)
                if (row != null && tree.Contains(Key(row.sceneId, row.objectId)) &&
                    TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var target) && target != null) undone[Key(row.sceneId, row.objectId)] = target;
            foreach (var pair in undone)
            {
                LastShared.Rows.Remove(pair.Key);
                LastShared.BroughtBack.Add(pair.Value);
                TeamForgeHierarchyIdentityRegistry.Forget(SplitKey(pair.Key).Item2);
            }
            return undone.Count == 0 ? tombstones
                : Array.FindAll(tombstones, row => row == null || !undone.ContainsKey(Key(row.sceneId, row.objectId)));
        }

        // Its file can be older than what was shared.
        private static void ForgetLastShared(string sceneId)
        {
            KeptScenes.Kept?.scenes.RemoveAll(scene => scene.sceneId == sceneId);
            Held.ForgetScene(sceneId);
            LastShared.FromFile.Remove(sceneId);
            LastShared.Unrecorded.Remove(sceneId);
            LastShared.AsInFile.Remove(sceneId);
            LastShared.OwnDeletions.RemoveWhere(key => key.StartsWith(sceneId + "\n", StringComparison.Ordinal));
            LastShared.OwnCreation.RemoveWhere(key => key.StartsWith(sceneId + "\n", StringComparison.Ordinal));
            foreach (var key in new List<string>(LastShared.OwnEdits.Keys))
                if (LastShared.OwnEdits[key].sceneId == sceneId) LastShared.OwnEdits.Remove(key);
            if (!LastShared.SceneIds.Remove(sceneId)) return;
            foreach (var key in new List<string>(LastShared.Rows.Keys))
                if (LastShared.Rows[key].SceneId == sceneId) LastShared.Rows.Remove(key);
        }

        private static bool TryPlanRejoin(Scene scene, string sceneId, List<TeamForgeHierarchyState> states, out string error)
        {
            var plan = LastShared.Plan;
            var shared = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states)
            {
                if (state.SceneId != sceneId) continue;
                shared.Add(state.ObjectId, state);
                NoteArrived(state);
            }

            var local = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            var idOf = new Dictionary<GameObject, string>();
            bool IsKnown(string id) => shared.ContainsKey(id) || LastShared.Rows.ContainsKey(Key(sceneId, id));
            foreach (var target in ObjectsIn(scene))
            {
                if (!(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var id) && IsKnown(id)) &&
                    !(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out id) && IsKnown(id))) continue; // Not shared yet.
                if (!shared.ContainsKey(id))
                {
                    error = $"Shared object '{target.name}' in Scene '{scene.name}' is missing from the Session. " +
                        "Preserve your work, then open the matching Project baseline or start a new Hierarchy session.";
                    return false;
                }
                if (!local.TryAdd(id, target))
                {
                    error = $"Scene '{scene.name}' contains duplicate local identity {ShortId(id)}.";
                    return false;
                }
                idOf.Add(target, id);
            }

            var rows = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            var gone = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in shared.Values)
            {
                LastShared.Rows.TryGetValue(Key(sceneId, state.ObjectId), out var before);
                // Teammates changed it while it was deleted here, and it is back.
                if (Held.Missed.TryGetValue(Key(sceneId, state.ObjectId), out var never) && (never || local.ContainsKey(state.ObjectId)) &&
                    (state.ParentObjectId.Length == 0 || local.ContainsKey(state.ParentObjectId))) before = null;
                if (local.TryGetValue(state.ObjectId, out var target)) rows.Add(state.ObjectId, RejoinRow(before, state, target, idOf));
                // A teammate made it meanwhile. A shared primitive is only
                // deleted from TeamForge's own menu. What was dragged out of a Scene
                // that was opened from its file since was here too.
                else if ((before == null && !LastShared.OwnCreation.Contains(Key(sceneId, state.ObjectId)) && !IsInOtherScene(state, out _)) ||
                    !string.IsNullOrEmpty(state.PrimitiveTemplate)) rows.Add(state.ObjectId, state.Clone());
                else gone.Add(state.ObjectId, state);
            }
            TakeOutParts(sceneId, rows, gone, local, idOf);
            KeepDeletions(sceneId, rows, gone, local, idOf);
            foreach (var state in shared.Values) KeepParentUnlessCircular(rows, state, idOf);

            var rowsBefore = new List<TeamForgeHierarchyState>();
            foreach (var row in LastShared.Rows.Values)
                if (row.SceneId == sceneId) rowsBefore.Add(row);
            var ordersBefore = SiblingOrders(rowsBefore);
            foreach (var order in SiblingOrders(shared.Values))
            {
                // Nobody else changed this list, so it stays as it is here.
                if (ordersBefore.TryGetValue(order.Key, out var ids) && string.Join("\n", ids) == string.Join("\n", order.Value)) continue;
                plan.Orders.Add((sceneId, order.Key, order.Value));
            }
            plan.Rows.AddRange(rows.Values);
            plan.SceneIds.Add(sceneId);
            error = string.Empty;
            return true;
        }

        private static bool IsInOtherScene(TeamForgeHierarchyState state, out GameObject target)
        {
            if (Held.InOtherScene.TryGetValue(Key(state.SceneId, state.ObjectId), out target) && target != null) return TryFindLoadedScene(state.SceneId, out _);
            return TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId) && TryFindLoadedScene(state.SceneId, out _) &&
                TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out target) && target != null &&
                (!TryGetSceneId(target.scene, out var sceneId) || sceneId != state.SceneId);
        }

        // The Session has these in their Scene again. What was dragged to
        // another one meanwhile is a new object there.
        private static void RenewInOtherScenes(List<TeamForgeHierarchyState> rows)
        {
            var renewed = new HashSet<GameObject>();
            foreach (var row in rows)
            {
                if (!IsInOtherScene(row, out var target)) continue;
                Held.InOtherScene.Remove(Key(row.SceneId, row.ObjectId));
                TeamForgeHierarchyIdentityRegistry.Forget(row.ObjectId);
                TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
                renewed.Add(target);
            }
            if (renewed.Count != 0) NoteReferencesTo(renewed);
        }

        // My last change got there and its answer did not. What I did after it is newer.
        private static void NoteArrived(TeamForgeHierarchyState state)
        {
            var key = Key(state.SceneId, state.ObjectId);
            if (!LastShared.OwnEdits.TryGetValue(key, out var edit) || !LastShared.Rows.TryGetValue(key, out var before)) return;
            var row = before.Clone();
            switch (edit.kind)
            {
                case "rename_object" when state.Name == edit.name:
                    row.Name = state.Name;
                    break;
                case "set_active_state" when state.ActiveState == edit.activeState:
                    row.ActiveState = state.ActiveState;
                    break;
                case "set_object_settings" when state.TracksObjectSettings:
                    if (state.Tag == edit.tag) row.Tag = state.Tag;
                    if (state.Layer == edit.layer) row.Layer = state.Layer;
                    if (state.StaticFlags == edit.staticFlags) row.StaticFlags = state.StaticFlags;
                    break;
                case "reparent_object" when state.ParentObjectId == edit.parentObjectId:
                    row.ParentObjectId = state.ParentObjectId;
                    row.SiblingIndex = state.SiblingIndex;
                    row.Transform = state.Transform;
                    break;
                default:
                    return;
            }
            LastShared.Rows[key] = row;
        }

        private static Dictionary<string, List<string>> SiblingOrders(IEnumerable<TeamForgeHierarchyState> states)
        {
            var sorted = new List<TeamForgeHierarchyState>(states);
            sorted.Sort(CompareHierarchyStates);
            var orders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var state in sorted)
            {
                if (!orders.TryGetValue(state.ParentObjectId, out var ids)) orders.Add(state.ParentObjectId, ids = new List<string>());
                ids.Add(state.ObjectId);
            }
            return orders;
        }

        private static string ParentIdOf(GameObject target, Dictionary<GameObject, string> idOf)
        {
            var parent = target.transform.parent;
            if (parent == null) return string.Empty;
            return idOf.TryGetValue(parent.gameObject, out var id) ? id
                : TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(parent.gameObject); // Shared after this.
        }

        private static TeamForgeHierarchyState RejoinRow(TeamForgeHierarchyState before, TeamForgeHierarchyState state,
            GameObject target, Dictionary<GameObject, string> idOf)
        {
            var row = state.Clone();
            // Created here, and the answer was lost with the connection.
            if (before == null && state.HierarchyRevision == state.CreatedRevision && !LastShared.Unrecorded.Contains(state.SceneId) && !Held.Missed.ContainsKey(Key(state.SceneId, state.ObjectId))) before = state;
            if (before == null) return row;

            var overruled = false;
            if (state.Name != before.Name) overruled |= NameOf(target) != before.Name && NameOf(target) != state.Name;
            else row.Name = NameOf(target);

            if (TeamForgeConnectionService.HierarchyActiveStateAvailable && state.ActiveState == before.ActiveState &&
                !string.IsNullOrEmpty(state.ActiveState)) row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
            if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && state.TracksObjectSettings && before.TracksObjectSettings)
            {
                if (state.Tag == before.Tag) row.Tag = target.tag;
                if (state.Layer == before.Layer) row.Layer = target.layer;
                if (state.StaticFlags == before.StaticFlags) row.StaticFlags = TeamForgeHierarchyState.StaticFlagsOf(target);
            }

            var parentId = ParentIdOf(target, idOf);
            var pose = OwnPose(target, before);
            var (poseBefore, sharedPose) = (SharedPoseFor(before, target), SharedPoseFor(state, target));
            if (pose != null && sharedPose != null && !pose.ApproximatelyEquals(sharedPose)) UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}", "DIAG rejoin pose " + target.name + " " + state.ObjectId + " here " + (pose == null ? "none" : pose.LocalPosition + "/" + pose.LocalRotation) + " before " + (poseBefore == null ? "none" : poseBefore.LocalPosition + "/" + poseBefore.LocalRotation) + " shared " + (sharedPose == null ? "none" : sharedPose.LocalPosition + "/" + sharedPose.LocalRotation) + " only here " + (poseBefore != null && TeamForgeTransformSyncService.OnlyMovedHere(state.SceneId, state.ObjectId, poseBefore, sharedPose)));
            if (parentId != before.ParentObjectId && state.ParentObjectId == before.ParentObjectId)
            {
                // Its new place is shared together with where it is there.
                row.ParentObjectId = parentId;
                row.Transform = pose ?? row.Transform;
            }
            else if (state.ParentObjectId != before.ParentObjectId)
                overruled |= parentId != before.ParentObjectId && parentId != state.ParentObjectId && !LastShared.MovedOut.Contains(target);
            else if (parentId == state.ParentObjectId && pose != null && poseBefore != null && sharedPose != null &&
                !pose.ApproximatelyEquals(poseBefore) && !pose.ApproximatelyEquals(sharedPose))
            {
                // Moved by both: the Transform snapshot that follows asks which one to keep.
                row.Transform = pose;
                if (TeamForgeTransformSyncService.OnlyMovedHere(state.SceneId, state.ObjectId, poseBefore, sharedPose))
                    LastShared.Plan.Poses.Add((state, target));
            }
            if (overruled) LastShared.Plan.Overruled.Add(target.name);
            return row;
        }

        // What was deleted here stays deleted, and the next scan shares that. What
        // a teammate put in it meanwhile does not go with it.
        private static void KeepDeletions(string sceneId, Dictionary<string, TeamForgeHierarchyState> rows,
            Dictionary<string, TeamForgeHierarchyState> gone, Dictionary<string, GameObject> local, Dictionary<GameObject, string> idOf)
        {
            // A shared primitive goes with the group it was in.
            for (var count = -1; count != gone.Count;)
            {
                count = gone.Count;
                foreach (var row in new List<TeamForgeHierarchyState>(rows.Values))
                    if (gone.ContainsKey(row.ParentObjectId) && !local.ContainsKey(row.ObjectId) && LastShared.Rows.ContainsKey(Key(sceneId, row.ObjectId)))
                    {
                        rows.Remove(row.ObjectId);
                        gone.Add(row.ObjectId, row);
                    }
            }
            foreach (var row in rows.Values)
            {
                if (!gone.TryGetValue(row.ParentObjectId, out var parent)) continue;
                if (local.TryGetValue(row.ObjectId, out var target))
                {
                    // It was here all along, and stays where it is.
                    row.ParentObjectId = ParentIdOf(target, idOf);
                    row.Transform = OwnPose(target, row) ?? row.Transform;
                    continue;
                }
                var top = parent;
                for (; parent != null; gone.TryGetValue(parent.ParentObjectId, out parent))
                {
                    top = parent;
                    row.ParentObjectId = parent.ParentObjectId;
                    // Where it is in a Canvas depends on that Canvas.
                    if (row.Transform == null || row.Transform.HasRectLayout || parent.Transform == null) continue;
                    var scale = parent.Transform.LocalScale;
                    row.Transform.LocalPosition = parent.Transform.LocalPosition +
                        parent.Transform.LocalRotation * Vector3.Scale(scale, row.Transform.LocalPosition);
                    row.Transform.LocalRotation = parent.Transform.LocalRotation * row.Transform.LocalRotation;
                    row.Transform.LocalScale = Vector3.Scale(scale, row.Transform.LocalScale);
                }
                TeamForgeTeammateNews.Tell($"While you were disconnected, a teammate put '{row.Name}' in '{top.Name}', which you had deleted. " +
                    $"It was kept, and is now next to where '{top.Name}' was.",
                    $"연결이 끊긴 동안 내가 지운 '{top.Name}' 안에 팀원이 '{row.Name}'을(를) 넣었어요. '{row.Name}'은(는) 남겨서 '{top.Name}'이(가) 있던 자리 옆에 두었어요.");
            }
            foreach (var id in gone.Keys) LastShared.Plan.DeletedKeys.Add(Key(sceneId, id));
        }

        // Of a Prefab instance that is here, a part is only missing because someone took it out here.
        // It can have been shared after what was known last, as when its Scene was closed at that moment.
        private static void TakeOutParts(string sceneId, Dictionary<string, TeamForgeHierarchyState> rows, Dictionary<string, TeamForgeHierarchyState> gone,
            Dictionary<string, GameObject> local, Dictionary<GameObject, string> idOf)
        {
            bool IsTakenOut(GameObject parent, TeamForgeHierarchyState part)
            {
                var root = PrefabUtility.GetOutermostPrefabInstanceRoot(parent);
                // What was taken out of the file before it was saved was shared, so a teammate has put this back.
                if (root == null || LastShared.AsInFile.Contains(sceneId)) return false;
                var removed = PrefabUtility.GetRemovedGameObjects(root);
                var fromHere = removed.FindAll(one => one.parentOfRemovedGameObjectInInstance == parent);
                var missing = 0;
                foreach (var shared in new[] { rows, gone })
                    foreach (var row in shared.Values)
                        if (row.PrefabPart && row.ParentObjectId == part.ParentObjectId && !local.ContainsKey(row.ObjectId)) missing++;
                // One can have had another name than in the asset, and the asset can have a part more by now.
                return (missing <= fromHere.Count || fromHere.Exists(one => one.assetGameObject != null && one.assetGameObject.name == part.Name)) &&
                    // Not when that was shared, and a teammate has put it back since.
                    !(idOf.TryGetValue(root, out var id) && LastShared.Rows.TryGetValue(Key(sceneId, id), out var before) && before.PrefabRemoved?.Length >= removed.Count);
            }
            for (var count = -1; count != gone.Count;)
            {
                count = gone.Count;
                foreach (var row in new List<TeamForgeHierarchyState>(rows.Values))
                    if (row.PrefabPart && !local.ContainsKey(row.ObjectId) && (gone.ContainsKey(row.ParentObjectId) ||
                        (local.TryGetValue(row.ParentObjectId, out var parent) && IsTakenOut(parent, row))))
                    {
                        rows.Remove(row.ObjectId);
                        gone.Add(row.ObjectId, row);
                    }
            }
        }

        // Two moves can each be fine and together put an object inside itself.
        private static void KeepParentUnlessCircular(Dictionary<string, TeamForgeHierarchyState> rows, TeamForgeHierarchyState state, Dictionary<GameObject, string> idOf)
        {
            if (!rows.TryGetValue(state.ObjectId, out var row) || row.ParentObjectId == state.ParentObjectId) return;
            // A group that is not shared yet is above it too, and stays where it is.
            string ParentOf(string id) => rows.TryGetValue(id, out var above) ? above.ParentObjectId
                : TeamForgeObjectIdentity.TryResolveGameObject(id, out var own) && own != null ? ParentIdOf(own, idOf) : string.Empty;
            var passed = new HashSet<string>(StringComparer.Ordinal);
            var id = row.ParentObjectId;
            while (id.Length != 0 && id != state.ObjectId && passed.Add(id)) id = ParentOf(id);
            if (id.Length == 0) return;
            row.ParentObjectId = state.ParentObjectId;
            row.Transform = state.Transform?.Clone();
            LastShared.Plan.Overruled.Add(state.Name);
        }

        private static bool Rejoins(string sceneId) => LastShared.Plan?.SceneIds.Contains(sceneId) == true;

        // The order of a list is put right once, after everything has its
        // parent. Until then an object keeps its place, or goes last.
        private static void KeepPlaceUntilArranged(TeamForgeHierarchyState row)
        {
            var parent = ResolveParent(row);
            // A part is found by its place in the instance.
            if (row.PrefabPart && !TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out _)) return;
            row.SiblingIndex = TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) && target.transform.parent == parent
                ? SiblingIndexOf(target.transform)
                : LocalObjectByKey.Count + LastShared.Plan.Rows.Count;
        }

        // True while the shared parent is still inside the object, because it
        // has not been moved out itself.
        private static bool WaitsForParentToMove(TeamForgeHierarchyState row)
        {
            var parent = ResolveParent(row);
            return parent != null && TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) &&
                parent.IsChildOf(target.transform);
        }

        private static bool ArrangeRejoinedSiblings(out string error)
        {
            error = string.Empty;
            if (LastShared.Plan == null) return true;
            foreach (var (sceneId, parentId, objectIds) in LastShared.Plan.Orders)
            {
                GameObject parent = null;
                if (parentId.Length != 0 && (!LocalObjectByKey.TryGetValue(Key(sceneId, parentId), out parent) || parent == null)) continue;
                var under = parent != null ? parent.transform : null;
                var members = new List<GameObject>();
                foreach (var objectId in objectIds)
                    if (LocalObjectByKey.TryGetValue(Key(sceneId, objectId), out var member) && member != null && member.transform.parent == under)
                        members.Add(member);
                var inOrder = true;
                for (var index = 1; index < members.Count && inOrder; index++)
                    inOrder = SiblingIndexOf(members[index - 1].transform) < SiblingIndexOf(members[index].transform);
                if (inOrder) continue;

                // What is not shared yet goes after what is.
                var known = new HashSet<GameObject>(members);
                foreach (var child in SharedChildrenOf(under, members[0].scene))
                    if (!known.Contains(child.gameObject)) members.Add(child.gameObject);
                // What a Prefab defines stays; each of the others goes right
                // after the one before it.
                for (var index = 0; index < members.Count; index++)
                {
                    if (HasPrefabDefinedPlacement(members[index])) continue;
                    var place = index == 0 ? 0 : SiblingIndexOf(members[index - 1].transform) + 1;
                    SetSiblingIndexOf(members[index].transform, SiblingIndexOf(members[index].transform) < place ? place - 1 : place);
                    RecordPrefabOverride(members[index].transform, members[index]);
                }
                for (var index = 1; index < members.Count; index++)
                    if (SiblingIndexOf(members[index - 1].transform) > SiblingIndexOf(members[index].transform))
                    {
                        error = "The Session's order would restructure a Prefab instance.";
                        return false;
                    }
                EditorSceneManager.MarkSceneDirty(members[0].scene);
            }
            return true;
        }

        // Once the Session's own rows are the authority again.
        private static void FinishRejoin()
        {
            var plan = LastShared.Plan;
            LastShared.Clear();
            Held.KeepMissed(plan?.DeletedKeys);
            if (plan == null || plan.SceneIds.Count == 0) return;
            foreach (var key in plan.DeletedKeys)
            {
                if (!Held.IsNeverHere(key)) LocalObjectByKey[key] = null;
                Held.Miss(key); // For when the deletion is undone.
            }
            foreach (var (state, target) in plan.Poses)
                if (target != null) TeamForgeTransformSyncService.ShareKeptPose(state, target);
            if (plan.Overruled.Count != 0)
                TeamForgeTeammateNews.Tell("While you were disconnected, a teammate changed the same thing. Theirs was kept on: " +
                    string.Join(", ", plan.Overruled) + ".",
                    "연결이 끊긴 동안 팀원도 같은 것을 바꿨어요. 팀원이 바꾼 쪽으로 맞춘 오브젝트: " + string.Join(", ", plan.Overruled));
        }
    }
}
