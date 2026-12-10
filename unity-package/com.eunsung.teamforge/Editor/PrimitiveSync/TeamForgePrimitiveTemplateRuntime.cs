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
        internal static bool IsTemplate(string value) => value == Cube || value == Sphere;
        internal static bool IsTemplateOrEmpty(string value) => string.IsNullOrEmpty(value) || IsTemplate(value);

        // The normal Unity Editor menu uses the active pipeline's default material.
        // Use only that local asset (including a Quality override), never a
        // remote asset ID, a shader-name guess, or a replacement for a custom material.
        internal static bool SupportsRenderPipeline => TryResolvePipelineDefault(out _);

        private static bool TryResolvePipelineDefault(out Material material)
        {
            material = null;
            try
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                if (pipeline == null) return true; // Keep Built-in engine material.
                material = pipeline.defaultMaterial;
                return material != null && material.shader != null && EditorUtility.IsPersistent(material);
            }
            catch (Exception) { material = null; return false; }
        }

        internal static bool IsSupportedEditor(out string error)
        {
            error = string.Empty;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            { error = "Shared primitives are available in Edit Mode only."; return false; }
            if (!SupportsRenderPipeline)
            { error = "The active render pipeline has no usable local default 3D material for shared Cube/Sphere templates."; return false; }
            return true;
        }

        internal static bool TryCreate(string template, out GameObject target, out string error)
        {
            target = null;
            if (!IsTemplate(template)) { error = "The shared primitive template is unsupported."; return false; }
            if (!IsSupportedEditor(out error)) return false;
            GameObject created = null;
            try
            {
                created = GameObject.CreatePrimitive(template == Cube ? PrimitiveType.Cube : PrimitiveType.Sphere);
                if (!TryResolvePipelineDefault(out var material))
                    throw new InvalidOperationException("The active render pipeline default material is unavailable.");
                // Only initialize this newly materialized remote object. Do not
                // register a local Undo entry or reset materials on replay.
                if (material != null) created.GetComponent<MeshRenderer>().sharedMaterial = material;
                var generated = created.GetComponents<Collider>();
                var expectedCollider = template == Cube ? typeof(BoxCollider) : typeof(SphereCollider);
                if (generated.Length != 1 || generated[0] == null || generated[0].GetType() != expectedCollider)
                    throw new InvalidOperationException("Unexpected built-in Collider topology.");
                // M2's subsequent authoritative catalog owns the Collider. The
                // engine-generated instance has no approved logical identity.
                UnityEngine.Object.DestroyImmediate(generated[0]);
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

        // A native Unity GameObject menu creation may use the authenticated M3
        // template only when its exact engine-owned graph is the default one.
        // Never guess from a name, custom mesh, material, or component subtype.
        internal static bool TryIdentifyNativeDefault(GameObject target, out string template)
        {
            template = string.Empty;
            if (target == null || PrefabUtility.IsPartOfAnyPrefab(target) ||
                target.transform.childCount != 0 || !IsSupportedEditor(out _) ||
                !target.activeSelf || target.isStatic || target.layer != 0 ||
                target.tag != "Untagged")
                return false;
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
            var candidate = colliders[0].GetType() == typeof(BoxCollider) ? Cube :
                colliders[0].GetType() == typeof(SphereCollider) ? Sphere : string.Empty;
            if (string.IsNullOrEmpty(candidate) ||
                !ValidateExisting(candidate, target, out _) ||
                !DefaultNativeCollider(colliders[0], candidate))
                return false;
            // The Unity 6000 default material is an internal built-in asset at
            // Resources/unity_builtin_extra; GetBuiltinResource("Default-Material.mat")
            // returns null on 6000.3.21f1. Reject imported/renamed materials
            // rather than comparing against that unavailable API result.
            var renderer = renderers[0];
            var materials = renderer.sharedMaterials;
            var material = renderer.sharedMaterial;
            if (materials.Length != 1 || material == null || !renderer.enabled ||
                !TryResolvePipelineDefault(out var pipelineDefault))
                return false;
            if (pipelineDefault != null ? material != pipelineDefault :
                material.name != "Default-Material" ||
                AssetDatabase.GetAssetPath(material) != "Resources/unity_builtin_extra")
                return false;
            template = candidate;
            return true;
        }

        private static bool DefaultNativeCollider(Component component, string template)
        {
            if (!(component is Collider collider) || !collider.enabled || collider.isTrigger ||
                collider.sharedMaterial != null ||
                !Mathf.Approximately(collider.contactOffset, 0.01f))
                return false;
            if (template == Cube && component.GetType() == typeof(BoxCollider))
            {
                var box = (BoxCollider)component;
                return box.center == Vector3.zero && box.size == Vector3.one;
            }
            if (template == Sphere && component.GetType() == typeof(SphereCollider))
            {
                var sphere = (SphereCollider)component;
                return sphere.center == Vector3.zero && Mathf.Approximately(sphere.radius, 0.5f);
            }
            return false;
        }

        internal static bool IsDefaultNativeColliderForTemplate(GameObject target, string template, Component candidate) =>
            target != null && candidate != null && candidate.gameObject == target &&
            TryIdentifyNativeDefault(target, out var actual) && actual == template &&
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
                var expected = Resources.GetBuiltinResource<Mesh>(template == Cube ? "Cube.fbx" : "New-Sphere.fbx");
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
