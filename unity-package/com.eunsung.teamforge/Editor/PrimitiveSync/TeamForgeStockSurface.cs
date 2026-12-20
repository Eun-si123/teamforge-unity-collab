using UnityEditor;
using UnityEditor.PackageManager;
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
        // Keep URP optional. The template carries no material reference, so
        // only accept Unity's package Lit resource, never a project default
        // with a matching name, shader or a copied asset GUID.
        private const string UrpLit = "Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat";
        internal static bool SupportsPipeline
        {
            get
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                if (pipeline == null) return true;
                var type = pipeline.GetType();
                if (type.FullName != "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset" ||
                    type.Assembly.GetName().Name != "Unity.RenderPipelines.Universal.Runtime") return false;
                var material = pipeline.defaultMaterial;
                if (material == null || AssetDatabase.GetAssetPath(material) != UrpLit ||
                    !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long id) ||
                    guid != "31321ba15b8f8eb4c954353edc038b1d" || id != 2100000 ||
                    material.shader == null || material.shader.name != "Universal Render Pipeline/Lit") return false;
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(UrpLit);
                return package != null && (package.source == PackageSource.BuiltIn || package.source == PackageSource.Registry);
            }
        }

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
                // A duplicate retains the source's lighting choices. The wire
                // template can only reconstruct the engine's default probes.
                renderer.lightProbeUsage != LightProbeUsage.BlendProbes ||
                renderer.reflectionProbeUsage != ReflectionProbeUsage.BlendProbes ||
                renderer.lightProbeProxyVolumeOverride != null ||
                renderer.probeAnchor != null || renderer.additionalVertexStreams != null ||
                renderer.sortingLayerID != 0 || renderer.sortingOrder != 0 || renderer.renderingLayerMask != 1u)
                return false;

            template = stock;
            return true;
        }
    }
}
