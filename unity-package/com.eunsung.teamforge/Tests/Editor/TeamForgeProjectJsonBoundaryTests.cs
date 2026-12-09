using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // Both trust boundaries that consume JSON with JsonUtility admit a document
    // through the same exact-field scan. These cases prove the consolidated rule
    // is still the one each boundary applies, and that the descriptor field list
    // stays the ten declared names.
    public sealed class TeamForgeProjectJsonBoundaryTests
    {
        private static readonly BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;

        [Test]
        public void InvitationAdmissionRefusesRepeatedEscapedAndNestedNames()
        {
            var json = TeamForgeProtocol.Serialize(ValidInvitation());
            Assert.That(
                TeamForgeProjectService.TryParseInvitation(json, out var invitation, out var error),
                Is.True,
                error);
            Assert.That(invitation.projectUuid, Is.EqualTo(TestProjectData.ProjectUuid));

            AssertInvitationRefused(json.TrimEnd('}') + ",\"format\":\"teamforge-project-invite-v1\"}");
            AssertInvitationRefused(json.TrimEnd('}') + ",\"extra\":{\"nested\":1}}");
            AssertInvitationRefused(json.Replace("\"ownerKeyId\"", "\"ownerKey\\u0049d\""));
        }

        [Test]
        public void HandoffAdmissionRefusesRepeatedEscapedAndNestedNames()
        {
            var handoff = CreateHandoff();
            var json = JsonUtility.ToJson(handoff, false);
            Assert.That(
                TeamForgeGuestHandoff.TryParseConsumedHandoff(Encoding.UTF8.GetBytes(json), out var data, out var error),
                Is.True,
                error);
            Assert.That(data.manifestHash, Is.EqualTo(handoff.manifestHash));

            AssertHandoffRefused(json.TrimEnd('}') + ",\"schemaVersion\":1}");
            AssertHandoffRefused(json.TrimEnd('}') + ",\"extra\":{\"nested\":1}}");
            AssertHandoffRefused(json.Replace("\"manifestHash\"", "\"manifest\\u0048ash\""));
        }

        [Test]
        public void DescriptorFieldListStaysTheTenDeclaredNames()
        {
            var field = typeof(TeamForgeProjectService).GetField("DescriptorFields", StaticNonPublic);
            Assert.That(field, Is.Not.Null, "Project descriptor field list moved; update this boundary test.");
            var names = (string[])field.GetValue(null);
            Assert.That(names, Is.EqualTo(new[]
            {
                "schemaVersion", "projectUuid", "baselineRevision", "manifestHash", "descriptorHash",
                "unityVersion", "teamForgePackageVersion", "realtimeProtocolVersion",
                "transferProtocolVersion", "manifestSchemaVersion",
            }));

            var descriptor = "{\"schemaVersion\":1,\"projectUuid\":\"" + TestProjectData.ProjectUuid +
                             "\",\"baselineRevision\":3,\"manifestHash\":\"" + TestProjectData.ManifestHash +
                             "\",\"descriptorHash\":\"" + TestProjectData.DescriptorHash +
                             "\",\"unityVersion\":\"6000.3.21f1\",\"teamForgePackageVersion\":\"0.5.1\"," +
                             "\"realtimeProtocolVersion\":1,\"transferProtocolVersion\":1," +
                             "\"manifestSchemaVersion\":1}";
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(descriptor, names), Is.True);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(descriptor.TrimEnd('}') + ",\"extra\":1}", names), Is.False);
            Assert.That(TeamForgeJsonFieldSet.HasExactFields(
                descriptor.TrimEnd('}') + ",\"unityVersion\":\"6000.3.21f1\"}", names), Is.False);
        }

        private static void AssertInvitationRefused(string json)
        {
            Assert.That(
                TeamForgeProjectService.TryParseInvitation(json, out var invitation, out var error),
                Is.False);
            Assert.That(invitation, Is.Null);
            Assert.That(error, Does.Contain("fields are missing, unknown"),
                "The exact-field admission must refuse before JsonUtility or identity validation runs.");
        }

        private static void AssertHandoffRefused(string json)
        {
            Assert.That(
                TeamForgeGuestHandoff.TryParseConsumedHandoff(Encoding.UTF8.GetBytes(json), out var data, out var error),
                Is.False);
            Assert.That(data, Is.Null);
            Assert.That(error, Is.EqualTo("Launcher handoff fields are missing or unsupported."));
        }

        private static TeamForgeProjectInvitation ValidInvitation()
        {
            return new TeamForgeProjectInvitation
            {
                format = "teamforge-project-invite-v1",
                serverAddress = "https://teamforge.example.com/base",
                realtimePath = "ws",
                projectId = "sample-project",
                projectUuid = TestProjectData.ProjectUuid,
                sessionId = "sample-session",
                ownerKeyId = TestProjectData.OwnerKeyId,
                ownerPublicKey = TestProjectData.PublicKey,
                ownerSignature = TestProjectData.Signature,
            };
        }

        private static TeamForgeGuestHandoffData CreateHandoff()
        {
            return new TeamForgeGuestHandoffData
            {
                schemaVersion = 1,
                projectUuid = TestProjectData.ProjectUuid,
                baselineRevision = 7,
                manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64),
                ownerKeyId = new string('c', 64),
                publisherKeyId = new string('e', 64),
                activeProjectPath = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()),
                sessionJoinCode = CreateJoinCode(),
                createdAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
        }

        private static string CreateJoinCode()
        {
            var payload = new TeamForgeJoinCodePayload
            {
                format = TeamForgeJoinCode.Format,
                serverAddress = "http://127.0.0.1:5080",
                realtimePath = "ws",
                projectId = "boundary-test",
                sessionId = "boundary-session",
                projectUuid = TestProjectData.ProjectUuid,
                productVersion = TeamForgeProjectContract.ProductVersion,
                hostDisplayName = "Host",
                createdUtc = DateTime.UtcNow.ToString("O"),
                sceneBaseline = new TeamForgeSceneBaseline
                {
                    scenePath = "Assets/Scenes/SampleScene.unity",
                    sceneGuid = "0123456789abcdef0123456789abcdef",
                    sha256 = new string('f', 64),
                },
            };
            var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload, false));
            return TeamForgeJoinCode.Prefix + Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }
    }
}
