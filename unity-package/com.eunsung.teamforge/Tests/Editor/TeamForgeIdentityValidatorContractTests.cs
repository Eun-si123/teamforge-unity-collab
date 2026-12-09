using System;
using System.Reflection;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    // Inventory of the Project identity/key validators that repeat a similar
    // shape. The cases freeze what each one accepts so they cannot be merged
    // without deciding the difference: the Guest handoff owner/publisher key
    // IDs are lowercase-only, while the join-code scene fields accept either
    // case.
    public sealed class TeamForgeIdentityValidatorContractTests
    {
        private static readonly BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;

        [Test]
        public void ProjectSha256AdmissionRequiresSixtyFourLowercaseCharacters()
        {
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(new string('a', 64), "Hash", out _), Is.True);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(
                new string('0', 62) + "1f", "Hash", out _), Is.True);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(new string('A', 64), "Hash", out var error), Is.False);
            Assert.That(error, Does.Contain("lowercase SHA-256"));
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(new string('a', 63), "Hash", out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(new string('a', 65), "Hash", out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(" " + new string('a', 62) + " ", "Hash", out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(new string('g', 64), "Hash", out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateSha256(null, "Hash", out _), Is.False);
        }

        [Test]
        public void CanonicalProjectUuidRejectsUppercaseWhitespaceAndEmptyIdentity()
        {
            const string canonical = "b3b67aa1-524b-4d69-b7f3-82448f45770c";
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(canonical, out _), Is.True);
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(
                canonical.ToUpperInvariant(), out var error), Is.False);
            Assert.That(error, Does.Contain("canonical lowercase UUID"));
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(" " + canonical, out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(
                "{" + canonical + "}", out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(
                Guid.Empty.ToString("D"), out _), Is.False);
            Assert.That(TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(null, out _), Is.False);
        }

        [Test]
        public void HandoffKeyIdsAreLowercaseOnlyWhileJoinCodeSceneFieldsAcceptEitherCase()
        {
            var lowerHex = typeof(TeamForgeGuestHandoff).GetMethod("IsLowerHex", StaticNonPublic);
            Assert.That(lowerHex, Is.Not.Null, "Guest handoff key-id validator moved; update this inventory.");
            AssertLowerHex(lowerHex, new string('a', 64), 64, true);
            AssertLowerHex(lowerHex, "0123456789abcdef0123456789abcdef", 32, true);
            AssertLowerHex(lowerHex, new string('A', 64), 64, false);
            AssertLowerHex(lowerHex, new string('a', 63), 64, false);
            AssertLowerHex(lowerHex, new string('g', 64), 64, false);
            AssertLowerHex(lowerHex, null, 64, false);

            var anyHex = typeof(TeamForgeJoinCode).GetMethod("IsHex", StaticNonPublic);
            Assert.That(anyHex, Is.Not.Null, "Join-code hex validator moved; update this inventory.");
            AssertLowerHex(anyHex, new string('A', 64), 64, true);
            AssertLowerHex(anyHex, "0123456789ABCDEF0123456789abcdef", 32, true);
            AssertLowerHex(anyHex, new string('a', 63), 64, false);
            AssertLowerHex(anyHex, new string('g', 64), 64, false);
            AssertLowerHex(anyHex, null, 64, false);
        }

        private static void AssertLowerHex(MethodInfo method, string value, int length, bool expected)
        {
            var actual = (bool)method.Invoke(null, new object[] { value, length });
            Assert.That(actual, Is.EqualTo(expected), $"Unexpected verdict for [{value}] at length {length}.");
        }
    }
}
