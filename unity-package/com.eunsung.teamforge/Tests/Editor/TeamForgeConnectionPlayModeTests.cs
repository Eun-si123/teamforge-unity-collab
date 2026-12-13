using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeConnectionPlayModeTests
    {
        private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly Type Service = typeof(Connection);
        private static int Epoch => (int)Service.GetField("_connectionEpoch", Private).GetValue(null);
        private static object Transport => Service.GetField("_transport", Private).GetValue(null);
        private static bool Offered => (bool)Service.GetField("_primitiveTemplateOffered", Private).GetValue(null);
        private static bool Ready => Connection.State == TeamForgeConnectionState.Connected &&
            !string.IsNullOrEmpty(Connection.ConnectionId) && TeamForgeHierarchySyncService.SnapshotReady;

        private Action _restore;

        private void PrepareLoopback()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the disposable Realtime E2E project and loopback Coordinator.");

            var settings = Connection.Settings;
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(string.IsNullOrEmpty(settings.EffectiveAuthenticationToken) &&
                !TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken &&
                !TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.True);
            var saved = EditorJsonUtility.ToJson(settings);
            var enabled = EditorSettings.enterPlayModeOptionsEnabled;
            var options = EditorSettings.enterPlayModeOptions;
            var property = Connection.ComponentPropertySyncOptIn;
            var structure = Connection.ComponentStructureSyncOptIn;
            var primitive = Connection.PrimitiveTemplateSyncOptIn;
            _restore = () =>
            {
                EditorSettings.enterPlayModeOptions = options;
                EditorSettings.enterPlayModeOptionsEnabled = enabled;
                EditorJsonUtility.FromJsonOverwrite(saved, settings);
                settings.SaveSettings();
                SetOffers(property, structure, primitive);
            };

            SetOffers(true, true, true);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            settings.ServerAddress = "http://127.0.0.1:5080";
            settings.RealtimePath = "ws";
            settings.ProjectId = "ci-play-retry";
            settings.SessionId = Guid.NewGuid().ToString("N");
            settings.AutoReconnect = true;
        }

        [UnityTest]
        public IEnumerator RetainedHostRejoinDuringPlayKeepsIntentUntilEditMode()
        {
            PrepareLoopback();
            Connection.Settings.CoordinatorListenHost = "127.0.0.1";
            var epoch = Epoch;
            var sent = Connection.MessagesSent;
            yield return new EnterPlayMode(false);

            // Start at the retained Host's verified route hand-off. The
            // independent bridge retention fixture covers control adoption.
            var routed = Connection.TryUseOwnedHostControlAddress(Connection.Settings.ServerAddress,
                Connection.Settings.CoordinatorListenHost, out var routeError);
            if (routed) Connection.ResumeAfterRetainedHostReattach();
            var held = routed && Waiting(epoch, 1, sent) && Connection.OwnedHostConnectionDesired;
            for (var i = 0; i < 3; i++)
            {
                yield return null;
                held &= Waiting(epoch, 1, sent) && Connection.OwnedHostConnectionDesired;
            }

            yield return new ExitPlayMode();
            Assert.That(routed, Is.True, routeError);
            Assert.That(held, Is.True, "Play must not spend the automatic rejoin or forget the owned Host.");
            var deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered && Connection.OwnedHostConnectionDesired, Is.True, Connection.LastError);
            Assert.That(Epoch, Is.EqualTo(epoch + 1), "Only one socket should be opened, after Play.");
            Assert.That(Connection.ReconnectAttempt, Is.Zero);
        }

        [UnityTest]
        public IEnumerator AutomaticRetryWaitsThroughPlayWithoutDomainReloadAndOffersPrimitivesAgain()
        {
            PrepareLoopback();
            Connection.Connect();
            var deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered, Is.True, Connection.LastError);
            var firstId = Connection.ConnectionId;
            var firstEpoch = Epoch;

            yield return new EnterPlayMode(false);
            var stayedConnected = Application.isPlaying && EditorApplication.isPlaying &&
                Epoch == firstEpoch && Connection.ConnectionId == firstId && Transport != null;

            // Inject the close notification on the real socket and make its
            // timer due. Do not sleep hoping to hit the retry window.
            Service.GetMethod("OnTransportClosed", Private).Invoke(null,
                new object[] { firstEpoch, Transport, "Play reconnect test" });
            var sent = Connection.MessagesSent;
            Service.GetField("_nextReconnectUtc", Private).SetValue(null, DateTime.MinValue);
            Service.GetMethod("Update", Private).Invoke(null, null);
            for (var frame = 0; frame < 3; frame++) yield return null;
            var held = Waiting(firstEpoch + 1, 1, sent);

            // Cover the second entry point too: a socket already dispatched
            // just before Play reports Connected during Play. Start it below
            // the timer gate to control ordering; the real transport calls back.
            var raced = false;
            if (held)
            {
                Service.GetMethod("BeginConnect", Private).Invoke(null, new object[] { true });
                deadline = EditorApplication.timeSinceStartup + 20;
                while (Connection.State == TeamForgeConnectionState.Connecting &&
                       EditorApplication.timeSinceStartup < deadline) yield return null;
                raced = !TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out var reason) &&
                    Connection.LastError == reason && Waiting(firstEpoch + 3, 2, sent);
            }

            yield return new ExitPlayMode();
            Assert.That(stayedConnected, Is.True, "The original connection must survive entry to Play.");
            Assert.That(held, Is.True, "A due retry must not open a socket during Play.");
            Assert.That(raced, Is.True, "A late socket must be retired without Hello or losing retry intent.");
            deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered, Is.True, Connection.LastError);
            Assert.That(Epoch, Is.EqualTo(firstEpoch + 4), "Only one socket should be opened after Play.");
            Assert.That(Connection.ConnectionId, Is.Not.EqualTo(firstId));
            Assert.That(Connection.ReconnectAttempt, Is.Zero);
        }

        private static bool Waiting(int epoch, int attempt, long sent) =>
            EditorApplication.isPlaying && Connection.State == TeamForgeConnectionState.Reconnecting &&
            Connection.ConnectionDesired && Transport == null && Epoch == epoch &&
            Connection.ReconnectAttempt == attempt && Connection.MessagesSent == sent;

        private static void SetOffers(bool property, bool structure, bool primitive)
        {
            Assert.That(Connection.TrySetComponentPropertySyncOptIn(property, out var error), Is.True, error);
            Assert.That(Connection.TrySetComponentStructureSyncOptIn(structure, out error), Is.True, error);
            Assert.That(Connection.TrySetPrimitiveTemplateSyncOptIn(primitive, out error), Is.True, error);
        }

        [UnityTearDown]
        public IEnumerator RestoreSettings()
        {
            if (_restore == null) yield break;
            if (EditorApplication.isPlaying || Application.isPlaying) yield return new ExitPlayMode();
            Connection.Disconnect();
            var deadline = EditorApplication.timeSinceStartup + 10;
            while (Connection.State == TeamForgeConnectionState.Disconnecting &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            var restore = _restore;
            _restore = null;
            restore();
        }
    }
}
