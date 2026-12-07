using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor.PackageManager;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // Covers the two halves of issue #663 that can be regression-tested without a
    // GUI Editor reload: the private runtime record that carries the reattach
    // identity, and the authenticated loopback control channel that lets a new
    // Editor domain reattach to the *same* owned Coordinator/Seed.
    public sealed class TeamForgeHostRetainedRuntimeTests
    {
        private const string Secret = "fixture-control-secret-0123456789abcdefghij";
        private const BindingFlags HostMembers = BindingFlags.Static | BindingFlags.NonPublic;

        [Test]
        public void RuntimeRecordRoundTripsAndRejectsForeignOrTamperedRecords()
        {
            var root = NewRoot();
            try
            {
                var record = CreateRecord();
                Assert.That(TeamForgeHostRuntimeRecordStore.TryWrite(root, record, out var writeError), Is.True, writeError);
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out var loaded, out var readError), Is.True, readError);
                Assert.That(loaded.bridgePid, Is.EqualTo(record.bridgePid));
                Assert.That(loaded.controlPort, Is.EqualTo(record.controlPort));
                Assert.That(loaded.controlSecret, Is.EqualTo(Secret));
                Assert.That(loaded.protocol, Is.EqualTo(TeamForgeHostRuntimeRecordStore.ControlProtocol));
                Assert.That(loaded.schemaVersion, Is.EqualTo(TeamForgeHostRuntimeRecordStore.SchemaVersion));
                Assert.That(loaded.projectRootHash, Is.EqualTo(TeamForgeHostRuntimeRecordStore.RootHash(root)));
                Assert.That(loaded.savedAtUnixMs, Is.GreaterThan(0));

                // A record written for another Project must never be adopted.
                var otherRoot = NewRoot();
                try
                {
                    Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(otherRoot, out _, out var foreignError), Is.False);
                    Assert.That(foreignError, Is.Empty, "A missing record is not an error.");
                    var foreignPath = TeamForgeHostRuntimeRecordStore.RecordPath(otherRoot);
                    Directory.CreateDirectory(Path.GetDirectoryName(foreignPath));
                    File.Copy(TeamForgeHostRuntimeRecordStore.RecordPath(root), foreignPath);
                    Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(otherRoot, out _, out var adoptedError), Is.False);
                    Assert.That(adoptedError, Does.Contain("different Project"));
                }
                finally
                {
                    DeleteRoot(otherRoot);
                }

                // Tampering must be detected from the file itself: a written record
                // is always normalized to this build's schema and Project hash.
                var path = TeamForgeHostRuntimeRecordStore.RecordPath(root);
                Assert.That(TeamForgeHostRuntimeRecordStore.TryWrite(root, CreateRecord(), out _), Is.True);
                var original = File.ReadAllText(path);

                File.WriteAllText(path, ReplaceRequired(original, "\"controlSecret\":\"" + Secret + "\"",
                    "\"controlSecret\":\"too-short\""));
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out _, out var secretError), Is.False);
                Assert.That(secretError, Does.Contain("control secret"));

                File.WriteAllText(path, ReplaceRequired(original, "teamforge-host-control-v1", "teamforge-host-control-v0"));
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out _, out var protocolError), Is.False);
                Assert.That(protocolError, Does.Contain("control protocol"));

                File.WriteAllText(path, ReplaceRequired(original, "\"controlPort\":" + 45678, "\"controlPort\":0"));
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out _, out var portError), Is.False);
                Assert.That(portError, Does.Contain("control identity"));

                File.WriteAllText(path, "not-json");
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out _, out _), Is.False);

                TeamForgeHostRuntimeRecordStore.Delete(root);
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out _, out var missingError), Is.False);
                Assert.That(missingError, Is.Empty);
                Assert.That(File.Exists(TeamForgeHostRuntimeRecordStore.RecordPath(root)), Is.False);
            }
            finally
            {
                DeleteRoot(root);
            }
        }

        [Test]
        public void AccessCodeFingerprintMatchesTheSharedSha256Hex()
        {
            // The retained record stores only this fingerprint. A different hash
            // spelling would silently make every reattach look like a changed code.
            Assert.That(TeamForgeHostFlow.AuthenticationFingerprint("abc"),
                Is.EqualTo("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
            Assert.That(TeamForgeHostFlow.AuthenticationFingerprint(string.Empty),
                Is.EqualTo("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));
        }

        [Test]
        public void HostIsOnlyRetainedForAReloadWhenItIsReadyWithAnExactControlIdentity()
        {
            var host = typeof(TeamForgeHostFlow);
            var prepare = host.GetMethod("PrepareOwnedHostAcrossAssemblyReload", HostMembers);
            Assert.That(prepare, Is.Not.Null, "The beforeAssemblyReload entry point must stay internal-visible for this regression check.");
            var setState = host.GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var bridgeField = host.GetField("_bridge", HostMembers);
            var identityField = host.GetField("_controlIdentity", HostMembers);
            var originalState = TeamForgeHostFlow.State;
            var originalBridge = bridgeField.GetValue(null);
            var originalIdentity = identityField.GetValue(null);
            try
            {
                bridgeField.SetValue(null, null);
                identityField.SetValue(null, null);
                setState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
                Assert.That((bool)prepare.Invoke(null, null), Is.False,
                    "An idle Host must not leave a retained runtime behind.");

                setState.Invoke(null, new object[] { TeamForgeHostFlowState.NeedsAction });
                Assert.That((bool)prepare.Invoke(null, null), Is.False,
                    "A Host that needs action must not be retained without a verified bridge.");
            }
            finally
            {
                setState.Invoke(null, new object[] { originalState });
                bridgeField.SetValue(null, originalBridge);
                identityField.SetValue(null, originalIdentity);
            }
        }

        [Test]
        public async Task ControlClientRefusesAWrongSecretAndAdmitsTheRecordedOne()
        {
            if (!Application.isBatchMode) Assert.Ignore("This loopback fixture only runs in the batch Editor.");
            using (var fixture = new ControlFixture(Secret))
            {
                var refused = await CatchRuntimeFailureAsync(() =>
                    TeamForgeHostControlClient.AttachAsync("127.0.0.1", fixture.Port, "wrong-secret", 5000));
                Assert.That(refused, Is.Not.Null, "A wrong control secret must be refused.");
                Assert.That(refused.Code, Is.EqualTo("host_control_unauthorized"));

                var client = await TeamForgeHostControlClient.AttachAsync("127.0.0.1", fixture.Port, Secret, 5000);
                try
                {
                    Assert.That(client.BridgePid, Is.EqualTo(fixture.BridgePid));
                    Assert.That(client.BridgeStartedAtUnixMs, Is.EqualTo(fixture.BridgeStartedAtUnixMs));
                    Assert.That(client.WorkspaceRootHash, Is.EqualTo(fixture.WorkspaceRootHash));
                    var line = await client.RequestAsync("r1",
                        "{\"requestId\":\"r1\",\"operation\":\"snapshot\",\"arguments\":{}}", 5000);
                    Assert.That(line, Does.Contain("\"state\":\"host_ready\""));
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        [Test]
        public async Task TheRealRetainedBridgeSurvivesItsPipeAndAnswersOnlyTheRecordedControlClient()
        {
            if (!Application.isBatchMode) Assert.Ignore("This process fixture only runs in the batch Editor.");
            var resolution = ResolveFixtureRuntime(out var peerSource);
            var root = NewRoot();
            try
            {
                var target = Path.Combine(root, "project-peer", "src");
                Directory.CreateDirectory(target);
                foreach (var file in Directory.GetFiles(peerSource, "*.mjs"))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
                File.WriteAllText(Path.Combine(target, "host-orchestrator.mjs"), FixtureOrchestrator);
                var bridgePath = Path.Combine(target, "host-orchestrator-cli.mjs");

                var start = new ProcessStartInfo
                {
                    FileName = resolution.NodeExecutable,
                    Arguments = "\"" + bridgePath + "\" --workspace-root \"" + root + "\"",
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false),
                };
                start.EnvironmentVariables[TeamForgeHostFlow.HostControlSecretVariable] = Secret;
                start.EnvironmentVariables["TEAMFORGE_HOST_RETAIN_GRACE_MS"] = "600000";
                using (var bridge = new Process { StartInfo = start })
                {
                    Assert.That(bridge.Start(), Is.True);
                    try
                    {
                        var frames = new FrameReader(bridge.StandardOutput);
                        var control = await SendPipeAsync(frames, bridge, "{\"requestId\":\"c1\",\"operation\":\"control\"}");
                        Assert.That(control, Does.Contain("\"state\":\"control_ready\""));
                        var port = JsonUtility.FromJson<ControlProbe>(control).controlPort;
                        Assert.That(port, Is.GreaterThan(0));

                        var detach = await SendPipeAsync(frames, bridge, "{\"requestId\":\"d1\",\"operation\":\"detach\"}");
                        Assert.That(detach, Does.Contain("\"state\":\"retained\""));
                        bridge.StandardInput.Close();
                        await Task.Delay(400);
                        Assert.That(bridge.HasExited, Is.False,
                            "A retained runtime must not stop just because the Editor pipe closed.");

                        var refused = await CatchRuntimeFailureAsync(() =>
                            TeamForgeHostControlClient.AttachAsync("127.0.0.1", port, "wrong-secret", 5000));
                        Assert.That(refused, Is.Not.Null, "A wrong control secret must be refused.");
                        Assert.That(refused.Code, Is.EqualTo("host_control_unauthorized"));

                        var client = await TeamForgeHostControlClient.AttachAsync("127.0.0.1", port, Secret, 5000);
                        try
                        {
                            Assert.That(client.BridgePid, Is.EqualTo(bridge.Id));
                            var snapshot = await client.RequestAsync("s1",
                                "{\"requestId\":\"s1\",\"operation\":\"snapshot\",\"arguments\":{}}", 5000);
                            Assert.That(snapshot, Does.Contain("\"state\":\"host_ready\""));
                            var health = await client.RequestAsync("h1",
                                "{\"requestId\":\"h1\",\"operation\":\"health\",\"arguments\":{}}", 5000);
                            Assert.That(health, Does.Contain("\"state\":\"host_ready\""));
                            var refusedPlan = await client.RequestAsync("p1",
                                "{\"requestId\":\"p1\",\"operation\":\"planHost\",\"arguments\":{}}", 5000);
                            Assert.That(refusedPlan, Does.Contain("control_operation_refused"));
                            var stopped = await client.RequestAsync("x1",
                                "{\"requestId\":\"x1\",\"operation\":\"stop\",\"arguments\":{}}", 5000);
                            Assert.That(stopped, Does.Contain("\"state\":\"idle\""));
                        }
                        finally
                        {
                            client.Dispose();
                        }

                        Assert.That(bridge.WaitForExit(5000), Is.True, "The controlled Stop must end the retained runtime.");
                        Assert.That(bridge.ExitCode, Is.Zero);
                    }
                    finally
                    {
                        if (!bridge.HasExited)
                        {
                            bridge.Kill();
                            bridge.WaitForExit(2000);
                        }
                    }
                }
            }
            finally
            {
                DeleteRoot(root);
            }
        }

        // NUnit's Assert.ThrowsAsync blocks the Unity Editor thread, which cannot
        // resume a socket continuation. Await the failure explicitly instead.
        private static async Task<TeamForgeRuntimeException> CatchRuntimeFailureAsync(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (TeamForgeRuntimeException exception)
            {
                return exception;
            }
        }

        private static async Task<string> SendPipeAsync(FrameReader frames, Process bridge, string request)
        {
            bridge.StandardInput.WriteLine(request);
            bridge.StandardInput.Flush();
            return await frames.NextAsync(10000);
        }

        private static TeamForgeRuntimeResolution ResolveFixtureRuntime(out string peerSource)
        {
            var package = PackageInfo.FindForAssembly(typeof(TeamForgeHostFlow).Assembly);
            var packageRoot = package == null ? string.Empty : Path.GetFullPath(package.resolvedPath);
            if (string.IsNullOrEmpty(packageRoot))
                Assert.Ignore("This fixture needs a source checkout of the Project Peer implementation.");
            peerSource = Path.GetFullPath(Path.Combine(packageRoot, "..", "..", "project-peer", "src"));
            if (!Directory.Exists(peerSource))
                Assert.Ignore("A packaged installation has no Project Peer sources to run as a process fixture.");

            var path = Environment.GetEnvironmentVariable("TEAMFORGE_NODE_PATH");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                path = Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0
                    ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..",
                        "test-results", "host-bridge-node", "node"))
                    : null;
            }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                Assert.Ignore("The batch Editor does not have an independently installed Node 22/24.");
            return new TeamForgeRuntimeResolution { NodeExecutable = path };
        }

        private static string ReplaceRequired(string text, string from, string to)
        {
            Assert.That(text, Does.Contain(from), "The serialized record must contain the field being tampered with.");
            return text.Replace(from, to);
        }

        private static TeamForgeHostRuntimeRecord CreateRecord()
        {
            return new TeamForgeHostRuntimeRecord
            {
                editorPid = 1234,
                bridgePid = 4321,
                bridgeStartedAtUnixMs = 1_700_000_000_000,
                workspaceRootHash = new string('a', 64),
                controlPort = 45_678,
                controlSecret = Secret,
                authenticationFingerprint = TeamForgeHostFlow.AuthenticationFingerprint("token"),
                serverAddress = "http://127.0.0.1:5080",
                coordinatorListenHost = "127.0.0.1",
                seedPort = 5091,
                baselineRevision = 3,
                projectUuid = "0123456789abcdef0123456789abcdef",
                manifestHash = new string('b', 64),
                descriptorHash = new string('c', 64),
                launchSettingsDigest = new string('d', 64),
                launchSettingsPath = "/fixture/teamforge-project-peer.launch.json",
                invite = "{\"fixture\":\"invite\"}",
                ownershipState = "verified_owned_coordinator_and_seed",
            };
        }

        private static string NewRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), "teamforge-retention-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void DeleteRoot(string root)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [Serializable]
        private sealed class ControlProbe
        {
            public string state;
            public int controlPort;
        }

        private sealed class FrameReader
        {
            private readonly Queue<string> _frames = new Queue<string>();
            private readonly List<TaskCompletionSource<string>> _waiters = new List<TaskCompletionSource<string>>();
            private readonly StringBuilder _buffer = new StringBuilder();
            private readonly object _gate = new object();

            internal FrameReader(StreamReader reader)
            {
                _ = Task.Run(async () =>
                {
                    var chunk = new char[1024];
                    int count;
                    while ((count = await reader.ReadAsync(chunk, 0, chunk.Length)) != 0)
                        Append(new string(chunk, 0, count));
                });
            }

            private void Append(string text)
            {
                lock (_gate)
                {
                    _buffer.Append(text);
                    while (true)
                    {
                        var line = _buffer.ToString();
                        var index = line.IndexOf('\n');
                        if (index < 0) return;
                        var frame = line.Substring(0, index).TrimEnd('\r');
                        _buffer.Remove(0, index + 1);
                        if (frame.Length == 0) continue;
                        if (_waiters.Count > 0)
                        {
                            var waiter = _waiters[0];
                            _waiters.RemoveAt(0);
                            waiter.TrySetResult(frame);
                        }
                        else
                        {
                            _frames.Enqueue(frame);
                        }
                    }
                }
            }

            internal Task<string> NextAsync(int timeoutMilliseconds)
            {
                lock (_gate)
                {
                    if (_frames.Count > 0) return Task.FromResult(_frames.Dequeue());
                    var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                    return WithTimeout(waiter, timeoutMilliseconds);
                }
            }

            private static async Task<string> WithTimeout(TaskCompletionSource<string> waiter, int timeoutMilliseconds)
            {
                var completed = await Task.WhenAny(waiter.Task, Task.Delay(timeoutMilliseconds));
                if (completed != waiter.Task) throw new TimeoutException("The fixture Host bridge sent no frame.");
                return await waiter.Task;
            }
        }

        // One-shot loopback fixture for the control client contract. It answers
        // the fixed handshake and one snapshot frame; it never touches a Project.
        private sealed class ControlFixture : IDisposable
        {
            private readonly System.Net.Sockets.TcpListener _listener;
            private readonly Task _serve;
            internal int Port { get; }
            internal int BridgePid { get; }
            internal long BridgeStartedAtUnixMs { get; }
            internal string WorkspaceRootHash { get; }

            internal ControlFixture(string secret)
            {
                BridgePid = 98765;
                BridgeStartedAtUnixMs = 1_700_000_123_000;
                WorkspaceRootHash = new string('e', 64);
                _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
                _serve = Task.Run(() => ServeAsync(secret));
            }

            private async Task ServeAsync(string secret)
            {
                // One refusal, then one authenticated session: the client contract
                // needs both, and nothing here touches a Project.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using (var client = await _listener.AcceptTcpClientAsync())
                        using (var stream = client.GetStream())
                        {
                            var reader = new StreamReader(stream, new UTF8Encoding(false));
                            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                            var handshake = await reader.ReadLineAsync();
                            if (handshake == null || !handshake.Contains("\"" + secret + "\""))
                            {
                                await writer.WriteLineAsync(
                                    "{\"controlVersion\":1,\"state\":\"control_unauthorized\"}");
                                continue;
                            }
                            await writer.WriteLineAsync(
                                "{\"controlVersion\":1,\"controlProtocol\":\"teamforge-host-control-v1\",\"state\":\"control_attached\"," +
                                "\"bridgePid\":" + BridgePid + ",\"bridgeStartedAtUnixMs\":" + BridgeStartedAtUnixMs +
                                ",\"workspaceRootHash\":\"" + WorkspaceRootHash + "\"}");
                            var request = await reader.ReadLineAsync();
                            if (request == null) continue;
                            await writer.WriteLineAsync(
                                "{\"requestId\":\"r1\",\"apiVersion\":1,\"operation\":\"snapshot\",\"state\":\"host_ready\"," +
                                "\"server\":{\"ready\":true,\"owned\":true},\"seed\":{\"ready\":true,\"owned\":true,\"port\":5091}," +
                                "\"baseline\":{\"revision\":3}}");
                        }
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (System.Net.Sockets.SocketException) { return; }
                    catch (IOException) { return; }
                }
            }

            public void Dispose()
            {
                try { _listener.Stop(); } catch (ObjectDisposedException) { }
                try { _serve.Wait(2000); } catch (AggregateException) { }
            }
        }

        // The real bridge keeps its real CLI; only the orchestrator is replaced so
        // the fixture never publishes a Project or binds a Seed port.
        private const string FixtureOrchestrator = @"export class TeamForgeHostOrchestrator {
  constructor({ workspaceRoot }) {
    this.workspaceRoot = workspaceRoot;
    this.ready = {
      apiVersion: 1,
      operation: 'commitHost',
      state: 'host_ready',
      server: { ready: true, owned: true },
      seed: { ready: true, owned: true, port: 5091 },
      baseline: { revision: 3 },
      invite: '{}',
      bootstrapInvite: JSON.stringify({ format: 'teamforge-bootstrap-v1', revision: 3 }),
    };
  }
  async health() {
    return { apiVersion: 1, operation: 'health', state: 'host_ready', server: { ready: true, owned: true }, seed: { ready: true, owned: true, port: 5091 }, baseline: { revision: 3 } };
  }
  async snapshot() {
    return { ...this.ready, operation: 'snapshot' };
  }
  async stop() {
    this.ready = null;
    return { apiVersion: 1, operation: 'stop', state: 'idle', stopped: [] };
  }
}
";
    }
}
