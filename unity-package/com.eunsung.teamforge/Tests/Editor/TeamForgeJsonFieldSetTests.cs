using System;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    // Characterization of the raw-text admission scan shared by the Project
    // descriptor/invitation and Launcher Guest handoff boundaries. Each case is
    // a property of the current rule, not a request to change it: consumers
    // call JsonUtility afterwards, which ignores unknown members and keeps one
    // value per repeated name.
    public sealed class TeamForgeJsonFieldSetTests
    {
        private static readonly string[] Fields = { "alpha", "beta" };

        [TestCase("{\"alpha\":1,\"beta\":\"x\"}")]
        [TestCase("{\"beta\":2,\"alpha\":1}")]
        [TestCase("{\n\t\"beta\" : 2 ,\r\n \"alpha\":\t1\n}")]
        public void ExactFieldSetIsAdmittedRegardlessOfOrderAndSpacing(string json)
        {
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(json, Fields), Is.True);
        }

        [TestCase("{\"alpha\":1}", TestName = "missing name")]
        [TestCase("{\"alpha\":1,\"beta\":2,\"gamma\":3}", TestName = "unlisted name")]
        [TestCase("{\"alpha\":1,\"beta\":2,\"alpha\":3}", TestName = "repeated name")]
        [TestCase("{\"alpha\" : 1, \"beta\" : 2, \"alpha\" : 3}", TestName = "repeated name with spaces")]
        [TestCase("{\"Alpha\":1,\"beta\":2}", TestName = "different case")]
        [TestCase("{\"alpha\":1,\"beta\":2} // \"gamma\":", TestName = "name outside the document")]
        public void MissingUnlistedOrRepeatedNameIsRefused(string json)
        {
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(json, Fields), Is.False);
        }

        [Test]
        public void EscapedSpellingIsComparedAsWritten()
        {
            // "bet\u0061" and "\u0062eta" both decode to "beta", but the scan
            // compares the characters between the quotes, so each is unlisted.
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{\"alpha\":1,\"bet\\u0061\":2}", Fields), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":1,\"beta\":2,\"\\u0062eta\":3}", Fields), Is.False);
        }

        [Test]
        public void NestedMembersAreCountedAsTopLevelNames()
        {
            // Nesting is flattened, so a nested member either repeats a listed
            // name or adds an unlisted one; every nested member is therefore
            // refused, and only a flat object can satisfy the scan.
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":1,\"beta\":{\"alpha\":1}}", Fields), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":1,\"beta\":{\"gamma\":1}}", Fields), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":1,\"beta\":[{\"alpha\":1}]}", Fields), Is.False);
        }

        [Test]
        public void EscapedQuotesInsideAValueAreNotCountedAsNames()
        {
            // A JSON string cannot contain an unescaped quote, and an escaped
            // quote cannot close a counted name, so name-like text inside a
            // value is admitted rather than mistaken for a second member.
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":\"x\",\"beta\":\"\\\"alpha\\\":1\"}", Fields), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                "{\"alpha\":\"x\",\"beta\":\"alpha\\u003a1\"}", Fields), Is.True);
        }

        [Test]
        public void TheScanAdmitsOnNamesOnlyAndDoesNotValidateJson()
        {
            // The callers parse the admitted text with JsonUtility (and the
            // Project paths additionally check structure), so malformed text
            // that still spells the exact field set passes this scan.
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{\"alpha\":1,\"beta\":", Fields), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{\"alpha\":1,\"beta\":2,}", Fields), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("[{\"alpha\":1,\"beta\":2}]", Fields), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{\"alpha\":1,\"beta\":2} // note", Fields), Is.True);
        }

        [Test]
        public void EmptyFieldSetAdmitsOnlyTextWithoutNames()
        {
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{}", Array.Empty<string>()), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("[]", Array.Empty<string>()), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields("{\"alpha\":1}", Array.Empty<string>()), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(null, Array.Empty<string>()), Is.True);
        }

        [Test]
        public void NullOrEmptyTextIsRefusedWhenNamesAreExpected()
        {
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(null, Fields), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(string.Empty, Fields), Is.False);
        }
    }
}
