using System;
using System.Collections;
using System.Reflection;
using EunSung.TeamForge.Tests;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace TeamForge.Validation
{
    // Only the disposable validation project depends on URP. Run with an actual
    // renderer and pipeline asset, leaving the other suites on Built-in.
    public sealed class UrpSurfaceTests
    {
        private string _prefix;
        private UniversalRenderPipelineAsset _pipeline;
        private TeamForgeStockSurfaceSession _session;

        [UnitySetUp]
        public IEnumerator ConfigureUniversalRenderer()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgePrimitiveE2E") < 0)
                Assert.Ignore("Use the disposable primitive E2E project.");
            // A previous test can remove a temporary script on disk. Refresh
            // through the test runner before URP imports its resources, so any
            // pending compilation finishes before we own a scene or connection.
            yield return new RecompileScripts(false);
            Assert.That(GraphicsSettings.defaultRenderPipeline, Is.Null);
            Assert.That(QualitySettings.renderPipeline, Is.Null);
            _prefix = "Assets/TeamForgeUrp-" + Guid.NewGuid().ToString("N");
            try
            {
                var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(renderer, _prefix + "-renderer.asset");
                _pipeline = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(_pipeline, _prefix + ".asset");
                GraphicsSettings.defaultRenderPipeline = _pipeline;
                Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(_pipeline));
                // Unity's Graphics Settings UI normally creates the URP global
                // resources. A headless project can start without them.
                if (_pipeline.defaultMaterial == null)
                {
                    var settings = typeof(UniversalRenderPipelineAsset).Assembly.GetType(
                        "UnityEngine.Rendering.Universal.UniversalRenderPipelineGlobalSettings", true);
                    var ensure = settings.GetMethod("Ensure", BindingFlags.Static | BindingFlags.NonPublic |
                        BindingFlags.Public, null, new[] { typeof(bool) }, null);
                    Assert.That(ensure, Is.Not.Null);
                    ensure.Invoke(null, new object[] { true });
                }
                Assert.That(_pipeline.defaultMaterial, Is.Not.Null);
                Assert.That(AssetDatabase.GetAssetPath(_pipeline.defaultMaterial),
                    Is.EqualTo("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat"));
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UniversalRenderPipelineAsset).Assembly);
                Debug.Log($"TeamForge URP {package.version} {package.source} Editor {Application.unityVersion}");
            }
            catch
            {
                RestorePipeline();
                throw;
            }
        }

        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void MenuSurfaceRoundTripsInUniversalRenderer(PrimitiveType shape)
        {
            TeamForgeConfiguredPrimitivePipelineTests.VerifySurfaceRoundTrip(shape, true);
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(_pipeline));
        }

        [UnityTest]
        public IEnumerator MenuSurfacesReachPeerAndMaterializeFromSnapshot()
        {
            _session = new TeamForgeStockSurfaceSession();
            yield return _session.VerifyMenuAndReconstruction();
            Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(_pipeline));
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
