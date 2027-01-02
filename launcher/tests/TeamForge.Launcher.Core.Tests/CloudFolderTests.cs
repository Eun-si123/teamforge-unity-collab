using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TeamForge.Launcher.Core;

/// <summary>A folder that a sync app keeps, made the way OneDrive makes one, is no link. A junction still is.</summary>
internal static class CloudFolderTests
{
    public static async Task RunAsync()
    {
        Require(CloudFolder.IsCloudTag(0x9000001A) && CloudFolder.IsCloudTag(0x9000601A) && CloudFolder.IsCloudTag(0x9000F01A),
            "every tag of a synced folder");
        Require(!CloudFolder.IsCloudTag(0xA0000003) && !CloudFolder.IsCloudTag(0xA000000C) && !CloudFolder.IsCloudTag(0) &&
            !CloudFolder.IsCloudTag(0x8000001B), "a junction, a symbolic link, nothing, a store app alias");
        GuestDirectoryTagCases();
        if (!OperatingSystem.IsWindows()) return;
        await RunWindowsAsync();
    }

    // The guarded native portion includes synchronous callbacks which the
    // analyzer cannot infer inherit the outer platform guard.
    [SupportedOSPlatform("windows")]
    private static async Task RunWindowsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-cloud-" + Guid.NewGuid().ToString("N"));
        var synced = Path.Combine(root, "OneDrive");
        var project = Path.Combine(synced, "Desktop", "Launcher");
        Directory.CreateDirectory(project);
        var file = Path.Combine(project, "runtime.txt");
        await File.WriteAllTextAsync(file, "text");
        var registered = false;
        try
        {
            var junction = Path.Combine(root, "junction");
            WindowsJunction.Create(junction, project);
            Refused(() => PathSafety.RequireNoReparsePointsOnExistingPath(junction));
            Refused(() => PathSafety.RequireRegularFile(Path.Combine(junction, "runtime.txt"), 1024));
            Directory.Delete(junction);

            registered = TryRegister(synced, out var problem);
            if (!registered)
            {
                Console.WriteLine($"SKIP synced folder: Windows made none here ({problem})");
                return;
            }
            // Windows hides the flag from some programs and shows it to others. Look the way those others do.
            Require(CloudFolder.IsKept(synced), "a synced folder whose flag is hidden");
            var plainly = (File.GetAttributes(synced) & FileAttributes.ReparsePoint) != 0;
            var mode = RtlSetProcessPlaceholderCompatibilityMode(ExposePlaceholders);
            var flagged = (File.GetAttributes(synced) & FileAttributes.ReparsePoint) != 0;
            Console.WriteLine($"PASS synced folder made, a reparse point to this program as it is: {plainly} (mode {mode}), once shown: {flagged}");
            Require(flagged, "a synced folder with its flag shown");
            PathSafety.RequireNoReparsePointsOnExistingPath(project);
            PathSafety.RequireRegularFile(file, 1024);

            // The runtime loader and the rest of the Node side ask lstat, since a listing alone calls it a link.
            Require((await NodeSaysAsync(root)) == "lstat-link:false", "a synced folder in Node");

            // The Launcher runs from there, but a new Guest is offered a folder elsewhere.
            Require(CloudFolder.IsKept(project) && !CloudFolder.IsKept(root), "which folder is kept in sync");
            var documents = Path.Combine(synced, "Documents");
            string Offered() => LauncherPaths.FromKnownFolders(documents, Path.Combine(root, "AppData", "Local"), root).DefaultProjectsRoot;
            Require(Offered() == Path.Combine(root, "TF"), "the folder offered to a new Guest");
            var earlier = Path.Combine(documents, "TeamForge Projects");
            Directory.CreateDirectory(earlier);
            Require(Offered() == earlier, "the folder that already has Projects");

            // Same fixture (no real OneDrive account): the new Guest
            // activation lease must preserve the ordinary synced legacy
            // Projects route. Both metadata/Active and independent state
            // may have the benign Cloud Files ancestor.
            var state = Path.Combine(synced, "LocalState");
            Directory.CreateDirectory(state);
            var uuid = Guid.NewGuid().ToString();
            var manifest = new string('a', 64);
            var received = Path.Combine(earlier, uuid);
            var active = Path.Combine(received, "active", "1-" + manifest[..12]);
            var metadata = Path.Combine(received, "metadata");
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(metadata);
            var guest = new VerifiedExistingProject(earlier, active, "6000.3.21f1", uuid, 1, manifest);
            using (var lease = WindowsPrivateStorage.AcquireGuestLaunchLease(guest, state))
            {
                NativeRefused(() => WindowsPrivateStorage.AcquireGuestLaunchLease(guest, state).Dispose());
            }
            Require(!File.Exists(Path.Combine(metadata, "activation.lock")), "cloud parent lease releases own lock");

            var inside = Path.Combine(synced, "junction");
            WindowsJunction.Create(inside, project);
            Refused(() => PathSafety.RequireNoReparsePointsOnExistingPath(inside));
            // The exact native path pin must not weaken junction refusal in
            // either destination or state; normal Cloud Files is NOT a link.
            var redirectedProject = Path.Combine(project, uuid);
            Directory.CreateDirectory(Path.Combine(redirectedProject, "metadata"));
            Directory.CreateDirectory(Path.Combine(redirectedProject, "active", "1-" + manifest[..12]));
            var redirected = new VerifiedExistingProject(inside,
                Path.Combine(inside, uuid, "active", "1-" + manifest[..12]), "6000.3.21f1", uuid, 1, manifest);
            NativeRefused(() => WindowsPrivateStorage.AcquireGuestLaunchLease(redirected, state).Dispose());
            NativeRefused(() => WindowsPrivateStorage.AcquireGuestLaunchLease(guest, inside).Dispose());
            Require(!File.Exists(Path.Combine(redirectedProject, "metadata", "activation.lock")), "junction rejected before creating any lock");
            Directory.Delete(inside);
            Console.WriteLine("PASS ordinary cloud Guest path acquired native activation lease; redirected destination/state refused");
        }
        finally
        {
            if (registered)
            {
                RtlSetProcessPlaceholderCompatibilityMode(0);
                CfUnregisterSyncRoot(synced);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static void GuestDirectoryTagCases()
    {
        var plain = FileAttributes.Directory;
        var flagged = plain | FileAttributes.ReparsePoint;
        Require(CloudFolder.IsOrdinaryGuestDirectory(plain, plain, 0), "ordinary directory");
        for (uint variant = 0; variant < 16; variant++)
        {
            uint tag = 0x9000001Au | (variant << 12);
            Require(CloudFolder.IsOrdinaryGuestDirectory(flagged, flagged, tag), "exact cloud directory tag");
            Require(CloudFolder.IsOrdinaryGuestDirectory(plain, flagged, tag), "first attribute query hides cloud flag");
            Require(CloudFolder.IsOrdinaryGuestDirectory(flagged, plain, tag), "second attribute query hides cloud flag");
            Require(CloudFolder.IsOrdinaryGuestDirectory(plain, plain, tag), "tag resolves benign hidden cloud flag");
        }
        foreach (uint tag in new uint[] { 0xA0000003, 0xA000000C, 0x8000001B, 0x9000001B, 0xB000001A, 0x8000001A })
        {
            Require(!CloudFolder.IsOrdinaryGuestDirectory(flagged, flagged, tag), "not a supported cloud tag");
            Require(!CloudFolder.IsOrdinaryGuestDirectory(plain, plain, tag), "hidden noncloud tag still rejected");
        }
        Require(!CloudFolder.IsOrdinaryGuestDirectory(flagged, flagged, 0), "unknown reparse tag");
        Require(!CloudFolder.IsOrdinaryGuestDirectory(plain, flagged, 0), "reported reparse without tag");
        Require(!CloudFolder.IsOrdinaryGuestDirectory(flagged, plain, 0), "inconsistent reparse without tag");
        Require(!CloudFolder.IsOrdinaryGuestDirectory(FileAttributes.Normal, flagged, 0x9000001A), "identity is not directory");
        Require(!CloudFolder.IsOrdinaryGuestDirectory(flagged, FileAttributes.Normal, 0x9000001A), "tag object is not directory");
    }

    private static void NativeRefused(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        throw new InvalidOperationException("A native Guest path was not refused.");
    }

    private static async Task<string> NodeSaysAsync(string root)
    {
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("const fs=require('fs'),p=require('path'),r=process.argv[1];" +
            "const e=fs.readdirSync(r,{withFileTypes:true}).find(x=>x.name==='OneDrive');" +
            "console.log('listing-link:'+e.isSymbolicLink());console.log('lstat-link:'+fs.lstatSync(p.join(r,e.name)).isSymbolicLink())");
        start.ArgumentList.Add(root);
        using var node = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Node did not start.");
        var lines = (await node.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await node.WaitForExitAsync();
        Console.WriteLine("PASS synced folder in Node: " + string.Join(", ", lines));
        return lines.Length == 2 ? lines[1] : string.Empty;
    }

    private static bool TryRegister(string path, out string problem)
    {
        problem = string.Empty;
        var registration = new SyncRegistration
        {
            StructSize = (uint)Marshal.SizeOf<SyncRegistration>(), ProviderName = "TeamForge test", ProviderVersion = "1",
            ProviderId = Guid.NewGuid(),
        };
        var policies = new SyncPolicies
        {
            StructSize = (uint)Marshal.SizeOf<SyncPolicies>(), Hydration = 3, Population = 3, // Both ALWAYS_FULL: nothing is asked of the test.
        };
        try
        {
            var result = CfRegisterSyncRoot(path, ref registration, ref policies, 0);
            if (result == 0) return true;
            problem = "0x" + result.ToString("X8");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            problem = exception.GetType().Name;
        }
        return false;
    }

    private static void Refused(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("A link was not refused.");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Told wrong: " + what);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SyncRegistration
    {
        public uint StructSize;
        public string ProviderName;
        public string ProviderVersion;
        public IntPtr SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public IntPtr FileIdentity;
        public uint FileIdentityLength;
        public Guid ProviderId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncPolicies
    {
        public uint StructSize;
        public ushort Hydration;
        public ushort HydrationModifier;
        public ushort Population;
        public ushort PopulationModifier;
        public uint InSync;
        public uint HardLink;
        public uint PlaceholderManagement;
    }

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CfRegisterSyncRoot(string path, ref SyncRegistration registration, ref SyncPolicies policies, uint flags);

    private const sbyte ExposePlaceholders = 2;

    /// <summary>Answers the mode it was in: 0 the program's default, 1 hidden, 2 shown.</summary>
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CfUnregisterSyncRoot(string path);
}
