using System.Diagnostics;
using System.Reflection;
using TeamForge.Launcher.Core;

// Native proof for a proposed handle-bound participant in the existing Node
// activation.lock protocol. This is deliberately fixture-only: it grants no
// product launch authority and never operates on a received/user Project.
internal static class WindowsActivationLockTests
{
    private const string Prefix = "teamforge-activation-lock-fixture-";
    private const string Success = "PASS actual Windows C# and Node activation lock exclusion and crash recovery";

    internal static async Task RunNodeCrossAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows handle semantics are required.");
        string root = Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "private-storage-helper");
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Current test executable unavailable.");
            string entry = Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("Current test assembly unavailable.");
            var info = new ProcessStartInfo("node")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.ArgumentList.Add(Path.Combine(directory, "windows-activation-lock-cross.mjs"));
            info.ArgumentList.Add(root);
            info.ArgumentList.Add(executable);
            info.ArgumentList.Add(entry);
            EnvironmentPolicy.Scrub(info.Environment);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Activation lock fixture did not start.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await Task.WhenAll(output, errors, process.WaitForExitAsync()).WaitAsync(deadline.Token);
                if (process.ExitCode != 0 || !(await output).Contains(Success, StringComparison.Ordinal))
                    throw new InvalidOperationException("Native activation lock fixture failed: " + await output + "\n" + await errors);
                Console.WriteLine((await output).Trim());
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static async Task<int> RunChildAsync(string root)
    {
        if (!OperatingSystem.IsWindows()) return 64;
        string canonical = PathSafety.NormalizeAbsolute(root, "Disposable activation fixture");
        string leaf = Path.GetFileName(canonical);
        if (!string.Equals(Path.GetDirectoryName(canonical), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            !leaf.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(leaf[Prefix.Length..], "N", out _)) return 64;
        string metadata = Path.Combine(canonical, "one", "metadata");
        PathSafety.RequireNoReparsePointsOnExistingPath(metadata);
        if (!Directory.Exists(metadata)) return 64;
        FileStream lease;
        try
        {
            // Windows kernel keeps this name exclusive and deletes it when
            // the handle closes (including process termination). Must remain
            // an empty file: existing Node never reclaims an unknown record.
            lease = new FileStream(Path.Combine(metadata, "activation.lock"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("REFUSED");
            return 2;
        }
        using (lease)
        {
            Console.WriteLine("HELD");
            Console.Out.Flush();
            return await Console.In.ReadLineAsync() == "release" ? 0 : 3;
        }
    }
}
