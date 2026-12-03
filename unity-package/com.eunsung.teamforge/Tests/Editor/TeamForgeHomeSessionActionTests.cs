using System;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHomeSessionActionTests
    {
        [TestCase(TeamForgeHostFlowState.Preflighting)]
        [TestCase(TeamForgeHostFlowState.AwaitingPublishConfirmation)]
        [TestCase(TeamForgeHostFlowState.Stopping)]
        public void HomeSessionActionsRespectHostTransitionsAndConfirmation(TeamForgeHostFlowState blockedState)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This in-memory fixture preserves an existing Host or connection.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var originalState = TeamForgeHostFlow.State;
            var confirmations = 0;
            var actions = 0;
            Action apply = () => actions++;
            try
            {
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(null, apply), Is.True,
                    "An idle saved-session action must run.");
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(() => { confirmations++; return true; }, apply),
                    Is.True, "An idle confirmed Invite action must run.");
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(() => { confirmations++; return false; }, apply),
                    Is.False, "Declining must never apply settings.");
                Assert.That(actions, Is.EqualTo(2));

                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(() =>
                {
                    confirmations++;
                    setHostState.Invoke(null, new object[] { blockedState });
                    return true;
                }, apply), Is.False, "A Host transition while confirmation is open must block application.");
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(null, apply), Is.False);
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(() => { confirmations++; return true; }, apply),
                    Is.False, "A stale Invite action must not even ask for confirmation while Host owns settings.");
                Assert.That(confirmations, Is.EqualTo(3));
                Assert.That(actions, Is.EqualTo(2));
            }
            finally
            {
                setHostState.Invoke(null, new object[] { originalState });
            }
        }
    }
}
