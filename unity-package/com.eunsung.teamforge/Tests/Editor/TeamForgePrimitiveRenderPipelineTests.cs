using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // Separate from the synthetic SRP fixture: never switch the active pipeline
    // or assign a material to the native object. The Unity Editor menu uses
    // ObjectFactory, while the receiving Editor uses GameObject.CreatePrimitive.
    public sealed class TeamForgeConfiguredPrimitivePipelineTests
    {
        [TestCase("Built-in")]
        [TestCase("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset")]
        [TestCase("UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset")]
        public void EditorFactoryAndLocalReconstructionAgreeInConfiguredPipeline(string expectedPipeline)
        {
            var arguments = System.Environment.GetCommandLineArgs();
            if (!Application.isBatchMode ||
                (System.Array.IndexOf(arguments, "-teamforgeConfiguredPipelineVerification") < 0 &&
                 System.Array.IndexOf(arguments, "-teamforgeCiE2E") < 0 &&
                 System.Array.IndexOf(arguments, "-teamforgeCiLockContentionE2E") < 0))
                Assert.Ignore("Opt in only in a disposable batch-mode Project; the Editor factory can affect its Scene and Undo history.");
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var actual = pipeline == null ? "Built-in" : pipeline.GetType().FullName;
            if (actual != expectedPipeline)
                Assert.Ignore("This Project uses " + actual + "; the requested pipeline was not exercised.");
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve any active collaboration connection.");

            var scene = SceneManager.GetActiveScene();
            Assert.That(scene.IsValid() && scene.isLoaded, Is.True, "Fixture setup: the disposable Project needs a loaded active Scene.");
            var previousSelection = Selection.objects;
            try
            {
                foreach (var shape in new[] { PrimitiveType.Cube, PrimitiveType.Sphere, PrimitiveType.Capsule, PrimitiveType.Cylinder })
                {
                    GameObject native = null;
                    GameObject remote = null;
                    try
                    {
                        native = ObjectFactory.CreatePrimitive(shape);
                        Assert.That(native.scene, Is.EqualTo(scene), "Fixture setup: use the disposable Project’s active Scene.");
                        var source = native.GetComponent<MeshRenderer>();
                        Assert.That(source.sharedMaterial, Is.Not.Null, shape.ToString());
                        if (pipeline != null)
                            Assert.That(source.sharedMaterial, Is.SameAs(pipeline.defaultMaterial), shape.ToString());
                        if (shape == PrimitiveType.Cylinder)
                        {
                            // Preserve Unity's actual menu fit, not rounded Vector3.ToString() output.
                            var fit = native.GetComponent<CapsuleCollider>();
                            Assert.That(fit, Is.Not.Null);
                            var center = fit.center;
                            string Bits(float value) => System.BitConverter.ToUInt32(System.BitConverter.GetBytes(value), 0).ToString("X8");
                            Debug.Log($"TeamForge Cylinder ObjectFactory centerBits={Bits(center.x)},{Bits(center.y)},{Bits(center.z)} " +
                                $"radiusBits={Bits(fit.radius)} heightBits={Bits(fit.height)} direction={fit.direction}");
                        }
                        Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(native, out var template),
                            Is.True, shape.ToString());
                        Assert.That(TeamForgePrimitiveTemplateRuntime.DisplayName(template), Is.EqualTo(shape.ToString()));
                        Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                            native, template, native.GetComponent<Collider>()), Is.True, shape.ToString());
                        if (shape == PrimitiveType.Cylinder)
                            VerifyCylinderFitIsNotATolerance(native, template);
                        Assert.That(TeamForgePrimitiveTemplateRuntime.TryCreate(template, out remote, out var error),
                            Is.True, error);
                        Assert.That(remote.scene, Is.EqualTo(scene), "Keep reconstruction inside the disposable Project’s active Scene.");
                        var replica = remote.GetComponent<MeshRenderer>();
                        Assert.That(replica.sharedMaterial, Is.SameAs(source.sharedMaterial), shape.ToString());
                        Assert.That(replica.renderingLayerMask, Is.EqualTo(source.renderingLayerMask), shape.ToString());
                        Assert.That(remote.GetComponent<MeshFilter>().sharedMesh,
                            Is.SameAs(native.GetComponent<MeshFilter>().sharedMesh), shape.ToString());
                        Assert.That(remote.GetComponents<Collider>(), Is.Empty, "Collider ownership stays with the catalog.");
                    }
                    finally
                    {
                        if (remote != null) Object.DestroyImmediate(remote);
                        if (native != null) Object.DestroyImmediate(native);
                    }
                }
            }
            finally
            {
                Selection.objects = previousSelection;
            }
        }

        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void NativeSurfaceDefaultsSurviveSceneRoundTripWithoutTemplateAdmission(PrimitiveType shape) =>
            VerifySurfaceRoundTrip(shape, GraphicsSettings.currentRenderPipeline == null || TeamForgeStockSurface.SupportsPipeline);

        // The test project can exercise this same contract with a real pipeline
        // without adding a render-pipeline dependency to the TeamForge package.
        public static void VerifySurfaceRoundTrip(PrimitiveType shape, bool expectAdmission, uint? expectedMask = 1u)
        {
            var args = System.Environment.GetCommandLineArgs();
            if (!Application.isBatchMode ||
                (System.Array.IndexOf(args, "-teamforgeCiE2E") < 0 &&
                 System.Array.IndexOf(args, "-teamforgeCiLockContentionE2E") < 0))
                Assert.Ignore("Use a disposable batch-mode Project for native Scene serialization evidence.");
            if (TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve any active or pending collaboration connection.");

            // These flags opt in to the same disposable project contract as the baseline path tests.
            var previousSelection = Selection.objects;
            var scenePath = "Assets/TeamForgeNativeSurface-" + System.Guid.NewGuid().ToString("N") + ".unity";
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var factoryPrimitive = ObjectFactory.CreatePrimitive(shape);
                var factoryDefaults = Observe(factoryPrimitive, "ObjectFactory");
                Object.DestroyImmediate(factoryPrimitive);

                Selection.activeObject = null;
                Assert.That(EditorApplication.ExecuteMenuItem("GameObject/3D Object/" + shape), Is.True,
                    "Invoke the ordinary Unity Editor command, not a TeamForge menu.");
                var native = Selection.activeGameObject;
                Assert.That(native, Is.Not.Null, "The Unity menu must select the primitive it created.");
                Assert.That(native.scene, Is.EqualTo(scene));
                Assert.That(scene.GetRootGameObjects(), Is.EqualTo(new[] { native }));
                var editorDefaults = Observe(native, "Unity menu");
                Assert.That(editorDefaults, Is.EqualTo(factoryDefaults),
                    "The menu path must preserve the same render and collision defaults as ObjectFactory.");
                var expectedMesh = native.GetComponent<MeshFilter>().sharedMesh;
                Assert.That(ReferencesSameMesh(native, expectedMesh), Is.True);
                AssertStockPolicy(native);
                CheckIdentityControls(native, expectedMesh);
                CheckProjectOverrides(native);
                if (expectAdmission)
                {
                    var collider = native.GetComponent<MeshCollider>();
                    var renderer = native.GetComponent<MeshRenderer>();
                    var cooking = collider.cookingOptions;
                    collider.cookingOptions = MeshColliderCookingOptions.CookForFasterSimulation;
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(native, out _), Is.False,
                        "Nondefault cooking is not part of the shared stock shape.");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(native, out _), Is.False);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(
                        shape == PrimitiveType.Plane ? TeamForgeStockSurface.Plane : TeamForgeStockSurface.Quad,
                        native, out _), Is.False);
                    Assert.That(collider.cookingOptions, Is.EqualTo(MeshColliderCookingOptions.CookForFasterSimulation));
                    collider.cookingOptions = cooking;
                    var block = new MaterialPropertyBlock();
                    block.SetColor("_Color", Color.magenta);
                    renderer.SetPropertyBlock(block);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(native, out _), Is.False,
                        "Instance-specific render values cannot be recreated from the stock mesh.");
                    renderer.SetPropertyBlock(null);
                    renderer.allowOcclusionWhenDynamic = false;
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(native, out _), Is.False);
                    renderer.allowOcclusionWhenDynamic = true;
                    var parent = new GameObject("Stock surface parent") { layer = 2 };
                    try
                    {
                        GameObjectUtility.SetParentAndAlign(native, parent);
                        Assert.That(native.layer, Is.EqualTo(parent.layer));
                        AssertStockPolicy(native);
                        native.layer = 0;
                        Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(native, out _), Is.False,
                            "A non-inherited layer override is not carried by this stock predicate.");
                    }
                    finally
                    {
                        native.transform.SetParent(null, false);
                        native.layer = 0;
                        Object.DestroyImmediate(parent);
                    }
                    AssertStockPolicy(native);
                }

                GameObject reconstructed;
                if (expectAdmission)
                {
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(native, out var template), Is.True);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryCreate(template, out reconstructed, out var error), Is.True, error);
                    Assert.That(reconstructed.GetComponents<Collider>(), Has.Length.EqualTo(1));
                    Assert.That(reconstructed.GetComponent<MeshRenderer>().sharedMaterial,
                        Is.SameAs(native.GetComponent<MeshRenderer>().sharedMaterial));
                }
                else reconstructed = GameObject.CreatePrimitive(shape);
                try
                {
                    Assert.That(Observe(reconstructed, "CreatePrimitive"), Is.EqualTo(editorDefaults));
                    Assert.That(ReferencesSameMesh(reconstructed, expectedMesh), Is.True);
                    AssertStockPolicy(reconstructed);
                }
                finally { Object.DestroyImmediate(reconstructed); }

                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                var roots = scene.GetRootGameObjects();
                Assert.That(roots, Has.Length.EqualTo(1));
                Assert.That(ReferencesSameMesh(roots[0], expectedMesh), Is.True,
                    "Saved built-in geometry must resolve to the same managed Unity asset.");
                Assert.That(Observe(roots[0], "SavedAndReopened"), Is.EqualTo(editorDefaults),
                    "Compare actual per-version defaults; do not assume Editor and runtime factories agree.");
                AssertStockPolicy(roots[0]);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(scenePath);
                Selection.objects = previousSelection;
            }

            void AssertStockPolicy(GameObject target)
            {
                var eligible = TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(target, out var recognized);
                var collider = target.GetComponent<MeshCollider>();
                var renderer = target.GetComponent<MeshRenderer>();
                Assert.That(eligible, Is.EqualTo(expectAdmission),
                    $"Stock candidate {shape}: contact offset={collider.contactOffset:R}, " +
                    $"cooking={collider.cookingOptions}, mask={renderer.renderingLayerMask}, " +
                    $"sortLayer={renderer.sortingLayerID}, shadows={renderer.shadowCastingMode}");
                if (eligible) Assert.That(recognized, Is.EqualTo(shape));
            }

            bool ReferencesSameMesh(GameObject target, Mesh expected) =>
                expected != null && target.GetComponent<MeshFilter>().sharedMesh == expected &&
                target.GetComponent<MeshCollider>().sharedMesh == expected;

            void CheckIdentityControls(GameObject target, Mesh expected)
            {
                var filter = target.GetComponent<MeshFilter>();
                var collider = target.GetComponent<MeshCollider>();
                Assert.That(TeamForgePrimitiveTemplateRuntime.BuiltInMeshTemplate(expected),
                    Is.EqualTo(shape == PrimitiveType.Plane ? TeamForgeStockSurface.Plane : TeamForgeStockSurface.Quad));
                var clone = Object.Instantiate(expected);
                Assert.That(TeamForgePrimitiveTemplateRuntime.BuiltInMeshTemplate(clone), Is.Null);
                var different = GameObject.CreatePrimitive(shape == PrimitiveType.Plane ? PrimitiveType.Quad : PrimitiveType.Plane);
                try
                {
                    clone.name = expected.name;
                    filter.sharedMesh = clone;
                    collider.sharedMesh = clone;
                    Assert.That(clone.vertexCount, Is.EqualTo(expected.vertexCount));
                    Assert.That(ReferencesSameMesh(target, expected), Is.False,
                        "Matching display names, vertex counts and linked meshes must not prove identity.");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(target, out _), Is.False);
                    filter.sharedMesh = expected;
                    collider.sharedMesh = different.GetComponent<MeshFilter>().sharedMesh;
                    Assert.That(ReferencesSameMesh(target, expected), Is.False,
                        "Using the opposite stock surface as a Collider must not prove identity.");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyStockSurface(target, out _), Is.False);
                }
                finally
                {
                    filter.sharedMesh = expected;
                    collider.sharedMesh = expected;
                    Object.DestroyImmediate(different);
                    Object.DestroyImmediate(clone);
                }
                Assert.That(ReferencesSameMesh(target, expected), Is.True);
            }

            void CheckProjectOverrides(GameObject target)
            {
                var renderer = target.GetComponent<MeshRenderer>();
                var filter = target.GetComponent<MeshFilter>();
                var collider = target.GetComponent<MeshCollider>();
                var mesh = filter.sharedMesh;
                var material = renderer.sharedMaterial;
                var mask = renderer.renderingLayerMask;
                var lighting = renderer.lightProbeUsage;
                var reflections = renderer.reflectionProbeUsage;
                var volume = renderer.lightProbeProxyVolumeOverride;
                var prefix = System.IO.Path.ChangeExtension(scenePath, null);
                var customMaterial = new Material(material);
                var customMesh = Object.Instantiate(mesh);
                try
                {
                    AssetDatabase.CreateAsset(customMaterial, prefix + ".mat");
                    AssetDatabase.CreateAsset(customMesh, prefix + ".asset");
                    customMaterial.name = material.name;
                    customMesh.name = mesh.name;
                    Assert.That(AssetDatabase.Contains(customMaterial) && AssetDatabase.Contains(customMesh), Is.True);
                    renderer.sharedMaterial = customMaterial;
                    RejectOverride("Project material");
                    renderer.sharedMaterial = material;
                    filter.sharedMesh = collider.sharedMesh = customMesh;
                    RejectOverride("Project mesh on both render and physics components");
                    filter.sharedMesh = collider.sharedMesh = mesh;
                    renderer.renderingLayerMask = mask ^ 2u;
                    RejectOverride("Rendering layer override");
                    renderer.renderingLayerMask = mask;
                    renderer.lightProbeUsage = LightProbeUsage.Off;
                    RejectOverride("Light probes disabled");
                    renderer.lightProbeUsage = lighting;
                    renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
                    RejectOverride("Reflection probes disabled");
                    renderer.reflectionProbeUsage = reflections;
                    renderer.lightProbeProxyVolumeOverride = target;
                    RejectOverride("Local proxy volume reference");
                }
                finally
                {
                    renderer.lightProbeProxyVolumeOverride = volume;
                    renderer.reflectionProbeUsage = reflections;
                    renderer.lightProbeUsage = lighting;
                    renderer.renderingLayerMask = mask;
                    renderer.sharedMaterial = material;
                    filter.sharedMesh = collider.sharedMesh = mesh;
                    AssetDatabase.DeleteAsset(prefix + ".mat");
                    AssetDatabase.DeleteAsset(prefix + ".asset");
                }
                AssertStockPolicy(target);

                void RejectOverride(string kind)
                {
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(target, out _), Is.False, kind);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(
                        shape == PrimitiveType.Plane ? TeamForgeStockSurface.Plane : TeamForgeStockSurface.Quad,
                        target, out _), Is.False, kind);
                }
            }

            string Observe(GameObject target, string stage)
            {
                var mesh = target.GetComponent<MeshFilter>().sharedMesh;
                var material = target.GetComponent<MeshRenderer>().sharedMaterial;
                var colliders = target.GetComponents<Collider>();
                Assert.That(mesh, Is.Not.Null);
                Assert.That(material, Is.Not.Null);
                Assert.That(mesh.vertexCount, Is.GreaterThan(0));
                var mask = target.GetComponent<MeshRenderer>().renderingLayerMask;
                Debug.Log($"TeamForge {shape} {stage} materialPath={AssetDatabase.GetAssetPath(material)} " +
                    $"renderingLayerMask={mask} pipelineDefault={TeamForgePrimitiveTemplateRuntime.IsPipelineDefaultMaterial(material)}");
                if (expectedMask.HasValue) Assert.That(mask, Is.EqualTo(expectedMask.Value));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material,
                    out string materialGuid, out long materialId), Is.True);
                var renderer = target.GetComponent<MeshRenderer>();
                Debug.Log($"TeamForge {shape} {stage} material={materialGuid}/{materialId} " +
                    $"probes={renderer.lightProbeUsage}/{renderer.reflectionProbeUsage} " +
                    $"components={target.GetComponents<Component>().Length}");
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsPipelineDefaultMaterial(material), Is.True, stage);
                var geometry = string.Join(";", System.Array.ConvertAll(colliders, collider =>
                {
                    var result = $"{collider.GetType().FullName}:enabled={collider.enabled}:trigger={collider.isTrigger}";
                    if (collider is MeshCollider surface)
                        result += $":mesh={surface.sharedMesh?.name}:matchesRenderMesh={surface.sharedMesh == mesh}" +
                                  $":convex={surface.convex}:cooking={surface.cookingOptions}";
                    return result;
                }));
                var evidence = $"name={target.name};mesh={mesh.name};vertices={mesh.vertexCount};" +
                               $"material={material.name};shader={material.shader?.name};" +
                               $"materialId={materialGuid}/{materialId};mask={mask};" +
                               $"colliders={colliders.Length}[{geometry}]";
                Debug.Log($"TeamForge {shape} {stage} pipeline={GraphicsSettings.currentRenderPipeline?.GetType().FullName ?? "Built-in"} {evidence}");
                bool hasAssetId = AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh,
                    out string assetGuid, out long meshFileId);
                Debug.Log($"TeamForge {shape} {stage} mesh asset path={AssetDatabase.GetAssetPath(mesh)};" +
                          $"hasAssetId={hasAssetId};guid={assetGuid};localFileId={meshFileId}");
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(target, out var template), Is.EqualTo(expectAdmission));
                if (expectAdmission)
                {
                    Assert.That(TeamForgeStockSurface.Shape(template), Is.EqualTo(shape));
                    Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, target, out var error), Is.True, error);
                }
                else Assert.That(template, Is.Empty);
                return evidence;
            }
        }

        private static void VerifyCylinderFitIsNotATolerance(GameObject native, string template)
        {
            var fit = native.GetComponent<CapsuleCollider>();
            var factoryCenter = new Vector3(5.9604645e-8f, 0f, -8.940697e-8f);
            const float factoryRadius = 0.5000001f;
            var originalCenter = fit.center;
            var originalRadius = fit.radius;
            void Check(Vector3 center, float radius, bool expected)
            {
                fit.center = center;
                fit.radius = radius;
                Assert.That(fit.center.Equals(center) && fit.radius == radius, Is.True,
                    "The intended geometry must actually reach the native Collider.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(native, out _), Is.EqualTo(expected));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(native, template, fit),
                    Is.EqualTo(expected));
                Assert.That(fit.center.Equals(center) && fit.radius == radius, Is.True,
                    "Detection must not mutate the native fit.");
            }
            // These controls are still valid if one supported Editor has an
            // ideal menu fit. The original real menu result was tested above.
            Check(factoryCenter, factoryRadius, true);
            Check(new Vector3(0f, factoryCenter.y, factoryCenter.z), factoryRadius, false);
            Check(new Vector3(factoryCenter.x, factoryCenter.y, 0f), factoryRadius, false);
            Check(new Vector3(factoryCenter.x, 0.000004f, factoryCenter.z), factoryRadius, false);
            Check(Vector3.zero, factoryRadius, false);
            Check(factoryCenter, 0.5f, false);
            Check(Vector3.zero, 0.5f, true);
            Check(originalCenter, originalRadius, true);
        }
    }

    // A third-party SRP can supply the material for Unity's native menu
    // without implementing the stock surface contract.
    public sealed class TeamForgePrimitiveRenderPipelineTests
    {
        private sealed class MaterialOnlyPipeline : RenderPipeline
        {
            protected override void Render(ScriptableRenderContext context, Camera[] cameras) { }
        }

        private sealed class MaterialOnlyPipelineAsset : RenderPipelineAsset
        {
            internal Material Material;
            public override Material defaultMaterial => Material;
            protected override RenderPipeline CreatePipeline() => new MaterialOnlyPipeline();
        }

        private MaterialOnlyPipelineAsset _asset;
        private Material _pipelineMaterial;
        private bool _switched;

        [SetUp]
        public void SetUp()
        {
            if (GraphicsSettings.defaultRenderPipeline != null || QualitySettings.renderPipeline != null)
                Assert.Ignore("These cases need a Built-in test Project. The configured pipeline was preserved.");
            var probe = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                _pipelineMaterial = new Material(probe.GetComponent<MeshRenderer>().sharedMaterial)
                { name = "TeamForge Test Pipeline Default" };
            }
            finally { Object.DestroyImmediate(probe); }
            _asset = ScriptableObject.CreateInstance<MaterialOnlyPipelineAsset>();
            _asset.Material = _pipelineMaterial;
        }

        [TearDown]
        public void TearDown()
        {
            if (_switched) GraphicsSettings.defaultRenderPipeline = null;
            _switched = false;
            if (_asset != null) Object.DestroyImmediate(_asset);
            if (_pipelineMaterial != null) Object.DestroyImmediate(_pipelineMaterial);
        }

        private void UsePipeline()
        {
            GraphicsSettings.defaultRenderPipeline = _asset;
            _switched = true;
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(_asset));
        }

        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void ArbitrarySrpWithADefaultMaterialCannotOfferStockSurfaces(PrimitiveType shape)
        {
            UsePipeline();
            Assert.That(TeamForgeStockSurface.SupportsPipeline, Is.False);
            var template = shape == PrimitiveType.Plane ? TeamForgeStockSurface.Plane : TeamForgeStockSurface.Quad;
            Assert.That(TeamForgePrimitiveTemplateRuntime.TryCreate(template, out var copy, out _), Is.False);
            Assert.That(copy, Is.Null);
            var target = GameObject.CreatePrimitive(shape);
            try
            {
                target.GetComponent<MeshRenderer>().sharedMaterial = _pipelineMaterial;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(target, out _), Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, target, out _), Is.False);
            }
            finally { Object.DestroyImmediate(target); }
        }

        [Test]
        public void ScriptablePipelineDefaultMaterialIdentifiesAndMaterializesNativePrimitives()
        {
            UsePipeline();
            Assert.That(TeamForgePrimitiveTemplateRuntime.SupportsRenderPipeline, Is.True);
            Assert.That(TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out var error), Is.True, error);

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            GameObject remote = null;
            Material copy = null;
            try
            {
                // The native menu result in this pipeline.
                var renderer = cube.GetComponent<MeshRenderer>();
                renderer.sharedMaterial = _pipelineMaterial;
                sphere.GetComponent<MeshRenderer>().sharedMaterial = _pipelineMaterial;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out var template), Is.True);
                Assert.That(template, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(sphere, out template), Is.True);
                Assert.That(template, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Sphere));

                copy = new Material(_pipelineMaterial) { name = _pipelineMaterial.name };
                renderer.sharedMaterial = copy;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.False,
                    "A same-named copy is the user's own material, not the pipeline default.");
                renderer.sharedMaterial = null;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.False);

                Assert.That(TeamForgePrimitiveTemplateRuntime.TryCreate(
                    TeamForgePrimitiveTemplateRuntime.Sphere, out remote, out error), Is.True, error);
                Assert.That(remote.GetComponent<MeshRenderer>().sharedMaterial, Is.SameAs(_pipelineMaterial),
                    "A remote copy must look like the local native menu result in this pipeline.");
                Assert.That(remote.GetComponents<Collider>(), Is.Empty,
                    "The authoritative Collider catalog, not the engine, owns the remote Collider.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(
                    TeamForgePrimitiveTemplateRuntime.Sphere, remote, out error), Is.True, error);
            }
            finally
            {
                Object.DestroyImmediate(cube);
                Object.DestroyImmediate(sphere);
                if (remote != null) Object.DestroyImmediate(remote);
                if (copy != null) Object.DestroyImmediate(copy);
            }
        }

        [Test]
        public void PipelineWithoutDefaultMaterialOmitsSharedPrimitivesInsteadOfFailingToConnect()
        {
            _asset.Material = null;
            UsePipeline();
            Assert.That(TeamForgePrimitiveTemplateRuntime.SupportsRenderPipeline, Is.False);
            Assert.That(TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out var error), Is.False);
            Assert.That(error, Does.Contain("default 3D material"));
            TeamForgeConnectionService.ResolveComponentOffers(out _, out _, out var primitive);
            Assert.That(primitive, Is.False, "Hello must omit the capability rather than offer one it cannot honor.");
            Assert.That(TeamForgePrimitiveTemplateRuntime.TryCreate(
                TeamForgePrimitiveTemplateRuntime.Cube, out var target, out _), Is.False);
            Assert.That(target, Is.Null);
        }

        [TestCase(PrimitiveType.Cube, false)]
        [TestCase(PrimitiveType.Sphere, false)]
        [TestCase(PrimitiveType.Cube, true)]
        [TestCase(PrimitiveType.Sphere, true)]
        public void NativeDuplicatePreservesRendererShadowsUntilDefaultsAreRestored(PrimitiveType shape, bool scriptable)
        {
            if (scriptable) UsePipeline();
            var source = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                var renderer = source.GetComponent<MeshRenderer>();
                if (scriptable) renderer.sharedMaterial = _pipelineMaterial;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                Assert.That(renderer.shadowCastingMode, Is.EqualTo(ShadowCastingMode.On));
                Assert.That(renderer.receiveShadows, Is.True);
                var originalCollider = source.GetComponent<Collider>();

                foreach (var mode in new[] { ShadowCastingMode.Off, ShadowCastingMode.TwoSided,
                    ShadowCastingMode.ShadowsOnly, ShadowCastingMode.On })
                {
                    renderer.shadowCastingMode = mode;
                    renderer.receiveShadows = mode != ShadowCastingMode.On;
                    copy = Object.Instantiate(source);
                    var local = copy.GetComponent<MeshRenderer>();
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                    Assert.That(rejected, Is.Empty);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(source, template,
                        originalCollider), Is.True, "A local shadow change after submission cannot strand the original Collider.");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, source, out var error), Is.True, error);
                    Assert.That(local.shadowCastingMode, Is.EqualTo(mode));
                    Assert.That(local.receiveShadows, Is.EqualTo(renderer.receiveShadows));

                    local.shadowCastingMode = ShadowCastingMode.On;
                    local.receiveShadows = true;
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                    Assert.That(restored, Is.EqualTo(template));
                    Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(copy, template,
                        originalCollider), Is.False, "The original Collider does not belong to its duplicate.");
                    Object.DestroyImmediate(copy);
                    copy = null;
                }
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void RectTransformCannotBeSharedThroughThePrimitiveFallback()
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var layout = new GameObject("UI cube", typeof(RectTransform));
            try
            {
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out var template), Is.True);
                layout.AddComponent<MeshFilter>().sharedMesh = cube.GetComponent<MeshFilter>().sharedMesh;
                layout.AddComponent<MeshRenderer>().sharedMaterial = cube.GetComponent<MeshRenderer>().sharedMaterial;
                var collider = layout.AddComponent<BoxCollider>();
                var rect = (RectTransform)layout.transform;
                rect.sizeDelta = new Vector2(120, 80);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    layout, template, collider), Is.True, "All other template checks must pass for this control.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(layout, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(layout.GetComponent<BoxCollider>(), Is.SameAs(collider));
                Assert.That(rect.sizeDelta, Is.EqualTo(new Vector2(120, 80)));
            }
            finally
            {
                Object.DestroyImmediate(layout);
                Object.DestroyImmediate(cube);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public void NativeDuplicateKeepsProbeAnchorLocalUntilRestored(PrimitiveType shape)
        {
            var source = GameObject.CreatePrimitive(shape);
            var anchor = new GameObject("Lighting Anchor");
            GameObject copy = null;
            try
            {
                var original = source.GetComponent<Collider>();
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                var renderer = source.GetComponent<MeshRenderer>();
                renderer.probeAnchor = anchor.transform;
                copy = Object.Instantiate(source);
                var local = copy.GetComponent<MeshRenderer>();
                Assert.That(local.probeAnchor, Is.SameAs(anchor.transform));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(local.probeAnchor, Is.SameAs(anchor.transform));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    source, template, original), Is.True, "A local lighting edit must not strand a pending Collider.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, original), Is.False, "A duplicate must not adopt another object's Collider.");

                local.probeAnchor = null;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                Assert.That(restored, Is.EqualTo(template));
                Assert.That(renderer.probeAnchor, Is.SameAs(anchor.transform));
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(anchor);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public void NativeDuplicateKeepsVertexStreamsLocalUntilRestored(PrimitiveType shape)
        {
            var source = GameObject.CreatePrimitive(shape);
            var stream = new Mesh();
            GameObject copy = null;
            try
            {
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                var original = source.GetComponent<Collider>();
                var mesh = source.GetComponent<MeshFilter>().sharedMesh;
                var positions = new Vector3[mesh.vertexCount];
                positions[0] = new Vector3(3, 2, 1);
                stream.vertices = positions;
                source.GetComponent<MeshRenderer>().additionalVertexStreams = stream;
                copy = Object.Instantiate(source);
                var local = copy.GetComponent<MeshRenderer>();
                Assert.That(copy.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(mesh));
                Assert.That(local.additionalVertexStreams, Is.SameAs(stream));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(local.additionalVertexStreams, Is.SameAs(stream));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    source, template, original), Is.True, "A local vertex edit must not strand a pending Collider.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, copy, out var error), Is.True, error);

                local.additionalVertexStreams = null;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                Assert.That(restored, Is.EqualTo(template));
                Assert.That(source.GetComponent<MeshRenderer>().additionalVertexStreams, Is.SameAs(stream));
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(stream);
            }
        }

        [TestCase(PrimitiveType.Cube, -9)]
        [TestCase(PrimitiveType.Sphere, 12)]
        [TestCase(PrimitiveType.Capsule, 4)]
        [TestCase(PrimitiveType.Cylinder, -3)]
        public void NativeDuplicateDoesNotAdvertiseUnsharedSortingOrder(PrimitiveType shape, int order)
        {
            var source = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                var renderer = source.GetComponent<MeshRenderer>();
                Assert.That(renderer.sortingOrder, Is.Zero);
                renderer.sortingOrder = order;
                copy = Object.Instantiate(source);
                var local = copy.GetComponent<MeshRenderer>();
                Assert.That(local.sortingOrder, Is.EqualTo(order));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(local.sortingOrder, Is.EqualTo(order));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    source, template, source.GetComponent<Collider>()), Is.True);
                local.sortingOrder = 0;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                Assert.That(restored, Is.EqualTo(template));
                Assert.That(renderer.sortingOrder, Is.EqualTo(order));
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public void NativeDuplicateKeepsDynamicOcclusionOverrideLocalUntilRestored(PrimitiveType shape)
        {
            var source = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                var renderer = source.GetComponent<MeshRenderer>();
                Assert.That(renderer.allowOcclusionWhenDynamic, Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                renderer.allowOcclusionWhenDynamic = false;
                copy = Object.Instantiate(source);
                var copyRenderer = copy.GetComponent<MeshRenderer>();
                Assert.That(copyRenderer.allowOcclusionWhenDynamic, Is.False, "Unity Duplicate is expected to keep this setting.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    source, template, source.GetComponent<Collider>()), Is.True,
                    "An override after submission must not block adoption on receipt.");
                copyRenderer.allowOcclusionWhenDynamic = true;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                Assert.That(restored, Is.EqualTo(template));
                Assert.That(renderer.allowOcclusionWhenDynamic, Is.False);
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        public void NativeDuplicateKeepsColliderLayerOverridesLocalUntilRestored(PrimitiveType shape)
        {
            var source = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                var original = source.GetComponent<Collider>();
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                foreach (var setting in new[] { "include", "exclude", "priority" })
                {
                    original.includeLayers = setting == "include" ? 1 << 8 : 0;
                    original.excludeLayers = setting == "exclude" ? 1 << 9 : 0;
                    original.layerOverridePriority = setting == "priority" ? 7 : 0;
                    copy = Object.Instantiate(source);
                    var local = copy.GetComponent<Collider>();
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False, setting);
                    Assert.That(rejected, Is.Empty);
                    Assert.That(local.includeLayers.value, Is.EqualTo(original.includeLayers.value));
                    Assert.That(local.excludeLayers.value, Is.EqualTo(original.excludeLayers.value));
                    Assert.That(local.layerOverridePriority, Is.EqualTo(original.layerOverridePriority));
                    Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                        source, template, original), Is.True, "A pending share must still adopt its original Collider.");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, source, out var error), Is.True, error);
                    local.includeLayers = 0;
                    local.excludeLayers = 0;
                    local.layerOverridePriority = 0;
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                    Assert.That(restored, Is.EqualTo(template));
                    Object.DestroyImmediate(copy);
                    copy = null;
                }
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        public void NativeDuplicateKeepsProvidesContactsLocalUntilRestored(PrimitiveType shape)
        {
            var source = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                var original = source.GetComponent<Collider>();
                Assert.That(original.providesContacts, Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(source, out var template), Is.True);
                original.providesContacts = true;
                copy = Object.Instantiate(source);
                var duplicate = copy.GetComponent<Collider>();
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var rejected), Is.False);
                Assert.That(rejected, Is.Empty);
                Assert.That(duplicate.providesContacts, Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    source, template, original), Is.True, "Pending receipt must still adopt its original Collider.");
                Assert.That(original.providesContacts, Is.True);
                duplicate.providesContacts = false;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var restored), Is.True);
                Assert.That(restored, Is.EqualTo(template));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, original), Is.False, "A different owner's Collider must never match.");
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public void InactiveCopyRequiresExactCheckboxFromCaptureThroughAdoption(PrimitiveType shape)
        {
            var original = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                original.SetActive(false);
                copy = Object.Instantiate(original);
                var collider = copy.GetComponent<Collider>();
                var captured = TeamForgeHierarchyState.ActiveStateOf(copy);
                Assert.That(captured, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out _), Is.False,
                    "An Editor without the negotiated checkbox must not create a visible copy.");
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out var template, captured), Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, collider, captured), Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, original.GetComponent<Collider>(), captured), Is.False);
                collider.isTrigger = true;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out _, captured), Is.False);
                collider.isTrigger = false;
                copy.SetActive(true);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out _, captured), Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, collider, captured), Is.False, "A later local toggle must invalidate pending adoption.");
                Assert.That(copy.activeSelf, Is.True);
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(original);
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public void NativeCopiesRequireExactNegotiatedGameObjectSettings(PrimitiveType shape)
        {
            var original = GameObject.CreatePrimitive(shape);
            GameObject copy = null;
            try
            {
                original.tag = "Player";
                original.layer = 2;
                GameObjectUtility.SetStaticEditorFlags(original, StaticEditorFlags.BatchingStatic);
                copy = Object.Instantiate(original);
                var settings = new TeamForgeHierarchyState();
                settings.CaptureObjectSettings(copy);
                var collider = copy.GetComponent<Collider>();
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out _), Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out var template, capturedSettings: settings), Is.True);
                bool CanAdopt() => TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, template, collider, capturedSettings: settings);
                Assert.That(CanAdopt(), Is.True);
                copy.layer = 0;
                Assert.That(CanAdopt(), Is.False);
                copy.layer = 2;
                copy.tag = "Untagged";
                Assert.That(CanAdopt(), Is.False);
                copy.tag = "Player";
                GameObjectUtility.SetStaticEditorFlags(copy, StaticEditorFlags.OccluderStatic);
                Assert.That(CanAdopt(), Is.False);
                GameObjectUtility.SetStaticEditorFlags(copy, StaticEditorFlags.BatchingStatic);
                Assert.That(CanAdopt(), Is.True);
                collider.includeLayers = 1 << 8;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out _, capturedSettings: settings), Is.False, "A Collider override is not a GameObject layer.");
            }
            finally
            {
                if (copy != null) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(original);
            }
        }

        [TestCase("Untagged", true)]
        [TestCase("Respawn", true)]
        [TestCase("Finish", true)]
        [TestCase("EditorOnly", true)]
        [TestCase("MainCamera", true)]
        [TestCase("Player", true)]
        [TestCase("GameController", true)]
        [TestCase("Enemy", false)]
        [TestCase("player", false)]
        public void NativeCopyOnlyExpandsToBuiltInTags(string tag, bool supported)
        {
            Assert.That(TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(tag, 2), Is.EqualTo(supported));
        }

        [TestCase(0, true)]
        [TestCase(1, true)]
        [TestCase(2, true)]
        [TestCase(3, false)]
        [TestCase(4, true)]
        [TestCase(5, true)]
        [TestCase(6, false)]
        [TestCase(7, false)]
        [TestCase(9, false)]
        [TestCase(31, false)]
        public void NativeCopyDoesNotGuessProjectLayerMeaning(int layer, bool supported)
        {
            var parent = new GameObject("Layered parent") { layer = layer };
            var source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                GameObjectUtility.SetParentAndAlign(source, parent);
                var copy = Object.Instantiate(source, parent.transform);
                var captured = new TeamForgeHierarchyState();
                captured.CaptureObjectSettings(copy);
                Assert.That(copy.layer, Is.EqualTo(layer));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(copy, out _), Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out _, capturedSettings: captured), Is.True);
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, TeamForgePrimitiveTemplateRuntime.Cube, copy.GetComponent<Collider>(),
                    capturedSettings: captured), Is.True);
                copy.tag = "Player";
                captured.CaptureObjectSettings(copy);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out _, capturedSettings: captured), Is.EqualTo(supported));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, TeamForgePrimitiveTemplateRuntime.Cube, copy.GetComponent<Collider>(),
                    capturedSettings: captured), Is.EqualTo(supported));
                copy.tag = "Untagged";
                GameObjectUtility.SetStaticEditorFlags(copy, StaticEditorFlags.BatchingStatic);
                captured.CaptureObjectSettings(copy);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out _, capturedSettings: captured), Is.EqualTo(supported));
                GameObjectUtility.SetStaticEditorFlags(copy, 0);
                parent.layer = 0;
                captured.CaptureObjectSettings(copy);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                    copy, out _, capturedSettings: captured), Is.EqualTo(supported));
                Assert.That(TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                    copy, TeamForgePrimitiveTemplateRuntime.Cube, copy.GetComponent<Collider>(),
                    capturedSettings: captured), Is.EqualTo(supported));
            }
            finally
            {
                Object.DestroyImmediate(parent);
                if (source != null) Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void NativeCubeUnderAParentUsesTheParentsLayerAsUnityCreationDoes()
        {
            const int water = 4;
            var parent = new GameObject("TeamForge layered parent") { layer = water };
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                // What Unity's Hierarchy right-click > 3D Object does with the clicked parent.
                UnityEditor.GameObjectUtility.SetParentAndAlign(cube, parent);
                Assert.That(cube.layer, Is.EqualTo(water));
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out var template), Is.True,
                    "A child that took its parent's layer is still Unity's unmodified Cube.");
                Assert.That(template, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                cube.layer = 0;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.False,
                    "A layer changed away from Unity's creation default stays local.");
                cube.transform.SetParent(null, false);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.True);
                cube.layer = water;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.CreationLayer(parent.transform), Is.EqualTo(water));
                Assert.That(TeamForgePrimitiveTemplateRuntime.CreationLayer(null), Is.Zero);
            }
            finally
            {
                Object.DestroyImmediate(cube);
                Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void BuiltInPipelineStillRequiresTheEngineDefaultMaterial()
        {
            Assert.That(TeamForgePrimitiveTemplateRuntime.SupportsRenderPipeline, Is.True);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.True);
                cube.GetComponent<MeshRenderer>().sharedMaterial = _pipelineMaterial;
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out _), Is.False,
                    "Without a scriptable pipeline, only the engine's own default material is native.");
            }
            finally { Object.DestroyImmediate(cube); }
        }
    }
}
