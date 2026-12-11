using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private bool _savedWorkRecoveryRunning;
    private bool _savedWorkCancelPending;

    private void UpdateSavedWorkRecoveryActions()
    {
        RecoverSavedWorkButton.IsEnabled = CanMutateRecovery && _runtimeReady &&
            _bridge is not null && _previewOperation is null;
        CancelSavedWorkRecoveryButton.Visibility = _savedWorkRecoveryRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelSavedWorkRecoveryButton.IsEnabled = !_closing && _savedWorkRecoveryRunning && !_savedWorkCancelPending;
    }

    private async void RecoverSavedWork_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery || !RecoverSavedWorkButton.IsEnabled || _bridge is null) return;
        try
        {
            var managedRoot = RequireManagedRoot();
            var context = _unityProjectContext;
            var knownPath = _readyProject?.ActivePath ?? _existingVerifiedProject?.ActivePath;
            var initialDirectory = knownPath is not null ? Path.GetDirectoryName(knownPath) : managedRoot;
            var source = new OpenFolderDialog
            {
                Title = "Choose the older TeamForge project containing your saved work",
                InitialDirectory = initialDirectory is not null && Directory.Exists(initialDirectory) ? initialDirectory : managedRoot,
                AddToRecent = false, Multiselect = false,
            };
            if (source.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            var output = new OpenFolderDialog
            {
                Title = "Choose a separate folder for the recovery draft",
                AddToRecent = false, Multiselect = false,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (output.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            if (MessageBox.Show(this,
                "Save any remaining changes in the older Unity project first. TeamForge will create a separate draft using the current approved revision and saved older changes. Conflicts are preserved separately. Newer local edits and unsaved changes are not included. Neither original is overwritten, and the draft will not open or join Unity automatically.",
                "Recover saved work", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK ||
                !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            await CreateSavedWorkRecoveryAsync(managedRoot, source.FolderName, output.FolderName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            if (!_closing) StatusText.Text = "Could not select the recovery folders. The original projects were not changed.";
        }
    }

    private async Task CreateSavedWorkRecoveryAsync(string managedRoot, string previousPath, string outputParent)
    {
        var bridge = _bridge;
        if (bridge is null || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        var previousProgress = ReceiveProgress.IsIndeterminate;
        _savedWorkRecoveryRunning = true;
        _savedWorkCancelPending = false;
        UpdateSavedWorkRecoveryActions();
        ReceiveProgress.IsIndeterminate = true;
        StatusText.Text = "Comparing saved work and creating a separate recovery draft…";
        try
        {
            var message = await bridge.SendRequestAsync("recover_saved_work", new Dictionary<string, object?>
            {
                ["managedRoot"] = managedRoot, ["stateRoot"] = _userPaths.StateDirectory,
                ["previousProjectPath"] = previousPath, ["outputParent"] = outputParent,
            }, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            _savedWorkRecoveryRunning = false;
            UpdateSavedWorkRecoveryActions();
            var result = SavedWorkRecoveryResult.FromBridgeResult(message, outputParent);
            StatusText.Text = $"Recovery draft created: {result.Applied:N0} changes applied, {result.Conflicts:N0} conflicting paths preserved. Review before using it.";
            AppendDiagnostic("saved_work_recovery_candidate_created");
            var answer = MessageBox.Show(this,
                $"Draft based on revision {result.CurrentRevision:N0}.\n\nApplied paths: {result.Applied:N0}\nAlready equal: {result.AlreadyEqual:N0}\nConflicting paths: {result.Conflicts:N0}\nMetadata IDs checked: {result.CheckedMetadata:N0}\nUnidentified metadata: {result.UnidentifiedMetadata:N0}\nDuplicate GUID groups: {result.DuplicateGuids:N0}\n\nBoth originals remain. This draft requires Unity reference/import and code trust review.\n\nOpen the recovery folder?\n{result.DirectoryPath}",
                "Recovery draft created", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes && IsCurrentUnityOperation(operation))
            {
                result.ValidateFolder();
                try { using var folder = Process.Start(new ProcessStartInfo(result.DirectoryPath) { UseShellExecute = true }); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
                {
                    StatusText.Text = "The recovery draft was created, but Windows could not open its folder.";
                }
            }
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (BridgeException exception)
        {
            if (IsCurrentUnityOperation(operation))
                StatusText.Text = DiagnosticHistory.Redact(exception.UserMessage, _pendingAccessCode, AccessCodeBox.Password);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception or OperationCanceledException)
        {
            if (IsCurrentUnityOperation(operation))
                StatusText.Text = "Recovery result could not be confirmed. Inspect the selected output folder; neither original was intentionally changed.";
        }
        finally
        {
            _savedWorkRecoveryRunning = false;
            _savedWorkCancelPending = false;
            ReceiveProgress.IsIndeterminate = previousProgress;
            FinishUnityOperation(operation);
        }
    }

    private async void CancelSavedWorkRecovery_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        var operation = _unityOperation;
        if (_closing || !_savedWorkRecoveryRunning || _savedWorkCancelPending || bridge is null || operation is null) return;
        _savedWorkCancelPending = true;
        UpdateSavedWorkRecoveryActions();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await bridge.SendRequestAsync("cancel_saved_work_recovery", cancellationToken: timeout.Token);
            if (_savedWorkRecoveryRunning && ReferenceEquals(_unityOperation, operation) && IsCurrentUnityOperation(operation) && ReadBoolean(result, "accepted"))
                StatusText.Text = "Cancelling recovery…";
        }
        catch (Exception exception) when (exception is BridgeException or IOException or InvalidOperationException or OperationCanceledException)
        {
            if (_savedWorkRecoveryRunning && ReferenceEquals(_unityOperation, operation) && IsCurrentUnityOperation(operation))
            {
                StatusText.Text = "Cancellation could not be confirmed. Recovery is still being checked.";
                _savedWorkCancelPending = false;
                UpdateSavedWorkRecoveryActions();
            }
        }
    }
}
