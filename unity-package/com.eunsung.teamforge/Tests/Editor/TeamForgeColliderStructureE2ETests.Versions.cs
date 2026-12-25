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
        private const string Profile = "UserSettings/TeamForgeSettings.asset";
        private const string LocalA = "Version A saved locally";
        private const string FollowUpA = "Version A reviewed after return";
        private const string SharedB = "Version B reviewed name";

        [Serializable]
        private sealed class VersionReceipt
        {
            public string key, sceneHash, profileHash, operationId, objectId, authorityEpoch, durableSessionId;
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
                sceneHash = FileHash(project, _cleanup.ScenePath),
            };
            CheckVersionA(project, receipt, ready, sceneId, _cleanup.ScenePath);
            CheckSavedAdmission(project, ready, sceneId);
            // Other source-suite tests use the default connection profile. Keep
            // A's actual saved settings private in this disposable Project until
            // the suite exits. Scene and Library files remain in their own slots.
            receipt.profileHash = FileHash(project, Profile);
            File.Copy(Path.Combine(project, Profile), Path.Combine(project, Profile + ".version-a"));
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

        private static string FileHash(string project, string relativePath)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(Path.Combine(project, relativePath))))
                .Replace("-", string.Empty).ToLowerInvariant();
        }

        [Test]
        public void VersionReceiptFileHashUsesCanonicalSha256AndDetectsChangedBytes()
        {
            // The signed Scene descriptor is lowercase hex, not BitConverter's
            // hyphenated display format. Pin an independent known byte vector.
            var root = Path.Combine(Path.GetTempPath(), "TeamForgeVersionHash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                const string name = "fixture.bytes";
                const string expected = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
                File.WriteAllBytes(Path.Combine(root, name), new byte[] { 0x61, 0x62, 0x63 });
                Assert.That(FileHash(root, name), Is.EqualTo(expected));
                File.WriteAllBytes(Path.Combine(root, name), new byte[] { 0x61, 0x62, 0x64 });
                Assert.That(FileHash(root, name), Is.Not.EqualTo(expected));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static void CheckVersionA(string project, VersionReceipt receipt, FixtureReady ready,
            string sceneId, string scenePath)
        {
            Assert.That(FileHash(project, scenePath), Is.EqualTo(receipt.sceneHash));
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
            CheckSavedAdmission(source, a, seed.sceneId, loaded: false);
            Assert.That(Hierarchy.RecoveryRenameRows(), Is.Empty);
            // The runner owns this peer. Do not prepare Scene, modify settings,
            // set environment variables, or invoke the handoff consumer here.
            using var peer = new VersionPeer(workspace, clone, "version-b", external: true);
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
            Assert.That(Application.unityVersion, Is.EqualTo(b.descriptor.unityVersion));
            var bytes = File.ReadAllBytes(Path.Combine(root, "fixture", "version-b", "guest.json"));
            Assert.That(TeamForgeBaselineFingerprint.HashBytes(bytes), Is.EqualTo(b.guestSha256));
            Assert.That(TeamForgeGuestHandoff.TryParseConsumedHandoff(bytes, out var guest, out var parseError),
                Is.True, parseError);
            Assert.That(guest.activeProjectPath, Is.EqualTo(clone));
            // The normal startup handoff must have validated and opened the
            // signed Scene and joined the server before this test may do anything.
            // EditMode Test Runner starts its cases in a new empty Scene; its
            // normal Scene isolation may close the already-admitted Scene.
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                TeamForgeVerifiedGuestReconnect.Matches(guest) &&
                TeamForgeDiagnostics.Snapshot().Contains("Guest Ready at verified Baseline revision 2;"),
                "Cold Editor accepts signed B at process startup");
            RequireControlsConsumed();
            Assert.That(Connection.DurableSessionId, Is.EqualTo(b.durableSessionId));
            Assert.That(Connection.AuthorityEpoch, Is.EqualTo(b.authorityEpoch));
            var startupConnection = Connection.ConnectionId;
            Assert.That(startupConnection, Is.Not.Null.And.Not.Empty);
            if (SceneManager.GetActiveScene().path != seed.scenePath)
            {
                Assert.That(TeamForgeColliderSyncService.Status,
                    Does.Contain("Shared Collider Scene closed"), "Only restore an already admitted, clean Scene isolated by the runner.");
                var blank = SceneManager.GetActiveScene();
                Assert.That(SceneManager.sceneCount, Is.EqualTo(1));
                Assert.That(blank.IsValid() && blank.isLoaded && !blank.isDirty && string.IsNullOrEmpty(blank.path) &&
                    !EditorSceneManager.IsPreviewScene(blank), Is.True,
                    "Do not replace an existing, preview, or modified Scene.");
                // The framework may use its default Camera/Light template,
                // rather than a literally empty Scene, during EditMode tests.
                Assert.That(TeamForgeJoinCode.TryParse(guest.sessionJoinCode, out var join, out var joinError), Is.True, joinError);
                Assert.That(join.sceneBaseline, Is.Not.Null);
                Assert.That(join.sceneBaseline.scenePath, Is.EqualTo(seed.scenePath));
                Assert.That(join.sceneBaseline.sceneGuid, Is.EqualTo(seed.sceneId));
                Assert.That(AssetDatabase.AssetPathToGUID(seed.scenePath), Is.EqualTo(seed.sceneId));
                Assert.That(FileHash(clone, seed.scenePath), Is.EqualTo(join.sceneBaseline.sha256));
                // Ordinary Scene reopen: no handoff re-read, no settings write,
                // no fresh Connect. Require the same live authority to refresh.
                EditorSceneManager.OpenScene(seed.scenePath, OpenSceneMode.Single);
                TestContext.Progress.WriteLine("Cold B: reopened the admitted signed Scene after EditMode isolation.");
            }
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                Connection.ConnectionId == startupConnection && Hierarchy.SnapshotReady &&
                TeamForgeColliderSyncService.StructureReady && CatalogReady(1), "Cold B Scene ready after runner isolation");
            RequireControlsConsumed();
            Assert.That(TeamForgeVerifiedGuestReconnect.Matches(guest), Is.True);
            var settings = Connection.Settings;
            Assert.That(settings.UserId, Does.Match(@"\A[0-9a-f]{32}\z"));
            Assert.That(settings.ServerAddress, Is.EqualTo(b.serverAddress));
            Assert.That(settings.ProjectId, Is.EqualTo(b.projectId));
            Assert.That(settings.SessionId, Is.EqualTo(b.sessionId));
            var scene = SceneManager.GetActiveScene();
            Assert.That(scene.path, Is.EqualTo(seed.scenePath));
            var owner = scene.GetRootGameObjects().Single();
            Assert.That(AssetDatabase.AssetPathToGUID(seed.scenePath), Is.EqualTo(seed.sceneId));
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(owner, out var id), Is.True);
            Assert.That(id, Is.EqualTo(seed.objectId));
            Assert.That(owner.name, Is.EqualTo(seed.ownerName));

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
            yield return peer.Acknowledge(owner, id, SharedB, b.durableSessionId, b.authorityEpoch);
            yield return peer.Finish();
            Assert.That(Hierarchy.RecoveryRenameRows(), Is.Empty);
            CheckVersionA(source, local, a, seed.sceneId, seed.scenePath);
            // The source Editor has exited. Select its saved profile for the
            // cold launch, keeping the suite defaults and all recovery data.
            Assert.That(FileHash(source, Profile + ".version-a"), Is.EqualTo(local.profileHash));
            var profile = Path.Combine(source, Profile);
            Assert.That(File.Exists(profile + ".suite"), Is.False);
            File.Replace(profile + ".version-a", profile, profile + ".suite");
            Assert.That(FileHash(source, Profile), Is.EqualTo(local.profileHash));
            Debug.Log("M5 sequential Editors verified one B rename, no A replay and A recovery on disk.");

            T Read<T>(string name) => JsonUtility.FromJson<T>(File.ReadAllText(Path.Combine(root, name)));
        }

        private static void RequireControlsConsumed()
        {
            foreach (var key in new[] { TeamForgeGuestHandoff.PathEnvironmentVariable,
                TeamForgeGuestHandoff.HashEnvironmentVariable, TeamForgeGuestHandoff.AuthenticationEnvironmentVariable })
                Assert.That(Environment.GetEnvironmentVariable(key), Is.Null.Or.Empty, key);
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
            // The runner supplied fresh controls at process start targeting this
            // exact path with B's signed identity, while its real descriptor is A.
            const string mismatch = "[guest_handoff_mismatch]. The opened Unity Project or Unity Editor version does not match the exact verified Active Baseline.";
            var deadline = EditorApplication.timeSinceStartup + 30;
            while (!TeamForgeDiagnostics.Snapshot().Contains(mismatch) && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.That(TeamForgeDiagnostics.Snapshot(), Does.Contain(mismatch));
            RequireControlsConsumed();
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
            yield return peer.JoinA(seed.sceneId, ready.durableSessionId, ready.authorityEpoch);
            yield return ReviewRename(peer, owner, draft.Key, RecoveredOwnerName, ready.hierarchyRevision);
            WriteAtomic(Path.Combine(root, "return-a-review.json"), JsonUtility.ToJson(ready));
            yield return peer.Until(() => File.Exists(Path.Combine(root, "return-a-armed.json")), "No automatic A write");
            Assert.That(peer.Commits, Is.Empty);
            Assert.That(Hierarchy.ResubmitRecoveryRename(draft.Key, ready.hierarchyRevision, out var error), Is.True, error);
            yield return peer.Acknowledge(owner, id, LocalA, ready.durableSessionId, ready.authorityEpoch);
            Assert.That(Hierarchy.RecoveryRenameRows().Any(row => row.Key == draft.Key), Is.False);
            Assert.That(ReadArchive(source).TryGet(draft.Key, out _), Is.False);
            Debug.Log("M5 explicit review passed. One acknowledged A rename and recovery cleared.");

            // Keep the original success path intact. Save a distinct follow-up
            // on the very same seed and test both sides of the commit boundary.
            var acknowledged = peer.Commits.Single();
            Selection.activeObject = null;
            Connection.Connect();
            yield return peer.JoinA(seed.sceneId, ready.durableSessionId, ready.authorityEpoch);
            Assert.That(owner.name, Is.EqualTo(LocalA));
            owner.name = FollowUpA;
            EditorSceneManager.MarkSceneDirty(scene);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            Connection.Disconnect();
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Save follow-up");
            var followUp = Hierarchy.RecoveryRenameRows().Single(row => row.Key == draft.Key);
            Assert.That(followUp.operationId, Is.Null.Or.Empty);
            Assert.That(followUp.needsReview, Is.True);
            Assert.That(followUp.desiredName, Is.EqualTo(FollowUpA));
            WriteAtomic(Path.Combine(root, "return-a-draft.json"), JsonUtility.ToJson(followUp));
            yield return peer.Until(() => File.Exists(Path.Combine(root, "return-a-uncommitted-armed.json")), "Arm control");
            // Opened again from disk, as after an Editor restart. Without that
            // the name would be shared like any other after a short drop.
            scene = EditorSceneManager.OpenScene(scene.path, OpenSceneMode.Single);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out owner), Is.True);
            Assert.That(owner.name, Is.EqualTo(FollowUpA));
            Connection.Connect();
            yield return peer.JoinA(seed.sceneId, ready.durableSessionId, ready.authorityEpoch);
            foreach (bool commit in new[] { false, true })
                yield return InterruptRename(peer, root, source, owner, followUp, acknowledged, commit);
            yield return peer.Finish();
            var fresh = Read<VersionReceipt>("version-b-after-return.json");
            Assert.That(fresh.durableSessionId, Is.EqualTo(b.durableSessionId));
            Assert.That(fresh.authorityEpoch, Is.Not.EqualTo(b.authorityEpoch));
            Assert.That(fresh.serverRevision, Is.EqualTo(b.serverRevision));
            Debug.Log("M5 lost rename receipt reconciled from A. Fresh B snapshot unchanged.");
        }

        private static IEnumerator ReviewRename(VersionPeer peer, GameObject owner, string key, string name, long expected)
        {
            Assert.That(Hierarchy.TryRecoveryRenameShared(key, out var shared, out var revision), Is.True);
            Assert.That(shared, Is.EqualTo(name));
            Assert.That(revision, Is.EqualTo(expected));
            Assert.That(Hierarchy.SelectRecoveryRenameTarget(key, out var error), Is.True, error);
            Assert.That(Hierarchy.RestoreSharedRecoveryName(key, out error), Is.True, error);
            Assert.That(owner.name, Is.EqualTo(shared));
            yield return peer.Until(() => TeamForgeTransformSyncService.TrackedObject == owner, "Select A for review");
            Assert.That(Hierarchy.RequestRecoveryRenameLock(key, out error), Is.True, error);
            yield return peer.Until(OwnsSelectedLock, "Fresh A lock");
        }

        [Serializable]
        private sealed class InterruptedRename
        {
            public string operationId, requestId, kind, restoredEpoch, durableSessionId, authorityEpoch, name;
            public long beforeRevision, serverRevision, hierarchyRevision, expectedHierarchyRevision;
            public int withheld;
        }

        private static IEnumerator InterruptRename(VersionPeer peer, string root, string project, GameObject owner,
            TeamForgeHierarchyRenameRecoveryRow draft, HierarchyAppliedMessage acknowledged, bool commit)
        {
            var prefix = Path.Combine(root, commit ? "return-a-lost-" : "return-a-uncommitted-");
            bool Exists(string step) => File.Exists(prefix + step + ".json");
            void Record(string step, string json = "{}") => WriteAtomic(prefix + step + ".json", json);
            InterruptedRename Read(string step) =>
                JsonUtility.FromJson<InterruptedRename>(File.ReadAllText(prefix + step + ".json"));
            var epoch = Connection.AuthorityEpoch;
            var revision = acknowledged.changedObjects.Single().hierarchyRevision;
            yield return peer.Until(() => Exists("armed"), "Arm reviewed rename fault");
            yield return ReviewRename(peer, owner, draft.Key, LocalA, revision);
            var previous = Hierarchy.RecoveryRenameRows().Single(row => row.Key == draft.Key).operationId;
            Assert.That(Hierarchy.ResubmitRecoveryRename(draft.Key, revision, out var error), Is.True, error);
            var submitted = Hierarchy.RecoveryRenameRows().Single(row => row.Key == draft.Key);
            Assert.That(submitted.operationId, Is.Not.Null.And.Not.Empty.And.Not.EqualTo(previous));
            void CheckPending()
            {
                Assert.That(ReadArchive(project).TryGet(draft.Key, out var saved), Is.True);
                Assert.That(saved.operationId, Is.EqualTo(submitted.operationId));
                Assert.That(saved.authorityEpoch, Is.EqualTo(epoch));
                Assert.That(saved.reviewedCommitRevision, Is.EqualTo(acknowledged.serverRevision + 1));
                Assert.That(saved.scope.durableSessionId, Is.EqualTo(draft.scope.durableSessionId));
                Assert.That(saved.createdRevision, Is.EqualTo(draft.createdRevision));
                Assert.That(saved.needsReview, Is.True);
                Assert.That(saved.beforeName, Is.EqualTo(LocalA));
                Assert.That(saved.desiredName, Is.EqualTo(FollowUpA));
                Assert.That(Hierarchy.RecoveryRenameRows().Single(row => row.Key == draft.Key).operationId,
                    Is.EqualTo(saved.operationId));
                Assert.That(peer.Commits.Single(), Is.SameAs(acknowledged), "No receipt may reach this Editor.");
            }
            CheckPending();
            Record("submitted", JsonUtility.ToJson(submitted));
            yield return peer.Until(() => Exists("cut"), "Observe interrupted reviewed send");
            var cut = Read("cut");
            Assert.That(cut.operationId, Is.EqualTo(submitted.operationId));
            Assert.That(cut.requestId, Is.Not.Null.And.Not.Empty);
            Assert.That(cut.kind, Is.EqualTo("rename_object"));
            Assert.That(cut.beforeRevision, Is.EqualTo(acknowledged.serverRevision));
            Assert.That(cut.expectedHierarchyRevision, Is.EqualTo(revision));
            Assert.That(cut.authorityEpoch, Is.EqualTo(epoch));
            Assert.That(cut.withheld, Is.EqualTo(commit ? 1 : 0));
            Assert.That(Hierarchy.IsOperationPendingFor(draft.sceneId, draft.objectId), Is.True);
            Assert.That(owner.name, Is.EqualTo(LocalA));
            CheckPending();
            Connection.Disconnect();
            yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect before ACK");
            CheckPending();
            Record("offline", JsonUtility.ToJson(Hierarchy.RecoveryRenameRows().Single(row => row.Key == draft.Key)));

            yield return peer.Until(() => Exists("restart"), "Reopen A database");
            var restored = Read("restart");
            Assert.That(restored.durableSessionId, Is.EqualTo(draft.scope.durableSessionId));
            Assert.That(restored.restoredEpoch, Is.Not.EqualTo(epoch));
            Assert.That(restored.serverRevision, Is.EqualTo(cut.beforeRevision + (commit ? 1 : 0)));
            Assert.That(restored.name, Is.EqualTo(commit ? FollowUpA : LocalA));
            var snapshots = peer.Snapshots.Count;
            Connection.Connect();
            Record("connecting");
            yield return peer.Until(() => Exists("gated") && Connection.State == TeamForgeConnectionState.Connected,
                "Hold A snapshot after Hello");
            Assert.That(peer.Snapshots.Count, Is.EqualTo(snapshots));
            Assert.That(Hierarchy.SnapshotReady, Is.False);
            CheckPending();
            Record("release");
            yield return peer.JoinA(draft.sceneId, restored.durableSessionId, restored.restoredEpoch);
            var snapshot = peer.Snapshots.Skip(snapshots).Single();
            Assert.That(snapshot.serverRevision, Is.EqualTo(restored.serverRevision));
            var row = snapshot.objects.Single(item => item.sceneId == draft.sceneId && item.objectId == draft.objectId);
            Assert.That(row.createdRevision, Is.EqualTo(draft.createdRevision));
            Assert.That(row.hierarchyRevision, Is.EqualTo(restored.hierarchyRevision));
            Assert.That(row.name, Is.EqualTo(restored.name));
            Assert.That(owner.name, Is.EqualTo(row.name));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(draft.objectId, out var target) && target == owner, Is.True);
            Assert.That(Hierarchy.HasPendingOperation, Is.False);
            if (commit)
            {
                Assert.That(Hierarchy.RecoveryRenameRows().Any(item => item.Key == draft.Key), Is.False);
                Assert.That(ReadArchive(project).TryGet(draft.Key, out _), Is.False);
                Assert.That(EditorSceneManager.SaveScene(owner.scene), Is.True);
                Connection.Disconnect();
                yield return peer.Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Drain recovered A");
                Assert.That(ReadArchive(project).TryGet(draft.Key, out _), Is.False);
            }
            else CheckPending();
            Assert.That(peer.Commits.Count, Is.EqualTo(1));
            Record("checked", JsonUtility.ToJson(restored));
            Debug.Log(commit ? "M5 matching A snapshot cleared the unacknowledged rename." :
                "M5 unchanged A snapshot retained the uncommitted rename for explicit review.");
        }

        private sealed class VersionPeer : IDisposable
        {
            private readonly Process peer;
            private readonly string prefix;
            internal readonly List<HierarchySnapshotMessage> Snapshots = new List<HierarchySnapshotMessage>();
            internal readonly List<HierarchyAppliedMessage> Commits = new List<HierarchyAppliedMessage>();

            internal VersionPeer(string workspace, string project, string phase, bool external = false)
            {
                prefix = Path.Combine(workspace, "test-results", "component-structure-e2e", phase);
                if (!external) peer = Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(workspace, "test-results", "host-bridge-node", "node"),
                    WorkingDirectory = project, UseShellExecute = false,
                    Arguments = "\"" + Path.Combine(workspace, "server/scripts/ci-component-structure-peer.mjs") + "\" --" + phase,
                });
                Connection.HierarchyMessageReceived += Observe;
            }

            private void Observe(string type, string json)
            {
                if (type == "hierarchy_snapshot") Snapshots.Add(JsonUtility.FromJson<HierarchySnapshotMessage>(json));
                if (type == "hierarchy_applied") Commits.Add(JsonUtility.FromJson<HierarchyAppliedMessage>(json));
            }

            internal IEnumerator JoinA(string sceneId, string session, string epoch)
            {
                yield return Until(() => Connection.State == TeamForgeConnectionState.Connected &&
                    Hierarchy.SnapshotReady && TeamForgeColliderSyncService.StructureReady &&
                    TeamForgeColliderSyncService.IsSceneEditReady(sceneId), "Read original A authority");
                Assert.That(Connection.DurableSessionId, Is.EqualTo(session));
                Assert.That(Connection.AuthorityEpoch, Is.EqualTo(epoch));
            }

            internal IEnumerator Acknowledge(GameObject owner, string id, string expectedName, string session, string epoch)
            {
                yield return Until(() => Commits.Count > 0 && !Hierarchy.HasPendingOperation, "Commit " + expectedName);
                var commit = Commits.Single();
                Assert.That(commit.replayed, Is.False);
                Assert.That(commit.objectId, Is.EqualTo(id));
                Assert.That(commit.userId, Is.EqualTo(Connection.Settings.UserId));
                Assert.That(commit.changedObjects.Single().name, Is.EqualTo(expectedName));
                Assert.That(owner.name, Is.EqualTo(expectedName));
                Assert.That(commit.operationId, Is.Not.Null.And.Not.Empty);
                Assert.That(EditorSceneManager.SaveScene(owner.scene), Is.True);
                Connection.Disconnect();
                yield return Until(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect " + expectedName);
                WriteAtomic(prefix + "-disconnected.json", JsonUtility.ToJson(new VersionReceipt { operationId = commit.operationId }));
                yield return Until(() => File.Exists(prefix + "-result.json"), "Observe acknowledged rename");
                var witness = JsonUtility.FromJson<VersionReceipt>(File.ReadAllText(prefix + "-result.json"));
                Assert.That(witness.editorWrites, Is.EqualTo(1));
                Assert.That(witness.operationId, Is.EqualTo(commit.operationId));
                Assert.That(witness.objectId, Is.EqualTo(id));
                Assert.That(witness.durableSessionId, Is.EqualTo(session));
                Assert.That(witness.authorityEpoch, Is.EqualTo(epoch));
                Assert.That(witness.serverRevision, Is.EqualTo(commit.serverRevision));
            }

            internal IEnumerator Finish()
            {
                if (peer == null) yield break; // Launcher wrapper waits for this exact child.
                yield return Until(() => peer.HasExited, "Drain Editor wire audit");
                Assert.That(peer.ExitCode, Is.Zero);
            }

            public void Dispose()
            {
                Connection.HierarchyMessageReceived -= Observe;
                BeginCleanupDisconnect();
                if (peer == null) return;
                if (!peer.HasExited) peer.Kill();
                peer.Dispose();
            }

            internal IEnumerator Until(Func<bool> complete, string step)
            {
                var end = EditorApplication.timeSinceStartup + 30;
                while (!complete() && (peer == null || !peer.HasExited) && EditorApplication.timeSinceStartup < end) yield return null;
                Assert.That(complete(), Is.True, step + " | " + Connection.LastError + " | " +
                    Hierarchy.Status + " | " + TeamForgeColliderSyncService.Status);
            }
        }
    }
}
