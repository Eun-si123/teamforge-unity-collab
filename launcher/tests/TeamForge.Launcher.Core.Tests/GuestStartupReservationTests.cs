using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using TeamForge.Launcher.Core;

internal static class GuestStartupReservationTests
{
    internal static Task RunRecordAsync()
    {
        var receipt = new GuestStartupReservation(Guid.NewGuid().ToString(), "1-aaaaaaaaaaaa",
            new string('a', 64), new string('b', 64), 1, 2, 3, 4, 5, 6);
        var operation = Guid.NewGuid();
        var child = new GuestStartupChild(42, 123456789);
        byte[] known = receipt.Completed(operation, child);

        Require(receipt.ReadCompleted(known) == child, "exact completed identity");
        // Windows case aliases spell the same directory differently, but
        // startup identity is always the verified canonical revision.
        var root = Path.Combine(Path.GetTempPath(), "fixture");
        var projectDir = Path.Combine(root, receipt.ProjectUuid, "active");
        VerifiedExistingProject Project(string leaf) => new(root, Path.Combine(projectDir, leaf),
            "6000.3.21f1", receipt.ProjectUuid, 1, receipt.ManifestHash);
        Require(UnityLaunchPolicy.StartupRevisionName(Project("1-AAAAAAAAAAAA")) == receipt.ActiveName &&
            UnityLaunchPolicy.StartupReservationPath(Project("1-AAAAAAAAAAAA")) ==
            UnityLaunchPolicy.StartupReservationPath(Project(receipt.ActiveName)), "alias cannot change reservation identity");
        foreach (var unknown in new[]
        {
            receipt.Pending(operation), known[..^1], known[..^2], known.Concat(new byte[] {0}).ToArray(),
            receipt.Completed(operation, child with { Pid = 0 }),
            receipt.Completed(operation, child with { CreationFileTime = 0 }),
            Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(known).Replace("42:", "042:", StringComparison.Ordinal)),
            (receipt with { StateIndex = 7 }).Completed(operation, child),
            (receipt with { ActiveIndex = 7 }).Completed(operation, child),
            (receipt with { MetadataIndex = 7 }).Completed(operation, child),
            (receipt with { DescriptorHash = new string('c', 64) }).Completed(operation, child),
            new byte[GuestStartupReservation.MaximumBytes + 1],
        })
            Require(receipt.ReadCompleted(unknown) is null, "unknown, partial, foreign or altered receipt must refuse reclaim");
        return Task.CompletedTask;
    }

    // Runs only beside the existing Windows Node-cross fixture in native CI.
    // Starts our own test executable, never Unity or a user's project.
    [SupportedOSPlatform("windows")]
    internal static async Task RunNativeAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var root = Directory.CreateTempSubdirectory("tf-start").FullName;
        Process? child = null;
        Process? next = null;
        try
        {
            var projects = Path.Combine(root, "projects");
            var uuid = Guid.NewGuid().ToString();
            var descriptor = new string('b', 64);
            var manifest = new string('a', 64);
            var active = Path.Combine(projects, uuid, "active", "1-" + manifest[..12]);
            var state = Path.Combine(root, "state");
            Directory.CreateDirectory(state);
            Directory.CreateDirectory(active);
            var metadata = Path.Combine(projects, uuid, "metadata");
            Directory.CreateDirectory(metadata);
            var project = new VerifiedExistingProject(projects, active, "6000.3.21f1", uuid, 1, manifest);
            var marker = UnityLaunchPolicy.StartupReservationPath(project);
            var info = new ProcessStartInfo(Path.Combine(root, "Unity.exe")) { UseShellExecute = false };
            info.ArgumentList.Add("-projectPath");
            info.ArgumentList.Add(active);
            int starts = 0;
            Process? StartFixture(ProcessStartInfo verified)
            {
                Require(verified == info && File.Exists(marker), "reservation precedes actual fixture process start");
                starts++;
                var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Fixture executable unavailable.");
                var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true };
                if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException());
                start.ArgumentList.Add("--startup-reservation-child");
                EnvironmentPolicy.Scrub(start.Environment);
                return Process.Start(start);
            }

            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
            {
                Refused(() => WindowsPrivateStorage.AcquireGuestLaunchLease(project, state).Dispose());
                var commit = lease.ReserveAndStart(project, descriptor, info, StartFixture);
                child = commit.Process;
                Require(commit.RecoveryRecorded, "observed native child identity was not persisted");
            }
            var started = File.ReadAllBytes(marker);
            Require(starts == 1 && !child.HasExited, "fixture child active");
            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
                Blocked(() => lease.ReserveAndStart(project, descriptor, info, StartFixture));
            Require(File.ReadAllBytes(marker).AsSpan().SequenceEqual(started) && starts == 1, "live receipt preserved");
            var otherState = Path.Combine(root, "other-state");
            Directory.CreateDirectory(otherState);
            var identityLine = Encoding.ASCII.GetString(started).Split('\n')[^2].Split(':');
            var observed = new GuestStartupChild(int.Parse(identityLine[0]), long.Parse(identityLine[1]));
            Require(observed.Pid == child.Id && !WindowsPrivateStorage.KnownChildEnded(observed), "exact live native process");
            Require(WindowsPrivateStorage.KnownChildEnded(observed with { CreationFileTime = observed.CreationFileTime + 1 }),
                "another creation identity at the same PID is not the original");
            await End(child);
            Require(WindowsPrivateStorage.KnownChildEnded(observed), "observed child exited");
            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, otherState))
                Refused(() => lease.RetireCompletedStartup(project, descriptor));
            Require(File.ReadAllBytes(marker).AsSpan().SequenceEqual(started), "foreign state cannot reclaim even after actual child exit");

            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
            {
                lease.RetireCompletedStartup(project, descriptor);
                Require(!File.Exists(marker), "verified ended child can retire reservation");
                var commit = lease.ReserveAndStart(project, descriptor, info, StartFixture);
                next = commit.Process;
                Require(commit.RecoveryRecorded, "second verified child startup");
            }
            await End(next);
            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
                lease.RetireCompletedStartup(project, descriptor);
            Require(!File.Exists(marker) && starts == 2, "normal closed child reopens and cleans up");

            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
                Refused(() => lease.ReserveAndStart(project, descriptor, info, _ => throw new IOException("uncertain start")));
            byte[] uncertain = File.ReadAllBytes(marker);
            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(project, state))
                Blocked(() => lease.RetireCompletedStartup(project, descriptor));
            Require(File.ReadAllBytes(marker).AsSpan().SequenceEqual(uncertain) && starts == 2, "pending record never guessed dead");
            Console.WriteLine("PASS native Guest startup receipt, duplicate exclusion, actual fixture-child exit, foreign and unknown refusal");
        }
        finally
        {
            foreach (var process in new[] { child, next })
                if (process is not null)
                {
                    using (process)
                        if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
                }
            Directory.Delete(root, recursive: true);
        }

        static async Task End(Process process)
        {
            await process.StandardInput.WriteLineAsync("exit");
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Require(process.ExitCode == 0, "fixture exited normally");
        }
    }

    private static void Blocked(Action action)
    {
        try { action(); }
        catch (GuestStartupBlockedException) { return; }
        throw new InvalidOperationException("Expected the distinct unresolved-startup refusal.");
    }

    private static void Refused(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Expected safe startup refusal.");
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
