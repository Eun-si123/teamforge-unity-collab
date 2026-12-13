using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private void SaveDiagnosticsBundle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = DiagnosticsBundleSaveDialog.Create(DateTime.Now,
            () => MessageBox.Show(this, DiagnosticsBundleSavePolicy.CollisionMessage,
                DiagnosticsBundleSavePolicy.Title, MessageBoxButton.OK, MessageBoxImage.Information));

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
            StatusText.Text = $"Support bundle saved locally ({kib} KiB). Raw local paths, endpoint addresses, and access credentials were excluded.";
            AppendDiagnostic("diagnostics_bundle_saved_locally");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            var failure = DiagnosticSupportBundle.PresentSaveFailure(exception);
            StatusText.Text = failure.StatusText;
            AppendDiagnostic($"{failure.DiagnosticCode}: {failure.StatusText}");
        }
    }
}
