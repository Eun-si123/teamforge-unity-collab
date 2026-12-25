using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace EunSung.TeamForge
{
    // The Material asset in each slot of a Mesh Renderer or Skinned Mesh
    // Renderer, or empty when nothing is assigned (#1143). The Material's own
    // colors and textures belong to its asset file and do not travel here.
    // Mirrors server/src/renderer-materials.mjs.
    internal sealed class TeamForgeRendererMaterials : ITeamForgeComponentValues
    {
        private const int MaximumSlots = 128;
        private static readonly List<Material> Scratch = new List<Material>();

        private readonly string[] _slots;

        private TeamForgeRendererMaterials(string[] slots) { _slots = slots; }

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
            if (slots == null || slots.Length > MaximumSlots || !Array.TrueForAll(slots, TeamForgeAssetReference.IsValidOrEmpty)) return false;
            materials = new TeamForgeRendererMaterials(Array.ConvertAll(slots, slot => slot ?? string.Empty));
            return true;
        }

        // False when a slot holds something no teammate has: a Material that
        // is not an asset, or a reference whose asset is missing here.
        internal static bool TryCapture(GameObject target, out TeamForgeRendererMaterials materials)
        {
            materials = null;
            var renderer = RendererOf(target);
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
                    else if ((slots[index] = TeamForgeAssetReference.Of(material)) == null) return false;
                }
                if (empty && TeamForgeAssetReference.HasMissing(renderer, "m_Materials")) return false;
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
            var slot = pipeline == null ? TeamForgeAssetReference.BuiltInDefaultMaterial
                : pipeline.defaultMaterial == null ? null : TeamForgeAssetReference.Of(pipeline.defaultMaterial);
            return slot == null ? null : new TeamForgeRendererMaterials(new[] { slot });
        }

        private static Renderer RendererOf(GameObject target)
        {
            if (target == null || !target.TryGetComponent<Renderer>(out var renderer)) return null;
            return renderer is MeshRenderer || renderer is SkinnedMeshRenderer ? renderer : null;
        }

        Component ITeamForgeComponentValues.FindOn(GameObject target) => RendererOf(target);

        bool ITeamForgeComponentValues.SameAs(ITeamForgeComponentValues other) => SameAs(other as TeamForgeRendererMaterials);

        string ITeamForgeComponentValues.FirstMissing() =>
            Array.Find(_slots, slot => !TeamForgeAssetReference.TryLoad<Material>(slot, out _));

        void ITeamForgeComponentValues.ApplyTo(GameObject target) => RendererOf(target).sharedMaterials =
            Array.ConvertAll(_slots, slot => TeamForgeAssetReference.TryLoad<Material>(slot, out var material) ? material : null);

        void ITeamForgeComponentValues.WriteTo(HierarchyOperationMessage message)
        {
            message.hasMaterials = true;
            message.materials = ToSlots();
        }
    }
}
