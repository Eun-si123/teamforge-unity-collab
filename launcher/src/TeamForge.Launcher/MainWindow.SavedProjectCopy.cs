using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private SavedProjectCopyResult? _savedProjectCopy;

    private async void CreateSavedCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!CreateSavedCopyButton.IsEnabled || !CanMutateRecovery || _bridge is null) return;
        var context = _unityProjectContext;
        var source = StartupCheckPath.Text;
        bool Current() => CanMutateRecovery && CreateSavedCopyButton.IsEnabled &&
            ReferenceEquals(context, _unityProjectContext) && StartupCheckPath.Text == source;
        try
        {
            // The persisted reminder is a path hint only. The runtime must
            // resolve this exact current or retained signed revision itself.
            var active = PathSafety.NormalizeAbsolute(source, "Selected signed revision");
            var managedRoot = Directory.GetParent(active)?.Parent?.Parent?.FullName ??
                throw new InvalidDataException("The saved path is not a managed project.");
            var output = new OpenFolderDialog
            {
                Title = Of("Choose a separate folder for the saved copy"), AddToRecent = false, Multiselect = false,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (output.ShowDialog(this) != true || !Current()) return;
            if (MessageBox.Show(this, source + "\n\n" + Of("Save any open Unity work first, if possible. Copy saved Unity project content to a separate folder; unsaved changes, local settings, caches and excluded files are not included. This is not a full backup or merge. The original and startup record stay untouched. Nothing opens or joins automatically."),
                Of("Create a separate saved copy"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK || !Current()) return;
            await CreateSavedProjectCopyAsync(managedRoot, active, output.FolderName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            if (!_closing) StartupCheckMessage.Text = Of("Could not select the saved-copy folders. The original project was not changed.");
        }
    }

    private async Task CreateSavedProjectCopyAsync(string managedRoot, string activePath, string outputParent)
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
        StatusText.Text = Of("Creating a separate copy of saved Unity work…");
        StartupCheckMessage.Text = string.Empty;
        try
        {
            var message = await bridge.SendRequestAsync("copy_saved_project", new Dictionary<string, object?>
            {
                ["managedRoot"] = managedRoot, ["stateRoot"] = _userPaths.StateDirectory,
                ["activePath"] = activePath, ["outputParent"] = outputParent,
            }, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            var result = SavedProjectCopyResult.FromBridgeResult(message, outputParent, activePath);
            var candidate = result.GetCandidateFolder();
            _savedProjectCopy = result;
            SavedCopyResultPath.Text = candidate;
            SavedCopyResultSummary.Text = T(
                $"Revision {result.SourceRevision:N0} · {result.Files:N0} files, {result.Bytes:N0} bytes. Excluded imported assets with metadata: {result.OmittedImportedAssets:N0}. Other exclusions and unsaved work are not included. Review the copy in Unity before using it; no session was joined.",
                $"{result.SourceRevision:N0}번 버전 · 파일 {result.Files:N0}개, {result.Bytes:N0}바이트. 제외된 가져오기 에셋(.meta 포함): {result.OmittedImportedAssets:N0}개. 다른 제외 파일과 저장하지 않은 작업도 들어 있지 않습니다. 사용하기 전에 Unity에서 확인하세요. 협업 세션에 참가하지 않았습니다.");
            SavedCopyResultMessage.Text = string.Empty;
            SavedCopyResultPanel.Visibility = Visibility.Visible;
            StatusText.Text = Of("Separate saved copy created. Review it before use; the original project was not changed.");
            StartupCheckMessage.Text = StatusText.Text;
            AppendDiagnostic("saved_project_copy_created");
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (BridgeException exception)
        {
            if (IsCurrentUnityOperation(operation))
            {
                StatusText.Text = DiagnosticHistory.Redact(exception.Code switch
                {
                    "saved_copy_commit_unavailable" => Of("This storage could not safely finish the saved copy. No copy was confirmed. Choose another folder or drive; keep the original."),
                    "download_cancelled" => T("Saved-copy operation cancelled. The original project remains unchanged.", "사본 만들기를 취소했습니다. 원래 프로젝트는 그대로 있습니다."),
                    "saved_copy_source_changed" => T("The saved files or signed revision changed during copying. Save your work and try again.", "사본을 만드는 중 저장한 파일이나 서명된 버전이 바뀌었습니다. 작업을 저장한 다음 다시 시도하세요."),
                    "saved_copy_output_changed" => T("The destination changed during copying. Inspect the output folder; the original project was not changed.", "사본을 만드는 중 대상 폴더가 바뀌었습니다. 고른 폴더를 확인하세요. 원래 프로젝트는 바꾸지 않았습니다."),
                    "invalid_recovery_destination" => T("Choose a separate existing folder outside TeamForge and other Unity projects.", "TeamForge 및 다른 Unity 프로젝트 밖에 있는 별도의 기존 폴더를 고르세요."),
                    "local_open_unavailable" => T("The original folder is no longer a verified local project revision. Keep it and check the selected folder.", "원래 폴더의 로컬 프로젝트 버전을 확인하지 못했습니다. 원본은 그대로 두고 고른 폴더를 확인하세요."),
                    _ => OfRuntime(exception.UserMessage, "저장한 작업의 사본을 만들지 못했습니다. 고른 폴더를 확인하고 원래 프로젝트는 그대로 두세요."),
                }, _pendingAccessCode, AccessCodeBox.Password);
                StartupCheckMessage.Text = StatusText.Text;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            if (IsCurrentUnityOperation(operation))
                StartupCheckMessage.Text = StatusText.Text = Of("Saved copy could not be confirmed. Inspect the selected folder and keep the original project.");
        }
        finally
        {
            _savedWorkRecoveryRunning = false;
            _savedWorkCancelPending = false;
            ReceiveProgress.IsIndeterminate = previousProgress;
            FinishUnityOperation(operation);
        }
    }

    private void ShowSavedCopyFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _savedProjectCopy is null) return;
        try { ShowOpenedProjectFolder(_savedProjectCopy.GetCandidateFolder(), SavedCopyResultMessage); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        { SavedCopyResultMessage.Text = Of("Saved copy could not be confirmed. Inspect the selected folder and keep the original project."); }
    }
}
