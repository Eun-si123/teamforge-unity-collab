using NUnit.Framework;
using UnityEngine.UIElements;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHomeDelayedConfigurationTests
    {
        [TestCase(TeamForgeHostFlowState.Preflighting, false)]
        [TestCase(TeamForgeHostFlowState.Ready, false)]
        [TestCase(TeamForgeHostFlowState.Stopping, false)]
        [TestCase(TeamForgeHostFlowState.Idle, true)]
        [Category("Trial")] public void LateHomeEditRestoresTheSavedFieldWithoutCommitting(
            TeamForgeHostFlowState hostState, bool reconnectDesired)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var connectionDesired = typeof(TeamForgeConnectionService).GetField("_connectionDesired",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var field = new TextField { isDelayed = true, value = "saved-session" };
            var saved = field.value;
            var commits = 0;
            void Commit(string value)
            {
                saved = value;
                commits++;
            }

            try
            {
                setHostState.Invoke(null, new object[] { hostState });
                connectionDesired.SetValue(null, reconnectDesired);
                field.SetValueWithoutNotify("late-session");
                TeamForgeHomeWindow.ApplyDelayedConfigurationEdit(field, () => saved, Commit, field.value);
                Assert.That(field.value, Is.EqualTo("saved-session"));
                Assert.That(saved, Is.EqualTo("saved-session"));
                Assert.That(commits, Is.Zero);

                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
                connectionDesired.SetValue(null, false);
                field.SetValueWithoutNotify("next-session");
                TeamForgeHomeWindow.ApplyDelayedConfigurationEdit(field, () => saved, Commit, field.value);
                Assert.That(field.value, Is.EqualTo("next-session"));
                Assert.That(saved, Is.EqualTo("next-session"));
                Assert.That(commits, Is.EqualTo(1));
            }
            finally
            {
                connectionDesired.SetValue(null, false);
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
            }
        }

        [Test]
        [Category("Trial")] public void AdvancedReflectsHomeNameChangesWithoutReplacingAnActiveEdit()
        {
            var name = new TextField("User Name") { isDelayed = true, value = "Before" };
            var saved = "After";
            var writes = 0;
            name.RegisterValueChangedCallback(_ => writes++);

            TeamForgeWindow.RefreshConfigurationField(name, () => saved, true, null);
            Assert.That(name.value, Is.EqualTo("After"));

            saved = "Changed in Collaboration";
            TeamForgeWindow.RefreshConfigurationField(name, () => saved, true, name);
            TeamForgeWindow.RefreshConfigurationField(name, () => saved, true, name.labelElement);
            Assert.That(name.value, Is.EqualTo("After"));
            TeamForgeWindow.RefreshConfigurationField(name, () => saved, true, new TextField());
            Assert.That(name.value, Is.EqualTo(saved));

            saved = "Locked";
            TeamForgeWindow.RefreshConfigurationField(name, () => saved, false, name);
            Assert.That(name.enabledSelf, Is.False);
            Assert.That(name.value, Is.EqualTo(saved));
            Assert.That(writes, Is.Zero);
        }

        [TestCase(TeamForgeConnectionState.Connecting)]
        [TestCase(TeamForgeConnectionState.Handshaking)]
        [TestCase(TeamForgeConnectionState.Connected)]
        [TestCase(TeamForgeConnectionState.Reconnecting)]
        [TestCase(TeamForgeConnectionState.Disconnecting)]
        [Category("Trial")] public void DelayedEditsInBothWindowsKeepTheExistingTargetWhileConnectionOwnsIt(
            TeamForgeConnectionState connectionState)
        {
            var originalState = TeamForgeConnectionService.State;
            if (originalState != TeamForgeConnectionState.Disconnected ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var setState = typeof(TeamForgeConnectionService)
                .GetProperty(nameof(TeamForgeConnectionService.State)).GetSetMethod(true);
            var home = new TextField { isDelayed = true, value = "current-home-session" };
            var advanced = new TextField { isDelayed = true, value = "current-advanced-session" };
            var savedHome = home.value;
            var savedAdvanced = advanced.value;
            var homeCommits = 0;
            var advancedWrites = 0;
            var advancedSaves = 0;

            void DeliverPendingEdits(string value)
            {
                home.SetValueWithoutNotify(value);
                advanced.SetValueWithoutNotify(value);
                TeamForgeHomeWindow.ApplyDelayedConfigurationEdit(home, () => savedHome,
                    next => { savedHome = next; homeCommits++; }, home.value);
                TeamForgeWindow.ApplyConfigurationEdit(advanced, () => savedAdvanced,
                    next => { savedAdvanced = next; advancedWrites++; },
                    () => advancedSaves++, advanced.value);
            }

            try
            {
                // Only change lifecycle state. No real connection, automatic
                // reconnect request, Host transition or settings write is involved.
                setState.Invoke(null, new object[] { connectionState });
                DeliverPendingEdits("stale-session");
                Assert.That(savedHome, Is.EqualTo("current-home-session"));
                Assert.That(savedAdvanced, Is.EqualTo("current-advanced-session"));
                Assert.That(home.value, Is.EqualTo(savedHome));
                Assert.That(advanced.value, Is.EqualTo(savedAdvanced));
                Assert.That(homeCommits, Is.Zero);
                Assert.That(advancedWrites, Is.Zero);
                Assert.That(advancedSaves, Is.Zero);

                setState.Invoke(null, new object[] { originalState });
                DeliverPendingEdits("next-session");
                Assert.That(savedHome, Is.EqualTo("next-session"));
                Assert.That(savedAdvanced, Is.EqualTo("next-session"));
                Assert.That(home.value, Is.EqualTo(savedHome));
                Assert.That(advanced.value, Is.EqualTo(savedAdvanced));
                Assert.That(homeCommits, Is.EqualTo(1));
                Assert.That(advancedWrites, Is.EqualTo(1));
                Assert.That(advancedSaves, Is.EqualTo(1));
            }
            finally
            {
                setState.Invoke(null, new object[] { originalState });
            }
        }
    }
}
