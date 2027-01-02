using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine.UIElements;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHomeSessionActionTests
    {
        [TestCase(TeamForgeConnectionState.Connecting, "Editor connecting", "에디터 연결 중")]
        [TestCase(TeamForgeConnectionState.Handshaking, "Editor connecting", "에디터 연결 중")]
        [TestCase(TeamForgeConnectionState.Reconnecting, "Editor reconnecting", "에디터 재연결 중")]
        [TestCase(TeamForgeConnectionState.Disconnecting, "Editor disconnecting", "에디터 연결 해제 중")]
        [TestCase(TeamForgeConnectionState.Disconnected, "Editor offline", "에디터 오프라인")]
        [TestCase(TeamForgeConnectionState.Faulted, "Editor connection failed", "에디터 연결 실패")]
        [Category("Trial")] public void ReadyHostDistinguishesLocalEditorStatus(TeamForgeConnectionState state, string english, string korean)
        {
            foreach (var stale in new[] { false, true })
            {
                Assert.That(TeamForgeHomeWindow.ReadyHostHeadline(state, stale, stale, false),
                    Is.EqualTo("Host Ready · " + english));
                Assert.That(TeamForgeHomeWindow.ReadyHostHeadline(state, stale, stale, true),
                    Is.EqualTo("호스트 준비 완료 · " + korean));
            }
        }

        [TestCase(false, false, "Host Ready · Editor sync limited", "호스트 준비 완료 · 에디터 동기화 제한")]
        [TestCase(false, true, "Host Ready · Editor sync limited", "호스트 준비 완료 · 에디터 동기화 제한")]
        [TestCase(true, false, "Host Ready · Hierarchy not ready", "호스트 준비 완료 · Hierarchy 준비 안 됨")]
        [TestCase(true, true, "✓ Host Ready", "✓ 호스트 준비 완료")]
        [Category("Trial")] public void ConnectedHostDistinguishesMissingCapabilitiesFromSnapshotReadiness(
            bool available, bool snapshotReady, string english, string korean)
        {
            const TeamForgeConnectionState state = TeamForgeConnectionState.Connected;
            Assert.That(TeamForgeHomeWindow.ReadyHostHeadline(state, available, snapshotReady, false), Is.EqualTo(english));
            Assert.That(TeamForgeHomeWindow.ReadyHostHeadline(state, available, snapshotReady, true), Is.EqualTo(korean));
        }

        [TestCase(false, false, false, "⚠ Connected · Editor sync limited", "⚠ 연결됨 · 에디터 동기화 제한")]
        [TestCase(false, true, false, "⚠ Connected · Editor sync limited", "⚠ 연결됨 · 에디터 동기화 제한")]
        [TestCase(false, true, true, "⚠ Connected · Editor sync limited", "⚠ 연결됨 · 에디터 동기화 제한")]
        [TestCase(true, false, true, "⚠ Connected · Editor sync limited", "⚠ 연결됨 · 에디터 동기화 제한")]
        [TestCase(true, true, false, "⚠ Collaboration partially ready", "⚠ 협업 일부 준비됨")]
        [TestCase(true, true, true, "● Collaboration active", "● 협업 활성화됨")]
        [Category("Trial")] public void ConnectedGuestNeedsBothSyncCapabilitiesAndSnapshot(
            bool hierarchy, bool transform, bool snapshotReady, string english, string korean)
        {
            foreach (var ko in new[] { false, true })
            {
                var status = TeamForgeHomeWindow.ConnectedGuestStatus(hierarchy, transform, snapshotReady, "summary", ko);
                Assert.That(status.Headline, Is.EqualTo(ko ? korean : english));
                var unavailable = ko ? "사용 불가" : "unavailable";
                Assert.That(status.Detail, Does.Contain("Hierarchy: " + (hierarchy ? "summary" : unavailable)));
                Assert.That(status.Detail, Does.Contain("Transform: " + (transform ? (ko ? "준비됨" : "ready") : unavailable)));
            }
        }

        [TestCase(TeamForgeConnectionState.Connecting, "◐ Connecting…", "◐ 연결 중…", "establishing", "세션에 연결")]
        [TestCase(TeamForgeConnectionState.Handshaking, "◐ Connecting…", "◐ 연결 중…", "establishing", "세션에 연결")]
        [TestCase(TeamForgeConnectionState.Reconnecting, "◐ Waiting to reconnect…", "◐ 재연결 대기 중…", "waiting to retry", "다시 연결할 때까지")]
        [TestCase(TeamForgeConnectionState.Disconnecting, "◐ Disconnecting…", "◐ 연결 해제 중…", "leaving", "나가고")]
        [Category("Trial")] public void GuestProgressDistinguishesLeavingFromConnecting(
            TeamForgeConnectionState state, string english, string korean, string detail, string koreanDetail)
        {
            foreach (var ko in new[] { false, true })
            {
                var status = TeamForgeHomeWindow.GuestConnectionProgress(state, null, ko);
                Assert.That(status.Headline, Is.EqualTo(ko ? korean : english));
                Assert.That(status.Detail, Does.Contain(ko ? koreanDetail : detail));

                var previous = TeamForgeHomeWindow.GuestConnectionProgress(state, "previous error", ko);
                Assert.That(previous.Headline, Is.EqualTo(status.Headline));
                Assert.That(previous.Detail, Is.EqualTo(state == TeamForgeConnectionState.Disconnecting
                    ? status.Detail : "previous error"));
            }
        }

        [TestCase("invalid_join_code", "session code", "세션 코드")]
        [TestCase("scene_unsaved_changes", "unsaved changes", "저장하지 않은")]
        [TestCase("scene_open_cancelled", "Join cancelled", "참가 취소")]
        [TestCase("scene_open_failed", "Check the Host Scene", "호스트 씬을 확인")]
        [TestCase("scene_baseline_unreadable", "Check the Host Scene", "호스트 씬을 확인")]
        [TestCase("scene_not_open", "Check the Host Scene", "호스트 씬을 확인")]
        [TestCase("collaboration_already_connected", "operation is active", "작업이 진행")]
        [TestCase("future_join_failure", "TeamForge", "TeamForge")]
        [Category("Trial")] public void GuestJoinFailureOffersOneWorkingCopyAndClose(string code, string english, string korean)
        {
            foreach (var ko in new[] { false, true })
            foreach (var copy in new[] { false, true })
            {
                var calls = 0;
                var action = TeamForgeRecoveryUx.PromptGuestJoin(code, true, (en, kr) => ko ? kr : en,
                    (title, message, ok, cancel) =>
                    {
                        calls++;
                        Assert.That(title, Does.Contain(ko ? korean : english));
                        Assert.That(message, Does.Contain(code));
                        Assert.That(ok, Is.EqualTo(ko ? "진단 복사" : "Copy diagnostics"));
                        Assert.That(cancel, Is.EqualTo(ko ? "닫기" : "Close"));
                        return copy;
                    },
                    (title, message, ok, cancel, alt) => throw new InvalidOperationException("Unexpected third action."));
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(action, Is.EqualTo(copy
                    ? TeamForgeRecoveryUx.GuestJoinAction.CopyDiagnostics : TeamForgeRecoveryUx.GuestJoinAction.Close));
            }
        }

        [TestCase("scene_baseline_mismatch", true)]
        [TestCase("scene_baseline_mismatch", false)]
        [TestCase("project_identity_mismatch", true)]
        [TestCase("project_identity_mismatch", false)]
        [Category("Trial")] public void GuestJoinMismatchKeepsRecoverySeparateFromCopyAndClose(string code, bool windows)
        {
            var launcher = windows && code == "scene_baseline_mismatch";
            var primary = launcher ? TeamForgeRecoveryUx.GuestJoinAction.SwitchToLauncher
                : TeamForgeRecoveryUx.GuestJoinAction.OpenProjectTools;
            foreach (var button in new[] { 0, 1, 2 })
            {
                var action = TeamForgeRecoveryUx.PromptGuestJoin(code, windows, (en, kr) => en,
                    (title, message, ok, cancel) => throw new InvalidOperationException("Missing recovery action."),
                    (title, message, ok, cancel, alt) =>
                    {
                        Assert.That(message, Does.Contain(code));
                        Assert.That(ok, Is.EqualTo(launcher ? "Switch to Guest Launcher" : "Open Project Tools"));
                        Assert.That(cancel, Is.EqualTo("Close"));
                        Assert.That(alt, Is.EqualTo("Copy diagnostics"));
                        return button;
                    });
                Assert.That(action, Is.EqualTo(button == 0 ? primary : button == 2
                    ? TeamForgeRecoveryUx.GuestJoinAction.CopyDiagnostics : TeamForgeRecoveryUx.GuestJoinAction.Close));
            }
        }

        [TestCase(TeamForgeHostFlowState.Preflighting, false)]
        [TestCase(TeamForgeHostFlowState.Ready, false)]
        [TestCase(TeamForgeHostFlowState.Stopping, false)]
        [TestCase(TeamForgeHostFlowState.Idle, true)]
        [Category("Trial")] public void StaleLanMenuSelectionDoesNotCommitAndIdleSelectionPreservesPort(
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
        [Category("Trial")] public void HostCodeGenerationCannotCommitAfterOwnershipChangesDuringConfirmation(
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

        [TestCase("missing-folder", 0, false)]
        [TestCase("wrong-project", 0, false)]
        [TestCase("cancel", 1, false)]
        [TestCase("identity-changed", 1, false)]
        [TestCase("manifest-removed", 1, false)]
        [TestCase("reconnect", 1, false)]
        [TestCase("host-started", 1, false)]
        [TestCase("new-dirty-scene", 1, false)]
        [TestCase("same-project-new-revision", 1, true)]
        [TestCase("unchanged", 1, true)]
        [Category("Trial")] public void MatchingProjectSwitchRechecksAfterSave(string change, int prompts, bool expected)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("Preserve an existing collaboration.");
            var createsScene = change == "new-dirty-scene";
            var arguments = Environment.GetCommandLineArgs();
            if (createsScene && (!UnityEngine.Application.isBatchMode ||
                (Array.IndexOf(arguments, "-teamforgeCiE2E") < 0 &&
                 Array.IndexOf(arguments, "-teamforgeCiLockContentionE2E") < 0)))
                Assert.Ignore("Only replace Scenes in a disposable TeamForge test project.");

            var root = Path.Combine(Path.GetTempPath(), "teamforge-switch-" + Guid.NewGuid().ToString("N"));
            var manifest = Path.Combine(root, "Packages", "manifest.json");
            var setHost = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var originalState = TeamForgeHostFlow.State;
            var desired = typeof(TeamForgeConnectionService).GetField("_connectionDesired",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var extra = default(UnityEngine.SceneManagement.Scene);
            var disposablePath = "Assets/__TeamForgeSwitch_" + Guid.NewGuid().ToString("N") + ".unity";
            var ownsSceneSetup = false;
            const string other = "4f494d5a-8eb8-4d2d-9aa2-9f5f955a7b20";
            var saves = 0;
            var opens = 0;
            var pending = "previous";
            void WriteDescriptor(string uuid, long revision) => File.WriteAllText(
                Path.Combine(root, TeamForgeProjectContract.DescriptorRelativePath),
                UnityEngine.JsonUtility.ToJson(new TeamForgeProjectDescriptor
                {
                    projectUuid = uuid, unityVersion = "6000.3.21f1", baselineRevision = revision,
                    manifestHash = TestProjectData.ManifestHash, descriptorHash = TestProjectData.DescriptorHash,
                }));
            bool ConfirmSave()
            {
                saves++;
                if (change == "identity-changed") WriteDescriptor(other, 1);
                if (change == "manifest-removed") File.Delete(manifest);
                if (change == "same-project-new-revision") WriteDescriptor(TestProjectData.ProjectUuid, 2);
                if (change == "reconnect") desired.SetValue(null, true);
                if (change == "host-started") setHost.Invoke(null, new object[] { TeamForgeHostFlowState.Preflighting });
                if (change == "new-dirty-scene")
                {
                    extra = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    EditorSceneManager.MarkSceneDirty(extra);
                }
                return change != "cancel";
            }

            try
            {
                Directory.CreateDirectory(Path.Combine(root, "Assets"));
                Directory.CreateDirectory(Path.Combine(root, "Packages"));
                Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
                File.WriteAllText(manifest, "{}");
                File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.21f1");
                WriteDescriptor(change == "wrong-project" ? other : TestProjectData.ProjectUuid, 1);
                if (createsScene)
                {
                    // Unity refuses additive creation while an untitled Scene is open.
                    var initial = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    ownsSceneSetup = true;
                    Assert.That(EditorSceneManager.SaveScene(initial, disposablePath), Is.True);
                }

                // Both effects share one commit boundary. Never change real EditorPrefs or launch another Editor.
                var accepted = TeamForgeHomeWindow.TrySwitchToMatchingProject(
                    change == "missing-folder" ? null : root, TestProjectData.ProjectUuid, ConfirmSave,
                    () => { pending = "new"; opens++; }, out var error);
                Assert.That(saves, Is.EqualTo(prompts));
                Assert.That(accepted, Is.EqualTo(expected), error);
                Assert.That(opens, Is.EqualTo(expected ? 1 : 0));
                Assert.That(pending, Is.EqualTo(expected ? "new" : "previous"));
                Assert.That(string.IsNullOrEmpty(error), Is.EqualTo(expected || change == "cancel"));
                if (change == "new-dirty-scene") Assert.That(extra.isLoaded && extra.isDirty, Is.True);
            }
            finally
            {
                if (change == "reconnect") desired.SetValue(null, false);
                if (change == "host-started") setHost.Invoke(null, new object[] { originalState });
                if (extra.IsValid() && extra.isLoaded) EditorSceneManager.CloseScene(extra, true);
                if (ownsSceneSetup)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    UnityEditor.AssetDatabase.DeleteAsset(disposablePath);
                }
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestCase(TeamForgeHostFlowState.Preflighting)]
        [TestCase(TeamForgeHostFlowState.AwaitingPublishConfirmation)]
        [TestCase(TeamForgeHostFlowState.Stopping)]
        [Category("Trial")] public void SceneSaveAndOpenCallbacksCannotApplyJoinSettingsDuringHostTransitions(TeamForgeHostFlowState blockedState)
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
        [Category("Trial")] public void HomeSessionActionsRespectHostTransitionsAndConfirmation(TeamForgeHostFlowState blockedState)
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

        [Test]
        [Category("Trial")] public void HomeConfigurationIsLockedWhileAnUnconfirmedHostMayStillOwnLiveChildren()
        {
            foreach (TeamForgeConnectionState connection in Enum.GetValues(typeof(TeamForgeConnectionState)))
            foreach (TeamForgeHostFlowState host in Enum.GetValues(typeof(TeamForgeHostFlowState)))
            foreach (var desired in new[] { false, true })
            foreach (var busy in new[] { false, true })
            foreach (var mayOwnLiveChildren in new[] { false, true })
            {
                var expected = !desired && !busy && !mayOwnLiveChildren &&
                    (connection == TeamForgeConnectionState.Disconnected || connection == TeamForgeConnectionState.Faulted) &&
                    (host == TeamForgeHostFlowState.Idle || host == TeamForgeHostFlowState.NeedsAction);
                Assert.That(
                    TeamForgeHomeWindow.CanEditConnectionConfiguration(connection, desired, host, busy, mayOwnLiveChildren),
                    Is.EqualTo(expected),
                    $"{connection}/{host}/{desired}/{busy}/{mayOwnLiveChildren}");
            }
        }

        [Test]
        [Category("Trial")] public void NeedsActionHostThatMayStillServeGuestsKeepsConnectionSettingsLocked()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var ownedChildren = typeof(TeamForgeHostFlow).GetField("_bridgeMayOwnChildren",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.That(ownedChildren, Is.Not.Null, "Host ownership tracking changed; review this regression fixture.");
            var field = new TextField { isDelayed = true, value = "saved-host" };
            var saved = field.value;
            var commits = 0;
            var applied = new List<string>();
            void Commit(string value)
            {
                saved = value;
                commits++;
            }

            try
            {
                // A Host that failed before owning children stays editable, so a broken
                // start can still be repaired without a Stop round-trip.
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.NeedsAction });
                Assert.That(TeamForgeHostFlow.MayOwnLiveHostChildren, Is.False);
                Assert.That(TeamForgeHomeWindow.CanEditConnectionConfiguration(), Is.True);

                // An unconfirmed stop or revoked health proof keeps the owned Seed alive
                // while the Editor disconnects and reports NeedsAction.
                ownedChildren.SetValue(null, true);
                Assert.That(TeamForgeHostFlow.MayOwnLiveHostChildren, Is.True);
                Assert.That(TeamForgeHostFlow.IsBusy, Is.False,
                    "NeedsAction is not a transitional state; ownership alone must lock settings.");
                Assert.That(TeamForgeHomeWindow.CanEditConnectionConfiguration(), Is.False,
                    "Editing host, routing or credential settings can invalidate the live Guest session.");

                field.SetValueWithoutNotify("late-host");
                TeamForgeHomeWindow.ApplyDelayedConfigurationEdit(field, () => saved, Commit, field.value);
                Assert.That(field.value, Is.EqualTo("saved-host"));
                Assert.That(commits, Is.Zero);

                Assert.That(TeamForgeHomeWindow.TrySelectHostLanAddress(
                    "http://127.0.0.1:6021", "192.168.10.25", applied.Add, out var selectionError), Is.False);
                Assert.That(selectionError, Is.Empty);
                Assert.That(TeamForgeHomeWindow.TryRegenerateHostAccessCode(false, null, applied.Add), Is.False);
                Assert.That(TeamForgeHomeWindow.TryBeginHomeSessionAction(null, () => applied.Add("action")), Is.False);
                Assert.That(applied, Is.Empty);

                ownedChildren.SetValue(null, false);
                Assert.That(TeamForgeHomeWindow.CanEditConnectionConfiguration(), Is.True,
                    "Settings reopen once the ownership is released.");
                field.SetValueWithoutNotify("next-host");
                TeamForgeHomeWindow.ApplyDelayedConfigurationEdit(field, () => saved, Commit, field.value);
                Assert.That(saved, Is.EqualTo("next-host"));
                Assert.That(commits, Is.EqualTo(1));
            }
            finally
            {
                ownedChildren.SetValue(null, false);
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
            }
        }
    }
}
