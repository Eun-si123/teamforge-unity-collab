using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace EunSung.TeamForge
{
    // Fixed engine-owned templates. No wire-provided asset path, material or
    // arbitrary Component type is interpreted by this adapter.
    internal static class TeamForgePrimitiveTemplateRuntime
    {
        internal const string Cube = "cube-v1";
        internal const string Sphere = "sphere-v1";
        internal const string Capsule = "capsule-v1";
        internal const string Cylinder = "cylinder-v1";
        internal static bool IsTemplate(string value) =>
            value == Cube || value == Sphere || value == Capsule || value == Cylinder;

        // Unity's own Collider for each built-in shape. Cylinder has no
        // cylinder Collider in Unity; its primitive gets a CapsuleCollider.
        internal static string ColliderTypeName(string template) =>
            template == Cube ? TeamForgeColliderContract.Box :
            template == Sphere ? TeamForgeColliderContract.Sphere :
            template == Capsule || template == Cylinder ? TeamForgeColliderContract.Capsule : null;

        internal static string DisplayName(string template) =>
            template == Cube ? "Cube" : template == Sphere ? "Sphere" :
            template == Capsule ? "Capsule" : template == Cylinder ? "Cylinder" : "Primitive";

        private static PrimitiveType PrimitiveFor(string template) =>
            template == Cube ? PrimitiveType.Cube : template == Sphere ? PrimitiveType.Sphere :
            template == Capsule ? PrimitiveType.Capsule : PrimitiveType.Cylinder;

        // Unity's built-in mesh resource names for each primitive.
        private static string MeshResource(string template) =>
            template == Cube ? "Cube.fbx" : template == Sphere ? "New-Sphere.fbx" :
            template == Capsule ? "New-Capsule.fbx" : "New-Cylinder.fbx";

        // Identity only, not template admission: never instantiate MeshFilter.mesh
        // or infer the shared mesh from a mutable name or the Collider type.
        private static readonly string[] MeshTemplates = { Cube, Sphere, Capsule, Cylinder };
        internal static string BuiltInMeshTemplate(Mesh mesh)
        {
            if (mesh == null) return null;
            try
            {
                foreach (var template in MeshTemplates)
                    if (Resources.GetBuiltinResource<Mesh>(MeshResource(template)) == mesh) return template;
            }
            catch (Exception) { /* A missing engine resource is not proof of identity. */ }
            return null;
        }

        internal static bool IsTemplateOrEmpty(string value) => string.IsNullOrEmpty(value) || IsTemplate(value);

        // A Project property: every Editor of the same Project agrees on it, so a
        // default-on Editor can omit the capability instead of failing to connect.
        // The template carries no material. Each Editor uses the default 3D
        // material of the active pipeline, exactly as Unity's own GameObject >
        // 3D Object menu does. Built-in, URP and HDRP all define one. A custom
        // scriptable pipeline that defines none cannot reproduce a native
        // primitive, so it omits the capability.
        internal static bool SupportsRenderPipeline
        {
            get
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                return pipeline == null || pipeline.defaultMaterial != null;
            }
        }

        internal static bool IsSupportedEditor(out string error)
        {
            error = string.Empty;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            { error = "Shared primitives are available in Edit Mode only."; return false; }
            if (!SupportsRenderPipeline)
            { error = "Shared primitives need a render pipeline with a default 3D material. The active custom pipeline defines none."; return false; }
            return true;
        }

        // The material Unity itself gives a new 3D object in this Project. The
        // Built-in default is an internal asset whose public lookup returns null
        // on 6000.3.21f1, so it is matched by its internal location instead.
        internal static bool IsPipelineDefaultMaterial(Material material)
        {
            if (material == null) return false;
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline == null)
                return material.name == "Default-Material" &&
                    AssetDatabase.GetAssetPath(material) == "Resources/unity_builtin_extra";
            var expected = pipeline.defaultMaterial;
            return expected != null && material == expected;
        }

        internal static bool TryCreate(string template, out GameObject target, out string error)
        {
            target = null;
            if (!IsTemplate(template)) { error = "The shared primitive template is unsupported."; return false; }
            if (!IsSupportedEditor(out error)) return false;
            GameObject created = null;
            try
            {
                created = GameObject.CreatePrimitive(PrimitiveFor(template));
                var generated = created.GetComponents<Collider>();
                var expectedCollider = TeamForgeColliderContract.ComponentType(ColliderTypeName(template));
                if (generated.Length != 1 || generated[0] == null || generated[0].GetType() != expectedCollider)
                    throw new InvalidOperationException("Unexpected built-in Collider topology.");
                // M2's subsequent authoritative catalog owns the Collider. The
                // engine-generated instance has no approved logical identity.
                UnityEngine.Object.DestroyImmediate(generated[0]);
                // Match the local native menu result in a scriptable pipeline
                // even if CreatePrimitive itself left another material.
                var pipeline = GraphicsSettings.currentRenderPipeline;
                if (pipeline != null)
                {
                    var renderer = created.GetComponent<MeshRenderer>();
                    var expectedMaterial = pipeline.defaultMaterial;
                    if (renderer == null || expectedMaterial == null)
                        throw new InvalidOperationException("The active pipeline has no default 3D material.");
                    if (renderer.sharedMaterial != expectedMaterial) renderer.sharedMaterial = expectedMaterial;
                }
                if (!ValidateExisting(template, created, out error))
                    throw new InvalidOperationException(error);
                target = created; error = string.Empty; return true;
            }
            catch (Exception)
            {
                if (created != null) UnityEngine.Object.DestroyImmediate(created);
                error = "The built-in primitive could not be materialized safely. No shared visual was fabricated from an asset path.";
                return false;
            }
        }

        // Local eligibility only. The wire/catalog must not advertise or admit
        // either shape from this result; older Editors cannot reconstruct it.
        internal static bool TryIdentifyStockSurface(GameObject target, out PrimitiveType shape)
        {
            shape = default;
            if (target == null || !IsSupportedEditor(out _) ||
                GraphicsSettings.currentRenderPipeline != null ||
                PrefabUtility.IsPartOfAnyPrefab(target) || !target.activeSelf ||
                !MatchesObjectSettings(target, null) ||
                target.transform.GetType() != typeof(Transform) || target.transform.childCount != 0 ||
                target.GetComponents<Component>().Length != 4)
                return false;

            var filter = target.GetComponent<MeshFilter>();
            var renderer = target.GetComponent<MeshRenderer>();
            var collider = target.GetComponent<MeshCollider>();
            if (filter == null || renderer == null || collider == null)
                return false;

            var mesh = filter.sharedMesh;
            if (mesh == null || collider.sharedMesh != mesh ||
                AssetDatabase.GetAssetPath(mesh) != "Library/unity default resources" ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId) ||
                guid != "0000000000000000e000000000000000" ||
                (localId != 10209 && localId != 10210))
                return false;

            const MeshColliderCookingOptions StockCooking = MeshColliderCookingOptions.CookForFasterSimulation |
                MeshColliderCookingOptions.EnableMeshCleaning | MeshColliderCookingOptions.WeldColocatedVertices |
                MeshColliderCookingOptions.UseFastMidphase;
            if (!collider.enabled || collider.isTrigger || collider.convex || collider.cookingOptions != StockCooking ||
                collider.sharedMaterial != null || collider.contactOffset != 0.01f || collider.providesContacts ||
                collider.includeLayers.value != 0 || collider.excludeLayers.value != 0 || collider.layerOverridePriority != 0)
                return false;

            if (!renderer.enabled || renderer.forceRenderingOff ||
                renderer.sharedMaterials.Length != 1 || !IsPipelineDefaultMaterial(renderer.sharedMaterial) ||
                renderer.HasPropertyBlock() || renderer.shadowCastingMode != ShadowCastingMode.On ||
                !renderer.receiveShadows || !renderer.allowOcclusionWhenDynamic ||
                renderer.probeAnchor != null || renderer.additionalVertexStreams != null ||
                renderer.sortingLayerID != 0 || renderer.sortingOrder != 0 || renderer.renderingLayerMask != 1u)
                return false;

            shape = localId == 10209 ? PrimitiveType.Plane : PrimitiveType.Quad;
            return true;
        }

        // A native Unity GameObject menu creation may use the authenticated M3
        // template only when its exact engine-owned graph is the default one.
        // Never guess from a name, custom mesh, material, or component subtype.
        internal static bool TryIdentifyNativeDefault(GameObject target, out string template,
            string capturedActiveState = null, TeamForgeHierarchyState capturedSettings = null) =>
            TryIdentifyNativePrimitive(target, out template, capturedActiveState, capturedSettings, forNewShare: true);

        // Only the already-submitted pose path may retain a later local
        // Dynamic Occlusion override. The other strict share checks still apply.
        internal static bool TryIdentifyPendingNativeForPose(GameObject target, out string template,
            string capturedActiveState, TeamForgeHierarchyState capturedSettings) =>
            TryIdentifyNativePrimitive(target, out template, capturedActiveState, capturedSettings,
                forNewShare: true, allowLocalOcclusionOverride: true);

        private static bool TryIdentifyNativePrimitive(GameObject target, out string template,
            string capturedActiveState, TeamForgeHierarchyState capturedSettings, bool forNewShare,
            bool allowLocalOcclusionOverride = false)
        {
            template = string.Empty;
            if (target == null || PrefabUtility.IsPartOfAnyPrefab(target) ||
                target.transform.childCount != 0 || !IsSupportedEditor(out _) ||
                // The active checkbox belongs to the negotiated Hierarchy record,
                // not the mesh template. Without it only an active copy is safe.
                (string.IsNullOrEmpty(capturedActiveState) ? !target.activeSelf :
                    capturedActiveState != TeamForgeHierarchyState.ActiveStateOf(target)) ||
                !MatchesObjectSettings(target, capturedSettings))
                return false;
            // Like a generic Hierarchy create, a fixed primitive rebuilds a
            // plain Transform. Do not drop UI layout through this fallback.
            if (forNewShare && target.transform.GetType() != typeof(Transform)) return false;
            // Unity 6000.3.21f1 inserts BoxCollider before MeshRenderer.
            // Component iteration order is not the semantic identity contract.
            var parts = target.GetComponents<Component>();
            var filters = target.GetComponents<MeshFilter>();
            var renderers = target.GetComponents<MeshRenderer>();
            var colliders = target.GetComponents<Collider>();
            if (parts.Length != 4 || filters.Length != 1 || renderers.Length != 1 ||
                colliders.Length != 1 || filters[0] == null || renderers[0] == null ||
                colliders[0] == null || target.GetComponents<Transform>().Length != 1)
                return false;
            // A CapsuleCollider belongs to both Capsule and Cylinder; the
            // built-in mesh tells them apart.
            var colliderType = TeamForgeColliderContract.TypeNameOf(colliders[0]);
            var candidate = colliderType == TeamForgeColliderContract.Box ? Cube :
                colliderType == TeamForgeColliderContract.Sphere ? Sphere :
                colliderType == TeamForgeColliderContract.Capsule
                    ? (ValidateExisting(Capsule, target, out _) ? Capsule : Cylinder) : string.Empty;
            if (string.IsNullOrEmpty(candidate) ||
                !ValidateExisting(candidate, target, out _) ||
                !DefaultNativeCollider(colliders[0], candidate))
                return false;
            // Duplicate retains contact reporting and filtering, but a fixed
            // template cannot carry them. Do not block adoption of the original
            // Collider if a local override appeared after submission.
            if (forNewShare && (colliders[0].providesContacts || colliders[0].includeLayers.value != 0 ||
                colliders[0].excludeLayers.value != 0 || colliders[0].layerOverridePriority != 0))
                return false;
            // Only the material Unity's own menu gives a new 3D object in this
            // pipeline. An imported, renamed or edited material stays local.
            var renderer = renderers[0];
            var materials = renderer.sharedMaterials;
            var material = renderer.sharedMaterial;
            if (materials.Length != 1 || !renderer.enabled || !IsPipelineDefaultMaterial(material))
                return false;
            // Duplicate copies these Inspector overrides; the fixed template
            // does not. Do not start a new share that would lose them. After
            // submission a local shadow edit must not strand the already
            // submitted object's native Collider during receipt/adoption.
            if (forNewShare && (renderer.shadowCastingMode != ShadowCastingMode.On || !renderer.receiveShadows))
                return false;
            // Anchor Override references a local Transform. A duplicate retains
            // it, but the remote template would sample lighting at the Renderer
            // instead. Keep the copy local without blocking a pending receipt.
            if (forNewShare && renderer.probeAnchor != null)
                return false;
            // Extra vertex streams can override the visible geometry without
            // changing the built-in MeshFilter. The template cannot carry them.
            if (forNewShare && renderer.additionalVertexStreams != null)
                return false;
            // Renderer sorting order rides with native Duplicate but is not
            // part of the shared template or Collider receipt.
            if (forNewShare && renderer.sortingOrder != 0)
                return false;
            // A fixed template cannot carry the Inspector's Dynamic Occlusion
            // override. A later local override must not strand a pending receipt.
            if (forNewShare && !allowLocalOcclusionOverride && !renderer.allowOcclusionWhenDynamic)
                return false;
            template = candidate;
            return true;
        }

        // Duplicate preserves GameObject settings independently of the mesh
        // template. Only negotiated, exact values can travel on the create.
        private static bool MatchesObjectSettings(GameObject target, TeamForgeHierarchyState captured)
        {
            var originalDefaults = !target.isStatic && TeamForgeHierarchyState.StaticFlagsOf(target) == 0 &&
                target.layer == CreationLayer(target.transform.parent) && target.tag == TeamForgeHierarchyState.DefaultTag;
            if (captured == null || !captured.TracksObjectSettings) return originalDefaults;
            if (!TeamForgeHierarchyState.IsObjectSettings(captured.Tag, captured.Layer, captured.StaticFlags) ||
                captured.ObjectSettingsDiffer(target)) return false;
            // Preserve the original inherited-layer path. Do not widen it to
            // custom settings: different TagManagers can assign different
            // meanings to one slot or lack the same tag altogether.
            return originalDefaults || IsBuiltInObjectSetting(captured.Tag, captured.Layer);
        }

        // Unity's built-in tags and Default, TransparentFX, Ignore Raycast,
        // Water and UI layers. Unassigned slots are not portable.
        internal static bool IsBuiltInObjectSetting(string tag, int layer) =>
            (layer == 0 || layer == 1 || layer == 2 || layer == 4 || layer == 5) &&
            (tag == TeamForgeHierarchyState.DefaultTag || tag == "Respawn" || tag == "Finish" ||
                tag == "EditorOnly" || tag == "MainCamera" || tag == "Player" || tag == "GameController");

        // Unity's own creation under a parent gives the child that parent's
        // layer (GameObjectUtility.SetParentAndAlign); at the root it is Default.
        // A shared primitive is materialized the same way in every Editor.
        internal static int CreationLayer(Transform parent) => parent == null ? 0 : parent.gameObject.layer;

        private static bool DefaultNativeCollider(Component component, string template)
        {
            if (!(component is Collider collider) || !collider.enabled || collider.isTrigger ||
                collider.sharedMaterial != null ||
                !Mathf.Approximately(collider.contactOffset, 0.01f))
                return false;
            // A new template carries no geometry overrides. The first catalog
            // applies exact defaults with no previous row to recover an edit
            // from. Match only exact native fits on submission and adoption.
            if (template == Cube && component.GetType() == typeof(BoxCollider))
            {
                var box = (BoxCollider)component;
                return box.center.Equals(Vector3.zero) && box.size.Equals(Vector3.one);
            }
            if (template == Sphere && component.GetType() == typeof(SphereCollider))
            {
                var sphere = (SphereCollider)component;
                return sphere.center.Equals(Vector3.zero) && sphere.radius == 0.5f;
            }
            if ((template == Capsule || template == Cylinder) && component.GetType() == typeof(CapsuleCollider))
            {
                var capsule = (CapsuleCollider)component;
                if (capsule.height != 2f || capsule.direction != 1) return false;
                return (capsule.center.Equals(Vector3.zero) && capsule.radius == 0.5f) ||
                    (template == Cylinder && HasFittedCylinderProfile(capsule));
            }
            return false;
        }

        // The built-in Editor Cylinder fit measured on 6000.3.21f1 differs
        // from the catalog's ideal geometry. No tolerance and no mixed fit.
        // The caller also checks exact height, axis, mesh and Collider type.
        internal static bool HasFittedCylinderProfile(Collider collider) =>
            collider is CapsuleCollider capsule &&
            capsule.center.Equals(new Vector3(5.9604645e-8f, 0f, -8.940697e-8f)) &&
            capsule.radius == 0.5000001f;

        internal static bool IsDefaultNativeColliderForTemplate(GameObject target, string template,
            Component candidate, string capturedActiveState = null, TeamForgeHierarchyState capturedSettings = null) =>
            target != null && candidate != null && candidate.gameObject == target &&
            TryIdentifyNativePrimitive(target, out var actual, capturedActiveState, capturedSettings, forNewShare: false) && actual == template &&
            target.GetComponents<Collider>().Length == 1 &&
            target.GetComponent<Collider>() == candidate;

        internal static bool ValidateExisting(string template, GameObject target, out string error)
        {
            error = string.Empty;
            if (!IsTemplate(template) || target == null || PrefabUtility.IsPartOfAnyPrefab(target))
            { error = "The exact non-Prefab shared primitive target is unavailable."; return false; }
            if (!IsSupportedEditor(out error)) return false;
            try
            {
                var filters = target.GetComponents<MeshFilter>();
                var renderers = target.GetComponents<MeshRenderer>();
                var expected = Resources.GetBuiltinResource<Mesh>(MeshResource(template));
                if (expected == null || filters.Length != 1 || renderers.Length != 1 ||
                    filters[0] == null || renderers[0] == null || filters[0].sharedMesh != expected)
                {
                    error = "The shared primitive's built-in Mesh/Renderer differs locally. Preserve or repair that local work before reconnecting.";
                    return false;
                }
                // A local material override remains local. Replays and recovery
                // never replace it or append another MeshFilter/Renderer.
                return true;
            }
            catch (Exception)
            { error = "Built-in primitive reference verification failed."; return false; }
        }
    }
}
