using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A shared object is made from a Prefab or model that is not in this Project (#1143). What
    // it lacks here is not deleted for anyone. The user is told which file it is, and sharing
    // goes on once that is here.
    public static partial class TeamForgeHierarchySyncService
    {
        // The Prefab or model of a shared object, and the name of that object: it was deleted here, or
        // needs a package that only teammates have. Joining again is of no use before it is there.
        private static (string Guid, string Name) _missingSource;
        // What Unity left in its place in the open Scenes. Whoever deletes that too means to delete the object.
        private static readonly List<GameObject> Remains = new List<GameObject>();
        private static string _givenUpSource;
        // Many a Scene has some from long ago.
        private static readonly HashSet<GameObject> KnownBroken = new HashSet<GameObject>();
        // A Prefab or model came, changed or went since the last look at the Scenes.
        private static bool _sourcesChanged;
        private const int GuidLength = 32;
        private static double _nextSourceCheckAt;

        private static string MissesSource(TeamForgeHierarchyState root, string guid, params GameObject[] remains)
        {
            _missingSource = (guid, root.Name);
            Remains.Clear();
            Remains.AddRange(remains);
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
        // for each. Nobody deleted those instances, so they stay for teammates. Says it when one of the `shared` rows is of these.
        private static bool LostSource(string sceneId, List<TeamForgeHierarchyState> shared, Predicate<TeamForgeHierarchyState> isHere, out string error)
        {
            error = null;
            if (!TryFindLoadedScene(sceneId, out var scene)) return false;
            var broken = BrokenIn(scene).FindAll(target => !KnownBroken.Contains(target));
            if (broken.Count == 0) return false;
            var numbers = broken.ConvertAll(target => GlobalObjectId.GetGlobalObjectIdSlow(target).targetPrefabId);
            Dictionary<string, TeamForgeHierarchyState> rows = null;
            foreach (var row in shared)
            {
                if (isHere(row)) continue;
                rows ??= ToDictionary(shared);
                var instance = InstanceInFile(row);
                // That of the whole instance, which is what the user knows by name.
                var top = row;
                while (rows.TryGetValue(top.ParentObjectId, out var parent) && (top.PrefabPart || (instance != 0 && InstanceInFile(parent) == instance))) top = parent;
                var guid = !string.IsNullOrEmpty(top.PrefabAssetGuid) ? top.PrefabAssetGuid
                    : PrefabLinks.ByKey.TryGetValue(Key(sceneId, top.ObjectId), out var link) && link.Length >= GuidLength ? link.Substring(0, GuidLength) : string.Empty;
                // The link is not known when the file went before this Session.
                var isInFile = instance != 0 && numbers.Contains(instance);
                if (guid.Length == 0 && !isInFile) continue;
                if (guid.Length == 0) guid = SourceInFile(scene.path, instance);
                // It can also be one that is nested in the Prefab.
                var lacking = guid.Length == 0 ? guid : MissingSourceIn(guid);
                var ofThis = broken.FindAll(target => isInFile && numbers[broken.IndexOf(target)] == instance);
                // Or it was given another Prefab here since.
                if (lacking == null && ofThis.Count != 0 && LostName.Match(ofThis[0].name) is { Success: true } lost) lacking = lost.Groups[1].Value;
                if (lacking == null || lacking == _givenUpSource) continue;
                error = MissesSource(top, lacking, (ofThis.Count != 0 ? ofThis : broken).ToArray());
                return true;
            }
            return false;
        }

        // The number of the Prefab instance that a saved object is of, in the file of its Scene. 0 for any other.
        private static ulong InstanceInFile(TeamForgeHierarchyState row) => GlobalObjectId.TryParse(row.ObjectId, out var id) ? id.targetPrefabId : 0;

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

        // The user deleted what was left of it, so it is about to be deleted for everyone.
        private static bool IsGivenUp(TeamForgeHierarchyState row) => _givenUpSource != null && !string.IsNullOrEmpty(row.PrefabAssetGuid) &&
            MissingSourceIn(row.PrefabAssetGuid) == _givenUpSource &&
            LastShared.Rows.ContainsKey(Key(row.SceneId, row.ObjectId)) && !TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out _);

        private static List<GameObject> BrokenIn(Scene scene)
        {
            var broken = new List<GameObject>();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var node in root.GetComponentsInChildren<Transform>(true))
                    if (PrefabUtility.IsPrefabAssetMissing(node.gameObject) || IsLeftOfNested(node.gameObject)) broken.Add(node.gameObject);
            return broken;
        }

        // For a Prefab that was in another one, Unity puts a plain object into the one that is still here, and only its name says so.
        private static bool IsLeftOfNested(GameObject target) => PrefabUtility.IsPartOfPrefabInstance(target) && LostName.IsMatch(target.name);

        private static readonly Regex LostName = new Regex(@"\(Missing Prefab with guid: ([0-9a-f]{32})\)", RegexOptions.CultureInvariant);

        // A broken instance is not shared. Once its Prefab is back it is, and every teammate has it in the file of the
        // Scene. All give it the same name there, or each would share one of their own.
        internal static string NameInFile(string fileId)
        {
            using (var sha = SHA256.Create())
            {
                var name = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(fileId)), 0, 16).Replace("-", string.Empty).ToLowerInvariant();
                return $"tf:{name.Substring(0, 12)}5{name.Substring(13)}";
            }
        }

        // Any other new name is a random GUID, which has a 4 there.
        private static bool IsNameInFile(string objectId) => TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId) && objectId[15] == '5';

        private static string TakeNameInFile(string sceneId, GameObject target, string fileId)
        {
            if (string.IsNullOrEmpty(fileId) || !PrefabUtility.IsPartOfPrefabInstance(target) || Authoritative.IsTombstoned(sceneId, fileId) ||
                TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out _)) return null;
            var name = NameInFile(fileId);
            return !Authoritative.IsTombstoned(sceneId, name) && !TeamForgeHierarchyIdentityRegistry.TryResolve(name, out _) &&
                TeamForgeHierarchyIdentityRegistry.BindLogical(name, target) ? name : null;
        }

        // A teammate's was whole again first.
        private static void TakeNamesInFile(List<TeamForgeHierarchyState> rows)
        {
            HashSet<string> looked = null;
            foreach (var row in rows)
            {
                if (!IsNameInFile(row.ObjectId) || (looked != null && looked.Contains(row.SceneId)) ||
                    TeamForgeHierarchyIdentityRegistry.TryResolve(row.ObjectId, out _) || !TryFindLoadedScene(row.SceneId, out var scene)) continue;
                (looked ??= new HashSet<string>(StringComparer.Ordinal)).Add(row.SceneId);
                var names = new HashSet<string>(rows.ConvertAll(one => one.ObjectId), StringComparer.Ordinal);
                // What was broken a moment ago may be whole.
                Generated.Invalidate();
                foreach (var target in ObjectsIn(scene))
                    if (PrefabUtility.IsPartOfPrefabInstance(target) && TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var fileId) &&
                        names.Contains(NameInFile(fileId))) TakeNameInFile(row.SceneId, target, fileId);
            }
        }

        // Nothing of the shared Scenes is missing. What is broken in them was so before.
        private static void NoteNothingMissing()
        {
            _sourcesChanged = false;
            _givenUpSource = null;
            KnownBroken.Clear();
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (SceneManager.GetSceneAt(index) is { isLoaded: true } scene) KnownBroken.UnionWith(BrokenIn(scene));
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

        // The file is back, or the user does without it.
        private static void RejoinOnceNothingIsMissing()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < _nextSourceCheckAt || IsPlayScene || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            _nextSourceCheckAt = now + 1d;
            if (IsSourceHere(_missingSource.Guid)) TeamForgeConnectionService.Reconnect("What was missing is here now. The shared Scene is brought up to date.");
            else if (Remains.Count != 0 && Remains.TrueForAll(target => target == null))
            {
                _givenUpSource = _missingSource.Guid;
                TeamForgeConnectionService.Reconnect("What was left of the missing Prefab is deleted. The shared Scene is brought up to date.");
            }
        }
    }
}
