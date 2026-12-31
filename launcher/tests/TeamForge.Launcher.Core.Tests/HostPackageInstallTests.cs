using System.Security.Cryptography;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class HostPackageInstallTests
{
    private sealed class InlineProgress(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    internal static async Task TransactionAsync()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "tf-host-install-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(fixture, "package");
        var inventory = Path.Combine(fixture, "inventory.json");
        Directory.CreateDirectory(Path.Combine(package, "Runtime~"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(package, "package.json"), "{\"name\":\"com.eunsung.teamforge\",\"version\":\"0.5.1\",\"unity\":\"6000.3\"}");
            await File.WriteAllTextAsync(Path.Combine(package, "Runtime~", "runtime-manifest.json"), "{}");
            var entries = new[] { "Runtime~/runtime-manifest.json", "package.json" }.Select(relative => {
                var bytes = File.ReadAllBytes(Path.Combine(package, relative));
                return new { path = relative, size = bytes.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            }).ToArray();
            var pinned = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, name = "com.eunsung.teamforge", version = "0.5.1", files = entries });
            await File.WriteAllBytesAsync(inventory, pinned);
            var pin = new HostPackagePin(inventory, Convert.ToHexStringLower(SHA256.HashData(pinned)), pinned.Length, "0.5.1");

            const string manifest = "{\"dependencies\":{\"other\":\"1\"}}";
            const string locked = "{\"dependencies\":{\"other\":{\"version\":\"1\"}}}";
            string Create(string name, bool withLock = true)
            {
                var root = Path.Combine(fixture, name);
                foreach (var dir in new[] { "Assets", "Packages", "ProjectSettings" }) Directory.CreateDirectory(Path.Combine(root, dir));
                File.WriteAllText(Path.Combine(root, "Assets", "keep.txt"), "ordinary local work");
                File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.28f1\n");
                File.WriteAllText(Path.Combine(root, "Packages", "manifest.json"), manifest);
                if (withLock) File.WriteAllText(Path.Combine(root, "Packages", "packages-lock.json"), locked);
                return root;
            }
            Task<HostInstallPlan> Prepare(string root) => HostPackageInstall.PrepareAsync(package, pin, root);
            static string Target(string root) => Path.Combine(root, "Packages", "com.eunsung.teamforge");
            static void Clean(string root)
            {
                if (Directory.EnumerateDirectories(root, ".teamforge-host-install-*").Any())
                    throw new InvalidOperationException("Installation left a disposable stage.");
            }
            static async Task Reject(Func<Task> action)
            {
                try { await action(); }
                catch (Exception e) when (e is InvalidDataException or IOException or OperationCanceledException or JsonException) { return; }
                throw new InvalidOperationException("Conflicting or canceled install succeeded.");
            }
            var valid = Create("valid");
            var plan = await Prepare(valid);
            if (Directory.Exists(Target(valid)) || plan.AlreadyInstalled || plan.UnityVersion != "6000.3.28f1") throw new InvalidOperationException("Review wrote files or selected wrong project.");
            var result = await HostPackageInstall.InstallAsync(plan);
            if (result.AlreadyInstalled || result.Warning is not null || !Directory.Exists(Target(valid)) ||
                File.ReadAllText(Path.Combine(valid, "Packages", "manifest.json")) != manifest ||
                File.ReadAllText(Path.Combine(valid, "Packages", "packages-lock.json")) != locked ||
                File.ReadAllText(Path.Combine(valid, "Assets", "keep.txt")) != "ordinary local work")
                throw new InvalidOperationException("Existing files or install result differ.");
            Clean(valid);
            File.WriteAllText(Path.Combine(valid, "Packages", "packages-lock.json"), "{\"dependencies\":{\"com.eunsung.teamforge\":{\"source\":\"embedded\"}}}");
            if (!(await HostPackageInstall.InstallAsync(await Prepare(valid))).AlreadyInstalled) throw new InvalidOperationException("Expected exact no-op.");
            // This tests the actual process arguments, not launching a fake executable.
            var editorPath = Path.Combine(fixture, "Unity.exe");
            File.WriteAllText(editorPath, "not executed");
            var editor = new VerifiedUnityEditor(editorPath, "6000.3.28f1");
            const string guestVariable = UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable;
            var previousGuest = Environment.GetEnvironmentVariable(guestVariable);
            try
            {
                Environment.SetEnvironmentVariable(guestVariable, "synthetic-test-only");
                var start = await HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, valid, editor);
                if (start.UseShellExecute || start.FileName != editorPath ||
                    !start.ArgumentList.SequenceEqual(new[] { "-projectPath", valid }) ||
                    start.Environment.Keys.Any(EnvironmentPolicy.IsUnsafeInheritedVariable))
                    throw new InvalidOperationException("Host open used incorrect arguments or inherited Guest credentials.");
            }
            finally { Environment.SetEnvironmentVariable(guestVariable, previousGuest); }
            await Reject(() => HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, valid, editor,
                new CancellationToken(true)));
            Directory.CreateDirectory(Path.Combine(valid, "Temp"));
            using (var openLock = new FileStream(Path.Combine(valid, "Temp", "UnityLockfile"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                await Reject(() => HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, valid, editor));
            await Reject(() => HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, valid,
                new VerifiedUnityEditor(editorPath, "6000.3.21f1")));
            var uninstalled = Create("uninstalled");
            await Reject(() => HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, uninstalled, editor));
            File.WriteAllText(Path.Combine(Target(valid), "package.json"), "custom");
            await Reject(() => HostPackageInstall.CreateInstalledProjectOpenStartInfoAsync(package, pin, valid, editor));
            await Reject(() => Prepare(valid));
            if (File.ReadAllText(Path.Combine(Target(valid), "package.json")) != "custom") throw new InvalidOperationException("Custom project package was replaced.");

            var referenced = Create("reference");
            File.WriteAllText(Path.Combine(referenced, "Packages", "manifest.json"), "{\"dependencies\":{\"com.eunsung.teamforge\":\"file:../custom\"}}");
            await Reject(() => Prepare(referenced));
            var lockedOnly = Create("locked");
            File.WriteAllText(Path.Combine(lockedOnly, "Packages", "packages-lock.json"), "{\"dependencies\":{\"com.eunsung.teamforge\":{}}}");
            await Reject(() => Prepare(lockedOnly));
            var elsewhere = Create("elsewhere");
            Directory.CreateDirectory(Path.Combine(elsewhere, "Packages", "old-fork"));
            File.WriteAllText(Path.Combine(elsewhere, "Packages", "old-fork", "package.json"), "{\"name\":\"com.eunsung.teamforge\"}");
            await Reject(() => Prepare(elsewhere));
            var wrongVersion = Create("wrong-version");
            File.WriteAllText(Path.Combine(wrongVersion, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.1f1\n");
            await Reject(() => Prepare(wrongVersion));
            var changed = Create("changed", false);
            var changedPlan = await Prepare(changed);
            await Reject(() => HostPackageInstall.InstallAsync(changedPlan, new InlineProgress(_ =>
                File.WriteAllText(Path.Combine(changed, "Packages", "packages-lock.json"), locked))));
            if (Directory.Exists(Target(changed)) || File.ReadAllText(Path.Combine(changed, "Packages", "packages-lock.json")) != locked)
                throw new InvalidOperationException("Concurrent dependency update was lost.");
            Clean(changed);
            var cancelled = Create("cancelled");
            var cancelPlan = await Prepare(cancelled);
            using var cancel = new CancellationTokenSource();
            await Reject(() => HostPackageInstall.InstallAsync(cancelPlan, new InlineProgress(_ => cancel.Cancel()), cancel.Token));
            if (Directory.Exists(Target(cancelled))) throw new InvalidOperationException("Canceled copy published a package.");
            Clean(cancelled);
            var occupied = Create("occupied");
            var occupiedPlan = await Prepare(occupied);
            await Reject(() => HostPackageInstall.InstallAsync(occupiedPlan, new InlineProgress(_ =>
            {
                Directory.CreateDirectory(Target(occupied));
                File.WriteAllText(Path.Combine(Target(occupied), "mine.txt"), "someone else's work");
            })));
            if (File.ReadAllText(Path.Combine(Target(occupied), "mine.txt")) != "someone else's work")
                throw new InvalidOperationException("Concurrent package creation was overwritten.");
            Clean(occupied);
            var open = Create("open");
            Directory.CreateDirectory(Path.Combine(open, "Temp"));
            using (var lockFile = new FileStream(Path.Combine(open, "Temp", "UnityLockfile"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                await Reject(() => Prepare(open));
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }
}
