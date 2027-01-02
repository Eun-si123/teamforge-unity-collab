using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeHostRecoveryPresentationTests
    {
        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void HostPublishLeavesUnsavedComponentInItsSceneUntilTheOwnerSaves(bool editActive)
        {
            // Only replace an empty pristine untitled Scene (Unity cannot add to it).
            // Never replace a user Scene or discard user objects.
            if (TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeBaselineFingerprint.HasDirtyLoadedScenes())
                Assert.Ignore("Keep existing unsaved or collaborating Scenes untouched.");
            var previous = SceneManager.GetActiveScene();
            if (!previous.IsValid() || !previous.isLoaded) Assert.Ignore("No original Scene to restore.");
            var replaceUntitled = string.IsNullOrWhiteSpace(previous.path);
            if (replaceUntitled && (SceneManager.sceneCount != 1 || previous.rootCount != 0))
            {
                Assert.Ignore("Keep nonempty or multi-Scene untitled Editor state untouched.");
            }
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var existing = SceneManager.GetSceneAt(i);
                if (existing.handle != previous.handle && existing.isLoaded &&
                    string.IsNullOrWhiteSpace(existing.path))
                    Assert.Ignore("Save other untitled Scenes before running this fixture.");
            }
            var path = "Assets/__TeamForgePublishSave_" + Guid.NewGuid().ToString("N") + ".unity";
            var anchorPath = path.Replace(".unity", "_anchor.unity");
            Scene anchor = default, edited = default;
            try
            {
                anchor = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                    replaceUntitled ? NewSceneMode.Single : NewSceneMode.Additive);
                Assert.That(EditorSceneManager.SaveScene(anchor, anchorPath), Is.True);
                edited = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                // Establish a named, loaded Scene before activating it. Unity can
                // already have activated a newly created Scene; verify the actual
                // active handle rather than relying on a redundant setter's return.
                Assert.That(EditorSceneManager.SaveScene(edited, path), Is.True);
                ActivateFixtureScene(edited);
                var marker = new GameObject("Publish save evidence").AddComponent<BoxCollider>();
                Assert.That(marker.gameObject.scene.handle, Is.EqualTo(edited.handle));
                Assert.That(EditorSceneManager.SaveScene(edited), Is.True);
                if (!editActive) ActivateFixtureScene(anchor);
                var original = File.ReadAllBytes(path);
                Assert.That(TeamForgeHostFlow.TryCheckSavedScenesForPublish(out var initial), Is.True, initial);

                // Same disk fingerprint the Host could have approved, different in-memory edit.
                marker.center = new Vector3(3, 4, 5);
                Assert.That(EditorSceneManager.MarkSceneDirty(edited), Is.True);
                var prompts = 0;
                // Cancel, then Don't Save: neither may write/discard the edited Component.
                Assert.That(TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out _, true,
                    () => { prompts++; return false; }), Is.False);
                var activeReady = TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out _, true,
                    () => { prompts++; return true; });
                Assert.That(prompts, Is.EqualTo(2));
                Assert.That(activeReady, Is.EqualTo(!editActive));
                Assert.That(TeamForgeHostFlow.TryCheckSavedScenesForPublish(out var reason), Is.False);
                Assert.That(reason, Does.Contain("unsaved changes"));
                Assert.That(edited.isDirty && edited.isLoaded, Is.True);
                Assert.That(SceneManager.GetActiveScene().handle, Is.EqualTo(editActive ? edited.handle : anchor.handle));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
                Assert.That(marker.center, Is.EqualTo(new Vector3(3, 4, 5)));

                // Only an explicit save changes the on-disk Scene and allows review again.
                Assert.That(TeamForgeQuickStartUtility.EnsureSavedActiveSceneInteractive(out var saveError, true,
                    () => EditorSceneManager.SaveScene(edited)), Is.True, saveError);
                Assert.That(File.ReadAllBytes(path), Is.Not.EqualTo(original));
                Assert.That(TeamForgeHostFlow.TryCheckSavedScenesForPublish(out var retry), Is.True, retry);
            }
            finally
            {
                if (edited.IsValid() && edited.isLoaded) EditorSceneManager.CloseScene(edited, true);
                if (replaceUntitled)
                {
                    // Restore the original empty untitled workspace, not a saved user Scene.
                    if (anchor.IsValid() && anchor.isLoaded)
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                }
                else
                {
                    if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
                    if (anchor.IsValid() && anchor.isLoaded) EditorSceneManager.CloseScene(anchor, true);
                }
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.DeleteAsset(anchorPath);
            }
        }

        private static void ActivateFixtureScene(Scene scene)
        {
            Assert.That(scene.IsValid() && scene.isLoaded, Is.True);
            if (SceneManager.GetActiveScene().handle != scene.handle)
                Assert.That(SceneManager.SetActiveScene(scene), Is.True);
            Assert.That(SceneManager.GetActiveScene().handle, Is.EqualTo(scene.handle));
        }

        [Test]
        [Category("Trial")] public void HostPublishDoesNotAskToSaveATemporaryInspectorPreviewScene()
        {
            if (TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeBaselineFingerprint.HasDirtyLoadedScenes())
                Assert.Ignore("Keep existing unsaved or collaborating Scenes untouched.");

            var preview = EditorSceneManager.NewPreviewScene();
            try
            {
                Assert.That(EditorSceneManager.IsPreviewScene(preview), Is.True);
                Assert.That(EditorSceneManager.MarkSceneDirty(preview), Is.True);
                Assert.That(preview.isDirty, Is.True);
                Assert.That(TeamForgeHostFlow.TryCheckSavedScenesForPublish(out var reason), Is.True, reason);
                Assert.That(preview.isDirty, Is.True, "Do not clear the owning tool's dirty flag.");
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        [Test]
        [Category("Trial")] public void UnverifiedLifecycleDoesNotPresentAConfirmedPortConflict()
        {
            var mismatch = TeamForgeRecoveryUx.FromStableCode("lifecycle_identity_mismatch");
            Assert.That(mismatch.Code, Is.EqualTo("lifecycle_identity_mismatch"));
            Assert.That(mismatch.Title, Does.Contain("could not verify the Host service"));
            Assert.That(mismatch.Message, Does.Contain("Technical Details"));
            Assert.That(mismatch.Message, Does.Contain("has stopped before retrying"));
            Assert.That(mismatch.Message, Does.Not.Contain("choose another port"));
            Assert.That(mismatch.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [Test]
        [Category("Trial")] public void CaseCollisionExplainsHowToMakeProjectPathsDistinct()
        {
            var result = TeamForgeRecoveryUx.FromStableCode("case_collision");
            Assert.That(result.Code, Is.EqualTo("case_collision"));
            Assert.That(result.Title, Does.Contain("Windows"));
            Assert.That(result.Message, Does.Contain("differ only by case"));
            Assert.That(result.Message, Does.Contain("Rename"));
            Assert.That(result.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void OversizedSharingMetadataExplainsTheLimitWithoutAssumingTheFileList(bool previouslyVerified)
        {
            var result = TeamForgeRecoveryUx.FromStableCode("metadata_too_large", previouslyVerified);
            Assert.That(result.Code, Is.EqualTo("metadata_too_large"));
            Assert.That(result.Title, Is.EqualTo("Project sharing metadata is too large"));
            Assert.That(result.Message, Does.Contain("separate limit from total asset size"));
            Assert.That(result.Message, Does.Contain("If the file list is too large"));
            Assert.That(result.Message, Does.Contain("Technical Details"));
            Assert.That(result.Message, Does.Contain("Keep your original project"));
            Assert.That(result.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [Test]
        [Category("Trial")] public void FailedSessionArchiveGivesRecoveryWithoutClaimingTheArchiveExists()
        {
            var result = TeamForgeRecoveryUx.FromStableCode("durable_session_archive_failed");
            Assert.That(result.Code, Is.EqualTo("durable_session_archive_failed"));
            Assert.That(result.Title, Is.EqualTo("Previous Session could not be archived"));
            Assert.That(result.Message, Does.Contain("before publishing a new Baseline"));
            Assert.That(result.Message, Does.Contain("writable"));
            Assert.That(result.Message, Does.Contain("Keep the existing Session files"));
            Assert.That(result.Message, Does.Not.Contain("was archived"));
            Assert.That(result.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void UnavailableBaselineDoesNotClaimThePreviousSessionWasRestored(bool previousVerifiedActive)
        {
            var result = TeamForgeRecoveryUx.FromStableCode("baseline_unavailable", previousVerifiedActive);
            Assert.That(result.Code, Is.EqualTo("baseline_unavailable"));
            Assert.That(result.Title, Is.EqualTo("Previous shared version could not be verified"));
            Assert.That(result.Message, Does.Contain("Keep your current Project and Session files"));
            Assert.That(result.Message, Does.Contain("previously approved version"));
            Assert.That(result.Message, Does.Not.Contain("was restored").And.Not.Contain("was archived"));
            Assert.That(result.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [Test]
        [Category("Trial")] public void BusySessionStoragePreservesFilesAndReturnsToReview()
        {
            var busy = TeamForgeRecoveryUx.FromStableCode("durable_store_busy");
            Assert.That(busy.Code, Is.EqualTo("durable_store_busy"));
            Assert.That(busy.Title, Is.EqualTo("Session storage is busy"));
            Assert.That(busy.Message, Does.Contain("stop that Host normally"));
            Assert.That(busy.Message, Does.Contain("Changing ports does not release the storage"));
            Assert.That(busy.Message, Does.Contain("Keep the Session files"));
            Assert.That(busy.Message, Does.Contain("Start Collaboration again to review and retry"));
            Assert.That(busy.PrimaryAction, Is.EqualTo("Retry"));
            var generic = TeamForgeRecoveryUx.FromStableCode("lifecycle_child_exited");
            Assert.That(generic.Title, Is.EqualTo("TeamForge needs attention"));
            Assert.That(generic.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [Test]
        [Category("Trial")] public void ConfirmedPortConflictRetainsItsSpecificRecovery()
        {
            var conflict = TeamForgeRecoveryUx.FromStableCode("port_conflict");
            Assert.That(conflict.Code, Is.EqualTo("port_conflict"));
            Assert.That(conflict.Title, Does.Contain("already using this port"));
            Assert.That(conflict.Message, Does.Contain("not terminated"));
            Assert.That(conflict.Message, Does.Contain("choose another port"));
            Assert.That(conflict.PrimaryAction, Is.EqualTo("Retry"));
        }
    }
}
