using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A Prefab instance placed in a Scene during the Session (#1143, #600).
    // A signed Scene can still have locally changed Prefab assets. Check
    // the source order before binding children by parent and sibling index.
    // Names are instance overrides and cannot identify source objects.
    public static partial class TeamForgeHierarchySyncService
    {
        private sealed class PrefabPlacement
        {
            internal string AssetGuid;
            internal string SourceOrderHash;
            internal TeamForgePrefabPartDto[] Parts;
            internal string[] ChildScaleIds;
            internal string[] ChildActiveIds;
            // Null for an instance that is as its asset has it.
            internal List<string> Removed;
        }

        // The new outermost Prefab instance roots in one Scene that can be
        // shared, keyed by object id. A candidate that does not qualify is
        // simply left out and keeps the local Prefab slot behavior.
        private static Dictionary<string, PrefabPlacement> FindPrefabPlacements(string sceneId,
            List<TeamForgeHierarchyState> current, Dictionary<string, TeamForgeHierarchyState> previousById,
            Dictionary<string, TeamForgeHierarchyState> currentById, Dictionary<string, GameObject> currentObjects)
        {
            if (!TeamForgeConnectionService.PrefabInstanceCreateAvailable) return null;
            Dictionary<string, PrefabPlacement> placements = null;
            foreach (var added in current)
            {
                if (previousById.ContainsKey(added.ObjectId) ||
                    !currentObjects.TryGetValue(Key(sceneId, added.ObjectId), out var instance) || instance == null ||
                    !PrefabUtility.IsOutermostPrefabInstanceRoot(instance) || IsPrefabModeObject(instance) || HasNoRoom(instance) ||
                    !IsNewSessionObject(sceneId, instance, added.ObjectId, previousById)) continue;
                // Placing inside another instance adds an object to that
                // instance, which its own asset does not describe.
                var parent = instance.transform.parent;
                if (!TeamForgeConnectionService.PrefabOverridesAvailable &&
                    parent != null && PrefabUtility.IsPartOfPrefabInstance(parent.gameObject)) { UnityEngine.Debug.Log($"DIAG noplace 1 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance);
                TeamForgeSharedDeletes.NoteUseOf(assetPath);
                if (string.IsNullOrEmpty(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal) ||
                    TeamForgeNewAssets.IsPrefabOnlyHere(assetPath)) { UnityEngine.Debug.Log($"DIAG noplace 2 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}' {TeamForgeNewAssets.DescribeOnlyHere(assetPath)}"); continue; }
                var guid = AssetDatabase.AssetPathToGUID(assetPath);
                if (!TeamForgeHierarchyState.IsPrefabAssetGuid(guid)) { UnityEngine.Debug.Log($"DIAG noplace 3 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                if (asset == null) { UnityEngine.Debug.Log($"DIAG noplace 4 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                List<Transform> childScales = null;
                GameObject activeChild = null;
                List<string> removed = null;
                var changed = PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false) || PrefabRootSettingsDifference(instance, asset) != 0 ||
                    instance.activeSelf != asset.activeSelf || HasChildPlacementDifference(instance.transform, asset.transform);
                // A few single changes also reach an older Editor.
                if (changed && !HasOnlySupportedPlacementOverrides(instance, asset, added, out childScales, out activeChild))
                {
                    if (!TeamForgeConnectionService.PrefabOverridesAvailable || !TryDescribeOverrides(instance, asset, out removed)) { UnityEngine.Debug.Log($"DIAG noplace 5 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                    childScales = null;
                    activeChild = null;
                }

                var parts = new List<TeamForgePrefabPartDto>();
                if (!TryCollectPrefabParts(sceneId, instance.transform, added.ObjectId, previousById, currentById, parts))
                    { UnityEngine.Debug.Log($"DIAG noplace 6 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                string order = null;
                if ((parts.Count > 0 || removed?.Count > 0) && TeamForgeConnectionService.PrefabSourceOrderAvailable)
                {
                    order = PrefabSourceOrderHash(asset);
                    if (order == null) { UnityEngine.Debug.Log($"DIAG noplace 7 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                }
                string[] scaleIds = null;
                if (childScales != null && childScales.Count > 0)
                {
                    if (order == null || !TryGetPrefabChildScaleIds(childScales, currentById, parts, out scaleIds)) { UnityEngine.Debug.Log($"DIAG noplace 8 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                }
                string[] activeIds = null;
                if (activeChild != null)
                {
                    if (order == null || !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(activeChild, out var id) ||
                        !currentById.TryGetValue(id, out var row) ||
                        row.ActiveState != TeamForgeHierarchyState.ActiveStateOf(activeChild) ||
                        !parts.Exists(part => part.objectId == id && part.activeState == row.ActiveState)) { UnityEngine.Debug.Log($"DIAG noplace 9 {instance.name} path '{PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance)}'"); continue; }
                    activeIds = new[] { id };
                }
                (placements ??= new Dictionary<string, PrefabPlacement>(StringComparer.Ordinal))[added.ObjectId] =
                    new PrefabPlacement { AssetGuid = guid, Parts = parts.ToArray(), SourceOrderHash = order, ChildScaleIds = scaleIds, ChildActiveIds = activeIds,
                        Removed = removed };
            }
            return placements;
        }

        private const int PrefabTagChanged = 1;
        private const int PrefabLayerChanged = 2;
        private const int PrefabStaticChanged = 4;

        private static int PrefabRootSettingsDifference(GameObject instance, GameObject source) =>
            (instance.tag != source.tag ? PrefabTagChanged : 0) |
            (instance.layer != source.layer ? PrefabLayerChanged : 0) |
            (TeamForgeHierarchyState.StaticFlagsOf(instance) != TeamForgeHierarchyState.StaticFlagsOf(source)
                ? PrefabStaticChanged : 0);

        private static readonly int KnownPrefabStaticFlags = KnownStaticFlagMask();

        private static int KnownStaticFlagMask()
        {
            var mask = 0;
            foreach (StaticEditorFlags flag in Enum.GetValues(typeof(StaticEditorFlags)))
            {
                var bit = (int)flag;
                if (bit > 0 && (bit & (bit - 1)) == 0) mask |= bit;
            }
            return mask;
        }

        // The existing server stores objectSettingsChanged and excludes
        // non-capable present/late peers only on non-default creates.
        private static bool NonDefaultPrefabPlacementSettings(TeamForgeHierarchyState row) =>
            row.TracksObjectSettings && (row.Tag != TeamForgeHierarchyState.DefaultTag ||
                row.Layer != 0 || row.StaticFlags != 0);

        private static bool HasChildPlacementDifference(Transform instance, Transform source)
        {
            if (ChildCountOf(instance) != source.childCount) return true;
            for (var index = 0; index < source.childCount; index++)
            {
                var child = ChildOf(instance, index);
                var original = source.GetChild(index);
                if (!child.localScale.Equals(original.localScale) || child.gameObject.activeSelf != original.gameObject.activeSelf ||
                    PrefabRootSettingsDifference(child.gameObject, original.gameObject) != 0 ||
                    HasChildPlacementDifference(child, original)) return true;
            }
            return false;
        }

        private static bool TryGetPrefabChildScaleIds(List<Transform> scaled,
            Dictionary<string, TeamForgeHierarchyState> currentById, List<TeamForgePrefabPartDto> parts, out string[] ids)
        {
            ids = null;
            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in scaled)
            {
                if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target.gameObject, out var id) ||
                    !currentById.TryGetValue(id, out var row) || row.Transform == null || row.Transform.HasRectLayout ||
                    !row.Transform.LocalScale.Equals(target.localScale) || !selected.Add(id)) return false;
            }
            var ordered = new List<string>();
            foreach (var part in parts)
                if (selected.Contains(part.objectId)) ordered.Add(part.objectId);
            if (ordered.Count != selected.Count) return false;
            ids = ordered.ToArray();
            return true;
        }

        private static bool HasOnlySupportedPlacementOverrides(GameObject instance, GameObject asset,
            TeamForgeHierarchyState captured, out List<Transform> childScales, out GameObject activeChild)
        {
            childScales = null;
            activeChild = null;
            var allModifications = PrefabUtility.GetPropertyModifications(instance);
            var addedComponents = PrefabUtility.GetAddedComponents(instance);
            if (asset == null || allModifications == null ||
                PrefabUtility.GetAddedGameObjects(instance).Count != 0 ||
                PrefabUtility.GetRemovedGameObjects(instance).Count != 0 ||
                !addedComponents.TrueForAll(added => TeamForgeConnectionService.ComponentEditsAvailable && IsAddableComponent(added.instanceComponent)) ||
                PrefabUtility.GetRemovedComponents(instance).Count != 0) return false;

            // Values and added Components follow the placement as its first
            // change, like those of any new object.
            var modifications = Array.FindAll(allModifications, modification => !FollowsPlacement(modification));
            var hasFollowing = addedComponents.Count != 0 || modifications.Length != allModifications.Length;

            // Receivers bind by sibling index. Check source identity at every
            // position, including children that were not renamed.
            var renamed = new Dictionary<GameObject, string>();
            var scaledChildren = new Dictionary<Transform, (Transform Target, int Axes)>();
            var canScaleChildren = TeamForgeConnectionService.PrefabChildScaleAvailable &&
                TeamForgeConnectionService.PrefabSourceOrderAvailable &&
                PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.Regular;
            var activeChildren = new Dictionary<GameObject, GameObject>();
            var canToggleChild = TeamForgeConnectionService.PrefabChildActiveAvailable && canScaleChildren &&
                TeamForgeConnectionService.HierarchyActiveStateAvailable;
            if (!TryCollectOrderedPrefabNames(instance.transform, asset.transform, instance, renamed, scaledChildren,
                canScaleChildren, activeChildren, canToggleChild)) return false;

            // Scale is not a default instance override. The create already sends
            // the root's local scale, and matching Editors record it on the
            // instance. Do not admit a difference below their pose tolerance.
            var scale = instance.transform.localScale;
            var sourceScale = asset.transform.localScale;
            var changedAxes = 0;
            for (var axis = 0; axis < 3; axis++)
                if (scale[axis] != sourceScale[axis]) changedAxes |= 1 << axis;
            if (changedAxes != 0)
            {
                if (instance.transform is RectTransform || PrefabUtility.GetPrefabAssetType(asset) != PrefabAssetType.Regular)
                    return false;
                var pose = TeamForgeTransformState.Capture(instance.transform);
                if (pose == null || !pose.IsValidPose()) return false;
                var withoutScale = pose.Clone();
                withoutScale.LocalScale = sourceScale;
                if (pose.ApproximatelyEquals(withoutScale)) return false;
            }
            // The root checkbox goes on the existing create record, not on the
            // children: activeInHierarchy is inherited, activeSelf is authored.
            var activeChanged = instance.activeSelf != asset.activeSelf;
            // Only disabling an active source is safe with the current protocol:
            // the authority bars legacy peers for inactive rows, not active ones.
            if (activeChanged && (instance.activeSelf || PrefabUtility.GetPrefabAssetType(asset) != PrefabAssetType.Regular ||
                !TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                captured.ActiveState != TeamForgeHierarchyState.ActiveStateOf(instance))) return false;
            // A regular root's own Tag/Layer/Static overrides use the
            // already-negotiated root create fields. If the final settings
            // are all defaults, the existing server has no legacy-peer gate.
            // Leave that reset local, not silently misapply it on an old peer.
            var changedSettings = PrefabRootSettingsDifference(instance, asset);
            if (changedSettings != 0 && (instance.transform is RectTransform ||
                PrefabUtility.GetPrefabAssetType(asset) != PrefabAssetType.Regular ||
                !TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                !NonDefaultPrefabPlacementSettings(captured) || captured.Tag != instance.tag ||
                captured.Layer != instance.layer || captured.StaticFlags != TeamForgeHierarchyState.StaticFlagsOf(instance) ||
                !TeamForgeHierarchyState.IsObjectSettings(captured.Tag, captured.Layer, captured.StaticFlags) ||
                (captured.StaticFlags & ~KnownPrefabStaticFlags) != 0)) return false;
            // Keep this first checkbox feature bounded, not a partial mixed override.
            if (activeChildren.Count > 1 || (activeChildren.Count != 0 &&
                (renamed.Count != 0 || changedAxes != 0 || activeChanged || changedSettings != 0 || scaledChildren.Count != 0))) return false;
            if (!hasFollowing && renamed.Count == 0 && changedAxes == 0 && !activeChanged && changedSettings == 0 && scaledChildren.Count == 0 &&
                activeChildren.Count == 0) return false;
            var recordedChildActive = false;
            var recordedActive = false;
            var recordedAxes = 0;
            var recordedSettings = 0;
            var recordedChildAxes = new Dictionary<Transform, int>();
            foreach (var modification in modifications)
            {
                if (modification == null || modification.target == null) return false;
                if (modification.propertyPath == "m_IsActive")
                {
                    if (modification.target is GameObject childSource && activeChildren.TryGetValue(childSource, out var child))
                    {
                        if (recordedChildActive || modification.objectReference != null ||
                            modification.value != (child.activeSelf ? "1" : "0")) return false;
                        recordedChildActive = true;
                        activeChild = child;
                        continue;
                    }
                    if (!activeChanged || recordedActive || modification.target != asset ||
                        modification.objectReference != null || modification.value != "0")
                        return false;
                    recordedActive = true;
                    continue;
                }
                if (changedAxes != 0 && modification.target == asset.transform &&
                    (modification.propertyPath == "m_LocalScale.x" || modification.propertyPath == "m_LocalScale.y" ||
                     modification.propertyPath == "m_LocalScale.z"))
                {
                    var axis = modification.propertyPath[modification.propertyPath.Length - 1] - 'x';
                    var bit = 1 << axis;
                    if ((recordedAxes & bit) != 0 || modification.objectReference != null ||
                        !float.TryParse(modification.value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                        float.IsNaN(value) || float.IsInfinity(value) || value != scale[axis]) return false;
                    recordedAxes |= bit;
                    continue;
                }
                if (modification.target is Transform scaleSource && scaledChildren.TryGetValue(scaleSource, out var childScale) &&
                    (modification.propertyPath == "m_LocalScale.x" || modification.propertyPath == "m_LocalScale.y" ||
                     modification.propertyPath == "m_LocalScale.z"))
                {
                    var axis = modification.propertyPath[modification.propertyPath.Length - 1] - 'x';
                    var bit = 1 << axis;
                    recordedChildAxes.TryGetValue(scaleSource, out var recorded);
                    if ((recorded & bit) != 0 || modification.objectReference != null ||
                        !float.TryParse(modification.value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                        float.IsNaN(value) || float.IsInfinity(value) || value != childScale.Target.localScale[axis]) return false;
                    recordedChildAxes[scaleSource] = recorded | bit;
                    continue;
                }
                if (modification.target == asset)
                {
                    var field = modification.propertyPath switch
                    {
                        "m_TagString" => PrefabTagChanged,
                        "m_Layer" => PrefabLayerChanged,
                        "m_StaticEditorFlags" => PrefabStaticChanged,
                        _ => 0,
                    };
                    if (field != 0)
                    {
                        if ((changedSettings & field) == 0 || (recordedSettings & field) != 0 ||
                            modification.objectReference != null) return false;
                        if (field == PrefabTagChanged)
                        {
                            if (!string.Equals(modification.value, captured.Tag, StringComparison.Ordinal)) return false;
                        }
                        else if (!int.TryParse(modification.value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                            value != (field == PrefabLayerChanged ? captured.Layer : captured.StaticFlags)) return false;
                        recordedSettings |= field;
                        continue;
                    }
                }
                if ((modification.target == asset || modification.target == asset.transform) &&
                    PrefabUtility.IsDefaultOverride(modification)) continue;
                if (modification.propertyPath != "m_Name" || modification.objectReference != null ||
                    !(modification.target is GameObject source) || !renamed.TryGetValue(source, out var name) ||
                    !string.Equals(modification.value, name, StringComparison.Ordinal)) return false;
                renamed.Remove(source);
            }
            if (renamed.Count != 0 || recordedActive != activeChanged || (recordedAxes & changedAxes) != changedAxes ||
                recordedSettings != changedSettings || recordedChildActive != (activeChildren.Count == 1)) return false;
            foreach (var pair in scaledChildren)
            {
                if (!recordedChildAxes.TryGetValue(pair.Key, out var recorded) ||
                    (recorded & pair.Value.Axes) != pair.Value.Axes) return false;
                (childScales ??= new List<Transform>()).Add(pair.Value.Target);
            }
            return true;
        }

        private static bool FollowsPlacement(PropertyModification modification) =>
            TeamForgeConnectionService.ComponentEditsAvailable && modification?.target is Component component &&
            !(component is Transform) && IsAddableComponent(component);

        private static bool TryCollectOrderedPrefabNames(Transform node, Transform source, GameObject root,
            Dictionary<GameObject, string> renamed, Dictionary<Transform, (Transform Target, int Axes)> scaledChildren,
            bool canScaleChildren, Dictionary<GameObject, GameObject> activeChildren, bool canToggleChild)
        {
            if (PrefabUtility.GetNearestPrefabInstanceRoot(node.gameObject) != root ||
                PrefabUtility.GetCorrespondingObjectFromSource(node.gameObject) != source.gameObject ||
                ChildCountOf(node) != source.childCount) return false;

            if (node.gameObject != root)
            {
                // Applying layer/static to the whole hierarchy in the native
                // Inspector must not publish just the root and drop child edits.
                if (PrefabRootSettingsDifference(node.gameObject, source.gameObject) != 0) return false;
                if (node.gameObject.activeSelf != source.gameObject.activeSelf)
                {
                    if (!canToggleChild || node is RectTransform || source is RectTransform) return false;
                    activeChildren.Add(source.gameObject, node.gameObject);
                }
                var axes = 0;
                for (var axis = 0; axis < 3; axis++)
                    if (node.localScale[axis] != source.localScale[axis]) axes |= 1 << axis;
                if (axes != 0)
                {
                    if (!canScaleChildren || node is RectTransform || source is RectTransform ||
                        PrefabUtility.GetCorrespondingObjectFromSource(node) != source) return false;
                    var pose = TeamForgeTransformState.Capture(node);
                    if (pose == null || !pose.IsValidPose()) return false;
                    var withoutScale = pose.Clone();
                    withoutScale.LocalScale = source.localScale;
                    if (pose.ApproximatelyEquals(withoutScale)) return false;
                    scaledChildren.Add(source, (node, axes));
                }
                if (!string.Equals(node.name, source.name, StringComparison.Ordinal))
                    renamed.Add(source.gameObject, node.name);
            }
            for (var index = 0; index < source.childCount; index++)
                if (!TryCollectOrderedPrefabNames(ChildOf(node, index), source.GetChild(index), root, renamed, scaledChildren, canScaleChildren, activeChildren, canToggleChild))
                    return false;
            return true;
        }

        // Someone here applied an instance to its Prefab, with this object that was added to it,
        // while a teammate moved the object somewhere else. The Prefab keeps its part, and what
        // moves is an object like that one: for the Session it never was a part.
        private static GameObject TakenOutOfPrefab(TeamForgeHierarchyState row, GameObject target)
        {
            if (row.PrefabPart || !string.IsNullOrEmpty(row.PrefabAssetGuid) || IsPrefabModeObject(target) || !HasPrefabDefinedPlacement(target)) return target;
            var moved = new List<(string id, int index)>();
            var parts = target.GetComponentsInChildren<Transform>(true);
            for (var index = 0; index < parts.Length; index++)
            {
                if (!TeamForgeObjectIdentity.TryGetCollaborativeObjectId(parts[index].gameObject, out var id) ||
                    !Authoritative.TryPeekByKey(Key(row.SceneId, id), out var shared)) continue;
                // A copy is no instance of the Prefab that one of these may be.
                if (shared.PrefabPart || !string.IsNullOrEmpty(shared.PrefabAssetGuid) || !TeamForgeHierarchyIdentityRegistry.IsLogicalId(id)) return target;
                moved.Add((id, index));
            }
            var copy = UnityEngine.Object.Instantiate(target);
            copy.name = target.name;
            SceneManager.MoveGameObjectToScene(copy, target.scene);
            var copies = copy.GetComponentsInChildren<Transform>(true);
            foreach (var (id, index) in moved)
            {
                TeamForgeHierarchyIdentityRegistry.Forget(id);
                TeamForgeHierarchyIdentityRegistry.BindLogical(id, copies[index].gameObject);
                if (LocalObjectByKey.ContainsKey(Key(row.SceneId, id))) LocalObjectByKey[Key(row.SceneId, id)] = copies[index].gameObject;
            }
            EditorSceneManager.MarkSceneDirty(copy.scene);
            return copy;
        }

        // After a teammate's change: everything a Prefab defines is where the
        // rows say, not counting what is still only in this Scene.
        private static bool KeepsPrefabOrder(List<TeamForgeHierarchyState> changed, out string error)
        {
            error = string.Empty;
            foreach (var row in changed)
            {
                if (!LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var target) || target == null ||
                    target.transform.parent == null || SiblingIndexOf(target.transform) == row.SiblingIndex ||
                    PrefabParts.Outdated.Contains(Key(row.SceneId, row.ObjectId)) || !HasPrefabDefinedPlacement(target) || IsHeldGroup(row.SceneId, row.ParentObjectId)) continue;
                var before = 0;
                for (var index = 0; index < SiblingIndexOf(target.transform); index++)
                    if (TeamForgeObjectIdentity.TryGetCollaborativeObjectId(ChildOf(target.transform.parent, index).gameObject, out var id) &&
                        (Authoritative.TryPeekByKey(Key(row.SceneId, id), out _) || changed.Exists(other => other.ObjectId == id))) before++;
                if (before == row.SiblingIndex) continue;
                error = $"Authoritative placement of {ShortId(row.ObjectId)} would restructure a Prefab instance or Prefab Mode object.";
                return false;
            }
            return true;
        }

        // What the rows of an instance do not say by themselves: which objects
        // of the asset it lacks. An object added inside it is shared like any
        // other new one, once its instance is. False when the instance has
        // something that cannot travel.
        private static bool TryDescribeOverrides(GameObject instance, GameObject asset, out List<string> removed)
        {
            removed = null;
            if (!PrefabUtility.GetAddedComponents(instance).TrueForAll(added => IsAddableComponent(added.instanceComponent)) ||
                !PrefabUtility.GetRemovedComponents(instance).TrueForAll(gone => CanShareRemovalOf(gone.assetComponent))) return false;
            var missing = new List<string>();
            bool Visit(Transform node, Transform source, string path)
            {
                var next = 0;
                var parts = PartsUnder(node);
                for (var index = 0; index < source.childCount; index++)
                {
                    var original = source.GetChild(index);
                    var child = next < parts.Count ? parts[next] : null;
                    if (child == null || PrefabUtility.GetCorrespondingObjectFromSource(child) != original)
                    {
                        missing.Add(path + index);
                        continue;
                    }
                    if (!Visit(child, original, path + index + "/")) return false;
                    next++;
                }
                return next == parts.Count;
            }
            if (!Visit(instance.transform, asset.transform, string.Empty)) return false;
            removed = missing;
            return true;
        }

        // The children that come from the Prefab, without those someone added.
        private static List<Transform> PartsUnder(Transform node)
        {
            var parts = new List<Transform>();
            foreach (Transform child in node)
                if (!Generated.Is(child) && !PrefabUtility.IsAddedGameObjectOverride(child.gameObject)) parts.Add(child);
            return parts;
        }

        private static bool CanShareRemovalOf(Component component) =>
            component is Light || component is Camera || component is Rigidbody || component is AudioSource ||
            TeamForgeComponentProperties.IsShareable(component);

        // Finds them all first: removing one moves those after it.
        private static bool TryRemoveFromInstance(GameObject instance, string[] places)
        {
            var targets = new List<GameObject>();
            foreach (var place in places)
            {
                var target = instance.transform;
                foreach (var step in place.Split('/'))
                {
                    if (!int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= ChildCountOf(target)) return false;
                    target = ChildOf(target, index);
                }
                targets.Add(target.gameObject);
            }
            foreach (var target in targets)
            {
                UnityEngine.Object.DestroyImmediate(target);
                if (target != null) return false;
            }
            return true;
        }

        // The asset has the order of its parts, so a part never moves among
        // them. What comes before it in the shared order goes behind it instead.
        private static void MoveBehindPart(List<TeamForgeHierarchyState> previous, Dictionary<string, GameObject> currentObjects,
            ref TeamForgeHierarchyState current, ref TeamForgeHierarchyState shared)
        {
            if (!currentObjects.TryGetValue(Key(current.SceneId, current.ObjectId), out var part) || !HasPrefabDefinedPlacement(part)) return;
            var (parentId, slot) = (current.ParentObjectId, current.SiblingIndex);
            var first = previous.Find(row => row.ParentObjectId == parentId && row.SiblingIndex == slot);
            if (first == null || shared.SiblingIndex <= slot ||
                !currentObjects.TryGetValue(Key(first.SceneId, first.ObjectId), out var target) || HasPrefabDefinedPlacement(target)) return;
            current = first.Clone();
            current.SiblingIndex = shared.SiblingIndex;
            shared = first;
        }

        // Someone deleted an object inside a Prefab instance here. When it went
        // with a change of the Prefab asset, the asset has to travel instead.
        private static bool IsRemovedFromInstance(TeamForgeHierarchyState state)
        {
            if (!TeamForgeConnectionService.PrefabOverridesAvailable ||
                !TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out var parent) || parent == null) return false;
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(parent);
            return root != null && PrefabUtility.GetRemovedGameObjects(root).Exists(gone => gone.parentOfRemovedGameObjectInInstance == parent);
        }

        // Someone changed the Prefab asset here, which changed its shared
        // instances too. Teammates still have the asset as it was, so what
        // came or went with it stays local, and everything else goes on.
        private static bool IsNewInAsset(GameObject target) => TeamForgeConnectionService.PrefabOverridesAvailable &&
            target != null && !IsPrefabModeObject(target) && HasPrefabDefinedPlacement(target);

        private static bool IsGoneFromAsset(TeamForgeHierarchyState state) => TeamForgeConnectionService.PrefabOverridesAvailable &&
            TeamForgeObjectIdentity.TryResolveGameObject(state.ParentObjectId, out var parent) && parent != null &&
            PrefabUtility.GetPrefabInstanceStatus(parent) == PrefabInstanceStatus.Connected;

        private static void NoticeChangedPrefab() => SetStatus("A Prefab asset has other parts here than for your teammates. " +
            (TeamForgeConnectionService.AssetFilesAvailable ? "They come to every instance once the Prefab is shared; everything else is shared."
                : "Those parts stay local in every instance until you publish a saved Project baseline; everything else is shared."));

        // Unity takes an object out of an instance as an override of its own.
        private static bool CanDeleteAlone(GameObject target) => !HasPrefabDefinedPlacement(target) ||
            (TeamForgeConnectionService.PrefabOverridesAvailable && !IsPrefabModeObject(target));

        // The row of an instance also says what it lacks. Nothing else of it
        // changed when an object inside it was deleted.
        private static List<TeamForgeHierarchyState> WithoutChangedInstance(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed) =>
            message.kind != "delete_object" ? changed : changed.FindAll(row => string.IsNullOrEmpty(row.PrefabAssetGuid) ||
                !Authoritative.TryPeekByKey(Key(row.SceneId, row.ObjectId), out var shared) || shared.PrefabRemoved.Length == row.PrefabRemoved.Length &&
                Array.TrueForAll(row.PrefabRemoved, place => Array.IndexOf(shared.PrefabRemoved, place) >= 0));

        // The objects Unity built inside the instance, parent first and in
        // sibling order, the same order the server and every receiver use.
        private static bool TryCollectPrefabParts(string sceneId, Transform owner, string ownerId,
            Dictionary<string, TeamForgeHierarchyState> previousById,
            Dictionary<string, TeamForgeHierarchyState> currentById, List<TeamForgePrefabPartDto> parts)
        {
            var children = PartsUnder(owner);
            for (var index = 0; index < children.Count; index += 1)
            {
                var child = children[index].gameObject;
                if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(child, out var id) ||
                    !currentById.TryGetValue(id, out var row) || row.ParentObjectId != ownerId ||
                    row.SiblingIndex != SiblingIndexOf(child.transform) || !IsNewSessionObject(sceneId, child, id, previousById)) return false;
                var part = PrefabPartOf(row);
                part.siblingIndex = index;
                parts.Add(part);
                if (!TryCollectPrefabParts(sceneId, child.transform, id, previousById, currentById, parts)) return false;
            }
            return true;
        }

        private static bool IsNewSessionObject(string sceneId, GameObject target, string objectId,
            Dictionary<string, TeamForgeHierarchyState> previousById)
        {
            return TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out var id) && id == objectId &&
                !previousById.ContainsKey(id) && !Authoritative.IsTombstoned(sceneId, id) &&
                TeamForgeObjectIdentity.TryResolveGameObject(id, out var exact) && exact == target &&
                !(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var saved) &&
                  previousById.ContainsKey(saved));
        }

        private static TeamForgePrefabPartDto PrefabPartOf(TeamForgeHierarchyState row)
        {
            var transform = row.Transform ?? new TeamForgeTransformState();
            var part = new TeamForgePrefabPartDto
            {
                objectId = row.ObjectId,
                name = row.Name,
                parentObjectId = row.ParentObjectId,
                siblingIndex = row.SiblingIndex,
                localPosition = transform.PositionDto(),
                localRotation = transform.RotationDto(),
                localScale = transform.ScaleDto(),
                activeState = TeamForgeConnectionService.HierarchyActiveStateAvailable ? row.ActiveState ?? string.Empty : string.Empty,
                tag = string.Empty,
                hasRectLayout = transform.HasRectLayout,
                rectLayout = transform.HasRectLayout ? transform.RectLayoutDto() : null,
            };
            if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && row.TracksObjectSettings)
            {
                part.tag = row.Tag;
                part.layer = row.Layer;
                part.staticFlags = row.StaticFlags;
            }
            return part;
        }

        // One fixed-size witness for the whole ordered tree. Use persistent
        // source GameObjects, never scene IDs, instance names or file bytes.
        private static string PrefabSourceOrderHash(GameObject asset)
        {
            var order = new StringBuilder();
            bool Visit(Transform node)
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(node.gameObject, out var guid, out long id) ||
                    id == 0 || !TeamForgeHierarchyState.IsPrefabAssetGuid(guid)) return false;
                order.Append(guid).Append(':').Append(id.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(node.childCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
                for (var i = 0; i < node.childCount; i++)
                    if (!Visit(node.GetChild(i))) return false;
                return true;
            }
            if (asset == null || !Visit(asset.transform)) return null;
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(order.ToString())))
                .Replace("-", string.Empty).ToLowerInvariant();
        }

        private static HierarchyOperationMessage PrefabPlacementOperation(TeamForgeHierarchyState root, PrefabPlacement placement)
        {
            var message = CreateOperation("create_object", root, null);
            // The asset supplies a root Light; the Server accepts light only
            // on a plain create_object.
            message.hasLight = false;
            message.light = null;
            message.hasCamera = false;
            message.camera = null;
            message.prefabAssetGuid = placement.AssetGuid;
            message.prefabSourceOrderHash = placement.SourceOrderHash;
            message.prefabChildScaleIds = placement.ChildScaleIds;
            message.prefabChildActiveIds = placement.ChildActiveIds;
            message.prefabOverrides = placement.Removed != null;
            message.prefabRemoved = placement.Removed?.ToArray();
            message.prefabParts = placement.Parts;
            return message;
        }

        // Before anything is created, check that this Editor's copy of each
        // placed asset builds exactly the objects the shared rows list. A
        // different or missing asset changes nothing here.
        private static bool TryValidatePrefabRows(List<TeamForgeHierarchyState> rows, out string error)
        {
            error = string.Empty;
            _missingSource = default;
            PrefabParts.Sources.Clear();
            PrefabParts.Built.Clear();
            TakeNamesInFile(rows);
            var parts = new Lazy<Dictionary<string, List<TeamForgeHierarchyState>>>(() => PartsByParent(rows));
            foreach (var row in rows)
            {
                if (string.IsNullOrEmpty(row.PrefabAssetGuid)) continue;
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(row.PrefabAssetGuid));
                if ((string.IsNullOrEmpty(row.PrefabSourceOrderHash) ? HasNewParts(row, asset, parts) : PrefabSourceOrderHash(asset) != row.PrefabSourceOrderHash) &&
                    TeamForgeNewAssets.TakeWaiting(row.PrefabAssetGuid)) break;
            }
            if (!TryValidateMarkedPrefabOverrides(rows, out error) || !CanTakePrefabSettings(rows, out error)) return false;
            foreach (var root in rows)
                if (!string.IsNullOrEmpty(root.PrefabAssetGuid) && !(TeamForgeObjectIdentity.TryResolveGameObject(root.ObjectId, out var existing)
                    ? IsInstanceOfRow(root, existing, parts, out error) : CanBuildRow(root, parts, out error))) return false;
            return true;
        }

        // A Prefab without parts has no order to tell. Someone may have put some into it since.
        private static bool HasNewParts(TeamForgeHierarchyState root, GameObject asset, Lazy<Dictionary<string, List<TeamForgeHierarchyState>>> parts) =>
            string.IsNullOrEmpty(root.PrefabSourceOrderHash) && TeamForgeConnectionService.PrefabSourceOrderAvailable &&
            asset != null && asset.transform.childCount != 0 && !parts.Value.ContainsKey(root.ObjectId);

        // Before any materialization or sibling mutation, refuse unknown
        // tags or static bits among the Prefab rows. Do not reinterpret a
        // serialized layer index as a named layer on a divergent Project.
        private static bool CanTakePrefabSettings(List<TeamForgeHierarchyState> rows, out string error)
        {
            error = string.Empty;
            foreach (var row in rows)
            {
                var rootRow = !string.IsNullOrEmpty(row.PrefabAssetGuid);
                if (!rootRow && !row.PrefabPart) continue;
                if (!TeamForgeConnectionService.HierarchyActiveStateAvailable && row.ActiveState == TeamForgeHierarchyState.Inactive)
                {
                    error = "This Editor cannot apply the shared Prefab active state. Update TeamForge before rejoining.";
                    return false;
                }
                if (!TeamForgeConnectionService.HierarchyObjectSettingsAvailable)
                {
                    if (NonDefaultPrefabPlacementSettings(row))
                    {
                        error = rootRow
                            ? "This Editor cannot apply the shared Prefab root's Tag, Layer or Static settings. Update TeamForge before rejoining."
                            : "This Editor cannot apply the shared Prefab child's Tag, Layer or Static settings. Update TeamForge before rejoining.";
                        return false;
                    }
                    continue;
                }
                if (!row.TracksObjectSettings) continue;
                if (!row.CanApplyObjectSettings(out error)) return false;
                if ((row.StaticFlags & ~KnownPrefabStaticFlags) != 0)
                {
                    error = "The shared Prefab uses Static flags unknown to this Editor.";
                    return false;
                }
            }
            return true;
        }

        private static bool IsInstanceOfRow(TeamForgeHierarchyState root, GameObject existing,
            Lazy<Dictionary<string, List<TeamForgeHierarchyState>>> parts, out string error)
        {
            error = string.Empty;
            // A logical ID alone is not proof that the local instance
            // still uses the shared asset (including legacy rows).
            var existingPath = PrefabUtility.IsOutermostPrefabInstanceRoot(existing)
                ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(existing) : null;
            // Unpacked here, or given another Prefab, without a connection:
            // it is shared anew as soon as the Scene is merged.
            if (RejoinsScene(root.SceneId) && PrefabLinkOf(existing) is { } link && IsAnotherPrefab(root, link)) return true;
            if (!IsSourceHere(root.PrefabAssetGuid) && (string.IsNullOrEmpty(existingPath) || PrefabUtility.IsPrefabAssetMissing(existing)))
            {
                error = MissesSource(root, root.PrefabAssetGuid, existing);
                return false;
            }
            // Given another Prefab here, whose file is gone now. It is shared anew once that is back.
            if (existingPath is { Length: 0 }) return true;
            if (string.IsNullOrEmpty(existingPath) ||
                !string.Equals(AssetDatabase.AssetPathToGUID(existingPath), root.PrefabAssetGuid, StringComparison.Ordinal))
            {
                error = $"Local object '{existing.name}' no longer uses the shared Prefab ({ShortId(root.PrefabAssetGuid)}). " +
                    "Keep a copy of local edits, then open a Scene with the matching Prefab instance before rejoining.";
                return false;
            }
            // Modern rows additionally retain the source-order witness
            // from placement, so a same-GUID reorder still fails closed.
            var existingAsset = AssetDatabase.LoadAssetAtPath<GameObject>(existingPath);
            if (string.IsNullOrEmpty(root.PrefabSourceOrderHash))
            {
                if (HasNewParts(root, existingAsset, parts) && TeamForgeNewAssets.IsChangedInSession(existingPath)) NoteOutdated(root, parts.Value, null);
                return true;
            }
            if (existingAsset != null && PrefabSourceOrderHash(existingAsset) == root.PrefabSourceOrderHash)
            {
                // The file of the Scene may not know yet which of its parts is which.
                PrefabShapeMatches(existingAsset.transform, root.ObjectId, parts.Value, root.PrefabRemoved, string.Empty);
                return true;
            }
            if (MissingSourceIn(root.PrefabAssetGuid) is { } lacking)
            {
                error = MissesSource(root, lacking, existing);
                return false;
            }
            // One changed during this Session is about to be renewed.
            if (existingAsset == null || !TeamForgeNewAssets.IsChangedInSession(existingPath))
            {
                error = $"The source order of the shared Prefab '{existing.name}' differs in this Project. " +
                    "Keep a copy of local edits, then restore the matching Prefab before rejoining.";
                return false;
            }
            NoteOutdated(root, parts.Value, null);
            return true;
        }

        private static bool CanBuildRow(TeamForgeHierarchyState root, Lazy<Dictionary<string, List<TeamForgeHierarchyState>>> parts, out string error)
        {
            error = string.Empty;
            var path = AssetDatabase.GUIDToAssetPath(root.PrefabAssetGuid);
            var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset == null || PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.NotAPrefab ||
                PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.MissingAsset)
            {
                error = MissesSource(root, root.PrefabAssetGuid);
                return false;
            }
            if (!PrefabShapeMatches(asset.transform, root.ObjectId, parts.Value, root.PrefabRemoved, string.Empty) ||
                (!string.IsNullOrEmpty(root.PrefabSourceOrderHash) &&
                 PrefabSourceOrderHash(asset) != root.PrefabSourceOrderHash))
            {
                if (MissingSourceIn(root.PrefabAssetGuid) is { } lacking)
                {
                    error = MissesSource(root, lacking);
                    return false;
                }
                // Someone changed the Prefab while a teammate placed it. What is
                // built from it here is renewed for everyone, as the others are.
                if ((!string.IsNullOrEmpty(root.PrefabSourceOrderHash) || HasNewParts(root, asset, parts)) && TeamForgeNewAssets.IsChangedInSession(path))
                {
                    NoteOutdated(root, parts.Value, asset.transform);
                    return true;
                }
                error = $"This Project's copy of Prefab '{asset.name}' differs from the one a teammate placed. " +
                    "Update the Project to the Session's version before rejoining.";
                return false;
            }
            return true;
        }

        // The rows of an instance of the Prefab as it was before. Its parts are found by their
        // names in `asset`, or in the instance that is here already when there is none.
        private static void NoteOutdated(TeamForgeHierarchyState root, Dictionary<string, List<TeamForgeHierarchyState>> partsByParent, Transform asset)
        {
            void Visit(TeamForgeHierarchyState row, Transform node)
            {
                var key = Key(row.SceneId, row.ObjectId);
                PrefabParts.Missing.Remove(key);
                PrefabParts.Outdated.Add(key);
                if (!partsByParent.TryGetValue(row.ObjectId, out var parts)) return;
                var taken = new HashSet<Transform>();
                foreach (var part in parts)
                {
                    Transform source = null;
                    if (node != null)
                        foreach (Transform child in node)
                            if (child.name == part.Name && taken.Add(child))
                            {
                                source = child;
                                break;
                            }
                    if (source != null) PrefabParts.Sources[part.ObjectId] = source.gameObject;
                    else PrefabParts.Sources.Remove(part.ObjectId);
                    if (source != null || (node == null && TeamForgeObjectIdentity.TryResolveGameObject(part.ObjectId, out _))) Visit(part, source);
                    else PrefabParts.Missing.Add(Key(part.SceneId, part.ObjectId));
                }
            }
            Visit(root, asset);
        }

        // An instance of the Prefab as it was before has rows for which there is nothing
        // here. They go when it is renewed, and with them what someone put into those.
        private static List<TeamForgeHierarchyState> WithoutMissingParts(List<TeamForgeHierarchyState> rows)
        {
            if (PrefabParts.Outdated.Count == 0) return rows;
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var row in rows)
                {
                    var (key, parent) = (Key(row.SceneId, row.ObjectId), Key(row.SceneId, row.ParentObjectId));
                    var isInside = !string.IsNullOrEmpty(row.ParentObjectId);
                    if (isInside && PrefabParts.Missing.Contains(parent)) changed |= PrefabParts.Missing.Add(key);
                    // Someone took it out again.
                    else if (!row.PrefabPart) changed |= PrefabParts.Missing.Remove(key);
                    if (isInside && PrefabParts.Outdated.Contains(parent)) changed |= PrefabParts.Outdated.Add(key);
                }
            }
            return rows.FindAll(row =>
            {
                var key = Key(row.SceneId, row.ObjectId);
                if (!PrefabParts.Missing.Contains(key)) return true;
                LocalObjectByKey[key] = null;
                return false;
            });
        }

        // In sibling order, without the objects someone added between them.
        private static Dictionary<string, List<TeamForgeHierarchyState>> PartsByParent(List<TeamForgeHierarchyState> rows)
        {
            var byParent = new Dictionary<string, List<TeamForgeHierarchyState>>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!row.PrefabPart) continue;
                if (!byParent.TryGetValue(row.ParentObjectId, out var list))
                    byParent.Add(row.ParentObjectId, list = new List<TeamForgeHierarchyState>());
                list.Add(row);
            }
            foreach (var list in byParent.Values) list.Sort((a, b) => a.SiblingIndex.CompareTo(b.SiblingIndex));
            return byParent;
        }

        // The Prefabs and models that the open Scenes have instances of, each once, with the name of such a Scene.
        internal static IEnumerable<KeyValuePair<string, string>> PlacedSources()
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var sceneId in AuthoritativeSceneIds)
                if (TryFindLoadedScene(sceneId, out var scene))
                    foreach (var row in Authoritative.SceneSnapshot(sceneId))
                        if (!string.IsNullOrEmpty(row.PrefabAssetGuid)) sources[row.PrefabAssetGuid] = scene.name;
            return sources;
        }

        private static class PrefabParts
        {
            // The object of the asset that each part still to be built comes from.
            internal static readonly Dictionary<string, GameObject> Sources = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            // The objects in an instance that was built just now. Until the
            // Scene is saved, Unity can give them the ID that those of an
            // instance deleted before had, so an identity found by it is not theirs.
            internal static readonly HashSet<GameObject> Built = new HashSet<GameObject>();
            // Rows of instances that are about to be renewed, because their Prefab changed since. The
            // order of what is in them is that of the Prefab now, and the missing have no object here.
            internal static readonly HashSet<string> Outdated = new HashSet<string>(StringComparer.Ordinal);
            internal static readonly HashSet<string> Missing = new HashSet<string>(StringComparer.Ordinal);

            internal static void ForgetOutdated()
            {
                Outdated.Clear();
                Missing.Clear();
            }
        }

        // A marked child override must belong to the exact witnessed regular
        // asset and an ordinary Transform. Validate every path before any
        // actual instance or sibling mutation, including already-bound roots.
        private static bool TryValidateMarkedPrefabOverrides(List<TeamForgeHierarchyState> rows, out string error)
        {
            error = string.Empty;
            if (!rows.Exists(row => row.PrefabChildScale || row.PrefabChildActive)) return true;
            if (rows.Exists(row => row.PrefabChildActive) &&
                (!TeamForgeConnectionService.PrefabChildActiveAvailable || !TeamForgeConnectionService.HierarchyActiveStateAvailable))
            {
                error = "This Editor cannot apply shared Prefab child checkbox overrides. Update TeamForge before rejoining.";
                return false;
            }
            if (!TeamForgeConnectionService.PrefabChildScaleAvailable || !TeamForgeConnectionService.PrefabSourceOrderAvailable)
            {
                error = "This Editor cannot apply shared Prefab child scale overrides. Update TeamForge before rejoining.";
                return false;
            }
            var byId = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var key = Key(row.SceneId, row.ObjectId);
                if (byId.ContainsKey(key))
                {
                    error = "Shared Prefab child scale has duplicate Hierarchy identities.";
                    return false;
                }
                byId.Add(key, row);
            }
            var partsByParent = PartsByParent(rows);
            var roots = new Dictionary<string, (Transform Source, Transform Local)>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!row.PrefabChildScale && !row.PrefabChildActive) continue;
                // Already built here, from the Prefab before someone changed it.
                if (TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var built) && PrefabUtility.IsPartOfPrefabInstance(built) &&
                    TeamForgeNewAssets.IsChangedInSession(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(PrefabUtility.GetOutermostPrefabInstanceRoot(built)))) continue;
                error = row.PrefabChildActive ? "Shared Prefab child checkbox does not match its witnessed ordinary GameObject." :
                    "Shared Prefab child scale does not match its witnessed ordinary Transform.";
                if (!row.PrefabPart || row.Transform == null || row.Transform.HasRectLayout || !row.Transform.IsValidPose()) return false;
                var indices = new Stack<int>();
                var root = row;
                while (root.PrefabPart)
                {
                    if (indices.Count >= rows.Count || root.SiblingIndex < 0) return false;
                    indices.Push(partsByParent[root.ParentObjectId].IndexOf(root));
                    if (!byId.TryGetValue(Key(root.SceneId, root.ParentObjectId), out root)) return false;
                }
                if (string.IsNullOrEmpty(root.PrefabAssetGuid) || string.IsNullOrEmpty(root.PrefabSourceOrderHash) ||
                    row.CreatedRevision <= 0 || root.CreatedRevision != row.CreatedRevision) return false;
                var rootKey = Key(root.SceneId, root.ObjectId);
                if (!roots.TryGetValue(rootKey, out var tree))
                {
                    var path = AssetDatabase.GUIDToAssetPath(root.PrefabAssetGuid);
                    var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (asset == null || PrefabUtility.GetPrefabAssetType(asset) != PrefabAssetType.Regular) return false;
                    if (PrefabSourceOrderHash(asset) != root.PrefabSourceOrderHash)
                    {
                        if (!TeamForgeNewAssets.IsChangedInSession(path)) return false;
                        continue;
                    }
                    Transform local = null;
                    // What was changed here without a connection is merged.
                    if (!RejoinsScene(root.SceneId) && TeamForgeObjectIdentity.TryResolveGameObject(root.ObjectId, out var existing))
                    {
                        if (existing == null || !PrefabUtility.IsOutermostPrefabInstanceRoot(existing) ||
                            PrefabUtility.GetCorrespondingObjectFromSource(existing) != asset) return false;
                        local = existing.transform;
                    }
                    tree = (asset.transform, local);
                    roots.Add(rootKey, tree);
                }
                var source = tree.Source;
                var native = tree.Local;
                var place = string.Empty;
                foreach (var index in indices)
                {
                    var sourceIndex = 0;
                    for (var left = index; ; sourceIndex++)
                    {
                        if (sourceIndex >= source.childCount) return false;
                        if (Array.IndexOf(root.PrefabRemoved, place + sourceIndex) < 0 && left-- == 0) break;
                    }
                    source = source.GetChild(sourceIndex);
                    place += sourceIndex + "/";
                    if (native != null && (native = PartFrom(native, source.gameObject)) == null) return false;
                }
                if (source is RectTransform || native is RectTransform) return false;
                if (!RejoinsScene(row.SceneId) && TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var bound) &&
                    (native == null || bound != native.gameObject)) return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool PrefabShapeMatches(Transform node, string objectId,
            Dictionary<string, List<TeamForgeHierarchyState>> partsByParent, string[] removed, string path)
        {
            partsByParent.TryGetValue(objectId, out var children);
            var next = 0;
            for (var index = 0; index < node.childCount; index += 1)
            {
                var place = path + index;
                if (Array.IndexOf(removed, place) >= 0) continue;
                if (children == null || next >= children.Count ||
                    !PrefabShapeMatches(node.GetChild(index), children[next].ObjectId, partsByParent, removed, place + "/")) return false;
                PrefabParts.Sources[children[next].ObjectId] = node.GetChild(index).gameObject;
                next += 1;
            }
            return next == (children?.Count ?? 0);
        }

        private static Transform PartFrom(Transform parent, GameObject source)
        {
            foreach (Transform child in parent)
                if (PrefabUtility.GetCorrespondingObjectFromSource(child.gameObject) == source) return child;
            return null;
        }

        // Build a missing placed root from the asset, or bind a missing part
        // to the object Unity already built at its place inside the instance.
        private static bool TryMaterializePrefabRow(TeamForgeHierarchyState state, Scene scene,
            Transform parentTransform, out GameObject target, out string error)
        {
            target = null;
            error = string.Empty;
            if (!string.IsNullOrEmpty(state.PrefabAssetGuid))
            {
                var path = AssetDatabase.GUIDToAssetPath(state.PrefabAssetGuid);
                var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
                target = asset == null ? null : PrefabUtility.InstantiatePrefab(asset, scene) as GameObject;
                if (target == null)
                {
                    error = $"Prefab {ShortId(state.PrefabAssetGuid)} could not be placed from this Project.";
                    return false;
                }
                if (!PrefabParts.Outdated.Contains(Key(state.SceneId, state.ObjectId)) && !TryRemoveFromInstance(target, state.PrefabRemoved))
                {
                    UnityEngine.Object.DestroyImmediate(target);
                    target = null;
                    error = $"Prefab {ShortId(state.PrefabAssetGuid)} could not be changed the way the shared one was.";
                    return false;
                }
                foreach (var built in target.GetComponentsInChildren<Transform>(true)) PrefabParts.Built.Add(built.gameObject);
                NotePrefabLink(state, target);
            }
            else
            {
                var part = parentTransform == null ? null
                    : PrefabParts.Sources.TryGetValue(state.ObjectId, out var source) ? PartFrom(parentTransform, source)
                    : state.SiblingIndex >= 0 && state.SiblingIndex < ChildCountOf(parentTransform) ? ChildOf(parentTransform, state.SiblingIndex) : null;
                if (part == null)
                {
                    error = $"Prefab part {ShortId(state.ObjectId)} has no object at its place in the instance.";
                    UnityEngine.Debug.Log("DIAG part '" + state.Name + "' at " + state.SiblingIndex + " source " + (PrefabParts.Sources.TryGetValue(state.ObjectId, out var diagSource) ? diagSource + " " + (diagSource == null ? "gone" : diagSource.GetEntityId() + " " + AssetDatabase.GetAssetPath(diagSource)) : "none") + " in " + (parentTransform == null ? "nothing" : parentTransform.name + " built " + PrefabParts.Built.Count + " rejoins " + RejoinsScene(state.SceneId) + ": " + string.Join(", ", System.Linq.Enumerable.Select(System.Linq.Enumerable.Cast<Transform>(parentTransform), child => child.name + " " + (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(child.gameObject, out var diagId) ? diagId : "-") + (PrefabUtility.IsPartOfPrefabInstance(child) ? " of " + PrefabUtility.GetCorrespondingObjectFromSource(child.gameObject)?.GetEntityId() : "") + (child.gameObject.scene.isDirty ? "" : " clean")))));
                    return false;
                }
                target = part.gameObject;
                if (!PrefabUtility.IsPartOfPrefabInstance(target) || PrefabUtility.IsOutermostPrefabInstanceRoot(target) ||
                    (!PrefabParts.Built.Remove(target) && TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out var bound) && bound != state.ObjectId))
                {
                    target = null;
                    error = $"Prefab part {ShortId(state.ObjectId)} does not match the instance this Editor built.";
                    return false;
                }
            }
            if (!TeamForgeHierarchyIdentityRegistry.BindLogical(state.ObjectId, target))
            {
                error = $"Prefab object {ShortId(state.ObjectId)} could not take its shared identity.";
                return false;
            }
            EditorSceneManager.MarkSceneDirty(scene);
            return true;
        }

        // A placed root comes before the parts Unity builds inside it.
        private static List<TeamForgeHierarchyState> ParentFirst(List<TeamForgeHierarchyState> rows)
        {
            var pending = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows) pending.Add(row.ObjectId);
            var ordered = new List<TeamForgeHierarchyState>(rows.Count);
            while (ordered.Count < rows.Count)
            {
                var progress = false;
                foreach (var row in rows)
                {
                    if (!pending.Contains(row.ObjectId) || pending.Contains(row.ParentObjectId ?? string.Empty)) continue;
                    ordered.Add(row);
                    pending.Remove(row.ObjectId);
                    progress = true;
                }
                if (!progress) return rows;
            }
            return ordered;
        }
    }
}
