using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHostBridgeRestartTests
    {
        private const BindingFlags HostMembers = BindingFlags.Static | BindingFlags.NonPublic;
        private const string WorkspaceVariable = "TEAMFORGE_WORKSPACE_ROOT";
        private const string NodeVariable = "TEAMFORGE_NODE_PATH";
        private const string TokenVariable = "TEAMFORGE_AUTH_TOKEN";
        private static readonly Type Host = typeof(TeamForgeHostFlow);

        // After this PC slept, the Seed reads the whole Project again before it answers that it is ready.
        [Test]
        public void AHostThatIsNotReadyForAMomentIsNotGivenUp()
        {
            if (TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle) Assert.Ignore("This does not replace an existing Unity Host.");
            var failures = Host.GetField("_consecutiveHealthFailures", HostMembers);
            var since = Host.GetField("_healthFailingSince", HostMembers);
            var before = failures.GetValue(null);
            bool IsLost(double seconds) => (bool)Host.GetMethod("IsHealthLost", HostMembers).Invoke(null, new object[] { seconds });
            try
            {
                failures.SetValue(null, 0);
                for (var index = 0; index < 5; index++) Assert.That(IsLost(TeamForgeHostFlow.HostHealthRecoverySeconds), Is.False);
                since.SetValue(null, (double)since.GetValue(null) - TeamForgeHostFlow.HostHealthSilenceSeconds - 1.0);
                Assert.That(IsLost(TeamForgeHostFlow.HostHealthRecoverySeconds), Is.False);
                Assert.That(IsLost(TeamForgeHostFlow.HostHealthSilenceSeconds), Is.True, "One that does not answer at all is gone.");
                since.SetValue(null, (double)since.GetValue(null) - TeamForgeHostFlow.HostHealthRecoverySeconds);
                Assert.That(IsLost(TeamForgeHostFlow.HostHealthRecoverySeconds), Is.True);
            }
            finally { failures.SetValue(null, before); }
        }

        [Test]
        public async Task HostReusesMatchingBridgeAndOnlyReplacesAnIdleOwnerForChangedConfiguration()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
            var authenticationToken = Host.GetField("_bridgeAuthenticationToken", HostMembers);
            var setHostState = Host.GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            if (!Application.isBatchMode || bridgeField.GetValue(null) != null ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("This process fixture does not replace an existing Unity Host or connection.");

            var root = Path.Combine(Path.GetTempPath(), "teamforge-bridge-restart-" + Guid.NewGuid().ToString("N"));
            var script = Path.Combine(root, "project-peer", "src", "host-orchestrator-cli.mjs");
            var oldWorkspace = Environment.GetEnvironmentVariable(WorkspaceVariable);
            var originalNode = Environment.GetEnvironmentVariable(NodeVariable);
            var primaryCi = Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0;
            var settings = TeamForgeConnectionService.Settings;
            var originalToken = settings.AuthenticationToken;
            var ownsChildren = Host.GetField("_bridgeMayOwnChildren", HostMembers);
            var originalOwnership = ownsChildren.GetValue(null);
            var statusFields = Array.ConvertAll(new[] { "_detail", "_errorCode", "_diagnosticDetail",
                "_failureGeneration", "_lanDiagnosticGeneration", "_processOwnershipState", "_healthIdentity" },
                name => Host.GetField(name, HostMembers));
            var originalStatus = Array.ConvertAll(statusFields, field => field.GetValue(null));
            var routeFields = Array.ConvertAll(new[] { "_ownedHostControlAddress", "_ownedHostAdvertisedAddress",
                "_ownedHostListenHost", "_ownedHostProjectId", "_ownedHostSessionId", "_ownedHostRealtimePath" },
                name => typeof(TeamForgeConnectionService).GetField(name, HostMembers));
            var originalRoute = Array.ConvertAll(routeFields, field => field.GetValue(null));
            var retiring = Host.GetField("_bridgeRetiring", HostMembers);
            var initialRetiring = retiring.GetValue(null);
            var setupFailed = Host.GetField("_bridgePipeSetupFailed", HostMembers);
            var initialSetup = setupFailed.GetValue(null);
            var reportedError = Host.GetField("_bridgeReportedStandardError", HostMembers);
            var initialReportedError = reportedError.GetValue(null);
            var editorShuttingDown = Host.GetField("_editorShuttingDown", HostMembers);
            var initialEditorShuttingDown = editorShuttingDown.GetValue(null);

            try
            {
                string ciNode = null;
                if (primaryCi)
                {
                    ciNode = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..",
                        "test-results", "host-bridge-node", "node"));
                    Assert.That(File.Exists(ciNode), Is.True, "The CI Host bridge fixture needs the staged Node executable.");
                    Environment.SetEnvironmentVariable(NodeVariable, ciNode);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(script));
                // No network, credentials or OS services: the disposable child
                // acknowledges the fixture requests over its private pipe only.
                File.WriteAllText(script,
                    "import { writeFileSync } from 'node:fs';\n" +
                    "import { createInterface } from 'node:readline';\n" +
                    "const lines = createInterface({ input: process.stdin, terminal: false });\n" +
                    "let stopAttempts = 0; let lateCommit = null;\n" +
                    "lines.on('line', line => {\n" +
                    "  const { requestId, operation } = JSON.parse(line);\n" +
                    "  if (operation === 'commitHost') { lateCommit = requestId; return; }\n" +
                    "  if (operation === 'inspect') return;\n" +
                    "  if (operation !== 'stop') throw new Error('Unexpected fixture operation');\n" +
                    "  if (lateCommit !== null) {\n" +
                    "    process.stdout.write(JSON.stringify({ requestId: lateCommit, operation: 'commitHost', state: 'host_ready' }) + '\\n');\n" +
                    "    lateCommit = null;\n" +
                    "  }\n" +
                    "  const state = ++stopAttempts === 1 ? 'needs_action' : 'idle';\n" +
                    "  process.stdout.write(JSON.stringify({ requestId, operation: stopAttempts === 2 ? 'inspect' : operation, state }) + '\\n');\n" +
                    "});\n" +
                    "lines.on('close', () => writeFileSync(new URL('./eof-' + process.pid, import.meta.url), String(stopAttempts)));\n");
                Environment.SetEnvironmentVariable(WorkspaceVariable, root);
                TeamForgeRuntimeResolution resolution;
                try { resolution = TeamForgeRuntimeDiscovery.Resolve(); }
                catch (TeamForgeRuntimeException error) when (!primaryCi && error.Code == "runtime_version_unsupported")
                {
                    Assert.Ignore("The batch Editor does not have an independently installed Node 22/24.");
                    return;
                }
                if (!string.Equals(resolution.BridgePath, script,
                    Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    Assert.Ignore("The verified bundled runtime takes precedence over a disposable child fixture.");
                if (primaryCi)
                    Assert.That(resolution.NodeExecutable, Is.EqualTo(ciNode), "The fixture must use the pinned CI Node executable.");

                const string originalFixtureValue = "public-fixture-original";
                const string changedFixtureValue = "public-fixture-changed";
                settings.AuthenticationToken = originalFixtureValue;
                if (settings.EffectiveAuthenticationToken != originalFixtureValue)
                    Assert.Ignore("An existing Test Lab override controls effective settings.");

                await EnsureBridgeAsync();
                var first = (Process)bridgeField.GetValue(null);
                Assert.That(first, Is.Not.Null);
                var firstId = first.Id;
                var firstEof = Path.Combine(Path.GetDirectoryName(script), "eof-" + firstId);
                Assert.That(first.StartInfo.EnvironmentVariables[TokenVariable] == originalFixtureValue, Is.True);
                Assert.That(authenticationToken.GetValue(null), Is.EqualTo(originalFixtureValue),
                    "The bridge must record the exact effective token it inherited.");
                await EnsureBridgeAsync();
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Assert.That(first.HasExited, Is.False);
                Assert.That(File.Exists(firstEof), Is.False);

                await ExpectAsync<TimeoutException>(() => RequestFixtureAsync("inspect", 80));
                Assert.That(ownsChildren.GetValue(null), Is.False, "An inspect reply timeout does not establish child ownership.");
                Assert.That(TeamForgeHostFlow.MustConfirmTimedOutStart, Is.False);
                var commitTimeout = await ExpectAsync<TeamForgeRuntimeException>(() => RequestFixtureAsync("commitHost", 80));
                Assert.That(commitTimeout.Code, Is.EqualTo("host_commit_reply_timeout"));
                var recovery = TeamForgeRecoveryUx.FromStableCode(commitTimeout.Code);
                Assert.That(recovery.Message, Does.Contain("Use Stop").And.Contain("does not confirm a Coordinator"));
                Assert.That(ownsChildren.GetValue(null), Is.True, "A missing commit reply cannot clear child ownership.");
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Host.GetMethod("SetState", HostMembers).Invoke(null, new object[] {
                    TeamForgeHostFlowState.NeedsAction, recovery.Message, commitTimeout.Code, commitTimeout.Message,
                });
                Assert.That(TeamForgeHostFlow.MustConfirmTimedOutStart, Is.True,
                    "Both Home and Test Lab must direct the user to the original Host instead of a new start.");
                var testLab = ScriptableObject.CreateInstance<TeamForgeTestLabWindow>();
                try
                {
                    const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
                    var status = new Label();
                    typeof(TeamForgeTestLabWindow).GetField("_twoPcStatus", instance).SetValue(testLab, status);
                    typeof(TeamForgeTestLabWindow).GetMethod("StartTwoPcHost", instance).Invoke(testLab, null);
                    Assert.That(status.text, Is.EqualTo(recovery.Message),
                        "Test Lab must not announce a publish review that will not start.");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(testLab);
                }
                TeamForgeHostFlow.StartCollaboration();
                Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.NeedsAction));
                Assert.That(TeamForgeHostFlow.ErrorCode, Is.EqualTo(commitTimeout.Code));
                Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.True,
                    "Same-settings retry preserves the original unconfirmed-start guidance and still offers Stop.");
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                settings.AuthenticationToken = changedFixtureValue;
                var refusal = await ExpectAsync<InvalidOperationException>(EnsureBridgeAsync);
                Assert.That(refusal.Message, Does.Contain("Confirm Stop"));
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Assert.That(first.HasExited, Is.False);
                Assert.That(File.Exists(firstEof), Is.False, "An unconfirmed owner must not receive EOF.");

                // Use the production startup-refusal cleanup against the same
                // disposable bridge. Its first Stop is non-idle and a late
                // Commit result must not displace the startup refusal.
                const string startupReason = "The signed Collaboration Invite was missing.";
                for (var index = 0; index < routeFields.Length; index++)
                    routeFields[index].SetValue(null, "fixture-route-" + index);
                await CleanupRejectedStartAsync(startupReason, previousSessionArchived: false);
                Assert.That(TeamForgeHostFlow.Detail, Does.Not.Contain("archived"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Not.Contain("archived"));
                Assert.That(ownsChildren.GetValue(null), Is.True,
                    "The late Commit reply and a non-idle Stop cannot prove the runtime stopped.");
                Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.NeedsAction));
                Assert.That(TeamForgeHostFlow.ErrorCode, Is.EqualTo("host_needs_action"));
                Assert.That(TeamForgeHostFlow.Detail, Does.Contain(startupReason).And.Contain("Stop was not confirmed"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Contain("host_stop_unconfirmed"));
                Assert.That(TeamForgeHostFlow.ProcessOwnershipState, Is.EqualTo("owned_runtime_cleanup_unconfirmed"));
                Assert.That(TeamForgeHostFlow.HasCollaborationInvite, Is.False);
                foreach (var routeField in routeFields)
                    Assert.That(routeField.GetValue(null), Is.EqualTo(string.Empty), routeField.Name);
                Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.True,
                    "Home must allow a retry when the original owner can still acknowledge Stop.");
                setupFailed.SetValue(null, true);
                Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.False,
                    "Home must not offer a retry through an unusable pipe.");
                try
                {
                    await CleanupRejectedStartAsync(startupReason, previousSessionArchived: true);
                    Assert.That(TeamForgeHostFlow.Detail, Does.Contain("archived, not deleted"));
                    Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Contain("will not automatically reopen"));
                    Assert.That(ownsChildren.GetValue(null), Is.True);
                    Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                    Assert.That(File.Exists(firstEof), Is.False);
                    Assert.That(TeamForgeHostFlow.Detail,
                        Does.Contain(startupReason).And.Contain("Stop was not confirmed"));
                    Assert.That(TeamForgeHostFlow.DiagnosticDetail,
                        Does.Contain("The Host Stop request failed (TeamForgeRuntimeException)."));
                }
                finally { setupFailed.SetValue(null, false); }
                refusal = await ExpectAsync<InvalidOperationException>(EnsureBridgeAsync);
                Assert.That(refusal.Message, Does.Contain("Confirm Stop"));
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Assert.That(File.Exists(firstEof), Is.False);

                await CleanupRejectedStartAsync(startupReason, previousSessionArchived: false);
                Assert.That(TeamForgeHostFlow.Detail, Does.Not.Contain("archived"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Not.Contain("archived"));
                Assert.That(ownsChildren.GetValue(null), Is.True, "An idle reply to another operation is not a Stop.");
                Assert.That(TeamForgeHostFlow.Detail, Does.Contain(startupReason).And.Contain("Stop was not confirmed"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Contain("host_stop_unconfirmed"));
                await CleanupRejectedStartAsync(startupReason, previousSessionArchived: true);
                Assert.That(TeamForgeHostFlow.Detail, Does.Contain("archived, not deleted").And.Contain("will not automatically reopen"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Contain("archived, not deleted"));
                Assert.That(ownsChildren.GetValue(null), Is.False, "The original bridge confirmed Idle.");
                Assert.That(TeamForgeHostFlow.Detail, Does.Contain(startupReason).And.Contain("confirmed Stop"));
                Assert.That(TeamForgeHostFlow.DiagnosticDetail, Does.Not.Contain("host_stop_unconfirmed"));
                Assert.That(TeamForgeHostFlow.ProcessOwnershipState, Is.EqualTo("idle"));
                Assert.That(TeamForgeHostFlow.MustConfirmTimedOutStart, Is.False,
                    "Confirmed Idle removes the gate even before stale UI text is cleared.");
                Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.False,
                    "After Stop is acknowledged, no owned children remain for a retry.");
                await EnsureBridgeAsync();
                var second = (Process)bridgeField.GetValue(null);
                Assert.That(second, Is.Not.Null);
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(second.Id, Is.Not.EqualTo(firstId));
                Assert.That(File.Exists(firstEof), Is.True, "The previous fixture must receive EOF before replacement.");
                Assert.That(second.StartInfo.EnvironmentVariables[TokenVariable] == changedFixtureValue, Is.True);
                Assert.That(authenticationToken.GetValue(null), Is.EqualTo(changedFixtureValue),
                    "The replacement bridge must record its own effective token, not the retired one.");
                await EnsureBridgeAsync();
                Assert.That(bridgeField.GetValue(null), Is.SameAs(second));

                // Exercise the exact Editor shutdown callback on a live, owned
                // bridge without actually quitting or reloading this Editor.
                var secondEof = Path.Combine(Path.GetDirectoryName(script), "eof-" + second.Id);
                ownsChildren.SetValue(null, true);
                Assert.That(second.HasExited, Is.False);
                Assert.That(File.Exists(secondEof), Is.False);
                Assert.That(Host.GetField("_checkpointContext", HostMembers).GetValue(null), Is.Null);
                Assert.That(Host.GetField("_checkpointPreviewCancellation", HostMembers).GetValue(null), Is.Null);
                Assert.That(TeamForgeHostFlow.CheckpointPreviewState, Is.EqualTo(TeamForgeCheckpointPreviewState.Idle));
                Assert.That(TeamForgeHostFlow.CheckpointPreviewResult, Is.Null);
                Host.GetMethod("StopForEditorShutdown", HostMembers).Invoke(null, null);
                // Editor shutdown asks once for a cooperative Stop and then releases
                // the owned Process and readers as soon as that exit is observed. A
                // live owner is never disposed, so only wait for it when one remains.
                var stillOwned = (Process)bridgeField.GetValue(null);
                if (stillOwned != null)
                {
                    Assert.That(stillOwned, Is.SameAs(second),
                        "Editor shutdown must never replace or dispose a live owned bridge.");
                    Assert.That(second.WaitForExit(5000), Is.True, "The cooperative bridge fixture did not exit after EOF.");
                    Assert.That(second.ExitCode, Is.Zero);
                    Assert.That((bool)Host.GetMethod("TryRetireBridgeAfterExit", HostMembers)
                            .Invoke(null, new object[] { second, 5000 }), Is.True,
                        "A proven exited bridge must be retired with bounded teardown.");
                }
                Assert.That(bridgeField.GetValue(null), Is.Null,
                    "Editor shutdown must release the owned Process and both pipe handles.");
                Assert.That(authenticationToken.GetValue(null), Is.Null,
                    "A retired bridge must not retain the token it was started with.");
                Assert.That(File.Exists(secondEof), Is.True, "The second bridge must observe EOF after Editor shutdown.");
                Assert.That(File.ReadAllText(secondEof), Is.EqualTo("1"),
                    "The owned fixture must consume one Stop frame before receiving EOF.");
            }
            finally
            {
                try
                {
                    if (bridgeField.GetValue(null) is Process owned)
                    {
                        Host.GetMethod("CloseBridgeInput", HostMembers).Invoke(null, new object[] { owned });
                        if (!owned.WaitForExit(2000))
                        {
                            owned.Kill();
                            if (!owned.WaitForExit(2000))
                                throw new TimeoutException("The disposable Host bridge fixture did not exit.");
                        }
                        Host.GetMethod("RetireBridge", HostMembers).Invoke(null, new object[] { owned });
                    }
                }
                finally
                {
                    setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
                    for (var index = 0; index < statusFields.Length; index++)
                        statusFields[index].SetValue(null, originalStatus[index]);
                    for (var index = 0; index < routeFields.Length; index++)
                        routeFields[index].SetValue(null, originalRoute[index]);
                    settings.AuthenticationToken = originalToken;
                    Environment.SetEnvironmentVariable(WorkspaceVariable, oldWorkspace);
                    Environment.SetEnvironmentVariable(NodeVariable, originalNode);
                    ownsChildren.SetValue(null, originalOwnership);
                    retiring.SetValue(null, initialRetiring);
                    setupFailed.SetValue(null, initialSetup);
                    reportedError.SetValue(null, initialReportedError);
                    editorShuttingDown.SetValue(null, initialEditorShuttingDown);
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
            }
        }

        [TestCase("")]
        [TestCase("write")]
        [TestCase("flush")]
        public void EditorShutdownAttemptsToCloseInputEvenWhenStopWriteOrFlushFails(string failedStage)
        {
            const string message = "{\"requestId\":\"fixture-stop\",\"operation\":\"stop\",\"arguments\":{}}";
            var method = Host.GetMethod("WriteAndCloseEditorShutdownInput", HostMembers);
            Assert.That(method, Is.Not.Null);
            var input = new RecordingShutdownInput(failedStage);

            if (failedStage.Length == 0)
            {
                method.Invoke(null, new object[] { input, message });
            }
            else
            {
                var failure = Assert.Throws<TargetInvocationException>(() =>
                    method.Invoke(null, new object[] { input, message }));
                Assert.That(failure.InnerException, Is.TypeOf<IOException>());
            }

            Assert.That(input.WrittenLine, Is.EqualTo(failedStage == "write" ? null : message));
            Assert.That(input.FlushCount, Is.EqualTo(failedStage == "write" ? 0 : 1));
            Assert.That(input.CloseCount, Is.EqualTo(1));
        }

        [Test]
        public void EnsureBridgeRefusesToReuseTheOwnerWhenEffectiveAuthenticationChanged()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
            var tokenField = Host.GetField("_bridgeAuthenticationToken", HostMembers);
            var responseFailure = Host.GetField("_bridgeResponseFailure", HostMembers);
            var pipeSetupFailed = Host.GetField("_bridgePipeSetupFailed", HostMembers);
            var retiring = Host.GetField("_bridgeRetiring", HostMembers);
            var editorShuttingDown = Host.GetField("_editorShuttingDown", HostMembers);
            var previousBridge = bridgeField.GetValue(null);
            var previousToken = tokenField.GetValue(null);
            var previousResponseFailure = responseFailure.GetValue(null);
            var previousSetupFailed = pipeSetupFailed.GetValue(null);
            var previousRetiring = retiring.GetValue(null);
            var previousEditorShuttingDown = editorShuttingDown.GetValue(null);
            var settings = TeamForgeConnectionService.Settings;
            var previousSettingsToken = settings.AuthenticationToken;
            var live = Process.GetCurrentProcess();
            try
            {
                if (previousBridge != null)
                    Assert.Ignore("This process fixture cannot stand in for a live Host bridge.");
                const string originalFixtureValue = "public-fixture-original";
                settings.AuthenticationToken = originalFixtureValue;
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                if (settings.EffectiveAuthenticationToken != originalFixtureValue)
                    Assert.Ignore("An existing Test Lab override controls effective settings.");
                responseFailure.SetValue(null, null);
                pipeSetupFailed.SetValue(null, false);
                retiring.SetValue(null, false);
                editorShuttingDown.SetValue(null, false);
                bridgeField.SetValue(null, live);
                tokenField.SetValue(null, originalFixtureValue);

                // The bridge itself carries no check: reuse is bound to the token
                // snapshot, so a caller that skips the rotation helper still fails closed.
                Host.GetMethod("EnsureBridge", HostMembers).Invoke(null, null);
                Assert.That(bridgeField.GetValue(null), Is.SameAs(live));

                settings.AuthenticationToken = "public-fixture-regenerated";
                var refusal = Assert.Throws<TargetInvocationException>(() =>
                    Host.GetMethod("EnsureBridge", HostMembers).Invoke(null, null));
                Assert.That(refusal.InnerException, Is.TypeOf<InvalidOperationException>());
                Assert.That(refusal.InnerException.Message, Does.Contain("Confirm Stop"));
                Assert.That(bridgeField.GetValue(null), Is.SameAs(live),
                    "A refused reuse must keep the existing owner, not drop it.");

                // A Guest handoff installs a one-shot credential as the effective
                // token; the Host bridge that inherited its own code cannot be reused.
                settings.AuthenticationToken = string.Empty;
                Assert.That(TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                    "public-fixture-guest", out var guestError), Is.True, guestError);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("public-fixture-guest"));
                refusal = Assert.Throws<TargetInvocationException>(() =>
                    Host.GetMethod("EnsureBridge", HostMembers).Invoke(null, null));
                Assert.That(refusal.InnerException.Message, Does.Contain("Confirm Stop"));
                Assert.That(bridgeField.GetValue(null), Is.SameAs(live));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.AuthenticationToken = previousSettingsToken;
                bridgeField.SetValue(null, previousBridge);
                tokenField.SetValue(null, previousToken);
                responseFailure.SetValue(null, previousResponseFailure);
                pipeSetupFailed.SetValue(null, previousSetupFailed);
                retiring.SetValue(null, previousRetiring);
                editorShuttingDown.SetValue(null, previousEditorShuttingDown);
                live.Dispose();
            }
        }

        [Test]
        public void BoundedEditorTeardownKeepsALiveOwnerAndReleasesAProvenExit()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
            var tokenField = Host.GetField("_bridgeAuthenticationToken", HostMembers);
            var outputField = Host.GetField("_bridgeOutput", HostMembers);
            var errorField = Host.GetField("_bridgeError", HostMembers);
            var editorShuttingDown = Host.GetField("_editorShuttingDown", HostMembers);
            var previousBridge = bridgeField.GetValue(null);
            var previousToken = tokenField.GetValue(null);
            var previousOutput = outputField.GetValue(null);
            var previousError = errorField.GetValue(null);
            var previousEditorShuttingDown = editorShuttingDown.GetValue(null);
            var live = Process.GetCurrentProcess();
            var stdout = new MemoryStream();
            var stderr = new MemoryStream();
            try
            {
                if (previousBridge != null)
                    Assert.Ignore("This process fixture cannot stand in for a live Host bridge.");
                bridgeField.SetValue(null, live);
                tokenField.SetValue(null, "public-fixture-token");

                // A live child keeps the owned Process, its readers and the recorded
                // token: Editor shutdown must not dispose what it cannot prove exited.
                Assert.That((bool)Host.GetMethod("TryRetireBridgeAfterExit", HostMembers)
                    .Invoke(null, new object[] { live, 0 }), Is.False);
                Assert.That(bridgeField.GetValue(null), Is.SameAs(live));
                Assert.That(tokenField.GetValue(null), Is.EqualTo("public-fixture-token"));

                // A start that failed before Start() owns no OS child; Editor
                // shutdown must still release the Process and both redirected readers.
                var neverStarted = new Process();
                outputField.SetValue(null, new StreamReader(stdout));
                errorField.SetValue(null, new StreamReader(stderr));
                bridgeField.SetValue(null, neverStarted);
                Host.GetMethod("StopForEditorShutdown", HostMembers).Invoke(null, null);

                Assert.That(bridgeField.GetValue(null), Is.Null,
                    "Editor shutdown must release a Process that owns no live child.");
                Assert.That(tokenField.GetValue(null), Is.Null,
                    "A retired bridge must not retain the token it was started with.");
                Assert.That(stdout.CanRead, Is.False, "The redirected stdout pipe must be disposed.");
                Assert.That(stderr.CanRead, Is.False, "The redirected stderr pipe must be disposed.");
            }
            finally
            {
                bridgeField.SetValue(null, previousBridge);
                tokenField.SetValue(null, previousToken);
                outputField.SetValue(null, previousOutput);
                errorField.SetValue(null, previousError);
                editorShuttingDown.SetValue(null, previousEditorShuttingDown);
                live.Dispose();
                if (stdout.CanRead) stdout.Dispose();
                if (stderr.CanRead) stderr.Dispose();
            }
        }

        private sealed class RecordingShutdownInput : StringWriter
        {
            private readonly string _failedStage;
            internal string WrittenLine { get; private set; }
            internal int FlushCount { get; private set; }
            internal int CloseCount { get; private set; }

            internal RecordingShutdownInput(string failedStage) { _failedStage = failedStage; }

            public override void WriteLine(string value)
            {
                if (_failedStage == "write") throw new IOException("Fixture write failure.");
                WrittenLine = value;
                base.WriteLine(value);
            }

            public override void Flush()
            {
                FlushCount++;
                if (_failedStage == "flush") throw new IOException("Fixture flush failure.");
                base.Flush();
            }

            public override void Close()
            {
                CloseCount++;
                base.Close();
            }
        }

        // Let the Editor's main-thread synchronization context advance while
        // the request timeout or bridge continuation is pending.
        private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
        {
            Exception failure = null;
            try { await action(); }
            catch (Exception exception) { failure = exception; }
            Assert.That(failure, Is.TypeOf<T>());
            return (T)failure;
        }

        private static Task CleanupRejectedStartAsync(string reason, bool previousSessionArchived) =>
            (Task)Host.GetMethod("StopAfterInvalidHostReadyAsync", HostMembers)
                .Invoke(null, new object[] { reason, previousSessionArchived });

        private static Task RequestFixtureAsync(string operation, int milliseconds)
        {
            var argumentsType = Host.GetNestedType("Arguments", BindingFlags.NonPublic);
            Assert.That(argumentsType, Is.Not.Null, "The fixture must send the real Host request type.");
            return (Task)Host.GetMethod("SendAsync", HostMembers).Invoke(null,
                new[] { operation, Activator.CreateInstance(argumentsType, nonPublic: true), (object)milliseconds });
        }

        private static Task EnsureBridgeAsync() =>
            (Task)Host.GetMethod("EnsureBridgeForHostStartAsync", HostMembers).Invoke(null, null);
    }
}
