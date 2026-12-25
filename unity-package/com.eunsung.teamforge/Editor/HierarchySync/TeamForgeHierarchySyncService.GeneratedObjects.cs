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
    public static partial class TeamForgeHierarchySyncService
    {
        private static class Generated
        {
            // Those with one among their children, or among their root objects.
            private static readonly HashSet<Transform> Parents = new HashSet<Transform>();
            private static readonly HashSet<Scene> Scenes = new HashSet<Scene>();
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

            internal static bool Is(Transform target) => (target.gameObject.hideFlags & HideFlags.DontSaveInEditor) != 0;

            internal static bool IsAmongChildrenOf(Transform parent, Scene scene) => IsAny && (parent != null ? Parents.Contains(parent) : Scenes.Contains(scene));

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
                for (var index = 0; index < SceneManager.sceneCount; index++)
                {
                    var scene = SceneManager.GetSceneAt(index);
                    if (!scene.isLoaded) continue;
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        root.GetComponentsInChildren(true, Buffer);
                        foreach (var target in Buffer)
                        {
                            if (!Is(target)) continue;
                            if (target.parent == null) Scenes.Add(scene);
                            else Parents.Add(target.parent);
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
            foreach (var root in scene.GetRootGameObjects())
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                    if (PrefabStageUtility.GetPrefabStage(transform.gameObject) == null && !Generated.Includes(transform)) objects.Add(transform.gameObject);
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

        private static int SiblingIndexOf(Transform target) => !Generated.IsAmongChildrenOf(target.parent, target.gameObject.scene) || Generated.Is(target)
            ? target.GetSiblingIndex() : SharedChildrenOf(target.parent, target.gameObject.scene).IndexOf(target);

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
