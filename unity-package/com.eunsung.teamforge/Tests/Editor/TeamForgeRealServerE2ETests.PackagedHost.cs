using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // The two-Editor tests run beside the plain Coordinator or, where the Unity
    // workflow says so, beside one as the packaged Host starts it: durable
    // Sessions, Colliders and stock shapes, which need a published Baseline that
    // has the Scene. server/scripts/ci-packaged-host.mjs signs one for each test
    // and speaks for the teammate about all of that (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static bool IsPackagedHost => Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgePackagedHostE2E") >= 0;
        private static int EditorPort => IsPackagedHost ? 5085 : 5080;
        private static int TeammatePort => IsPackagedHost ? 5086 : 5080;

        // This Project as one of the Session's, with the saved Scene in its Baseline.
        private sealed class PackagedProject : IDisposable
        {
            private static readonly string DescriptorPath = Path.GetFullPath(Path.Combine("ProjectSettings", "TeamForgeProject.json"));

            // The descriptor this Project had before, or empty.
            internal string Previous { get; }

            internal string Id { get; } = "ci-packaged-" + Guid.NewGuid().ToString("N").Substring(0, 12);

            internal PackagedProject(string scenePath, string sessionId)
            {
                Assert.That(TeamForgeColliderSyncService.LeaveScene(true, out var error), Is.True, error);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                var request = JsonUtility.ToJson(new Baseline
                {
                    projectId = Id, sessionId = sessionId, sceneId = AssetDatabase.AssetPathToGUID(scenePath), scenePath = scenePath,
                    unityVersion = Application.unityVersion, scene = Convert.ToBase64String(File.ReadAllBytes(scenePath)),
                    meta = Convert.ToBase64String(File.ReadAllBytes(scenePath + ".meta")),
                });
                TeamForgeProjectDescriptor descriptor;
                using (var client = new WebClient { Encoding = new UTF8Encoding(false) })
                    descriptor = JsonUtility.FromJson<TeamForgeProjectDescriptor>(client.UploadString($"http://127.0.0.1:{TeammatePort}/scene", request));
                Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error), Is.True, error);
                Previous = File.Exists(DescriptorPath) ? Convert.ToBase64String(File.ReadAllBytes(DescriptorPath)) : string.Empty;
                // Publishing does not tell the Editor that this file is new. It finds that out.
                File.WriteAllText(DescriptorPath, JsonUtility.ToJson(descriptor), new UTF8Encoding(false));
            }

            internal static void Confirm() =>
                Assert.That(TeamForgeConnectionService.HierarchySiblingRecoveryAvailable && TeamForgeConnectionService.PrimitiveTemplateSyncAvailable, Is.True,
                    "This has to be a Session of the packaged Host.");

            // As in a Session that an earlier version began, which has the
            // Colliders of this Scene apart from the other Components.
            internal static IEnumerator JoinColliders()
            {
                Assert.That(TeamForgeColliderSyncService.SharesWithOtherComponents, Is.True);
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeColliderSyncService.JoinActiveScene(out _), "a join to begin");
                yield return Until(() => TeamForgeColliderSyncService.Ready, "the Scene's Colliders");
                Assert.That(TeamForgeColliderSyncService.SharesWithOtherComponents, Is.False);
            }

            public void Dispose() => Restore(Previous);

            internal static void Restore(string previous)
            {
                TeamForgeColliderSyncService.LeaveScene(true, out _);
                if (previous.Length != 0) File.WriteAllBytes(DescriptorPath, Convert.FromBase64String(previous));
                else File.Delete(DescriptorPath);
                TeamForgeProjectService.ReloadDescriptor();
            }

            [Serializable]
            private sealed class Baseline
            {
                public string projectId, sessionId, sceneId, scenePath, unityVersion, scene, meta;
            }
        }
    }
}
