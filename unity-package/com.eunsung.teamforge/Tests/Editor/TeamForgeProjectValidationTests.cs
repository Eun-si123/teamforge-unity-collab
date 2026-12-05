using System;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeProjectValidationTests
    {
        [Test]
        public void UnpublishedDescriptorAcceptsOnlySafeCanonicalMetadata()
        {
            var descriptor = ValidDescriptor();

            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out var error),
                Is.True,
                error);

            descriptor.projectUuid = descriptor.projectUuid.ToUpperInvariant();
            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error),
                Is.False);
            Assert.That(error, Does.Contain("lowercase"));
        }

        [Test]
        public void PublishedDescriptorRequiresLowercaseHashesAndCompatibleVersions()
        {
            var descriptor = ValidDescriptor();
            descriptor.baselineRevision = 1;
            descriptor.manifestHash = new string('a', 64);
            descriptor.descriptorHash = new string('b', 64);

            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out var error),
                Is.True,
                error);

            descriptor.manifestHash = new string('A', 64);
            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error),
                Is.False);
            descriptor.manifestHash = new string('a', 64);
            descriptor.unityVersion = "../../Unity";
            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error),
                Is.False);
        }

        [Test]
        public void RevisionRangeMatchesProjectPeerAndCoordinator()
        {
            const long maximumSafeRevision = 9007199254740991L;
            var descriptor = ValidDescriptor();
            Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out var error), Is.True, error);

            var baseline = TestProjectData.ValidBaseline(0);
            Assert.That(TeamForgeProjectValidation.TryValidateBaseline(baseline, out error), Is.False);
            Assert.That(error, Does.Contain("positive integer"));

            descriptor.manifestHash = TestProjectData.ManifestHash;
            descriptor.descriptorHash = TestProjectData.DescriptorHash;
            foreach (var revision in new[] { 1L, maximumSafeRevision - 1, maximumSafeRevision })
            {
                descriptor.baselineRevision = revision;
                baseline.baselineRevision = revision;
                Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error), Is.True, error);
                Assert.That(TeamForgeProjectValidation.TryValidateBaseline(baseline, out error), Is.True, error);
            }

            descriptor.baselineRevision = maximumSafeRevision + 1;
            baseline.baselineRevision = maximumSafeRevision + 1;
            Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out error), Is.False);
            Assert.That(error, Does.Contain("maximum safe integer"));
            Assert.That(TeamForgeProjectValidation.TryValidateBaseline(baseline, out error), Is.False);
            Assert.That(error, Does.Contain("maximum safe integer"));
        }

        [TestCase("/absolute/path")]
        [TestCase("C:/project")]
        [TestCase("Assets/../Secret")]
        [TestCase("Assets\\Secret")]
        [TestCase("Assets//Cube.prefab")]
        public void RelativeProjectPathRejectsAbsoluteAndTraversalForms(string path)
        {
            Assert.That(
                TeamForgeProjectValidation.TryValidateRelativeProjectPath(path, false, out _),
                Is.False);
        }

        [Test]
        public void RelativeProjectPathAcceptsPortableNormalizedPathAndExplicitRootOnly()
        {
            Assert.That(
                TeamForgeProjectValidation.TryValidateRelativeProjectPath(
                    "ProjectSettings/TeamForgeProject.json",
                    false,
                    out var error),
                Is.True,
                error);
            Assert.That(
                TeamForgeProjectValidation.TryValidateRelativeProjectPath(".", true, out error),
                Is.True,
                error);
            Assert.That(
                TeamForgeProjectValidation.TryValidateRelativeProjectPath(".", false, out _),
                Is.False);
        }

        [Test]
        public void DownloadLaunchSettingsCannotNameCurrentProjectAsSource()
        {
            var settings = ValidLaunchSettings();
            settings.allowCurrentProjectAsSeedSource = false;
            settings.sourceProjectRelativePath = ".";
            settings.projectDescriptorRelativePath = TeamForgeProjectContract.DescriptorRelativePath;

            Assert.That(
                TeamForgeProjectValidation.TryValidateLaunchSettings(settings, out var error),
                Is.False);
            Assert.That(error, Does.Contain("Download-only"));

            settings.sourceProjectRelativePath = string.Empty;
            settings.projectDescriptorRelativePath = string.Empty;
            Assert.That(
                TeamForgeProjectValidation.TryValidateLaunchSettings(settings, out error),
                Is.True,
                error);
        }

        [Test]
        public void SeedLaunchSettingsUseOnlyPortableRelativePathsAndEnvironmentVariableNames()
        {
            var settings = ValidLaunchSettings();

            Assert.That(
                TeamForgeProjectValidation.TryValidateLaunchSettings(settings, out var error),
                Is.True,
                error);
            var json = TeamForgeProtocol.Serialize(settings);
            Assert.That(settings.sourceProjectRelativePath, Is.EqualTo("."));
            Assert.That(settings.projectDescriptorRelativePath, Does.Not.StartWith("/"));
            Assert.That(json, Does.Not.Contain("secret-token"));
            Assert.That(json, Does.Contain("TEAMFORGE_AUTH_TOKEN"));
        }

        [Test]
        public void ProjectPeerInviteShapeMatchesSidecarAndChecksOwnerKeyFingerprint()
        {
            var invitation = ValidInvitation();

            Assert.That(
                TeamForgeProjectValidation.TryValidateInvitation(invitation, out var error),
                Is.True,
                error);

            invitation.ownerKeyId = new string('f', 64);
            Assert.That(
                TeamForgeProjectValidation.TryValidateInvitation(invitation, out error),
                Is.False);
            Assert.That(error, Does.Contain("does not match"));
        }

        [Test]
        public void ProjectPeerInviteRejectsWrongFormatAndMalformedSignature()
        {
            var invitation = ValidInvitation();
            invitation.format = "teamforge-project-invite-v2";
            Assert.That(
                TeamForgeProjectValidation.TryValidateInvitation(invitation, out _),
                Is.False);

            invitation = ValidInvitation();
            invitation.ownerSignature = Convert.ToBase64String(new byte[63]);
            Assert.That(
                TeamForgeProjectValidation.TryValidateInvitation(invitation, out _),
                Is.False);
        }

        [Test]
        public void InvitationParserAcceptsSidecarShapeButRejectsEmbeddedSecrets()
        {
            var json = TeamForgeProtocol.Serialize(ValidInvitation());
            Assert.That(
                TeamForgeProjectService.TryParseInvitation(json, out var invitation, out var error),
                Is.True,
                error);
            Assert.That(invitation.format, Is.EqualTo("teamforge-project-invite-v1"));

            var withToken = json.TrimEnd('}') + ",\"authenticationToken\":\"secret\"}";
            Assert.That(
                TeamForgeProjectService.TryParseInvitation(withToken, out _, out error),
                Is.False);
            Assert.That(error, Does.Contain("unknown"));
        }

        [Test]
        public void ApplyingInvitationPolicyClearsBearerAndAssemblyReloadResumeIntent()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previousServerAddress = settings.ServerAddress;
            var previousRealtimePath = settings.RealtimePath;
            var previousProjectId = settings.ProjectId;
            var previousSessionId = settings.SessionId;
            var previousAuthenticationToken = settings.AuthenticationToken;
            var previousResumeAfterAssemblyReload = settings.ResumeAfterAssemblyReload;

            try
            {
                settings.ServerAddress = "https://old.example.com";
                settings.AuthenticationToken = "old-server-bearer";
                settings.ResumeAfterAssemblyReload = true;
                var invitation = ValidInvitation();

                TeamForgeProjectInvitationPolicy.ApplyConnectionFields(invitation, settings);

                Assert.That(settings.ServerAddress, Is.EqualTo(invitation.serverAddress));
                Assert.That(settings.ProjectId, Is.EqualTo(invitation.projectId));
                Assert.That(settings.AuthenticationToken, Is.Empty);
                Assert.That(settings.ResumeAfterAssemblyReload, Is.False);
            }
            finally
            {
                settings.ServerAddress = previousServerAddress;
                settings.RealtimePath = previousRealtimePath;
                settings.ProjectId = previousProjectId;
                settings.SessionId = previousSessionId;
                settings.AuthenticationToken = previousAuthenticationToken;
                settings.ResumeAfterAssemblyReload = previousResumeAfterAssemblyReload;
            }
        }

        [Test]
        public void GuestTransientCredentialIsBoundToExactTargetAndClearedByInvitation()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var server = settings.ServerAddress;
            var realtime = settings.RealtimePath;
            var project = settings.ProjectId;
            var session = settings.SessionId;
            var stored = settings.AuthenticationToken;
            var resume = settings.ResumeAfterAssemblyReload;
            var lab = Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB");
            try
            {
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB", null);
                settings.ServerAddress = "https://fixture.example";
                settings.RealtimePath = "ws";
                settings.ProjectId = "fixture-project";
                settings.SessionId = "fixture-session";
                settings.AuthenticationToken = string.Empty;
                Assert.That(TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken("fixture-only", out var error), Is.True, error);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("fixture-only"));
                settings.ServerAddress = "https://other.example";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.ServerAddress = "https://fixture.example";
                settings.RealtimePath = "other";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.RealtimePath = "ws";
                settings.ProjectId = "other-project";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.ProjectId = "fixture-project";
                settings.SessionId = "other-session";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.SessionId = "fixture-session";
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("fixture-only"));
                TeamForgeConnectionSettings.ClearTestLabGuestAuthenticationOverride();
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("fixture-only"));
                var invitation = ValidInvitation();
                TeamForgeProjectInvitationPolicy.ApplyConnectionFields(invitation, settings);
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.ServerAddress = "https://fixture.example";
                settings.RealtimePath = "ws";
                settings.ProjectId = "fixture-project";
                settings.SessionId = "fixture-session";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty, "Invitation must retire the old token, not merely hide it.");
                Assert.That(TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken("fixture-new", out error), Is.True, error);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("fixture-new"));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.ServerAddress = server;
                settings.RealtimePath = realtime;
                settings.ProjectId = project;
                settings.SessionId = session;
                settings.AuthenticationToken = stored;
                settings.ResumeAfterAssemblyReload = resume;
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB", lab);
            }
        }

        [TestCase("server", false)]
        [TestCase("route", false)]
        [TestCase("project", false)]
        [TestCase("session", false)]
        [TestCase("server", true)]
        public void AcceptedTf1TargetChangeRetiresOnlyTheOrdinaryGuestCredential(string changedField, bool testLab)
        {
            var settings = TeamForgeConnectionSettings.instance;
            if (!UnityEngine.Application.isBatchMode ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride ||
                !string.IsNullOrEmpty(settings.EffectiveAuthenticationToken) ||
                Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB") == "1")
            {
                Assert.Ignore("This memory-only fixture does not replace existing credentials or a connection.");
            }

            var previous = new TeamForgeJoinCodePayload
            {
                serverAddress = settings.ServerAddress,
                realtimePath = settings.RealtimePath,
                projectId = settings.ProjectId,
                sessionId = settings.SessionId,
            };
            var original = new TeamForgeJoinCodePayload
            {
                serverAddress = "https://fixture.example",
                realtimePath = "ws",
                projectId = "fixture-project",
                sessionId = "fixture-session",
            };
            var next = new TeamForgeJoinCodePayload
            {
                serverAddress = changedField == "server" ? "https://other.example" : original.serverAddress,
                realtimePath = changedField == "route" ? "other" : original.realtimePath,
                projectId = changedField == "project" ? "other-project" : original.projectId,
                sessionId = changedField == "session" ? "other-session" : original.sessionId,
            };
            const string fixtureCode = "public-fixture-only";
            try
            {
                TeamForgeJoinCode.ApplyAcceptedConnectionTarget(original, settings);
                string error;
                var installed = testLab
                    ? TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(settings, fixtureCode, out error)
                    : TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(fixtureCode, out error);
                Assert.That(installed, Is.True, error);
                TeamForgeJoinCode.ApplyAcceptedConnectionTarget(original, settings);
                Assert.That(settings.EffectiveAuthenticationToken == fixtureCode, Is.True,
                    "Applying the same target must preserve the current one-shot credential.");

                TeamForgeJoinCode.ApplyAcceptedConnectionTarget(next, settings);
                Assert.That(string.IsNullOrEmpty(settings.EffectiveAuthenticationToken), Is.True,
                    "The changed target must not inherit the previous credential.");
                TeamForgeJoinCode.ApplyAcceptedConnectionTarget(original, settings);
                Assert.That(settings.EffectiveAuthenticationToken == (testLab ? fixtureCode : string.Empty),
                    Is.True, "An ordinary credential must stay retired; Test Lab still owns its override.");
                Assert.That(TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.EqualTo(testLab));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                TeamForgeJoinCode.ApplyAcceptedConnectionTarget(previous, settings);
            }
        }

        [Test]
        public void InvitationPolicyAllowsOnlyFullyStoppedConnectionStates()
        {
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Disconnected),
                Is.True);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Faulted),
                Is.True);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    true,
                    TeamForgeConnectionState.Disconnected),
                Is.False);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Reconnecting),
                Is.False);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Connecting),
                Is.False);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Handshaking),
                Is.False);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Connected),
                Is.False);
            Assert.That(
                TeamForgeProjectInvitationPolicy.CanApplyConnectionState(
                    false,
                    TeamForgeConnectionState.Disconnecting),
                Is.False);
        }

        private static TeamForgeProjectDescriptor ValidDescriptor()
        {
            return new TeamForgeProjectDescriptor
            {
                projectUuid = TestProjectData.ProjectUuid,
                baselineRevision = 0,
                manifestHash = string.Empty,
                descriptorHash = string.Empty,
                unityVersion = "6000.3.21f1",
            };
        }

        private static TeamForgeProjectPeerLaunchSettings ValidLaunchSettings()
        {
            return new TeamForgeProjectPeerLaunchSettings
            {
                serverAddress = "https://teamforge.example.com/base",
                realtimePath = "ws",
                projectId = "sample-project",
                sessionId = "sample-session",
                projectUuid = TestProjectData.ProjectUuid,
                sourceProjectRelativePath = ".",
                projectDescriptorRelativePath = TeamForgeProjectContract.DescriptorRelativePath,
                managedProjectsRelativePath = TeamForgeProjectContract.ManagedProjectsRelativePath,
                allowCurrentProjectAsSeedSource = true,
            };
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
    }
}
