using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;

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
        public void OwnedHostAccessCodeDistinguishesEmptyFromUnavailable()
        {
            var host = typeof(TeamForgeHostFlow);
            var bridge = host.GetField("_bridge", HostMembers);
            var launchCode = host.GetField("_bridgeAuthenticationToken", HostMembers);
            var retainedCode = host.GetField("_retainedAccessCode", HostMembers);
            var control = host.GetField("_control", HostMembers);
            var owned = host.GetProperty("OwnedHostAccessCode", HostMembers);
            foreach (var member in new object[] { bridge, launchCode, retainedCode, control, owned })
                Assert.That(member, Is.Not.Null);
            var originals = new[] { bridge.GetValue(null), launchCode.GetValue(null), retainedCode.GetValue(null), control.GetValue(null) };
            using var fixture = new Process();
            try
            {
                bridge.SetValue(null, fixture);
                control.SetValue(null, null);
                retainedCode.SetValue(null, "prior-retained-test");
                launchCode.SetValue(null, "current-owned-test");
                Assert.That(owned.GetValue(null), Is.EqualTo("current-owned-test"));
                launchCode.SetValue(null, string.Empty);
                Assert.That(owned.GetValue(null), Is.EqualTo(string.Empty));
                launchCode.SetValue(null, null);
                Assert.That(owned.GetValue(null), Is.Null);
                bridge.SetValue(null, null);
                Assert.That(owned.GetValue(null), Is.Null,
                    "A stale retained value on its own is not an attached runtime.");
            }
            finally
            {
                bridge.SetValue(null, originals[0]);
                launchCode.SetValue(null, originals[1]);
                retainedCode.SetValue(null, originals[2]);
                control.SetValue(null, originals[3]);
            }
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


        // Run only in a disposable batch Project on explicit request: a real
        // script compilation reloads the entire domain, not just this fixture.
        private const string ReloadFlag = "-teamforgeOwnedHostReloadE2E";
        private const string ReloadKey = "TeamForge.Tests.OwnedHostScriptReload.";
        private static readonly string DomainMarker = Guid.NewGuid().ToString("N");

        [UnityTest]
        public IEnumerator ScriptCompilationReattachesTheSameOwnedBridgeAndKeepsStopAvailable() =>
            VerifyOwnedReload(privatePlay: false);

        // Real disposable Node bridge and separately hosted CI Coordinator. The
        // bridge fixture supplies Ready; this does not publish a Project or Seed.
        [UnityTest]
        public IEnumerator OwnedHostDefersInPrivatePlayAndRejoinsAfterExitAndScriptCompilation() =>
            VerifyOwnedReload(privatePlay: true);

        [UnityTest]
        public IEnumerator OwnedHostKeepsUnsavedEditMovementDuringPrivatePlayReconnect() =>
            VerifyOwnedReload(privatePlay: true, preserveUnsavedMove: true);

        [UnityTest]
        public IEnumerator OwnedHostKeepsBothPosesWhenPeerMovesDuringPrivatePlay() =>
            VerifyOwnedReload(privatePlay: true, preserveUnsavedMove: true, competingPeer: true);

        private static readonly Vector3 TeammatePosition = new Vector3(20, 30, 40);
        private static readonly Vector3 UnsavedEditPosition = new Vector3(31, 37, 41);
        private static readonly Vector3 PrivatePlayPosition = new Vector3(13, 17, 19);

        private static IEnumerator VerifyOwnedReload(bool privatePlay, bool preserveUnsavedMove = false, bool competingPeer = false)
        {
            if (!Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), ReloadFlag) < 0 ||
                (privatePlay && Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0))
                Assert.Ignore("Requires an explicitly selected disposable batch Editor.");
            var oldRoot = SessionState.GetString(ReloadKey + "root", string.Empty);
            if (string.IsNullOrEmpty(oldRoot))
            {
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
                Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.Idle));
                Assert.That(File.Exists(TeamForgeHostRuntimeRecordStore.RecordPath(ReloadProjectRoot())), Is.False, "Do not use a Project that has a retained Host.");
                var runtime = ResolveFixtureRuntime(out var peerSource);
                var root = NewRoot();
                SessionState.SetString(ReloadKey + "root", root);
                var script = Path.Combine(Application.dataPath, "TeamForgeReloadProbe_" + Guid.NewGuid().ToString("N") + ".cs");
                SessionState.SetString(ReloadKey + "script", script);
                var target = Path.Combine(root, "project-peer", "src");
                Directory.CreateDirectory(target);
                foreach (var file in Directory.GetFiles(peerSource, "*.mjs"))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
                // Exercise a positive archive notice on ordinary reload and an absent flag after Private Play.
                var orchestratorSource = privatePlay
                    ? FixtureOrchestrator.Replace("previousSessionArchived: true,", string.Empty)
                    : FixtureOrchestrator;
                File.WriteAllText(Path.Combine(target, "host-orchestrator.mjs"), orchestratorSource);
                var start = new ProcessStartInfo
                {
                    FileName = runtime.NodeExecutable,
                    Arguments = "\"" + Path.Combine(target, "host-orchestrator-cli.mjs") + "\" --workspace-root \"" + root + "\"",
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false),
                };
                var secret = TeamForgeHostFlow.CreateHostControlSecret();
                start.EnvironmentVariables[TeamForgeHostFlow.HostControlSecretVariable] = secret;
                start.EnvironmentVariables[TeamForgeHostFlow.HostRetainGraceVariable] = "120000";
                var bridge = new Process { StartInfo = start };
                Assert.That(bridge.Start(), Is.True);
                SessionState.SetInt(ReloadKey + "pid", bridge.Id);
                SessionState.SetString(ReloadKey + "start", bridge.StartTime.ToUniversalTime().Ticks.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
                var frames = new FrameReader(bridge.StandardOutput);
                var control = SendPipeAsync(frames, bridge, "{\"requestId\":\"reload-control\",\"operation\":\"control\"}");
                while (!control.IsCompleted) yield return null;
                var reply = control.GetAwaiter().GetResult();
                var probe = JsonUtility.FromJson<ControlProbe>(reply);
                Assert.That(probe.bridgePid, Is.EqualTo(bridge.Id));
                SessionState.SetString(ReloadKey + "verifiedIdentity",
                    probe.bridgeStartedAtUnixMs + ":" + probe.workspaceRootHash + ":" + probe.controlPort);

                // Batch fixture provides Ready without an interactive Publish
                // dialog. The real C# hook, Node bridge, owned reattachment and
                // public Stop below are not invoked through a test substitute.
                var settings = TeamForgeConnectionService.Settings;
                settings.EnsureDefaults();
                SessionState.SetBool(ReloadKey + "hasSettings", true);
                SessionState.SetString(ReloadKey + "address", settings.ServerAddress);
                SessionState.SetString(ReloadKey + "listen", settings.CoordinatorListenHost);
                SessionState.SetBool(ReloadKey + "removeLanRules", settings.RemoveLanFirewallRulesOnStop);
                SessionState.SetBool(ReloadKey + "resume", settings.ResumeAfterAssemblyReload);
                if (privatePlay) PrepareOwnedPlay(settings);
                settings.ServerAddress = "http://127.0.0.1:5080";
                settings.CoordinatorListenHost = "127.0.0.1";
                settings.RemoveLanFirewallRulesOnStop = false;
                settings.ResumeAfterAssemblyReload = false;
                Assert.That(TeamForgeConnectionService.TryUseOwnedHostControlAddress(settings.ServerAddress,
                    settings.CoordinatorListenHost, out var routeError), Is.True, routeError);
                var host = typeof(TeamForgeHostFlow);
                var identityType = host.GetNestedType("HostControlIdentity", BindingFlags.NonPublic);
                var identity = Activator.CreateInstance(identityType, true);
                identityType.GetField("Secret", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(identity, secret);
                host.GetField("_controlIdentity", HostMembers).SetValue(null, identity);
                var responseType = host.GetNestedType("Response", BindingFlags.NonPublic);
                host.GetMethod("CaptureHostControlIdentity", HostMembers).Invoke(null,
                    new[] { JsonUtility.FromJson(reply, responseType), (object)bridge.Id });
                SetHostField("_bridge", bridge);
                SetHostField("_bridgeAuthenticationToken", settings.EffectiveAuthenticationToken);
                SetHostField("_readyBaseline", new TeamForgeHostFlow.BaselinePart { revision = 3 });
                SetHostField("_readyLaunchSettingsPath", Path.Combine(root, "unused-fixture-launch.json"));
                SetHostField("_collaborationInvite",
                    "{\"format\":\"teamforge-bootstrap-invite-v1\",\"sessionJoinCode\":\"TF1.fixture\"}");
                SetHostField("_baselineRevision", 3L);
                SetHostField("_runningLanServerAddress", settings.ServerAddress);
                SetHostField("_runningLanListenHost", settings.CoordinatorListenHost);
                SetHostField("_runningLanSeedPort", 5091);
                var routeType = host.GetNestedType("OwnedHostRoute", BindingFlags.NonPublic);
                SetHostField("_ownedHostRoute", Activator.CreateInstance(routeType,
                    BindingFlags.Instance | BindingFlags.NonPublic, null,
                    new object[] { settings.ProjectId, settings.SessionId, settings.RealtimePath }, null));
                SetHostField("_bridgeMayOwnChildren", true);
                SetHostField("_nextHealthCheckAt", EditorApplication.timeSinceStartup + 120);
                host.GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true).Invoke(null,
                    new object[] { TeamForgeHostFlowState.Ready });
                Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.True);
                AssertOwnedRouteDoesNotFollowSettings(settings);
                Assert.That(File.Exists(TeamForgeHostRuntimeRecordStore.RecordPath(ReloadProjectRoot())), Is.False, "The real unload hook must create the ownership record.");
                SessionState.SetString(ReloadKey + "initialDomain", DomainMarker);
                if (privatePlay)
                {
                    // Same public Connect as Host start. No test calls Connect or
                    // injects connection intent after this original Edit domain.
                    Connection.Connect();
                    yield return WaitForSavedEdit(requireSeededHierarchy: true);
                    SessionState.SetString(ReloadKey + "editConnection", Connection.ConnectionId);
                    if (preserveUnsavedMove)
                    {
                        var editRoot = OwnedPlayRoot();
                        if (competingPeer)
                        {
                            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(editRoot, out var objectId), Is.True);
                            StartOwnedPlayPeer(runtime.NodeExecutable, root, settings.SessionId,
                                AssetDatabase.AssetPathToGUID(editRoot.scene.path), objectId);
                            yield return WaitForOwnedPlayPeer(root, "ready");
                        }
                        Assert.That(editRoot.transform.localPosition, Is.EqualTo(Vector3.zero));
                        editRoot.transform.localPosition = UnsavedEditPosition;
                        Assert.That(EditorSceneManager.MarkSceneDirty(editRoot.scene), Is.True);
                    }
                }
                else WriteReloadScript(script, 1);
            }

            if (privatePlay)
            {
                yield return new EnterPlayMode();
                if (Application.isPlaying)
                {
                    var until = EditorApplication.timeSinceStartup + 30;
                    while (!RetainedHostReady() && EditorApplication.timeSinceStartup < until) yield return null;
                    var held = DomainMarker != SessionState.GetString(ReloadKey + "initialDomain", DomainMarker) &&
                        HeldWithoutSocket() && SameRecordedBridge();
                    var scene = SceneManager.GetSceneByPath(SessionState.GetString(ReloadKey + "scene", string.Empty));
                    var runtimeRoot = scene.IsValid() && scene.isLoaded && scene.rootCount == 1
                        ? scene.GetRootGameObjects()[0] : null;
                    if (runtimeRoot != null && runtimeRoot.name == "Saved Edit root" &&
                        (!preserveUnsavedMove || runtimeRoot.transform.localPosition == UnsavedEditPosition))
                    {
                        runtimeRoot.name = "Private runtime edit";
                        if (preserveUnsavedMove) runtimeRoot.transform.localPosition = PrivatePlayPosition;
                    }
                    else held = false;
                    for (var frame = 0; frame < 3; frame++)
                    {
                        yield return null;
                        held &= HeldWithoutSocket() && runtimeRoot != null &&
                            runtimeRoot.name == "Private runtime edit" &&
                            (!preserveUnsavedMove || runtimeRoot.transform.localPosition == PrivatePlayPosition);
                    }
                    if (competingPeer)
                    {
                        Assert.That(held, Is.True);
                        var peerRoot = SessionState.GetString(ReloadKey + "root", string.Empty);
                        File.WriteAllText(Path.Combine(peerRoot, "peer-go"), string.Empty);
                        yield return WaitForOwnedPlayPeer(peerRoot, "applied");
                        Assert.That(HeldWithoutSocket(), Is.True);
                        Assert.That(runtimeRoot.transform.localPosition, Is.EqualTo(PrivatePlayPosition));
                    }
                    SessionState.SetBool(ReloadKey + "held", held);
                }
                yield return new ExitPlayMode();
                if (string.IsNullOrEmpty(SessionState.GetString(ReloadKey + "exitDomain", string.Empty)))
                {
                    // This Unity test runner can reuse the Play domain on exit.
                    // Prove recovery by the actual new socket and snapshots instead.
                    Assert.That(SessionState.GetBool(ReloadKey + "held", false), Is.True,
                        "Private Play must keep its own pose and hold the automatic Editor connection.");
                    // The standalone Coordinator can drop the empty room's
                    // hierarchy seed. A dirty Scene deliberately cannot reseed it.
                    yield return WaitForSavedEdit(requireSeededHierarchy: !preserveUnsavedMove,
                        requireTransformSnapshot: preserveUnsavedMove);
                    AssertResumedEditor("editConnection");
                    if (preserveUnsavedMove)
                    {
                        AssertOwnedPlayEditPosition();
                        if (competingPeer)
                        {
                            Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));
                            TeamForgeSharedEditorStateScope.SetSingleSelection(OwnedPlayRoot());
                            try
                            {
                                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.True);
                                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);
                                for (var frame = 0; frame < 3; frame++) yield return null;
                                AssertOwnedPlayEditPosition();
                                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(
                                    out var resolution), Is.True, resolution);
                                Assert.That(OwnedPlayRoot().transform.localPosition, Is.EqualTo(TeammatePosition));
                                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
                            }
                            finally { Selection.objects = Array.Empty<UnityEngine.Object>(); }
                        }
                        yield break;
                    }
                    SessionState.SetString(ReloadKey + "exitConnection", Connection.ConnectionId);
                    SessionState.SetString(ReloadKey + "exitDomain", DomainMarker);
                    WriteReloadScript(SessionState.GetString(ReloadKey + "script", string.Empty), 1);
                }
            }

            // Unity restores the iterator program counter, not its local
            // variables. Re-read fixture identity from SessionState after
            // each compile and prove that the managed domain really changed.
            yield return new RecompileScripts();
            Assert.That(DomainMarker, Is.Not.EqualTo(SessionState.GetString(
                ReloadKey + (privatePlay ? "exitDomain" : "initialDomain"), DomainMarker)));
            if (privatePlay)
            {
                yield return WaitForSavedEdit(requireSeededHierarchy: true);
                AssertResumedEditor("exitConnection");
                Assert.That(Connection.ConnectionId, Is.Not.EqualTo(SessionState.GetString(ReloadKey + "editConnection", string.Empty)));
            }
            else
            {
                var firstDeadline = EditorApplication.timeSinceStartup + 30;
                while (!RetainedHostReady() && EditorApplication.timeSinceStartup < firstDeadline)
                    yield return null;
                AssertReloadedBridge(expectedRevision: 3);

                var priorDomain = SessionState.GetString(ReloadKey + "secondDomain", string.Empty);
                if (string.IsNullOrEmpty(priorDomain))
                {
                    SessionState.SetString(ReloadKey + "secondDomain", DomainMarker);
                    WriteReloadScript(SessionState.GetString(ReloadKey + "script", string.Empty), 2);
                }

                yield return new RecompileScripts();
                // On 6000.3.28f1 the second compile can finish before Unity
                // reloads Assembly-CSharp. Await that pending reload. Never
                // request a substitute reload or accept the original domain.
                if (DomainMarker == SessionState.GetString(ReloadKey + "secondDomain", DomainMarker))
                    yield return new WaitForDomainReload();
                Assert.That(DomainMarker, Is.Not.EqualTo(SessionState.GetString(ReloadKey + "secondDomain", DomainMarker)));
                var scriptName = Path.GetFileNameWithoutExtension(SessionState.GetString(ReloadKey + "script", string.Empty));
                var revision = Type.GetType(scriptName + ", Assembly-CSharp", true)
                    .GetField("Revision", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(revision?.GetRawConstantValue(), Is.EqualTo(2), "Load the second compiled script.");
                var secondDeadline = EditorApplication.timeSinceStartup + 30;
                while (!RetainedHostReady() && EditorApplication.timeSinceStartup < secondDeadline)
                    yield return null;
                AssertReloadedBridge(expectedRevision: 3);
            }

            var pid = SessionState.GetInt(ReloadKey + "pid", 0);
            using var retained = Process.GetProcessById(pid);
            Assert.That(retained.HasExited, Is.False);
            TeamForgeHostFlow.StopCollaboration();
            var stopDeadline = EditorApplication.timeSinceStartup + 15;
            while ((!retained.HasExited || TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                    (privatePlay && Connection.State != TeamForgeConnectionState.Disconnected)) &&
                   EditorApplication.timeSinceStartup < stopDeadline)
                yield return null;
            Assert.That(retained.HasExited, Is.True, "Public Stop must end the original process.");
            Assert.That(File.Exists(Path.Combine(SessionState.GetString(ReloadKey + "root", string.Empty),
                "fixture-stopped")), Is.True, "The fixture orchestrator must observe cooperative Stop.");
            Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.Idle), TeamForgeHostFlow.Detail);
            Assert.That(TeamForgeHostFlow.HasCollaborationInvite, Is.False);
            Assert.That(File.Exists(TeamForgeHostRuntimeRecordStore.RecordPath(ReloadProjectRoot())), Is.False);
            if (privatePlay)
            {
                Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
                Assert.That(Connection.ConnectionDesired, Is.False);
                Assert.That(Connection.Settings.ResumeAfterAssemblyReload, Is.False);
            }
        }

        private static void PrepareOwnedPlay(TeamForgeConnectionSettings settings)
        {
            Assert.That(string.IsNullOrEmpty(settings.EffectiveAuthenticationToken) &&
                !TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken &&
                !TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.True);
            Connection.ResolveComponentOffers(out _, out _, out var primitives);
            Assert.That(primitives, Is.True, "Use the default primitive-capable CI Editor.");
            SessionState.SetString(ReloadKey + "project", settings.ProjectId);
            SessionState.SetString(ReloadKey + "session", settings.SessionId);
            SessionState.SetString(ReloadKey + "path", settings.RealtimePath);
            SessionState.SetBool(ReloadKey + "auto", settings.AutoReconnect);
            SessionState.SetBool(ReloadKey + "options", EditorSettings.enterPlayModeOptionsEnabled);
            var path = "Assets/__TeamForgeOwnedPlay_" + Guid.NewGuid().ToString("N") + ".unity";
            SessionState.SetString(ReloadKey + "scene", path);
            settings.ProjectId = "ci-owned-host-play";
            settings.SessionId = Guid.NewGuid().ToString("N");
            SessionState.SetString(ReloadKey + "room", settings.SessionId);
            settings.RealtimePath = "ws";
            settings.AutoReconnect = true;
            EditorSettings.enterPlayModeOptionsEnabled = false;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Saved Edit root");
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
        }

        private static void StartOwnedPlayPeer(string node, string root, string room, string scene, string target)
        {
            var scriptPath = Path.Combine(root, "play-peer.mjs");
            File.WriteAllText(scriptPath, OwnedPlayPeerScript);
            var start = new ProcessStartInfo
            {
                FileName = node,
                Arguments = "\"" + scriptPath + "\" " + room + " " + scene + " \"" + target + "\"",
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var peer = Process.Start(start);
            Assert.That(peer, Is.Not.Null);
        }

        private static IEnumerator WaitForOwnedPlayPeer(string root, string stage)
        {
            var observed = Path.Combine(root, "peer-" + stage);
            var error = Path.Combine(root, "peer-error");
            var deadline = EditorApplication.timeSinceStartup + 15;
            while (!File.Exists(observed) && !File.Exists(error) && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.That(File.Exists(error), Is.False, File.Exists(error) ? File.ReadAllText(error) : "");
            Assert.That(File.Exists(observed), Is.True, "Independent peer did not reach " + stage);
        }

        private const string OwnedPlayPeerScript = @"
import fs from 'node:fs';
const [sessionId, sceneId, objectId] = process.argv.slice(2);
const projectId = 'ci-owned-host-play', userId = 'ci-owned-play-peer';
const socket = new WebSocket('ws://127.0.0.1:5080/ws');
const latest = { version: 0 };
const target = { sceneId, objectId };
let greeted = false, snapshot = false, sentLock = false;
const mark = (stage, text = '') => {
    fs.writeFileSync('peer-' + stage + '.tmp', text);
    fs.renameSync('peer-' + stage + '.tmp', 'peer-' + stage);
};
const send = (type, fields) => socket.send(JSON.stringify({type, protocolVersion: 1, userId, ...fields}));
const fail = (error) => { mark('error', String(error)); quit(1); };
const quit = (status) => { socket.close(); mark('stopped'); process.exit(status); };
socket.addEventListener('open', () => send('hello', {
    requestId: 'hello', userName: 'Owned Play independent peer', userColor: '#4FC3F7', projectId, sessionId,
    supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true, supportsProjectTransfer: false
}));
socket.addEventListener('error', () => fail('Independent peer transport failed'));
socket.addEventListener('close', () => fail('Independent peer closed before Editor teardown'));
socket.addEventListener('message', ({data}) => {
    const m = JSON.parse(data);
    if (m.type === 'hello_ack' && m.requestId === 'hello') {
        if (!m.transformSyncEnabled || !m.hierarchySyncEnabled) return fail('Expected realtime capabilities');
        greeted = true;
    }
    if (m.type === 'transform_snapshot' || m.type === 'transform_applied')
        latest.version = Math.max(latest.version, m.serverRevision ?? 0);
    if (m.type === 'transform_snapshot') snapshot = true;
    if (greeted && snapshot && !fs.existsSync('peer-ready')) mark('ready');
    if (m.type === 'lock_granted' && m.requestId === 'compete-lock') {
        if (m.lockState?.ownerUserId !== userId || m.lockState.objectId !== objectId) return fail('Wrong lease');
        send('transform_update', {
            requestId: 'compete-move', operationId: 'compete-move', ...target, baseRevision: latest.version,
            localPosition: {x: 20, y:30, z:40}, localRotation: {x:0,y:0,z:0,w:1}, localScale: {x:1,y:1,z:1}
        });
    }
    if (m.type === 'transform_applied' && m.userId === userId && m.operationId === 'compete-move') {
        if (m.sceneId !== sceneId || m.objectId !== objectId || m.serverRevision <= 0 ||
            m.localPosition?.x !== 20 || m.localPosition.y !== 30 || m.localPosition.z !== 40) return fail('Wrong transform ACK');
        mark('applied');
    }
    if (m.type === 'error' || (m.type === 'lock_denied' && m.requestId === 'compete-lock'))
        fail(m.type + ' / ' + (m.errorCode ?? m.code ?? m.reason ?? ''));
});
setInterval(() => {
    if (fs.existsSync('peer-stop')) quit(0);
    if (!greeted || !snapshot || sentLock || !fs.existsSync('peer-go')) return;
    sentLock = true;
    send('lock_request', {requestId: 'compete-lock', ...target});
}, 50);
setTimeout(() => fail('Independent peer lease fixture timed out'), 70000);
";

        private static int ConnectionEpoch =>
            (int)typeof(Connection).GetField("_connectionEpoch", HostMembers).GetValue(null);

        private static bool HeldWithoutSocket() =>
            EditorApplication.isPlaying && RetainedHostReady() && TeamForgeHostFlow.CanStopCollaboration &&
            Connection.OwnedHostConnectionDesired && Connection.State == TeamForgeConnectionState.Reconnecting &&
            Connection.ReconnectAttempt == 1 && ConnectionEpoch == 0 && Connection.MessagesSent == 0 &&
            string.IsNullOrEmpty(Connection.ConnectionId) &&
            typeof(Connection).GetField("_transport", HostMembers).GetValue(null) == null;

        private static IEnumerator WaitForSavedEdit(bool requireSeededHierarchy, bool requireTransformSnapshot = false)
        {
            var deadline = EditorApplication.timeSinceStartup + 30;
            while ((Connection.State != TeamForgeConnectionState.Connected ||
                   !TeamForgeHierarchySyncService.SnapshotReady ||
                   (requireSeededHierarchy && TeamForgeHierarchySyncService.TrackedObjectCount != 1) ||
                   (requireTransformSnapshot && WaitingForOwnedPlayTransformSnapshot())) &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Application.isPlaying || EditorApplication.isPlaying, Is.False);
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Connected), Connection.LastError);
            Assert.That(Connection.OwnedHostConnectionDesired && Connection.HierarchySyncAvailable &&
                TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            if (requireSeededHierarchy) Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.EqualTo(1));
            if (requireTransformSnapshot)
                Assert.That(Connection.TransformSyncAvailable && !WaitingForOwnedPlayTransformSnapshot(), Is.True,
                    "The real reconnect must consume the initial Transform snapshot before checking local edits.");
            Assert.That(TeamForgeHierarchySyncService.ConflictCount, Is.Zero);
            Assert.That(Connection.ConnectionId, Is.Not.Null.And.Not.Empty);
            Assert.That(Connection.Settings.ProjectId, Is.EqualTo("ci-owned-host-play"));
            Assert.That(Connection.Settings.SessionId, Is.EqualTo(SessionState.GetString(ReloadKey + "room", string.Empty)));
            // The standalone realtime CI Coordinator does not itself enable M3.
            Assert.That((bool)typeof(Connection).GetField("_primitiveTemplateOffered", HostMembers).GetValue(null), Is.True);
            Assert.That(OwnedPlayRoot().name, Is.EqualTo("Saved Edit root"));
        }

        private static bool WaitingForOwnedPlayTransformSnapshot() =>
            (bool)typeof(TeamForgeTransformSyncService).GetField("_awaitingInitialTransformSnapshot", HostMembers)
                .GetValue(null);

        private static GameObject OwnedPlayRoot()
        {
            var scene = SceneManager.GetSceneByPath(SessionState.GetString(ReloadKey + "scene", string.Empty));
            Assert.That(scene.IsValid() && scene.isLoaded, Is.True);
            var roots = scene.GetRootGameObjects();
            Assert.That(roots.Length, Is.EqualTo(1));
            return roots[0];
        }

        private static void AssertOwnedPlayEditPosition()
        {
            var root = OwnedPlayRoot();
            Assert.That(root.scene.isDirty, Is.True, "The pre-Play movement must stay unsaved.");
            Assert.That(root.transform.localPosition, Is.EqualTo(UnsavedEditPosition),
                "Neither the private Play movement nor the reconnect may replace the unsaved Edit movement.");
        }

        private static void AssertResumedEditor(string previousKey)
        {
            AssertReloadedBridge(expectedRevision: 3, connected: true, previousSessionArchived: false);
            var previous = SessionState.GetString(ReloadKey + previousKey, string.Empty);
            Assert.That(previous, Is.Not.Null.And.Not.Empty);
            Assert.That(Connection.ConnectionId, Is.Not.EqualTo(previous));
            Assert.That(Connection.ReconnectAttempt, Is.Zero);
            Assert.That(ConnectionEpoch, Is.EqualTo(1), "Exactly one socket in this fresh Editor domain.");
        }

        private static string ReloadProjectRoot() => Path.GetDirectoryName(Application.dataPath);

        private static void WriteReloadScript(string file, int revision) =>
            File.WriteAllText(file, "internal static class " + Path.GetFileNameWithoutExtension(file) +
                " { internal const int Revision = " + revision + "; }");

        private static bool RetainedHostReady() =>
            TeamForgeHostFlow.State == TeamForgeHostFlowState.Ready &&
            TeamForgeHostFlow.HasRetainedRuntimeControl && !TeamForgeHostFlow.RetainedRuntimeReattachPending;

        private static void AssertOwnedRouteDoesNotFollowSettings(TeamForgeConnectionSettings settings)
        {
            var route = (settings.ProjectId, settings.SessionId, settings.RealtimePath);
            var host = typeof(TeamForgeHostFlow);
            var root = ReloadProjectRoot();
            var arguments = new object[] { null };
            try
            {
                // Exercise programmatic drift without opening or changing any real Project.
                settings.ProjectId += "-other";
                settings.SessionId += "-other";
                settings.RealtimePath += "-other";
                Assert.That((bool)host.GetMethod("TryWriteRetainedRuntimeRecord", HostMembers)
                    .Invoke(null, arguments), Is.True, arguments[0] as string);
                Assert.That(TeamForgeHostRuntimeRecordStore.TryRead(root, out var record, out var error), Is.True, error);
                Assert.That((record.projectId, record.sessionId, record.realtimePath), Is.EqualTo(route));
                var match = host.GetMethod("MatchesRecordedConnectionShape", HostMembers);
                Assert.That((bool)match.Invoke(null, new object[] { record, settings, null }), Is.False);
                (settings.ProjectId, settings.SessionId, settings.RealtimePath) = route;
                Assert.That((bool)match.Invoke(null, new object[] { record, settings, null }), Is.True);
            }
            finally
            {
                (settings.ProjectId, settings.SessionId, settings.RealtimePath) = route;
                TeamForgeHostRuntimeRecordStore.Delete(root);
            }
        }

        private static void AssertReloadedBridge(long expectedRevision, bool connected = false, bool previousSessionArchived = true)
        {
            Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.Ready), TeamForgeHostFlow.Detail);
            Assert.That(TeamForgeHostFlow.HasRetainedRuntimeControl, Is.True);
            Assert.That(TeamForgeHostFlow.BaselineRevision, Is.EqualTo(expectedRevision));
            Assert.That(TeamForgeHostFlow.Detail.Contains("previous Session archived"),
                Is.EqualTo(previousSessionArchived), "Only the retained snapshot's own archive flag warrants this notice.");
            Assert.That(TeamForgeHostFlow.HasCollaborationInvite, Is.True);
            Assert.That(TeamForgeHostFlow.CanStopCollaboration, Is.True);
            Assert.That(Connection.ConnectionDesired, Is.EqualTo(connected),
                "Only the fixture that originally requested a realtime connection may rejoin.");
            Assert.That(SameRecordedBridge(), Is.True, "The same retained bridge must own every domain.");
        }

        private static bool SameRecordedBridge()
        {
            if (!TeamForgeHostRuntimeRecordStore.TryRead(ReloadProjectRoot(), out var record, out _)) return false;
            var identity = record.bridgeStartedAtUnixMs + ":" + record.workspaceRootHash + ":" + record.controlPort;
            return record.bridgePid == SessionState.GetInt(ReloadKey + "pid", 0) &&
                identity == SessionState.GetString(ReloadKey + "verifiedIdentity", string.Empty);
        }

        [UnityTearDown]
        public IEnumerator CleanOwnedHostScriptReloadFixture()
        {
            if (!string.IsNullOrEmpty(SessionState.GetString(ReloadKey + "scene", string.Empty)) &&
                (EditorApplication.isPlaying || Application.isPlaying))
                yield return new ExitPlayMode();
            var root = SessionState.GetString(ReloadKey + "root", string.Empty);
            if (string.IsNullOrEmpty(root)) yield break;
            var scenePath = SessionState.GetString(ReloadKey + "scene", string.Empty);
            var pid = SessionState.GetInt(ReloadKey + "pid", 0);
            if (TryGetOwnedReloadFixture(pid, out var remaining))
            {
                using (remaining)
                {
                    if (TeamForgeHostFlow.CanStopCollaboration) TeamForgeHostFlow.StopCollaboration();
                    var deadline = EditorApplication.timeSinceStartup + 5;
                    while (!remaining.HasExited && EditorApplication.timeSinceStartup < deadline) yield return null;
                    if (!remaining.HasExited) remaining.Kill(); // Exact fixture PID + actual OS creation time.
                }
            }
            var project = Path.GetDirectoryName(Application.dataPath);
            if (TeamForgeHostRuntimeRecordStore.TryRead(project, out var record, out _) && record.bridgePid == pid)
                TeamForgeHostRuntimeRecordStore.Delete(project);
            if (SessionState.GetBool(ReloadKey + "hasSettings", false))
            {
                var settings = TeamForgeConnectionService.Settings;
                if (!string.IsNullOrEmpty(scenePath))
                {
                    if (Connection.State != TeamForgeConnectionState.Disconnecting &&
                        Connection.State != TeamForgeConnectionState.Disconnected) Connection.Disconnect();
                    var timeout = EditorApplication.timeSinceStartup + 10;
                    while (Connection.State == TeamForgeConnectionState.Disconnecting &&
                           EditorApplication.timeSinceStartup < timeout) yield return null;
                    EditorSettings.enterPlayModeOptionsEnabled = SessionState.GetBool(ReloadKey + "options", false);
                    settings.ProjectId = SessionState.GetString(ReloadKey + "project", string.Empty);
                    settings.SessionId = SessionState.GetString(ReloadKey + "session", string.Empty);
                    settings.RealtimePath = SessionState.GetString(ReloadKey + "path", string.Empty);
                    settings.AutoReconnect = SessionState.GetBool(ReloadKey + "auto", true);
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(scenePath);
                }
                settings.ServerAddress = SessionState.GetString(ReloadKey + "address", settings.ServerAddress);
                settings.CoordinatorListenHost = SessionState.GetString(ReloadKey + "listen", settings.CoordinatorListenHost);
                settings.RemoveLanFirewallRulesOnStop = SessionState.GetBool(ReloadKey + "removeLanRules", true);
                settings.ResumeAfterAssemblyReload = SessionState.GetBool(ReloadKey + "resume", false);
                settings.SaveSettings();
            }
            TeamForgeConnectionService.ClearOwnedHostControlAddress();
            var script = SessionState.GetString(ReloadKey + "script", string.Empty);
            if (!string.IsNullOrEmpty(script))
            {
                File.Delete(script);
                File.Delete(script + ".meta");
            }
            if (File.Exists(Path.Combine(root, "play-peer.mjs")))
            {
                File.WriteAllText(Path.Combine(root, "peer-stop"), string.Empty);
                var peerDeadline = EditorApplication.timeSinceStartup + 3;
                while (!File.Exists(Path.Combine(root, "peer-stopped")) &&
                    EditorApplication.timeSinceStartup < peerDeadline) yield return null;
            }
            DeleteRoot(root);
            foreach (var field in new[] { "root", "script", "start", "address", "listen", "initialDomain", "secondDomain", "verifiedIdentity",
                         "project", "session", "room", "path", "scene", "editConnection", "exitConnection", "exitDomain" })
                SessionState.EraseString(ReloadKey + field);
            SessionState.EraseInt(ReloadKey + "pid");
            foreach (var field in new[] { "hasSettings", "removeLanRules", "resume", "auto", "options", "held" })
                SessionState.EraseBool(ReloadKey + field);
        }

        private static bool TryGetOwnedReloadFixture(int pid, out Process process)
        {
            process = null;
            if (pid <= 0) return false;
            try
            {
                var candidate = Process.GetProcessById(pid);
                var created = candidate.StartTime.ToUniversalTime().Ticks.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                if (!candidate.HasExited && created == SessionState.GetString(ReloadKey + "start", string.Empty))
                {
                    process = candidate;
                    return true;
                }
                candidate.Dispose();
            }
            catch (ArgumentException) { } // Already stopped.
            catch (InvalidOperationException) { } // Exited while being queried.
            return false;
        }

        private static void SetHostField(string name, object value) =>
            typeof(TeamForgeHostFlow).GetField(name, HostMembers).SetValue(null, value);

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
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TeamForgeHostFlow).Assembly);
            var packageRoot = package == null ? string.Empty : Path.GetFullPath(package.resolvedPath);
            if (string.IsNullOrEmpty(packageRoot))
                Assert.Ignore("This fixture needs a source checkout of the Project Peer implementation.");
            peerSource = Path.GetFullPath(Path.Combine(packageRoot, "..", "..", "project-peer", "src"));
            if (!Directory.Exists(peerSource))
                Assert.Ignore("A packaged installation has no Project Peer sources to run as a process fixture.");

            var path = Environment.GetEnvironmentVariable("TEAMFORGE_NODE_PATH");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                path = (Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0 ||
                       Array.IndexOf(Environment.GetCommandLineArgs(), ReloadFlag) >= 0)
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
            public int bridgePid;
            public long bridgeStartedAtUnixMs;
            public string workspaceRootHash;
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
        private const string FixtureOrchestrator = @"import { writeFileSync } from 'node:fs';
import path from 'node:path';
export class TeamForgeHostOrchestrator {
  constructor({ workspaceRoot }) {
    this.workspaceRoot = workspaceRoot;
    this.ready = {
      apiVersion: 1,
      operation: 'commitHost',
      state: 'host_ready',
      server: { ready: true, owned: true },
      seed: { ready: true, owned: true, port: 5091 },
      baseline: { revision: 3 },
      previousSessionArchived: true,
      invite: '{}',
      bootstrapInvite: JSON.stringify({ format: 'teamforge-bootstrap-invite-v1', sessionJoinCode: 'TF1.fixture', revision: 3 }),
    };
  }
  async health() {
    return { apiVersion: 1, operation: 'health', state: 'host_ready', server: { ready: true, owned: true }, seed: { ready: true, owned: true, port: 5091 }, baseline: { revision: 3 } };
  }
  async snapshot() {
    return { ...this.ready, operation: 'snapshot' };
  }
  async stop() {
    if (this.ready) writeFileSync(path.join(this.workspaceRoot, 'fixture-stopped'), 'stop');
    this.ready = null;
    return { apiVersion: 1, operation: 'stop', state: 'idle', stopped: [] };
  }
}
";
    }
}
