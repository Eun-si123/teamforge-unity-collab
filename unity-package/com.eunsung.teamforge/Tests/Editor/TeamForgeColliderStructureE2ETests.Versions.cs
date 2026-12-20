using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using UnityEngine.TestRunner;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;
using Hierarchy = EunSung.TeamForge.TeamForgeHierarchySyncService;
using Process = System.Diagnostics.Process;

[assembly: TestRunCallback(typeof(EunSung.TeamForge.Tests.TeamForgeSourceProfileReturn))]

namespace EunSung.TeamForge.Tests
{
    // In batch mode the test runner can exit without EditorApplication.quitting.
    // Only the owned export case arms this callback, after verifying the saved A draft.
    public sealed class TeamForgeSourceProfileReturn : ITestRunCallback
    {
        private static string retained;
        internal static void Retain(TeamForgeConnectionSettings settings) => retained = EditorJsonUtility.ToJson(settings);
        public void RunStarted(ITest testsToRun) => retained = null;
        public void TestStarted(ITest test) { }
        public void TestFinished(ITestResult result) { }
        public void RunFinished(ITestResult testResults)
        {
            if (retained == null) return;
            var profile = retained;
            retained = null;
            EditorJsonUtility.FromJsonOverwrite(profile, Connection.Settings);
            Connection.Settings.SaveSettings();
            Debug.Log("M5 saved the owned source connection profile after the EditMode suite.");
        }
    }

    public sealed partial class TeamForgeColliderStructureE2ETests
    {
        private const string LocalA = "Version A saved locally";
        private const string SharedB = "Version B reviewed name";

        [Serializable]
        private sealed class VersionReceipt
        {
            public string key, sceneHash, operationId, objectId, authorityEpoch, durableSessionId;
            public int editorWrites;
            public long serverRevision;
        }

        // The existing restart and explicit resubmission have already completed.
        // Leave just this new, unsent edit in the disposable source Project.
        private IEnumerator SaveUnsentVersionA(string root, string project, string sceneId, string objectId, FixtureReady ready)
        {
            TeamForgeCloneEditorProbeTests.RequireOwnedExport(project, ready.sourceSha);
            Assert.That(_cleanup.OriginalDescriptor, Is.Null);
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
            CheckSavedAdmission(project, ready, sceneId);
            _cleanup.RetainedRenameKey = draft.Key;
            WriteAtomic(Path.Combine(root, "version-a-local.json"), JsonUtility.ToJson(receipt));
            TestContext.Progress.WriteLine("Version A saved an unsent rename on the signed seed after same-version recovery.");
        }

        [Serializable]
        private sealed class SavedAdmission
        {
            public string sceneId, durableSessionId;
            public TeamForgeComponentSource source;
            public int structureVersion;
        }

        // The editable Scene hash changes with the rename. The original admission
        // must remain bound to the same durable session and signed seed on disk.
        private static void CheckSavedAdmission(string project, FixtureReady ready, string sceneId, bool loaded = true)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var scope = System.Text.Encoding.UTF8.GetBytes(ready.projectId + "\n" + ready.sessionId);
            var file = "ColliderRecovery-" + BitConverter.ToString(sha.ComputeHash(scope)).Replace("-", "") + ".json";
            var path = Path.Combine(project, "Library", "TeamForge", file);
            var status = TeamForgeColliderSyncService.Status;
            Assert.That(File.Exists(path), Is.True, "Missing original Collider checkpoint. " + status);
            var saved = JsonUtility.FromJson<SavedAdmission>(File.ReadAllText(path));
            Assert.That(saved.sceneId, Is.EqualTo(sceneId), "Wrong on-disk admission. " + status);
            Assert.That(saved.durableSessionId, Is.EqualTo(ready.durableSessionId), "Lost durable scope. " + status);
            Assert.That(saved.source.descriptorHash, Is.EqualTo(ready.descriptor.descriptorHash));
            Assert.That(saved.structureVersion, Is.EqualTo(1));
            if (loaded)
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.EqualTo(sceneId),
                    "Admission persisted but missing from the Editor. " + status);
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
            var disk = ReadArchive(project);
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

        private static TeamForgeHierarchyRenameRecoveryStore ReadArchive(string project)
        {
            var disk = new TeamForgeHierarchyRenameRecoveryStore(
                Path.Combine(project, "Library", "TeamForge", "HierarchyRenameRecovery-v1.json"));
            Assert.That(disk.Load(out var error), Is.True, error);
            return disk;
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
            CheckSavedAdmission(source, a, seed.sceneId, loaded: false);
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

            using var peer = new VersionPeer(workspace, clone, "version-b");
            yield return peer.Until(() => File.Exists(Path.Combine(root, "version-b-ready.json")), "Start signed B");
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
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                Hierarchy.SnapshotReady && TeamForgeColliderSyncService.StructureReady && CatalogReady(1), "Join B");
            Assert.That(Connection.DurableSessionId, Is.EqualTo(b.durableSessionId));
            Assert.That(Connection.AuthorityEpoch, Is.EqualTo(b.authorityEpoch));
            Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out var error), Is.True, error);
            Assert.That(pin.DescriptorHash, Is.EqualTo(b.descriptor.descriptorHash));
            Assert.That(TeamForgeColliderSyncService.CatalogRows().Single().objectId, Is.EqualTo(id));
            Selection.activeGameObject = owner;
            yield return peer.Until(OwnsSelectedLock, "Lock B seed");
            Assert.That(owner.name, Is.EqualTo(seed.ownerName));
            Assert.That(peer.Commits, Is.Empty);
            Undo.RecordObject(owner, "Rename version B seed");
            owner.name = SharedB;
            EditorSceneManager.MarkSceneDirty(scene);
            yield return peer.Finish(owner, id, SharedB, b.durableSessionId, b.authorityEpoch);
            Assert.That(Hierarchy.RecoveryRenameRows(), Is.Empty);
            CheckVersionA(source, local, a, seed.sceneId, seed.scenePath);
            Debug.Log("M5 sequential Editors verified one B rename, no A replay and A recovery on disk.");

            T Read<T>(string name) => JsonUtility.FromJson<T>(File.ReadAllText(Path.Combine(root, name)));
        }

        internal static IEnumerator ReturnToVersionA(string workspace, string source, string sourceSha)
        {
            var root = Path.Combine(workspace, "test-results", "component-structure-e2e");
            T Read<T>(string name) => JsonUtility.FromJson<T>(File.ReadAllText(Path.Combine(root, name)));
            var seed = Read<FixtureRequest>("request.json");
            var a = Read<FixtureReady>("ready.json");
            var local = Read<VersionReceipt>("version-a-local.json");
            var b = Read<VersionReceipt>("version-b-result.json");
            Assert.That(a.sourceSha, Is.EqualTo(sourceSha));
            Assert.That(b.objectId, Is.EqualTo(seed.objectId).And.EqualTo(local.objectId));
            Assert.That(b.editorWrites, Is.EqualTo(1));
            Assert.That(seed.scenePath, Does.Match(@"\AAssets/__TeamForgeM2E2E/[0-9a-f]{32}\.unity\z"));
            Assert.That(Connection.Settings.ProjectId, Is.EqualTo(a.projectId));
            Assert.That(Connection.Settings.SessionId, Is.EqualTo(a.sessionId));
            Assert.That(Connection.Settings.ServerAddress, Is.EqualTo(a.serverAddress));
            Assert.That(TeamForgeProjectService.Descriptor?.descriptorHash, Is.EqualTo(a.descriptor.descriptorHash));
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(Connection.ConnectionDesired, Is.False);

            // Cold load from the original Project and Library before starting any server.
            var scene = EditorSceneManager.OpenScene(seed.scenePath, OpenSceneMode.Single);
            yield return null;
            Assert.That(scene.isLoaded && !scene.isDirty, Is.True);
            Assert.That(AssetDatabase.AssetPathToGUID(scene.path), Is.EqualTo(seed.sceneId));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(seed.objectId, out var owner), Is.True);
            Assert.That(owner.scene, Is.EqualTo(scene));
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(owner, out var id), Is.True);
            Assert.That(id, Is.EqualTo(seed.objectId));
            Assert.That(owner.name, Is.EqualTo(LocalA));
            var draft = Hierarchy.RecoveryRenameRows().Single(row => row.Key == local.key);
            Assert.That(draft.desiredName, Is.EqualTo(owner.name));
            Assert.That(draft.needsReview, Is.True);
            Assert.That(draft.operationId, Is.Null.Or.Empty);
            CheckVersionA(source, local, a, seed.sceneId, scene.path);
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(Connection.ConnectionDesired, Is.False);
            WriteAtomic(Path.Combine(root, "return-a-offline.json"), JsonUtility.ToJson(draft));
            Debug.Log("M5 offline reopen passed. Original Scene, GlobalObjectId and unsent review entry survived B.");

            CheckSavedAdmission(source, a, seed.sceneId);
            using var peer = new VersionPeer(workspace, source, "return-a");
            yield return peer.Until(() => File.Exists(Path.Combine(root, "return-a-ready.json")), "Restart original A store");
            var ready = Read<DurableHierarchyResult>("return-a-ready.json");
            Assert.That(ready.sourceSha, Is.EqualTo(sourceSha));
            Assert.That(ready.durableSessionId, Is.EqualTo(local.durableSessionId).And.Not.EqualTo(b.durableSessionId));
            Assert.That(ready.authorityEpoch, Is.Not.EqualTo(local.authorityEpoch));
            Connection.Connect();
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                Hierarchy.SnapshotReady && TeamForgeColliderSyncService.StructureReady &&
                TeamForgeColliderSyncService.IsSceneEditReady(seed.sceneId), "Read original A authority");
            Assert.That(Connection.DurableSessionId, Is.EqualTo(ready.durableSessionId));
            Assert.That(Connection.AuthorityEpoch, Is.EqualTo(ready.authorityEpoch));
            Assert.That(Hierarchy.TryRecoveryRenameShared(draft.Key, out var shared, out var revision), Is.True);
            Assert.That(shared, Is.EqualTo(RecoveredOwnerName));
            Assert.That(revision, Is.EqualTo(ready.hierarchyRevision));
            Assert.That(Hierarchy.SelectRecoveryRenameTarget(draft.Key, out var error), Is.True, error);
            Assert.That(Hierarchy.RestoreSharedRecoveryName(draft.Key, out error), Is.True, error);
            Assert.That(owner.name, Is.EqualTo(shared));
            yield return peer.Until(() => TeamForgeTransformSyncService.TrackedObject == owner, "Select A for review");
            Assert.That(Hierarchy.RequestRecoveryRenameLock(draft.Key, out error), Is.True, error);
            yield return peer.Until(OwnsSelectedLock, "Fresh A lock");
            WriteAtomic(Path.Combine(root, "return-a-review.json"), JsonUtility.ToJson(ready));
            yield return peer.Until(() => File.Exists(Path.Combine(root, "return-a-armed.json")), "No automatic A write");
            Assert.That(peer.Commits, Is.Empty);
            Assert.That(Hierarchy.ResubmitRecoveryRename(draft.Key, revision, out error), Is.True, error);
            yield return peer.Finish(owner, id, LocalA, ready.durableSessionId, ready.authorityEpoch);
            Assert.That(Hierarchy.RecoveryRenameRows().Any(row => row.Key == draft.Key), Is.False);
            Assert.That(ReadArchive(source).TryGet(draft.Key, out _), Is.False);
            var fresh = Read<VersionReceipt>("version-b-after-return.json");
            Assert.That(fresh.durableSessionId, Is.EqualTo(b.durableSessionId));
            Assert.That(fresh.authorityEpoch, Is.Not.EqualTo(b.authorityEpoch));
            Assert.That(fresh.serverRevision, Is.EqualTo(b.serverRevision));
            Debug.Log("M5 explicit review passed. One acknowledged A rename, recovery cleared and fresh B snapshot unchanged.");
        }

        private sealed class VersionPeer : IDisposable
        {
            private readonly Process peer;
            private readonly string prefix;
            internal readonly List<HierarchyAppliedMessage> Commits = new List<HierarchyAppliedMessage>();

            internal VersionPeer(string workspace, string project, string phase)
            {
                prefix = Path.Combine(workspace, "test-results", "component-structure-e2e", phase);
                peer = Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(workspace, "test-results", "host-bridge-node", "node"),
                    WorkingDirectory = project, UseShellExecute = false,
                    Arguments = "\"" + Path.Combine(workspace, "server/scripts/ci-component-structure-peer.mjs") + "\" --" + phase,
                });
                Connection.HierarchyMessageReceived += Observe;
            }

            private void Observe(string type, string json)
            {
                if (type == "hierarchy_applied") Commits.Add(JsonUtility.FromJson<HierarchyAppliedMessage>(json));
            }

            internal IEnumerator Finish(GameObject owner, string id, string expectedName, string session, string epoch)
            {
                yield return Until(() => Commits.Count > 0 && !Hierarchy.HasPendingOperation, "Commit " + expectedName);
                var commit = Commits.Single();
                Assert.That(commit.replayed, Is.False);
                Assert.That(commit.objectId, Is.EqualTo(id));
                Assert.That(commit.changedObjects.Single().name, Is.EqualTo(expectedName));
                Assert.That(owner.name, Is.EqualTo(expectedName));
                Assert.That(commit.operationId, Is.Not.Null.And.Not.Empty);
                Assert.That(EditorSceneManager.SaveScene(owner.scene), Is.True);
                Connection.Disconnect();
                yield return Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect " + expectedName);
                WriteAtomic(prefix + "-disconnected.json", JsonUtility.ToJson(new VersionReceipt { operationId = commit.operationId }));
                yield return Until(() => peer.HasExited, "Drain Editor wire audit");
                Assert.That(peer.ExitCode, Is.Zero);
                var witness = JsonUtility.FromJson<VersionReceipt>(File.ReadAllText(prefix + "-result.json"));
                Assert.That(witness.editorWrites, Is.EqualTo(1));
                Assert.That(witness.operationId, Is.EqualTo(commit.operationId));
                Assert.That(witness.objectId, Is.EqualTo(id));
                Assert.That(witness.durableSessionId, Is.EqualTo(session));
                Assert.That(witness.authorityEpoch, Is.EqualTo(epoch));
                Assert.That(witness.serverRevision, Is.EqualTo(commit.serverRevision));
            }

            public void Dispose()
            {
                Connection.HierarchyMessageReceived -= Observe;
                BeginCleanupDisconnect();
                if (!peer.HasExited) peer.Kill();
                peer.Dispose();
            }

            internal IEnumerator Until(Func<bool> complete, string step)
            {
                var end = EditorApplication.timeSinceStartup + 30;
                while (!complete() && !peer.HasExited && EditorApplication.timeSinceStartup < end) yield return null;
                Assert.That(complete(), Is.True, step + " | " + Connection.LastError + " | " +
                    Hierarchy.Status + " | " + TeamForgeColliderSyncService.Status);
            }
        }
    }
}
