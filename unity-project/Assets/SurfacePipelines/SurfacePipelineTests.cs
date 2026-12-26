using System;
using System.Collections;
using System.Reflection;
using EunSung.TeamForge.Tests;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace TeamForge.Validation
{
    public sealed class UrpSurfaceTests : SurfacePipelineTests
    {
        protected override string Label => "URP";
        protected override string GlobalSettings => "UnityEngine.Rendering.Universal.UniversalRenderPipelineGlobalSettings";

        protected override RenderPipelineAsset CreatePipeline(string prefix)
        {
            var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
            AssetDatabase.CreateAsset(renderer, prefix + "-renderer.asset");
            return UniversalRenderPipelineAsset.Create(renderer);
        }

        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void MenuSurfaceRoundTripsInUniversalRenderer(PrimitiveType shape)
        {
            Assert.That(AssetDatabase.GetAssetPath(Pipeline.defaultMaterial),
                Is.EqualTo("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat"));
            TeamForgeConfiguredPrimitivePipelineTests.VerifySurfaceRoundTrip(shape, true);
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(Pipeline));
        }

        [UnityTest]
        public IEnumerator MenuSurfacesReachPeerAndMaterializeFromSnapshot() => VerifySession(true);

        [UnityTest]
        public IEnumerator OrdinaryComponentMenuSurfacesReachPeerAndMaterializeFromSnapshot() => VerifySession(false);
    }

    public sealed class HdrpSurfaceTests : SurfacePipelineTests
    {
        protected override string Label => "HDRP";
        protected override string GlobalSettings => "UnityEngine.Rendering.HighDefinition.HDRenderPipelineGlobalSettings";
        protected override RenderPipelineAsset CreatePipeline(string prefix) =>
            ScriptableObject.CreateInstance<HDRenderPipelineAsset>();

        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void MenuSurfaceRoundTripsInHighDefinition(PrimitiveType shape)
        {
            Assert.That(AssetDatabase.GetAssetPath(Pipeline.defaultMaterial),
                Is.EqualTo("Packages/com.unity.render-pipelines.high-definition/Runtime/RenderPipelineResources/Material/DefaultHDMaterial.mat"));
            TeamForgeConfiguredPrimitivePipelineTests.VerifySurfaceRoundTrip(shape, true);
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(Pipeline));
        }

        [UnityTest]
        public IEnumerator MenuSurfacesReachPeerAndMaterializeFromSnapshot() => VerifySession(true);

        [UnityTest]
        public IEnumerator OrdinaryComponentMenuSurfacesReachPeerAndMaterializeFromSnapshot() => VerifySession(false);
    }

    // These assets belong only to the disposable Editor project. Each test
    // starts and finishes on Built-in, including setup and session failures.
    public abstract class SurfacePipelineTests
    {
        protected abstract string Label { get; }
        protected abstract string GlobalSettings { get; }
        protected abstract RenderPipelineAsset CreatePipeline(string prefix);
        protected RenderPipelineAsset Pipeline { get; private set; }
        private string _prefix;
        private TeamForgeStockSurfaceSession _session;

        [UnitySetUp]
        public IEnumerator ConfigurePipeline()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgePrimitiveE2E") < 0)
                Assert.Ignore("Use the disposable primitive E2E project.");
            // A previous test can remove a temporary script on disk. Refresh
            // through the test runner before the pipeline imports its resources, so any
            // pending compilation finishes before we own a scene or connection.
            yield return new RecompileScripts(false);
            Assert.That(GraphicsSettings.defaultRenderPipeline, Is.Null);
            Assert.That(QualitySettings.renderPipeline, Is.Null);
            _prefix = "Assets/TeamForgeSurface-" + Guid.NewGuid().ToString("N");
            try
            {
                Pipeline = CreatePipeline(_prefix);
                AssetDatabase.CreateAsset(Pipeline, _prefix + ".asset");
                GraphicsSettings.defaultRenderPipeline = Pipeline;
                Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(Pipeline));
                // Unity's Graphics Settings UI normally creates the pipeline global
                // resources. A headless project can start without them.
                if (Pipeline.defaultMaterial == null)
                {
                    var settings = Pipeline.GetType().Assembly.GetType(GlobalSettings, true);
                    var ensure = settings.GetMethod("Ensure", BindingFlags.Static | BindingFlags.NonPublic |
                        BindingFlags.Public, null, new[] { typeof(bool) }, null);
                    Assert.That(ensure, Is.Not.Null);
                    ensure.Invoke(null, new object[] { true });
                }
                Assert.That(Pipeline.defaultMaterial, Is.Not.Null);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(Pipeline.GetType().Assembly);
                Debug.Log($"TeamForge {Label} {package.version} {package.source} Editor {Application.unityVersion} " +
                    $"device={SystemInfo.graphicsDeviceType} default={AssetDatabase.GetAssetPath(Pipeline.defaultMaterial)}");
            }
            catch
            {
                RestorePipeline();
                throw;
            }
        }

        protected IEnumerator VerifySession(bool legacy)
        {
            _session = new TeamForgeStockSurfaceSession();
            yield return _session.VerifyMenuAndReconstruction(legacy);
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(Pipeline));
        }

        [UnityTearDown]
        public IEnumerator Restore()
        {
            try
            {
                if (_session != null) yield return _session.Restore();
            }
            finally
            {
                _session = null;
                RestorePipeline();
            }
        }

        private void RestorePipeline()
        {
            if (_prefix == null) return;
            GraphicsSettings.defaultRenderPipeline = null;
            AssetDatabase.DeleteAsset(_prefix + ".asset");
            AssetDatabase.DeleteAsset(_prefix + "-renderer.asset");
            _prefix = null;
        }
    }
}
