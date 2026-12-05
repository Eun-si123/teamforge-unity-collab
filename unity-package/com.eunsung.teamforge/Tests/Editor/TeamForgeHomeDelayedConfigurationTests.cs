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
        public void LateHomeEditRestoresTheSavedFieldWithoutCommitting(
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
    }
}
