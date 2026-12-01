using Microsoft.Win32;
using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private void SaveDiagnosticsBundle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save TeamForge support bundle (new file only)",
            Filter = "TeamForge support bundle (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = false,
            FileName = $"TeamForge-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
        };

        // Keep the dialog open on an existing destination; CreateNew remains
        // the authoritative race-safe no-overwrite guard at the actual write.
        dialog.FileOk += (_, args) =>
        {
            if (!File.Exists(dialog.FileName) && !Directory.Exists(dialog.FileName)) return;
            args.Cancel = true;
            MessageBox.Show(this, "That destination already exists. Choose a new file name.",
                "Save TeamForge support bundle", MessageBoxButton.OK, MessageBoxImage.Information);
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var result = DiagnosticSupportBundle.Create(
                dialog.FileName,
                _diagnosticContext,
                _diagnosticHistory,
                _pendingAccessCode,
                AccessCodeBox.Password);

            var kib = Math.Max(1, (result.LengthBytes + 1023) / 1024);
            StatusText.Text = $"Support bundle saved locally ({kib} KiB). Raw local paths, endpoint addresses, and access credentials were excluded.";
            AppendDiagnostic("diagnostics_bundle_saved_locally");
        }
        catch (IOException exception) when (exception.HResult == unchecked((int)0x80070050) ||
            exception.HResult == unchecked((int)0x800700B7))
        {
            StatusText.Text = "The destination already exists. Choose a new file name and save again.";
            AppendDiagnostic("diagnostics_bundle_destination_exists");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            StatusText.Text = "The support bundle could not be saved safely.";
            AppendDiagnostic($"diagnostics_bundle_save_failed: {exception.Message}");
        }
    }
}
