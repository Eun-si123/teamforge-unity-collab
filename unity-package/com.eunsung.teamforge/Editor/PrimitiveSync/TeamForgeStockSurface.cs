using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace EunSung.TeamForge
{
    // These templates have one inseparable engine-owned visual and physics
    // mesh. No asset path, material or editable Component payload is involved.
    internal static class TeamForgeStockSurface
    {
        internal const string Plane = "plane-v1";
        internal const string Quad = "quad-v1";
        internal static bool SupportsPipeline => GraphicsSettings.currentRenderPipeline == null;
        internal static bool IsTemplate(string template) => template == Plane || template == Quad;
        internal static PrimitiveType Shape(string template) => template == Plane ? PrimitiveType.Plane :
            template == Quad ? PrimitiveType.Quad : throw new System.ArgumentException(nameof(template));

        internal static string MeshTemplate(Mesh mesh)
        {
            if (mesh == null || AssetDatabase.GetAssetPath(mesh) != "Library/unity default resources" ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId) ||
                guid != "0000000000000000e000000000000000") return null;
            return localId == 10209 ? Plane : localId == 10210 ? Quad : null;
        }

        // Creation also checks the exact four-component graph. On rejoin,
        // children and later M2 additions have independent authority.
        internal static bool TryIdentify(GameObject target, out string template)
        {
            template = string.Empty;
            if (target == null || !SupportsPipeline || PrefabUtility.IsPartOfAnyPrefab(target) ||
                target.transform.GetType() != typeof(Transform)) return false;
            var filter = target.GetComponent<MeshFilter>();
            var renderer = target.GetComponent<MeshRenderer>();
            var collider = target.GetComponent<MeshCollider>();
            if (filter == null || renderer == null || collider == null ||
                target.GetComponents<MeshRenderer>().Length != 1 || target.GetComponents<MeshFilter>().Length != 1 ||
                target.GetComponents<MeshCollider>().Length != 1) return false;

            var mesh = filter.sharedMesh;
            var stock = MeshTemplate(mesh);
            if (stock == null || collider.sharedMesh != mesh) return false;

            const MeshColliderCookingOptions StockCooking = MeshColliderCookingOptions.CookForFasterSimulation |
                MeshColliderCookingOptions.EnableMeshCleaning | MeshColliderCookingOptions.WeldColocatedVertices |
                MeshColliderCookingOptions.UseFastMidphase;
            if (!collider.enabled || collider.isTrigger || collider.convex || collider.cookingOptions != StockCooking ||
                collider.sharedMaterial != null || collider.contactOffset != 0.01f || collider.providesContacts ||
                collider.includeLayers.value != 0 || collider.excludeLayers.value != 0 || collider.layerOverridePriority != 0)
                return false;

            if (!renderer.enabled || renderer.forceRenderingOff ||
                renderer.sharedMaterials.Length != 1 || !TeamForgePrimitiveTemplateRuntime.IsPipelineDefaultMaterial(renderer.sharedMaterial) ||
                renderer.HasPropertyBlock() || renderer.shadowCastingMode != ShadowCastingMode.On ||
                !renderer.receiveShadows || !renderer.allowOcclusionWhenDynamic ||
                renderer.probeAnchor != null || renderer.additionalVertexStreams != null ||
                renderer.sortingLayerID != 0 || renderer.sortingOrder != 0 || renderer.renderingLayerMask != 1u)
                return false;

            template = stock;
            return true;
        }
    }
}
