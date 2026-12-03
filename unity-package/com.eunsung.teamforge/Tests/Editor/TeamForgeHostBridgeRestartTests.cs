using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHostBridgeRestartTests
    {
        private const BindingFlags HostMembers = BindingFlags.Static | BindingFlags.NonPublic;
        private const string WorkspaceVariable = "TEAMFORGE_WORKSPACE_ROOT";
        private const string NodeVariable = "TEAMFORGE_NODE_PATH";
        private const string TokenVariable = "TEAMFORGE_AUTH_TOKEN";
        private static readonly Type Host = typeof(TeamForgeHostFlow);

        [Test]
        public async Task HostReusesMatchingBridgeAndOnlyReplacesAnIdleOwnerForChangedConfiguration()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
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
            var retiring = Host.GetField("_bridgeRetiring", HostMembers);
            var initialRetiring = retiring.GetValue(null);
            var setupFailed = Host.GetField("_bridgePipeSetupFailed", HostMembers);
            var initialSetup = setupFailed.GetValue(null);
            var reportedError = Host.GetField("_bridgeReportedStandardError", HostMembers);
            var initialReportedError = reportedError.GetValue(null);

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
                // No network or credential handling: the child only waits for
                // stdin EOF and leaves a non-secret marker before exiting.
                File.WriteAllText(script, "import { writeFileSync } from 'node:fs';\n" +
                    "process.stdin.on('end', () => writeFileSync(new URL('./eof-' + process.pid, import.meta.url), 'closed'));\n" +
                    "process.stdin.resume();\n");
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
                await EnsureBridgeAsync();
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Assert.That(first.HasExited, Is.False);
                Assert.That(File.Exists(firstEof), Is.False);

                ownsChildren.SetValue(null, true);
                settings.AuthenticationToken = changedFixtureValue;
                var refusal = Assert.ThrowsAsync<InvalidOperationException>(async () => await EnsureBridgeAsync());
                Assert.That(refusal.Message, Does.Contain("Confirm Stop"));
                Assert.That(bridgeField.GetValue(null), Is.SameAs(first));
                Assert.That(first.HasExited, Is.False);
                Assert.That(File.Exists(firstEof), Is.False, "An unconfirmed owner must not receive EOF.");

                // Model an already-confirmed Idle Stop, not a successful Stop itself.
                ownsChildren.SetValue(null, false);
                await EnsureBridgeAsync();
                var second = (Process)bridgeField.GetValue(null);
                Assert.That(second, Is.Not.Null);
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(second.Id, Is.Not.EqualTo(firstId));
                Assert.That(File.Exists(firstEof), Is.True, "The previous fixture must receive EOF before replacement.");
                Assert.That(second.StartInfo.EnvironmentVariables[TokenVariable] == changedFixtureValue, Is.True);
                await EnsureBridgeAsync();
                Assert.That(bridgeField.GetValue(null), Is.SameAs(second));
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
                    settings.AuthenticationToken = originalToken;
                    Environment.SetEnvironmentVariable(WorkspaceVariable, oldWorkspace);
                    Environment.SetEnvironmentVariable(NodeVariable, originalNode);
                    ownsChildren.SetValue(null, originalOwnership);
                    retiring.SetValue(null, initialRetiring);
                    setupFailed.SetValue(null, initialSetup);
                    reportedError.SetValue(null, initialReportedError);
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
            }
        }

        private static Task EnsureBridgeAsync() =>
            (Task)Host.GetMethod("EnsureBridgeForHostStartAsync", HostMembers).Invoke(null, null);
    }
}
