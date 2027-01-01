using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static class Program
{
    // Deliberately public fake input. Tests never use live credentials or invoke
    // MainWindow's production runtime startup, transfer, clipboard or state saving.
    // Shutdown cases use the actual BridgeClient with a public synthetic child.
    private const string SampleCode = "sample-code-for-ui-regression";
    private static readonly List<Exception> CallbackFailures = new();

    [STAThread]
    public static int Main(string[] args)
    {
        // Only this test executable reads the fixture environment. The real App
        // receives no command-line arguments and keeps its production checks.
        if (LauncherStartupTests.IsAppChild) return LauncherStartupTests.RunAppChild(args);

        if (args.Length > 0 && args[0] == "--shutdown-fixture")
        {
            return ShutdownTests.RunChild(args);
        }
        if (args.Length > 0 && args[0] == "-projectPath") return UnityLaunchTests.RunGuestLaunchChild(args);
        if (args.Length > 0 && args[0] == "--unity-version-fixture")
        {
            return UnityLaunchTests.RunVersionChild(args);
        }
        if (args.Length > 0 && args[0] == "--preview-fixture") return PreviewTests.RunChild(args);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        app.DispatcherUnhandledException += (_, args) =>
        {
            CallbackFailures.Add(args.Exception);
            args.Handled = true; // Keep reporting; a callback exception still fails the case.
        };
        var tests = new (string Name, Action Run)[]
        {
            ("Launcher duplicate clicks notify the starting owner", LauncherStartupTests.DuplicateLaunchNotifiesOwner),
            ("Launcher duplicate clicks activate the running owner", LauncherStartupTests.RunningWindowCanBeReactivated),
            ("Launcher exit releases single-instance ownership", LauncherStartupTests.ExitingReleasesOwnership),
            ("Launcher splash uses honest indeterminate progress", LauncherStartupTests.SplashIsIndeterminate),
            ("closing the real App splash cancels startup and retires activation", LauncherStartupTests.ClosingSplashCancelsAppStartup),
            ("real App promotion survives splash retirement and Unity activation", LauncherStartupTests.AppPromotionAndDuplicateActivation),
            ("real App ignores activation during native Launcher cleanup", LauncherStartupTests.ActivationDuringMainWindowCleanup),
            ("MainWindow starts with visible runtime verification progress", MainWindowStartupProgress),
            ("Host setup requires review and preserves existing project files", () => HostSetupDialogTests.ReviewThenInstall(Pump)),
            ("the window is in Korean on a Korean Windows, and in English else", MainWindowInKorean),
            ("saved-work revision picker requires an explicit selection", SavedWorkRevisionChoiceDialog),
            ("saved-work review offers only explicit folder actions", SavedWorkReviewFolderDialog),
            ("saved-work cancellation reports refusal without assuming the outcome", () => ShutdownTests.SavedWorkCancellationFeedback(Pump)),
            ("late saved-work cancellation cannot replace the next recovery status", () => ShutdownTests.SavedWorkOldCancellationDoesNotChangeNewRecovery(Pump)),
            ("code is masked by default with no hidden cleartext copy", DefaultMasked),
            ("explicit reveal and visible edit update the masked input", RevealAndEdit),
            ("hide retires cleartext without erasing retry input", HideRetainsPassword),
            ("masked replacement never resurrects the old revealed value", ReplaceAfterHide),
            ("explicit clear wipes both views and resets visibility", ClearBothViews),
            ("disabled input hides and refuses a programmatic reveal", DisabledInput),
            ("hidden advanced content retires the cleartext view", HiddenInput),
            ("window deactivation masks but preserves retry input", DeactivatedWindow),
            ("unloading clears and detaches the previous window", UnloadAndReattach),
            ("closing the owning window retires the input", CloseWindow),
            ("input length ceiling rejects overlong replacement", BoundedInput),
            ("diagnostics clipboard failure preserves retry and redaction", DiagnosticsClipboardFailure),
            ("diagnostics save dialog never offers overwrite", DiagnosticsSaveTests.DialogNeverOffersOverwrite),
            ("diagnostics save refuses an existing destination", DiagnosticsSaveTests.TakenDestinationsAreRefused),
            ("diagnostics FileOk cancels a collision and allows another name", DiagnosticsSaveTests.FileOkCancelsCollisionAndAllowsASecondSelection),
            ("diagnostics save keeps the original bundle and guides a new name", DiagnosticsSaveTests.ExistingDestinationKeepsOriginalAndGuidesNewName),
            ("diagnostics save writes a redacted bundle to a new name", DiagnosticsSaveTests.NewDestinationWritesRedactedBundle),
            ("diagnostics save reports real Windows ACL denial and allows retry", DiagnosticsSaveTests.WindowsWriteDenialKeepsGuidanceAndAllowsRetry),
            ("diagnostics save reports fixed guidance for a refused destination", DiagnosticsSaveTests.RejectedDestinationKeepsFixedGuidance),
            ("Guest chooses a different destination without treating a Git folder as too long", MainWindowDestinationRecovery),
            ("declined Publisher approval exposes explicit Launcher recovery without update approval", MainWindowDeclinedPublisherRecovery),
            ("MainWindow same-invite working-copy retirement keeps selected retry input", MainWindowRetainsRetry),
            ("MainWindow retention opt-out clears pending and input copies", MainWindowOptOut),
            ("MainWindow changing invite forgets the previous credential", MainWindowChangesInvite),
            ("opening an invalid invite file preserves input and allows retry", InviteFileRecoversFromInvalidEncoding),
            ("opening a share file preserves the current invite and directs to explicit import", InviteFileRejectsSensitiveShare),
            ("clipboard read failures preserve invite and allow explicit retry", GuestShareClipboardRetry),
            ("one-paste shared invite imports masked code only after replacing old invite", MainWindowImportsGuestShare),
            ("pasting a plaintext share into ordinary invite field retires it before inspection", MainWindowRejectsPlaintextSharePaste),
            ("MainWindow shutdown forgets pending and input copies", MainWindowShutdown),
            ("receive verification remains visibly busy after all bytes arrive", MainWindowProgress),
            ("late progress preserves paused feedback until resume", MainWindowPausedProgress),
            ("pause and resume wait for confirmed runtime events in either ACK order", () => ShutdownTests.PauseAcknowledgement(Pump)),
            ("duplicate receive controls send one pending command", () => ShutdownTests.DuplicateReceiveControls(Pump)),
            ("old receive controls cannot change a replacement workflow", () => ShutdownTests.ReplacedReceiveControls(Pump)),
            ("cancel remains available and dominates late pause events and ACKs", () => ShutdownTests.CancelDuringPause(Pump)),
            ("ordinary cancellation waits for the receive terminal result", () => ShutdownTests.OrdinaryCancelWaitsForTerminalResult(Pump)),
            ("confirmed cancellation clears unconfirmed acknowledgement diagnostics", () => ShutdownTests.OrdinaryCancelWaitsForTerminalResult(Pump, false)),
            ("queued progress belongs to its original receive lifetime", () => ShutdownTests.QueuedReceiveProgress(Pump)),
            ("cancel during invite inspection never starts a transfer", () => ShutdownTests.CancelDuringInspection(Pump)),
            ("cancelled receive validator cannot retire replacement", () => PreviewTests.CancelledReceiveValidationCannotRetireReplacement(Pump, rememberCode: false)),
            ("cancelled receive validator cannot retire replacement with in-memory retry code", () => PreviewTests.CancelledReceiveValidationCannotRetireReplacement(Pump, rememberCode: true)),
            ("blocked optional destination preference cannot stop receive", () => ShutdownTests.UnwritablePreferenceDoesNotBlockReceive(Pump)),
            ("mutating recovery actions cannot interrupt an in-flight receive", () => ShutdownTests.RecoveryActionsCannotInterruptReceive(Pump)),
            ("commit-phase cancellation refusal never reports success", () => ShutdownTests.CommittingProjectRefusesCancellationWithoutFalseSuccess(Pump)),
            ("cancel rejection cannot echo the already-retired synthetic access code", () => ShutdownTests.CancelledControlNeverEchoesRetiredCredential(Pump)),
            ("cancel-time diagnostic cannot echo the already-retired synthetic access code", () => ShutdownTests.CancelLateDiagnosticDoesNotReopenSecretBearingUI(Pump)),
            ("old trust ACK cannot block replacement receive trust approval", () => ShutdownTests.OldTrustAckCannotBlockNewReceiveTrustChallenge(Pump)),
            ("real publisher trust modal retires with receive and preserves approval", () => ShutdownTests.TrustModalRetirement(Pump)),
            ("invalid publisher trust retains primary error across control and terminal outcomes", () => ShutdownTests.InvalidTrustRetainsPrimaryFailure(Pump)),
            ("Launcher activation targets the visible project review, never hidden or retired", () => ShutdownTests.ActivationTargetsOnlyVisibleUpdateReview(Pump)),
            ("project update recovery offers fresh review, not automatic activation", () => ShutdownTests.UpdateRecoveryLabelsReviewWithoutStartingReceive(Pump)),
            ("project update review labels last-observed Coordinator revision accurately", ShutdownTests.ProjectUpdateReviewShowsHonestFreshnessBoundary),
            ("project update review sends one decision and ignores a retired receive", () => ShutdownTests.ProjectUpdateReviewDecision(Pump)),
            ("Coordinator start failure retries the same invite under both access-code policies", () => ShutdownTests.RetryAfterReceiveStartFailure(Pump)),
            ("matching copy is sent only on explicit receive and not on retry", () => ShutdownTests.MatchingCopyIsNotSentOnAutomaticRetry(Pump)),
            ("matching copy picker rejects cancellation, stale input and expected failure", () => ShutdownTests.MatchingCopyPickerKeepsCurrentRequest(Pump)),
            ("failed receive redacts an opt-out synthetic access code before retiring it", () => ShutdownTests.FailedReceiveRedactsOptOutSecret(Pump)),
            ("repeated Close waits for real bridge cleanup", () => ShutdownTests.RepeatedClose(Pump)),
            ("shutdown cancels pending requests and disables new input", () => ShutdownTests.PendingRequestAndInput(Pump)),
            ("queued bridge work cannot reopen a closing workflow", () => ShutdownTests.QueuedEvents(Pump)),
            ("unresponsive bridge is terminated before the window closes", () => ShutdownTests.UnresponsiveChild(Pump)),
            ("late runtime verification cannot start a child after close", () => ShutdownTests.CloseDuringVerification(Pump)),
            ("close during startup health is handled without becoming ready", () => ShutdownTests.CloseDuringHealth(Pump)),
            ("OS refusal after runtime verification leaves a usable error without exposing paths", () => ShutdownTests.RefusedStartup(Pump)),
            ("healthy startup still reaches the ready UI", () => ShutdownTests.HealthyStartup(Pump)),
            ("unready startup leaves receive unavailable", () => ShutdownTests.UnreadyStartup(Pump)),
            ("rejected bridge envelopes never retain pending requests", () => ShutdownTests.RejectedEnvelopes(Pump)),
            ("healthy preview publishes once and suppresses duplicate input", () => PreviewTests.Healthy(Pump)),
            ("invalid saved Projects root is recovered before preview or receive", () => PreviewTests.InvalidSavedDestination(Pump)),
            ("current inspection validation publishes its recovery project", () => PreviewTests.CurrentValidation(Pump)),
            ("invite replacement fences an already completed old preview", () => PreviewTests.ReplacedInvite(Pump, false)),
            ("invite replacement fences an already completed old preview failure", () => PreviewTests.ReplacedInvite(Pump, true)),
            ("destination replacement fences preview results", () => PreviewTests.ReplacedDestination(Pump)),
            ("late inspection validation cannot overwrite or retire a newer preview", () => PreviewTests.LateValidation(Pump, false)),
            ("late inspection validation failure preserves a newer preview", () => PreviewTests.LateValidation(Pump, true)),
            ("receive start retires pending preview work", () => PreviewTests.ReceiveStarts(Pump)),
            ("closing retires late preview validation", () => PreviewTests.CloseDuringValidation(Pump)),
            ("current preview rejection remains actionable", () => PreviewTests.CurrentFailure(Pump)),
            ("healthy Active handoff retires transient auth after one start", () => UnityLaunchTests.HealthyActive(Pump)),
            ("superseded Active does not refresh the original handoff", () => UnityLaunchTests.ChangedActivePointer(Pump, false)),
            ("Active superseded after refresh does not start Unity", () => UnityLaunchTests.ChangedActivePointer(Pump, true)),
            ("superseded Active with changed Unity version is not offered offline", () => UnityLaunchTests.ChangedActivePointer(Pump, true, false)),
            ("healthy completed receive opens verified Unity once", () => UnityLaunchTests.ReceiveCompletion(Pump, false)),
            ("late receive cancellation preserves Active for manual opening", () => UnityLaunchTests.ReceiveCompletion(Pump, true)),
            ("closing final receive validation cannot publish or launch", () => UnityLaunchTests.CloseDuringReceiveCompletion(Pump)),
            ("invite replacement fences late Active validation", () => UnityLaunchTests.InviteDuringValidation(Pump)),
            ("close cancels and waits for Unity operation cleanup", () => UnityLaunchTests.CloseDuringValidation(Pump)),
            ("invite replacement fences a late Editor probe", () => UnityLaunchTests.InviteDuringProbe(Pump)),
            ("failed automatic Editor probe preserves verified receive for manual choice", () => UnityLaunchTests.AutomaticProbeFailureKeepsVerifiedReceive(Pump)),
            ("cancel after refresh retires only the unused handoff", () => UnityLaunchTests.InviteAfterRefresh(Pump)),
            ("late path preparation cannot open the previous context", () => UnityLaunchTests.InviteDuringPathPreparation(Pump)),
            ("repeated open starts only one Unity pipeline", () => UnityLaunchTests.DuplicateOpen(Pump)),
            ("late launch failure preserves the newer ready context", () => UnityLaunchTests.LateFailure(Pump)),
            ("malformed handoff fails closed and fresh receive can launch", () => UnityLaunchTests.InvalidHandoffThenFreshReceive(Pump, false)),
            ("truncated handoff fails closed and fresh receive can launch", () => UnityLaunchTests.InvalidHandoffThenFreshReceive(Pump, true)),
            ("Unity validation failure redacts the transient code", () => UnityLaunchTests.LaunchFailureRedactsWorkingCode(Pump, false)),
            ("Unity post-refresh failure redacts and cleans its handoff", () => UnityLaunchTests.LaunchFailureRedactsWorkingCode(Pump, true)),
            ("ambiguous Unity startup retains handoff without allowing duplicate launch", () => UnityLaunchTests.AmbiguousStartupKeepsHandoff(Pump)),
            ("unresolved prior Unity startup preserves both confirmed receipts and offers a folder-only reminder", () => UnityLaunchTests.PreviousStartupBlockedRemainsDistinct(Pump)),
            ("confirmed child start without confirmed recovery record retains a separate reminder", () => UnityLaunchTests.StartedWithoutReceiptStillShowsLocalRecovery(Pump)),
            ("Existing Active opens without realtime auth or handoff", () => UnityLaunchTests.ExistingActive(Pump, false)),
            ("metadata refusal shows only safe recovery actions", () => UnityLaunchTests.MetadataFailureRecovery(Pump)),
            ("unreachable Host offers verified offline recovery separately from retry", () => UnityLaunchTests.OfflineHostRecovery(Pump)),
            ("Existing Active replacement fences late path work", () => UnityLaunchTests.ExistingActive(Pump, true)),
            ("manual Editor retry sends the received project to a real Windows test child", () => UnityLaunchTests.ManualGuestLaunch(Pump)),
            ("exact Editor selection publishes in its current context", () => UnityLaunchTests.EditorSelection(Pump, false)),
            ("late Editor selection cannot change a replacement context", () => UnityLaunchTests.EditorSelection(Pump, true)),
            ("failed automatic Editor probe preserves offline Active and offers manual choice", () => UnityLaunchTests.AutomaticProbeFailureKeepsExistingActive(Pump)),
            ("existing Active recovery survives exact Editor selection without joining", () => UnityLaunchTests.ExistingRecoveryAfterEditorSelection(Pump)),
            ("cancelled Editor probe terminates its owned child", () => UnityLaunchTests.CancelledProbeChild(Pump)),
            ("close waits for unused handoff cleanup before finishing", () => UnityLaunchTests.CloseDuringPathPreparation(Pump)),
        };
        if (args is ["--signed-guest"])
            tests = [.. tests, ("signed Guest A to B reaches the Windows launch child with exact Scene bytes",
                () => UnityLaunchTests.SignedGuestLaunch(Pump)), ("signed B receive cannot commit across an actual native remembered A start",
                () => UnityLaunchTests.ConcurrentSignedGuestLaunch(Pump))];
        var failures = 0;
        try
        {
            foreach (var test in tests)
            {
                try
                {
                    CallbackFailures.Clear();
                    test.Run();
                    Pump();
                    Console.WriteLine($"PASS {test.Name}");
                }
                catch (Exception exception)
                {
                    failures++;
                    // Assertions intentionally do not print input contents.
                    Console.WriteLine($"FAIL {test.Name}: {exception.GetType().Name}: {exception.Message}");
                }
            }
            Console.WriteLine($"RESULT {tests.Length - failures}/{tests.Length} passed");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void DefaultMasked()
    {
        using var host = new InputWindow();
        host.Input.Password = SampleCode;
        RequireMasked(host.Input);
        Require(Element<Button>(host.Input, "ClearCodeButton").IsEnabled, "Clear should be available for nonempty input.");
        host.Input.Clear();
        Require(!Element<Button>(host.Input, "ClearCodeButton").IsEnabled, "Clear should be disabled for empty input.");
    }

    private static void RevealAndEdit()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        var text = Element<TextBox>(host.Input, "RevealedCodeBox");
        Require(text.Text == SampleCode && text.IsVisible, "Explicit reveal should display the current input.");
        Require(!Element<PasswordBox>(host.Input, "MaskedCodeBox").IsVisible, "Masked view must not overlap revealed view.");
        text.Text = "replacement-ui-test-code";
        Require(host.Input.Password == text.Text, "Visible edit must update the credential used for receiving.");
        Require(AutomationProperties.GetName(Element<ToggleButton>(host.Input, "RevealCodeButton")) == "Hide access code",
            "The accessible toggle label must describe its current action.");
    }

    private static void HideRetainsPassword()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        Element<ToggleButton>(host.Input, "RevealCodeButton").IsChecked = false;
        RequireMasked(host.Input);
        Require(host.Input.Password == SampleCode, "Clearing the hidden text view must not erase retry input.");
        Reveal(host.Input);
        host.Input.Hide();
        RequireMasked(host.Input);
        Require(host.Input.Password == SampleCode, "Direct hide must preserve masked input.");
    }

    private static void ReplaceAfterHide()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        host.Input.Hide();
        host.Input.Password = "replacement-ui-test-code";
        RequireMasked(host.Input);
        Element<ToggleButton>(host.Input, "RevealCodeButton").IsChecked = true;
        Require(Element<TextBox>(host.Input, "RevealedCodeBox").Text == "replacement-ui-test-code",
            "Reveal must use the new input, not a retired view.");
    }

    private static void ClearBothViews()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        Element<Button>(host.Input, "ClearCodeButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Require(host.Input.Password.Length == 0, "Clear button must retire masked input.");
        RequireMasked(host.Input);
        Element<ToggleButton>(host.Input, "RevealCodeButton").IsChecked = true;
        Require(Element<TextBox>(host.Input, "RevealedCodeBox").Text.Length == 0, "Old value must not reappear after clear.");
        host.Input.Clear();
        RequireMasked(host.Input);
    }

    private static void DisabledInput()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        host.Input.IsEnabled = false;
        RequireMasked(host.Input);
        Require(host.Input.Password == SampleCode, "Receive-time disabling must preserve selected retry input.");
        Element<ToggleButton>(host.Input, "RevealCodeButton").IsChecked = true;
        RequireMasked(host.Input);
        host.Input.IsEnabled = true;
        RequireMasked(host.Input);
    }

    private static void HiddenInput()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        host.Input.Visibility = Visibility.Collapsed;
        Pump();
        RequireMasked(host.Input);
        Require(host.Input.Password == SampleCode, "Collapsing advanced details must not forget retained input.");
        host.Input.Visibility = Visibility.Visible;
        Pump();
        RequireMasked(host.Input);
    }

    private static void DeactivatedWindow()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        Deactivate(host.Window);
        RequireMasked(host.Input);
        Require(host.Input.Password == SampleCode, "Switching windows must preserve masked retry input.");
    }

    private static void UnloadAndReattach()
    {
        using var original = new InputWindow();
        Reveal(original.Input);
        original.Window.Content = null;
        Pump();
        Require(original.Input.Password.Length == 0 && !original.Input.IsLoaded, "Unloading must retire input.");
        RequireMasked(original.Input);
        using var current = new InputWindow(original.Input);
        Reveal(current.Input);
        Deactivate(original.Window);
        Require(Element<ToggleButton>(current.Input, "RevealCodeButton").IsChecked == true,
            "An old detached window must not affect a reused input.");
        Deactivate(current.Window);
        RequireMasked(current.Input);
    }

    private static void CloseWindow()
    {
        using var host = new InputWindow();
        Reveal(host.Input);
        host.Window.Close();
        Pump();
        Require(host.Input.Password.Length == 0, "Window close must retire masked input.");
        RequireMasked(host.Input);
    }

    private static void BoundedInput()
    {
        using var host = new InputWindow();
        Require(Element<PasswordBox>(host.Input, "MaskedCodeBox").MaxLength == 8192, "Masked length bound changed.");
        Require(Element<TextBox>(host.Input, "RevealedCodeBox").MaxLength == 8192, "Revealed length bound changed.");
        host.Input.Password = new string('a', 8192);
        try
        {
            host.Input.Password = new string('a', 8193);
            throw new InvalidOperationException("Overlong replacement was accepted.");
        }
        catch (ArgumentOutOfRangeException)
        {
            Require(host.Input.Password.Length == 8192, "Rejected replacement must preserve valid prior input.");
            RequireMasked(host.Input);
        }
    }

    private static void MainWindowDestinationRecovery()
    {
        WithMainWindow(window =>
        {
            var button = (Button)window.FindName("ChooseShorterLocationButton");
            foreach (var (code, label) in new[]
            {
                ("destination_contains_unmanaged_content", "Choose a Projects folder"),
                ("project_destination_name_too_long", "Choose a shorter project location"),
                ("destination_is_project_directory", "Choose a Projects folder"),
                ("destination_invalid", "Choose a Projects folder"),
                ("unsafe_guest_destination", "Choose a Projects folder"),
                ("invalid_guest_destination", "Choose a Projects folder"),
                ("destination_overlaps_runtime", "Choose a Projects folder"),
                ("path_length_risk", "Choose a shorter project location"),
            })
            {
                Invoke(window, "ShowFailure", "Project path is too long or unsafe.", code, "");
                Require(button.Visibility == Visibility.Visible && Equals(button.Content, label),
                    $"Expected folder picker recovery for {code}; path length is a separate problem.");
                var status = ((TextBlock)window.FindName("StatusText")).Text;
                var failureTitle = ((TextBlock)window.FindName("FailureTitleText")).Text;
                Require(label == "Choose a Projects folder" ? status == failureTitle : status == "Project path is too long or unsafe.",
                    $"Expected the stable folder guidance to replace the generic Runtime message for {code}.");
                Require(((Button)window.FindName("RetryButton")).Visibility == Visibility.Collapsed,
                    "Do not encourage retrying into the same refused folder.");
            }
            Invoke(window, "ShowFailure", "", "session_replaced", "");
            Require(button.Visibility == Visibility.Collapsed, "Do not retain a previous folder action for a replaced session.");
            Require(((Button)window.FindName("PasteNewInviteButton")).Visibility == Visibility.Visible,
                "The independent first-session recovery must still request a new signed invite.");
            Invoke(window, "ShowFailure", "", "access_code_incorrect", "");
            Require(button.Visibility == Visibility.Collapsed, "Do not retain the previous folder action.");
        });
    }

    private static void MainWindowDeclinedPublisherRecovery()
    {
        WithMainWindow(window =>
        {
            Invoke(window, "ShowFailure", "Publisher fingerprint approval was declined.",
                "publisher_not_trusted", "Public synthetic declined approval.");
            Require(((Border)window.FindName("FailureBorder")).Visibility == Visibility.Visible,
                "The recovery card itself must be visible.");
            Require(((TextBlock)window.FindName("FailureTitleText")).Text == "Publisher approval declined",
                "The recovery card should distinguish a declined Publisher from a generic failure.");
            Require(((TextBlock)window.FindName("FailureMessageText")).Text.Contains("Confirm it with the Host before approving", StringComparison.Ordinal),
                "Retry must keep the fingerprint comparison explicit.");
            Require(((Button)window.FindName("RetryButton")).Visibility == Visibility.Visible,
                "Retry should repeat the receive flow rather than trusting this Publisher.");
            Require(((Button)window.FindName("PasteNewInviteButton")).Visibility == Visibility.Visible,
                "A Guest must be able to replace an unexpected invite.");
            Require(((Button)window.FindName("UseLatestProjectButton")).Visibility == Visibility.Collapsed,
                "Declining a Publisher is not a Project update decision.");
            Require(((Button)window.FindName("OpenExistingProjectButton")).Visibility == Visibility.Collapsed,
                "Do not offer an existing project until independently verified.");
        });
    }

    private static void DiagnosticsClipboardFailure()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            var status = (TextBlock)window.FindName("StatusText");
            Invoke(window, "AppendDiagnostic", "fixture diagnostic " + SampleCode);
            var writes = 0;
            Action<string> busy = bundle =>
            {
                writes++;
                Require(!bundle.Contains(SampleCode, StringComparison.Ordinal), "Clipboard payload leaked a synthetic credential.");
                throw new System.Runtime.InteropServices.COMException(SampleCode, unchecked((int)0x800401D0));
            };
            Invoke(window, "CopyDiagnostics", busy);
            Require(writes == 1, "Clipboard contention must not spin or retry automatically.");
            Require(status.Text.Contains("Could not copy", StringComparison.Ordinal), "Clipboard failure must be reported.");
            Require(!status.Text.Contains(SampleCode, StringComparison.Ordinal), "Clipboard exception details leaked.");
            Require(input.Password == SampleCode && Equals(PendingCode(window), SampleCode), "Retry credentials changed.");
            string? copied = null;
            Invoke(window, "CopyDiagnostics", (Action<string>)(bundle => copied = bundle));
            Require(copied is not null && copied.Contains("diagnostics_clipboard_write_failed", StringComparison.Ordinal),
                "A successful retry must include the safe failure diagnostic.");
            Require(!copied!.Contains(SampleCode, StringComparison.Ordinal), "Retry payload leaked a synthetic credential.");
            Require(status.Text.StartsWith("Diagnostics copied.", StringComparison.Ordinal), "Success must be reported only after writing.");
        });
    }

    private static void MainWindowRetainsRetry()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            Invoke(window, "ClearPendingAccessCode", false);
            Require(PendingCode(window) is null, "Bridge working copy should be retired.");
            Require(input.Password == SampleCode, "Selected session retry input should remain available.");
            RequireMasked(input);
        });
    }

    private static void MainWindowOptOut()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            ((CheckBox)window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = false;
            Require(input.Password.Length == 0 && PendingCode(window) is null, "Opt-out must retire all credential copies.");
            RequireMasked(input);
        });
    }

    private static void MainWindowChangesInvite()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            ((TextBox)window.FindName("InviteTextBox")).Text = "changed-placeholder-invite";
            Require(input.Password.Length == 0 && PendingCode(window) is null, "Invite edit must forget old credentials.");
            RequireMasked(input);
        });
    }

    private static void InviteFileRecoversFromInvalidEncoding()
    {
        WithMainWindow(window =>
        {
            var invite = (TextBox)window.FindName("InviteTextBox");
            var open = (Button)window.FindName("OpenInviteButton");
            var status = (TextBlock)window.FindName("StatusText");
            var failure = (Border)window.FindName("FailureBorder");
            invite.Text = "previous signed invite";
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".teamforge");
            try
            {
                // A benign text file with a CP949 Hangul character, not valid UTF-8.
                File.WriteAllBytes(file, [0x7b, 0x22, 0xc7, 0xd1, 0x22, 0x7d]);
                window.OpenInviteFile(file);
                Require(invite.Text == "previous signed invite", "Invalid encoding must not overwrite the current invite.");
                Require(failure.Visibility == Visibility.Visible && open.IsEnabled,
                    "The failure must be visible without preventing an invite-file retry.");
                Require(status.Text.Contains("UTF-8", StringComparison.Ordinal),
                    "Tell the user what text format to use on retry.");

                foreach (var withBom in new[] { false, true })
                {
                    var ordinaryInvite = withBom ? "{\"label\":\"보내기\"}" : "{\"label\":\"받기\"}";
                    File.WriteAllText(file, ordinaryInvite, new System.Text.UTF8Encoding(withBom));
                    window.OpenInviteFile(file);
                    Require(invite.Text == ordinaryInvite && failure.Visibility == Visibility.Collapsed,
                        "A corrected UTF-8 file with or without a BOM must load and clear the failure.");
                    Require(status.Text.StartsWith("Invite loaded.", StringComparison.Ordinal),
                        "Loading text should direct to preview, not claim that the invite was verified.");
                }
            }
            finally { File.Delete(file); }
        });
    }

    private static void InviteFileRejectsSensitiveShare()
    {
        WithMainWindow(window =>
        {
            var invite = (TextBox)window.FindName("InviteTextBox");
            var status = (TextBlock)window.FindName("StatusText");
            var input = (AccessCodeInput)window.FindName("AccessCodeBox");
            var preview = (Border)window.FindName("PreviewBorder");
            var diagnostics = (TextBox)window.FindName("DiagnosticsTextBox");
            invite.Text = "{\"label\":\"ordinary public invite fixture\"}";
            input.Password = "previous-code";
            preview.Visibility = Visibility.Visible;
            var share = JsonSerializer.Serialize(new
            {
                format = GuestShareEnvelope.Format,
                signedInvite = "{\"label\":\"replacement public invite fixture\"}",
                accessCode = SampleCode,
            });
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".teamforge");
            try
            {
                File.WriteAllText(file, share);
                window.OpenInviteFile(file);
                Require(invite.Text == "{\"label\":\"ordinary public invite fixture\"}" &&
                        preview.Visibility == Visibility.Visible && input.Password == "previous-code",
                    "Refusing a sensitive file must preserve the previous invite, preview and code.");
                Require(status.Text.Contains("Paste invite + code", StringComparison.Ordinal) &&
                        !status.Text.Contains("Invite loaded.", StringComparison.Ordinal),
                    "Point to the deliberate share operation; never report that the file was loaded.");
                Require(!diagnostics.Text.Contains(SampleCode, StringComparison.Ordinal) &&
                        !status.Text.Contains(SampleCode, StringComparison.Ordinal),
                    "Never publish the synthetic reusable code from a refused file.");
            }
            finally { File.Delete(file); }
        });
    }

    private static void GuestShareClipboardRetry()
    {
        WithMainWindow(window =>
        {
            var invite = (TextBox)window.FindName("InviteTextBox");
            var input = (AccessCodeInput)window.FindName("AccessCodeBox");
            var preview = (Border)window.FindName("PreviewBorder");
            var status = (TextBlock)window.FindName("StatusText");
            var diagnostics = (TextBox)window.FindName("DiagnosticsTextBox");
            invite.Text = "previous signed invite";
            input.Password = "previous-code";
            preview.Visibility = Visibility.Visible;
            var reads = 0;
            var prompts = 0;
            window.ImportGuestShare(() =>
            {
                reads++;
                throw new System.Runtime.InteropServices.COMException(SampleCode, unchecked((int)0x800401D0));
            }, () => { prompts++; return true; });
            Require(reads == 1 && prompts == 0, "Do not loop, prompt, or assume the content was read.");
            Require(status.Text.Contains("Try", StringComparison.Ordinal) &&
                    status.Text.Contains("Paste invite + code", StringComparison.Ordinal) &&
                    diagnostics.Text.Contains("shared_invite_clipboard_read_failed", StringComparison.Ordinal) &&
                    !diagnostics.Text.Contains("shared_invite_invalid", StringComparison.Ordinal),
                "Distinguish local clipboard access failure from an invalid share and direct to retry.");
            Require(!diagnostics.Text.Contains(SampleCode, StringComparison.Ordinal) &&
                    !status.Text.Contains(SampleCode, StringComparison.Ordinal), "Do not expose exception details.");
            Require(invite.Text == "previous signed invite" && input.Password == "previous-code" &&
                    preview.Visibility == Visibility.Visible, "Do not discard an existing preview or invite.");

            window.ImportGuestShare(() => "invalid text", () => { prompts++; return true; });
            Require(prompts == 0 && diagnostics.Text.Contains("shared_invite_invalid", StringComparison.Ordinal),
                "Actual malformed content must stay distinguishable and cannot be imported.");
            var share = JsonSerializer.Serialize(new {
                format = GuestShareEnvelope.Format, signedInvite = "{}", accessCode = SampleCode
            });
            window.ImportGuestShare(() => share, () => { prompts++; return false; });
            Require(prompts == 1 && input.Password == "previous-code" && invite.Text == "previous signed invite",
                "Retrying must not bypass the user's explicit import confirmation.");
            window.ImportGuestShare(() => share, () => { prompts++; return true; });
            Require(prompts == 2 && invite.Text == "{}" && input.Password == SampleCode,
                "Accepting the explicit retry should import the same valid share.");
            RequireMasked(input);
        });
    }

    private static void MainWindowImportsGuestShare()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            var inviteBox = (TextBox)window.FindName("InviteTextBox");
            inviteBox.Text = "previous signed invite";
            input.Password = "previous-code";
            Invoke(window, "ApplyGuestShare", new GuestShareEnvelope(
                "{\"schema\":1,\"projectId\":\"public-fixture\"}", SampleCode));
            Require(inviteBox.Text.Contains("public-fixture", StringComparison.Ordinal),
                "The new signed invite should replace the old one.");
            Require(input.Password == SampleCode, "The shared access code must enter only the masked input.");
            RequireMasked(input);
            Require(PendingCode(window) is null, "An old invite's working credential must not survive import.");
            Require(!inviteBox.Text.Contains(SampleCode, StringComparison.Ordinal),
                "The reusable credential must never be displayed in the invite field.");
            inviteBox.Text = "another signed invite";
            Require(input.Password.Length == 0, "A subsequent invite replacement must forget the imported code.");
        });
    }

    private static void MainWindowRejectsPlaintextSharePaste()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            var inviteBox = (TextBox)window.FindName("InviteTextBox");
            var package = JsonSerializer.Serialize(new
            {
                format = GuestShareEnvelope.Format,
                signedInvite = "{\"schema\":1}",
                accessCode = SampleCode,
            });
            inviteBox.Text = package; // Simulate user's ordinary Ctrl+V, no real clipboard.
            Require(inviteBox.Text.Length == 0, "Plaintext package must not remain in the visible invite field.");
            Require(input.Password.Length == 0 && PendingCode(window) is null,
                "Accidental sensitive paste must retire the previous invite's secret.");
            Require(((TextBlock)window.FindName("StatusText")).Text.Contains("Paste invite + code", StringComparison.Ordinal),
                "Tell the user how to import the shared package safely.");
        });
    }

    private static void MainWindowShutdown()
    {
        WithMainWindow(window =>
        {
            var input = SeedMainWindow(window);
            window.Close();
            Pump();
            Require(input.Password.Length == 0 && PendingCode(window) is null, "Shutdown must retire credential copies.");
            RequireMasked(input);
        });
    }

    private static void SavedWorkRevisionChoiceDialog()
    {
        var choice = new SavedWorkRevisionChoice("Example", "00000000-0000-4000-8000-000000000001",
            "synthetic", 1, 2, new string('a', 64), new string('b', 64));
        var dialog = new SavedWorkRevisionDialog(new SavedWorkRevisionList(new[] { choice }, 1, 0));
        try
        {
            var root = (DockPanel)dialog.Content;
            var list = root.Children.OfType<ListBox>().Single();
            var buttons = root.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
            Require(list.Items.Count == 1 && !buttons[0].IsEnabled && buttons[1].IsEnabled,
                "Choose requires a real revision selection; browse remains available.");
            list.SelectedIndex = 0;
            Require(buttons[0].IsEnabled && ReferenceEquals(list.SelectedItem, choice),
                "Selecting the actual list entry enables choosing that revision.");
            list.SelectedIndex = -1;
            Require(!buttons[0].IsEnabled, "Clearing the selection disables choosing.");
        }
        finally { dialog.Close(); }
    }

    private static void SavedWorkReviewFolderDialog()
    {
        var root = Path.Combine(Path.GetTempPath(), "teamforge-review-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = new SavedWorkRecoveryResult(root, 2, 1, 0, 0, 0, 0, 0) { ReviewGuideAvailable = true };
            var dialog = new SavedWorkReviewDialog(result, "Synthetic review");
            try
            {
                var panel = (DockPanel)dialog.Content;
                var buttons = panel.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
                Require(buttons.Length == 4 && buttons[0].IsEnabled && buttons[1].IsEnabled &&
                    !buttons[2].IsEnabled && buttons[3].IsCancel && dialog.SelectedTarget is null,
                    "No preserved folder or implicit action may be selected.");
                Require(panel.Children.OfType<TextBlock>().Single().Text.Contains("recovery-review.txt"),
                    "Explain where to start the review.");
            }
            finally { dialog.Close(); }
            Directory.CreateDirectory(Path.Combine(root, "unmerged-local"));
            var withFiles = new SavedWorkReviewDialog(result, "Synthetic review");
            try
            {
                var buttons = ((DockPanel)withFiles.Content).Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
                Require(buttons[2].IsEnabled && withFiles.SelectedTarget is null,
                    "A preserved folder enables only an explicit inspection action.");
            }
            finally { withFiles.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void MainWindowInKorean()
    {
        string English() { var found = string.Empty; WithMainWindow(window => found = string.Join("\n", Texts(window))); return found; }
        var before = English();
        Require(before.Contains("Join a TeamForge project") && !before.Any(letter => letter is >= '가' and <= '힣'), "English stays as it was.");
        LauncherLanguage.KoreanForTests = true;
        try
        {
            WithMainWindow(window =>
            {
                var left = Texts(window).Where(text => text.Any(char.IsAsciiLetter) && !text.Any(letter => letter is >= '가' and <= '힣') && text != "TeamForge").ToArray();
                Require(left.Length == 0, "Still in English: " + string.Join(" | ", left));
                Invoke(window, "ShowFailure", LauncherLanguage.OfRuntime("A message of tomorrow.", string.Empty), "host_unreachable", "detail");
                Require(((TextBlock)window.FindName("StatusText")).Text == "호스트에 접속할 수 없습니다", "A message without Korean gives way to the title.");
                Require(((TextBlock)window.FindName("FailureCodeText")).Text == "코드: host_unreachable", "The code is as it was.");
                Require(((TextBox)window.FindName("DiagnosticsTextBox")).Text.Contains("host_unreachable: detail"), "Diagnostics are as they were.");
            });
        }
        finally { LauncherLanguage.KoreanForTests = null; }
        Require(English() == before, "And English again.");
    }

    // What the layout itself shows. Folders and what was typed are not of it.
    private static IEnumerable<string> Texts(DependencyObject root)
    {
        if (root is Window window) yield return window.Title;
        if (root is TextBlock { Text.Length: > 0 } text) yield return text.Text;
        if (root is HeaderedContentControl { Header: string header }) yield return header;
        if (root is ContentControl { Content: string content }) yield return content;
        if (root is FrameworkElement { ToolTip: string tip }) yield return tip;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var found in Texts(child)) yield return found;
    }

    private static void MainWindowStartupProgress()
    {
        WithMainWindow(window =>
        {
            var progress = (ProgressBar)window.FindName("ReceiveProgress");
            var status = (TextBlock)window.FindName("StatusText");
            Require(progress.IsIndeterminate, "Bundled Runtime startup must show real busy feedback.");
            Require(status.Text.Contains("runtime", StringComparison.OrdinalIgnoreCase),
                "Startup must explain what the Launcher is doing.");
            var recovery = (Button)window.FindName("RecoverSavedWorkButton");
            var cancelRecovery = (Button)window.FindName("CancelSavedWorkRecoveryButton");
            Require(!recovery.IsEnabled && cancelRecovery.Visibility == Visibility.Collapsed,
                "Recovery must not run before the verified runtime is ready.");
            typeof(MainWindow).GetField("_savedWorkRecoveryRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            Invoke(window, "UpdateSavedWorkRecoveryActions");
            Require(cancelRecovery.Visibility == Visibility.Visible && cancelRecovery.IsEnabled,
                "An active saved-work recovery offers a distinct cancellation action.");
            typeof(MainWindow).GetField("_savedWorkCancelPending", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            Invoke(window, "UpdateSavedWorkRecoveryActions");
            Require(!cancelRecovery.IsEnabled, "Duplicate cancellation is disabled while acknowledgement is pending.");
        });
    }

    private static void MainWindowProgress()
    {
        WithMainWindow(window =>
        {
            PresentEvent(window, "progress", """{"state":"Downloading","completedBytes":25,"totalBytes":100,"completedChunks":2,"totalChunks":3}""");
            var progress = (ProgressBar)window.FindName("ReceiveProgress");
            var status = (TextBlock)window.FindName("StatusText");
            Require(!progress.IsIndeterminate && progress.Value == 25, "Byte progress should display its bounded percentage.");
            Require(status.Text.Contains("2 of 3 chunks verified.", StringComparison.Ordinal),
                "Show verified chunk counts without replacing the byte percentage.");
            PresentEvent(window, "progress", """{"state":"Downloading","completedBytes":1048589,"totalBytes":2097178,"resumedBytes":1048576,"transferredBytes":13}""");
            Require(!progress.IsIndeterminate && progress.Value == 50 &&
                status.Text.Contains("1 MiB reused locally, 13 B newly received.", StringComparison.Ordinal),
                "A large reused chunk and a tiny new chunk should not look like half a project download.");
            PresentEvent(window, "progress", """{"state":"Downloading","completedChunks":3,"totalChunks":3}""");
            Require(progress.IsIndeterminate &&
                status.Text.Contains("Receiving project data… 3 of 3 chunks verified.", StringComparison.Ordinal),
                "All verified chunks without byte totals must still display receiving progress.");
            var downloading = (DiagnosticContext)typeof(MainWindow).GetField("_diagnosticContext",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Require(downloading.TransferState == "downloading", "A full chunk count must not advance the receive phase.");
            PresentEvent(window, "progress", """{"state":"Verifying","completedBytes":100,"totalBytes":100}""");
            Require(progress.IsIndeterminate, "Receiving all bytes must not imply verification has finished.");
            Require(status.Text.Contains("Verifying", StringComparison.Ordinal), "Verification needs actionable visible feedback.");
            var context = (DiagnosticContext)typeof(MainWindow).GetField("_diagnosticContext",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Require(context.TransferState == "verifying", "Support diagnostics must retain the actual phase.");
            PresentEvent(window, "progress", """{"state":"Materializing","completedFiles":2,"totalFiles":5,"percent":100}""");
            Require(!progress.IsIndeterminate && progress.Value == 40, "File preparation must use verified file counts.");
            Require(status.Text.Contains("2 of 5 verified", StringComparison.Ordinal), "Show the counts with the current stage.");
            PresentEvent(window, "progress", """{"state":"Materializing","completedFiles":9,"totalFiles":5}""");
            Require(progress.IsIndeterminate, "Invalid file counts must stay indeterminate.");
            PresentEvent(window, "progress", """{"state":"Materializing","completedFiles":5,"totalFiles":5}""");
            Require(!progress.IsIndeterminate && progress.Value == 100, "The full count applies only to verified files.");
            PresentEvent(window, "progress", """{"state":"Activating"}""");
            Require(progress.IsIndeterminate && status.Text.Contains("Activating", StringComparison.Ordinal),
                "A full file count must still be followed by a distinct activation stage.");
            PresentEvent(window, "progress", """{"percent":"NaN"}""");
            Require(progress.IsIndeterminate && double.IsFinite(progress.Value), "Non-finite progress must not enter WPF controls.");
        });
    }

    private static void MainWindowPausedProgress()
    {
        WithMainWindow(window =>
        {
            PresentEvent(window, "paused", "{}");
            var status = (TextBlock)window.FindName("StatusText");
            var paused = status.Text;
            PresentEvent(window, "progress", """{"state":"Downloading","percent":80}""");
            Require(status.Text == paused, "Queued progress must not erase the confirmed paused state.");
            var context = (DiagnosticContext)typeof(MainWindow).GetField("_diagnosticContext",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Require(context.TransferState == "paused", "Paused diagnostics must not regress to receiving.");
            PresentEvent(window, "resumed", "{}");
            PresentEvent(window, "progress", """{"state":"Downloading","percent":90}""");
            var progress = (ProgressBar)window.FindName("ReceiveProgress");
            Require(!progress.IsIndeterminate && progress.Value == 90, "Resume should accept fresh progress again.");
        });
    }

    private static void PresentEvent(MainWindow window, string name, string json)
    {
        using var document = JsonDocument.Parse(json);
        var task = (Task)typeof(MainWindow).GetMethod("HandleBridgeEventAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,
            new object[] { new BridgeEventArgs("public-fixture", name, document.RootElement.Clone()) })!;
        Require(task.IsCompleted, "Progress/state presentation must not wait on asynchronous work.");
        task.GetAwaiter().GetResult();
    }

    internal static void WithMainWindow(Action<MainWindow> test)
    {
        // Do not Show: runtime verification/bridge startup is independently
        // covered; these cases execute the real UI's cleanup handlers only.
        var window = new MainWindow();
        try { test(window); }
        finally
        {
            // Teardown does not test closing twice. The dedicated shutdown case
            // exercises the real first Close, including async-void callbacks.
            typeof(MainWindow).GetField("_closingAfterCleanup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            ((AccessCodeInput)window.FindName("AccessCodeBox")).Clear();
            window.Close();
            Pump();
        }
    }

    internal static AccessCodeInput SeedMainWindow(MainWindow window)
    {
        var input = (AccessCodeInput)window.FindName("AccessCodeBox");
        ((CheckBox)window.FindName("RememberCodeForRetriesCheckBox")).IsChecked = true;
        input.Password = SampleCode;
        typeof(MainWindow).GetField("_pendingAccessCode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, SampleCode);
        return input;
    }

    private static object? PendingCode(MainWindow window) =>
        typeof(MainWindow).GetField("_pendingAccessCode", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);

    private static void Invoke(MainWindow window, string method, params object[] args) =>
        typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);

    private static void Deactivate(Window window) =>
        typeof(Window).GetMethod("OnDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, new object[] { EventArgs.Empty });

    private static void Reveal(AccessCodeInput input)
    {
        input.Password = SampleCode;
        Element<ToggleButton>(input, "RevealCodeButton").IsChecked = true;
        Require(Element<TextBox>(input, "RevealedCodeBox").Visibility == Visibility.Visible,
            "Explicit Show must reveal loaded, enabled input.");
    }

    private static void RequireMasked(AccessCodeInput input)
    {
        Require(Element<ToggleButton>(input, "RevealCodeButton").IsChecked == false, "Input should be masked.");
        Require(Element<TextBox>(input, "RevealedCodeBox").Text.Length == 0, "Hidden view must not retain cleartext.");
        Require(Element<TextBox>(input, "RevealedCodeBox").Visibility == Visibility.Collapsed, "Revealed view must be hidden.");
        Require(Element<PasswordBox>(input, "MaskedCodeBox").Visibility == Visibility.Visible, "Masked view must be available.");
    }

    private static T Element<T>(AccessCodeInput input, string name) where T : FrameworkElement =>
        input.FindName(name) as T ?? throw new InvalidOperationException($"Missing input element: {name}");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump()
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (CallbackFailures.Count > 0)
        {
            var exception = CallbackFailures[0];
            CallbackFailures.Clear();
            throw new InvalidOperationException($"Unhandled WPF callback: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private sealed class InputWindow : IDisposable
    {
        public AccessCodeInput Input { get; }
        public Window Window { get; }

        public InputWindow(AccessCodeInput? input = null)
        {
            Input = input ?? new AccessCodeInput();
            Window = new Window { Content = Input, Width = 520, Height = 130,
                ShowInTaskbar = false, Title = "TeamForge access-code UI regression" };
            Window.Show();
            Pump();
            Require(Input.IsLoaded && Input.IsVisible, "Native WPF input must load; do not skip missing UI setup.");
        }

        public void Dispose()
        {
            Window.Close();
            Pump();
        }
    }
}
