using System;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHomeSessionActionTests
    {
        [TestCase(TeamForgeHostFlowState.Preflighting, false)]
        [TestCase(TeamForgeHostFlowState.Ready, false)]
        [TestCase(TeamForgeHostFlowState.Stopping, false)]
        [TestCase(TeamForgeHostFlowState.Idle, true)]
        public void StaleLanMenuSelectionDoesNotCommitAndIdleSelectionPreservesPort(
            TeamForgeHostFlowState blockedState, bool reconnectDesired)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var connectionDesired = typeof(TeamForgeConnectionService).GetField("_connectionDesired",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            const string configured = "http://127.0.0.1:6021";
            const string selected = "192.168.10.25";
            var applied = new System.Collections.Generic.List<string>();
            // Capture while idle, as the picker does, then invoke only after the state changes.
            Func<bool> queuedSelection = () =>
            {
                var result = TeamForgeHomeWindow.TrySelectHostLanAddress(configured, selected, applied.Add, out var error);
                Assert.That(error, Is.Empty);
                return result;
            };

            try
            {
                setHostState.Invoke(null, new object[] { blockedState });
                connectionDesired.SetValue(null, reconnectDesired);
                Assert.That(queuedSelection(), Is.False);
                Assert.That(applied, Is.Empty);

                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
                connectionDesired.SetValue(null, false);
                Assert.That(queuedSelection(), Is.True);
                Assert.That(TeamForgeHomeWindow.TrySelectHostLanAddress("invalid", selected, applied.Add, out var recoveryError), Is.True);
                Assert.That(recoveryError, Is.Empty);
                Assert.That(TeamForgeHomeWindow.TrySelectHostLanAddress(configured, "invalid", applied.Add, out var selectionError), Is.False);
                Assert.That(selectionError, Is.Not.Empty);
                Assert.That(applied, Is.EqualTo(new[] { "http://192.168.10.25:6021", "http://192.168.10.25:5080" }));
            }
            finally
            {
                connectionDesired.SetValue(null, false);
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
            }
        }

        [TestCase(TeamForgeHostFlowState.Preflighting)]
        [TestCase(TeamForgeHostFlowState.Ready)]
        [TestCase(TeamForgeHostFlowState.Stopping)]
        public void HostCodeGenerationCannotCommitAfterOwnershipChangesDuringConfirmation(
            TeamForgeHostFlowState blockedState)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This test preserves any ongoing collaboration.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var originalState = TeamForgeHostFlow.State;
            var confirmations = 0;
            var applied = 0;
            Action<string> apply = code =>
            {
                Assert.That(string.IsNullOrWhiteSpace(code), Is.False);
                applied++;
            };
            try
            {
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(true, null, apply), Is.False);
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(true,
                    () => { confirmations++; return false; }, apply), Is.False);
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(true,
                    () =>
                    {
                        confirmations++;
                        setHostState.Invoke(null, new object[] { blockedState });
                        return true;
                    }, apply), Is.False);
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(false, null, apply), Is.False);
                Assert.That(applied, Is.Zero);
                Assert.That(confirmations, Is.EqualTo(2));

                setHostState.Invoke(null, new object[] { originalState });
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(false,
                    () => throw new InvalidOperationException("A first-time generation must not prompt."), apply), Is.True);
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(true,
                    () => { confirmations++; return true; }, apply), Is.True);
                Assert.That(applied, Is.EqualTo(2));
                Assert.That(confirmations, Is.EqualTo(3));
            }
            finally
            {
                setHostState.Invoke(null, new object[] { originalState });
            }
        }

        [TestCase(TeamForgeHostFlowState.Preflighting)]
        [TestCase(TeamForgeHostFlowState.AwaitingPublishConfirmation)]
        [TestCase(TeamForgeHostFlowState.Stopping)]
        public void SceneSaveAndOpenCallbacksCannotApplyJoinSettingsDuringHostTransitions(TeamForgeHostFlowState blockedState)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This in-memory fixture preserves an existing Host or connection.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var originalState = TeamForgeHostFlow.State;
            var opened = 0;
            var committed = 0;
            Action changeHostState = () => setHostState.Invoke(null, new object[] { blockedState });
            Func<bool> canContinue = TeamForgeHomeWindow.CanEditConnectionConfiguration;
            try
            {
                Assert.That(TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                    () => false, canContinue, () => opened++, out _, out var failureCode), Is.False);
                Assert.That(failureCode, Is.EqualTo("scene_open_cancelled"));

                Assert.That(TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                    () => { changeHostState(); return true; }, canContinue, () => opened++, out _, out failureCode),
                    Is.False, "The Scene must stay closed if Host takes ownership during the save prompt.");
                Assert.That(failureCode, Is.EqualTo("scene_open_cancelled"));
                Assert.That(opened, Is.Zero);

                setHostState.Invoke(null, new object[] { originalState });
                Assert.That(TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                    () => true, canContinue, () => { opened++; changeHostState(); }, out _, out _), Is.True);
                Assert.That(TeamForgeJoinCode.TryCommitJoinSettings(
                    canContinue, () => committed++, out _, out failureCode),
                    Is.False, "A callback during Scene opening must not let a stale join write settings.");
                Assert.That(failureCode, Is.EqualTo("collaboration_already_connected"));
                Assert.That(opened, Is.EqualTo(1));
                Assert.That(committed, Is.Zero);

                setHostState.Invoke(null, new object[] { originalState });
                Assert.That(TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                    () => true, canContinue, () => opened++, out _, out _), Is.True);
                Assert.That(TeamForgeJoinCode.TryCommitJoinSettings(
                    canContinue, () => committed++, out _, out _), Is.True);
                Assert.That(opened, Is.EqualTo(2));
                Assert.That(committed, Is.EqualTo(1));
            }
            finally
            {
                setHostState.Invoke(null, new object[] { originalState });
            }
        }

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
