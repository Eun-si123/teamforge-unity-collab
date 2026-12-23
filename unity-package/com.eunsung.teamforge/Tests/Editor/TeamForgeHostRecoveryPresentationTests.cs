using NUnit.Framework;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeHostRecoveryPresentationTests
    {
        [Test]
        public void UnverifiedLifecycleDoesNotPresentAConfirmedPortConflict()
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
        public void CaseCollisionExplainsHowToMakeProjectPathsDistinct()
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
        public void OversizedSharingMetadataExplainsTheLimitWithoutAssumingTheFileList(bool previouslyVerified)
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
        public void FailedSessionArchiveGivesRecoveryWithoutClaimingTheArchiveExists()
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
        public void UnavailableBaselineDoesNotClaimThePreviousSessionWasRestored(bool previousVerifiedActive)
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
        public void BusySessionStoragePreservesFilesAndReturnsToReview()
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
        public void ConfirmedPortConflictRetainsItsSpecificRecovery()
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
