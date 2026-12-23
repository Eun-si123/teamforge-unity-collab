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
                    !PrefabUtility.IsOutermostPrefabInstanceRoot(instance) || IsPrefabModeObject(instance) ||
                    !IsNewSessionObject(sceneId, instance, added.ObjectId, previousById)) continue;
                // Placing inside another instance adds an object to that
                // instance, which its own asset does not describe.
                var parent = instance.transform.parent;
                if (parent != null && PrefabUtility.IsPartOfPrefabInstance(parent.gameObject)) continue;
                var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance);
                if (string.IsNullOrEmpty(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                var guid = AssetDatabase.AssetPathToGUID(assetPath);
                if (!TeamForgeHierarchyState.IsPrefabAssetGuid(guid)) continue;
                if (PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false) &&
                    !HasOnlySupportedPlacementOverrides(instance, assetPath, added.ActiveState)) continue;

                var parts = new List<TeamForgePrefabPartDto>();
                if (!TryCollectPrefabParts(sceneId, instance.transform, added.ObjectId, previousById, currentById, parts))
                    continue;
                string order = null;
                if (parts.Count > 0 && TeamForgeConnectionService.PrefabSourceOrderAvailable)
                {
                    order = PrefabSourceOrderHash(AssetDatabase.LoadAssetAtPath<GameObject>(assetPath));
                    if (order == null) continue;
                }
                (placements ??= new Dictionary<string, PrefabPlacement>(StringComparer.Ordinal))[added.ObjectId] =
                    new PrefabPlacement { AssetGuid = guid, Parts = parts.ToArray(), SourceOrderHash = order };
            }
            return placements;
        }

        private static bool HasOnlySupportedPlacementOverrides(GameObject instance, string assetPath, string capturedActive)
        {
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            var modifications = PrefabUtility.GetPropertyModifications(instance);
            if (asset == null || modifications == null ||
                PrefabUtility.GetAddedGameObjects(instance).Count != 0 ||
                PrefabUtility.GetRemovedGameObjects(instance).Count != 0 ||
                PrefabUtility.GetAddedComponents(instance).Count != 0 ||
                PrefabUtility.GetRemovedComponents(instance).Count != 0) return false;

            // Receivers bind by sibling index. Check source identity at every
            // position, including children that were not renamed.
            var renamed = new Dictionary<GameObject, string>();
            if (!TryCollectOrderedPrefabNames(instance.transform, asset.transform, instance, renamed)) return false;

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
                capturedActive != TeamForgeHierarchyState.ActiveStateOf(instance))) return false;
            if (renamed.Count == 0 && changedAxes == 0 && !activeChanged) return false;
            var recordedActive = false;
            var recordedAxes = 0;
            foreach (var modification in modifications)
            {
                if (modification == null || modification.target == null) return false;
                if (modification.propertyPath == "m_IsActive")
                {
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
                if ((modification.target == asset || modification.target == asset.transform) &&
                    PrefabUtility.IsDefaultOverride(modification)) continue;
                if (modification.propertyPath != "m_Name" || modification.objectReference != null ||
                    !(modification.target is GameObject source) || !renamed.TryGetValue(source, out var name) ||
                    !string.Equals(modification.value, name, StringComparison.Ordinal)) return false;
                renamed.Remove(source);
            }
            return renamed.Count == 0 && recordedActive == activeChanged && (recordedAxes & changedAxes) == changedAxes;
        }

        private static bool TryCollectOrderedPrefabNames(Transform node, Transform source, GameObject root,
            Dictionary<GameObject, string> renamed)
        {
            if (PrefabUtility.GetNearestPrefabInstanceRoot(node.gameObject) != root ||
                PrefabUtility.GetCorrespondingObjectFromSource(node.gameObject) != source.gameObject ||
                node.childCount != source.childCount) return false;

            if (node.gameObject != root && !string.Equals(node.name, source.name, StringComparison.Ordinal))
                renamed.Add(source.gameObject, node.name);
            for (var index = 0; index < node.childCount; index++)
                if (!TryCollectOrderedPrefabNames(node.GetChild(index), source.GetChild(index), root, renamed))
                    return false;
            return true;
        }

        // The objects Unity built inside the instance, parent first and in
        // sibling order, the same order the server and every receiver use.
        private static bool TryCollectPrefabParts(string sceneId, Transform owner, string ownerId,
            Dictionary<string, TeamForgeHierarchyState> previousById,
            Dictionary<string, TeamForgeHierarchyState> currentById, List<TeamForgePrefabPartDto> parts)
        {
            for (var index = 0; index < owner.childCount; index += 1)
            {
                var child = owner.GetChild(index).gameObject;
                if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(child, out var id) ||
                    !currentById.TryGetValue(id, out var row) || row.ParentObjectId != ownerId ||
                    row.SiblingIndex != index || !IsNewSessionObject(sceneId, child, id, previousById)) return false;
                parts.Add(PrefabPartOf(row));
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
                  (previousById.ContainsKey(saved) || Authoritative.IsTombstoned(sceneId, saved)));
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
            message.prefabAssetGuid = placement.AssetGuid;
            message.prefabSourceOrderHash = placement.SourceOrderHash;
            message.prefabParts = placement.Parts;
            return message;
        }

        // Before anything is created, check that this Editor's copy of each
        // placed asset builds exactly the objects the shared rows list. A
        // different or missing asset changes nothing here.
        private static bool TryValidatePrefabRows(List<TeamForgeHierarchyState> rows, out string error)
        {
            error = string.Empty;
            Dictionary<string, List<TeamForgeHierarchyState>> partsByParent = null;
            foreach (var root in rows)
            {
                if (string.IsNullOrEmpty(root.PrefabAssetGuid)) continue;
                if (TeamForgeObjectIdentity.TryResolveGameObject(root.ObjectId, out var existing))
                {
                    // A logical ID alone is not proof that the local instance
                    // still uses the shared asset (including legacy rows).
                    var existingPath = PrefabUtility.IsOutermostPrefabInstanceRoot(existing)
                        ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(existing) : null;
                    if (string.IsNullOrEmpty(existingPath) ||
                        !string.Equals(AssetDatabase.AssetPathToGUID(existingPath), root.PrefabAssetGuid, StringComparison.Ordinal))
                    {
                        error = $"Local object '{existing.name}' no longer uses the shared Prefab ({ShortId(root.PrefabAssetGuid)}). " +
                            "Keep a copy of local edits, then open a Scene with the matching Prefab instance before rejoining.";
                        return false;
                    }
                    // Modern rows additionally retain the source-order witness
                    // from placement, so a same-GUID reorder still fails closed.
                    if (string.IsNullOrEmpty(root.PrefabSourceOrderHash)) continue;
                    var existingAsset = AssetDatabase.LoadAssetAtPath<GameObject>(existingPath);
                    if (existingAsset == null ||
                        PrefabSourceOrderHash(existingAsset) != root.PrefabSourceOrderHash)
                    {
                        error = $"The source order of the shared Prefab '{existing.name}' differs in this Project. " +
                            "Keep a copy of local edits, then restore the matching Prefab before rejoining.";
                        return false;
                    }
                    continue;
                }
                if (partsByParent == null)
                {
                    partsByParent = new Dictionary<string, List<TeamForgeHierarchyState>>(StringComparer.Ordinal);
                    foreach (var row in rows)
                    {
                        if (!row.PrefabPart) continue;
                        if (!partsByParent.TryGetValue(row.ParentObjectId, out var list))
                            partsByParent.Add(row.ParentObjectId, list = new List<TeamForgeHierarchyState>());
                        list.Add(row);
                    }
                    foreach (var list in partsByParent.Values) list.Sort((a, b) => a.SiblingIndex.CompareTo(b.SiblingIndex));
                }
                var path = AssetDatabase.GUIDToAssetPath(root.PrefabAssetGuid);
                var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (asset == null || PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.NotAPrefab ||
                    PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.MissingAsset)
                {
                    error = $"A teammate placed a Prefab ({ShortId(root.PrefabAssetGuid)}) that is not in this Project. " +
                        "Update the Project to the Session's version before rejoining.";
                    return false;
                }
                if (!PrefabShapeMatches(asset.transform, root.ObjectId, partsByParent) ||
                    (!string.IsNullOrEmpty(root.PrefabSourceOrderHash) &&
                     PrefabSourceOrderHash(asset) != root.PrefabSourceOrderHash))
                {
                    error = $"This Project's copy of Prefab '{asset.name}' differs from the one a teammate placed. " +
                        "Update the Project to the Session's version before rejoining.";
                    return false;
                }
            }
            return true;
        }

        private static bool PrefabShapeMatches(Transform node, string objectId,
            Dictionary<string, List<TeamForgeHierarchyState>> partsByParent)
        {
            partsByParent.TryGetValue(objectId, out var children);
            var count = children?.Count ?? 0;
            if (count != node.childCount) return false;
            for (var index = 0; index < count; index += 1)
            {
                if (children[index].SiblingIndex != index ||
                    !PrefabShapeMatches(node.GetChild(index), children[index].ObjectId, partsByParent)) return false;
            }
            return true;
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
            }
            else
            {
                if (parentTransform == null || state.SiblingIndex < 0 || state.SiblingIndex >= parentTransform.childCount)
                {
                    error = $"Prefab part {ShortId(state.ObjectId)} has no object at its place in the instance.";
                    return false;
                }
                target = parentTransform.GetChild(state.SiblingIndex).gameObject;
                if (!PrefabUtility.IsPartOfPrefabInstance(target) || PrefabUtility.IsOutermostPrefabInstanceRoot(target) ||
                    (TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out var bound) && bound != state.ObjectId))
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
