using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Some scripts make objects that Unity never saves, such as the parts of a
    // TextMesh Pro text that uses a second font (#1143). Every Editor makes its
    // own, so they are not shared, and nothing here counts them as siblings.
    // The same goes for what is left of an instance whose Prefab was lost before the Session: Unity
    // gives it no identity, and everyone with this Scene has it.
    public static partial class TeamForgeHierarchySyncService
    {
        private static class Generated
        {
            // By what they are in, for those with one among their children or root objects.
            private static readonly Dictionary<Transform, List<Transform>> Parents = new Dictionary<Transform, List<Transform>>();
            private static readonly Dictionary<Scene, List<Transform>> Scenes = new Dictionary<Scene, List<Transform>>();
            private static readonly HashSet<Transform> Broken = new HashSet<Transform>();
            private static readonly List<Transform> Buffer = new List<Transform>();
            private static bool _isCurrent;

            static Generated() => EditorApplication.hierarchyChanged += Invalidate;

            internal static void Invalidate() => _isCurrent = false;

            internal static bool IsAny
            {
                get
                {
                    if (!_isCurrent) Find();
                    return Parents.Count != 0 || Scenes.Count != 0;
                }
            }

            internal static bool Is(Transform target) => IsUnsaved(target) || (IsAny && Broken.Contains(target));

            private static bool IsUnsaved(Transform target) => (target.gameObject.hideFlags & HideFlags.DontSaveInEditor) != 0;

            private static bool IsBroken(GameObject target) => PrefabUtility.IsPrefabAssetMissing(target) &&
                !TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out _) && !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out _);

            internal static bool IsAmongChildrenOf(Transform parent, Scene scene) => IsAny && (parent != null ? Parents.ContainsKey(parent) : Scenes.ContainsKey(scene));

            // How many siblings of this one nobody counts.
            internal static int CountBefore(Transform target)
            {
                var (parent, scene, at, count) = (target.parent, target.gameObject.scene, target.GetSiblingIndex(), 0);
                if (!IsAny || !(parent != null ? Parents.TryGetValue(parent, out var made) : Scenes.TryGetValue(scene, out made))) return 0;
                foreach (var one in made)
                    if (one != null && Is(one) && one.parent == parent && one.gameObject.scene == scene && one.GetSiblingIndex() < at) count++;
                return count;
            }

            internal static bool Includes(Transform target)
            {
                if (!IsAny) return false;
                for (; target != null; target = target.parent)
                    if (Is(target)) return true;
                return false;
            }

            private static void Find()
            {
                _isCurrent = true;
                Parents.Clear();
                Scenes.Clear();
                Broken.Clear();
                for (var index = 0; index < SceneManager.sceneCount; index++)
                {
                    var scene = SceneManager.GetSceneAt(index);
                    if (!scene.isLoaded) continue;
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        root.GetComponentsInChildren(true, Buffer);
                        foreach (var target in Buffer)
                        {
                            if (!IsUnsaved(target))
                            {
                                if (!IsBroken(target.gameObject)) continue;
                                Broken.Add(target);
                            }
                            List<Transform> made;
                            if (target.parent == null)
                            {
                                if (!Scenes.TryGetValue(scene, out made)) Scenes.Add(scene, made = new List<Transform>());
                            }
                            else if (!Parents.TryGetValue(target.parent, out made)) Parents.Add(target.parent, made = new List<Transform>());
                            made.Add(target);
                        }
                    }
                }
                Buffer.Clear();
            }
        }

        // What a Scene has for everyone.
        private static List<GameObject> ObjectsIn(Scene scene)
        {
            var objects = new List<GameObject>();
            var roots = scene.GetRootGameObjects();
            // Prefab Mode has a Scene of its own.
            if (roots.Length != 0 && PrefabStageUtility.GetPrefabStage(roots[0]) != null) return objects;
            foreach (var root in roots)
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                    if (!Generated.Includes(transform)) objects.Add(transform.gameObject);
            return objects;
        }

        private static List<Transform> SharedChildrenOf(Transform parent, Scene scene)
        {
            var children = new List<Transform>();
            if (parent != null) foreach (Transform child in parent) children.Add(child);
            else foreach (var root in scene.GetRootGameObjects()) children.Add(root.transform);
            children.RemoveAll(Generated.Is);
            return children;
        }

        private static int SiblingIndexOf(Transform target) => target.GetSiblingIndex() - (!Generated.IsAny || Generated.Is(target) ? 0 : Generated.CountBefore(target));

        private static int ChildCountOf(Transform parent, Scene scene) => Generated.IsAmongChildrenOf(parent, scene) ? SharedChildrenOf(parent, scene).Count
            : parent != null ? parent.childCount : scene.rootCount;

        private static int ChildCountOf(Transform parent) => ChildCountOf(parent, default);

        private static Transform ChildOf(Transform parent, int index) => Generated.IsAmongChildrenOf(parent, default)
            ? SharedChildrenOf(parent, default)[index] : parent.GetChild(index);

        // Right before the one that is to follow it, so that those nobody
        // counts stay in front of what they are in front of.
        private static void SetSiblingIndexOf(Transform target, int index)
        {
            if (Generated.IsAmongChildrenOf(target.parent, target.gameObject.scene))
            {
                var others = SharedChildrenOf(target.parent, target.gameObject.scene);
                others.Remove(target);
                if (index >= others.Count)
                {
                    target.SetAsLastSibling();
                    return;
                }
                var next = others[index].GetSiblingIndex();
                index = target.GetSiblingIndex() < next ? next - 1 : next;
            }
            target.SetSiblingIndex(index);
        }
    }
}
