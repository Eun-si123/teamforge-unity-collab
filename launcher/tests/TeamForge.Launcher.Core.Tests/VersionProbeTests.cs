using System.Diagnostics;
using System.Reflection;
using System.Text;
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
        if (mode == "exact-output")
        {
            var bytes = new byte[UnityLaunchPolicy.MaximumVersionProbePipeBytes];
            Array.Fill(bytes, (byte)' ');
            Encoding.ASCII.GetBytes(Version + "\n").CopyTo(bytes, 0);
            var output = Console.OpenStandardOutput();
            await output.WriteAsync(bytes);
            await output.FlushAsync();
            return 0;
        }
        Console.WriteLine(Version);
        Console.Out.Flush();
        if (mode == "normal") return 0;
        if (mode == "descendant")
        {
            using var child = Process.Start(Child("hold-inherited-pipes", root, false))!;
            return 0;
        }
        var excessiveOutput = mode is "stdout-over-limit" or "stderr-over-limit";
        if (mode is not ("hold" or "hold-inherited-pipes") && !excessiveOutput) return 2;
        // The parent treats "pid" as ready and may open it on Windows immediately.
        // Publish only after closing the writer, like the finished receipt below.
        var pendingPid = Path.Combine(root, "pid.pending");
        await File.WriteAllTextAsync(pendingPid, Environment.ProcessId.ToString());
        File.Move(pendingPid, Path.Combine(root, "pid"));
        if (excessiveOutput)
        {
            var output = mode == "stdout-over-limit" ? Console.OpenStandardOutput() : Console.OpenStandardError();
            var bytes = new byte[UnityLaunchPolicy.MaximumVersionProbePipeBytes + 1];
            Array.Fill(bytes, (byte)'x');
            await output.WriteAsync(bytes);
            await output.FlushAsync();
        }
        // A fixture orphan is self-limiting even if the test runner is interrupted.
        var clock = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(root, "release")) && clock.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20);
        if (mode == "hold-inherited-pipes")
        {
            var finishing = Path.Combine(root, "finishing");
            await File.WriteAllTextAsync(finishing, "");
            File.Move(finishing, Path.Combine(root, "finished"));
        }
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

    private static async Task InFixture(Func<string, Task> run, bool inheritedPipes = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await run(root); }
        finally
        {
            // Release only the fixture we created; never kill a PID from a stale file.
            await File.WriteAllTextAsync(Path.Combine(root, "release"), "");
            var pidFile = Path.Combine(root, "pid");
            if (inheritedPipes && !OperatingSystem.IsWindows() && File.Exists(pidFile))
            {
                // The fixture's orphan may remain a zombie on test runners whose
                // PID 1 does not reap. Wait for its final owned action instead.
                var clock = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(root, "finished")) && clock.Elapsed < TimeSpan.FromSeconds(4))
                    await Task.Delay(20);
                if (!File.Exists(Path.Combine(root, "finished")))
                    throw new InvalidOperationException("The inherited-pipe fixture did not acknowledge release.");
            }
            else if (File.Exists(pidFile) && int.TryParse(await File.ReadAllTextAsync(pidFile), out var pid))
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
        }, inheritedPipes: true);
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

    public static async Task OutputBudgetAsync()
    {
        await InFixture(async root =>
        {
            var verified = await Probe("exact-output", root, TimeSpan.FromSeconds(5));
            if (verified.Version != Version) throw new InvalidOperationException("The exact output limit should pass.");
        });
        foreach (var mode in new[] { "stdout-over-limit", "stderr-over-limit" })
        {
            await InFixture(async root =>
            {
                await ExpectAsync<InvalidDataException>(Probe(mode, root, TimeSpan.FromSeconds(15)));
                if (!File.Exists(Path.Combine(root, "pid")))
                    throw new InvalidOperationException("The output fixture never started.");
            });
        }
    }
}
