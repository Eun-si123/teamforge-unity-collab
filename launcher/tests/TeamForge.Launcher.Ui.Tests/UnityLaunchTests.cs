using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Version = "6000.3.21f1";
    private const string PublicCode = "public-synthetic-handoff-code";

    public static void HealthyActive(Action pump)
    {
        using var f = new Fixture(pump);
        f.WriteCurrentPointer(3);
        f.UseProductionOnlinePreparation();
        f.Wait(f.OpenActive());
        Require(f.Starts == 1, "Healthy Active should start exactly once.");
        Require(f.Status.Text.StartsWith($"Unity {Version} started", StringComparison.Ordinal)
            && f.Status.Text.Contains("finish loading", StringComparison.Ordinal)
            && f.Status.Text.Contains("check the collaboration connection", StringComparison.Ordinal),
            "Process start must not imply that Unity finished loading or joined collaboration.");
        Require(f.TokenSeen && f.LastStartInfo is not null, "Active start must receive the selected working code.");
        Require(!f.LastStartInfo!.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable),
            "The process-start environment must retire its access-code copy.");
        Require(Get(f.Window, "_pendingAccessCode") is null && Get(f.Window, "_readyProject") is null,
            "Successful Active launch must retire working state.");
        Require(f.Refreshed is not null && File.Exists(f.Refreshed.HandoffPath),
            "A started Unity must retain its one-shot handoff for consumption.");
        Require(f.PreparedOnline is not null && f.PreparedOnline.CanonicalActivePath == f.Project.ActivePath &&
            f.LastStartInfo.ArgumentList[1] == f.PreparedOnline.UnityVisiblePath &&
            f.LastStartInfo.Environment["TEAMFORGE_GUEST_HANDOFF_PATH"] == f.Refreshed!.HandoffPath,
            "The production guards must launch the exact current project online.");
    }

    public static void ChangedActivePointer(Action pump, bool afterRefresh, bool canReopenOffline = true)
    {
        using var f = new Fixture(pump);
        var localEdit = Path.Combine(f.Project.ActivePath, "Assets", "local-scene-note.txt");
        const string localEditText = "Guest-only edit, keep this file.";
        File.WriteAllText(localEdit, localEditText);
        f.WriteCurrentPointer(afterRefresh ? 3 : 4);
        f.UseProductionOnlinePreparation(afterRefresh ? () =>
        {
            f.WriteCurrentPointer(4);
            if (!canReopenOffline)
                File.WriteAllText(Path.Combine(f.Project.ActivePath, "ProjectSettings", "ProjectVersion.txt"),
                    "m_EditorVersion: 6000.3.28f1\n");
        } : null);
        f.Wait(f.OpenActive());
        Require(f.Starts == 0, "A superseded Active project must not start online.");
        Require(f.Status.Text.Contains("Receive it again", StringComparison.Ordinal),
            "A stale online launch must direct the Guest to receive again.");
        Require(((TextBox)f.Window.FindName("DiagnosticsTextBox")).Text.Contains(
            "no longer the current version", StringComparison.Ordinal),
            "The rejection must be the freshness check, not an unrelated path or startup error.");
        Require(File.Exists(f.Project.HandoffPath) == !afterRefresh,
            "A stale generation noticed before refresh must leave the source handoff untouched.");
        Require(afterRefresh
            ? f.Refreshed is not null && !File.Exists(f.Refreshed.HandoffPath)
            : f.Refreshed is null, "Do not retain a refreshed handoff for a launch that was blocked.");
        Require(File.Exists(localEdit) && File.ReadAllText(localEdit) == localEditText,
            "Blocking the launch must preserve the earlier project's local edits.");
        var offlineButton = (Button)f.Window.FindName("OpenExistingProjectButton");
        Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: guest_online_project_superseded",
            "Do not show a generic launch failure when the current version changed.");
        if (!canReopenOffline)
        {
            var summary = (TextBlock)f.Window.FindName("ExistingProjectSummaryText");
            Require(summary.Visibility == Visibility.Collapsed && summary.Text.Length == 0 &&
                offlineButton.Visibility != Visibility.Visible && Get(f.Window, "_existingVerifiedProject") is null,
                "Do not offer an offline launch when the previous folder can no longer be verified.");
            return;
        }
        Require(offlineButton.Visibility == Visibility.Visible && offlineButton.IsEnabled,
            "The earlier verified project must be available as an explicit offline recovery action.");
        f.Wait(f.OpenExisting());
        Require(f.Starts == 1 && f.ExistingValidated && f.LastStartInfo is not null &&
            !f.LastStartInfo.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH") &&
            !f.LastStartInfo.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable),
            "Explicit offline recovery must reverify the earlier version and start without a handoff or access code.");
    }

    public static void ReceiveCompletion(Action pump, bool cancel)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        var validations = 0;
        f.ValidateActive = (_, _, _, _) => ++validations == 1 ? gate.Task : Task.FromResult(f.Project);
        f.Install();
        var receive = f.CompleteReceive();
        var stageCard = (Border)f.Window.FindName("ReadyBorder");
        Require(validations == 1 && !receive.IsCompleted && stageCard.Visibility == Visibility.Collapsed,
            "Receive must not present verified files until final Active validation completes.");
        if (cancel)
        {
            Set(f.Window, "_cancellingReceive", true); // Same intent set synchronously by the tested real-Bridge control owner.
            typeof(MainWindow).GetMethod("ClearPendingAccessCode", Private)!.Invoke(f.Window, new object[] { false });
        }
        gate.SetResult(f.Project);
        f.Wait(receive);
        Require(f.Starts == (cancel ? 0 : 1), "Late cancellation must suppress automatic Unity start; healthy completion still starts once.");
        var progress = (ProgressBar)f.Window.FindName("ReceiveProgress");
        Require(progress.Value == 100 && !progress.IsIndeterminate,
            "A committed and verified receive stays complete even when automatic opening is cancelled.");
        if (!cancel)
        {
            Require(stageCard.Visibility == Visibility.Collapsed
                && f.Status.Text.Contains("finish loading", StringComparison.Ordinal)
                && f.Status.Text.Contains("check the collaboration connection", StringComparison.Ordinal),
                "Process start must replace the files card with loading and join guidance, not collaboration readiness.");
        }
        if (cancel)
        {
            Require(ReferenceEquals(Get(f.Window, "_readyProject"), f.Project) && Get(f.Window, "_receiving") is false,
                "Already committed and validated Active must remain available for manual opening.");
            Require(stageCard.Visibility == Visibility.Visible
                && ((Button)f.Window.FindName("OpenUnityButton")).IsEnabled,
                "Cancelled automatic opening must offer the normal manual verified-project action.");
            var stageText = (TextBlock)f.Window.FindName("ReadyStageText");
            var nextStep = (TextBlock)f.Window.FindName("ReadyNextStepText");
            Require(stageText.Text == "Project files received and verified"
                && ((TextBlock)f.Window.FindName("ReadySummaryText")).Text.Contains(Version, StringComparison.Ordinal)
                && nextStep.Text.Contains("wait for loading", StringComparison.Ordinal)
                && nextStep.Text.Contains("check the collaboration connection", StringComparison.Ordinal),
                "Manual opening distinguishes verified files, pending Unity loading and collaboration connection.");
            Require(f.Status.Text.Contains("Automatic Unity opening was cancelled", StringComparison.Ordinal), "Cancellation outcome must explain manual opening.");
            Require(f.Refreshed is null && File.Exists(f.Project.HandoffPath) && Directory.Exists(f.Project.ActivePath),
                "Cancellation must not refresh a handoff or remove committed Active data.");
            Set(f.Window, "_runtimeReady", true);
            ((TextBox)f.Window.FindName("InviteTextBox")).Text = "public replacement invite";
            Require(progress.Value == 0 && !progress.IsIndeterminate && stageCard.Visibility == Visibility.Collapsed
                && f.Status.Text.StartsWith("Invite not yet verified.", StringComparison.Ordinal),
                "A new invite must retire the verified receive card, progress and status together.");
        }
    }

    public static void CloseDuringReceiveCompletion(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        f.ValidateActive = (_, _, _, _) => gate.Task;
        f.Install();
        var receive = f.CompleteReceive();
        f.Window.Close();
        pump();
        gate.SetResult(f.Project);
        f.Wait(receive);
        Require(f.Starts == 0 && Get(f.Window, "_readyProject") is null,
            "Closing final receive validation must not publish ready state or start Unity.");
    }

    public static void InviteDuringValidation(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        f.ValidateActive = (_, _, _, _) => gate.Task;
        f.Install();
        var task = f.OpenActive();
        Require(f.Status.Text == "Checking the received project before opening Unity…" && f.Starts == 0,
            "While Active validation is pending, show the check rather than claiming Unity started.");
        f.ChangeContext();
        gate.SetResult(f.Project);
        f.Wait(task);
        Require(f.Starts == 0 && Get(f.Window, "_readyProject") is null,
            "Late validation resurrected or opened the previous invite's project.");
        Require(f.Status.Text == "new public context", "Late validation overwrote the newer UI.");
    }

    public static void CloseDuringValidation(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        CancellationToken observed = default;
        f.ValidateActive = (_, _, _, token) => { observed = token; return gate.Task; };
        f.Install();
        var task = f.OpenActive();
        f.Window.Close();
        pump();
        Require(observed.IsCancellationRequested, "Close must cancel its owned Unity operation.");
        Require(f.Closed == 0, "Close must wait for Unity-operation cleanup.");
        gate.SetResult(f.Project);
        f.Wait(task);
        WaitUntil(() => f.Closed == 1, pump, "Close did not finish after Unity cleanup.");
        Require(f.Starts == 0, "Closing validation must never start Unity.");
    }

    public static void InviteDuringProbe(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate<VerifiedUnityEditor?>(f.Editor);
        f.ValidateActive = (_, _, _, _) => Task.FromResult(f.Project);
        f.FindEditor = (_, _) => gate.Task;
        f.Install();
        var task = f.OpenActive();
        Require(f.Status.Text == $"Checking for Unity {Version}…" && f.Starts == 0,
            "While the exact Editor probe is pending, identify its version without claiming Unity started.");
        f.ChangeContext();
        gate.SetResult(f.Editor);
        f.Wait(task);
        Require(f.Starts == 0 && f.Refreshed is null, "Stale Editor probe reached handoff refresh or launch.");
        Require(f.Status.Text == "new public context", "Stale probe overwrote current UI.");
    }

    public static void AutomaticProbeFailureKeepsVerifiedReceive(Action pump)
    {
        foreach (var (failure, manualFailure, manualCode) in new (Exception, Exception, string)[]
        {
            (new TimeoutException("public slow probe"), new TimeoutException("public manual probe timeout"), "unity_version_probe_timeout"),
            (new InvalidDataException("public mismatched probe"), new InvalidDataException("public manual wrong version"), "unity_version_mismatch"),
            (new Win32Exception(5, "public OS Editor probe start refusal"), new Win32Exception(193, "public invalid executable"), "unity_executable_unavailable"),
            (new UnauthorizedAccessException("public Editor path access refusal"), new UnauthorizedAccessException("public manual access refusal"), "unity_executable_unavailable"),
            (new FileNotFoundException("public Editor disappeared after discovery"), new Win32Exception(2, "public missing executable"), "unity_executable_unavailable"),
            (new DirectoryNotFoundException("public Editor directory disappeared during verification"), new IOException("public manual probe I/O failure"), "unity_executable_unavailable"),
            (new IOException("public automatic Editor probe could not confirm exit"), new FileNotFoundException("public manual Editor disappeared"), "unity_executable_unavailable"),
            (new InvalidOperationException("public automatic Editor probe did not start"), new InvalidOperationException("public manual Editor probe did not start"), "unity_executable_unavailable"),
        })
        {
            using var f = new Fixture(pump);
            f.FindEditor = (_, _) => Task.FromException<VerifiedUnityEditor?>(failure);
            f.Install();
            f.Wait(f.OpenActive());

            Require(f.Starts == 0 && f.Refreshed is null && File.Exists(f.Project.HandoffPath),
                "An automatic probe failure must leave the original verified handoff untouched.");
            Require(ReferenceEquals(Get(f.Window, "_readyProject"), f.Project) &&
                Get(f.Window, "_pendingAccessCode") is string code && code == PublicCode,
                "Automatic discovery failure must retain the verified receive just like an absent Editor.");
            var choose = (Button)f.Window.FindName("ChooseUnityRecoveryButton");
            Require(choose.Visibility == Visibility.Visible && choose.IsEnabled,
                "A different executable can be selected without re-receiving.");
            Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: unity_executable_unavailable",
                "An automatic Editor check failure is not an Active project launch failure.");

            var originalHandoff = File.ReadAllBytes(f.Project.HandoffPath);
            var verificationAttempts = 0;
            f.VerifyEditor = (_, _, _) => ++verificationAttempts == 1
                ? Task.FromException<VerifiedUnityEditor>(manualFailure)
                : Task.FromResult(f.Editor);
            f.Install();

            f.Wait(f.VerifyChosenEditor());
            Require(verificationAttempts == 1 && f.Starts == 0 && f.Refreshed is null &&
                Get(f.Window, "_explicitlyVerifiedEditor") is null && choose.IsEnabled,
                "An unsuccessful manual check must leave another attempt available without opening Unity.");
            Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == $"Code: {manualCode}",
                "The manual check must not report a version mismatch when Windows could not inspect the executable.");
            Require(ReferenceEquals(Get(f.Window, "_readyProject"), f.Project) &&
                Get(f.Window, "_pendingAccessCode") is string retryCode && retryCode == PublicCode &&
                File.ReadAllBytes(f.Project.HandoffPath).SequenceEqual(originalHandoff),
                "The manual failure must preserve the same verified receive and untouched handoff.");

            f.Wait(f.VerifyChosenEditor());
            Require(verificationAttempts == 2 && ReferenceEquals(Get(f.Window, "_explicitlyVerifiedEditor"), f.Editor) &&
                f.Starts == 0 && f.Refreshed is null,
                "Retry must verify the exact Editor before performing any launch preparation.");
            f.Wait(f.OpenActive());
            f.Wait(f.OpenActive());
            Require(f.Starts == 1 && f.TokenSeen && Get(f.Window, "_readyProject") is null,
                "The verified Editor must open the preserved receive once, then retire it.");
        }
    }

    public static void InviteAfterRefresh(Action pump)
    {
        using var f = new Fixture(pump);
        // Refresh must be reached by this operation. Pre-creating it would
        // retire the source before the asynchronous current-project preflight.
        TaskCompletionSource<VerifiedActiveProject>? gate = null;
        f.Refresh = async (project, token) =>
        {
            var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(project, cancellationToken: token);
            f.Refreshed = refreshed;
            gate = f.Gate(refreshed);
            return await gate.Task;
        };
        f.Install();
        var task = f.OpenActive();
        WaitUntil(() => gate is not null, pump, "Open did not reach an actual refreshed handoff.");
        var refreshed = f.Refreshed!;
        Require(f.Starts == 0 && File.Exists(refreshed.HandoffPath) && !File.Exists(f.Project.HandoffPath),
            "Refresh must create its owned handoff and retire only its verified source before cancellation.");
        f.ChangeContext();
        gate!.SetResult(refreshed);
        f.Wait(task);
        Require(f.Starts == 0 && !File.Exists(refreshed.HandoffPath),
            "Cancelled launch started or retained its unused refreshed handoff.");
        Require(File.Exists(f.UnrelatedHandoff) && Directory.Exists(f.Project.ActivePath),
            "Cancellation removed unrelated handoff or Active data.");
        Require(f.Status.Text == "new public context", "Cancelled refresh overwrote the replacement context.");
    }

    public static void InviteDuringPathPreparation(Action pump)
    {
        using var f = new Fixture(pump);
        var prepared = f.Prepare(f.Project).GetAwaiter().GetResult();
        var gate = f.Gate(prepared);
        var preparing = false;
        f.PrepareActive = (_, _) => { preparing = true; return gate.Task; };
        f.Install();
        var task = f.OpenActive();
        WaitUntil(() => preparing, pump, "Refresh did not reach path gate.");
        Require(f.Status.Text == "Preparing the received project for Unity…" && f.Starts == 0,
            "A pending path preparation must not look like a started Unity process.");
        f.ChangeContext();
        gate.SetResult(prepared);
        f.Wait(task);
        Require(f.Starts == 0 && !File.Exists(f.Refreshed!.HandoffPath),
            "Late path preparation started Unity or retained unused handoff.");
        Require(f.Status.Text == "new public context", "Old launch overwrote replacement context.");
    }

    public static void DuplicateOpen(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        var calls = 0;
        f.ValidateActive = (_, _, _, _) => { calls++; return gate.Task; };
        f.Install();
        var first = f.OpenActive();
        var second = f.OpenActive();
        Require(calls == 1 && second.IsCompleted, "Repeated open started another validation pipeline.");
        gate.SetResult(f.Project);
        f.Wait(first);
        f.Wait(second);
        Require(f.Starts == 1, "Repeated open must produce exactly one start.");
    }

    public static void CloseDuringPathPreparation(Action pump)
    {
        using var f = new Fixture(pump);
        var prepared = f.Prepare(f.Project).GetAwaiter().GetResult();
        var gate = f.Gate(prepared);
        f.PrepareActive = (_, _) => gate.Task;
        f.Install();
        var task = f.OpenActive();
        WaitUntil(() => f.Refreshed is not null, pump, "Close scenario did not reach refreshed handoff.");
        f.Window.Close();
        pump();
        Require(f.Closed == 0, "Window closed before unused handoff cleanup could run.");
        gate.SetResult(prepared);
        f.Wait(task);
        WaitUntil(() => f.Closed == 1, pump, "Window did not finish after handoff cleanup.");
        Require(f.Starts == 0 && !File.Exists(f.Refreshed!.HandoffPath)
            && File.Exists(f.UnrelatedHandoff) && Directory.Exists(f.Project.ActivePath),
            "Close failed to retire only its unused handoff before finishing.");
    }

    public static void LateFailure(Action pump)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Project);
        f.ValidateActive = (_, _, _, _) => gate.Task;
        f.Install();
        var task = f.OpenActive();
        f.ChangeContext();
        Set(f.Window, "_readyProject", f.Project); // Same identity, new invite context.
        Set(f.Window, "_readyResult", f.Result.RootElement.Clone());
        Set(f.Window, "_pendingAccessCode", PublicCode);
        gate.SetException(new IOException("public synthetic late validation failure"));
        f.Wait(task);
        Require(ReferenceEquals(Get(f.Window, "_readyProject"), f.Project)
            && Equals(Get(f.Window, "_pendingAccessCode"), PublicCode),
            "Late failure cleared the newer ready project or credential.");
        Require(f.Status.Text == "new public context", "Late failure replaced current presentation.");
    }

    public static void InvalidHandoffThenFreshReceive(Action pump, bool truncated)
    {
        using var f = new Fixture(pump);
        var original = File.ReadAllBytes(f.Project.HandoffPath);
        var damaged = truncated
            ? "{\"sessionJoinCode\":\"" + PublicCode
            : "{\"sessionJoinCode\":\"" + PublicCode + "\",!}";
        File.WriteAllText(f.Project.HandoffPath, damaged);
        // Match the damaged bytes' hash so the test reaches the real JSON parser,
        // rather than passing solely because the integrity check rejected a changed file.
        using var result = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            activePath = f.Project.ActivePath,
            unityVersion = Version,
            handoffPath = f.Project.HandoffPath,
            handoffSha256 = PathSafety.Sha256FileAsync(f.Project.HandoffPath).GetAwaiter().GetResult(),
        }));
        Set(f.Window, "_readyResult", result.RootElement.Clone());

        f.Wait(f.OpenActive());

        var context = (DiagnosticContext)Get(f.Window, "_diagnosticContext")!;
        var history = (DiagnosticHistory)Get(f.Window, "_diagnosticHistory")!;
        Require(context.StableErrorCode == "unity_open_failed"
            && context.DetailedErrorMessage == "The guest handoff contains invalid JSON."
            && ((Border)f.Window.FindName("FailureBorder")).Visibility == Visibility.Visible,
            "Invalid JSON must become a stable, visible launch failure.");
        Require(!history.BuildCopyBundle(context).Contains(PublicCode, StringComparison.Ordinal)
            && !((TextBox)f.Window.FindName("DiagnosticsTextBox")).Text.Contains(PublicCode, StringComparison.Ordinal),
            "Invalid handoff contents must not reach diagnostics.");
        Require(f.Starts == 0 && f.Refreshed is null && Get(f.Window, "_pendingAccessCode") is null
            && Get(f.Window, "_readyProject") is null && Get(f.Window, "_readyResult") is null
            && Get(f.Window, "_unityOperation") is null
            && !((Button)f.Window.FindName("OpenUnityButton")).IsEnabled,
            "Failed handoff must retire the old launch context without starting Unity.");
        Require(File.Exists(f.UnrelatedHandoff) && Directory.Exists(f.Project.ActivePath),
            "Launch failure must preserve unrelated handoffs and the verified project.");

        File.WriteAllBytes(f.Project.HandoffPath, original);
        f.Wait(f.CompleteReceive());
        Require(f.Starts == 1 && f.Refreshed is not null && File.Exists(f.Refreshed.HandoffPath)
            && ((Border)f.Window.FindName("FailureBorder")).Visibility != Visibility.Visible,
            "A new verified receive must clear the failure and permit exactly one launch.");
        Require(!f.TokenSeen, "The new launch must not inherit the failed attempt's transient code.");
    }

    public static void AmbiguousStartupKeepsHandoff(Action pump)
    {
        using var f = new Fixture(pump);
        f.Install(_ => throw new GuestStartupOutcomeUnknownException());
        f.Wait(f.OpenActive());
        Require(f.Starts == 1 && f.Refreshed is not null && File.Exists(f.Refreshed.HandoffPath),
            "Potentially started child must keep its refreshed handoff.");
        Require(Get(f.Window, "_pendingAccessCode") is null && Get(f.Window, "_readyProject") is null &&
            f.LastStartInfo is not null && !f.LastStartInfo.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable),
            "Unknown outcome must retire launch capability and transient credentials.");
        Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: unity_startup_unknown",
            "Unknown startup must not be presented as a confirmed failed launch.");
        AssertStartupReminder(f, pump, "unity_startup_unknown");
    }

    public static void PreviousStartupBlockedRemainsDistinct(Action pump)
    {
        using var f = new Fixture(pump);
        var store = (LauncherStateStore)Get(f.Window, "_stateStore")!;
        var old = f.Project.ActivePath + "-previous";
        store.Save(store.Load() with { LastOpenedProjectPath = old, LastOpenedRetainedProjectPath = old });
        f.BlockStartup = true;
        f.Install();
        f.Wait(f.OpenActive());
        Require(f.Starts == 0 && f.Refreshed is not null && !File.Exists(f.Refreshed.HandoffPath) &&
            Get(f.Window, "_pendingAccessCode") is null && Get(f.Window, "_readyProject") is null,
            "Blocked previous startup means no new process; retire only the unused new handoff and credentials.");
        Require(store.Load().LastOpenedProjectPath == old && store.Load().LastOpenedRetainedProjectPath == old,
            "An unresolved startup must not overwrite confirmed folder preferences.");
        AssertStartupReminder(f, pump, "unity_startup_unresolved");
    }

    public static void StartedWithoutReceiptStillShowsLocalRecovery(Action pump)
    {
        using var f = new Fixture(pump);
        var store = (LauncherStateStore)Get(f.Window, "_stateStore")!;
        f.RecordStartup = false;
        f.Install();
        f.Wait(f.OpenExisting());
        Require(f.Starts == 1 && store.Load().LastOpenedProjectPath == f.Project.ActivePath &&
            store.Load().UnconfirmedStartupPath == f.Project.ActivePath &&
            ((StackPanel)f.Window.FindName("StartupCheckPanel")).Visibility == Visibility.Visible &&
            f.Status.Text.Contains("started") && f.Status.Text.Contains("could not be confirmed"),
            "A known process start with uncertain receipt must remain successful and expose recovery.");
        // Control: a later verified same-path successful launch can clear the
        // path-only reminder. Native receipt ownership is tested separately.
        f.RecordStartup = true;
        f.Install();
        f.Wait(f.OpenExisting());
        Require(f.Starts == 2 && store.Load().LastOpenedProjectPath == f.Project.ActivePath &&
            store.Load().UnconfirmedStartupPath is null &&
            ((StackPanel)f.Window.FindName("StartupCheckPanel")).Visibility == Visibility.Collapsed,
            "A later verified same-path start clears only the reminder.");
    }

    private static void AssertStartupReminder(Fixture f, Action pump, string code)
    {
        var paths = (LauncherUserPaths)Get(f.Window, "_userPaths")!;
        var store = new LauncherStateStore(paths);
        Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: " + code &&
            ((TextBox)f.Window.FindName("StartupCheckPath")).Text == f.Project.ActivePath &&
            ((StackPanel)f.Window.FindName("StartupCheckPanel")).Visibility == Visibility.Visible &&
            ((Button)f.Window.FindName("RetryButton")).Visibility == Visibility.Collapsed &&
            ((Button)f.Window.FindName("OpenExistingProjectButton")).Visibility == Visibility.Collapsed &&
            store.Load().UnconfirmedStartupPath == f.Project.ActivePath,
            "The exact unconfirmed folder must be findable, without an ordinary retry or offline launch offer.");
        var reopened = new MainWindow(paths);
        bool closed = false;
        reopened.Closed += (_, _) => closed = true;
        try
        {
            Require(((TextBox)reopened.FindName("StartupCheckPath")).Text == f.Project.ActivePath &&
                ((StackPanel)reopened.FindName("StartupCheckPanel")).Visibility == Visibility.Visible &&
                Get(reopened, "_readyProject") is null && Get(reopened, "_pendingAccessCode") is null,
                "A fresh Launcher recalls the folder only, not launch authority.");
            // Hide is only a preference. A test-owned file standing in for a
            // startup marker must remain unchanged; no marker is inspected or removed by this action.
            var marker = UnityLaunchPolicy.StartupReservationPath(f.Existing);
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, "fixture unresolved marker");
            typeof(MainWindow).GetMethod("HideStartupCheck_Click", Private)!.Invoke(reopened,
                new object[] { reopened, new RoutedEventArgs() });
            Require(store.Load().UnconfirmedStartupPath is null && File.ReadAllText(marker) == "fixture unresolved marker" &&
                ((StackPanel)reopened.FindName("StartupCheckPanel")).Visibility == Visibility.Collapsed,
                "Hiding the reminder must never clear the startup record.");
        }
        finally { reopened.Close(); WaitUntil(() => closed, pump, "Restored startup reminder did not close."); }
    }

    public static void LaunchFailureRedactsWorkingCode(Action pump, bool afterRefresh)
    {
        AssertLaunchFailureRedactsWorkingCode(pump, afterRefresh);
        if (afterRefresh)
        {
            ExecutionAliasVolumeGuidance(pump, existingActive: false);
            ExecutionAliasVolumeGuidance(pump, existingActive: true);
        }
    }

    private static void AssertLaunchFailureRedactsWorkingCode(Action pump, bool afterRefresh)
    {
        using var f = new Fixture(pump);
        // The opt-out input is empty, but the receive-scoped working code still exists.
        Require(((TeamForge.Launcher.AccessCodeInput)f.Window.FindName("AccessCodeBox")).Password.Length == 0,
            "Synthetic launch failure must exercise the no-retention credential path.");
        var failure = new IOException("public synthetic Unity failure: " + PublicCode);
        if (afterRefresh)
            f.PrepareActive = (_, _) => Task.FromException<PreparedUnityLaunchPath>(failure);
        else
            f.ValidateActive = (_, _, _, _) => Task.FromException<VerifiedActiveProject>(failure);
        f.Install();
        f.Wait(f.OpenActive());

        var context = (DiagnosticContext)Get(f.Window, "_diagnosticContext")!;
        var history = (DiagnosticHistory)Get(f.Window, "_diagnosticHistory")!;
        var detail = ((TextBox)f.Window.FindName("DiagnosticsTextBox")).Text;
        var bundle = history.BuildCopyBundle(context);
        Require(!f.Status.Text.Contains(PublicCode, StringComparison.Ordinal)
            && !context.DetailedErrorMessage.Contains(PublicCode, StringComparison.Ordinal)
            && !detail.Contains(PublicCode, StringComparison.Ordinal)
            && !bundle.Contains(PublicCode, StringComparison.Ordinal),
            "Unity launch failure exposed the transient access code in UI or diagnostics.");
        Require(detail.Contains("[redacted]", StringComparison.Ordinal)
            && context.DetailedErrorMessage.Contains("[redacted]", StringComparison.Ordinal),
            "Launch failure must retain useful redacted diagnostic evidence.");
        Require(Get(f.Window, "_pendingAccessCode") is null && Get(f.Window, "_readyProject") is null
            && f.Starts == 0,
            "Failed Unity launch must retire the working code and invalidate ready state.");
        if (afterRefresh)
            Require(f.Refreshed is not null && !File.Exists(f.Refreshed.HandoffPath)
                && File.Exists(f.UnrelatedHandoff) && Directory.Exists(f.Project.ActivePath),
                "Failed Unity launch must remove only its unused refreshed handoff.");
    }

    private static void ExecutionAliasVolumeGuidance(Action pump, bool existingActive)
    {
        using var f = new Fixture(pump);
        var refusal = new ExecutionAliasUnavailableException(
            activeDriveSupported: !existingActive, aliasDriveSupported: existingActive);
        if (existingActive)
            f.PrepareExisting = (_, _) => Task.FromException<PreparedUnityLaunchPath>(refusal);
        else
            f.PrepareActive = (_, _) => Task.FromException<PreparedUnityLaunchPath>(refusal);
        f.Install();
        f.Wait(existingActive ? f.OpenExisting() : f.OpenActive());

        var context = (DiagnosticContext)Get(f.Window, "_diagnosticContext")!;
        var expectedDrive = existingActive ? "The verified Active project drive" : "The execution alias drive";
        Require(f.Status.Text.StartsWith(expectedDrive, StringComparison.Ordinal)
            && f.Status.Text.Contains("choose a shorter Projects folder", StringComparison.OrdinalIgnoreCase),
            "Launch must show the specific volume recovery guidance in the primary status.");
        Require(context.StableErrorCode == "unity_open_failed" && f.Starts == 0
            && Directory.Exists(f.Project.ActivePath),
            "Volume refusal must preserve the stable code and verified project without launching Unity.");
    }

    public static void ExistingActive(Action pump, bool changeContext)
    {
        using var f = new Fixture(pump);
        var prepared = f.Prepare(f.Existing).GetAwaiter().GetResult();
        var gate = f.Gate(prepared);
        var preparing = false;
        f.PrepareExisting = (_, _) =>
        {
            preparing = true;
            return changeContext ? gate.Task : Task.FromResult(prepared);
        };
        f.Install();
        var task = f.OpenExisting();
        if (changeContext)
        {
            WaitUntil(() => preparing, pump, "Existing Active did not reach path preparation.");
            Require(f.ExistingValidated && f.Status.Text == "Preparing the existing project without joining the session…"
                && f.Starts == 0, "The existing-project path must explain that it does not join the failed session.");
            f.ChangeContext();
            gate.SetResult(prepared);
        }
        f.Wait(task);
        Require(f.Starts == (changeContext ? 0 : 1), "Existing Active did not respect its context.");
        if (changeContext) Require(f.Status.Text == "new public context", "Stale existing preparation overwrote current UI.");
        var receipt = (TextBox)f.Window.FindName("LastOpenedProjectPath");
        var panel = (StackPanel)f.Window.FindName("LastOpenedProjectPanel");
        var stored = ((LauncherStateStore)Get(f.Window, "_stateStore")!).Load();
        Require(changeContext
            ? panel.Visibility == Visibility.Collapsed && stored.LastOpenedProjectPath is null
            : panel.Visibility == Visibility.Visible && receipt.Text == f.Existing.ActivePath && stored.LastOpenedProjectPath == f.Existing.ActivePath,
            "Only a successful existing-project launch may update the local folder receipt.");

        if (!changeContext)
        {
            Require(!f.TokenSeen && !f.LastStartInfo!.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"),
                "Existing Active must not inherit realtime handoff or auth state.");
            Require(f.Status.Text.StartsWith($"Unity {Version} started", StringComparison.Ordinal)
                && f.Status.Text.Contains("finish loading", StringComparison.Ordinal)
                && f.Status.Text.Contains("does not join the failed session", StringComparison.Ordinal),
                "Offline recovery must report process start and distinguish it from session join.");
        }
    }

    public static void MetadataFailureRecovery(Action pump)
    {
        using var f = new Fixture(pump);
        Set(f.Window, "_readyProject", null);
        Set(f.Window, "_readyResult", null);
        var show = typeof(MainWindow).GetMethod("ShowBridgeFailure", Private)!;
        foreach (var (reported, verified) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            Set(f.Window, "_existingVerifiedProject", verified ? f.Existing : null);
            using var diagnostics = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                previousVerifiedActiveAvailable = reported,
                activePath = f.Existing.ActivePath,
            }));
            var error = new BridgeException("metadata_too_large", "Project metadata exceeds its limit.",
                "", "fixture: metadata response rejected", diagnostics.RootElement);
            show.Invoke(f.Window, new object[] { error });
            var retry = (Button)f.Window.FindName("RetryButton");
            var invite = (Button)f.Window.FindName("PasteNewInviteButton");
            var copy = (Button)f.Window.FindName("CopyDiagnosticsRecoveryButton");
            var reopen = (Button)f.Window.FindName("OpenExistingProjectButton");
            var guidance = (TextBlock)f.Window.FindName("FailureMessageText");
            var failure = (Border)f.Window.FindName("FailureBorder");
            Require(retry.Visibility == Visibility.Collapsed && invite.Visibility == Visibility.Collapsed &&
                copy.Visibility == Visibility.Visible && failure.Visibility == Visibility.Visible, "Metadata rejection must not suggest a blind retry or new invite.");
            var canOpen = reported && verified;
            Require(reopen.Visibility == (canOpen ? Visibility.Visible : Visibility.Collapsed) &&
                reopen.IsEnabled == canOpen, "The previous-copy action requires a locally verified project.");
            Require(guidance.Text.Contains("metadata", StringComparison.OrdinalIgnoreCase) &&
                guidance.Text.Contains("not the total project size", StringComparison.OrdinalIgnoreCase),
                "The actual recovery UI must name the sharing metadata limit, not the total project size.");
            Require(f.Starts == 0 && Directory.Exists(f.Existing.ActivePath),
                "Displaying recovery must neither start Unity nor remove the existing project.");
        }
    }

    public static void OfflineHostRecovery(Action pump)
    {
        foreach (var (reported, verified) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            using var f = new Fixture(pump);
            Set(f.Window, "_readyProject", null);
            Set(f.Window, "_readyResult", null);
            Set(f.Window, "_existingVerifiedProject", verified ? f.Existing : null);
            using var diagnostics = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                previousVerifiedActiveAvailable = reported,
                activePath = f.Existing.ActivePath,
            }));
            var error = new BridgeException("coordinator_error", "Host cannot be reached.", "",
                "fixture: finished receive with Host offline", diagnostics.RootElement);
            typeof(MainWindow).GetMethod("ShowBridgeFailure", Private)!.Invoke(f.Window, new object[] { error });

            var retry = (Button)f.Window.FindName("RetryButton");
            var reopen = (Button)f.Window.FindName("OpenExistingProjectButton");
            var canOpen = reported && verified;
            Require(retry.Visibility == Visibility.Visible && f.Starts == 0 && !f.ExistingValidated,
                "A Host connection failure must still offer Retry and never open Unity automatically.");
            Require(reopen.Visibility == (canOpen ? Visibility.Visible : Visibility.Collapsed) &&
                reopen.IsEnabled == canOpen,
                "Only a prior project locally verified for this invite should be available to open.");
            if (!canOpen) continue;

            reopen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => f.Starts == 1, pump, "Offline recovery button did not reach Unity start.");
            Require(f.ExistingValidated && !f.TokenSeen && f.Refreshed is null &&
                !f.LastStartInfo!.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH") &&
                f.Status.Text.Contains("does not join the failed session", StringComparison.Ordinal),
                "Offline recovery must reverify the local project and start without auth or session handoff.");
        }
    }

    public static void EditorSelection(Action pump, bool changeContext)
    {
        using var f = new Fixture(pump);
        var gate = f.Gate(f.Editor);
        f.VerifyEditor = (_, version, _) =>
        {
            Require(version == Version, "Editor selection lost the required exact version.");
            return changeContext ? gate.Task : Task.FromResult(f.Editor);
        };
        f.Install();
        var task = f.VerifyChosenEditor();
        if (changeContext)
        {
            f.ChangeContext();
            gate.SetResult(f.Editor);
        }
        f.Wait(task);
        Require(f.Starts == 0, "Editor selection must not start Unity.");
        Require(changeContext ? Get(f.Window, "_explicitlyVerifiedEditor") is null
            : ReferenceEquals(Get(f.Window, "_explicitlyVerifiedEditor"), f.Editor),
            "Editor selection did not respect the project context.");
        if (changeContext) Require(f.Status.Text == "new public context", "Late selection changed current UI.");
    }

    public static void AutomaticProbeFailureKeepsExistingActive(Action pump)
    {
        foreach (var failure in new Exception[]
        {
            new TimeoutException("public slow probe"),
            new InvalidDataException("public mismatched probe"),
            new Win32Exception(5, "public OS Editor probe start refusal"),
            new UnauthorizedAccessException("public Editor path access refusal"),
            new FileNotFoundException("public Editor disappeared after discovery"),
            new DirectoryNotFoundException("public Editor directory disappeared during verification"),
        })
        {
            using var f = new Fixture(pump);
            Set(f.Window, "_readyProject", null);
            Set(f.Window, "_readyResult", null);
            Set(f.Window, "_pendingAccessCode", null);
            Set(f.Window, "_diagnosticContext", new DiagnosticContext
            {
                PreviousVerifiedActiveAvailable = true,
                ActivePath = f.Existing.ActivePath,
            });
            var preparationCount = 0;
            f.FindEditor = (_, _) => Task.FromException<VerifiedUnityEditor?>(failure);
            f.PrepareExisting = (project, _) => { preparationCount++; return f.Prepare(project); };
            f.Install();
            f.Wait(f.OpenExisting());

            var choose = (Button)f.Window.FindName("ChooseUnityRecoveryButton");
            var reopen = (Button)f.Window.FindName("OpenExistingProjectButton");
            Require(((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: unity_executable_unavailable" &&
                choose.Visibility == Visibility.Visible && choose.IsEnabled &&
                reopen.Visibility == Visibility.Visible && reopen.IsEnabled,
                "Offline Editor discovery failure must allow manual choice and keep Existing Active recovery.");
            Require(preparationCount == 0 && f.ExistingValidated && f.Starts == 0 && f.Refreshed is null &&
                ReferenceEquals(Get(f.Window, "_existingVerifiedProject"), f.Existing),
                "A failed automatic probe must stop before preparation and retain the same Existing Active project.");

            f.Wait(f.VerifyChosenEditor());
            f.Wait(f.OpenExisting());
            Require(preparationCount == 1 && f.Starts == 1 && !f.TokenSeen && f.Refreshed is null &&
                !f.LastStartInfo!.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"),
                "Manual choice must reopen the same verified project without joining the failed session.");
        }
    }

    public static void ExistingRecoveryAfterEditorSelection(Action pump)
    {
        foreach (var mode in new[] { "success", "failure", "timeout", "denied", "win32-denied", "replacement", "ready" })
        {
            using var f = new Fixture(pump);
            if (mode != "ready")
            {
                Set(f.Window, "_readyProject", null);
                Set(f.Window, "_readyResult", null);
            }
            Set(f.Window, "_diagnosticContext", new DiagnosticContext
            {
                PreviousVerifiedActiveAvailable = true,
                ActivePath = f.Existing.ActivePath,
                UnityVersion = Version,
            });
            typeof(MainWindow).GetMethod("ShowMissingUnityEditor", Private)!.Invoke(f.Window, new object[] { Version });
            var action = (Button)f.Window.FindName("OpenExistingProjectButton");
            var failure = (FrameworkElement)f.Window.FindName("FailureBorder");
            Require(action.Visibility == Visibility.Visible && action.IsEnabled, "Verified existing Active recovery must be offered.");
            var gate = f.Gate(f.Editor);
            f.VerifyEditor = (_, _, _) => gate.Task;
            f.Install();
            var task = f.VerifyChosenEditor();
            Require(!action.IsEnabled, "Existing recovery must be disabled during verification.");
            if (mode == "replacement") f.ChangeContext();
            if (mode == "failure") gate.SetException(new InvalidDataException("public wrong editor fixture"));
            else if (mode == "timeout") gate.SetException(new TimeoutException("public slow editor fixture"));
            else if (mode == "denied") gate.SetException(new UnauthorizedAccessException("public denied editor fixture"));
            else if (mode == "win32-denied") gate.SetException(new Win32Exception(5, "public denied process fixture"));
            else gate.SetResult(f.Editor);
            f.Wait(task);
            if (mode == "replacement")
            {
                Require(action.Visibility == Visibility.Collapsed && !action.IsEnabled && f.Starts == 0,
                    "Retired context exposed the old recovery action.");
                continue;
            }
            if (mode == "ready")
            {
                Require(action.Visibility == Visibility.Collapsed &&
                    ((Button)f.Window.FindName("OpenUnityButton")).IsEnabled,
                    "Normal ready project should retain its ordinary launch action.");
                continue;
            }
            Require(action.Visibility == Visibility.Visible && action.IsEnabled, "Existing recovery action disappeared after editor selection.");
            if (mode is "failure" or "timeout" or "denied" or "win32-denied")
            {
                Require(failure.Visibility == Visibility.Visible && f.Starts == 0, "Failed editor probe must retain recovery.");
                var code = ((TextBlock)f.Window.FindName("FailureCodeText")).Text;
                var choose = (Button)f.Window.FindName("ChooseUnityRecoveryButton");
                Require(choose.Visibility == Visibility.Visible && choose.IsEnabled, "A failed probe must allow another Editor selection.");
                var expectedCode = mode switch
                {
                    "timeout" => "unity_version_probe_timeout",
                    "denied" or "win32-denied" => "unity_executable_unavailable",
                    _ => "unity_version_mismatch",
                };
                Require(code == $"Code: {expectedCode}", "The probe must report only the cause it established.");
                if (mode is "denied" or "win32-denied")
                {
                    Require(((TextBlock)f.Window.FindName("FailureTitleText")).Text == "Unity Editor could not be checked" &&
                        ((TextBlock)f.Window.FindName("StatusText")).Text.Contains("Windows denied access", StringComparison.Ordinal),
                        "The selected Editor was inaccessible, not necessarily the wrong version.");
                    f.VerifyEditor = (_, _, _) => Task.FromResult(f.Editor);
                    f.Install();
                    f.Wait(f.VerifyChosenEditor());
                    Require(failure.Visibility == Visibility.Collapsed && action.Visibility == Visibility.Visible &&
                        action.IsEnabled && f.Starts == 0,
                        "A successful retry must clear the error and keep the same verified Active available.");
                }
                continue;
            }
            Require(failure.Visibility == Visibility.Collapsed && f.Starts == 0, "Successful editor probe must clear only the failure panel.");
            f.Wait(f.OpenExisting());
            Require(f.Starts == 1 && f.ExistingValidated && !f.TokenSeen &&
                !f.LastStartInfo!.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"),
                "Previous verified Active must be revalidated and opened offline.");
            Require(action.Visibility == Visibility.Collapsed && !action.IsEnabled, "Completed recovery action remained offered.");
        }
    }

    public static int RunVersionChild(string[] args)
    {
        if (args.Length != 4) return 2;
        using var ready = EventWaitHandle.OpenExisting(args[1]);
        using var release = EventWaitHandle.OpenExisting(args[2]);
        File.WriteAllText(args[3], Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Console.WriteLine(Version);
        ready.Set();
        return release.WaitOne(TimeSpan.FromSeconds(15)) ? 0 : 3;
    }

    public static void CancelledProbeChild(Action pump)
    {
        var prefix = "Local\\TeamForge.Ui.Version." + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".release");
        var pidFile = Path.Combine(Path.GetTempPath(), "tf-version-" + Guid.NewGuid().ToString("N"));
        using var cancellation = new CancellationTokenSource();
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var arg in new[] { "--unity-version-fixture", prefix + ".ready", prefix + ".release", pidFile })
            info.ArgumentList.Add(arg);
        EnvironmentPolicy.Scrub(info.Environment);
        var method = typeof(UnityLaunchPolicy).GetMethod("ProbeEditorVersionAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var task = (Task<VerifiedUnityEditor>)method.Invoke(null,
            new object[] { Environment.ProcessPath!, Version, info, cancellation.Token })!;
        Process? observer = null;
        try
        {
            Require(ready.WaitOne(TimeSpan.FromSeconds(8)), "Synthetic version child did not become ready.");
            observer = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture));
            cancellation.Cancel();
            WaitUntil(() => task.IsCompleted, pump, "Cancelled version probe did not settle.");
            try
            {
                task.GetAwaiter().GetResult();
                throw new InvalidOperationException("Cancelled probe unexpectedly verified the Editor.");
            }
            catch (OperationCanceledException) { }
            Require(observer.HasExited, "Cancelled Editor probe left its child running.");
        }
        finally
        {
            release.Set();
            if (observer is not null)
            {
                if (!observer.WaitForExit(8000)) { observer.Kill(entireProcessTree: true); observer.WaitForExit(); }
                observer.Dispose();
            }
            File.Delete(pidFile);
        }
    }

    private static object? Get(MainWindow window, string name) => typeof(MainWindow).GetField(name, Private)!.GetValue(window);
    private static void Set(MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, Private)!.SetValue(window, value);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void WaitUntil(Func<bool> done, Action pump, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!done()) { Require(clock.Elapsed < TimeSpan.FromSeconds(10), message); pump(); Thread.Sleep(10); }
        pump();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Action _pump;
        private readonly List<Task> _tasks = new();
        private readonly List<Action> _release = new();
        private readonly List<PreparedUnityLaunchPath> _preparedPaths = new();
        private readonly string _root;
        public MainWindow Window { get; }
        public JsonDocument Result { get; }
        public VerifiedActiveProject Project { get; }
        public VerifiedExistingProject Existing { get; }
        public VerifiedUnityEditor Editor { get; }
        public string AliasRoot { get; }
        public string UnrelatedHandoff { get; }
        public TextBlock Status => (TextBlock)Window.FindName("StatusText");
        public int Starts { get; private set; }
        public int Closed { get; private set; }
        public bool TokenSeen { get; private set; }
        public bool ExistingValidated { get; private set; }
        public ProcessStartInfo? LastStartInfo { get; private set; }
        public VerifiedActiveProject? Refreshed { get; set; }
        public PreparedUnityLaunchPath? PreparedOnline { get; private set; }
        public bool UseNativeLaunchLease { get; set; }
        public bool BlockStartup { get; set; }
        public bool RecordStartup { get; set; } = true;
        public Func<string, string, JsonElement, CancellationToken, Task<VerifiedActiveProject>> ValidateActive { get; set; }
        public Func<VerifiedExistingProject, CancellationToken, Task<VerifiedExistingProject>> ValidateExisting { get; set; }
        public Func<string, CancellationToken, Task<VerifiedUnityEditor?>> FindEditor { get; set; }
        public Func<string, string, CancellationToken, Task<VerifiedUnityEditor>> VerifyEditor { get; set; }
        public Func<VerifiedActiveProject, CancellationToken, Task<VerifiedActiveProject>> Refresh { get; set; }
        public Func<VerifiedActiveProject, CancellationToken, Task<PreparedUnityLaunchPath>> PrepareActive { get; set; }
        public Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> PrepareExisting { get; set; }

        public Fixture(Action pump, bool useTestChild = false)
        {
            _pump = pump;
            _root = Path.Combine(Path.GetTempPath(), "tfu-" + Guid.NewGuid().ToString("N"));
            var projects = Path.Combine(_root, useTestChild ? "Guest 작업" : "p");
            var state = Path.Combine(_root, "s");
            var active = Path.Combine(projects, "123e4567-e89b-42d3-a456-426614174000", "active", "3-aaaaaaaaaaaa");
            foreach (var directory in new[] { "Assets", "Packages", "ProjectSettings" }) Directory.CreateDirectory(Path.Combine(active, directory));
            File.WriteAllText(Path.Combine(active, "Packages", "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(active, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: " + Version + "\n");
            var handoff = Path.Combine(state, "guest-core", "handoff", "guest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(handoff)!);
            File.WriteAllText(handoff, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, projectUuid = "123e4567-e89b-42d3-a456-426614174000", baselineRevision = 3,
                manifestHash = new string('a', 64), descriptorHash = new string('b', 64),
                ownerKeyId = new string('c', 64), publisherKeyId = new string('d', 64), activeProjectPath = active,
                sessionJoinCode = "TF1.c2lnbmVkLXJlYWx0aW1lLXNlc3Npb24", createdAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }));
            UnrelatedHandoff = Path.Combine(Path.GetDirectoryName(handoff)!, "unrelated.json");
            File.WriteAllText(UnrelatedHandoff, "public unrelated fixture");
            Result = JsonDocument.Parse(JsonSerializer.Serialize(new { activePath = active, unityVersion = Version,
                handoffPath = handoff, handoffSha256 = PathSafety.Sha256FileAsync(handoff).GetAwaiter().GetResult() }));
            Project = UnityLaunchPolicy.ValidateActiveResultAsync(projects, state, Result.RootElement).GetAwaiter().GetResult();
            Existing = UnityLaunchPolicy.ValidateExistingActiveAsync(projects, active, Version, Project.ProjectUuid,
                3, new string('a', 64)).GetAwaiter().GetResult();
            WriteCurrentPointer(3);
            var editorPath = useTestChild ? Environment.ProcessPath! : Path.Combine(_root, "Unity.exe");
            if (!useTestChild) File.WriteAllText(editorPath, "public probe stub - never executed");
            Editor = (VerifiedUnityEditor)typeof(VerifiedUnityEditor).GetConstructor(Private, null,
                new[] { typeof(string), typeof(string) }, null)!.Invoke(new object[] { editorPath, Version });
            // Keep the independently owned alias root short enough for the same
            // real path-budget policy; this fixture tests orchestration, not long-root rejection.
            AliasRoot = Path.Combine(Path.GetTempPath(), useTestChild ? "tf 작업" : "tfx-ui", Guid.NewGuid().ToString("N")[..16]);
            var userPaths = new LauncherUserPaths(projects, state, Path.Combine(state, "state.json"));
            Window = new MainWindow(userPaths); // Isolated preferences, no production Runtime startup or transfer.
            Window.Closed += (_, _) => Closed++;
            ((TextBox)Window.FindName("InviteTextBox")).Text = "public original invite";
            ((TextBox)Window.FindName("DestinationTextBox")).Text = projects;
            Set(Window, "_readyProject", Project);
            Set(Window, "_readyResult", Result.RootElement.Clone());
            Set(Window, "_existingVerifiedProject", Existing);
            Set(Window, "_pendingAccessCode", PublicCode);
            ValidateActive = (root, localState, result, token) => UnityLaunchPolicy.ValidateActiveResultAsync(root, localState, result, token);
            ValidateExisting = async (project, token) =>
            {
                var result = await UnityLaunchPolicy.ValidateExistingActiveAsync(project.ProjectsRoot, project.ActivePath,
                    project.UnityVersion, project.ProjectUuid, project.BaselineRevision, project.ManifestSha256, token);
                ExistingValidated = true;
                return result;
            };
            FindEditor = (_, _) => Task.FromResult<VerifiedUnityEditor?>(Editor);
            VerifyEditor = (_, _, _) => Task.FromResult(Editor);
            Refresh = async (project, token) =>
            {
                var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(project, cancellationToken: token);
                Refreshed = refreshed;
                return refreshed;
            };
            PrepareActive = (project, _) => Prepare(project);
            PrepareExisting = (project, _) => Prepare(project);
            Install();
        }

        public void UseProductionOnlinePreparation(Action? beforePrepare = null)
        {
            var type = typeof(MainWindow).GetNestedType("UnityLaunchOperations", BindingFlags.NonPublic)!;
            var production = type.GetProperty("Production")!.GetValue(null)!;
            var refresh = (Func<VerifiedActiveProject, CancellationToken, Task<VerifiedActiveProject>>)
                type.GetProperty("RefreshHandoff")!.GetValue(production)!;
            var prepare = (Func<VerifiedActiveProject, CancellationToken, Task<PreparedUnityLaunchPath>>)
                type.GetProperty("PrepareActive")!.GetValue(production)!;
            Refresh = async (project, token) =>
            {
                Refreshed = await refresh(project, token);
                return Refreshed!;
            };
            PrepareActive = async (project, token) =>
            {
                beforePrepare?.Invoke();
                PreparedOnline = await prepare(project, token);
                _preparedPaths.Add(PreparedOnline!);
                return PreparedOnline!;
            };
            Install();
        }

        public void WriteCurrentPointer(int revision)
        {
            var metadata = Path.Combine(Project.ProjectsRoot, Project.ProjectUuid, "metadata");
            Directory.CreateDirectory(metadata);
            var path = Path.Combine(metadata, "current.json");
            var next = path + ".next";
            var hash = revision == 3 ? 'a' : 'e';
            File.WriteAllText(next, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, projectUuid = Project.ProjectUuid, baselineRevision = revision,
                manifestHash = new string(hash, 64), descriptorHash = new string(revision == 3 ? 'b' : 'f', 64),
                publisherKeyId = new string('d', 64),
                activeRelativePath = FormattableString.Invariant($"active/{revision}-{new string(hash, 12)}"),
                activatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }));
            File.Move(next, path, overwrite: true);
        }

        public async Task<PreparedUnityLaunchPath> Prepare(VerifiedActiveProject project)
        {
            var prepared = await UnityPathStrategy.PrepareAsync(project, AliasRoot);
            _preparedPaths.Add(prepared);
            return prepared;
        }
        public async Task<PreparedUnityLaunchPath> Prepare(VerifiedExistingProject project)
        {
            var prepared = await UnityPathStrategy.PrepareAsync(project, AliasRoot);
            _preparedPaths.Add(prepared);
            return prepared;
        }
        public TaskCompletionSource<T> Gate<T>(T value)
        {
            var gate = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _release.Add(() => gate.TrySetResult(value));
            return gate;
        }
        public void Install(Func<ProcessStartInfo, Process?>? startChild = null, MainWindow? window = null)
        {
            var type = typeof(MainWindow).GetNestedType("UnityLaunchOperations", BindingFlags.NonPublic)!;
            var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(c => c.GetParameters().Length == 10);
            Func<ProcessStartInfo, Process?> start = info =>
            {
                Starts++;
                LastStartInfo = info;
                TokenSeen = info.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable);
                if (startChild is not null) return startChild(info);
                return Process.GetCurrentProcess(); // Stand-in only; no Unity process is launched.
            };
            var production = type.GetProperty("Production")!.GetValue(null)!;
            var realInspect = (Func<BridgeClient?, string, string, string, bool, bool, CancellationToken, Task<JsonElement>>)
                type.GetProperty("InspectLocal")!.GetValue(production)!;
            Task<JsonElement> inspect(BridgeClient? bridge, string root, string state, string active, bool retained, bool prepare, CancellationToken token)
            {
                if (bridge is not null) return realInspect(bridge, root, state, active, retained, prepare, token);
                // Synthetic UI ordering fixtures have no signed Node store.
                // Their inspection seam only recognizes their exact owned A.
                Require(!UseNativeLaunchLease && root == Project.ProjectsRoot && active == Project.ActivePath,
                    "Synthetic fixture must not substitute a different revision.");
                token.ThrowIfCancellationRequested();
                return Task.FromResult(JsonSerializer.SerializeToElement(new { activePath = active,
                    projectUuid = Project.ProjectUuid, activeRevision = Project.BaselineRevision,
                    activeUnityVersion = Project.UnityVersion, activeManifestHash = Project.ManifestSha256,
                    descriptorHash = Project.DescriptorSha256, isCurrent = true }));
            }
            Func<VerifiedExistingProject, string, IGuestLaunchLease> acquire = UseNativeLaunchLease
                ? WindowsPrivateStorage.AcquireGuestLaunchLease : (_, _) => new SyntheticLaunchLease(BlockStartup, RecordStartup);
            Set(window ?? Window, "_unityLaunchOperations", constructor.Invoke(new object[]
            { ValidateActive, ValidateExisting, FindEditor, VerifyEditor, Refresh, PrepareActive, PrepareExisting, start,
              (Func<BridgeClient?, string, string, string, bool, bool, CancellationToken, Task<JsonElement>>)inspect, acquire }));
        }
        private sealed class SyntheticLaunchLease(bool blocked, bool recorded) : IGuestLaunchLease
        {
            private bool _disposed;
            public GuestLaunchCommit ReserveAndStart(VerifiedExistingProject selected, string descriptor, ProcessStartInfo info,
                Func<ProcessStartInfo, Process?> start)
            {
                Require(!_disposed, "UI start must occur within its final lease");
                if (blocked) throw new GuestStartupBlockedException();
                return new GuestLaunchCommit(start(info) ?? throw new GuestStartupOutcomeUnknownException(), recorded);
            }
            public void Dispose() => _disposed = true;
        }

        private Task Invoke(string method, params object[] args)
        {
            var task = (Task)typeof(MainWindow).GetMethod(method, Private)!.Invoke(Window, args)!;
            _tasks.Add(task);
            return task;
        }
        public Task OpenActive() => Invoke("TryOpenUnityAsync");
        public string OwnedRoot => _root;
        public Task CompleteReceive() => CompleteReceive(Project.ProjectsRoot, Result.RootElement);
        public Task CompleteReceive(string projects, JsonElement result)
        {
            typeof(MainWindow).GetMethod("SetReceiving", Private)!.Invoke(Window, new object[] { true });
            Set(Window, "_readyProject", null);
            Set(Window, "_readyResult", null);
            return Invoke("CompleteReceiveAsync", projects, result.Clone(), Get(Window, "_receiveEpoch")!);
        }
        public Task OpenExisting() => Invoke("TryOpenExistingProjectAsync");
        public Task VerifyChosenEditor() => Invoke("VerifyChosenUnityEditorAsync", Editor.ExecutablePath, Version);
        public void Wait(Task task) { WaitUntil(() => task.IsCompleted, _pump, "Gated Unity operation did not settle."); task.GetAwaiter().GetResult(); }
        public void ChangeContext()
        {
            ((TextBox)Window.FindName("InviteTextBox")).Text = "public replacement invite";
            Status.Text = "new public context";
        }
        public void Dispose()
        {
            Window.Close();
            foreach (var release in _release) release();
            WaitUntil(() => _tasks.All(t => t.IsCompleted), _pump, "Fixture did not settle its owned operations.");
            foreach (var task in _tasks) if (task.IsFaulted) _ = task.Exception;
            WaitUntil(() => Closed > 0, _pump, "Fixture window did not finish closing.");
            // Unlink only aliases created/returned by this fixture through their
            // verified owner policy before deleting the ordinary temp tree.
            foreach (var prepared in _preparedPaths.DistinctBy(p => p.UnityVisiblePath))
            {
                var alias = (PreparedExecutionAlias?)typeof(PreparedUnityLaunchPath)
                    .GetProperty("Alias", Private)!.GetValue(prepared);
                if (alias is { WasCreated: true } && Directory.Exists(alias.AliasPath))
                    ExecutionAliasManager.RemoveIfOwnedAsync(alias).GetAwaiter().GetResult();
            }
            Result.Dispose();
            Directory.Delete(_root, recursive: true);
            if (Directory.Exists(AliasRoot))
            {
                var cache = Path.Combine(AliasRoot, "cache");
                if (Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
                File.Delete(Path.Combine(AliasRoot, ".teamforge-path-root.json"));
                // The verified junction removal above is the assertion. Windows
                // may briefly keep that removed entry pending, as in Core tests.
                try { Directory.Delete(AliasRoot); }
                catch (IOException) { }
            }
        }
    }
}
