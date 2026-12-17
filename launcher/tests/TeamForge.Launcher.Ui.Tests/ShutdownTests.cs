using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static class ShutdownTests
{
    private const string ProjectReviewChallenge = "135e4567-e89b-42d3-a456-426614174000";
    private const string ResumedProjectReviewChallenge = "135e4567-e89b-42d3-a456-426614174001";
    private const string RetryFixtureInvite = "public synthetic same-invite retry";
    private const string RetryFixtureCopy = @"C:\public-synthetic-transient-copy";
    private const string RetryFixtureCode = "public-synthetic-same-invite-code";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    // Only the self-contained test executable enters this mode. No production
    // Runtime, credentials, projects, network or persistent state are involved.
    public static int RunChild(string[] args)
    {
        if (args.Length != 5 && !(args.Length == 6 && args[4] == "hold-trust")) return 2;
        using var ready = EventWaitHandle.OpenExisting(args[1]);
        using var shutdown = EventWaitHandle.OpenExisting(args[2]);
        using var release = EventWaitHandle.OpenExisting(args[3]);
        using var secondTrustRelease = args.Length == 6 ? EventWaitHandle.OpenExisting(args[5]) : null;
        var trustRequestNumber = 0;
        var retryInspectionCount = 0;
        var retryStartCount = 0;
        var retryMode = args[4] is "retry-keep" or "retry-retire" or "retry-copy";
        var normalCancel = args[4] is "normal-cancel-ack-first" or "normal-cancel-unconfirmed-first";
        string? normalCancelReceiveId = null;
        string? invalidTrustReceiveId = null;
        var invalidTrustMode = args[4].StartsWith("invalid-trust-", StringComparison.Ordinal);
        ready.Set();
        var reportsReady = true;
        while (Console.ReadLine() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var type = document.RootElement.GetProperty("type").GetString();
            if ((type == "health" && args[4] == "hold-health") ||
                (type == "hold" && args[4] == "hold-request"))
            {
                shutdown.Set(); // Prove the child received the complete frame.
                continue;
            }
            if (type == "report-unready")
            {
                reportsReady = false;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { accepted = true },
                }));
                continue;
            }
            if (type == "health" && args[4] != "hold-health")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete",
                    result = new
                    {
                        ready = reportsReady,
                        bridge = "teamforge-guest-bridge-v1",
                        productVersion = "0.5.1",
                        backend = "project-peer",
                        runtimeStrategy = "bundled-verified-only",
                    },
                }));
                continue;
            }
            if (retryMode && type is ("inspect" or "start"))
            {
                var body = document.RootElement;
                var id = body.GetProperty("id").GetString();
                var hasCode = body.TryGetProperty("authenticationToken", out var code);
                var sameInvite = body.GetProperty("invite").GetString() == RetryFixtureInvite;
                var hasCopy = body.TryGetProperty("selectedMatchingCopy", out var copy);
                if (type == "inspect" && ++retryInspectionCount == retryStartCount + 1 && sameInvite && !hasCode && !hasCopy)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id, @event = "complete", result = new { includesRealtimeSession = true },
                    }));
                    continue;
                }
                if (type == "start" && ++retryStartCount == retryInspectionCount && retryStartCount <= 2 && sameInvite)
                {
                    var expectCode = retryStartCount == 1 || args[4] == "retry-keep";
                    var expectCopy = args[4] == "retry-copy" && retryStartCount == 1;
                    if ((expectCode ? hasCode && code.GetString() == RetryFixtureCode : !hasCode) &&
                        (expectCopy ? hasCopy && copy.GetString() == RetryFixtureCopy : !hasCopy))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            id, @event = "error", code = expectCopy ? "matching_copy_descriptor_unavailable" : "coordinator_timeout",
                            message = $"Verified synthetic start attempt {retryStartCount}.",
                        }));
                        continue;
                    }
                }
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id, @event = "error", code = "unexpected_retry_fixture_frame",
                    message = "The synthetic retry did not preserve the expected invite and credential policy.",
                }));
                continue;
            }
            if (normalCancel && type is ("inspect" or "start" or "cancel"))
            {
                var id = document.RootElement.GetProperty("id").GetString();
                if (type == "inspect")
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id, @event = "complete", result = new { includesRealtimeSession = true },
                    }));
                else if (type == "start") normalCancelReceiveId = id;
                else
                {
                    if (normalCancelReceiveId is null) return 4;
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id, @event = "complete",
                        result = args[4] == "normal-cancel-ack-first"
                            ? (object)new { accepted = true, state = "Cancelling" }
                            : new { state = "Cancelling" },
                    }));
                    if (!release.WaitOne(TimeSpan.FromSeconds(15))) return 3;
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = normalCancelReceiveId, @event = "error",
                        error = new { code = "guest_cancelled", userMessage = "Public terminal body must not reach the UI" },
                    }));
                }
                continue;
            }
            if (invalidTrustMode && type == "inspect")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { includesRealtimeSession = true },
                }));
                continue;
            }
            if (invalidTrustMode && type == "start")
            {
                invalidTrustReceiveId = document.RootElement.GetProperty("id").GetString();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = invalidTrustReceiveId, @event = "trust", challengeId = "",
                    publisherFingerprint = "public-publisher", ownerFingerprint = "public-owner",
                }));
                continue;
            }
            if (invalidTrustMode && type == "cancel")
            {
                var cancelId = document.RootElement.GetProperty("id").GetString();
                var ack = JsonSerializer.Serialize(new { id = cancelId, @event = "complete",
                    result = new { accepted = args[4] != "invalid-trust-refused" } });
                if (args[4] == "invalid-trust-error")
                    ack = JsonSerializer.Serialize(new { id = cancelId, @event = "error",
                        code = "public-synthetic-invalid-trust-secret", message = "public-synthetic-invalid-trust-secret" });
                var terminal = args[4] == "invalid-trust-refused"
                    ? JsonSerializer.Serialize(new { id = invalidTrustReceiveId, @event = "complete", result = new { } })
                    : JsonSerializer.Serialize(new { id = invalidTrustReceiveId, @event = "error",
                        code = args[4] == "invalid-trust-error" ? "guest_activation_failed" : "guest_cancelled",
                        message = "public-synthetic-invalid-trust-secret" });
                var terminalFirst = args[4] == "invalid-trust-terminal-first";
                if (args[4] != "invalid-trust-timeout") Console.WriteLine(terminalFirst ? terminal : ack);
                shutdown.Set();
                if (!release.WaitOne(TimeSpan.FromSeconds(20))) return 3;
                if (args[4] == "invalid-trust-timeout") Console.WriteLine(ack);
                Console.WriteLine(terminalFirst ? ack : terminal);
                continue;
            }
            if (invalidTrustMode && type == "trust")
            {
                Console.WriteLine(JsonSerializer.Serialize(new { id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { accepted = true } }));
                continue;
            }
            if (type == "inspect" && args[4] == "reject-inspection-secret")
            {
                // Public synthetic placeholder. Never use actual access codes in tests.
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "error",
                    code = "guest_activation_failed:public-synthetic-inspect-secret",
                    message = "Public synthetic inspection rejection: public-synthetic-inspect-secret",
                    advancedDetail = "Synthetic inspection detail: public-synthetic-inspect-secret",
                    diagnostics = new
                    {
                        managedRoot = "public-synthetic-inspect-secret",
                        endpoint = "public-synthetic-inspect-secret",
                    },
                }));
                continue;
            }
            if (type == "inspect" && args[4] == "hold-inspection")
            {
                shutdown.Set();
                if (!release.WaitOne(TimeSpan.FromSeconds(15))) return 3;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { includesRealtimeSession = true },
                }));
                continue;
            }
            if (type == "trust" && args[4] == "hold-trust")
            {
                shutdown.Set();
                var trustGate = ++trustRequestNumber == 1 ? release : secondTrustRelease;
                if (trustGate == null || !trustGate.WaitOne(TimeSpan.FromSeconds(15))) return 3;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { accepted = true },
                }));
                continue;
            }
            if (type == "review_project_update" && args[4] == "hold-project-review")
            {
                if (document.RootElement.GetProperty("challengeId").GetString() is not (ProjectReviewChallenge or ResumedProjectReviewChallenge) ||
                    document.RootElement.GetProperty("approved").ValueKind != JsonValueKind.False)
                    return 4;
                shutdown.Set();
                if (!release.WaitOne(TimeSpan.FromSeconds(15))) return 3;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "complete", result = new { accepted = true },
                }));
                continue;
            }
            if (type == "start")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = document.RootElement.GetProperty("id").GetString(),
                    @event = "error", code = "unexpected_start", message = "Cancelled inspection must not start a transfer.",
                }));
                continue;
            }
            if (type is "pause" or "resume" or "cancel" or "cancel_saved_work_recovery")
            {
                shutdown.Set(); // Notify the parent that the control request is held.
                if (!release.WaitOne(TimeSpan.FromSeconds(15))) return 3;
                if (type == "cancel_saved_work_recovery")
                {
                    object result = args[4] == "reject-control"
                        ? new { } : new { accepted = args[4] != "refuse-committing-cancel" };
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = document.RootElement.GetProperty("id").GetString(), @event = "complete", result,
                    }));
                }
                else if (args[4] == "reject-control-secret")
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = document.RootElement.GetProperty("id").GetString(),
                        @event = "error",
                        code = "cancel_failed:public-synthetic-cancel-secret",
                        message = "public-synthetic-cancel-secret appeared in the rejected cancel ACK",
                        advancedDetail = "public-synthetic-cancel-secret",
                    }));
                else if (args[4] == "refuse-committing-cancel" && type == "cancel")
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = document.RootElement.GetProperty("id").GetString(),
                        @event = "complete", result = new { accepted = false, state = "Committing" },
                    }));
                else if (args[4] == "reject-control")
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = document.RootElement.GetProperty("id").GetString(),
                        @event = "error", code = "control_rejected", message = "Public synthetic control rejection.",
                    }));
                else Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        id = document.RootElement.GetProperty("id").GetString(),
                        @event = "complete", result = new { accepted = true },
                    }));
                continue;
            }
            if (type != "shutdown") continue;
            shutdown.Set();
            // Ignore mode deliberately leaves the real BridgeClient deadline to
            // terminate this process. Gate mode exits only after the parent says so.
            return release.WaitOne(TimeSpan.FromSeconds(15)) && args[4] != "ignore" ? 0 : 3;
        }
        return 0;
    }

    public static void PauseAcknowledgement(Action pump)
    {
        foreach (var initiallyPaused in new[] { false, true })
        foreach (var phaseFirst in new[] { false, true })
        {
            using var fixture = new Fixture(pump);
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            SetField(fixture.Window, "_paused", initiallyPaused);
            var button = (Button)fixture.Window.FindName("PauseButton");
            button.Content = initiallyPaused ? "Resume" : "Pause";
            var cancel = (Button)fixture.Window.FindName("CancelButton");
            var status = (TextBlock)fixture.Window.FindName("StatusText");
            var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
            fixture.WaitForShutdown(); // The real BridgeClient has sent a request, but the child holds its ACK.
            using var message = JsonDocument.Parse("{}");
            var phase = new BridgeEventArgs("public-fixture", initiallyPaused ? "resumed" : "paused",
                message.RootElement.Clone());

            if (phaseFirst)
            {
                Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge, phase);
                WaitUntil(() => (bool)GetField(fixture.Window, "_paused")! == !initiallyPaused, pump,
                    "The runtime phase must apply before the held acknowledgement.");
                Require(!button.IsEnabled && cancel.IsEnabled, "An in-flight ACK must suppress a duplicate, not Cancel.");
            }

            var beforeAck = status.Text;
            fixture.Release();
            WaitUntil(() => control.IsCompleted, pump, "Control ACK did not reach the UI continuation.");
            control.GetAwaiter().GetResult();
            Require(PendingCount(fixture.Bridge) == 0, "Completed control left a pending bridge request behind.");
            Require(status.Text == beforeAck, "An ACK alone must not confirm or replace a runtime phase.");

            if (!phaseFirst)
            {
                Require((bool)GetField(fixture.Window, "_paused")! == initiallyPaused &&
                    button.Content.ToString() == (initiallyPaused ? "Resume" : "Pause"),
                    "ACK-first must not change confirmed pause state or show the next action yet.");
                Require(status.Text.StartsWith(initiallyPaused ? "Resuming" : "Pausing", StringComparison.Ordinal),
                    "ACK-first must preserve visible transitional feedback.");
                Require(!button.IsEnabled && cancel.IsEnabled,
                    "Waiting for the runtime phase must suppress a duplicate, not Cancel.");
                var duplicate = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
                Require(duplicate.IsCompletedSuccessfully && PendingCount(fixture.Bridge) == 0,
                    "A duplicate command must not reach the bridge after ACK but before phase.");
                using var state = JsonDocument.Parse("""{"state":"downloading","message":"Stale download progress."}""");
                Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge,
                    new BridgeEventArgs("public-fixture", "state", state.RootElement.Clone()));
                pump();
                Require(status.Text == beforeAck, "Queued progress must not hide pending control feedback.");
                Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge, phase);
                WaitUntil(() => (bool)GetField(fixture.Window, "_paused")! == !initiallyPaused, pump,
                    "Runtime phase did not confirm the accepted control request.");
            }

            Require((bool)GetField(fixture.Window, "_paused")! == !initiallyPaused && button.IsEnabled,
                "Only the confirmed runtime event and retired ACK allow the next control.");
            Require(button.Content.ToString() == (initiallyPaused ? "Pause" : "Resume"),
                "The next action must match the confirmed state.");
        }

        using (var fixture = new Fixture(pump))
        {
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
            fixture.WaitForShutdown();
            fixture.Release();
            WaitUntil(() => control.IsCompleted, pump, "ACK did not settle before terminal receive.");
            control.GetAwaiter().GetResult();
            using var message = JsonDocument.Parse("{}");
            Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge,
                new BridgeEventArgs("public-fixture", "paused", message.RootElement.Clone()));
            Invoke(fixture.Window, "SetReceiving", false);
            var status = (TextBlock)fixture.Window.FindName("StatusText");
            status.Text = "Terminal receive outcome.";
            pump();
            Require(status.Text == "Terminal receive outcome." && GetField(fixture.Window, "_paused") is false &&
                !((Button)fixture.Window.FindName("PauseButton")).IsEnabled,
                "A phase queued for a retired receive must not replace its terminal outcome.");
        }

        using (var fixture = new Fixture(pump))
        {
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            var pause = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
            fixture.WaitForShutdown();
            fixture.Release();
            WaitUntil(() => pause.IsCompleted, pump, "Pause ACK did not settle before cancellation.");
            pause.GetAwaiter().GetResult();
            var cancel = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
            using var message = JsonDocument.Parse("{}");
            Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge,
                new BridgeEventArgs("public-fixture", "paused", message.RootElement.Clone()));
            WaitUntil(() => cancel.IsCompleted, pump, "Cancellation must reach the child while a phase is pending.");
            cancel.GetAwaiter().GetResult();
            Require(GetField(fixture.Window, "_paused") is false &&
                ((TextBlock)fixture.Window.FindName("StatusText")).Text.Contains("Cancellation acknowledged",
                    StringComparison.Ordinal),
                "Cancellation after the pause ACK must suppress the pending pause phase.");
        }

        using (var fixture = new Fixture(pump, rejectControl: true))
        {
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
            fixture.WaitForShutdown();
            fixture.Release();
            WaitUntil(() => control.IsCompleted, pump, "Pause rejection did not settle.");
            control.GetAwaiter().GetResult();
            Require(((Button)fixture.Window.FindName("PauseButton")).IsEnabled &&
                GetField(fixture.Window, "_paused") is false &&
                ((Border)fixture.Window.FindName("FailureBorder")).Visibility == Visibility.Visible,
                "An explicit rejection must show a failure and allow retry without confirming pause.");
        }
    }

    public static void DuplicateReceiveControls(Action pump)
    {
        foreach (var cancel in new[] { false, true })
        {
            using var fixture = new Fixture(pump);
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            const string publicCode = "public-synthetic-control-code";
            SetField(fixture.Window, "_pendingAccessCode", publicCode);
            var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", cancel)!;
            fixture.WaitForShutdown();
            Require(cancel ? GetField(fixture.Window, "_pendingAccessCode") is null
                : (string?)GetField(fixture.Window, "_pendingAccessCode") == publicCode,
                "Cancel must retire transient auth before the child receives it; pause retains the launch context.");
            var duplicate = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", cancel)!;
            Require(duplicate.IsCompleted && PendingCount(fixture.Bridge) == 1,
                "Repeated input must not send a second pending receive control.");
            Require(!((Button)fixture.Window.FindName("PauseButton")).IsEnabled,
                "Pause is disabled while pending or cancelling.");
            Require(((Button)fixture.Window.FindName("CancelButton")).IsEnabled == !cancel,
                "Cancellation must remain available while pause is pending.");
            fixture.Release();
            WaitUntil(() => control.IsCompleted, pump, "Receive control did not settle.");
            control.GetAwaiter().GetResult();
            Require(PendingCount(fixture.Bridge) == 0, "Completed controls retained requests.");
        }
    }

    public static void SavedWorkCancellationFeedback(Action pump)
    {
        foreach (var accepted in new bool?[] { false, true, null })
        {
            using var fixture = new Fixture(pump, refuseCommittingCancel: accepted is false, rejectControl: accepted is null);
            var window = fixture.Window;
            var operation = Invoke(window, "BeginUnityOperation")!;
            try
            {
                SetField(window, "_savedWorkRecoveryRunning", true);
                Invoke(window, "UpdateSavedWorkRecoveryActions");
                var button = (Button)window.FindName("CancelSavedWorkRecoveryButton");
                var status = (TextBlock)window.FindName("StatusText");
                status.Text = "Comparing saved work…";
                Require(button.IsEnabled, "Recovery must initially allow cancellation.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                fixture.WaitForHeldFrame();
                Require(!button.IsEnabled && PendingCount(fixture.Bridge) == 1,
                    "Only one cancellation request may be pending.");
                fixture.Release();
                WaitUntil(() => status.Text != "Comparing saved work…", pump, "No recovery cancellation feedback.");
                var expected = accepted switch
                {
                    true => "Cancelling recovery",
                    false => "Cancellation was not accepted. Waiting for the recovery result",
                    null => "Cancellation could not be confirmed",
                };
                Require(status.Text.StartsWith(expected, StringComparison.Ordinal) && button.IsEnabled == (accepted is null)
                    && ReferenceEquals(operation, GetField(window, "_unityOperation")) && PendingCount(fixture.Bridge) == 0,
                    "The cancellation reply must distinguish refusal from an unknown result without settling recovery.");
            }
            finally
            {
                SetField(window, "_savedWorkRecoveryRunning", false);
                SetField(window, "_savedWorkCancelPending", false);
                Invoke(window, "FinishUnityOperation", operation);
            }
        }
    }

    public static void SavedWorkOldCancellationDoesNotChangeNewRecovery(Action pump)
    {
        using var fixture = new Fixture(pump, refuseCommittingCancel: true);
        var window = fixture.Window;
        object? active = Invoke(window, "BeginUnityOperation");
        try
        {
            Require(active is not null, "The prior recovery failed to start.");
            SetField(window, "_savedWorkRecoveryRunning", true);
            var previousRequest = (Task)Invoke(window, "RequestSavedWorkCancellationAsync")!;
            fixture.WaitForHeldFrame();

            SetField(window, "_savedWorkRecoveryRunning", false);
            SetField(window, "_savedWorkCancelPending", false);
            Invoke(window, "FinishUnityOperation", active!);
            active = Invoke(window, "BeginUnityOperation");
            Require(active is not null, "The new recovery failed to start.");
            SetField(window, "_savedWorkRecoveryRunning", true);
            Invoke(window, "UpdateSavedWorkRecoveryActions");
            var status = (TextBlock)window.FindName("StatusText");
            var button = (Button)window.FindName("CancelSavedWorkRecoveryButton");
            status.Text = "Comparing the next recovery draft…";

            fixture.Release();
            WaitUntil(() => previousRequest.IsCompleted, pump, "The old cancel acknowledgement did not settle.");
            previousRequest.GetAwaiter().GetResult();
            Require(status.Text == "Comparing the next recovery draft…" && button.IsEnabled &&
                ReferenceEquals(active, GetField(window, "_unityOperation")) && PendingCount(fixture.Bridge) == 0,
                "A stale refusal must not replace the new operation's status or change its cancellation state.");
        }
        finally
        {
            SetField(window, "_savedWorkRecoveryRunning", false);
            SetField(window, "_savedWorkCancelPending", false);
            if (active is not null) Invoke(window, "FinishUnityOperation", active);
        }
    }

    public static void CommittingProjectRefusesCancellationWithoutFalseSuccess(Action pump)
    {
        using var fixture = new Fixture(pump, refuseCommittingCancel: true);
        SetField(fixture.Window, "_runtimeReady", true);
        Invoke(fixture.Window, "SetReceiving", true);
        SetField(fixture.Window, "_pendingAccessCode", "public-synthetic-commit-code");
        var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
        fixture.WaitForShutdown();
        Require(GetField(fixture.Window, "_pendingAccessCode") is null,
            "Cancellation request must retire transient credentials even when activation is committing.");
        fixture.Release();
        WaitUntil(() => control.IsCompleted, pump, "Commit-phase control ACK did not settle.");
        control.GetAwaiter().GetResult();
        Require((bool)GetField(fixture.Window, "_cancellingReceive")! == false,
            "A rejected cancel must let a verified receive complete and open its Active Project.");
        var status = ((TextBlock)fixture.Window.FindName("StatusText")).Text;
        Require(status.Contains("already committing", StringComparison.Ordinal) &&
                status.Contains("not accepted", StringComparison.Ordinal),
            "Launcher must never claim cancellation succeeded when the runtime refused it.");
        Require(PendingCount(fixture.Bridge) == 0, "Refused cancellation leaked a pending bridge request.");
        Require(((Border)fixture.Window.FindName("FailureBorder")).Visibility != Visibility.Visible,
            "A normal commit-phase refusal is not a corrupt runtime error.");
    }

    public static void CancelledControlNeverEchoesRetiredCredential(Action pump)
    {
        const string publicSecret = "public-synthetic-cancel-secret";
        using var fixture = new Fixture(pump, rejectControlWithSecret: true);
        SetField(fixture.Window, "_runtimeReady", true);
        Invoke(fixture.Window, "SetReceiving", true);
        SetField(fixture.Window, "_pendingAccessCode", publicSecret);
        var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
        Require(GetField(fixture.Window, "_pendingAccessCode") is null,
            "Cancellation must retire the transient working credential before the child ACK.");
        fixture.WaitForShutdown();
        fixture.Release();
        WaitUntil(() => control.IsCompleted, pump, "Rejected synthetic cancellation ACK did not settle.");
        control.GetAwaiter().GetResult();
        var details = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
        var status = ((TextBlock)fixture.Window.FindName("StatusText")).Text;
        var failureCode = ((TextBlock)fixture.Window.FindName("FailureCodeText")).Text;
        var context = (DiagnosticContext)GetField(fixture.Window, "_diagnosticContext")!;
        var history = (DiagnosticHistory)GetField(fixture.Window, "_diagnosticHistory")!;
        Require(((Border)fixture.Window.FindName("FailureBorder")).Visibility == Visibility.Visible,
            "Rejected cancel ACK must produce safe, actionable failure feedback.");
        Require(context.StableErrorCode == "receive_control_failed",
            "Cancel rejection must expose a stable sanitized control failure code.");
        foreach (var value in new[] { details, status, failureCode, context.DetailedErrorMessage,
                      history.BuildCopyBundle(context) })
            Require(!value.Contains(publicSecret, StringComparison.Ordinal),
                "Rejected cancellation ACK leaked retired synthetic credentials into UI or diagnostics.");
        Require(GetField(fixture.Window, "_pendingAccessCode") is null,
            "Rejected control ACK must not bring the transient secret back into memory.");
    }

    public static void CancelLateDiagnosticDoesNotReopenSecretBearingUI(Action pump)
    {
        const string publicSecret = "public-synthetic-cancel-secret";
        using var fixture = new Fixture(pump);
        Invoke(fixture.Window, "SetReceiving", true);
        SetField(fixture.Window, "_pendingAccessCode", publicSecret);
        var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
        fixture.WaitForShutdown();
        using (var message = JsonDocument.Parse("{\"code\":\"public-synthetic-cancel-secret\",\"message\":\"public-synthetic-cancel-secret\"}"))
        {
            var diagnostic = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync",
                new BridgeEventArgs("public-fixture", "diagnostic", message.RootElement.Clone()))!;
            diagnostic.GetAwaiter().GetResult();
            var trust = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync",
                new BridgeEventArgs("public-fixture", "trust", message.RootElement.Clone()))!;
            trust.GetAwaiter().GetResult();
            Require(GetField(fixture.Window, "_trustDialogEpoch") is null,
                "A trust event during cancelled receive must not open an approval dialog.");
        }
        var details = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
        var status = ((TextBlock)fixture.Window.FindName("StatusText")).Text;
        Require(!details.Contains(publicSecret, StringComparison.Ordinal) &&
                !status.Contains(publicSecret, StringComparison.Ordinal),
            "Late diagnostic during cancellation leaked a retired credential.");
        Require(details.Contains("guest_diagnostic_during_cancel", StringComparison.Ordinal),
            "Late diagnostic must retain only a known-safe audit marker.");
        fixture.Release();
        WaitUntil(() => control.IsCompleted, pump, "Synthetic cancellation did not settle.");
        control.GetAwaiter().GetResult();
    }

    public static void OldTrustAckCannotBlockNewReceiveTrustChallenge(Action pump)
    {
        using var fixture = new Fixture(pump, holdTrust: true);
        SetField(fixture.Window, "_runtimeReady", true);
        SetField(fixture.Window, "_confirmTrustForTests",
            (Func<TrustPresentation, bool>)(_ => false)); // deterministic decline, no UI modal
        using var message = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            challengeId = "public-replacement-trust-challenge",
            publisherFingerprint = "public-publisher",
            ownerFingerprint = "public-owner",
        }));
        Invoke(fixture.Window, "SetReceiving", true);
        var oldTrust = (Task)Invoke(fixture.Window, "HandleTrustAsync",
            message.RootElement.Clone())!;
        fixture.WaitForShutdown();
        Require(!oldTrust.IsCompleted && PendingCount(fixture.Bridge) == 1,
            "The first receive should own an outstanding synthetic trust ACK.");
        var oldEpoch = (long)GetField(fixture.Window, "_receiveEpoch")!;
        Invoke(fixture.Window, "SetReceiving", false);
        Invoke(fixture.Window, "SetReceiving", true);
        Require((long)GetField(fixture.Window, "_receiveEpoch")! != oldEpoch,
            "The replacement receive must have a distinct trust owner epoch.");
        var newTrust = (Task)Invoke(fixture.Window, "HandleTrustAsync",
            message.RootElement.Clone())!;
        Require(!newTrust.IsCompleted && PendingCount(fixture.Bridge) == 2,
            "The old trust ACK must not block a replacement receive's trust response.");
        var duplicate = (Task)Invoke(fixture.Window, "HandleTrustAsync",
            message.RootElement.Clone())!;
        Require(duplicate.IsCompleted && PendingCount(fixture.Bridge) == 2,
            "Duplicate trust challenge must not send two ACKs within one receive epoch.");
        var diagnosticsBeforeOldAck = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
        fixture.Release(); // Release ONLY the old receive's ACK.
        WaitUntil(() => oldTrust.IsCompleted, pump, "Old trust ACK did not settle.");
        oldTrust.GetAwaiter().GetResult();
        Require(((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text == diagnosticsBeforeOldAck,
            "Retired trust ACK appended a stale approval/decline into replacement receive diagnostics.");
        Require(!newTrust.IsCompleted && PendingCount(fixture.Bridge) == 1,
            "The replacement trust ACK must still be pending when the old one completes.");
        var replacementEpoch = (long)GetField(fixture.Window, "_receiveEpoch")!;
        Require(Equals(GetField(fixture.Window, "_trustDialogEpoch"), replacementEpoch),
            "Old trust cleanup erased the replacement receive's trust lease.");
        var duplicateAfterOldAck = (Task)Invoke(fixture.Window, "HandleTrustAsync",
            message.RootElement.Clone())!;
        Require(duplicateAfterOldAck.IsCompleted && PendingCount(fixture.Bridge) == 1,
            "An old cleanup reopened the replacement receive to duplicate trust ACKs.");
        fixture.ReleaseSecondTrust(); // Now complete ONLY the replacement ACK.
        WaitUntil(() => newTrust.IsCompleted, pump,
            "Replacement trust ACK did not settle.");
        newTrust.GetAwaiter().GetResult();
        Require(GetField(fixture.Window, "_trustDialogEpoch") is null,
            "The replacement receive's trust lease must retire after its own ACK.");
        var diagnosticsAfterNewAck = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
        var priorDeclines = diagnosticsBeforeOldAck.Split("publisher_trust_declined", StringSplitOptions.None).Length - 1;
        var currentDeclines = diagnosticsAfterNewAck.Split("publisher_trust_declined", StringSplitOptions.None).Length - 1;
        Require(currentDeclines == priorDeclines + 1,
            "Exactly one replacement trust decline should be recorded after only the replacement ACK.");
        var context = (DiagnosticContext)GetField(fixture.Window, "_diagnosticContext")!;
        Require(!context.DetailedErrorMessage.Contains("public-replacement-trust-challenge",
                    StringComparison.Ordinal),
            "A stale trust ACK must not leak its challenge into the replacement diagnostics.");
    }

    public static void InvalidTrustRetainsPrimaryFailure(Action pump)
    {
        const string secret = "public-synthetic-invalid-trust-secret";
        foreach (var mode in new[] { "ack-first", "terminal-first", "refused", "error", "timeout" })
        {
            var root = Path.Combine(Path.GetTempPath(), "tf-invalid-trust-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var fixture = new Fixture(pump, invalidTrustMode: mode);
                var window = fixture.Window;
                var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
                SetField(window, "_userPaths", paths);
                SetField(window, "_stateStore", new LauncherStateStore(paths));
                SetField(window, "_runtimeReady", true);
                var approvals = 0;
                SetField(window, "_confirmTrustForTests", (Func<TrustPresentation, bool>)(_ => { approvals++; return false; }));
                fixture.Bridge.EventReceived += (sender, message) => Invoke(window, "Bridge_EventReceived", sender!, message);
                ((TextBox)window.FindName("InviteTextBox")).Text = "public malformed trust fixture";
                ((TextBox)window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
                ((CheckBox)window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = false;
                ((AccessCodeInput)window.FindName("AccessCodeBox")).Password = secret;
                var receive = (Task)Invoke(window, "ReceiveAsync")!;
                var status = (TextBlock)window.FindName("StatusText");
                var details = (TextBox)window.FindName("DiagnosticsTextBox");
                var failure = (TextBlock)window.FindName("FailureCodeText");
                WaitUntil(() => mode == "terminal-first" ? receive.IsCompleted :
                    details.Text.Contains(mode switch {
                        "ack-first" => "trust_cancel_acknowledged", "refused" => "trust_cancel_unconfirmed",
                        "error" => "trust_cancel_failed", _ => "trust_cancel_timeout",
                    }, StringComparison.Ordinal), pump, "Invalid trust control outcome did not settle: " + mode,
                    mode == "timeout" ? 14 : 8);
                Require(failure.Text == "Code: trust_challenge_invalid", "Primary failure was replaced: " + mode);
                Require(GetField(window, "_pendingAccessCode") is null, "Invalid trust retained transient credentials.");
                Require(approvals == 0, "Malformed challenge opened approval.");
                if (mode != "terminal-first")
                {
                    Require(!receive.IsCompleted && GetField(window, "_cancellingReceive") is true,
                        "Cancellation acknowledgement must not retire the receive early.");
                    Require(!status.Text.Contains("Receive cancelled.", StringComparison.Ordinal), "Unconfirmed stop reported success.");
                }
                fixture.Release();
                WaitUntil(() => receive.IsCompleted && PendingCount(fixture.Bridge) == 0, pump, "Invalid trust receive did not settle.");
                receive.GetAwaiter().GetResult();
                Require(failure.Text == "Code: trust_challenge_invalid", "Terminal response overwrote primary failure.");
                Require(GetField(window, "_readyProject") is null, "Invalid trust reached ready handoff.");
                Require(details.Text.Contains(mode switch {
                    "refused" => "trust_receive_unexpected_completion", "error" => "trust_receive_activation_failed",
                    _ => "trust_receive_cancelled",
                }, StringComparison.Ordinal), "Terminal outcome missing: " + mode);
                Require(!details.Text.Contains(secret, StringComparison.Ordinal) && !status.Text.Contains(secret, StringComparison.Ordinal),
                    "Retired credential leaked.");
                Invoke(window, "SetReceiving", true);
                var retry = (Task)Invoke(window, "HandleTrustAsync", JsonSerializer.SerializeToElement(new
                {
                    challengeId = "public-retry", publisherFingerprint = "public-publisher", ownerFingerprint = "public-owner",
                }))!;
                WaitUntil(() => retry.IsCompleted, pump, "Valid replacement challenge did not settle.");
                retry.GetAwaiter().GetResult();
                Require(approvals == 1, "Valid replacement challenge blocked by old failure.");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }
    }

    public static void TrustModalRetirement(Action pump)
    {
        foreach (var mode in new[] { "replace", "cancel", "close", "approve" })
        {
            using var fixture = new Fixture(pump, holdTrust: true);
            // Create only the owner's HWND, without showing the window or running
            // production Loaded/runtime initialization.
            _ = new System.Windows.Interop.WindowInteropHelper(fixture.Window).EnsureHandle();
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            var message = JsonSerializer.SerializeToElement(new
            {
                challengeId = "public-modal-trust-challenge",
                publisherFingerprint = "public-publisher",
                ownerFingerprint = "public-owner",
            });
            Exception? callbackFailure = null;
            Task? control = null;
            var acted = false;
            fixture.Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var dialog = Application.Current.Windows.OfType<TrustDialog>().SingleOrDefault();
                try
                {
                    Require(dialog is not null && dialog.IsVisible, "Real trust dialog did not open.");
                    Require(ReferenceEquals(GetField(fixture.Window, "_trustDialog"), dialog), "Modal is not tracked.");
                    if (mode == "replace")
                    {
                        Invoke(fixture.Window, "SetReceiving", false);
                        Invoke(fixture.Window, "SetReceiving", true);
                    }
                    else if (mode == "cancel")
                        control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
                    else if (mode == "close")
                    {
                        fixture.Release();
                        fixture.Window.Close();
                    }
                    else dialog!.DialogResult = true;
                    Require(!dialog!.IsVisible, "Retired or approved modal stayed open.");
                    acted = true;
                }
                catch (Exception exception) { callbackFailure = exception; }
                finally { if (dialog?.IsVisible == true) dialog.Close(); }
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            var trust = (Task)Invoke(fixture.Window, "HandleTrustAsync", message)!;
            if (callbackFailure is not null) throw callbackFailure;
            Require(acted, "Modal dispatcher callback did not run.");
            Require(GetField(fixture.Window, "_trustDialog") is null, "Modal reference leaked.");
            if (mode != "approve")
                Require(trust.IsCompleted, "Retired modal sent a trust decision.");
            fixture.Release();
            WaitUntil(() => trust.IsCompleted && (control?.IsCompleted ?? true), pump, "Modal operation did not settle.");
            trust.GetAwaiter().GetResult();
            control?.GetAwaiter().GetResult();
            var diagnostics = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
            Require(diagnostics.Contains("publisher_trust_approved", StringComparison.Ordinal) == (mode == "approve"),
                "Approval must be recorded only for a live accepted modal.");
            Require(!diagnostics.Contains("publisher_trust_declined", StringComparison.Ordinal),
                "Retirement must not be reported as a user's decline.");
        }
    }

    public static void ProjectUpdateReviewShowsHonestFreshnessBoundary()
    {
        var review = new ProjectUpdateReviewPresentation(
            "135e4567-e89b-42d3-a456-426614174010", 1, 2, 1, 0, 0,
            Array.Empty<ProjectUpdateDisplayChange>())
        { SavedWork = new GuestSavedWorkReview(2, 0, 1) };
        var dialog = new ProjectUpdateReviewDialog(review);
        try
        {
            var note = (TextBlock)dialog.FindName("PublicationFreshnessText");
            Require(note is not null && note.Text.Contains("latest signed revision observed", StringComparison.Ordinal) &&
                    note.Text.Contains("not a guarantee", StringComparison.Ordinal),
                "Review must not promise that a delayed Coordinator update cannot exist.");
            Require(((Button)dialog.FindName("ReceiveRevisionButton")).Content.ToString() == "Receive revision 2",
                "Review still identifies the exact signed revision being approved.");
            var saved = (TextBlock)dialog.FindName("SavedWorkText");
            Require(saved.Text.Contains("2 changed only on this PC", StringComparison.Ordinal) &&
                    saved.Text.Contains("1 changed differently on both", StringComparison.Ordinal) &&
                    saved.Text.Contains("not a Unity merge", StringComparison.Ordinal),
                "The dialog must distinguish saved local work from signed Host changes and not claim a merge.");
        }
        finally { dialog.Close(); }
    }

    public static void ActivationTargetsOnlyVisibleUpdateReview(Action pump)
    {
        using var fixture = new Fixture(pump, holdProjectUpdateReview: true);
        _ = new System.Windows.Interop.WindowInteropHelper(fixture.Window).EnsureHandle();
        var review = new ProjectUpdateReviewPresentation(ProjectReviewChallenge, 1, 2, 1, 0, 0,
            Array.Empty<ProjectUpdateDisplayChange>());
        var dialog = new ProjectUpdateReviewDialog(review) { Owner = fixture.Window };
        SetField(fixture.Window, "_projectUpdateDialog", dialog);
        Require(ReferenceEquals(App.ResolveActivationTarget(fixture.Window), fixture.Window),
            "A review allocated but not shown must not be promoted.");
        Exception? assertion = null;
        var rendered = false;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            assertion = new TimeoutException("The update review did not render.");
            dialog.Close();
        };
        dialog.ContentRendered += (_, _) =>
        {
            try
            {
                rendered = true;
                Require(ReferenceEquals(App.ResolveActivationTarget(fixture.Window), dialog),
                    "An open signed update review must be activated instead of its disabled owner.");
            }
            catch (Exception exception) { assertion = exception; }
            finally { dialog.Close(); }
        };
        timeout.Start();
        try
        {
            Require(dialog.ShowDialog() != true, "Resolving the activation target must not approve a review.");
        }
        finally { timeout.Stop(); }
        if (assertion is not null) throw assertion;
        Require(rendered, "A review must actually render before observing its activation target.");
        Require(ReferenceEquals(App.ResolveActivationTarget(fixture.Window), fixture.Window),
            "A closed review must never be shown by an activation signal.");
        SetField(fixture.Window, "_projectUpdateDialog", null);
    }

    public static void ProjectUpdateReviewDecision(Action pump)
    {
        using var fixture = new Fixture(pump, holdProjectUpdateReview: true);
        BridgeEventArgs ReviewEvent(string challengeId) => new("public-review-fixture", "project_update_review",
            JsonSerializer.SerializeToElement(new
            {
                challengeId,
                currentRevision = 1,
                proposedRevision = 2,
                currentManifestHash = new string('a', 64),
                proposedManifestHash = new string('b', 64),
                // Path rows emitted by the signed Peer preview-cap fixture
                // in guest-refresh.test.mjs. Correlation IDs/hashes are synthetic.
                addedCount = 17,
                modifiedCount = 1,
                removedCount = 1,
                changes = new[]
                {
                    new { kind = "added", path = "Assets/Added.txt" },
                    new { kind = "added", path = "Assets/Added.txt.meta" },
                    new { kind = "added", path = "Assets/NewAsset-0.txt" },
                    new { kind = "added", path = "Assets/NewAsset-1.txt" },
                    new { kind = "added", path = "Assets/NewAsset-10.txt" },
                    new { kind = "added", path = "Assets/NewAsset-11.txt" },
                    new { kind = "added", path = "Assets/NewAsset-12.txt" },
                    new { kind = "added", path = "Assets/NewAsset-13.txt" },
                    new { kind = "added", path = "Assets/NewAsset-14.txt" },
                    new { kind = "added", path = "Assets/NewAsset-2.txt" },
                    new { kind = "modified", path = "Assets/Guest.txt" },
                    new { kind = "removed", path = "Assets/Removed.txt" },
                },
            }));
        var bridgeEvent = ReviewEvent(ProjectReviewChallenge);
        var prompts = 0;
        SetField(fixture.Window, "_confirmProjectUpdateForTests", (Func<ProjectUpdateReviewPresentation, bool>)(review =>
        {
            prompts++;
            var dialog = new ProjectUpdateReviewDialog(review);
            try
            {
                var counts = (TextBlock)dialog.FindName("ChangeCountText");
                var preview = (TextBlock)dialog.FindName("PreviewCountText");
                var rows = ((ItemsControl)dialog.FindName("ChangeRows")).ItemsSource.Cast<ProjectUpdateDisplayChange>().ToArray();
                Require(review.ProposedRevision == 2 && counts.Text == "17 added · 1 modified · 1 removed" &&
                        preview.Visibility == Visibility.Visible && preview.Text == "Showing 12 of 19 changed paths.",
                    "The proposed revision and totals must stay accurate when the preview is capped.");
                Require(rows.Length == 12 && rows.Count(change => change.Label == "Added") == 10 &&
                        rows.Count(change => change == new ProjectUpdateDisplayChange("Modified", "Assets/Guest.txt")) == 1 &&
                        rows.Count(change => change == new ProjectUpdateDisplayChange("Removed", "Assets/Removed.txt")) == 1,
                    "The dialog must retain examples of modified and removed files among many additions.");
            }
            finally { dialog.Close(); }
            return false;
        }));
        Invoke(fixture.Window, "SetReceiving", true);
        var reviewTask = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync", bridgeEvent)!;
        fixture.WaitForShutdown();
        Require(prompts == 1 && PendingCount(fixture.Bridge) == 1, "The decline must reach the runtime for the exact challenge.");
        ((Task)Invoke(fixture.Window, "HandleBridgeEventAsync", bridgeEvent)!).GetAwaiter().GetResult();
        Require(prompts == 1 && PendingCount(fixture.Bridge) == 1, "A repeated review event must not open a second prompt or send a second decision.");
        fixture.Release();
        WaitUntil(() => reviewTask.IsCompleted, pump, "The project review decision did not settle.");
        reviewTask.GetAwaiter().GetResult();
        ((Task)Invoke(fixture.Window, "HandleBridgeEventAsync", bridgeEvent)!).GetAwaiter().GetResult();
        var diagnostics = (TextBox)fixture.Window.FindName("DiagnosticsTextBox");
        Require(prompts == 1 && diagnostics.Text.Contains("project_update_declined", StringComparison.Ordinal) &&
                !diagnostics.Text.Contains("Assets/Added.txt", StringComparison.Ordinal) &&
                !diagnostics.Text.Contains("Assets/Guest.txt", StringComparison.Ordinal) &&
                !diagnostics.Text.Contains("Assets/Removed.txt", StringComparison.Ordinal),
            "The review remains closed after the ACK and the file preview stays out of diagnostics.");

        var empty = JsonSerializer.SerializeToElement(new { });
        foreach (var state in new[] { "paused", "resumed" })
            ((Task)Invoke(fixture.Window, "HandleBridgeEventAsync", new BridgeEventArgs("public-review-fixture", state, empty))!).GetAwaiter().GetResult();
        var resumed = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync", ReviewEvent(ResumedProjectReviewChallenge))!;
        WaitUntil(() => resumed.IsCompleted, pump, "The resumed project review did not settle.");
        resumed.GetAwaiter().GetResult();
        Require(prompts == 2 && PendingCount(fixture.Bridge) == 0, "A resumed receive must accept its fresh review challenge.");

        Invoke(fixture.Window, "SetReceiving", false);
        Invoke(fixture.Window, "SetReceiving", true);
        SetField(fixture.Window, "_confirmProjectUpdateForTests", (Func<ProjectUpdateReviewPresentation, bool>)(_ =>
        {
            Invoke(fixture.Window, "SetReceiving", false);
            Invoke(fixture.Window, "SetReceiving", true);
            return true; // The old dialog returns after the receive was replaced.
        }));
        ((Task)Invoke(fixture.Window, "HandleBridgeEventAsync", bridgeEvent)!).GetAwaiter().GetResult();
        Require(PendingCount(fixture.Bridge) == 0 && !diagnostics.Text.Contains("project_update_approved", StringComparison.Ordinal),
            "Approval from a retired receive must never be sent to the current runtime operation.");
    }

    public static void UpdateRecoveryLabelsReviewWithoutStartingReceive(Action pump)
    {
        using var fixture = new Fixture(pump, holdInspection: true);
        var action = (Button)fixture.Window.FindName("UseLatestProjectButton");
        var epoch = GetField(fixture.Window, "_receiveEpoch");
        foreach (var code in new[] { "project_update_declined", "guest_saved_work_changed", "project_update_stale" })
        {
            Invoke(fixture.Window, "ShowFailure", "", code, "");
            Require(action.Visibility == Visibility.Visible && Equals(action.Content, "Review update again"),
                "Review failures must offer fresh review, not imply automatic update acceptance.");
        }
        Invoke(fixture.Window, "ShowFailure", "", "scene_baseline_mismatch", "");
        Require(action.Visibility == Visibility.Visible && Equals(action.Content, "Use latest project"),
            "A separate baseline recovery must not inherit the review-only label.");
        Require(Equals(epoch, GetField(fixture.Window, "_receiveEpoch")) && PendingCount(fixture.Bridge) == 0,
            "Presenting a recovery action must not start a receive or send approval.");
    }

    public static void RecoveryActionsCannotInterruptReceive(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-recovery-busy-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, holdInspection: true);
            var window = fixture.Window;
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(window, "_userPaths", paths);
            SetField(window, "_stateStore", new LauncherStateStore(paths));
            SetField(window, "_runtimeReady", true);
            var invite = (TextBox)window.FindName("InviteTextBox");
            var destination = (TextBox)window.FindName("DestinationTextBox");
            invite.Text = "public held-inspection invite";
            destination.Text = paths.DefaultProjectsRoot;
            ((AccessCodeInput)window.FindName("AccessCodeBox")).Password = "public-recovery-fixture";
            Invoke(window, "ShowFailure", "Previous failure", "peer_http_error", "public previous failure detail");
            var failure = (Border)window.FindName("FailureBorder");
            Require(failure.Visibility == Visibility.Visible, "Old failure fixture missing.");
            var receive = (Task)Invoke(window, "ReceiveAsync")!;
            fixture.WaitForShutdown();
            Require(failure.Visibility == Visibility.Collapsed, "Old failure remained visible at receive start.");
            // A current control failure may make the panel visible again while
            // receive still owns its lifetime. Exercise every recovery handler.
            Invoke(window, "ShowFailure", "Current update review", "guest_saved_work_changed", "public current failure detail");
            Require(((Button)window.FindName("UseLatestProjectButton")).Visibility == Visibility.Visible,
                "The review retry fixture must offer the action before checking that it is disabled.");
            var context = GetField(window, "_unityProjectContext");
            var epoch = GetField(window, "_receiveEpoch");
            var code = GetField(window, "_pendingAccessCode");
            foreach (var name in new[] { "RetryButton", "PasteNewInviteButton", "EnterAccessCodeButton",
                "UseLatestProjectButton", "ChooseShorterLocationButton", "ChooseUnityRecoveryButton", "OpenExistingProjectButton" })
                Require(!((Button)window.FindName(name)).IsEnabled, "Recovery enabled during receive: " + name);
            foreach (var method in new[] { "RetryRecovery_Click", "PasteNewInviteRecovery_Click", "EnterAccessCodeRecovery_Click",
                "UseLatestProjectRecovery_Click", "ChooseDestination_Click", "ChooseUnity_Click", "OpenInvite_Click" })
                Invoke(window, method, window, new RoutedEventArgs());
            var existing = (Task)Invoke(window, "TryOpenExistingProjectAsync")!;
            existing.GetAwaiter().GetResult();
            Require(Invoke(window, "BeginUnityOperation") is null, "Unity operation admitted during receive.");
            Require(invite.Text == "public held-inspection invite" && destination.Text == paths.DefaultProjectsRoot &&
                ReferenceEquals(context, GetField(window, "_unityProjectContext")) &&
                Equals(epoch, GetField(window, "_receiveEpoch")) && Equals(code, GetField(window, "_pendingAccessCode")),
                "Recovery changed an in-flight receive.");
            Require(((Button)window.FindName("CopyDiagnosticsRecoveryButton")).IsEnabled, "Read-only diagnostic recovery unavailable.");
            var cancel = (Task)Invoke(window, "SendReceiveControlAsync", true)!;
            fixture.Release();
            WaitUntil(() => receive.IsCompleted && cancel.IsCompleted, pump, "Receive recovery fixture did not settle.");
            receive.GetAwaiter().GetResult();
            cancel.GetAwaiter().GetResult();
            Require(((Button)window.FindName("PasteNewInviteButton")).IsEnabled, "Idle recovery stayed disabled.");
            Invoke(window, "PasteNewInviteRecovery_Click", window, new RoutedEventArgs());
            Require(invite.Text.Length == 0, "Idle recovery did not work.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void UnwritablePreferenceDoesNotBlockReceive(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-preference-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, holdInspection: true);
            var state = Path.Combine(root, "state");
            var preference = Path.Combine(state, "state.json");
            Directory.CreateDirectory(preference);
            var marker = Path.Combine(preference, "keep.txt");
            File.WriteAllText(marker, "public preference collision fixture");
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), state, preference);
            SetField(fixture.Window, "_userPaths", paths);
            SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
            SetField(fixture.Window, "_runtimeReady", true);
            ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public blocked-preference fixture";
            ((TextBox)fixture.Window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
            var receive = (Task)Invoke(fixture.Window, "ReceiveAsync")!;
            fixture.WaitForShutdown();
            fixture.Release();
            WaitUntil(() => receive.IsCompleted, pump, "The blocked preference fixture did not settle.");
            receive.GetAwaiter().GetResult();
            var code = ((TextBlock)fixture.Window.FindName("FailureCodeText")).Text;
            var diagnostics = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
            Require(code == "Code: unexpected_start",
                "The fixture's synthetic start outcome must reach the Launcher after successful inspection.");
            Require(diagnostics.Contains("projects_root_preference_not_saved", StringComparison.Ordinal),
                "Launcher must identify that its optional preference was not saved.");
            Require(File.ReadAllText(marker) == "public preference collision fixture" &&
                    Directory.GetFileSystemEntries(state).Length == 1,
                "The preference collision must not overwrite existing contents or leave a temporary file.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void CancelDuringInspection(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-inspect-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, holdInspection: true);
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(fixture.Window, "_userPaths", paths);
            SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
            SetField(fixture.Window, "_runtimeReady", true);
            ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public held-inspection invite";
            ((TextBox)fixture.Window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
            var receive = (Task)Invoke(fixture.Window, "ReceiveAsync")!;
            fixture.WaitForShutdown(); // Inspect is held before any receive exists in the child.
            Require(((TextBlock)fixture.Window.FindName("StatusText")).Text.StartsWith("Checking the invite", StringComparison.Ordinal)
                && ((ProgressBar)fixture.Window.FindName("ReceiveProgress")).IsIndeterminate,
                "The pending inspection needs its own feedback before the first transfer event.");
            Require(!((Button)fixture.Window.FindName("PauseButton")).IsEnabled
                && ((Button)fixture.Window.FindName("CancelButton")).IsEnabled,
                "Only cancellation is available while inspecting an invite.");
            var prematurePause = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
            Require(prematurePause.IsCompletedSuccessfully && GetField(fixture.Window, "_pauseCommandPending") is false,
                "A premature Pause must not send a runtime request.");
            Require(((TextBlock)fixture.Window.FindName("StatusText")).Text.StartsWith("Checking the invite", StringComparison.Ordinal),
                "A premature Pause must not overwrite inspection feedback.");
            var cancel = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
            WaitUntil(() => receive.IsCompleted && cancel.IsCompleted, pump,
                "Cancelling inspection must settle before the held child replies.", seconds: 3);
            receive.GetAwaiter().GetResult();
            cancel.GetAwaiter().GetResult();
            Require(PendingCount(fixture.Bridge) == 0 &&
                ((Button)fixture.Window.FindName("ReceiveButton")).IsEnabled,
                "Cancelled inspection must remove the pending request and permit a new receive.");
            fixture.Release();
            fixture.Bridge.SendRequestAsync("health").WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); // Child has sent the late response.
            pump();
            Require(GetField(fixture.Window, "_receiving") is false, "Cancelled inspection kept receiving active.");
            Require(((TextBlock)fixture.Window.FindName("StatusText")).Text.Contains("before transfer started", StringComparison.Ordinal),
                "Cancel during inspection must stop the local continuation before start.");
            Require(((Border)fixture.Window.FindName("FailureBorder")).Visibility != Visibility.Visible,
                "Cancelled inspection reached the child's unexpected-start failure.");
            Require(!File.Exists(paths.StateFile), "Cancelled inspection must stop before persisting a receive or sending start.");
            Require(GetField(fixture.Window, "_pendingAccessCode") is null, "Cancelled inspection retained launch credentials.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void RetryAfterReceiveStartFailure(Action pump)
    {
        foreach (var rememberCode in new[] { true, false })
        {
            var root = Path.Combine(Path.GetTempPath(), "tf-retry-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var fixture = new Fixture(pump, retryMode: rememberCode ? "retry-keep" : "retry-retire");
                var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
                SetField(fixture.Window, "_userPaths", paths);
                SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
                SetField(fixture.Window, "_runtimeReady", true);
                var invite = (TextBox)fixture.Window.FindName("InviteTextBox");
                invite.Text = RetryFixtureInvite;
                ((TextBox)fixture.Window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
                ((CheckBox)fixture.Window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = rememberCode;
                var input = (AccessCodeInput)fixture.Window.FindName("AccessCodeBox");
                var retry = (Button)fixture.Window.FindName("RetryButton");
                var status = (TextBlock)fixture.Window.FindName("StatusText");
                var failureCode = (TextBlock)fixture.Window.FindName("FailureCodeText");
                input.Password = RetryFixtureCode;

                var first = (Task)Invoke(fixture.Window, "ReceiveAsync")!;
                WaitUntil(() => first.IsCompleted, pump, "The first synthetic start did not settle.");
                first.GetAwaiter().GetResult();
                Require(status.Text == "Verified synthetic start attempt 1." &&
                        failureCode.Text == "Code: coordinator_timeout",
                    "Expected a real start failure after successful inspection.");
                Require(retry.Visibility == Visibility.Visible && retry.IsEnabled,
                    "The idle recovery UI must offer Retry after the Coordinator failure.");
                Require(input.Password == (rememberCode ? RetryFixtureCode : string.Empty) &&
                        GetField(fixture.Window, "_pendingAccessCode") is null,
                    "The failed start must retain masked input only when opted in and retire its working copy.");

                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitUntil(() => !(bool)GetField(fixture.Window, "_receiving")! &&
                    status.Text == "Verified synthetic start attempt 2.", pump,
                    "Clicking Retry did not re-inspect and start the same invite with the expected code policy.");
                Require(invite.Text == RetryFixtureInvite && failureCode.Text == "Code: coordinator_timeout" &&
                        input.Password == (rememberCode ? RetryFixtureCode : string.Empty) &&
                        GetField(fixture.Window, "_pendingAccessCode") is null && PendingCount(fixture.Bridge) == 0,
                    "The completed retry must preserve its invite, obey the input policy, and leave no pending credential or bridge request.");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }
    }

    public static void MatchingCopyIsNotSentOnAutomaticRetry(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-copy-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, retryMode: "retry-copy");
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(fixture.Window, "_userPaths", paths);
            SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
            SetField(fixture.Window, "_runtimeReady", true);
            ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = RetryFixtureInvite;
            ((TextBox)fixture.Window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
            ((CheckBox)fixture.Window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = false;
            ((AccessCodeInput)fixture.Window.FindName("AccessCodeBox")).Password = RetryFixtureCode;
            var choice = (Button)fixture.Window.FindName("ReceiveUsingCopyButton");
            var retry = (Button)fixture.Window.FindName("RetryButton");
            var status = (TextBlock)fixture.Window.FindName("StatusText");
            Require(choice.IsEnabled, "Copy choice must be available before starting a ready receive.");
            var first = (Task)Invoke(fixture.Window, "ChooseMatchingCopyAndReceiveAsync",
                (Func<string?>)(() => RetryFixtureCopy))!;
            Require(!choice.IsEnabled, "Copy picker must be disabled while receiving.");
            WaitUntil(() => first.IsCompleted, pump, "Copy receive did not settle.");
            first.GetAwaiter().GetResult();
            Require(status.Text == "Verified synthetic start attempt 1." && !File.Exists(paths.StateFile),
                "A checked one-shot copy must not write Launcher preferences ahead of the runtime.");
            Require(retry.Visibility == Visibility.Visible && retry.IsEnabled &&
                    ((TextBlock)fixture.Window.FindName("FailureMessageText")).Text.Contains(
                        "Retry without using the selected copy", StringComparison.Ordinal),
                "An unusable copy must offer a direct ordinary Retry and explain what it does.");
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => !(bool)GetField(fixture.Window, "_receiving")! &&
                status.Text == "Verified synthetic start attempt 2.", pump,
                "Ordinary retry must inspect and start without persisting or sending the old copy selection.");
            Require(choice.IsEnabled && PendingCount(fixture.Bridge) == 0,
                "The completed retry must retire the old request and permit an explicit new selection.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void MatchingCopyPickerKeepsCurrentRequest(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-copy-picker-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, retryMode: "retry-copy");
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(fixture.Window, "_userPaths", paths);
            SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
            SetField(fixture.Window, "_runtimeReady", true);
            var invite = (TextBox)fixture.Window.FindName("InviteTextBox");
            var destination = (TextBox)fixture.Window.FindName("DestinationTextBox");
            var code = (AccessCodeInput)fixture.Window.FindName("AccessCodeBox");
            var choice = (Button)fixture.Window.FindName("ReceiveUsingCopyButton");
            invite.Text = RetryFixtureInvite;
            destination.Text = paths.DefaultProjectsRoot;
            code.Password = RetryFixtureCode;
            Require(choice.IsEnabled, "The copy picker should be available.");
            void Choose(string label, Func<string?> pick, string expectedCode = RetryFixtureCode)
            {
                var action = (Task)Invoke(fixture.Window, "ChooseMatchingCopyAndReceiveAsync", pick)!;
                Require(action.IsCompleted, label + ": a cancelled, stale or failed picker must not begin receive.");
                action.GetAwaiter().GetResult();
                Require(PendingCount(fixture.Bridge) == 0 && !(bool)GetField(fixture.Window, "_receiving")! &&
                    !File.Exists(paths.StateFile), label + ": the picker must not start the Bridge or write preferences.");
                Require(code.Password == expectedCode, label + ": the picker must leave the access-code lifecycle unchanged.");
            }
            Choose("cancel", () => null);
            // Changing invites intentionally retires the former invite's code.
            Choose("changed invite", () => { invite.Text = RetryFixtureInvite + " updated"; return RetryFixtureCopy; }, string.Empty);
            invite.Text = RetryFixtureInvite;
            code.Password = RetryFixtureCode;
            Choose("changed destination", () => { destination.Text = paths.DefaultProjectsRoot + "-changed"; return RetryFixtureCopy; });
            destination.Text = paths.DefaultProjectsRoot;
            var epoch = (long)GetField(fixture.Window, "_receiveEpoch")!;
            Choose("completed receive", () => { SetField(fixture.Window, "_receiveEpoch", epoch + 1); return RetryFixtureCopy; });
            Choose("picker error", () => throw new System.Runtime.InteropServices.COMException("private-synthetic-path"));
            var failure = (TextBlock)fixture.Window.FindName("FailureCodeText");
            var diagnostics = (TextBox)fixture.Window.FindName("DiagnosticsTextBox");
            var title = (TextBlock)fixture.Window.FindName("FailureTitleText");
            var guidance = (TextBlock)fixture.Window.FindName("FailureMessageText");
            var retry = (Button)fixture.Window.FindName("RetryButton");
            Require(failure.Text == "Code: matching_copy_picker_unavailable" &&
                title.Text == "The folder picker could not open" &&
                guidance.Text.Contains("Retry without using a copy", StringComparison.Ordinal) &&
                retry.Visibility == Visibility.Visible && retry.IsEnabled &&
                !diagnostics.Text.Contains("private-synthetic-path", StringComparison.Ordinal),
                "Picker failure must show a stable, path-free recovery message without crashing.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void FailedReceiveRedactsOptOutSecret(Action pump)
    {
        const string syntheticSecret = "public-synthetic-inspect-secret";
        var root = Path.Combine(Path.GetTempPath(), "tf-redact-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, rejectInspectionWithSecret: true);
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(fixture.Window, "_userPaths", paths);
            SetField(fixture.Window, "_stateStore", new LauncherStateStore(paths));
            SetField(fixture.Window, "_runtimeReady", true);
            ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public synthetic inspection invite";
            ((TextBox)fixture.Window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
            ((CheckBox)fixture.Window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = false;
            var input = (AccessCodeInput)fixture.Window.FindName("AccessCodeBox");
            input.Password = syntheticSecret;
            var receive = (Task)Invoke(fixture.Window, "ReceiveAsync")!;
            WaitUntil(() => receive.IsCompleted, pump, "Synthetic inspection rejection did not settle.");
            receive.GetAwaiter().GetResult();
            var details = ((TextBox)fixture.Window.FindName("DiagnosticsTextBox")).Text;
            var context = (DiagnosticContext)GetField(fixture.Window, "_diagnosticContext")!;
            var history = (DiagnosticHistory)GetField(fixture.Window, "_diagnosticHistory")!;
            var status = ((TextBlock)fixture.Window.FindName("StatusText")).Text;
            var failureCode = ((TextBlock)fixture.Window.FindName("FailureCodeText")).Text;
            Require(!details.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !status.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !failureCode.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !context.DetailedErrorMessage.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !context.ManagedRoot.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !context.Endpoint.Contains(syntheticSecret, StringComparison.Ordinal) &&
                    !history.BuildCopyBundle(context).Contains(syntheticSecret, StringComparison.Ordinal),
                "Failure UI, bridge diagnostic fields or copied bundle retained the opt-out access code.");
            Require(details.Contains("[redacted]", StringComparison.Ordinal) &&
                    status.Contains("[redacted]", StringComparison.Ordinal) &&
                    failureCode.Contains("[redacted]", StringComparison.Ordinal) &&
                    context.ManagedRoot.Contains("[redacted]", StringComparison.Ordinal),
                "Runtime error fields must be sanitized, not silently discarded.");
            Require(input.Password.Length == 0 && GetField(fixture.Window, "_pendingAccessCode") is null,
                "Failed receive must still retire transient credentials when retention is disabled.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void ReplacedReceiveControls(Action pump)
    {
        foreach (var cancel in new[] { false, true })
        foreach (var reject in new[] { false, true })
        {
            using var fixture = new Fixture(pump, rejectControl: reject);
            SetField(fixture.Window, "_runtimeReady", true);
            Invoke(fixture.Window, "SetReceiving", true);
            var control = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", cancel)!;
            fixture.WaitForShutdown();
            Invoke(fixture.Window, "SetReceiving", false);
            Invoke(fixture.Window, "SetReceiving", true);
            var status = (TextBlock)fixture.Window.FindName("StatusText");
            const string replacement = "Replacement receive is active.";
            status.Text = replacement;
            fixture.Release();
            WaitUntil(() => control.IsCompleted, pump, "Old receive control did not retire.");
            control.GetAwaiter().GetResult();
            Require(status.Text == replacement, "A previous receive ACK/error changed the new workflow.");
            Require(GetField(fixture.Window, "_paused") is false, "A previous pause resurrected old state.");
            Require(((Border)fixture.Window.FindName("FailureBorder")).Visibility != Visibility.Visible,
                "A previous control rejection reopened failure feedback.");
            Require(((Button)fixture.Window.FindName("PauseButton")).IsEnabled,
                "Old completion must not leave the new receive controls disabled.");
        }
    }

    public static void CancelDuringPause(Action pump)
    {
        using var fixture = new Fixture(pump);
        SetField(fixture.Window, "_runtimeReady", true);
        Invoke(fixture.Window, "SetReceiving", true);
        var pause = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", false)!;
        fixture.WaitForShutdown();
        var cancel = (Task)Invoke(fixture.Window, "SendReceiveControlAsync", true)!;
        Require(PendingCount(fixture.Bridge) == 2, "Cancel must not wait for the held pause ACK.");
        using var message = JsonDocument.Parse("{}");
        ((Task)Invoke(fixture.Window, "HandleBridgeEventAsync",
            new BridgeEventArgs("public-fixture", "paused", message.RootElement.Clone()))!).GetAwaiter().GetResult();
        Require(GetField(fixture.Window, "_paused") is false, "Late pause event must not replace cancellation.");
        fixture.Release();
        WaitUntil(() => pause.IsCompleted && cancel.IsCompleted, pump, "Receive controls did not settle.");
        pause.GetAwaiter().GetResult();
        cancel.GetAwaiter().GetResult();
        Require(GetField(fixture.Window, "_paused") is false, "Late pause ACK must not restore pause during cancellation.");
        Require(!((Button)fixture.Window.FindName("PauseButton")).IsEnabled,
            "An acknowledged cancellation cannot offer Resume while receiving retires.");
        Require(((TextBlock)fixture.Window.FindName("StatusText")).Text.Contains("Cancellation acknowledged", StringComparison.Ordinal),
            "Pending cancellation feedback was lost to the old pause.");
    }

    public static void OrdinaryCancelWaitsForTerminalResult(Action pump, bool acknowledged = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-normal-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fixture = new Fixture(pump, retryMode: acknowledged ? "normal-cancel-ack-first" : "normal-cancel-unconfirmed-first");
            var window = fixture.Window;
            var paths = new LauncherUserPaths(Path.Combine(root, "projects"), Path.Combine(root, "state"), Path.Combine(root, "state.json"));
            SetField(window, "_userPaths", paths);
            SetField(window, "_stateStore", new LauncherStateStore(paths));
            SetField(window, "_runtimeReady", true);
            ((TextBox)window.FindName("InviteTextBox")).Text = "public synthetic ordinary cancellation";
            ((TextBox)window.FindName("DestinationTextBox")).Text = paths.DefaultProjectsRoot;
            var receive = (Task)Invoke(window, "ReceiveAsync")!;
            var status = (TextBlock)window.FindName("StatusText");
            WaitUntil(() => status.Text == "Receiving the approved project…", pump, "Receive did not start.");
            Require(((Button)window.FindName("PauseButton")).IsEnabled,
                "Pause becomes available when the transfer start request has been made.");
            var progress = (ProgressBar)window.FindName("ReceiveProgress");
            using var full = JsonDocument.Parse("""{"state":"Downloading","completedBytes":100,"totalBytes":100}""");
            using var verifying = JsonDocument.Parse("""{"state":"Verifying"}""");
            Invoke(window, "UpdateProgress", full.RootElement);
            Require(progress.Value == 100 && !progress.IsIndeterminate, "The download stage must first reach 100%.");
            Invoke(window, "UpdateProgress", verifying.RootElement);
            Require(progress.IsIndeterminate, "Verification must still be pending.");
            var cancel = (Task)Invoke(window, "SendReceiveControlAsync", true)!;
            WaitUntil(() => cancel.IsCompleted, pump, "Cancel acknowledgement did not arrive.");
            cancel.GetAwaiter().GetResult();
            Require(!receive.IsCompleted, "An acknowledgement cannot terminate the receive.");
            if (acknowledged)
                Require(status.Text == "Cancellation acknowledged. Waiting for receive to stop…",
                    "An acknowledgement was shown as the terminal cancellation.");
            else
            {
                var pending = (DiagnosticContext)GetField(window, "_diagnosticContext")!;
                Require(pending.StableErrorCode == "receive_control_failed" &&
                    !string.IsNullOrEmpty(pending.DetailedErrorMessage),
                    "An unconfirmed acknowledgement should still be recorded while cancellation is pending.");
            }
            Require(!((Button)window.FindName("ReceiveButton")).IsEnabled, "The previous receive still owns this operation.");

            fixture.Release();
            WaitUntil(() => receive.IsCompleted, pump, "Terminal cancellation did not settle.");
            receive.GetAwaiter().GetResult();
            Require(progress.Value == 0 && !progress.IsIndeterminate,
                "Cancelled verification must not leave a full download bar as a completed receive.");
            Require(status.Text == "Receive cancelled. Verified progress is preserved for next time.",
                "Confirmed cancellation was misreported as a generic receive failure.");
            Require(((Border)window.FindName("FailureBorder")).Visibility == Visibility.Collapsed,
                "Expected cancellation should not show a failure panel.");
            Require(((Button)window.FindName("ReceiveButton")).IsEnabled && PendingCount(fixture.Bridge) == 0,
                "Terminal cancellation must release ownership and permit another receive.");
            var terminal = (DiagnosticContext)GetField(window, "_diagnosticContext")!;
            Require(terminal.TransferState == "cancelled" && terminal.StableErrorCode == "none" &&
                string.IsNullOrEmpty(terminal.DetailedErrorMessage),
                "A confirmed cancellation must not carry a stale acknowledgement failure into support diagnostics.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static void QueuedReceiveProgress(Action pump)
    {
        using var fixture = new Fixture(pump);
        Invoke(fixture.Window, "SetReceiving", true);
        var progress = (ProgressBar)fixture.Window.FindName("ReceiveProgress");
        using var written = JsonDocument.Parse("""{"state":"Materializing","completedFiles":8,"totalFiles":8}""");
        Invoke(fixture.Window, "UpdateProgress", written.RootElement);
        Require(progress.Value == 100, "The final file count must be visible during receive.");
        using var message = JsonDocument.Parse("""{"state":"Downloading","percent":80}""");
        Invoke(fixture.Window, "Bridge_EventReceived", fixture.Bridge,
            new BridgeEventArgs("public-fixture", "progress", message.RootElement.Clone()));
        Invoke(fixture.Window, "SetReceiving", false);
        Require(progress.Value == 0 && !progress.IsIndeterminate,
            "Stopping without a verified Active must clear the 100% file stage.");
        Invoke(fixture.Window, "SetReceiving", true);
        var status = (TextBlock)fixture.Window.FindName("StatusText");
        const string replacement = "New receive owns the status.";
        status.Text = replacement;
        pump();
        Require(status.Text == replacement, "A queued previous receive event overwrote the replacement.");
        Require(((ProgressBar)fixture.Window.FindName("ReceiveProgress")).IsIndeterminate,
            "Stale byte progress changed the replacement's indicator.");
    }

    public static void RepeatedClose(Action pump)
    {
        using var fixture = new Fixture(pump);
        fixture.Window.Close();
        fixture.WaitForShutdown();
        Require(fixture.ClosedCount == 0, "Initial Close must wait for the child.");
        fixture.Window.Close();
        fixture.Window.Close();
        Require(fixture.ClosedCount == 0, "Repeated Close bypassed unfinished bridge cleanup.");
        fixture.Release();
        fixture.WaitForClosed();
        Require(fixture.ChildExited, "Closed was raised before the child exited.");
        Require(fixture.ClosedCount == 1, "Window should finish closing exactly once.");
    }

    public static void PendingRequestAndInput(Action pump)
    {
        using var fixture = new Fixture(pump, holdRequest: true);
        var input = (AccessCodeInput)fixture.Window.FindName("AccessCodeBox");
        ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public-placeholder-invite";
        SetField(fixture.Window, "_runtimeReady", true);
        input.Password = "public-synthetic-shutdown-code";
        SetField(fixture.Window, "_pendingAccessCode", input.Password);
        var pending = fixture.Bridge.SendRequestAsync("hold");
        fixture.WaitForHeldFrame();
        fixture.Window.Close();
        fixture.WaitForShutdown();
        WaitUntil(() => pending.IsCompleted, pump, "Pending bridge request did not settle.");
        try
        {
            pending.GetAwaiter().GetResult();
            throw new InvalidOperationException("Pending request unexpectedly succeeded during shutdown.");
        }
        catch (BridgeException exception)
        {
            Require(exception.Code == "runtime_shutdown", "Shutdown error classification changed.");
        }
        Require(input.Password.Length == 0 && GetField(fixture.Window, "_pendingAccessCode") is null,
            "Closing did not immediately retire credential copies.");
        Invoke(fixture.Window, "UpdateButtons"); // A receive/error continuation may run it again.
        foreach (var name in new[] { "InviteTextBox", "OpenInviteButton", "ReceiveButton", "AccessCodeBox",
                     "ChooseDestinationButton", "RememberCodeForRetriesCheckBox" })
        {
            Require(!((UIElement)fixture.Window.FindName(name)).IsEnabled,
                "Closing must keep workflow input disabled: " + name);
        }
        var status = (TextBlock)fixture.Window.FindName("StatusText");
        var before = status.Text;
        Invoke(fixture.Window, "ShowBridgeFailure", new BridgeException("runtime_shutdown",
            "public synthetic late failure", string.Empty, string.Empty));
        Require(status.Text == before, "Pending-request cancellation must preserve the closing UI.");
        foreach (var handler in new[] { "Preview_Click", "Receive_Click", "Pause_Click", "Cancel_Click" })
            Invoke(fixture.Window, handler, fixture.Window, new RoutedEventArgs());
        Require(GetField(fixture.Window, "_receiving") is false
            && GetField(fixture.Window, "_pendingAccessCode") is null,
            "A queued command restarted the closing workflow.");
        fixture.Release();
        fixture.WaitForClosed();
    }

    public static void QueuedEvents(Action pump)
    {
        using var fixture = new Fixture(pump);
        fixture.Window.Close();
        fixture.WaitForShutdown();
        var status = (TextBlock)fixture.Window.FindName("StatusText");
        var before = status.Text;
        using var progress = JsonDocument.Parse("{\"message\":\"late synthetic progress\",\"percent\":50}");
        var queued = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync",
            new BridgeEventArgs("public-fixture", "progress", progress.RootElement.Clone()))!;
        queued.GetAwaiter().GetResult();
        Require(status.Text == before, "Queued bridge progress changed the closing UI.");
        // This must return without reaching trust presentation or ShowDialog.
        using var trust = JsonDocument.Parse("{}");
        var ignoredTrust = (Task)Invoke(fixture.Window, "HandleBridgeEventAsync",
            new BridgeEventArgs("public-fixture", "trust", trust.RootElement.Clone()))!;
        ignoredTrust.GetAwaiter().GetResult();
        Require(fixture.ClosedCount == 0, "Queued bridge work must not bypass close cleanup.");
        fixture.Release();
        fixture.WaitForClosed();
    }

    public static void UnresponsiveChild(Action pump)
    {
        using var fixture = new Fixture(pump, ignoreShutdown: true);
        fixture.Window.Close();
        fixture.WaitForShutdown();
        Require(fixture.ClosedCount == 0, "Ignored graceful shutdown closed the window prematurely.");
        fixture.WaitForClosed();
        Require(fixture.ChildExited, "Unresponsive child survived completed close cleanup.");
        Require(fixture.ClosedCount == 1, "Forced termination should complete the window close once.");
    }

    public static void CloseDuringVerification(Action pump)
    {
        var window = new MainWindow();
        var verification = new TaskCompletionSource<VerifiedRuntimeLayout>();
        var starts = 0;
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var initialization = Initialize(window, () => verification.Task, _ =>
        {
            starts++;
            throw new InvalidOperationException("Late verification started a child after close.");
        });
        try
        {
            Require(!initialization.IsCompleted, "Verification gate must hold startup.");
            window.Close();
            WaitUntil(() => closed, pump, "No-bridge close did not finish.");
            var before = ((TextBlock)window.FindName("StatusText")).Text;
            // A synthetic result is sufficient: the forbidden factory must never
            // run. This does not produce or bypass a verified production layout.
            verification.SetResult(null!);
            WaitUntil(() => initialization.IsCompleted, pump, "Late verification did not settle.");
            initialization.GetAwaiter().GetResult();
            Require(starts == 0 && GetField(window, "_bridge") is null,
                "A closed window must never acquire a new child.");
            Require(GetField(window, "_runtimeReady") is false
                && ((TextBlock)window.FindName("StatusText")).Text == before,
                "Late verification changed the closing state.");
        }
        finally
        {
            verification.TrySetResult(null!);
            window.Close();
            pump();
        }
    }

    public static void CloseDuringHealth(Action pump)
    {
        using var fixture = new Fixture(pump, holdHealth: true);
        var initialization = Initialize(fixture.Window,
            () => Task.FromResult<VerifiedRuntimeLayout>(null!), _ => fixture.Bridge);
        Require(!initialization.IsCompleted, "Synthetic child must hold the health request.");
        fixture.WaitForHeldFrame();
        fixture.Window.Close();
        fixture.WaitForShutdown();
        WaitUntil(() => initialization.IsCompleted, pump, "Startup health did not settle during close.");
        initialization.GetAwaiter().GetResult();
        Require(GetField(fixture.Window, "_runtimeReady") is false,
            "Shutdown-cancelled health must not publish ready.");
        Require(fixture.ClosedCount == 0, "Health cancellation must still wait for child cleanup.");
        fixture.Release();
        fixture.WaitForClosed();
    }

    public static void RefusedStartup(Action pump)
    {
        foreach (var code in new[] { 2, 5, 193 })
        {
            var window = new MainWindow();
            try
            {
                ((TextBox)window.FindName("InviteTextBox")).Text = "public-placeholder-invite";
                var starts = 0;
                var initialization = Initialize(window, () => Task.FromResult<VerifiedRuntimeLayout>(null!), _ =>
                {
                    starts++;
                    throw new System.ComponentModel.Win32Exception(code, "private-extraction-path");
                });
                WaitUntil(() => initialization.IsCompleted, pump, "Refused startup did not settle.");
                initialization.GetAwaiter().GetResult();
                Require(starts == 1 && GetField(window, "_bridge") is null && GetField(window, "_runtimeReady") is false,
                    "A start failure must not retry, fall back, or mark the Runtime ready.");
                Require(!((Button)window.FindName("ReceiveButton")).IsEnabled &&
                    !((ProgressBar)window.FindName("ReceiveProgress")).IsIndeterminate &&
                    ((Border)window.FindName("FailureBorder")).Visibility == Visibility.Visible &&
                    ((TextBlock)window.FindName("FailureCodeText")).Text == "Code: runtime_start_failed",
                    "Windows refusal must stop startup and show a distinct failure.");
                var diagnostics = ((TextBox)window.FindName("DiagnosticsTextBox")).Text;
                Require(diagnostics.Contains($"Windows error {code}", StringComparison.Ordinal) &&
                    !diagnostics.Contains("private-extraction-path", StringComparison.Ordinal),
                    "Diagnostics must keep the OS error number, not its path-bearing message.");
            }
            finally
            {
                window.Close();
                pump();
            }
        }
    }

    public static void HealthyStartup(Action pump)
    {
        using var fixture = new Fixture(pump);
        var initialization = Initialize(fixture.Window,
            () => Task.FromResult<VerifiedRuntimeLayout>(null!), _ => fixture.Bridge);
        WaitUntil(() => initialization.IsCompleted, pump, "Healthy initialization did not finish.");
        initialization.GetAwaiter().GetResult();
        Require(GetField(fixture.Window, "_runtimeReady") is true,
            "Healthy runtime must still reach ready.");
        ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public-placeholder-invite";
        Require(((Button)fixture.Window.FindName("ReceiveButton")).IsEnabled,
            "Healthy startup must keep the normal Guest workflow available.");
    }

    public static void UnreadyStartup(Action pump)
    {
        using var fixture = new Fixture(pump);
        var prepare = fixture.Bridge.SendRequestAsync("report-unready");
        WaitUntil(() => prepare.IsCompleted, pump, "Synthetic unready setup did not settle.");
        Require(prepare.GetAwaiter().GetResult().GetProperty("accepted").GetBoolean(),
            "Synthetic child must acknowledge scripted readiness state.");
        var initialization = Initialize(fixture.Window,
            () => Task.FromResult<VerifiedRuntimeLayout>(null!), _ => fixture.Bridge);
        WaitUntil(() => initialization.IsCompleted, pump, "Unready initialization did not settle.");
        initialization.GetAwaiter().GetResult();
        ((TextBox)fixture.Window.FindName("InviteTextBox")).Text = "public-placeholder-invite";
        Require(GetField(fixture.Window, "_runtimeReady") is false &&
            !((Button)fixture.Window.FindName("ReceiveButton")).IsEnabled &&
            ((TextBlock)fixture.Window.FindName("FailureCodeText")).Text == "Code: runtime_protocol_error",
            "An otherwise exact health reply with ready:false must leave receive unavailable.");
    }

    public static void RejectedEnvelopes(Action pump)
    {
        using var fixture = new Fixture(pump);
        var active = fixture.Bridge.SendRequestAsync("hold");
        try
        {
            Require(PendingCount(fixture.Bridge) == 1, "Control request must be pending before rejection.");
            foreach (var key in new[] { "id", "type" })
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var rejected = fixture.Bridge.SendRequestAsync("hold", new Dictionary<string, object?>
                        {
                            [key] = "public-synthetic-reserved-value",
                        });
                        WaitUntil(() => rejected.IsCompleted, pump, "Reserved envelope was not rejected promptly.");
                        rejected.GetAwaiter().GetResult();
                        throw new InvalidOperationException("Reserved envelope key was accepted.");
                    }
                    catch (ArgumentException)
                    {
                        // Invalid caller input must not allocate an unreachable
                        // pending request or disturb a different valid request.
                    }
                    var pendingCount = PendingCount(fixture.Bridge);
                    Require(pendingCount == 1,
                        $"Rejected envelope retained pending state (expected 1, observed {pendingCount}).");
                    Require(!active.IsCompleted, "Envelope rejection disturbed a different valid request.");
                }
            }
            var health = fixture.Bridge.SendRequestAsync("health");
            WaitUntil(() => health.IsCompleted, pump, "Valid request failed after envelope rejection.");
            Require(health.GetAwaiter().GetResult().GetProperty("productVersion").GetString() == "0.5.1",
                "Healthy bridge response changed after rejection.");
            Require(PendingCount(fixture.Bridge) == 1, "Completed valid request must retire only itself.");
        }
        finally
        {
            fixture.Window.Close();
            fixture.WaitForShutdown();
            fixture.Release();
            fixture.WaitForClosed();
            Require(active.IsCompleted, "Shutdown did not settle the valid held request.");
            try
            {
                active.GetAwaiter().GetResult();
                throw new InvalidOperationException("Held request unexpectedly succeeded.");
            }
            catch (BridgeException exception)
            {
                Require(exception.Code == "runtime_shutdown", "Valid pending request shutdown changed.");
            }
            Require(PendingCount(fixture.Bridge) == 0, "Shutdown left pending requests behind.");
        }
    }

    private static int PendingCount(BridgeClient bridge)
    {
        var pending = typeof(BridgeClient).GetField("_pending", PrivateInstance)!.GetValue(bridge)!;
        return (int)pending.GetType().GetProperty("Count")!.GetValue(pending)!;
    }

    private static Task Initialize(MainWindow window, Func<Task<VerifiedRuntimeLayout>> verify,
        Func<VerifiedRuntimeLayout, BridgeClient> start) =>
        (Task)Invoke(window, "InitializeRuntimeAsync", verify, start)!;

    private static object? GetField(MainWindow window, string name) =>
        typeof(MainWindow).GetField(name, PrivateInstance)!.GetValue(window);

    private static void SetField(MainWindow window, string name, object? value) =>
        typeof(MainWindow).GetField(name, PrivateInstance)!.SetValue(window, value);

    private static object? Invoke(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, PrivateInstance)!.Invoke(window, args);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void WaitUntil(Func<bool> complete, Action pump, string failure, int seconds = 8)
    {
        var clock = Stopwatch.StartNew();
        while (!complete())
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(seconds), failure);
            pump();
            Thread.Sleep(10);
        }
        pump();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Action _pump;
        private readonly EventWaitHandle _ready;
        private readonly EventWaitHandle _shutdown;
        private readonly EventWaitHandle _release;
        private readonly EventWaitHandle? _releaseSecondTrust;
        private readonly Process _observer;
        public MainWindow Window { get; }
        public BridgeClient Bridge { get; }
        public int ClosedCount { get; private set; }
        public bool ChildExited => _observer.HasExited;

        public Fixture(Action pump, bool ignoreShutdown = false, bool holdHealth = false, bool rejectControl = false, bool holdInspection = false, bool rejectInspectionWithSecret = false, bool rejectControlWithSecret = false, bool holdTrust = false, bool holdProjectUpdateReview = false, bool refuseCommittingCancel = false, string? invalidTrustMode = null, bool holdRequest = false, string? retryMode = null)
        {
            _pump = pump;
            var prefix = "Local\\TeamForge.Ui.Shutdown." + Guid.NewGuid().ToString("N");
            _ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready");
            _shutdown = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".shutdown");
            _release = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".release");
            _releaseSecondTrust = holdTrust
                ? new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".release-trust-second")
                : null;
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            foreach (var arg in new[] { "--shutdown-fixture", prefix + ".ready", prefix + ".shutdown",
                         prefix + ".release", retryMode ?? (invalidTrustMode is not null ? "invalid-trust-" + invalidTrustMode : ignoreShutdown ? "ignore" : holdRequest ? "hold-request" : holdHealth ? "hold-health" : holdTrust ? "hold-trust" : holdProjectUpdateReview ? "hold-project-review" : rejectControlWithSecret ? "reject-control-secret"
                             : refuseCommittingCancel ? "refuse-committing-cancel" : rejectControl ? "reject-control" : holdInspection ? "hold-inspection"
                             : rejectInspectionWithSecret ? "reject-inspection-secret" : "gate") }) info.ArgumentList.Add(arg);
            if (holdTrust) info.ArgumentList.Add(prefix + ".release-trust-second");
            EnvironmentPolicy.Scrub(info.Environment);
            var process = Process.Start(info) ?? throw new InvalidOperationException("Synthetic child did not start.");
            _observer = Process.GetProcessById(process.Id);
            try
            {
                Require(_ready.WaitOne(TimeSpan.FromSeconds(8)), "Synthetic child did not become ready.");
                // Test-only injection of a real client around a synthetic process;
                // the production Start still requires its verified Runtime layout.
                Bridge = (BridgeClient)typeof(BridgeClient).GetConstructor(PrivateInstance, null,
                    new[] { typeof(Process) }, null)!.Invoke(new object[] { process });
                Window = new MainWindow(); // Do not Show or start the production Runtime.
                SetField(Window, "_bridge", Bridge);
                Window.Closed += (_, _) => ClosedCount++;
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit();
                process.Dispose();
                _observer.Dispose();
                _ready.Dispose();
                _shutdown.Dispose();
                _release.Dispose();
                _releaseSecondTrust?.Dispose();
                throw;
            }
        }

        public void WaitForShutdown() =>
            Require(_shutdown.WaitOne(TimeSpan.FromSeconds(8)), "Graceful shutdown frame did not reach the child.");

        public void WaitForHeldFrame()
        {
            Require(_shutdown.WaitOne(TimeSpan.FromSeconds(8)), "Held frame did not reach the child.");
            _shutdown.Reset();
            var gate = (SemaphoreSlim)typeof(BridgeClient).GetField("_writeLock", PrivateInstance)!.GetValue(Bridge)!;
            Require(gate.Wait(TimeSpan.FromSeconds(8)), "Held frame did not finish flushing.");
            gate.Release();
        }

        public void Release() => _release.Set();

        public void ReleaseSecondTrust() =>
            (_releaseSecondTrust ?? throw new InvalidOperationException("No second trust gate in this fixture.")).Set();

        public void WaitForClosed() =>
            WaitUntil(() => ClosedCount > 0 && GetField(Window, "_bridge") is null,
                _pump, "Bridge cleanup and final Close did not complete.");

        public void Dispose()
        {
            _release.Set();
            _releaseSecondTrust?.Set();
            try
            {
                if (ClosedCount == 0) Window.Close();
                WaitForClosed();
            }
            finally
            {
                if (!_observer.HasExited)
                {
                    _observer.Kill(entireProcessTree: true);
                    _observer.WaitForExit();
                }
                _observer.Dispose();
                _ready.Dispose();
                _shutdown.Dispose();
                _release.Dispose();
                _releaseSecondTrust?.Dispose();
            }
        }
    }
}
