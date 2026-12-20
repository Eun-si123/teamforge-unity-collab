using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;
using Hierarchy = EunSung.TeamForge.TeamForgeHierarchySyncService;
using Process = System.Diagnostics.Process;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeColliderStructureE2ETests
    {
        private const string LocalA = "Version A saved locally";
        private const string SharedB = "Version B reviewed name";

        [Serializable]
        private sealed class VersionReceipt
        {
            public string key, sceneHash, operationId, objectId, authorityEpoch, durableSessionId;
            public int editorWrites;
        }

        // The existing restart and explicit resubmission have already completed.
        // Leave just this new, unsent edit in the disposable source Project.
        private IEnumerator SaveUnsentVersionA(string root, string project, string sceneId, string objectId, FixtureReady ready)
        {
            Assert.That(_durableRestartVerified && _durableHierarchyVerified, Is.True);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var owner), Is.True);
            Assert.That(owner.name, Is.EqualTo(RecoveredOwnerName));
            Assert.That(Hierarchy.HasPendingOperation, Is.False);
            Assert.That(Hierarchy.RecoveryRenameRows().Any(row => row.objectId == objectId), Is.False);
            var epoch = Connection.AuthorityEpoch;

            // Same Editor update. No poll or send can intervene before Disconnect.
            owner.name = LocalA;
            EditorSceneManager.MarkSceneDirty(owner.scene);
            Assert.That(EditorSceneManager.SaveScene(owner.scene), Is.True);
            Connection.Disconnect();
            yield return Wait(() => Connection.State == TeamForgeConnectionState.Disconnected, 15, "Disconnect A");
            var draft = Hierarchy.RecoveryRenameRows().Single(row => row.sceneId == sceneId && row.objectId == objectId);
            var receipt = new VersionReceipt
            {
                key = draft.Key, objectId = objectId, authorityEpoch = epoch, durableSessionId = ready.durableSessionId,
                sceneHash = SceneHash(project, _cleanup.ScenePath),
            };
            CheckVersionA(project, receipt, ready, sceneId, _cleanup.ScenePath);
            _cleanup.RetainedRenameKey = draft.Key;
            WriteAtomic(Path.Combine(root, "version-a-local.json"), JsonUtility.ToJson(receipt));
            TestContext.Progress.WriteLine("Version A saved an unsent rename on the signed seed after same-version recovery.");
        }

        private static string SceneHash(string project, string scenePath)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(Path.Combine(project, scenePath))));
        }

        private static void CheckVersionA(string project, VersionReceipt receipt, FixtureReady ready,
            string sceneId, string scenePath)
        {
            Assert.That(SceneHash(project, scenePath), Is.EqualTo(receipt.sceneHash));
            var disk = new TeamForgeHierarchyRenameRecoveryStore(
                Path.Combine(project, "Library", "TeamForge", "HierarchyRenameRecovery-v1.json"));
            Assert.That(disk.Load(out var error), Is.True, error);
            Assert.That(disk.TryGet(receipt.key, out var row), Is.True, "A must still have its own recovery record.");
            Assert.That(row.sceneId, Is.EqualTo(sceneId));
            Assert.That(row.scenePath, Is.EqualTo(scenePath));
            Assert.That(row.objectId, Is.EqualTo(receipt.objectId));
            Assert.That(row.beforeName, Is.EqualTo(RecoveredOwnerName));
            Assert.That(row.desiredName, Is.EqualTo(LocalA));
            Assert.That(row.needsReview, Is.True);
            Assert.That(row.operationId, Is.Null.Or.Empty, "This was never sent, not an ACK loss.");
            Assert.That(row.authorityEpoch, Is.EqualTo(receipt.authorityEpoch));
            Assert.That(row.scope.durableSessionId, Is.EqualTo(ready.durableSessionId));
            Assert.That(row.scope.projectUuid, Is.EqualTo(ready.descriptor.projectUuid));
            Assert.That(row.scope.baselineRevision, Is.EqualTo(1));
            Assert.That(row.scope.manifestHash, Is.EqualTo(ready.descriptor.manifestHash));
            Assert.That(row.scope.descriptorHash, Is.EqualTo(ready.descriptor.descriptorHash));
        }

        // Entered only after the runner has launched and verified the separate, owned clone.
        internal static IEnumerator VerifyVersionB(string workspace, string clone, string sourceSha)
        {
            var root = Path.Combine(workspace, "test-results", "component-structure-e2e");
            var source = Path.Combine(workspace, "unity-project");
            Assert.That(Directory.GetParent(Application.dataPath).FullName, Is.EqualTo(clone).And.Not.EqualTo(source));
            var seed = Read<FixtureRequest>("request.json");
            var a = Read<FixtureReady>("ready.json");
            var local = Read<VersionReceipt>("version-a-local.json");
            Assert.That(a.sourceSha, Is.EqualTo(sourceSha));
            Assert.That(seed.objectId, Is.EqualTo(local.objectId));
            Assert.That(seed.scenePath, Does.Match(@"\AAssets/__TeamForgeM2E2E/[0-9a-f]{32}\.unity\z"));
            CheckVersionA(source, local, a, seed.sceneId, seed.scenePath);
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(Connection.ConnectionDesired, Is.False);
            Assert.That(Hierarchy.RecoveryRenameRows(), Is.Empty);
            var descriptor = Path.Combine(clone, "ProjectSettings", "TeamForgeProject.json");
            Assert.That(File.Exists(descriptor), Is.False);
            Directory.CreateDirectory(Path.Combine(clone, Folder));
            foreach (var relative in new[] { seed.scenePath, seed.scenePath + ".meta", "Assets/GenerationB.txt" })
                File.Copy(Path.Combine(root, "fixture", "version-b", "source", relative), Path.Combine(clone, relative));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var scene = EditorSceneManager.OpenScene(seed.scenePath, OpenSceneMode.Single);
            var owner = scene.GetRootGameObjects().Single();
            Assert.That(AssetDatabase.AssetPathToGUID(seed.scenePath), Is.EqualTo(seed.sceneId));
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(owner, out var id), Is.True);
            Assert.That(id, Is.EqualTo(seed.objectId));
            Assert.That(owner.name, Is.EqualTo(seed.ownerName));

            using var peer = Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(workspace, "test-results", "host-bridge-node", "node"),
                WorkingDirectory = clone, UseShellExecute = false,
                Arguments = "\"" + Path.Combine(workspace, "server/scripts/ci-component-structure-peer.mjs") + "\" --version-b",
            });
            var commits = new List<HierarchyAppliedMessage>();
            void Observe(string type, string json)
            {
                if (type == "hierarchy_applied") commits.Add(JsonUtility.FromJson<HierarchyAppliedMessage>(json));
            }
            Connection.HierarchyMessageReceived += Observe;
            try
            {
                yield return Until(() => File.Exists(Path.Combine(root, "version-b-ready.json")), "Start signed B");
                var b = Read<FixtureReady>("version-b-ready.json");
                Assert.That(b.sourceSha, Is.EqualTo(sourceSha));
                Assert.That(b.projectId, Is.EqualTo(a.projectId));
                Assert.That(b.sessionId, Is.EqualTo(a.sessionId));
                Assert.That(b.serverAddress, Is.EqualTo(a.serverAddress));
                Assert.That(b.descriptor.projectUuid, Is.EqualTo(a.descriptor.projectUuid));
                Assert.That(b.descriptor.baselineRevision, Is.EqualTo(2));
                Assert.That(b.descriptor.descriptorHash, Is.Not.EqualTo(a.descriptor.descriptorHash));
                Assert.That(b.descriptor.manifestHash, Is.Not.EqualTo(a.descriptor.manifestHash));
                Assert.That(b.durableSessionId, Is.Not.EqualTo(local.durableSessionId));
                Assert.That(b.authorityEpoch, Is.Not.EqualTo(local.authorityEpoch));
                ConfigureFixtureEditor(b, descriptor, Connection.Settings);
                Connection.Connect();
                yield return Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                    Hierarchy.SnapshotReady && TeamForgeColliderSyncService.StructureReady && CatalogReady(1), "Join B");
                Assert.That(Connection.DurableSessionId, Is.EqualTo(b.durableSessionId));
                Assert.That(Connection.AuthorityEpoch, Is.EqualTo(b.authorityEpoch));
                Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out var error), Is.True, error);
                Assert.That(pin.DescriptorHash, Is.EqualTo(b.descriptor.descriptorHash));
                Assert.That(TeamForgeColliderSyncService.CatalogRows().Single().objectId, Is.EqualTo(id));
                Selection.activeGameObject = owner;
                yield return Until(OwnsSelectedLock, "Lock B seed");
                Assert.That(owner.name, Is.EqualTo(seed.ownerName));
                Assert.That(commits, Is.Empty);
                Undo.RecordObject(owner, "Rename version B seed");
                owner.name = SharedB;
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Until(() => commits.Count > 0 && !Hierarchy.HasPendingOperation, "Commit B rename");
                var commit = commits.Single();
                Assert.That(commit.replayed, Is.False);
                Assert.That(commit.objectId, Is.EqualTo(id));
                Assert.That(commit.changedObjects.Single().name, Is.EqualTo(SharedB));
                Assert.That(commit.operationId, Is.Not.Null.And.Not.Empty);
                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                Connection.Disconnect();
                yield return Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect B");
                WriteAtomic(Path.Combine(root, "version-b-disconnected.json"), JsonUtility.ToJson(
                    new VersionReceipt { operationId = commit.operationId }));
                yield return Until(() => peer.HasExited, "Drain B wire audit");
                Assert.That(peer.ExitCode, Is.Zero);
                var witness = Read<VersionReceipt>("version-b-result.json");
                Assert.That(witness.editorWrites, Is.EqualTo(1));
                Assert.That(witness.operationId, Is.EqualTo(commit.operationId));
                Assert.That(witness.objectId, Is.EqualTo(id));
                Assert.That(witness.durableSessionId, Is.EqualTo(b.durableSessionId));
                Assert.That(witness.authorityEpoch, Is.EqualTo(b.authorityEpoch));
                Assert.That(Hierarchy.RecoveryRenameRows(), Is.Empty);
                CheckVersionA(source, local, a, seed.sceneId, seed.scenePath);
                Debug.Log("M5 sequential Editors verified one B rename, no A replay and A recovery on disk.");
            }
            finally
            {
                Connection.HierarchyMessageReceived -= Observe;
                BeginCleanupDisconnect();
                if (!peer.HasExited) peer.Kill();
            }

            T Read<T>(string name) => JsonUtility.FromJson<T>(File.ReadAllText(Path.Combine(root, name)));
            IEnumerator Until(Func<bool> complete, string step)
            {
                var end = EditorApplication.timeSinceStartup + 30;
                while (!complete() && !peer.HasExited && EditorApplication.timeSinceStartup < end) yield return null;
                Assert.That(complete(), Is.True, step + " | " + Connection.LastError + " | " +
                    Hierarchy.Status + " | " + TeamForgeColliderSyncService.Status);
            }
        }
    }
}
