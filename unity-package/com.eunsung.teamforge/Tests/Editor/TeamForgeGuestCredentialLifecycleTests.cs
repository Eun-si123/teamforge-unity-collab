using System;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // Regression tests for teamforge-unity-collab#733.
    //
    // A transient Guest access code is a one-session authorization for one verified
    // target. The ordinary Launcher/handoff path must be retired by an explicit
    // Disconnect exactly like a Test Lab override, a retired code must not be revived
    // by returning to the same target, and a memory-only code must never be advertised
    // as resumable across an Assembly Reload. The persisted manual/Host code is the
    // only credential these transitions may keep.
    public sealed class TeamForgeGuestCredentialLifecycleTests
    {
        private const string FixtureServer = "https://fixture.invalid";
        private const string FixtureRealtimePath = "ws";
        private const string FixtureProject = "fixture-project";
        private const string FixtureSession = "fixture-session";
        private const string FixturePersistedCode = "saved-manual-fixture-code";
        private const string FixtureOneShotCode = "one-session-fixture-code";

        [Test]
        public void ExplicitDisconnectRetiresTheOrdinaryTransientCode()
        {
            RequireStoppedConnection("This fixture does not disturb an active collaboration.");
            var settings = TeamForgeConnectionSettings.instance;
            var previous = new SettingsSnapshot(settings);
            try
            {
                // The ordinary path applies when this Project has no persisted manual code;
                // a stored code keeps precedence and is exercised below/by the Test Lab case.
                settings.AuthenticationToken = string.Empty;
                PinFixtureTarget(settings);
                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                        FixtureOneShotCode, out var error),
                    Is.True,
                    error);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixtureOneShotCode));

                TeamForgeConnectionService.Disconnect();

                Assert.That(
                    TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken,
                    Is.False,
                    "Disconnect must retire the ordinary transient Guest code, not only a Test Lab override.");
                Assert.That(
                    TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride,
                    Is.False);
                Assert.That(
                    settings.EffectiveAuthenticationToken,
                    Is.Empty,
                    "A retired one-session code must not be presented again for the same target.");

                // A persisted manual code installed afterwards is the only credential left.
                settings.AuthenticationToken = FixturePersistedCode;
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixturePersistedCode));
                Assert.That(
                    settings.AuthenticationToken,
                    Is.EqualTo(FixturePersistedCode),
                    "Disconnect must not rewrite the persisted manual/Host credential.");
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                previous.Restore(settings);
            }
        }

        [Test]
        public void ExplicitDisconnectAlsoRetiresTheTestLabOverride()
        {
            RequireStoppedConnection("This fixture does not disturb an active collaboration.");
            var settings = TeamForgeConnectionSettings.instance;
            var previous = new SettingsSnapshot(settings);
            try
            {
                settings.AuthenticationToken = FixturePersistedCode;
                PinFixtureTarget(settings);
                Assert.That(
                    TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(
                        settings, FixtureOneShotCode, out var error),
                    Is.True,
                    error);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixtureOneShotCode));

                TeamForgeConnectionService.Disconnect();

                Assert.That(TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.False);
                Assert.That(TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken, Is.False);
                Assert.That(settings.AuthenticationToken, Is.EqualTo(FixturePersistedCode));
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixturePersistedCode));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                previous.Restore(settings);
            }
        }

        [Test]
        public void SessionStopRetirementIsIdempotentAndReportsOnlyHeldCodes()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = new SettingsSnapshot(settings);
            try
            {
                settings.AuthenticationToken = FixturePersistedCode;
                PinFixtureTarget(settings);
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                Assert.That(
                    TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop(),
                    Is.False,
                    "Nothing is held, so nothing is retired.");

                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                        FixtureOneShotCode, out var error),
                    Is.True,
                    error);
                Assert.That(
                    TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop(),
                    Is.True);
                Assert.That(TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken, Is.False);
                Assert.That(
                    TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop(),
                    Is.False,
                    "A repeated session stop must not claim a second retirement.");
                Assert.That(settings.AuthenticationToken, Is.EqualTo(FixturePersistedCode));
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixturePersistedCode));

                Assert.That(
                    TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(
                        settings, FixtureOneShotCode, out error),
                    Is.True,
                    error);
                Assert.That(
                    TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop(),
                    Is.True);
                Assert.That(TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.False);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixturePersistedCode));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                previous.Restore(settings);
            }
        }

        [Test]
        public void RetiredTransientCodeIsNotRevivedByReturningToTheSameTarget()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = new SettingsSnapshot(settings);
            try
            {
                settings.AuthenticationToken = string.Empty;
                PinFixtureTarget(settings);
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                        FixtureOneShotCode, out var error),
                    Is.True,
                    error);

                // Same verified target: the code is presented again, so an automatic
                // reconnect to the same Host/Project/Session needs no new handoff.
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixtureOneShotCode));

                // A different target never inherits it.
                settings.SessionId = "other-session";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.SessionId = FixtureSession;

                // Clearing only the Test Lab override must not retire the ordinary code.
                TeamForgeConnectionSettings.ClearTestLabGuestAuthenticationOverride();
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo(FixtureOneShotCode));

                // An explicit session stop retires it for good, including this target.
                Assert.That(
                    TeamForgeConnectionSettings.RetireTransientGuestCredentialsOnSessionStop(),
                    Is.True);
                Assert.That(
                    settings.EffectiveAuthenticationToken,
                    Is.Empty,
                    "A retired one-session code must not become usable again on the same target.");
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                previous.Restore(settings);
            }
        }

        [Test]
        public void TransientGuestSessionIsNotResumableAcrossAssemblyReload()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = new SettingsSnapshot(settings);
            try
            {
                PinFixtureTarget(settings);
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();

                settings.AuthenticationToken = FixturePersistedCode;
                Assert.That(
                    TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(true, true),
                    Is.True,
                    "A persisted manual/Host credential keeps the existing resume behaviour.");

                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                        FixtureOneShotCode, out var error),
                    Is.True,
                    error);
                Assert.That(
                    TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(true, true),
                    Is.False,
                    "A memory-only code is dropped before reload, so its session cannot be resumed.");

                settings.AuthenticationToken = string.Empty;
                Assert.That(
                    TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(
                        settings, FixtureOneShotCode, out error),
                    Is.True,
                    error);
                Assert.That(TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(true, true), Is.False);

                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                Assert.That(TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(false, true), Is.False);
                Assert.That(TeamForgeConnectionSettings.CanResumeAfterAssemblyReload(true, false), Is.False);
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                previous.Restore(settings);
            }
        }

        private static void PinFixtureTarget(TeamForgeConnectionSettings settings)
        {
            settings.ServerAddress = FixtureServer;
            settings.RealtimePath = FixtureRealtimePath;
            settings.ProjectId = FixtureProject;
            settings.SessionId = FixtureSession;
        }

        private static void RequireStoppedConnection(string reason)
        {
            if (!Application.isBatchMode ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeConnectionService.ConnectionDesired)
            {
                Assert.Ignore(reason);
            }
        }

        // Disconnect saves settings, so the fixture restores and re-saves the original
        // values instead of leaving its synthetic codes in the sandbox UserSettings.
        private sealed class SettingsSnapshot
        {
            private readonly string _serverAddress;
            private readonly string _realtimePath;
            private readonly string _projectId;
            private readonly string _sessionId;
            private readonly string _authenticationToken;
            private readonly bool _resumeAfterAssemblyReload;

            internal SettingsSnapshot(TeamForgeConnectionSettings settings)
            {
                _serverAddress = settings.ServerAddress;
                _realtimePath = settings.RealtimePath;
                _projectId = settings.ProjectId;
                _sessionId = settings.SessionId;
                _authenticationToken = settings.AuthenticationToken;
                _resumeAfterAssemblyReload = settings.ResumeAfterAssemblyReload;
            }

            internal void Restore(TeamForgeConnectionSettings settings)
            {
                settings.ServerAddress = _serverAddress;
                settings.RealtimePath = _realtimePath;
                settings.ProjectId = _projectId;
                settings.SessionId = _sessionId;
                settings.AuthenticationToken = _authenticationToken;
                settings.ResumeAfterAssemblyReload = _resumeAfterAssemblyReload;
                settings.SaveSettings();
            }
        }
    }
}
