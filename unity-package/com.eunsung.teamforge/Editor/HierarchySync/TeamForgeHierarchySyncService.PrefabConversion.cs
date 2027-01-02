using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // An object someone made a Prefab from, or a Prefab instance someone
    // unpacked (#1143). For Unity it is the same object with another origin,
    // which a shared row cannot change. It is shared as a new object in place
    // of the old one, so teammates get an instance, or plain objects, too.
    // The same goes for an instance whose Prefab someone changed so that its
    // rows no longer say what it has, and for one whose overrides someone
    // applied to the Prefab or reverted: teammates still have them.
    public static partial class TeamForgeHierarchySyncService
    {
        private const double ConversionRetrySeconds = 1.0;
        private const double RenewalSeconds = 5.0;
        private const int MaximumRenewedAtOnce = 8;
        private const double UndoSeconds = 5.0;

        private static class PrefabLinks
        {
            // The Prefab asset each shared object is the outermost instance of
            // and its shape, or empty, as of the last scan.
            internal static readonly Dictionary<string, string> ByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            // Rows whose object already has a new identity here.
            internal static readonly HashSet<string> Retired = new HashSet<string>(StringComparer.Ordinal);
            // By asset path: what of a Prefab the rows of an instance repeat.
            internal static readonly Dictionary<string, (string Shape, string Order, bool HasParts)> Shapes =
                new Dictionary<string, (string, string, bool)>(StringComparer.Ordinal);
            // By GUID: which Prefab or model in it is not here, if any.
            internal static readonly Dictionary<string, string> Missing = new Dictionary<string, string>(StringComparer.Ordinal);
            // Instances with overrides that are none any more. As overrides of
            // teammates, they would hide what changes in the Prefab later.
            internal static readonly HashSet<GameObject> Settled = new HashSet<GameObject>();
            // Those applied, with the version of the Prefab that made: an undo takes it back.
            internal static readonly Dictionary<GameObject, string> Applied = new Dictionary<GameObject, string>();
            internal static double UndoneAt = double.NegativeInfinity;
            // A teammate has one of the objects selected, or it is not their turn yet.
            internal static bool Waiting;
            // Gone for teammates until they are shared again. A few at a time, so
            // that a connection that ends here leaves no more than those so.
            internal static readonly List<GameObject> Renewing = new List<GameObject>();
            internal static double RenewingSince;
            internal static double NextTry;
            // What teammates know by another name now. Looking for what refers to
            // those takes a while in a large Scene, so once after many of them.
            internal static readonly HashSet<GameObject> Renewed = new HashSet<GameObject>();
            internal static bool IsAtIt;
            // A teammate changed a Prefab, and is about to say what that did to
            // its instances here.
            internal static double LeftToTeammateSince = double.NegativeInfinity;
            // What this user changed meanwhile.
            internal static readonly HashSet<GameObject> EditedSince = new HashSet<GameObject>();
            // The object of each retired row, until that one is deleted for everyone.
            internal static readonly Dictionary<string, GameObject> Outgoing = new Dictionary<string, GameObject>(StringComparer.Ordinal);

            internal static void Forget(string key)
            {
                ByKey.Remove(key);
                Retired.Remove(key);
                Outgoing.Remove(key);
            }

            internal static void Clear()
            {
                ByKey.Clear();
                Retired.Clear();
                Outgoing.Clear();
                EditedSince.Clear();
                Shapes.Clear();
                Missing.Clear();
                Settled.Clear();
                Applied.Clear();
                Renewed.Clear();
                PrefabParts.ForgetOutdated();
                Renewing.Clear();
                LeftToTeammateSince = double.NegativeInfinity;
            }
        }

        // The saved ID of such a row still finds the object, which is to be shared
        // anew and does not go with it.
        private static bool IsRetired(string sceneId, string objectId) => PrefabLinks.Retired.Contains(Key(sceneId, objectId));

        internal static void NotePrefabsChanged() => NoteAssetsChanged(hasPrefab: true);

        // Without a Prefab or model among them, all objects are as they were.
        internal static void NoteAssetsChanged(bool hasPrefab)
        {
            if (hasPrefab)
            {
                PrefabLinks.Shapes.Clear();
                PrefabLinks.Missing.Clear();
                _sourcesChanged = true;
                CompareApplied();
            }
            if (_wasConnected && (hasPrefab || _newSceneWaits)) _scanScheduled = true;
            _newSceneSaved |= _newSceneWaits;
            _newSceneWaits = false;
        }

        private static void InitializePrefabConversion()
        {
            PrefabUtility.prefabInstanceApplied += instance =>
            {
                if (NoteSettled(instance) is { } root) PrefabLinks.Applied[root] = VersionOfPrefab(root);
            };
            PrefabUtility.prefabInstanceReverted += instance => NoteSettled(instance);
        }

        // Its outermost instance, when that is one that teammates have.
        private static GameObject NoteSettled(GameObject instance)
        {
            if (!TracksComponentEdits || TeamForgeRemoteApplyScope.IsActive || instance == null || IsPrefabModeObject(instance)) return null;
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(instance);
            if (root == null || !TryFindSharedRow(root, out _) ||
                !(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root) is { } path && path.StartsWith("Assets/", StringComparison.Ordinal))) return null;
            PrefabLinks.Settled.Add(root);
            _scanScheduled = true;
            return root;
        }

        // With the Prefabs in it: an override can be applied to one of those.
        private static string VersionOfPrefab(GameObject root)
        {
            var versions = new StringBuilder();
            foreach (var path in AssetDatabase.GetDependencies(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), true))
                if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) versions.Append(TeamForgeNewAssets.VersionOf(AssetDatabase.AssetPathToGUID(path), path));
            return versions.ToString();
        }

        private static void NoteUndoneApply()
        {
            PrefabLinks.UndoneAt = EditorApplication.timeSinceStartup;
            CompareApplied();
        }

        // Undoing it gives the overrides back without another word of Unity's,
        // before or after the file of the Prefab is as it was.
        private static void CompareApplied()
        {
            if (PrefabLinks.Applied.Count == 0) return;
            var isUndone = EditorApplication.timeSinceStartup < PrefabLinks.UndoneAt + UndoSeconds;
            foreach (var root in new List<GameObject>(PrefabLinks.Applied.Keys))
            {
                if (root == null || !PrefabUtility.IsOutermostPrefabInstanceRoot(root) || PrefabUtility.IsPrefabAssetMissing(root))
                {
                    PrefabLinks.Applied.Remove(root);
                    continue;
                }
                var version = VersionOfPrefab(root);
                if (version == PrefabLinks.Applied[root]) continue;
                PrefabLinks.Applied[root] = version;
                if (isUndone) PrefabLinks.Settled.Add(root);
            }
        }

        // Still at it.
        private static bool _redraws;

        private static void NoteTeammatesChange(string kind)
        {
            // An Editor that nobody is working in at the moment draws its windows
            // late. Once for all that arrived together.
            if (!_redraws)
            {
                _redraws = true;
                EditorApplication.delayCall += () =>
                {
                    _redraws = false;
                    EditorApplication.RepaintHierarchyWindow();
                    SceneView.RepaintAll();
                };
            }
            if (!double.IsInfinity(PrefabLinks.LeftToTeammateSince) && (kind == "create_object" || kind == "delete_object")) NoteTeammatesPrefab();
        }

        internal static void NoteTeammatesPrefab() => PrefabLinks.LeftToTeammateSince = EditorApplication.timeSinceStartup;

        // Whoever changed the Prefab renews its instances. When that Editor
        // does not have the Scene open, the others do, one after the other.
        private static bool LeavesPrefabToTeammate()
        {
            var passed = EditorApplication.timeSinceStartup - PrefabLinks.LeftToTeammateSince;
            if (double.IsInfinity(passed)) return false;
            var turn = Math.Max(0, TeamForgePresenceService.Registry.Snapshot().FindIndex(member => member.userId == TeamForgeConnectionService.Settings.UserId.Trim()));
            if (passed < 1.5 + turn) return true;
            if (passed < 4 + 3 * turn)
                foreach (var pair in LocalObjectByKey)
                    if (pair.Value != null && Authoritative.TryPeekByKey(pair.Key, out var row) && NeedsRenewal(pair.Key, row, PrefabLinkOf(pair.Value))) return true;
            PrefabLinks.LeftToTeammateSince = double.NegativeInfinity;
            PrefabLinks.EditedSince.Clear();
            return false;
        }

        // An instance is made anew as its row says, so what this user changes in it goes out before that.
        private static bool SendEditOfInstance()
        {
            foreach (var target in new List<GameObject>(PrefabLinks.EditedSince))
            {
                if (target != null && TryFindSharedRow(target, out var row))
                {
                    // It goes out as soon as it can.
                    if (ParentLockedByOther(row.SceneId, row.ObjectId) || !TeamForgeColliderSyncService.IsSceneEditReady(row.SceneId)) continue;
                    // A part can have its new name, and all else that is not its own, from the Prefab.
                    var isPart = PrefabUtility.IsPartOfPrefabInstance(target) && !PrefabUtility.IsOutermostPrefabInstanceRoot(target);
                    var edited = row.Clone();
                    if (!isPart) edited.Name = NameOf(target);
                    var isActiveShared = TeamForgeConnectionService.HierarchyActiveStateAvailable && !string.IsNullOrEmpty(row.ActiveState) &&
                        !TeamForgeAnimationPreview.DrivesActive(target) && (!isPart || IsItsOwn(target, "m_IsActive"));
                    if (isActiveShared) edited.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    var isDifferent = TeamForgeConnectionService.HierarchyObjectSettingsAvailable && row.TracksObjectSettings && row.ObjectSettingsDiffer(target) &&
                        (!isPart || IsItsOwn(target, "m_TagString", "m_Layer", "m_StaticEditorFlags"));
                    if (isDifferent) edited.CaptureObjectSettings(target);
                    var kind = edited.Name != row.Name ? "rename_object" : edited.ActiveState != row.ActiveState ? "set_active_state"
                        : isDifferent ? "set_object_settings" : null;
                    if (kind != null) return SendOperation(CreateOperation(kind, edited, row));
                }
                PrefabLinks.EditedSince.Remove(target);
            }
            return false;
        }

        // Someone changed it in this instance, and the Prefab has it otherwise.
        private static bool IsItsOwn(GameObject part, params string[] paths)
        {
            using (var serialized = new SerializedObject(part))
                return Array.Exists(paths, path => serialized.FindProperty(path)?.prefabOverride == true);
        }

        // What teammates changed in an object that is made anew goes along with it.
        private static void TakeEditsOfOutgoing()
        {
            if (PrefabLinks.Outgoing.Count == 0 || ComponentEdits.ToApply.Count == 0) return;
            foreach (var key in new List<string>(ComponentEdits.ToApply))
                if (PrefabLinks.Outgoing.ContainsKey(key) && ComponentEdits.ToApply.Remove(key)) ApplySharedComponentEdits(key);
        }

        private static void TakeEditOfOutgoing(TeamForgeHierarchyState row)
        {
            var key = Key(row.SceneId, row.ObjectId);
            if (!PrefabLinks.Outgoing.TryGetValue(key, out var target) || target == null || !Authoritative.TryPeekByKey(key, out var before)) return;
            if (row.Name != before.Name) target.name = row.Name;
            if (row.ActiveState != before.ActiveState && TeamForgeHierarchyState.TryGetActiveSelf(row.ActiveState, out var isActive)) target.SetActive(isActive);
            if (row.TracksObjectSettings && (row.Tag != before.Tag || row.Layer != before.Layer || row.StaticFlags != before.StaticFlags)) row.ApplyObjectSettings(target);
            RecordPrefabOverride(target, target);
            ApplySharedValuesOver(before, row, target, exists: true, lookBeforeReload: false);
        }

        // What it is here, by PrefabLinkOf, and what teammates have.
        private static bool IsAnotherPrefab(TeamForgeHierarchyState row, string link) =>
            !string.IsNullOrEmpty(row.PrefabAssetGuid) && !link.StartsWith(row.PrefabAssetGuid, StringComparison.Ordinal);

        private static bool NeedsRenewal(string key, TeamForgeHierarchyState row, string link) => link != null &&
            (IsAnotherPrefab(row, link) || (PrefabLinks.ByKey.TryGetValue(key, out var before) && before != link) ||
             (link.Length != 0 && TeamForgeConnectionService.AssetFilesAvailable && IsOfAnotherVersion(row, AssetDatabase.GUIDToAssetPath(row.PrefabAssetGuid)))) &&
            (link.Length == 0 || MissingSourceIn(link.Substring(0, GuidLength)) == null);

        // The parts of the Prefab are others now than those teammates have. One without parts has no order to tell.
        private static bool IsOfAnotherVersion(TeamForgeHierarchyState row, string path) =>
            !string.IsNullOrEmpty(row.PrefabAssetGuid) && !string.IsNullOrEmpty(path) &&
            (!string.IsNullOrEmpty(row.PrefabSourceOrderHash) ? ShapeOf(path).Order != row.PrefabSourceOrderHash
                : TeamForgeConnectionService.PrefabSourceOrderAvailable && ShapeOf(path).HasParts &&
                  !Authoritative.PeekChildren(row.SceneId, row.ObjectId).Exists(child => child.PrefabPart));

        // Of an object that was in the Scene before the Session, the row does not say it.
        private static bool IsPlainForAll(TeamForgeHierarchyState row) =>
            TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) && !row.PrefabPart && string.IsNullOrEmpty(row.PrefabAssetGuid);

        // Teammates who have that Scene open could not tell which part is which.
        internal static bool IsPlacedInClosedScene(string changed)
        {
            foreach (var sceneId in AuthoritativeSceneIds)
            {
                if (TryFindLoadedScene(sceneId, out _)) continue;
                foreach (var row in Authoritative.SceneSnapshot(sceneId))
                {
                    if (string.IsNullOrEmpty(row.PrefabAssetGuid)) continue;
                    var path = AssetDatabase.GUIDToAssetPath(row.PrefabAssetGuid);
                    if (IsOfAnotherVersion(row, path) &&
                        Array.IndexOf(AssetDatabase.GetDependencies(path, true), changed) >= 0) return true;
                }
            }
            return false;
        }

        private static (string Shape, string Order, bool HasParts) ShapeOf(string path)
        {
            if (PrefabLinks.Shapes.TryGetValue(path, out var known)) return known;
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var text = new StringBuilder();
            void Visit(Transform node)
            {
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(node.gameObject, out var guid, out long id);
                var target = node.gameObject;
                text.Append(guid).Append(id).Append('|').Append(target.activeSelf).Append(target.tag).Append('|').Append(target.layer).Append('|')
                    .Append(TeamForgeHierarchyState.StaticFlagsOf(target)).Append(node.localScale.ToString("R"));
                // Every instance has its own name and place.
                if (node != asset.transform)
                {
                    text.Append(target.name).Append(node.localPosition.ToString("R")).Append(node.localRotation.ToString("R"));
                    if (node is RectTransform rect)
                        text.Append(rect.anchorMin.ToString("R")).Append(rect.anchorMax.ToString("R")).Append(rect.sizeDelta.ToString("R")).Append(rect.pivot.ToString("R"));
                }
                text.Append('(');
                foreach (Transform child in node) Visit(child);
                text.Append(')');
            }
            if (asset != null) Visit(asset.transform);
            return PrefabLinks.Shapes[path] = (TeamForgeNewAssets.HashOf(text.ToString()), PrefabSourceOrderHash(asset) ?? string.Empty,
                asset != null && asset.transform.childCount != 0);
        }

        // Something in an instance that teammates have without it, although its
        // Prefab is the same for everyone: someone undid deleting it.
        private static void NoteReturnedPart(GameObject target)
        {
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(target);
            if (root == null || !TryFindSharedRow(root, out var row)) return;
            var isReturned = !string.IsNullOrEmpty(row.PrefabSourceOrderHash)
                ? ShapeOf(AssetDatabase.GUIDToAssetPath(row.PrefabAssetGuid)).Order == row.PrefabSourceOrderHash
                : TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id) && Authoritative.IsTombstoned(row.SceneId, id);
            if (isReturned && PrefabLinks.Settled.Add(root)) _scanScheduled = true;
        }

        // Taken out of an unpacked instance since. Teammates have it as part of that.
        private static bool IsPartOfRow(TeamForgeHierarchyState row, HashSet<string> rootIds)
        {
            for (var steps = Authoritative.Count; steps > 0 && row != null && row.PrefabPart; steps--)
            {
                if (rootIds.Contains(row.ParentObjectId)) return true;
                Authoritative.TryPeekByKey(Key(row.SceneId, row.ParentObjectId), out row);
            }
            return false;
        }

        // Taken out of an unpacked instance that was deleted since. For teammates it is still a
        // part of that, which cannot go anywhere else.
        private static bool IsLeftOfInstance(TeamForgeHierarchyState row, GameObject target)
        {
            if (!row.PrefabPart || PrefabUtility.IsPartOfPrefabInstance(target)) return false;
            var sceneId = row.SceneId;
            for (var steps = Authoritative.Count; steps > 0 && row != null && row.PrefabPart; steps--)
                Authoritative.TryPeekByKey(Key(sceneId, row.ParentObjectId), out row);
            return row == null || !LocalObjectByKey.TryGetValue(Key(sceneId, row.ObjectId), out var root) || root == null;
        }

        // Nothing is taken from teammates that could not be given back.
        private static bool CanPlaceAgain(GameObject instance, string path) => AssetDatabase.LoadAssetAtPath<GameObject>(path) is { } asset &&
            TeamForgeConnectionService.PrefabOverridesAvailable && TryDescribeOverrides(instance, asset, out _);

        private static bool WaitsForConversion()
        {
            if ((PrefabLinks.Retired.Count == 0 && !PrefabLinks.Waiting) || EditorApplication.timeSinceStartup < PrefabLinks.NextTry) return false;
            PrefabLinks.NextTry = EditorApplication.timeSinceStartup + ConversionRetrySeconds;
            return true;
        }

        // Null when that cannot be told, such as for a deleted asset.
        private static string PrefabLinkOf(GameObject target)
        {
            if (!PrefabUtility.IsOutermostPrefabInstanceRoot(target)) return string.Empty;
            var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(target);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.AssetPathToGUID(path) +
                (TeamForgeConnectionService.AssetFilesAvailable ? ShapeOf(path).Shape : string.Empty);
        }

        // The Prefab can change before the next scan.
        private static void NotePrefabLink(TeamForgeHierarchyState state, GameObject target)
        {
            if (PrefabLinkOf(target) is { } link) PrefabLinks.ByKey[Key(state.SceneId, state.ObjectId)] = link;
        }

        private static void RenewConvertedObjects(Scene scene, string sceneId, HashSet<GameObject> renewed)
        {
            if (!_wasConnected || !_receivedSnapshot || !TeamForgeConnectionService.PrefabInstanceCreateAvailable) return;
            PrefabLinks.Settled.RemoveWhere(root => root == null);
            List<GameObject> converted = null;
            foreach (var pair in LocalObjectByKey)
            {
                var target = pair.Value;
                if (target == null || target.scene != scene || !Authoritative.TryPeekByKey(pair.Key, out var shared) || !(PrefabLinkOf(target) is { } link)) continue;
                // One a teammate made is what its row says, also when it was made into a Prefab here before the first look at it.
                if (!PrefabLinks.ByKey.ContainsKey(pair.Key)) PrefabLinks.ByKey[pair.Key] = IsPlainForAll(shared) ? string.Empty : link;
                if (NeedsRenewal(pair.Key, shared, link) || IsLeftOfInstance(shared, target) ||
                    (PrefabLinks.Settled.Contains(target) && PrefabUtility.IsPartOfPrefabInstance(target)))
                {
                    var root = PrefabUtility.GetOutermostPrefabInstanceRoot(target);
                    (converted ??= new List<GameObject>()).Add(root != null ? root : target);
                }
            }
            PrefabLinks.Waiting = false;
            if (converted == null) return;
            if (PrefabLinks.Renewing.Exists(root => root != null && !TryFindSharedRow(root, out _)) &&
                EditorApplication.timeSinceStartup < PrefabLinks.RenewingSince + RenewalSeconds)
            {
                PrefabLinks.Waiting = PrefabLinks.IsAtIt = true;
                return;
            }
            PrefabLinks.Renewing.Clear();
            foreach (var root in converted)
            {
                if (PrefabLinks.Renewing.Count == MaximumRenewedAtOnce) break;
                // An object inside one of them was found as well.
                if (PrefabLinks.Renewing.Contains(root)) continue;
                // Until teammates can have the asset, they keep the objects as they were.
                if (PrefabUtility.IsPartOfPrefabInstance(root))
                {
                    var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
                    TeamForgeSharedDeletes.NoteUseOf(path);
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal) || TeamForgeNewAssets.IsPrefabOnlyHere(path) ||
                        !CanPlaceAgain(root, path)) continue;
                }
                var members = new List<string>();
                var locked = false;
                var rootIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in LocalObjectByKey)
                    if (pair.Value != null && pair.Value.transform.IsChildOf(root.transform) && Authoritative.TryPeekByKey(pair.Key, out var row) &&
                        PrefabLinkOf(pair.Value) is { } link && IsAnotherPrefab(row, link)) rootIds.Add(row.ObjectId);
                foreach (var pair in LocalObjectByKey)
                {
                    if (pair.Value == null || !Authoritative.TryPeekByKey(pair.Key, out var row) ||
                        (!pair.Value.transform.IsChildOf(root.transform) && !IsPartOfRow(row, rootIds))) continue;
                    members.Add(pair.Key);
                    locked |= ParentLockedByOther(sceneId, row.ObjectId);
                }
                PrefabLinks.Waiting |= locked;
                if (locked || members.Count == 0) continue;
                foreach (var key in members)
                    if (ComponentEdits.ToApply.Remove(key)) ApplySharedComponentEdits(key);
                foreach (var key in members)
                {
                    var target = LocalObjectByKey[key];
                    LocalObjectByKey[key] = null;
                    PrefabLinks.Retired.Add(key);
                    PrefabLinks.Outgoing[key] = target;
                    if (Authoritative.TryPeekByKey(key, out var row) && TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId))
                        TeamForgeHierarchyIdentityRegistry.Retire(row.ObjectId);
                    TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
                    renewed.Add(target);
                }
                // So is a part that was not shared yet. A file of the Scene may have it in the instance before this one.
                foreach (var part in root.GetComponentsInChildren<Transform>(true))
                    if (HasPrefabDefinedPlacement(part.gameObject) && !renewed.Contains(part.gameObject) &&
                        TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(part.gameObject, out var unshared) && !Authoritative.Contains(sceneId, unshared))
                        TeamForgeHierarchyIdentityRegistry.Retire(unshared);
                PrefabLinks.Settled.RemoveWhere(other => other.transform.IsChildOf(root.transform));
                PrefabLinks.Renewing.Add(root);
            }
            if (PrefabLinks.Renewing.Count == 0) return;
            PrefabLinks.RenewingSince = EditorApplication.timeSinceStartup;
            PrefabLinks.Waiting = PrefabLinks.IsAtIt = true;
        }

        private static bool IsTreeLockedByOther(List<TeamForgeHierarchyState> rows, TeamForgeHierarchyState root)
        {
            var tree = new HashSet<string>(StringComparer.Ordinal) { root.ObjectId };
            for (var count = 0; count != tree.Count;)
            {
                count = tree.Count;
                foreach (var row in rows)
                    if (tree.Contains(row.ParentObjectId)) tree.Add(row.ObjectId);
            }
            foreach (var id in tree)
                if (ParentLockedByOther(root.SceneId, id)) return true;
            return false;
        }

        // Teammates know these objects by another name now, so what refers to
        // them has to say it again.
        private static void NoteReferencesToRenewed()
        {
            if (PrefabLinks.Renewed.Count == 0) return;
            NoteReferencesTo(PrefabLinks.Renewed);
            PrefabLinks.Renewed.Clear();
        }

        private static void NoteReferencesTo(HashSet<GameObject> targets, HashSet<Component> gone = null)
        {
            if (!TracksComponentEdits) return;
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.isLoaded || !TryGetSceneId(scene, out var sceneId) || !AuthoritativeSceneIds.Contains(sceneId)) continue;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var component in root.GetComponentsInChildren<Component>(true))
                        if (component != null && !(component is Transform) && (gone != null || !targets.Contains(component.gameObject)) &&
                            ReferencesTo(targets, gone, component) is { } paths) ComponentEdits.Tracker.NoteRenamed(component, paths);
            }
        }

        // Null when it has none.
        private static List<string> ReferencesTo(HashSet<GameObject> targets, HashSet<Component> gone, Component component)
        {
            List<string> paths = null;
            using (var serialized = new SerializedObject(component))
            {
                var property = serialized.GetIterator();
                for (var enter = true; property.Next(enter);)
                {
                    enter = property.propertyType == SerializedPropertyType.Generic;
                    if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_GameObject") continue;
                    var value = property.objectReferenceValue;
                    var owner = value is Component other ? other.gameObject : value as GameObject;
                    if (owner != null ? targets.Contains(owner) : gone != null && TeamForgeAssetReference.IsTo(property, gone)) (paths ??= new List<string>()).Add(property.propertyPath);
                }
            }
            return paths;
        }
    }
}
