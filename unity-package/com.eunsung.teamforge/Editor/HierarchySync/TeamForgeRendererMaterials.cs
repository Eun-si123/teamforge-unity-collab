using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace EunSung.TeamForge
{
    // The Material asset in each slot of a Mesh Renderer or Skinned Mesh
    // Renderer (#1143). A slot is "<asset GUID>:<local file id>", the reference
    // Unity itself stores, or empty when nothing is assigned. The Material's
    // own colors and textures belong to its asset file and do not travel here.
    // Mirrors server/src/renderer-materials.mjs.
    internal sealed class TeamForgeRendererMaterials : ITeamForgeComponentValues
    {
        private const int MaximumSlots = 128;
        private const string BuiltInGuid = "0000000000000000f000000000000000";
        private const string BuiltInPath = "Resources/unity_builtin_extra";
        private const string BuiltInDefault = BuiltInGuid + ":10303";

        private static readonly List<Material> Scratch = new List<Material>();
        // Scans read every Renderer, and most share a few Materials.
        private static readonly Dictionary<Material, string> SlotByMaterial = new Dictionary<Material, string>();
        private static Dictionary<string, Material> _builtIn;

        private readonly string[] _slots;

        private TeamForgeRendererMaterials(string[] slots) { _slots = slots; }

        static TeamForgeRendererMaterials()
        {
            // An asset can be created, moved, replaced or deleted.
            EditorApplication.projectChanged += SlotByMaterial.Clear;
        }

        internal string[] ToSlots() => (string[])_slots.Clone();

        internal bool SameAs(TeamForgeRendererMaterials other)
        {
            if (other == null || other._slots.Length != _slots.Length) return false;
            for (var index = 0; index < _slots.Length; index++)
                if (!string.Equals(_slots[index], other._slots[index], StringComparison.Ordinal)) return false;
            return true;
        }

        internal static bool TryFromSlots(string[] slots, out TeamForgeRendererMaterials materials)
        {
            materials = null;
            if (slots == null || slots.Length > MaximumSlots) return false;
            foreach (var slot in slots)
                if (!string.IsNullOrEmpty(slot) && !TrySplit(slot, out _, out _)) return false;
            materials = new TeamForgeRendererMaterials(Array.ConvertAll(slots, slot => slot ?? string.Empty));
            return true;
        }

        internal static bool TryCapture(GameObject target, out TeamForgeRendererMaterials materials)
        {
            materials = null;
            return TryCapture(RendererOf(target), out materials);
        }

        // False when a slot holds something no teammate has: a Material that
        // is not an asset, or a reference whose asset is missing here.
        private static bool TryCapture(Renderer renderer, out TeamForgeRendererMaterials materials)
        {
            materials = null;
            if (renderer == null) return false;
            renderer.GetSharedMaterials(Scratch);
            try
            {
                if (Scratch.Count > MaximumSlots) return false;
                var slots = new string[Scratch.Count];
                var empty = false;
                for (var index = 0; index < slots.Length; index++)
                {
                    var material = Scratch[index];
                    if (material == null) { slots[index] = string.Empty; empty = true; }
                    else if ((slots[index] = SlotOf(material)) == null) return false;
                }
                if (empty && HasMissingReference(renderer)) return false;
                materials = new TeamForgeRendererMaterials(slots);
                return true;
            }
            finally { Scratch.Clear(); }
        }

        // The Material Unity gives a new 3D object in this Project, which a
        // shared primitive has until its row says otherwise.
        internal static TeamForgeRendererMaterials PipelineDefault()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var slot = pipeline == null ? BuiltInDefault : pipeline.defaultMaterial == null ? null : SlotOf(pipeline.defaultMaterial);
            return slot == null ? null : new TeamForgeRendererMaterials(new[] { slot });
        }

        // What the Prefab asset itself assigns, before any override.
        internal static TeamForgeRendererMaterials OfPrefabSource(GameObject instance)
        {
            var renderer = RendererOf(instance);
            return renderer != null && TryCapture(PrefabUtility.GetCorrespondingObjectFromSource(renderer), out var source) ? source : null;
        }

        private static Renderer RendererOf(GameObject target)
        {
            if (target == null || !target.TryGetComponent<Renderer>(out var renderer)) return null;
            return renderer is MeshRenderer || renderer is SkinnedMeshRenderer ? renderer : null;
        }

        private static string SlotOf(Material material)
        {
            if (SlotByMaterial.TryGetValue(material, out var known)) return known;
            string slot = null;
            if (EditorUtility.IsPersistent(material) &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long fileId))
            {
                slot = guid + ":" + fileId.ToString(CultureInfo.InvariantCulture);
                if (!TrySplit(slot, out _, out _)) slot = null;
            }
            SlotByMaterial[material] = slot;
            return slot;
        }

        private static bool HasMissingReference(Renderer renderer)
        {
            using var serialized = new SerializedObject(renderer);
            var slots = serialized.FindProperty("m_Materials");
            if (slots == null || !slots.isArray) return true;
            for (var index = 0; index < slots.arraySize; index++)
            {
                var slot = slots.GetArrayElementAtIndex(index);
                if (slot.objectReferenceValue != null) continue;
#if UNITY_6000_4_OR_NEWER
                if (slot.objectReferenceEntityIdValue.IsValid()) return true;
#else
                if (slot.objectReferenceInstanceIDValue != 0) return true;
#endif
            }
            return false;
        }

        private static bool TrySplit(string slot, out string guid, out long fileId)
        {
            guid = null;
            fileId = 0;
            if (slot.Length < 34 || slot[32] != ':' ||
                !long.TryParse(slot.Substring(33), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fileId) ||
                fileId == 0 || fileId.ToString(CultureInfo.InvariantCulture).Length != slot.Length - 33) return false;
            for (var index = 0; index < 32; index++)
                if (!((slot[index] >= '0' && slot[index] <= '9') || (slot[index] >= 'a' && slot[index] <= 'f'))) return false;
            guid = slot.Substring(0, 32);
            return true;
        }

        private static bool TryLoad(string slot, out Material material)
        {
            material = null;
            if (slot.Length == 0) return true;
            if (!TrySplit(slot, out var guid, out _)) return false;
            if (guid == BuiltInGuid)
            {
                if (_builtIn == null)
                {
                    _builtIn = new Dictionary<string, Material>(StringComparer.Ordinal);
                    foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(BuiltInPath))
                        if (asset is Material found && SlotOf(found) is string known) _builtIn[known] = found;
                }
                return _builtIn.TryGetValue(slot, out material) && material != null;
            }
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return false;
            material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material != null && SlotOf(material) == slot) return true;
            // A Material inside a model or another asset.
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset is Material inside && SlotOf(inside) == slot) { material = inside; return true; }
            material = null;
            return false;
        }

        Component ITeamForgeComponentValues.FindOn(GameObject target) => RendererOf(target);

        ITeamForgeComponentValues ITeamForgeComponentValues.Read(Component component) =>
            TryCapture((Renderer)component, out var current) ? current : null;

        bool ITeamForgeComponentValues.SameAs(ITeamForgeComponentValues other) => SameAs(other as TeamForgeRendererMaterials);

        // The first slot whose Material this Project does not have, or null.
        internal string FirstMissing() => Array.Find(_slots, slot => !TryLoad(slot, out _));

        bool ITeamForgeComponentValues.CanApply => FirstMissing() == null;

        void ITeamForgeComponentValues.ApplyTo(Component component) =>
            ((Renderer)component).sharedMaterials = Array.ConvertAll(_slots, slot => TryLoad(slot, out var material) ? material : null);
    }
}
