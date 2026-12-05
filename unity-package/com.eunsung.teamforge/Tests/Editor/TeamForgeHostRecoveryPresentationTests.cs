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
