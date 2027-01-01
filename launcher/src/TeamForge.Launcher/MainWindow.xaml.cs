using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class MainWindow : Window
{
    private readonly LauncherUserPaths _userPaths;
    private readonly LauncherStateStore _stateStore;
    private readonly DiagnosticHistory _diagnosticHistory = new();
    private BridgeClient? _bridge;
    private VerifiedActiveProject? _readyProject;
    private VerifiedExistingProject? _existingVerifiedProject;
    private bool _offerExistingRecovery;
    private JsonElement? _readyResult;
    private VerifiedUnityEditor? _explicitlyVerifiedEditor;
    private string? _verifiedServerHost;
    private string? _pendingAccessCode;
    private bool _runtimeReady;
    private bool _receiving;
    private CancellationTokenSource? _receiveInspection;
    private bool _paused;
    private long _receiveEpoch;
    private bool _pauseCommandPending;
    private string? _awaitingReceiveControlPhase;
    private bool _cancelCommandPending;
    private bool _cancellingReceive;
    private bool _closing;
    private bool _closingAfterCleanup;
    // A previous receive's pending trust ACK must not block replacement work.
    private long? _trustDialogEpoch;
    private bool _invalidTrustChallenge;
    private TrustDialog? _trustDialog;
    // Private deterministic WPF test seam; production always uses TrustDialog.
    private Func<TrustPresentation, bool>? _confirmTrustForTests = null;
    private PreviewOperation? _previewOperation;
    // Private validation seam, matching the Unity-operation lifecycle tests.
    // Production always uses the existing Core policy, never caller code.
    private Func<string, JsonElement, CancellationToken, Task<VerifiedExistingProject>> _validateInspectionExisting =
        ValidateInspectionExistingAsync;
    private DiagnosticContext _diagnosticContext = new()
    {
        ProductVersion = "0.5.1",
        LauncherVersion = "0.5.1",
        Role = "Guest",
        RuntimeManifestIdentity = RuntimePins.ManifestSha256,
    };

    internal bool IsClosing => _closing;

    public MainWindow() : this(LauncherPaths.ForCurrentUser()) { }

    internal MainWindow(LauncherUserPaths userPaths)
    {
        InitializeComponent();
        LauncherTexts.Apply(this);
        _userPaths = userPaths;
        _stateStore = new LauncherStateStore(_userPaths);
        var state = _stateStore.Load();
        DestinationTextBox.Text = state.LastProjectsRoot ?? _userPaths.DefaultProjectsRoot;
        if (state.LastOpenedProjectPath is { } lastPath) ShowLastOpenedProject(lastPath);
        if (state.LastOpenedRetainedProjectPath is { } retained) ShowLastOpenedRetainedProject(retained);
        if (state.UnconfirmedStartupPath is { } startup) ShowStartupCheck(startup);
        _diagnosticContext = _diagnosticContext with { ManagedRoot = DestinationTextBox.Text };
        ReceiveProgress.IsIndeterminate = true;
        UpdateButtons();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_closing) return;

        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64)
        {
            SetFailure(Of("This TeamForge Launcher package supports Windows x64 only."), "unsupported_platform", RuntimeInformation.OSDescription);
            return;
        }

        if (string.IsNullOrEmpty(_userPaths.StateDirectory))
        {
            SetFailure(Of("Windows did not provide a safe local TeamForge data folder."), "local_state_unavailable", "Environment.SpecialFolder.LocalApplicationData was empty.");
            return;
        }

        try
        {
            AppendDiagnostic("runtime_verification_started");
            var trustPins = new RuntimeTrustPins(
                RuntimePins.ManifestSha256,
                RuntimePins.LoaderSha256,
                "0.5.1",
                1,
                "backend/project-peer/src/guest-orchestrator-cli.mjs");
            await InitializeRuntimeAsync(
                () => RuntimeLayoutVerifier.VerifyAsync(AppContext.BaseDirectory, trustPins),
                BridgeClient.Start);
        }
        catch (RuntimeVerificationException exception)
        {
            if (_closing) return;
            _diagnosticContext = _diagnosticContext with { RuntimeVerificationStage = exception.Stage };
            SetFailure(
                Of("TeamForge Runtime is damaged."),
                "runtime_integrity_failed",
                exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or BridgeException or System.Security.Cryptography.CryptographicException)
        {
            if (_closing) return;
            SetFailure(
                Of("TeamForge's private runtime is missing, damaged, or incompatible. Reinstall this TeamForge Launcher package."),
                "runtime_integrity_failed",
                exception.Message);
        }
    }

    private async Task InitializeRuntimeAsync(
        Func<Task<VerifiedRuntimeLayout>> verifyRuntime,
        Func<VerifiedRuntimeLayout, BridgeClient> startBridge)
    {
        // Both delegates are private lifecycle seams. Production always supplies
        // the pinned verifier and BridgeClient.Start, never caller-provided code.
        if (_closing) return;
        var runtime = await verifyRuntime();
        if (_closing) return;
        try
        {
            _bridge = startBridge(runtime);
        }
        catch (Win32Exception exception)
        {
            // A verified executable can still be moved or refused by Windows.
            // The OS message may contain the user's full extraction path.
            if (!_closing)
                SetFailure(Of("Windows could not start the bundled TeamForge Runtime."), "runtime_start_failed",
                    $"Bundled Runtime process start failed (Windows error {exception.NativeErrorCode}).");
            return;
        }
        _bridge.EventReceived += Bridge_EventReceived;
        _bridge.DiagnosticReceived += Bridge_DiagnosticReceived;
        JsonElement health;
        try
        {
            health = await _bridge.SendRequestAsync("health");
        }
        catch (BridgeException) when (_closing)
        {
            // Dispose settles a pending health request with runtime_shutdown.
            return;
        }
        if (_closing) return;
        if (!RuntimeHealthContract.IsReady(health, "0.5.1"))
        {
            SetFailure(Of("TeamForge's bundled runtime did not report ready."), "runtime_protocol_error",
                "The bundled Guest bridge health reply did not match the Launcher contract.");
            return;
        }
        var runtimeVersion = health.GetProperty("productVersion").GetString()!;
        _diagnosticContext = _diagnosticContext with
        {
            PackagedRuntimeVersion = runtimeVersion,
            RuntimeManifestIdentity = RuntimePins.ManifestSha256,
            Operation = "ready",
            StableErrorCode = "none",
            DetailedErrorMessage = string.Empty,
            TransferState = "idle",
        };
        _runtimeReady = true;
        ReceiveProgress.IsIndeterminate = false;
        StatusText.Text = Of("Ready. Paste the invite from your host.");
        AppendDiagnostic("runtime_verification_passed");
        UpdateButtons();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingAfterCleanup)
        {
            return;
        }

        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        RetireTrustDialog();
        SetProjectUpdateReview(null);
        RetirePreview();
        _receiveInspection?.Cancel();
        var unityOperation = _unityOperation;
        unityOperation?.Cancel();
        _runtimeReady = false;
        ((UIElement)Content).IsEnabled = false;
        StatusText.Text = Of("Closing TeamForge…");
        ClearPendingAccessCode(clearUserInput: true);
        UpdateButtons();
        try
        {
            if (_bridge is not null)
            {
                _bridge.EventReceived -= Bridge_EventReceived;
                _bridge.DiagnosticReceived -= Bridge_DiagnosticReceived;
                await _bridge.DisposeAsync();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            AppendDiagnostic($"runtime_shutdown_warning: {exception.Message}");
        }
        finally
        {
            if (unityOperation is not null) await unityOperation.Completion.Task;
            _bridge = null;
            _closingAfterCleanup = true;
            // With no bridge, cleanup finishes inside the first Closing event.
            // Let that cancelled event unwind before issuing the final Close.
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void Invite_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        // Users may naturally Ctrl+V a sensitive clipboard package into this
        // ordinary plaintext invite box. Retire it immediately instead of
        // allowing Preview/Bridge diagnostics to receive a reusable credential.
        if (InviteTextBox.Text.Contains(GuestShareEnvelope.Format, StringComparison.Ordinal))
        {
            InviteTextBox.Clear();
            StatusText.Text = Of("Sensitive share detected. Use 'Paste invite + code…' instead of the invite text box.");
            return;
        }

        // An access code for one signed invite must never be reused after the invite changes.
        ClearPendingAccessCode(clearUserInput: true);
        InvalidateReadyProject();
        ResetInputFeedback();
        ClearFailure();
        UpdateButtons();
    }

    private void ResetInputFeedback()
    {
        // The previous invite or folder no longer owns the visible result.
        // Startup, shutdown and an active receive have their own feedback.
        if (!_runtimeReady || _closing || _receiving) return;
        ReceiveProgress.Value = 0;
        ReceiveProgress.IsIndeterminate = false;
        StatusText.Text = string.IsNullOrWhiteSpace(InviteTextBox.Text)
            ? Of("Ready. Paste the invite from your host.")
            : Of("Invite not yet verified. Preview it or receive the project.");
    }

    private void RememberCodeForRetries_Unchecked(object sender, RoutedEventArgs e)
    {
        // The checkbox doubles as an explicit forget action, even before Receive.
        ClearPendingAccessCode(clearUserInput: true);
    }

    private void OpenInvite_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery) return;
        var context = _unityProjectContext;
        var dialog = new OpenFileDialog
        {
            Title = Of("Open TeamForge invite"),
            Filter = Of("TeamForge invite (*.json;*.teamforge)|*.json;*.teamforge|All files (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext))
        {
            return;
        }

        OpenInviteFile(dialog.FileName);
    }

    internal void OpenInviteFile(string fileName)
    {
        if (!CanMutateRecovery) return;

        try
        {
            var fullPath = Path.GetFullPath(fileName);
            PathSafety.RequireRegularFile(fullPath, 64 * 1024);
            var text = File.ReadAllText(fullPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
            // Keep the previous invite and preview. Putting a sensitive share
            // in the textbox would fire Invite_Changed and discard both.
            if (text.Contains(GuestShareEnvelope.Format, StringComparison.Ordinal))
            {
                StatusText.Text = Of("Sensitive share detected. For a trusted share, use 'Paste invite + code…' instead.");
                return;
            }

            InviteTextBox.Text = text;
            StatusText.Text = Of("Invite loaded. Preview it before receiving the project.");
        }
        catch (DecoderFallbackException)
        {
            ShowFailure(Of("That invite file could not be read as text. Save it as UTF-8 or ask the Host for a new invite."),
                "invite_file_invalid", "Invite file text encoding was not readable.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure(Of("That invite file could not be opened safely."), "invite_file_invalid", exception.Message);
        }
    }

    private void ImportGuestShare_Click(object sender, RoutedEventArgs e) =>
        ImportGuestShare(Clipboard.GetText, () => MessageBox.Show(this,
            Of("This optional share includes a REUSABLE server access code in plaintext, not a single-use/expiring capability. Only import it if you trust the Host and the private channel used to receive it. The signed Project invite will still be verified independently. Continue?"),
            Of("Import sensitive TeamForge share?"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);

    internal void ImportGuestShare(Func<string> readClipboard, Func<bool> confirmImport)
    {
        if (_closing || _receiving || _unityOperation is not null || _readyProject is not null)
            return;

        GuestShareEnvelope package;
        try
        {
            // Only this deliberate action reads the secret-bearing clipboard.
            // Do not display, log, or pass the envelope to the Runtime bridge.
            package = GuestShareEnvelope.Parse(readClipboard());
        }
        catch (ExternalException)
        {
            // Clipboard access failed; we never saw an invite to reject.
            StatusText.Text = Of("Windows could not read the clipboard. Try ‘Paste invite + code…’ again.");
            AppendDiagnostic("shared_invite_clipboard_read_failed");
            return;
        }
        catch (InvalidDataException)
        {
            ShowFailure(Of("No valid TeamForge shared invite package was found on the clipboard."),
                "shared_invite_invalid", "Clipboard share rejected. Ask the Host for a new share.");
            return;
        }

        if (confirmImport()) ApplyGuestShare(package);
    }

    // Also exercised by the WPF UI regression without reading the real clipboard.
    private void ApplyGuestShare(GuestShareEnvelope package)
    {
        ClearPendingAccessCode(clearUserInput: true);
        // Invite_Changed may fire here and intentionally clears any old code.
        InviteTextBox.Text = package.SignedInvite;
        // Mask BEFORE setting the new secret so an already-revealed control
        // never briefly publishes the imported code into its cleartext view.
        AccessCodeBox.Hide();
        AccessCodeBox.Password = package.AccessCode;
        PreviewBorder.Visibility = Visibility.Collapsed;
        StatusText.Text = Of("Shared invite loaded. Review its verified Publisher before receiving.");
        ClearFailure();
        UpdateButtons();
    }

    private async void Preview_Click(object sender, RoutedEventArgs e) => await PreviewAsync();

    private async Task PreviewAsync()
    {
        if (_closing || _bridge is null || _receiving || _unityOperation is not null || _previewOperation is not null)
        {
            return;
        }

        var operation = new PreviewOperation(InviteTextBox.Text, DestinationTextBox.Text, _unityProjectContext);
        _previewOperation = operation;
        PreviewBorder.Visibility = Visibility.Collapsed;
        UpdateButtons();
        try
        {
            _diagnosticContext = _diagnosticContext with { Operation = "invite_inspection", TransferState = "inspecting" };
            var result = await InspectInviteAsync(operation.Token);
            if (!IsCurrentPreview(operation)) return;
            RequireRealtimeSession(result);
            await CaptureInspectionStateAsync(result, () => IsCurrentPreview(operation), operation.Token);
            if (!IsCurrentPreview(operation)) return;
            _verifiedServerHost = ReadString(result, "serverHost");
            PreviewSummaryText.Text = FormatInvitePreview(result);
            PreviewBorder.Visibility = Visibility.Visible;
            StatusText.Text = Of("Invite verified. Review the publisher when TeamForge asks, then receive the project.");
            ClearFailure();
            AppendDiagnostic("invite_preview_verified");
        }
        catch (OperationCanceledException) when (!IsCurrentPreview(operation)) { }
        catch (BridgeException exception)
        {
            if (IsCurrentPreview(operation)) ShowBridgeFailure(exception);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (IsCurrentPreview(operation))
                ShowFailure(Of("This invite could not be verified safely."), "invite_invalid", exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_previewOperation, operation))
            {
                _previewOperation = null;
                if (!_closing) UpdateButtons();
            }
            operation.Dispose();
        }
    }

    private bool IsCurrentPreview(PreviewOperation operation) =>
        !_closing && !_receiving && _unityOperation is null &&
        ReferenceEquals(_previewOperation, operation) &&
        ReferenceEquals(_unityProjectContext, operation.ProjectContext) &&
        !operation.Token.IsCancellationRequested &&
        string.Equals(InviteTextBox.Text, operation.Invite, StringComparison.Ordinal) &&
        string.Equals(DestinationTextBox.Text, operation.ManagedRoot, StringComparison.Ordinal);

    private void RetirePreview()
    {
        var operation = _previewOperation;
        _previewOperation = null;
        operation?.Cancel();
        PreviewBorder.Visibility = Visibility.Collapsed;
    }

    private sealed class PreviewOperation(string invite, string managedRoot, object projectContext) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        public string Invite { get; } = invite;
        public string ManagedRoot { get; } = managedRoot;
        public object ProjectContext { get; } = projectContext;
        public CancellationToken Token => _cancellation.Token;
        public void Cancel() => _cancellation.Cancel();
        public void Dispose() => _cancellation.Dispose();
    }

    private async Task<JsonElement> InspectInviteAsync(CancellationToken cancellationToken, bool finishStartedFrameOnCancellation = false)
    {
        var bridge = _bridge ?? throw new InvalidOperationException("The verified runtime is not ready.");
        var invite = RequireInviteText();
        var managedRoot = RequireManagedRoot();
        return await bridge.SendRequestAsync("inspect", new Dictionary<string, object?>
        {
            ["invite"] = invite,
            ["managedRoot"] = managedRoot,
            ["stateRoot"] = _userPaths.StateDirectory,
        }, cancellationToken, finishStartedFrameOnCancellation);
    }

    private async Task CaptureInspectionStateAsync(JsonElement result, Func<bool>? isCurrent = null, CancellationToken cancellationToken = default)
    {
        if (isCurrent is not null && !isCurrent()) return;
        var managedRoot = ReadString(result, "managedRoot") ?? RequireManagedRoot();
        var projectIdentity = ReadString(result, "projectIdentity") ?? ReadString(result, "projectUuid") ?? "unknown";
        var activePath = ReadString(result, "activePath") ?? string.Empty;
        var activeUnityVersion = ReadString(result, "activeUnityVersion") ?? string.Empty;
        var previousAvailable = ReadBoolean(result, "previousVerifiedActiveAvailable");
        VerifiedExistingProject? existing = null;
        if (previousAvailable && !string.IsNullOrWhiteSpace(activePath) && !string.IsNullOrWhiteSpace(activeUnityVersion))
            existing = await _validateInspectionExisting(managedRoot, result, cancellationToken);
        if (isCurrent is not null && !isCurrent()) return;
        var projectUuid = ReadString(result, "projectUuid") ?? string.Empty;
        var localAssessment = UnityPathBudgetPolicy.Assess(managedRoot, projectUuid);

        // Validation above can outlive the input or receive lifetime. Publish
        // the completed local snapshot only after its owner is still current.
        _existingVerifiedProject = existing;
        ShowEarlierProjects(existing?.ActivePath);
        _diagnosticContext = _diagnosticContext with
        {
            Operation = "invite_inspection",
            StableErrorCode = "none",
            DetailedErrorMessage = string.Empty,
            ProjectIdentity = projectIdentity,
            ManagedRoot = managedRoot,
            Endpoint = ReadString(result, "endpoint") ?? string.Empty,
            BaselineRevision = ReadInt64(result, "baselineRevision"),
            ActiveRevision = ReadInt64(result, "activeRevision"),
            ActivePath = activePath,
            UnityVersion = string.IsNullOrWhiteSpace(activeUnityVersion) ? _diagnosticContext.UnityVersion : activeUnityVersion,
            ProcessOwnershipState = "not_applicable_guest",
            CoordinatorSeedHealthIdentity = "not_connected",
            TransferState = "inspected",
            PreviousVerifiedActiveAvailable = previousAvailable,
        };

        if (ReadBoolean(result, "pathLengthHighRisk") || localAssessment.HighRisk)
        {
            _diagnosticContext = _diagnosticContext with
            {
                StableErrorCode = "none",
                DetailedErrorMessage = $"Estimated generated Unity path length: {Math.Max(ReadInt64(result, "estimatedGeneratedPathLength"), localAssessment.EstimatedGeneratedPathLength)}",
            };
            AppendDiagnostic("path_budget_risk_detected: automatic Unity path optimization will be selected after verification");
        }
    }

    private static Task<VerifiedExistingProject> ValidateInspectionExistingAsync(
        string managedRoot, JsonElement result, CancellationToken cancellationToken) =>
        UnityLaunchPolicy.ValidateExistingActiveAsync(
            managedRoot,
            ReadString(result, "activePath") ?? string.Empty,
            ReadString(result, "activeUnityVersion") ?? string.Empty,
            ReadString(result, "projectUuid") ?? string.Empty,
            ReadInt64(result, "activeRevision"),
            ReadString(result, "activeManifestHash") ?? string.Empty,
            cancellationToken);

    private async void Receive_Click(object sender, RoutedEventArgs e) => await ReceiveAsync();

    private Task ReceiveAsync() => ReceiveWithMatchingCopyAsync(null);

    private async void ReceiveUsingCopy_Click(object sender, RoutedEventArgs e)
        => await ChooseMatchingCopyAndReceiveAsync(ChooseMatchingCopyFolder);

    private string? ChooseMatchingCopyFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Of("Choose a separate, existing copy of this Project"),
            AddToRecent = false,
            Multiselect = false,
        };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private async Task ChooseMatchingCopyAndReceiveAsync(Func<string?> chooseFolder)
    {
        if (!CanMutateRecovery || !ReceiveUsingCopyButton.IsEnabled) return;
        var context = _unityProjectContext;
        var invite = InviteTextBox.Text;
        var destination = DestinationTextBox.Text;
        var epoch = _receiveEpoch;
        bool Current() => CanMutateRecovery && ReceiveUsingCopyButton.IsEnabled &&
            epoch == _receiveEpoch && ReferenceEquals(context, _unityProjectContext) &&
            string.Equals(invite, InviteTextBox.Text, StringComparison.Ordinal) &&
            string.Equals(destination, DestinationTextBox.Text, StringComparison.Ordinal);
        string? selected;
        try
        {
            selected = chooseFolder();
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        {
            if (Current())
                ShowFailure(Of("The folder picker could not open. Try again, or receive without using a copy."),
                    "matching_copy_picker_unavailable", "The Windows folder picker did not return a selection.");
            return;
        }
        if (string.IsNullOrWhiteSpace(selected) || !Current()) return;
        await ReceiveWithMatchingCopyAsync(selected);
    }

    private async Task ReceiveWithMatchingCopyAsync(string? selectedMatchingCopy)
    {
        if (_closing || _unityOperation is not null || _bridge is null || _receiving)
        {
            return;
        }

        var submittedAccessCode = string.IsNullOrWhiteSpace(AccessCodeBox.Password)
            ? null
            : AccessCodeBox.Password;
        if (RememberCodeForRetriesCheckBox.IsChecked != true)
        {
            AccessCodeBox.Clear();
        }
        ClearFailure();
        using var inspection = new CancellationTokenSource();
        _receiveInspection = inspection;
        SetReceiving(true);
        var epoch = _receiveEpoch;
        InvalidateReadyProject();
        _pendingAccessCode = submittedAccessCode;
        submittedAccessCode = null;
        try
        {
            var invite = RequireInviteText();
            var managedRoot = RequireManagedRoot();
            var preview = await InspectInviteAsync(inspection.Token, finishStartedFrameOnCancellation: true);
            if (!IsCurrentReceive(epoch)) return;
            RequireRealtimeSession(preview);
            await CaptureInspectionStateAsync(preview, () => IsCurrentReceive(epoch), inspection.Token);
            if (!IsCurrentReceive(epoch)) return;
            _verifiedServerHost = ReadString(preview, "serverHost");
            PreviewSummaryText.Text = FormatInvitePreview(preview);
            PreviewBorder.Visibility = Visibility.Visible;

            // The runtime must first check that our state directory is
            // outside the selected copy; never write preferences for this opt-in.
            if (selectedMatchingCopy is null) RememberProjectsRootForNextRun(managedRoot);
            var values = new Dictionary<string, object?>
            {
                ["invite"] = invite,
                ["managedRoot"] = managedRoot,
                ["stateRoot"] = _userPaths.StateDirectory,
                ["reviewProjectUpdate"] = true,
            };
            if (_pendingAccessCode is not null)
            {
                values["authenticationToken"] = _pendingAccessCode;
            }

            if (selectedMatchingCopy is not null)
            {
                values["selectedMatchingCopy"] = selectedMatchingCopy;
            }

            _receiveInspection = null;
            var receiveTask = _bridge.SendRequestAsync("start", values);
            values.Remove("authenticationToken");
            values.Remove("selectedMatchingCopy");
            StatusText.Text = selectedMatchingCopy is null
                ? Of("Receiving the approved project…")
                : Of("Checking the selected copy and receiving the approved project…");
            _diagnosticContext = _diagnosticContext with { Operation = "project_receive", TransferState = "receiving" };
            UpdateButtons();
            var result = await receiveTask;
            await CompleteReceiveAsync(managedRoot, result, epoch);
        }
        catch (OperationCanceledException) when (inspection.IsCancellationRequested) { }
        catch (BridgeException exception)
        {
            if (!IsCurrentReceive(epoch)) return;
            try
            {
                if (_invalidTrustChallenge)
                {
                    if (exception.Code == "guest_cancelled")
                        FinishInvalidTrustReceive("trust_receive_cancelled", Of("Receive cancelled after invalid publisher trust. Verify project state before retrying."));
                    else if (exception.Code == "guest_activation_failed")
                        FinishInvalidTrustReceive("trust_receive_activation_failed", Of("Project activation failed after invalid publisher trust. Verify project state before retrying."));
                    else
                        FinishInvalidTrustReceive("trust_receive_terminal_error", Of("Receive ended with an error after invalid publisher trust. Verify project state before retrying."));
                    return;
                }
                var wasCancelling = _cancellingReceive;
                SetReceiving(false);
                // Cancellation already retired the transient secret; never
                // present untrusted runtime details without its redaction key.
                if (wasCancelling && exception.Code == "guest_cancelled")
                {
                    ClearFailure();
                    _diagnosticContext = _diagnosticContext with
                    {
                        TransferState = "cancelled",
                        StableErrorCode = "none",
                        DetailedErrorMessage = string.Empty,
                    };
                    StatusText.Text = Of("Receive cancelled. Verified progress is preserved for next time.");
                }
                else if (wasCancelling)
                    ShowFailure(Of("Receive stopped during cancellation. Verify project state before retrying."),
                        "receive_interrupted", "The runtime receive ended while cancellation was pending.");
                else ShowBridgeFailure(exception);
            }
            finally
            {
                ClearPendingAccessCode();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (!IsCurrentReceive(epoch)) return;
            try
            {
                if (_invalidTrustChallenge)
                {
                    FinishInvalidTrustReceive("trust_receive_terminal_error",
                        Of("Receive ended with an error after invalid publisher trust. Verify project state before retrying."));
                    return;
                }
                var wasCancelling = _cancellingReceive;
                SetReceiving(false);
                if (wasCancelling)
                    ShowFailure(Of("Receive stopped during cancellation. Verify project state before retrying."),
                        "receive_interrupted", "The local receive ended while cancellation was pending.");
                else ShowFailure(Of("TeamForge stopped before activating the project."), "guest_activation_failed", exception.Message);
            }
            finally
            {
                ClearPendingAccessCode();
            }
        }
        finally
        {
            // A retired inspector may finish after another receive has started.
            if (ReferenceEquals(_receiveInspection, inspection)) _receiveInspection = null;
        }
    }

    private async Task CompleteReceiveAsync(string managedRoot, JsonElement result, long epoch)
    {
        if (!IsCurrentReceive(epoch)) return;
        if (_invalidTrustChallenge)
        {
            FinishInvalidTrustReceive("trust_receive_unexpected_completion",
                Of("Runtime reported completion after invalid publisher trust. No automatic opening. Verify project state."));
            return;
        }
        var project = await _unityLaunchOperations.ValidateActive(managedRoot, _userPaths.StateDirectory, result, CancellationToken.None);
        if (!IsCurrentReceive(epoch)) return;
        if (_invalidTrustChallenge)
        {
            FinishInvalidTrustReceive("trust_receive_unexpected_completion",
                Of("Runtime reported completion after invalid publisher trust. No automatic opening. Verify project state."));
            return;
        }
        _readyResult = result.Clone();
        _readyProject = project;
        _diagnosticContext = _diagnosticContext with
        {
            Operation = "active_verified",
            StableErrorCode = "none",
            DetailedErrorMessage = string.Empty,
            UnityVersion = project.UnityVersion,
            ActivePath = project.ActivePath,
            BaselineRevision = ReadInt64(result, "baselineRevision"),
            ActiveRevision = ReadInt64(result, "baselineRevision"),
            TransferState = "complete",
            PreviousVerifiedActiveAvailable = true,
        };
        ReadySummaryText.Text = T($"Revision {project.BaselineRevision} requires Unity {project.UnityVersion}.", $"{project.BaselineRevision}번 버전 · Unity {project.UnityVersion} 필요");
        ReadyFolderText.Text = project.ActivePath;
        ShowEarlierProjects(project.ActivePath);
        SetChosenUnityEditor(null);
        ReadyBorder.Visibility = Visibility.Visible;
        ClearFailure();
        var openAutomatically = !_cancellingReceive;
        StatusText.Text = openAutomatically ? Of("Project received and verified. Opening the exact Unity version…")
            : Of("Project received and verified. Automatic Unity opening was cancelled; you can open it when ready.");
        AppendDiagnostic($"guest_active_verified: unity={project.UnityVersion}");
        SetReceiving(false);
        if (openAutomatically) await TryOpenUnityAsync();
    }

    private async void Pause_Click(object sender, RoutedEventArgs e) => await SendReceiveControlAsync(false);

    private async void Cancel_Click(object sender, RoutedEventArgs e) => await SendReceiveControlAsync(true);

    private bool IsCurrentReceive(long epoch) => !_closing && _receiving && _receiveEpoch == epoch;

    // Until inspection finishes there is no runtime receive to pause.
    private bool PauseControlPending => _receiveInspection is not null || _pauseCommandPending || _awaitingReceiveControlPhase is not null;

    // Retire only a transition the runtime has not already confirmed by event.
    private bool RetireUnconfirmedControlPhase(string phase)
    {
        if (_awaitingReceiveControlPhase != phase) return false;
        _awaitingReceiveControlPhase = null;
        _diagnosticContext = _diagnosticContext with { TransferState = _paused ? "paused" : "receiving" };
        return true;
    }

    private async Task SendReceiveControlAsync(bool cancel)
    {
        if (_closing || _bridge is null || !_receiving ||
            (cancel ? _cancelCommandPending : PauseControlPending || _cancellingReceive)) return;
        if (cancel && _receiveInspection is { } inspection)
        {
            // Inspection only reads local state. Retire its UI/request ownership
            // even if the child or a local filesystem read has yet to finish.
            ClearPendingAccessCode();
            _diagnosticContext = _diagnosticContext with { TransferState = "cancelled" };
            SetReceiving(false);
            StatusText.Text = Of("Receive cancelled before transfer started. Verified progress is preserved.");
            inspection.Cancel();
            return;
        }
        var epoch = _receiveEpoch;
        var command = cancel ? "cancel" : _paused ? "resume" : "pause";
        var expectedPhase = command == "pause" ? "paused" : "resumed";
        if (cancel)
        {
            _cancelCommandPending = true;
            _cancellingReceive = true;
            _awaitingReceiveControlPhase = null;
            RetireTrustDialog();
            SetProjectUpdateReview(null);
            ClearPendingAccessCode();
            _diagnosticContext = _diagnosticContext with { TransferState = "cancelling" };
            StatusText.Text = _invalidTrustChallenge
                ? Of("Invalid publisher trust. Requesting cancellation; receive has not stopped yet.")
                : Of("Cancelling receive. Verified progress will be preserved…");
        }
        else
        {
            _pauseCommandPending = true;
            _awaitingReceiveControlPhase = expectedPhase;
            var pausing = command == "pause";
            _diagnosticContext = _diagnosticContext with { TransferState = pausing ? "pausing" : "resuming" };
            StatusText.Text = pausing ? Of("Pausing receive. Waiting for verified progress to settle…") : Of("Resuming receive…");
        }
        UpdateButtons();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var acknowledgement = await _bridge.SendRequestAsync(command, cancellationToken: timeout.Token);
            if (!IsCurrentReceive(epoch) || (!cancel && _cancellingReceive)) return;
            if (cancel && _invalidTrustChallenge)
            {
                var acceptedTrustCancel = acknowledgement.ValueKind == JsonValueKind.Object &&
                    acknowledgement.TryGetProperty("accepted", out var trustAccepted) &&
                    trustAccepted.ValueKind == JsonValueKind.True;
                ReportInvalidTrustControl(acceptedTrustCancel ? "trust_cancel_acknowledged" : "trust_cancel_unconfirmed",
                    acceptedTrustCancel ? Of("Invalid publisher trust. Cancellation acknowledged; waiting for receive to end.")
                        : Of("Invalid publisher trust. Cancellation not confirmed; verify project state."));
                return;
            }
            if (cancel && acknowledgement.ValueKind == JsonValueKind.Object &&
                acknowledgement.TryGetProperty("accepted", out var accepted) &&
                accepted.ValueKind == JsonValueKind.False)
            {
                // The verified Active commit has already started. An explicit
                // refused cancellation is NOT a successful cancellation. It
                // must not suppress the resulting verified Project handoff.
                _cancellingReceive = false;
                _diagnosticContext = _diagnosticContext with { TransferState = "finalizing" };
                StatusText.Text = Of("Project activation is already committing. Cancellation was not accepted; completing the verified receive…");
                return;
            }
            if (cancel)
            {
                if (acknowledgement.ValueKind == JsonValueKind.Object &&
                    acknowledgement.TryGetProperty("accepted", out var cancelAccepted) &&
                    cancelAccepted.ValueKind == JsonValueKind.True)
                    StatusText.Text = Of("Cancellation acknowledged. Waiting for receive to stop…");
                else ShowFailure(Of("TeamForge could not confirm cancellation safely."),
                    "receive_control_failed", "The runtime did not confirm the cancellation request.");
            }
            // An ACK only accepts the request. Keep waiting until the runtime
            // emits the actual phase, unless it has already done so.
            else if ((acknowledgement.ValueKind != JsonValueKind.Object ||
                !acknowledgement.TryGetProperty("accepted", out var controlAccepted) ||
                controlAccepted.ValueKind != JsonValueKind.True) &&
                RetireUnconfirmedControlPhase(expectedPhase))
                ShowFailure(Of("TeamForge did not accept the pause/resume request."),
                    "receive_control_failed", "The runtime did not accept the receive control request.");
        }
        catch (BridgeException exception)
        {
            if (IsCurrentReceive(epoch) && (cancel || !_cancellingReceive && RetireUnconfirmedControlPhase(expectedPhase)))
            {
                // Cancel retired the working code before the child ACK. Never
                // echo an untrusted ACK code/message/detail after retirement.
                if (cancel && _invalidTrustChallenge)
                    ReportInvalidTrustControl("trust_cancel_failed", Of("Invalid publisher trust. Cancellation failed; verify project state."));
                else if (cancel) ShowFailure(Of("TeamForge could not confirm cancellation safely."),
                    "receive_control_failed", "The runtime rejected the cancellation request.");
                else ShowBridgeFailure(exception);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentReceive(epoch) && (cancel || !_cancellingReceive && RetireUnconfirmedControlPhase(expectedPhase)))
            {
                if (cancel && _invalidTrustChallenge)
                    ReportInvalidTrustControl("trust_cancel_timeout", Of("Invalid publisher trust. Cancellation timed out; verify project state."));
                else ShowFailure(cancel ? Of("TeamForge did not confirm cancellation yet.") : Of("TeamForge did not confirm the pause/resume command."),
                    "control_timeout", "The runtime control request timed out.");
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            if (IsCurrentReceive(epoch) && (cancel || !_cancellingReceive && RetireUnconfirmedControlPhase(expectedPhase)))
            {
                if (cancel && _invalidTrustChallenge)
                    ReportInvalidTrustControl("trust_cancel_failed", Of("Invalid publisher trust. Cancellation channel failed; verify project state."));
                else ShowFailure(Of("TeamForge could not confirm the receive control request."), "receive_control_failed",
                    cancel ? "The runtime control channel failed during cancellation." : exception.Message);
            }
        }
        finally
        {
            if (IsCurrentReceive(epoch))
            {
                if (cancel) _cancelCommandPending = false;
                else _pauseCommandPending = false;
                UpdateButtons();
            }
        }
    }

    private void RememberProjectsRootForNextRun(string managedRoot)
    {
        try
        {
            _stateStore.Save(_stateStore.Load() with { LastProjectsRoot = managedRoot, LastUnityEditorPath = null });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // This file stores only preferences. The runtime still independently
            // validates and writes its required receive state in the state directory.
            AppendDiagnostic("projects_root_preference_not_saved: The selected folder may not be remembered next time.");
        }
    }

    private void ChooseDestination_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery) return;
        var context = _unityProjectContext;
        var dialog = new OpenFolderDialog
        {
            Title = Of("Choose a TeamForge projects folder"),
            Multiselect = false,
            InitialDirectory = Directory.Exists(DestinationTextBox.Text) ? DestinationTextBox.Text : _userPaths.DefaultProjectsRoot,
        };
        if (dialog.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext))
        {
            return;
        }

        try
        {
            DestinationTextBox.Text = DestinationPolicy.ValidateManagedRoot(dialog.FolderName, AppContext.BaseDirectory);
            _diagnosticContext = _diagnosticContext with
            {
                ManagedRoot = DestinationTextBox.Text,
                Operation = "destination_selected",
                StableErrorCode = "none",
                DetailedErrorMessage = string.Empty,
            };
            RememberProjectsRootForNextRun(DestinationTextBox.Text);
            InvalidateReadyProject();
            ResetInputFeedback();
            ClearFailure();
            UpdateButtons();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure(Of("Choose a regular local folder for TeamForge projects."), "destination_invalid", exception.Message);
        }
    }

    private void RetryRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (CanMutateRecovery && _runtimeReady)
        {
            Receive_Click(sender, e);
        }
    }

    private void PasteNewInviteRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery) return;
        InvalidateReadyProject();
        _existingVerifiedProject = null;
        InviteTextBox.Clear();
        InviteTextBox.Focus();
        StatusText.Text = Of("Paste the new signed Collaboration Invite from your Host.");
        ClearFailure();
    }

    private void EnterAccessCodeRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery) return;
        AdvancedExpander.IsExpanded = true;
        AccessCodeBox.Clear();
        AccessCodeBox.Focus();
        StatusText.Text = Of("Enter the access code again, then retry. It will remain only in memory.");
    }

    private void UseLatestProjectRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (CanMutateRecovery && _runtimeReady)
        {
            Receive_Click(sender, e);
        }
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e) =>
        CopyDiagnostics(Clipboard.SetText);

    // Keep the clipboard boundary independently testable without touching the
    // user's actual clipboard or retrying a write on the Dispatcher thread.
    private void CopyDiagnostics(Action<string> writeClipboard)
    {
        var bundle = _diagnosticHistory.BuildCopyBundle(
            _diagnosticContext,
            _pendingAccessCode,
            AccessCodeBox.Password);
        try
        {
            writeClipboard(bundle);
        }
        catch (ExternalException)
        {
            StatusText.Text = Of("Could not copy diagnostics. Retry or save a support bundle instead.");
            AppendDiagnostic("diagnostics_clipboard_write_failed");
            return;
        }
        StatusText.Text = Of("Diagnostics copied. Access codes and credentials were redacted.");
    }

    private void Bridge_EventReceived(object? sender, BridgeEventArgs e)
    {
        var epoch = Interlocked.Read(ref _receiveEpoch);
        Dispatcher.BeginInvoke(async () =>
        {
            // Completed/retired receive events never reenter the idle or replacement UI.
            if (_receiving && epoch == _receiveEpoch && ReferenceEquals(sender, _bridge))
                await HandleBridgeEventAsync(e);
        });
    }

    private void Bridge_DiagnosticReceived(object? sender, string e)
    {
        Dispatcher.BeginInvoke(() => AppendDiagnostic("runtime_stderr: internal runtime reported a diagnostic"));
    }

    private async Task HandleBridgeEventAsync(BridgeEventArgs e)
    {
        // Real socket callbacks are scoped to an active receive in Bridge_EventReceived;
        // keep this presenter independently callable for existing deterministic UI tests.
        if (_closing) return;
        var name = e.EventName.Replace('-', '_').ToLowerInvariant();
        if (_cancellingReceive)
        {
            // The secret is already retired during cancel. A late diagnostic
            // may contain that secret and cannot be safely copied or displayed.
            if (name == "diagnostic") AppendDiagnostic("guest_diagnostic_during_cancel");
            return;
        }
        switch (name)
        {
            case "progress":
                if (_paused) return;
                UpdateProgress(e.Message);
                break;
            case "state":
                var stateName = DiagnosticHistory.Redact(
                    ReadString(e.Message, "state") ?? "receiving", _pendingAccessCode, AccessCodeBox.Password);
                if (_awaitingReceiveControlPhase is null)
                {
                    StatusText.Text = DiagnosticHistory.Redact(
                        ReadString(e.Message, "message") ?? Of(stateName), _pendingAccessCode, AccessCodeBox.Password);
                    _diagnosticContext = _diagnosticContext with { Operation = stateName, TransferState = stateName };
                }
                AppendDiagnostic($"guest_state: {stateName}");
                break;
            case "trust":
                await HandleTrustAsync(e.Message);
                break;
            case "project_update_review":
                await HandleProjectUpdateReviewAsync(e.Message);
                break;
            case "paused":
            case "resumed":
                if (_awaitingReceiveControlPhase is not null && _awaitingReceiveControlPhase != name) break;
                _awaitingReceiveControlPhase = null;
                _paused = name == "paused";
                if (_paused) SetProjectUpdateReview(null);
                _diagnosticContext = _diagnosticContext with { TransferState = _paused ? "paused" : "receiving" };
                PauseButton.Content = _paused ? Of("Resume") : Of("Pause");
                StatusText.Text = _paused ? Of("Receiving paused. Verified progress is preserved.") : Of("Receiving resumed.");
                UpdateButtons();
                break;
            case "diagnostic":
                var diagnosticCode = ReadString(e.Message, "code") ?? "guest_diagnostic";
                AppendDiagnostic($"{diagnosticCode}: {ReadString(e.Message, "message") ?? string.Empty}");
                break;
        }
    }

    private async Task HandleTrustAsync(JsonElement message)
    {
        if (_bridge is null || !_receiving || _cancellingReceive ||
            _trustDialogEpoch == _receiveEpoch)
            return;

        var epoch = _receiveEpoch;
        var bridge = _bridge;
        _trustDialogEpoch = epoch;
        try
        {
            var presentation = TrustPresentation.FromBridgeEvent(message);
            var verifiedHost = string.IsNullOrWhiteSpace(_verifiedServerHost)
                ? null : DisplayBounded(_verifiedServerHost, 256);
            var approved = _confirmTrustForTests is not null
                ? _confirmTrustForTests(presentation)
                : ConfirmTrust(presentation, verifiedHost);
            // Closing a retired modal unwinds its dispatcher frame asynchronously.
            // Never authorize its challenge on a replacement receive or bridge.
            if (!IsCurrentReceive(epoch) || _cancellingReceive || !ReferenceEquals(bridge, _bridge))
                return;
            await bridge.SendRequestAsync("trust", new Dictionary<string, object?>
            {
                ["challengeId"] = presentation.ChallengeId,
                ["approved"] = approved,
            });
            if (IsCurrentReceive(epoch) && !_cancellingReceive)
                AppendDiagnostic(approved ? "publisher_trust_approved" : "publisher_trust_declined");
        }
        catch (BridgeException exception)
        {
            if (IsCurrentReceive(epoch) && !_cancellingReceive)
                ShowBridgeFailure(exception);
        }
        catch (InvalidDataException exception)
        {
            if (!IsCurrentReceive(epoch) || _cancellingReceive) return;
            _invalidTrustChallenge = true;
            ShowFailure(
                Of("TeamForge received an invalid publisher trust challenge. Cancellation is not yet confirmed."),
                "trust_challenge_invalid",
                exception.Message);
            await SendReceiveControlAsync(cancel: true);
        }
        finally
        {
            // Do not clear the new receive's trust-in-flight lease when an
            // old receive's ACK or modal dialog finally completes.
            if (_trustDialogEpoch == epoch) _trustDialogEpoch = null;
        }
    }

    private void ReportInvalidTrustControl(string code, string message)
    {
        // Keep the primary trust failure; secondary outcomes use only local
        // fixed messages because the working credential has been retired.
        StatusText.Text = message;
        AppendDiagnostic(code);
    }

    private void FinishInvalidTrustReceive(string code, string message)
    {
        SetReceiving(false);
        _diagnosticContext = _diagnosticContext with { TransferState = "trust_failed" };
        ReportInvalidTrustControl(code, message);
    }

    private bool ConfirmTrust(TrustPresentation presentation, string? verifiedHost)
    {
        var dialog = new TrustDialog(presentation, verifiedHost) { Owner = this };
        _trustDialog = dialog;
        try
        {
            return dialog.ShowDialog() == true;
        }
        finally
        {
            if (ReferenceEquals(_trustDialog, dialog)) _trustDialog = null;
        }
    }

    private void RetireTrustDialog()
    {
        var previous = _trustDialog;
        _trustDialog = null;
        previous?.Close();
    }

    private void UpdateProgress(JsonElement message)
    {
        var progress = ReceiveProgressPresentation.FromMessage(message);
        ReceiveProgress.IsIndeterminate = progress.IsIndeterminate;
        if (progress.Percent is not null) ReceiveProgress.Value = progress.Percent.Value;
        if (_awaitingReceiveControlPhase is null)
        {
            StatusText.Text = DiagnosticHistory.Redact(progress.StatusText, _pendingAccessCode, AccessCodeBox.Password);
            _diagnosticContext = _diagnosticContext with { Operation = "project_receive", TransferState = progress.TransferState };
        }
    }

    private string RequireInviteText()
    {
        var invite = InviteTextBox.Text.Trim();
        if (invite.Contains(GuestShareEnvelope.Format, StringComparison.Ordinal))
            throw new InvalidDataException("Sensitive share packages must be imported with the separate button.");

        if (invite.Length == 0 || Encoding.UTF8.GetByteCount(invite) > 64 * 1024)
        {
            throw new InvalidDataException("Paste one TeamForge invite no larger than 64 KiB.");
        }

        return invite;
    }

    private string RequireManagedRoot()
    {
        try
        {
            return DestinationPolicy.ValidateManagedRoot(DestinationTextBox.Text, AppContext.BaseDirectory);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // Local validation happens before the bridge sees the invite or starts a receive.
            throw new BridgeException("destination_invalid", "Choose a different TeamForge Projects folder.",
                "Choose a Projects folder.", exception.Message);
        }
    }

    private void SetReceiving(bool receiving)
    {
        if (receiving)
        {
            RetirePreview();
            StatusText.Text = Of("Checking the invite and destination folder…");
            _diagnosticContext = _diagnosticContext with { Operation = "invite_inspection", TransferState = "inspecting" };
        }
        Interlocked.Increment(ref _receiveEpoch);
        _receiving = receiving;
        if (!receiving) _receiveInspection = null;
        RetireTrustDialog();
        SetProjectUpdateReview(null);
        _paused = false;
        _pauseCommandPending = false;
        _awaitingReceiveControlPhase = null;
        _cancelCommandPending = false;
        _cancellingReceive = false;
        _invalidTrustChallenge = false;
        PauseButton.Content = Of("Pause");
        // A full download or file count is not a completed activation.
        ReceiveProgress.Value = !receiving && _readyProject is not null ? 100 : 0;
        ReceiveProgress.IsIndeterminate = receiving;

        UpdateButtons();
    }

    private HostPackageInstallDialog? _hostSetupDialog;
    internal Window? VisibleHostSetup => _hostSetupDialog is { IsVisible: true } dialog ? dialog : null;

    private void HostSetup_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery || _previewOperation is not null || _hostSetupDialog is not null) return;
        var pin = PackagedHostSetup.Pin;
        if (pin.Size <= 0 || !File.Exists(pin.InventoryPath))
        {
            MessageBox.Show(this, Of("Host setup requires the complete packaged TeamForge release. Keep its launcher and unity-package folders together."),
                Of("Set up a Host project"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new HostPackageInstallDialog(PackagedHostSetup.PackageRoot, pin) { Owner = this };
        _hostSetupDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { _hostSetupDialog = null; }
    }

    private bool CanMutateRecovery => !_closing && !_receiving && _unityOperation is null;

    private void UpdateButtons()
    {
        var interactive = !_closing && _unityOperation is null;
        var hasInput = !string.IsNullOrWhiteSpace(InviteTextBox.Text) && !string.IsNullOrWhiteSpace(DestinationTextBox.Text);
        HostSetupButton.IsEnabled = interactive && !_receiving && _previewOperation is null;
        PreviewButton.IsEnabled = interactive && _runtimeReady && !_receiving && _previewOperation is null && hasInput;
        ReceiveButton.IsEnabled = interactive && _runtimeReady && !_receiving && hasInput;
        ReceiveUsingCopyButton.IsEnabled = ReceiveButton.IsEnabled;
        PauseButton.IsEnabled = interactive && _runtimeReady && _receiving && !PauseControlPending && !_cancellingReceive;
        CancelButton.IsEnabled = interactive && _runtimeReady && _receiving && !_cancelCommandPending;
        InviteTextBox.IsEnabled = interactive && !_receiving;
        OpenInviteButton.IsEnabled = interactive && !_receiving;
        ImportGuestShareButton.IsEnabled = interactive && !_receiving && _readyProject is null;
        ChooseDestinationButton.IsEnabled = interactive && !_receiving;
        AccessCodeBox.IsEnabled = interactive && !_receiving && _readyProject is null;
        RememberCodeForRetriesCheckBox.IsEnabled = interactive && !_receiving;
        OpenUnityButton.IsEnabled = interactive && _readyProject is not null && !_receiving;
        OpenRememberedProjectButton.IsEnabled = interactive && _runtimeReady && !_receiving &&
            _previewOperation is null && !_savedWorkRecoveryRunning && LastOpenedProjectPanel.Visibility == Visibility.Visible;
        ChooseUnityButton.IsEnabled = interactive && (_readyProject is not null || _existingVerifiedProject is not null) && !_receiving;
        UpdateExistingRecoveryAction();
    }

    private void UpdateExistingRecoveryAction()
    {
        var project = _offerExistingRecovery ? _existingVerifiedProject : null;
        var available = project is not null;
        ExistingProjectSummaryText.Text = project is null ? string.Empty
            : T($"Offline copy · Revision {project.BaselineRevision}", $"전에 받은 것 · {project.BaselineRevision}번 버전") + $" · Unity {project.UnityVersion}{Environment.NewLine}{project.ActivePath}";
        ExistingProjectSummaryText.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        OpenExistingProjectButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        OpenExistingProjectButton.IsEnabled = available && !_closing && !_receiving && _unityOperation is null;
        ChooseUnityRecoveryButton.IsEnabled = CanMutateRecovery && (_readyProject is not null || _existingVerifiedProject is not null);
        RetryButton.IsEnabled = CanMutateRecovery && _runtimeReady;
        UseLatestProjectButton.IsEnabled = CanMutateRecovery && _runtimeReady;
        PasteNewInviteButton.IsEnabled = CanMutateRecovery;
        EnterAccessCodeButton.IsEnabled = CanMutateRecovery;
        ChooseShorterLocationButton.IsEnabled = CanMutateRecovery;
        UpdateSavedWorkRecoveryActions();
    }

    private void InvalidateReadyProject()
    {
        RetirePreview();
        _unityProjectContext = new object();
        _unityOperation?.Cancel();
        ClearPendingAccessCode();
        _readyProject = null;
        _existingVerifiedProject = null;
        _offerExistingRecovery = false;
        _readyResult = null;
        SetChosenUnityEditor(null);
        ReadySummaryText.Text = string.Empty;
        ReadyFolderText.Text = string.Empty;
        _verifiedServerHost = null;
        ReadyBorder.Visibility = Visibility.Collapsed;
        UpdateButtons();
    }

    private void ClearPendingAccessCode(bool clearUserInput = false)
    {
        _pendingAccessCode = null;
        if (clearUserInput || RememberCodeForRetriesCheckBox.IsChecked != true)
        {
            AccessCodeBox.Clear();
        }
    }

    private static string FormatInvitePreview(JsonElement result)
    {
        var project = ReadString(result, "projectId") ?? ReadString(result, "projectName") ?? "TeamForge project";
        var uuid = ReadString(result, "projectUuid") ?? Of("unknown");
        var revision = ReadNumberText(result, "baselineRevision") ?? Of("unknown");
        var publisher = ReadString(result, "publisherFingerprint") ?? ReadString(result, "publisherKeyId") ?? T("shown at trust confirmation", "받을 때 보여 드립니다");
        var serverHost = ReadString(result, "serverHost") ?? Of("unknown");
        if (publisher.Length > 20)
        {
            publisher = publisher[..20] + "…";
        }

        return T($"Project: {project}\nProject UUID: {uuid}\nApproved Baseline: revision {revision}\nHost: {DisplayBounded(serverHost, 256)}\nPublisher: {publisher}",
            $"Project: {project}\nProject UUID: {uuid}\nProject 버전: {revision}번\n호스트: {DisplayBounded(serverHost, 256)}\n보낸 사람의 지문: {publisher}");
    }

    private static void RequireRealtimeSession(JsonElement result)
    {
        if (!result.TryGetProperty("includesRealtimeSession", out var included) || included.ValueKind != JsonValueKind.True)
        {
            throw new BridgeException(
                "realtime_session_missing",
                "This is an older transfer-only invite and cannot complete one-click collaboration.",
                "Ask the host to create a new TeamForge Host Ready invite.",
                "inspect.includesRealtimeSession was not true");
        }
    }

    private void ShowBridgeFailure(BridgeException exception)
    {
        if (_closing) return;
        if (exception.Diagnostics is JsonElement diagnostics)
        {
            ApplyBridgeDiagnostics(diagnostics);
        }
        if (exception.Code == "access_code_incorrect" && _pendingAccessCode is null)
            ShowFailure(Of("This Host needs an access code."), "access_code_missing", exception.AdvancedDetail);
        // One that has no Korean gives way to the title, which has.
        else ShowFailure(OfRuntime(exception.UserMessage, string.Empty), exception.Code, exception.AdvancedDetail);
    }

    private void SetFailure(string userMessage, string code, string advancedDetail)
    {
        _runtimeReady = false;
        ReceiveProgress.IsIndeterminate = false;
        ShowFailure(userMessage, code, advancedDetail);
        UpdateButtons();
    }

    private void ShowFailure(string userMessage, string code, string advancedDetail)
    {
        // Runtime-controlled error codes, messages and details are all untrusted.
        var safeCode = DiagnosticHistory.Redact(code, _pendingAccessCode, AccessCodeBox.Password);
        var safeMessage = DiagnosticHistory.Redact(userMessage, _pendingAccessCode, AccessCodeBox.Password);
        _diagnosticContext = _diagnosticContext with
        {
            StableErrorCode = safeCode,
            DetailedErrorMessage = DiagnosticHistory.Redact(advancedDetail, _pendingAccessCode, AccessCodeBox.Password),
        };
        var presentation = RecoveryUx.Resolve(safeCode, _diagnosticContext);
        FailureTitleText.Text = presentation.Title;
        FailureMessageText.Text = presentation.Message;
        FailureCodeText.Text = T("Code", "코드") + $": {safeCode}";
        FailureBorder.Visibility = Visibility.Visible;
        SetRecoveryActionVisibility(presentation.Actions);
        // Folder recovery uses the stable code, even if an older Runtime reports a generic path-length message.
        StatusText.Text = presentation.Actions.Contains(RecoveryActionKind.ChooseProjectsFolder) || string.IsNullOrWhiteSpace(safeMessage)
            ? presentation.Title : Of(safeMessage);
        AppendDiagnostic($"{safeCode}: {advancedDetail}");
    }

    private void AppendDiagnostic(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var codeSeparator = line.IndexOf(':');
        var code = codeSeparator > 0 ? line[..codeSeparator] : "event";
        var safeLine = DiagnosticHistory.Redact(line, _pendingAccessCode, AccessCodeBox.Password);
        _diagnosticHistory.Add(_diagnosticContext.Operation, code, safeLine, _pendingAccessCode, AccessCodeBox.Password);
        var combined = string.IsNullOrEmpty(DiagnosticsTextBox.Text)
            ? safeLine
            : DiagnosticsTextBox.Text + Environment.NewLine + safeLine;
        if (combined.Length > 64 * 1024)
        {
            combined = combined[^ (64 * 1024)..];
        }

        DiagnosticsTextBox.Text = combined;
        DiagnosticsTextBox.ScrollToEnd();
    }

    private string? ReadSafeBridgeDiagnostic(JsonElement diagnostics, string name)
    {
        var value = ReadString(diagnostics, name);
        return value is null ? null : DiagnosticHistory.Redact(value, _pendingAccessCode, AccessCodeBox.Password);
    }

    private void ApplyBridgeDiagnostics(JsonElement diagnostics)
    {
        _diagnosticContext = _diagnosticContext with
        {
            Operation = ReadSafeBridgeDiagnostic(diagnostics, "operation") ?? _diagnosticContext.Operation,
            ProjectIdentity = ReadSafeBridgeDiagnostic(diagnostics, "projectIdentity") ?? _diagnosticContext.ProjectIdentity,
            ManagedRoot = ReadSafeBridgeDiagnostic(diagnostics, "managedRoot") ?? _diagnosticContext.ManagedRoot,
            Endpoint = ReadSafeBridgeDiagnostic(diagnostics, "endpoint") ?? _diagnosticContext.Endpoint,
            ActivePath = ReadSafeBridgeDiagnostic(diagnostics, "activePath") ?? _diagnosticContext.ActivePath,
            UnityVersion = ReadSafeBridgeDiagnostic(diagnostics, "unityVersion") ?? _diagnosticContext.UnityVersion,
            ProcessOwnershipState = ReadSafeBridgeDiagnostic(diagnostics, "processOwnershipState") ?? _diagnosticContext.ProcessOwnershipState,
            CoordinatorSeedHealthIdentity = ReadSafeBridgeDiagnostic(diagnostics, "coordinatorSeedHealthIdentity") ?? _diagnosticContext.CoordinatorSeedHealthIdentity,
            TransferState = ReadSafeBridgeDiagnostic(diagnostics, "transferState") ?? _diagnosticContext.TransferState,
            StagingPath = ReadSafeBridgeDiagnostic(diagnostics, "stagingPath") ?? _diagnosticContext.StagingPath,
            RuntimeVerificationStage = ReadSafeBridgeDiagnostic(diagnostics, "runtimeVerificationStage") ?? _diagnosticContext.RuntimeVerificationStage,
            InviteProductVersion = ReadSafeBridgeDiagnostic(diagnostics, "inviteProductVersion") ?? _diagnosticContext.InviteProductVersion,
            PackagedRuntimeVersion = ReadSafeBridgeDiagnostic(diagnostics, "runtimeProductVersion") ?? _diagnosticContext.PackagedRuntimeVersion,
            BaselineRevision = ReadInt64(diagnostics, "baselineRevision", _diagnosticContext.BaselineRevision),
            ActiveRevision = ReadInt64(diagnostics, "activeRevision", _diagnosticContext.ActiveRevision),
            PreviousVerifiedActiveAvailable = ReadBoolean(
                diagnostics,
                "previousVerifiedActiveAvailable",
                _diagnosticContext.PreviousVerifiedActiveAvailable),
        };
    }

    private void SetRecoveryActionVisibility(IReadOnlyList<RecoveryActionKind> actions)
    {
        var selected = actions.ToHashSet();
        RetryButton.Visibility = selected.Contains(RecoveryActionKind.Retry) ? Visibility.Visible : Visibility.Collapsed;
        PasteNewInviteButton.Visibility = selected.Contains(RecoveryActionKind.PasteNewInvite) ? Visibility.Visible : Visibility.Collapsed;
        EnterAccessCodeButton.Visibility = selected.Contains(RecoveryActionKind.EnterAccessCodeAgain) ? Visibility.Visible : Visibility.Collapsed;
        var reviewAgain = selected.Contains(RecoveryActionKind.ReviewProjectUpdateAgain);
        UseLatestProjectButton.Content = reviewAgain ? Of("Review update again") : Of("Use latest project");
        UseLatestProjectButton.Visibility = reviewAgain || selected.Contains(RecoveryActionKind.UseLatestProject)
            ? Visibility.Visible : Visibility.Collapsed;
        _offerExistingRecovery = selected.Contains(RecoveryActionKind.OpenExistingVerifiedProject);
        UpdateExistingRecoveryAction();
        ChooseUnityRecoveryButton.Visibility = selected.Contains(RecoveryActionKind.ChooseUnityExecutable) ? Visibility.Visible : Visibility.Collapsed;
        var chooseProjectsFolder = selected.Contains(RecoveryActionKind.ChooseProjectsFolder);
        ChooseShorterLocationButton.Content = chooseProjectsFolder ? Of("Choose a Projects folder") : Of("Choose a shorter project location");
        ChooseShorterLocationButton.Visibility = chooseProjectsFolder || selected.Contains(RecoveryActionKind.ChooseShorterProjectLocation)
            ? Visibility.Visible : Visibility.Collapsed;
        CopyDiagnosticsRecoveryButton.Visibility = Visibility.Visible;
    }

    private void ClearFailure()
    {
        FailureBorder.Visibility = Visibility.Collapsed;
        _offerExistingRecovery = false;
        UpdateExistingRecoveryAction();
    }

    private void Advanced_Expanded(object sender, RoutedEventArgs e)
    {
        DiagnosticsTextBox.ScrollToEnd();
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string? ReadNumberText(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
            ? property.GetRawText()
            : ReadString(element, name);
    }

    private static bool ReadBoolean(JsonElement element, string name, bool fallback = false)
    {
        return element.TryGetProperty(name, out var property)
            ? property.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => fallback,
            }
            : fallback;
    }

    private static long ReadInt64(JsonElement element, string name, long fallback = 0)
    {
        if (element.TryGetProperty(name, out var property))
        {
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number)) return number;
            if (property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), out number)) return number;
        }
        return fallback;
    }

    private static string DisplayBounded(string value, int maximumCharacters)
    {
        return value.Length <= maximumCharacters ? value : value[..maximumCharacters] + "…";
    }
}
