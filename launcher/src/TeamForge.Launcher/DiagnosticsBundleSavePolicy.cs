using System.Globalization;
using System.IO;

namespace TeamForge.Launcher;

// The support bundle writer creates a new archive and refuses to replace one that
// already exists: DiagnosticSupportBundle.Create opens with FileMode.CreateNew.
// These strings and checks are the dialog's half of that contract, kept free of
// WPF so the no-overwrite policy can be exercised without a native dialog.
internal static class DiagnosticsBundleSavePolicy
{
    internal const string Title = "Save TeamForge support bundle (new file only)";
    internal const string Filter = "TeamForge support bundle (*.zip)|*.zip";
    internal const string DefaultExtension = ".zip";
    internal const string CollisionMessage = "That destination already exists. Choose a new file name.";

    // An invariant stamp keeps the suggested name stable regardless of the
    // user's calendar and locale settings.
    internal static string DefaultFileName(DateTime now) =>
        "TeamForge-Diagnostics-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip";

    // File.Exists is false for a directory, so a "folder.zip" destination must be
    // refused through Directory.Exists as well.
    internal static bool IsTaken(string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return false;
        }

        return File.Exists(destination) || Directory.Exists(destination);
    }
}
