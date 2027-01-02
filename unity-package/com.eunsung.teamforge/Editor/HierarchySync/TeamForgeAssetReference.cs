using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // A Project asset as Unity itself stores the reference: "<asset GUID>:
    // <local file id>", or empty for none (#1143). Every Editor of a Project
    // agrees on it; a path or name may differ.
    internal static class TeamForgeAssetReference
    {
        private const string BuiltInGuid = "0000000000000000f000000000000000";
        private const string BuiltInPath = "Resources/unity_builtin_extra";
        internal const string BuiltInDefaultMaterial = BuiltInGuid + ":10303";

        // Scans read every Renderer, and most share a few Materials.
        private static readonly Dictionary<Object, string> ReferenceByAsset = new Dictionary<Object, string>();
        private static Dictionary<string, Object> _builtIn;

        static TeamForgeAssetReference()
        {
            // An asset can be created, moved, replaced or deleted.
            EditorApplication.projectChanged += ReferenceByAsset.Clear;
        }

        // Null for an object that is not an asset: no teammate has it.
        internal static string Of(Object asset)
        {
            if (ReferenceByAsset.TryGetValue(asset, out var known)) return known;
            string reference = null;
            if (EditorUtility.IsPersistent(asset) &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long fileId))
            {
                reference = guid + ":" + fileId.ToString(CultureInfo.InvariantCulture);
                if (!TrySplit(reference, out _)) reference = null;
            }
            ReferenceByAsset[asset] = reference;
            return reference;
        }

        internal static bool IsValidOrEmpty(string reference) => string.IsNullOrEmpty(reference) || TrySplit(reference, out _);

        // True with null for an empty reference, false when the asset is missing here.
        internal static bool TryLoad<T>(string reference, out T asset) where T : Object
        {
            asset = null;
            if (string.IsNullOrEmpty(reference)) return true;
            if (!TrySplit(reference, out var guid)) return false;
            if (guid == BuiltInGuid)
            {
                if (_builtIn == null)
                {
                    _builtIn = new Dictionary<string, Object>(StringComparer.Ordinal);
                    foreach (var found in AssetDatabase.LoadAllAssetsAtPath(BuiltInPath))
                        if (found != null && Of(found) is string name) _builtIn[name] = found;
                }
                asset = _builtIn.TryGetValue(reference, out var builtIn) ? builtIn as T : null;
                return asset != null;
            }
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return false;
            asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (asset != null && Of(asset) == reference) return true;
            // Inside a model or another asset.
            asset = null;
            foreach (var found in AssetDatabase.LoadAllAssetsAtPath(path))
                if (found is T inside && Of(inside) == reference) { asset = inside; return true; }
            return false;
        }

        // True when a serialized reference, or one in a serialized array,
        // names an asset that is gone. The C# property shows null for it.
        internal static bool HasMissing(Component component, string propertyPath)
        {
            using (var serialized = new SerializedObject(component))
            {
                var property = serialized.FindProperty(propertyPath);
                if (property == null) return false;
                if (!property.isArray) return IsMissing(property);
                for (var index = 0; index < property.arraySize; index++)
                    if (IsMissing(property.GetArrayElementAtIndex(index))) return true;
                return false;
            }
        }

        internal static bool IsMissing(SerializedProperty property)
        {
            if (property.propertyType != SerializedPropertyType.ObjectReference || property.objectReferenceValue != null) return false;
#if UNITY_6000_4_OR_NEWER
            return property.objectReferenceEntityIdValue.IsValid();
#else
            return property.objectReferenceInstanceIDValue != 0;
#endif
        }

        // What Unity calls it while it is open, also of what a reference says that is gone.
        internal static string IdOf(Object target) => target == null ? string.Empty
#if UNITY_6000_4_OR_NEWER
            : target.GetEntityId().ToString();
        internal static string IdOf(SerializedProperty reference) => reference.objectReferenceEntityIdValue.ToString();
#else
            : target.GetInstanceID().ToString();
        internal static string IdOf(SerializedProperty reference) => reference.objectReferenceInstanceIDValue.ToString();
#endif

        // One of these that is gone by now. Undo can bring it back, so the value still says which it was.
        internal static bool IsTo(SerializedProperty property, ICollection<Component> gone)
        {
            if (gone.Count == 0 || !IsMissing(property)) return false;
            foreach (var component in gone)
#if UNITY_6000_4_OR_NEWER
                if (property.objectReferenceEntityIdValue == component.GetEntityId()) return true;
#else
                if (property.objectReferenceInstanceIDValue == component.GetInstanceID()) return true;
#endif
            return false;
        }

        private static bool TrySplit(string reference, out string guid)
        {
            guid = null;
            if (reference.Length < 34 || reference[32] != ':' ||
                !long.TryParse(reference.Substring(33), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var fileId) ||
                fileId == 0 || fileId.ToString(CultureInfo.InvariantCulture).Length != reference.Length - 33) return false;
            for (var index = 0; index < 32; index++)
                if (!((reference[index] >= '0' && reference[index] <= '9') || (reference[index] >= 'a' && reference[index] <= 'f'))) return false;
            guid = reference.Substring(0, 32);
            return true;
        }
    }
}
