using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private bool _savedWorkRecoveryRunning;
    private bool _savedWorkCancelPending;

    private void UpdateSavedWorkRecoveryActions()
    {
        RecoverSavedWorkButton.IsEnabled = CanMutateRecovery && _runtimeReady &&
            _bridge is not null && _previewOperation is null;
        CreateSavedCopyButton.IsEnabled = RecoverSavedWorkButton.IsEnabled &&
            StartupCheckPanel.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(StartupCheckPath.Text);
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
            var revisions = await ListSavedWorkAsync(managedRoot);
            if (!CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext) || revisions is null) return;
            var selection = new SavedWorkRevisionDialog(revisions) { Owner = this };
            if (selection.ShowDialog() != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            var chosen = selection.SelectedRevision;
            string previousPath;
            if (chosen is not null) previousPath = chosen.PreviousPath;
            else if (selection.BrowseRequested)
            {
                var knownPath = _readyProject?.ActivePath ?? _existingVerifiedProject?.ActivePath;
                var initialDirectory = knownPath is not null ? Path.GetDirectoryName(knownPath) : managedRoot;
                var source = new OpenFolderDialog
                {
                    Title = Of("Choose the older TeamForge project containing your saved work"),
                    InitialDirectory = initialDirectory is not null && Directory.Exists(initialDirectory) ? initialDirectory : managedRoot,
                    AddToRecent = false, Multiselect = false,
                };
                if (source.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
                previousPath = source.FolderName;
            }
            else return;
            var output = new OpenFolderDialog
            {
                Title = Of("Choose a separate folder for the recovery draft"),
                AddToRecent = false, Multiselect = false,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (output.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            var selectedSummary = chosen is null ? "" : chosen.DisplayName + "\n\n";
            if (MessageBox.Show(this,
                selectedSummary + Of("Save any remaining changes in the older Unity project first. TeamForge will create a separate draft using the current approved revision and saved older changes. Conflicts are preserved separately. Newer local edits and unsaved changes are not included. Neither original is overwritten, and the draft will not open or join Unity automatically."),
                Of("Recover saved work"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK ||
                !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
            await CreateSavedWorkRecoveryAsync(managedRoot, previousPath, output.FolderName, chosen);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            if (!_closing) StatusText.Text = Of("Could not select the recovery folders. The original projects were not changed.");
        }
    }

    private async Task<SavedWorkRevisionList?> ListSavedWorkAsync(string managedRoot)
    {
        var bridge = _bridge;
        if (bridge is null || _previewOperation is not null) return null;
        var operation = BeginUnityOperation();
        if (operation is null) return null;
        var previousProgress = ReceiveProgress.IsIndeterminate;
        _savedWorkRecoveryRunning = true;
        _savedWorkCancelPending = false;
        UpdateSavedWorkRecoveryActions();
        ReceiveProgress.IsIndeterminate = true;
        StatusText.Text = Of("Finding retained project revisions…");
        try
        {
            var message = await bridge.SendRequestAsync("list_saved_work", new Dictionary<string, object?>
            {
                ["managedRoot"] = managedRoot, ["stateRoot"] = _userPaths.StateDirectory,
            }, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return null;
            var result = SavedWorkRevisionList.FromBridgeResult(message, managedRoot);
            StatusText.Text = T($"Found {result.Revisions.Count:N0} retained revisions.", $"이전 버전을 {result.Revisions.Count:N0}개 찾았습니다.");
            return result;
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { return null; }
        catch (BridgeException exception)
        {
            if (IsCurrentUnityOperation(operation))
                StatusText.Text = DiagnosticHistory.Redact(OfRuntime(exception.UserMessage, "저장한 작업을 되살리지 못했습니다. 원래 Project는 바뀌지 않았습니다."), _pendingAccessCode, AccessCodeBox.Password);
            return null;
        }
        finally
        {
            _savedWorkRecoveryRunning = false;
            _savedWorkCancelPending = false;
            ReceiveProgress.IsIndeterminate = previousProgress;
            FinishUnityOperation(operation);
        }
    }

    private async Task CreateSavedWorkRecoveryAsync(string managedRoot, string previousPath, string outputParent, SavedWorkRevisionChoice? choice)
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
        StatusText.Text = Of("Comparing saved work and creating a separate recovery draft…");
        try
        {
            var values = new Dictionary<string, object?>
            {
                ["managedRoot"] = managedRoot, ["stateRoot"] = _userPaths.StateDirectory,
                ["previousProjectPath"] = previousPath, ["outputParent"] = outputParent,
            };
            if (choice is not null)
            {
                values["expectedPreviousDescriptorHash"] = choice.PreviousDescriptorHash;
                values["expectedCurrentDescriptorHash"] = choice.CurrentDescriptorHash;
            }
            var message = await bridge.SendRequestAsync(choice is null ? "recover_saved_work" : "recover_listed_work", values, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            _savedWorkRecoveryRunning = false;
            UpdateSavedWorkRecoveryActions();
            var result = SavedWorkRecoveryResult.FromBridgeResult(message, outputParent);
            var mergedSummary = result.SemanticMerged is long merged ? T($"\nScene/Prefab text merges: {merged:N0}", $"\n내용을 합친 Scene과 Prefab: {merged:N0}개") : T("\nScene/Prefab text merge count unavailable", "\n내용을 합친 Scene과 Prefab 수는 알 수 없음");
            var remapSummary = result.RemappedScenes is long remapped
                ? T($"\nScene ID collision proposals: {remapped:N0}", $"\nID가 겹쳐 새로 붙인 Scene: {remapped:N0}개") + (remapped > 0
                    ? T("\nReview the ID mapping and original Guest copies: distinct-object intent and external references are not fully verified.",
                        "\n새로 붙인 ID와 원래 파일을 확인하세요. 정말 다른 오브젝트인지, 다른 파일이 그것을 가리키는지까지는 확인하지 못했습니다.")
                    : "")
                : T("\nScene ID collision proposal count unavailable", "\nID가 겹친 Scene 수는 알 수 없음");
            var referenceSummary = result.ReferenceReview is { } refs
                ? T($"\nOffline reference review: {refs.PotentialIssues:N0} possible issues, {refs.Unverified:N0} unverified references.\n" +
                  $"Text files scanned: {refs.Scanned:N0}; partial: {refs.Partial:N0}; outside format: {refs.OutsideFormat:N0}; skipped: {refs.Skipped:N0}. Importer metadata not scanned: {refs.MetadataExcluded:N0}. See recovery-review.json.",
                  $"\n참조 확인: 문제일 수 있는 것 {refs.PotentialIssues:N0}개, 확인하지 못한 것 {refs.Unverified:N0}개.\n" +
                  $"글자로 된 파일 {refs.Scanned:N0}개 확인, 일부만 {refs.Partial:N0}개, 형식이 다른 것 {refs.OutsideFormat:N0}개, 건너뛴 것 {refs.Skipped:N0}개. 가져오기 설정 {refs.MetadataExcluded:N0}개는 확인하지 않음. recovery-review.json에 적혀 있습니다.")
                : T("\nOffline reference review unavailable", "\n참조가 끊겼는지는 확인하지 못함");
            StatusText.Text = T($"Recovery draft created: {result.Applied:N0} file changes applied, {(result.SemanticMerged?.ToString("N0") ?? "unknown")} text merges, {result.Conflicts:N0} conflicting paths preserved. Review before using it.",
                $"사본을 만들었습니다. 바뀐 파일 {result.Applied:N0}개를 넣고 {(result.SemanticMerged?.ToString("N0") ?? "알 수 없는 수의 ")}개는 내용을 합쳤으며, 합치지 못한 {result.Conflicts:N0}개는 따로 남겼습니다. 쓰기 전에 확인하세요.");
            AppendDiagnostic("saved_work_recovery_candidate_created");
            var review = new SavedWorkReviewDialog(result,
                T($"Draft based on revision {result.CurrentRevision:N0}.\n\nApplied paths: {result.Applied:N0}{mergedSummary}{remapSummary}\nAlready equal: {result.AlreadyEqual:N0}\nConflicting paths: {result.Conflicts:N0}\nMetadata IDs checked: {result.CheckedMetadata:N0}\nUnidentified metadata: {result.UnidentifiedMetadata:N0}\nDuplicate GUID groups: {result.DuplicateGuids:N0}{referenceSummary}\n\nBoth originals remain. This draft requires Unity reference/import and code trust review. Folder actions do not launch Unity or join a session.",
                $"{result.CurrentRevision:N0}번 버전을 바탕으로 만들었습니다.\n\n넣은 파일: {result.Applied:N0}개{mergedSummary}{remapSummary}\n이미 같은 파일: {result.AlreadyEqual:N0}개\n합치지 못한 파일: {result.Conflicts:N0}개\n확인한 .meta: {result.CheckedMetadata:N0}개\nID를 알 수 없는 .meta: {result.UnidentifiedMetadata:N0}개\n겹친 GUID: {result.DuplicateGuids:N0}묶음{referenceSummary}\n\n원래 두 Project는 그대로 있습니다. 이 사본은 Unity에서 열어 참조와 가져오기가 괜찮은지, 들어 있는 코드를 믿을 수 있는지 확인해야 합니다. 폴더를 열어도 Unity가 켜지거나 세션에 참가하지 않습니다."))
            { Owner = this };
            if (review.ShowDialog() == true && review.SelectedTarget is { } target && IsCurrentUnityOperation(operation))
            {
                var directory = result.GetReviewDirectory(target);
                try { using var folder = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
                {
                    StatusText.Text = Of("The recovery draft was created, but Windows could not open its folder.");
                }
            }
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (BridgeException exception)
        {
            if (IsCurrentUnityOperation(operation))
                StatusText.Text = DiagnosticHistory.Redact(OfRuntime(exception.UserMessage, "저장한 작업을 되살리지 못했습니다. 원래 Project는 바뀌지 않았습니다."), _pendingAccessCode, AccessCodeBox.Password);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception or OperationCanceledException)
        {
            if (IsCurrentUnityOperation(operation))
                StatusText.Text = Of("Recovery result could not be confirmed. Inspect the selected output folder; neither original was intentionally changed.");
        }
        finally
        {
            _savedWorkRecoveryRunning = false;
            _savedWorkCancelPending = false;
            ReceiveProgress.IsIndeterminate = previousProgress;
            FinishUnityOperation(operation);
        }
    }

    private async void CancelSavedWorkRecovery_Click(object sender, RoutedEventArgs e) =>
        await RequestSavedWorkCancellationAsync();

    private async Task RequestSavedWorkCancellationAsync()
    {
        var bridge = _bridge;
        var operation = _unityOperation;
        if (_closing || !_savedWorkRecoveryRunning || _savedWorkCancelPending || bridge is null || operation is null) return;
        _savedWorkCancelPending = true;
        UpdateSavedWorkRecoveryActions();
        bool? accepted;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await bridge.SendRequestAsync("cancel_saved_work_recovery", cancellationToken: timeout.Token);
            accepted = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("accepted", out var value) &&
                value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
        }
        catch (Exception exception) when (exception is BridgeException or IOException or InvalidOperationException or OperationCanceledException)
        {
            accepted = null;
        }

        if (!_savedWorkRecoveryRunning || !ReferenceEquals(_unityOperation, operation) || !IsCurrentUnityOperation(operation)) return;
        // Neither acknowledgement settles the original request. In particular,
        // a refused cancellation doesn't mean the recovery draft was saved.
        StatusText.Text = accepted switch
        {
            true => Of("Cancelling recovery…"),
            false => Of("Cancellation was not accepted. Waiting for the recovery result…"),
            null => Of("Cancellation could not be confirmed. Recovery is still being checked."),
        };
        if (accepted is null)
        {
            _savedWorkCancelPending = false;
            UpdateSavedWorkRecoveryActions();
        }
    }
}
