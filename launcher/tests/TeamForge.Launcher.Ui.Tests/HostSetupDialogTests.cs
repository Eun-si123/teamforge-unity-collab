using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static class HostSetupDialogTests
{
    internal static void ReviewThenInstall(Action pump)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-host-dialog-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(root, "package");
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(package, "Runtime~"));
        foreach (var name in new[] { "Assets", "Packages", "ProjectSettings" })
            Directory.CreateDirectory(Path.Combine(project, name));
        var manifest = Path.Combine(project, "Packages", "manifest.json");
        var target = Path.Combine(project, "Packages", "com.eunsung.teamforge");
        File.WriteAllText(manifest, "{\"dependencies\":{}}");
        File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.28f1\n");
        File.WriteAllText(Path.Combine(project, "Assets", "ordinary.txt"), "keep");
        File.WriteAllText(Path.Combine(package, "package.json"), "{\"name\":\"com.eunsung.teamforge\",\"version\":\"0.5.1\",\"unity\":\"6000.3\"}");
        File.WriteAllText(Path.Combine(package, "Runtime~", "runtime-manifest.json"), "{}");
        var files = new[] { "package.json", "Runtime~/runtime-manifest.json" }.Select(relative =>
        {
            var bytes = File.ReadAllBytes(Path.Combine(package, relative));
            return new { path = relative, size = bytes.LongLength, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        });
        var inventory = Path.Combine(root, "inventory.json");
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, name = "com.eunsung.teamforge", version = "0.5.1", files });
        File.WriteAllBytes(inventory, raw);
        var pin = new HostPackagePin(inventory, Convert.ToHexStringLower(SHA256.HashData(raw)), raw.Length, "0.5.1");
        var previousLanguage = LauncherLanguage.KoreanForTests;
        LauncherLanguage.KoreanForTests = false;
        var dialog = new HostPackageInstallDialog(package, pin);
        try
        {
            dialog.Show();
            pump();
            if (dialog.CanInstall || dialog.CanOpenInstalled) throw new InvalidOperationException("Install enabled before review.");
            Wait(dialog.InstallReviewedAsync(), pump);
            if (Directory.Exists(target)) throw new InvalidOperationException("Unreviewed dialog installed files.");
            Wait(dialog.ReviewAsync(project), pump);
            if (!dialog.CanInstall || dialog.CanOpenInstalled || Directory.Exists(target)) throw new InvalidOperationException("Review did not leave a pending explicit install.");
            Wait(dialog.InstallReviewedAsync(), pump);
            if (dialog.CanInstall || !dialog.CanOpenInstalled || !Directory.Exists(target) || !dialog.Status.Contains("installed", StringComparison.OrdinalIgnoreCase)
                || File.ReadAllText(manifest) != "{\"dependencies\":{}}" || File.ReadAllText(Path.Combine(project, "Assets", "ordinary.txt")) != "keep")
                throw new InvalidOperationException("Host install dialog did not publish the verified package while preserving local work.");
            Wait(dialog.OpenInstalledAsync(Path.Combine(root, "missing", "Unity.exe")), pump);
            if (!dialog.CanOpenInstalled || !dialog.Status.Contains("cannot be found", StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(target))
                throw new InvalidOperationException("A missing Editor lost the installed project or retry action.");
            Wait(dialog.ReviewAsync(project), pump);
            if (dialog.CanInstall || !dialog.CanOpenInstalled || !dialog.Status.Contains("already installed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The exact installed package should be a verified no-op.");
        }
        finally { dialog.Close(); pump(); LauncherLanguage.KoreanForTests = previousLanguage; Directory.Delete(root, recursive: true); }
    }

    private static void Wait(Task task, Action pump)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Host install dialog did not settle.");
            pump();
            Thread.Sleep(10);
        }
        task.GetAwaiter().GetResult();
        pump();
    }
}
