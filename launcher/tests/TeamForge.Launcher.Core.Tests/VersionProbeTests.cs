using System.Diagnostics;
using System.Reflection;
using TeamForge.Launcher.Core;

internal static class VersionProbeTests
{
    private const string Version = "6000.3.21f1";

    private static ProcessStartInfo Child(string mode, string root, bool redirect = true)
    {
        var executable = Environment.ProcessPath!;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            // Force explicit standard-handle setup even for the descendant on
            // Windows; its stdout/stderr must inherit the parent's pipes.
            RedirectStandardInput = !redirect,
            CreateNoWindow = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var arg in new[] { "--version-probe-fixture", mode, root }) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task<int> RunChildAsync(string mode, string root)
    {
        if (mode == "wrong") { Console.WriteLine("6000.3.22f1"); return 0; }
        Console.WriteLine(Version);
        Console.Out.Flush();
        if (mode == "normal") return 0;
        if (mode == "descendant")
        {
            using var child = Process.Start(Child("hold", root, false))!;
            return 0;
        }
        if (mode != "hold") return 2;
        await File.WriteAllTextAsync(Path.Combine(root, "pid"), Environment.ProcessId.ToString());
        // A fixture orphan is self-limiting even if the test runner is interrupted.
        var clock = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(root, "release")) && clock.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20);
        return 0;
    }

    private static async Task ExpectAsync<T>(Task task) where T : Exception
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (T exception) when (exception is not TimeoutException || task.IsCompleted) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static Task<VerifiedUnityEditor> Probe(string mode, string root, TimeSpan deadline, CancellationToken token = default) =>
        UnityLaunchPolicy.ProbeEditorVersionWithDeadlineAsync(Environment.ProcessPath!, Version, Child(mode, root), deadline, token);

    private static async Task InFixture(Func<string, Task> run)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await run(root); }
        finally
        {
            // Release only the fixture we created; never kill a PID from a stale file.
            await File.WriteAllTextAsync(Path.Combine(root, "release"), "");
            var pidFile = Path.Combine(root, "pid");
            if (File.Exists(pidFile) && int.TryParse(await File.ReadAllTextAsync(pidFile), out var pid))
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                }
                catch (ArgumentException) { } // already exited
            }
            Directory.Delete(root, true);
        }
    }

    public static async Task DeadlineAsync()
    {
        await InFixture(async root =>
        {
            await ExpectAsync<TimeoutException>(Probe("hold", root, TimeSpan.FromSeconds(2)));
            if (!File.Exists(Path.Combine(root, "pid"))) throw new InvalidOperationException("Version fixture never started.");
        });
        await InFixture(async root =>
        {
            var task = Probe("descendant", root, TimeSpan.FromSeconds(2));
            await ExpectAsync<TimeoutException>(task);
            if (!File.Exists(Path.Combine(root, "pid"))) throw new InvalidOperationException("Pipe holder never started.");
        });
    }

    public static async Task NormalAndCancelledAsync()
    {
        await InFixture(async root =>
        {
            var verified = await Probe("normal", root, TimeSpan.FromSeconds(5));
            if (verified.Version != Version) throw new InvalidOperationException("Exact version was not verified.");
            await ExpectAsync<InvalidDataException>(Probe("wrong", root, TimeSpan.FromSeconds(5)));
            using var cancellation = new CancellationTokenSource();
            var pending = Probe("hold", root, TimeSpan.FromSeconds(10), cancellation.Token);
            var clock = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "pid")) && clock.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(20);
            if (!File.Exists(Path.Combine(root, "pid"))) throw new InvalidOperationException("Cancellation fixture never started.");
            cancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(pending);
        });
    }
}
