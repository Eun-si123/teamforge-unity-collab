using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Controls;
using Microsoft.Win32;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

// #711: the support bundle is written with FileMode.CreateNew, so the Save dialog
// must never offer an overwrite it cannot honour. These cases cover the dialog
// contract and the post-selection save behaviour without driving the native modal
// dialog; the FileOk ordering they rely on is recorded in the PR body.
internal static class DiagnosticsSaveTests
{
    // The default OverwritePrompt is true; a dialog that still advertises an
    // overwrite would contradict the no-overwrite writer.
    internal static void DialogNeverOffersOverwrite()
    {
        var dialog = DiagnosticsBundleSaveDialog.Create(new DateTime(2026, 12, 7, 8, 25, 0));
        Require(!dialog.OverwritePrompt, "The Save dialog must not prompt for an overwrite.");
        Require(!dialog.AddToRecent, "The Save dialog must not add a support bundle to Windows Recent.");
        Require(!dialog.CreatePrompt, "The Save dialog must not prompt to create a missing file.");
        Require(!dialog.CheckFileExists, "A new bundle name must be accepted without an existing file.");
        Require(dialog.AddExtension, "A typed name must receive the bundle extension.");
        // WPF stores DefaultExt without the leading period even when ".zip" is set.
        Require(dialog.DefaultExt == "zip", "The bundle extension must stay zip.");
        Require(dialog.Filter == DiagnosticsBundleSavePolicy.Filter, "The bundle filter changed.");
        Require(dialog.Title == DiagnosticsBundleSavePolicy.Title, "The dialog title changed.");
        Require(dialog.Title.Contains("new file only", StringComparison.Ordinal),
            "The dialog title must state that only a new file is accepted.");
        Require(dialog.FileName == "TeamForge-Diagnostics-20261207-082500.zip",
            "The suggested bundle name must be the invariant timestamp stamp.");
    }

    internal static void TakenDestinationsAreRefused()
    {
        var folder = CreateFolder();
        try
        {
            var existingFile = Path.Combine(folder, "existing.zip");
            File.WriteAllText(existingFile, "fixture-bytes");
            var existingDirectory = Path.Combine(folder, "folder.zip");
            Directory.CreateDirectory(existingDirectory);

            // The dialog's FileOk handler makes exactly this decision, so an existing
            // destination keeps the dialog open instead of closing on a failed save.
            Require(DiagnosticsBundleSavePolicy.IsTaken(existingFile), "An existing file must be refused.");
            Require(DiagnosticsBundleSavePolicy.IsTaken(existingDirectory), "An existing directory must be refused.");
            Require(!DiagnosticsBundleSavePolicy.IsTaken(Path.Combine(folder, "free.zip")),
                "An unused name must be accepted.");
            Require(!DiagnosticsBundleSavePolicy.IsTaken(string.Empty), "An empty destination is not a collision.");
            Require(!DiagnosticsBundleSavePolicy.IsTaken(null), "A missing destination is not a collision.");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    internal static void FileOkCancelsCollisionAndAllowsASecondSelection()
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "existing.zip");
            File.WriteAllText(path, "original");
            var collisionNotices = 0;
            var dialog = DiagnosticsBundleSaveDialog.Create(DateTime.Now, () => ++collisionNotices);
            // Exercise the framework event, without opening a modal native window
            // in the unattended test process.
            var raise = typeof(FileDialog).GetMethod("OnItemOk",
                BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(CancelEventArgs) })
                ?? throw new MissingMethodException(nameof(FileDialog), "OnItemOk");

            dialog.FileName = path;
            var refused = new CancelEventArgs();
            raise.Invoke(dialog, new object[] { refused });
            Require(refused.Cancel, "The actual FileOk subscription must cancel a collision.");
            Require(collisionNotices == 1, "A collision must invoke exactly one user-facing notice.");
            Require(File.ReadAllText(path) == "original", "A rejected selection cannot alter the file.");

            var retryPath = Path.Combine(folder, "alternative.zip");
            dialog.FileName = retryPath;
            var accepted = new CancelEventArgs();
            raise.Invoke(dialog, new object[] { accepted });
            Require(!accepted.Cancel, "A new name must pass FileOk after a collision.");
            Require(collisionNotices == 1, "A free name cannot trigger collision guidance.");
            Require(!File.Exists(retryPath), "FileOk itself cannot create the archive.");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    internal static void ExistingDestinationKeepsOriginalAndGuidesNewName()
    {
        Program.WithMainWindow(window =>
        {
            Program.SeedMainWindow(window);
            var folder = CreateFolder();
            try
            {
                var destination = Path.Combine(folder, "TeamForge-Diagnostics-fixture.zip");
                window.SaveDiagnosticsBundleTo(destination);
                var status = (TextBlock)window.FindName("StatusText");
                Require(status.Text.StartsWith("Support bundle saved locally", StringComparison.Ordinal),
                    "A first save to a free name must report success.");
                var savedBytes = File.ReadAllBytes(destination);
                Require(savedBytes.Length > 0, "The first save must leave a bundle.");

                window.SaveDiagnosticsBundleTo(destination);
                Require(status.Text.Contains("already exists", StringComparison.Ordinal),
                    "A repeated destination must report the collision.");
                Require(status.Text.Contains("Choose a new file name", StringComparison.Ordinal),
                    "The collision must guide the user to a new name.");
                Require(File.ReadAllBytes(destination).SequenceEqual(savedBytes),
                    "The original archive bytes must survive the refused save.");
                Require(LastCode(window) == "diagnostics_bundle_destination_exists",
                    "The refused save must record the stable collision code.");
                Require(!status.Text.Contains(folder, StringComparison.Ordinal),
                    "The status must not echo the chosen local path.");

                var alternative = Path.Combine(folder, "TeamForge-Diagnostics-fixture-2.zip");
                window.SaveDiagnosticsBundleTo(alternative);
                Require(File.ReadAllBytes(alternative).Length > 0,
                    "A new name must still save after a collision.");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    internal static void NewDestinationWritesRedactedBundle()
    {
        Program.WithMainWindow(window =>
        {
            var input = Program.SeedMainWindow(window);
            var code = input.Password;
            Require(code.Length > 0, "The fixture access code must be present.");
            // Put the selected credential where the bundle would otherwise record it
            // verbatim; only the launcher's secret hand-off can redact it.
            SetOperation(window, code);

            var folder = CreateFolder();
            try
            {
                var destination = Path.Combine(folder, "TeamForge-Diagnostics-new.zip");
                window.SaveDiagnosticsBundleTo(destination);
                Require(File.Exists(destination), "A valid new destination must produce a bundle.");
                var status = (TextBlock)window.FindName("StatusText");
                Require(status.Text.Contains("excluded", StringComparison.Ordinal),
                    "Success must state that private detail was excluded.");

                using var archive = ZipFile.OpenRead(destination);
                var names = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal);
                Require(names.SequenceEqual(new[] { "history-redacted.txt", "manifest.json", "state.json", "summary.txt" }),
                    "The bundle must contain exactly the four documented entries.");
                Require(Read(archive.GetEntry("state.json")!).Contains("[redacted]", StringComparison.Ordinal),
                    "The selected access code must be redacted in the recorded state.");
                foreach (var entry in archive.Entries)
                {
                    Require(!Read(entry).Contains(code, StringComparison.Ordinal),
                        $"Entry {entry.FullName} leaked the selected access code.");
                }
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    internal static void WindowsWriteDenialKeepsGuidanceAndAllowsRetry()
    {
        Program.WithMainWindow(window =>
        {
            Program.SeedMainWindow(window);
            var folder = CreateFolder();
            var directory = new DirectoryInfo(folder);
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var sid = identity.User ?? throw new InvalidOperationException("The test identity has no SID.");
                var denied = directory.GetAccessControl(AccessControlSections.Access);
                var original = denied.GetSecurityDescriptorBinaryForm();
                // Deny file creation in this disposable folder only, not access
                // to the directory or the ability to restore its original ACL.
                denied.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.CreateFiles, AccessControlType.Deny));
                var destination = Path.Combine(folder, "TeamForge-Diagnostics-acl.zip");
                var probe = Path.Combine(folder, "direct-create-probe");
                var status = (TextBlock)window.FindName("StatusText");
                try
                {
                    directory.SetAccessControl(denied);
                    var deniedByOs = false;
                    try
                    {
                        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        deniedByOs = true;
                    }
                    Require(deniedByOs, "The Windows ACL fixture must deny an actual create.");
                    window.SaveDiagnosticsBundleTo(destination);
                    Require(LastCode(window) == "diagnostics_bundle_destination_not_writable",
                        "The OS refusal must report the stable permission diagnostic.");
                    Require(status.Text.Contains("Choose a writable folder", StringComparison.Ordinal) &&
                            !status.Text.Contains(folder, StringComparison.Ordinal),
                        "Permission guidance must be actionable and omit the local path.");
                    Require(!File.Exists(destination), "A refused create must leave no archive.");
                }
                finally
                {
                    // A freshly read DirectorySecurity has no dirty sections;
                    // load the saved DACL explicitly so SetAccessControl writes it.
                    var restored = new DirectorySecurity();
                    restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                    directory.SetAccessControl(restored);
                }

                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write))
                    stream.WriteByte(1);
                window.SaveDiagnosticsBundleTo(destination);
                Require(status.Text.StartsWith("Support bundle saved locally", StringComparison.Ordinal),
                    "The same name must save when its parent is writable again.");
                using var archive = ZipFile.OpenRead(destination);
                Require(archive.GetEntry("manifest.json") != null, "Retry must write a readable support archive.");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    internal static void RejectedDestinationKeepsFixedGuidance()
    {
        Program.WithMainWindow(window =>
        {
            Program.SeedMainWindow(window);
            var folder = CreateFolder();
            try
            {
                // A name without the bundle extension is refused by the writer before
                // any file is created; the user still gets fixed, actionable text.
                var destination = Path.Combine(folder, "TeamForge-Diagnostics.txt");
                window.SaveDiagnosticsBundleTo(destination);
                var status = (TextBlock)window.FindName("StatusText");
                Require(status.Text == "The support bundle could not be saved safely.",
                    "A refused destination must keep the fixed guidance text.");
                Require(!status.Text.Contains(folder, StringComparison.Ordinal),
                    "The failure status must not echo the chosen local path.");
                Require(LastCode(window) == "diagnostics_bundle_save_failed",
                    "A refused destination must record the stable failure code.");
                Require(!File.Exists(destination), "A refused destination must not create a file.");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    private static string Read(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string? LastCode(MainWindow window)
    {
        var history = (DiagnosticHistory)typeof(MainWindow)
            .GetField("_diagnosticHistory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;
        return history.Entries.Count == 0 ? null : history.Entries[^1].Code;
    }

    private static void SetOperation(MainWindow window, string operation)
    {
        var field = typeof(MainWindow).GetField("_diagnosticContext", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var context = (DiagnosticContext)field.GetValue(window)!;
        field.SetValue(window, context with { Operation = operation });
    }

    private static string CreateFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "TeamForge.DiagnosticsSaveTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
