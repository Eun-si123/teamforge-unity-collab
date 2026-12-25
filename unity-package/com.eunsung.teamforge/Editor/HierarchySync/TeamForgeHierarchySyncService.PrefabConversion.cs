using System;
using System.Collections.Generic;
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
    public static partial class TeamForgeHierarchySyncService
    {
        private const double ConversionRetrySeconds = 1.0;

        private static class PrefabLinks
        {
            // The Prefab asset each shared object is the outermost instance of,
            // or empty, as of the last scan.
            internal static readonly Dictionary<string, string> ByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            // Rows whose object already has a new identity here.
            internal static readonly HashSet<string> Retired = new HashSet<string>(StringComparer.Ordinal);
            // A teammate has one of the objects selected.
            internal static bool Waiting;
            internal static double NextTry;

            internal static void Forget(string key)
            {
                ByKey.Remove(key);
                Retired.Remove(key);
            }

            internal static void Clear()
            {
                ByKey.Clear();
                Retired.Clear();
            }
        }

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
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.AssetPathToGUID(path);
        }

        private static void RenewConvertedObjects(Scene scene, string sceneId, HashSet<GameObject> renewed)
        {
            if (!_wasConnected || !_receivedSnapshot || !TeamForgeConnectionService.PrefabInstanceCreateAvailable) return;
            List<GameObject> converted = null;
            foreach (var pair in LocalObjectByKey)
            {
                var target = pair.Value;
                if (target == null || target.scene != scene || !Authoritative.TryPeekByKey(pair.Key, out _) || !(PrefabLinkOf(target) is { } link)) continue;
                if (!PrefabLinks.ByKey.TryGetValue(pair.Key, out var before)) PrefabLinks.ByKey[pair.Key] = link;
                else if (before != link)
                {
                    var root = PrefabUtility.GetOutermostPrefabInstanceRoot(target);
                    (converted ??= new List<GameObject>()).Add(root != null ? root : target);
                }
            }
            PrefabLinks.Waiting = false;
            if (converted == null) return;
            foreach (var root in converted)
            {
                // Until teammates can have the asset, they keep the objects as they were.
                if (PrefabUtility.IsPartOfPrefabInstance(root))
                {
                    var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal) || TeamForgeNewAssets.IsPrefabOnlyHere(path)) continue;
                }
                var members = new List<string>();
                var locked = false;
                foreach (var pair in LocalObjectByKey)
                {
                    if (pair.Value == null || !pair.Value.transform.IsChildOf(root.transform) || !Authoritative.TryPeekByKey(pair.Key, out var row)) continue;
                    members.Add(pair.Key);
                    locked |= ParentLockedByOther(sceneId, row.ObjectId);
                }
                PrefabLinks.Waiting |= locked;
                if (locked) continue;
                foreach (var key in members)
                {
                    var target = LocalObjectByKey[key];
                    LocalObjectByKey[key] = null;
                    PrefabLinks.Retired.Add(key);
                    if (Authoritative.TryPeekByKey(key, out var row) && TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId))
                        TeamForgeHierarchyIdentityRegistry.Forget(row.ObjectId);
                    TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
                    renewed.Add(target);
                }
            }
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
        private static void NoteReferencesTo(HashSet<GameObject> targets)
        {
            if (!TracksComponentEdits) return;
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.isLoaded || !TryGetSceneId(scene, out var sceneId) || !AuthoritativeSceneIds.Contains(sceneId)) continue;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var component in root.GetComponentsInChildren<Component>(true))
                        if (component != null && !(component is Transform) && !targets.Contains(component.gameObject) &&
                            RefersTo(component, targets)) ComponentEdits.Tracker.NoteChanged(component);
            }
        }

        private static bool RefersTo(Component component, HashSet<GameObject> targets)
        {
            using (var serialized = new SerializedObject(component))
            {
                var property = serialized.GetIterator();
                for (var enter = true; property.Next(enter);)
                {
                    enter = property.propertyType == SerializedPropertyType.Generic;
                    if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_GameObject") continue;
                    var value = property.objectReferenceValue;
                    var owner = value is Component other ? other.gameObject : value as GameObject;
                    if (owner != null && targets.Contains(owner)) return true;
                }
            }
            return false;
        }
    }
}
