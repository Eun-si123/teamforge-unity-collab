using System;
using System.Globalization;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Captures only the Editor's local import identity. It is not a signed
    // asset witness, a placement receipt, or authorization to edit anything.
    internal static class TeamForgeWp6NativePrefabSourceCandidate
    {
        internal readonly struct Identity
        {
            internal Identity(string path, string guid, long owner, long transform)
            {
                Path = path;
                Guid = guid;
                Owner = owner.ToString(CultureInfo.InvariantCulture);
                Transform = transform.ToString(CultureInfo.InvariantCulture);
            }

            internal string Path { get; }
            internal string Guid { get; }
            internal string Owner { get; }
            internal string Transform { get; }
        }

        internal static bool TryObserve(GameObject instance, out Identity observation)
        {
            observation = default;
            if (instance == null || EditorApplication.isPlayingOrWillChangePlaymode ||
                EditorUtility.IsPersistent(instance) || !instance.scene.IsValid() ||
                !instance.scene.isLoaded || string.IsNullOrEmpty(instance.scene.path) ||
                EditorSceneManager.IsPreviewScene(instance.scene) ||
                PrefabStageUtility.GetPrefabStage(instance) != null ||
                instance.transform.parent != null ||
                !PrefabUtility.IsOutermostPrefabInstanceRoot(instance) ||
                PrefabUtility.GetPrefabInstanceStatus(instance) != PrefabInstanceStatus.Connected ||
                PrefabUtility.GetPrefabAssetType(instance) != PrefabAssetType.Regular ||
                !HasOnlyExactTransform(instance) ||
                PrefabUtility.HasPrefabInstanceAnyOverrides(instance, includeDefaultOverrides: false))
                return false;

            var source = PrefabUtility.GetCorrespondingObjectFromSource(instance);
            if (source == null || !HasOnlyExactTransform(source) ||
                PrefabUtility.GetCorrespondingObjectFromSource(instance.transform) != source.transform)
                return false;
            var path = AssetDatabase.GetAssetPath(source);
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                !path.EndsWith(".prefab", StringComparison.Ordinal) ||
                AssetDatabase.LoadMainAssetAtPath(path) != source ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long owner) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source.transform, out string transformGuid, out long transform) ||
                owner == 0 || transform == 0 || owner == transform || guid != transformGuid ||
                !IsCanonicalAssetGuid(guid))
                return false;

            observation = new Identity(path, guid, owner, transform);
            return true;
        }

        private static bool IsCanonicalAssetGuid(string guid)
        {
            if (guid == null || guid.Length != 32 || guid == "00000000000000000000000000000000") return false;
            foreach (var digit in guid)
                if (!(digit >= '0' && digit <= '9') && !(digit >= 'a' && digit <= 'f')) return false;
            return true;
        }

        private static bool HasOnlyExactTransform(GameObject gameObject)
        {
            if (gameObject.transform.GetType() != typeof(Transform) || gameObject.transform.childCount != 0) return false;
            var components = gameObject.GetComponents<Component>();
            return components.Length == 1 && components[0] == gameObject.transform;
        }
    }
}
