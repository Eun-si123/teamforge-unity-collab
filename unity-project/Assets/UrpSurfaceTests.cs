using System;
using System.Reflection;
using EunSung.TeamForge.Tests;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TeamForge.Validation
{
    // Only the disposable validation project depends on URP. Run with an actual
    // renderer and pipeline asset, leaving the other suites on Built-in.
    public sealed class UrpSurfaceTests
    {
        [TestCase(PrimitiveType.Plane)]
        [TestCase(PrimitiveType.Quad)]
        public void MenuSurfaceRoundTripsInUniversalRenderer(PrimitiveType shape)
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgePrimitiveE2E") < 0)
                Assert.Ignore("Use the disposable primitive E2E project.");
            Assert.That(GraphicsSettings.defaultRenderPipeline, Is.Null);
            Assert.That(QualitySettings.renderPipeline, Is.Null);
            var prefix = "Assets/TeamForgeUrp-" + Guid.NewGuid().ToString("N");
            try
            {
                var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(renderer, prefix + "-renderer.asset");
                var pipeline = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(pipeline, prefix + ".asset");
                GraphicsSettings.defaultRenderPipeline = pipeline;
                Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(pipeline));
                // Unity's Graphics Settings UI normally creates the URP global
                // resources. A headless project can start without them.
                if (pipeline.defaultMaterial == null)
                {
                    var settings = typeof(UniversalRenderPipelineAsset).Assembly.GetType(
                        "UnityEngine.Rendering.Universal.UniversalRenderPipelineGlobalSettings", true);
                    var ensure = settings.GetMethod("Ensure", BindingFlags.Static | BindingFlags.NonPublic |
                        BindingFlags.Public, null, new[] { typeof(bool) }, null);
                    Assert.That(ensure, Is.Not.Null);
                    ensure.Invoke(null, new object[] { true });
                }
                Assert.That(pipeline.defaultMaterial, Is.Not.Null);
                Assert.That(AssetDatabase.GetAssetPath(pipeline.defaultMaterial),
                    Is.EqualTo("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat"));
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UniversalRenderPipelineAsset).Assembly);
                Debug.Log($"TeamForge URP {package.version} Editor {Application.unityVersion} menu {shape}");
                TeamForgeConfiguredPrimitivePipelineTests.VerifySurfaceRoundTrip(shape, false);
                Assert.That(GraphicsSettings.currentRenderPipeline, Is.SameAs(pipeline));
            }
            finally
            {
                GraphicsSettings.defaultRenderPipeline = null;
                AssetDatabase.DeleteAsset(prefix + ".asset");
                AssetDatabase.DeleteAsset(prefix + "-renderer.asset");
            }
        }
    }
}
