using TeamForge.Launcher.Core;
using Microsoft.Win32;

namespace TeamForge.Launcher;

// One place decides what the support-bundle Save dialog offers, so the native
// dialog can never advertise an overwrite the bundle writer would refuse.
internal static class DiagnosticsBundleSaveDialog
{
    // OverwritePrompt stays off: the writer refuses an existing archive, so a
    // confirmed overwrite would only fail after the dialog had already closed.
    // FileOk keeps the dialog open on a taken destination instead, and CreateNew
    // remains the race-safe guard for a file that appears after that check.
    internal static SaveFileDialog Create(DateTime now, Action? reportCollision = null)
    {
        var dialog = new SaveFileDialog
        {
            Title = LauncherLanguage.Of(DiagnosticsBundleSavePolicy.Title),
            Filter = LauncherLanguage.Of(DiagnosticsBundleSavePolicy.Filter),
            DefaultExt = DiagnosticsBundleSavePolicy.DefaultExtension,
            AddExtension = true,
            // Do not put the support bundle in the Windows recent documents list.
            AddToRecent = false,
            OverwritePrompt = false,
            CreatePrompt = false,
            CheckFileExists = false,
            FileName = DiagnosticsBundleSavePolicy.DefaultFileName(now),
        };
        dialog.FileOk += (_, args) =>
        {
            if (!DiagnosticsBundleSavePolicy.IsTaken(dialog.FileName)) return;
            args.Cancel = true;
            reportCollision?.Invoke();
        };
        return dialog;
    }
}
