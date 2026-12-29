using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private void SaveDiagnosticsBundle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = DiagnosticsBundleSaveDialog.Create(DateTime.Now,
            () => MessageBox.Show(this, LauncherLanguage.Of(DiagnosticsBundleSavePolicy.CollisionMessage),
                LauncherLanguage.Of(DiagnosticsBundleSavePolicy.Title), MessageBoxButton.OK, MessageBoxImage.Information));

        if (dialog.ShowDialog(this) == true)
        {
            SaveDiagnosticsBundleTo(dialog.FileName);
        }
    }

    // Split from the native dialog so the post-selection save contract (refusal,
    // preserved original, redacted output, fixed guidance) is testable directly.
    internal void SaveDiagnosticsBundleTo(string destination)
    {
        try
        {
            var result = DiagnosticSupportBundle.Create(
                destination,
                _diagnosticContext,
                _diagnosticHistory,
                _pendingAccessCode,
                AccessCodeBox.Password);

            var kib = Math.Max(1, (result.LengthBytes + 1023) / 1024);
            StatusText.Text = LauncherLanguage.T($"Support bundle saved locally ({kib} KiB). Raw local paths, endpoint addresses, and access credentials were excluded.",
                $"진단 파일을 이 PC에 저장했습니다 ({kib} KiB). 폴더 경로, 접속 주소, 액세스 코드는 넣지 않았습니다.");
            AppendDiagnostic("diagnostics_bundle_saved_locally");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            var failure = DiagnosticSupportBundle.PresentSaveFailure(exception);
            StatusText.Text = LauncherLanguage.Of(failure.StatusText);
            AppendDiagnostic($"{failure.DiagnosticCode}: {failure.StatusText}");
        }
    }
}
