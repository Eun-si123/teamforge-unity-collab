using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TeamForge.Launcher.Core;

internal static class WindowsPrivateStorageSealTests
{
    private static readonly byte[] Bytes = "private signed candidate B"u8.ToArray();
    private static readonly byte[] OldOrdinary = "{\"A\":1}"u8.ToArray();
    private static readonly byte[] NewOrdinary = "{\"B\":2}"u8.ToArray();
    private const string ProjectUuid = "7ae50b10-04d9-4a87-a35a-bce362fdbc48";
    private static string Digest(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();


    internal static Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return RunOnWindowsAsync();
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunOnWindowsAsync()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("No current user SID.");
        string root = Path.Combine(Path.GetTempPath(), "teamforge-private-seal-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(security);
        Exception? primary = null;
        try
        {
            string fresh = NewSlot(root, "exact");
            string staged = NewStage(root, fresh, Bytes);
            string final = Path.Combine(fresh, "candidate.json");
            using (var held = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, staged, Bytes, recoverAfterInterruption: true));
                Require(File.Exists(staged) && !File.Exists(final), "A sharing violation was misinterpreted as a completed seal.");
            }
            Require(WindowsPrivateStorage.SealCandidateRecord(root, staged, Bytes) == WindowsPrivateStorage.SealResult.Sealed,
                "Exclusive candidate seal failed.");
            Require(!File.Exists(staged), "Seal left its staging name.");
            Require(WindowsPrivateStorage.ReadAllBytes(root, final, 1024).SequenceEqual(Bytes), "Sealed bytes changed.");
            Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, staged, Bytes));
            Require(WindowsPrivateStorage.SealCandidateRecord(root, staged, Bytes, true) == WindowsPrivateStorage.SealResult.AlreadySealed,
                "The exact explicit recovery did not observe the committed private name.");
            Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, staged, "wrong"u8.ToArray(), true));

            // A different exact stage must never overwrite the current
            // private candidate, even with explicit recovery selected.
            byte[] different = "different saved candidate"u8.ToArray();
            string second = NewStage(root, fresh, different);
            Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, second, different, true));
            Require(WindowsPrivateStorage.ReadAllBytes(root, second, 1024).SequenceEqual(different), "Refused second stage changed.");
            Require(WindowsPrivateStorage.ReadAllBytes(root, final, 1024).SequenceEqual(Bytes), "Occupied final name was modified.");

            string bad = NewSlot(root, "bad-stage");
            string badStage = NewStage(root, bad, Bytes);
            string badFinal = Path.Combine(bad, "candidate.json");
            Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, badStage, "wrong"u8.ToArray()));
            Require(!File.Exists(badFinal), "Wrong candidate bytes were sealed.");
            string alias = Path.Combine(bad, "alias");
            if (!CreateHardLinkW(alias, badStage, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, badStage, Bytes));
                Require(!File.Exists(badFinal), "Hardlinked candidate was sealed.");
                Require(File.ReadAllBytes(alias).SequenceEqual(Bytes), "Hardlinked stage was modified.");
            }
            finally { File.Delete(alias); }
            Directory.CreateDirectory(badFinal);
            Refused(() => WindowsPrivateStorage.SealCandidateRecord(root, badStage, Bytes));
            Require(Directory.Exists(badFinal) && File.ReadAllBytes(badStage).SequenceEqual(Bytes), "Occupied directory was changed.");
            Directory.Delete(badFinal);

            await VerifyOrdinaryReviewedRecordsAsync(root);

            foreach (var point in new[] { WindowsPrivateStorage.SealBoundary.BeforeRename, WindowsPrivateStorage.SealBoundary.AfterRename })
            {
                string slot = NewSlot(root, point.ToString());
                string stage = NewStage(root, slot, Bytes);
                string destination = Path.Combine(slot, "candidate.json");
                await KillAtBoundaryAsync(root, stage, point);
                bool renamed = point == WindowsPrivateStorage.SealBoundary.AfterRename;
                Require(File.Exists(stage) == !renamed && File.Exists(destination) == renamed,
                    "Actual terminated process did not leave the expected boundary state.");
                // Process termination and filesystem-filter handle release are
                // distinct on Windows. Wait only for the exact test fixture
                // record to be exclusively reopenable; never retry a seal.
                await AwaitReleasedRecordAsync(renamed ? destination : stage, point);
                var outcome = WindowsPrivateStorage.SealCandidateRecord(root, stage, Bytes, recoverAfterInterruption: true);
                Require(outcome == (renamed ? WindowsPrivateStorage.SealResult.AlreadySealed : WindowsPrivateStorage.SealResult.Sealed),
                    "Recovery did not distinguish the exact persisted boundary.");
                Require(WindowsPrivateStorage.ReadAllBytes(root, destination, 1024).SequenceEqual(Bytes) && !File.Exists(stage),
                    "Recovered record was not the byte-identical sealed candidate.");
                Console.WriteLine("PASS Windows private kill boundary " + point);
                // The immutable chunk goes through the same exclusive rename
                // primitive, but retry is keyed by content rather than a
                // remembered staging name. Kill the real independent process.
                string chunkSlot=NewSlot(root,"chunk-"+point);
                string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes)).ToLowerInvariant();
                string bucket=Path.Combine(chunkSlot,"chunks",hash[..2]);
                string chunkPath=Path.Combine(bucket,hash);
                await KillAtBoundaryAsync(chunkSlot,hash,point,chunkMode:true);
                string[] stages=Directory.GetFiles(bucket,".chunk-*.tmp");
                Require(File.Exists(chunkPath)==renamed && stages.Length==(renamed?0:1),
                    "Terminated chunk writer left an unexpected commitment boundary.");
                await AwaitReleasedRecordAsync(renamed?chunkPath:stages[0],point);
                var pin=WindowsPrivateStorage.InspectPrivateRoot(chunkSlot);
                Require(WindowsPrivateStorage.PutChunk(chunkSlot,hash,Bytes,pin)==!renamed &&
                    WindowsPrivateStorage.ReadChunk(chunkSlot,hash,Bytes.Length,pin).SequenceEqual(Bytes),
                    "Chunk retry did not recover the exact commitment.");
                if(!renamed) Require(File.Exists(stages[0]),"Chunk retry deleted an unclaimed abandoned stage.");
                Console.WriteLine("PASS Windows immutable chunk kill boundary "+point);
            }
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            try { await RemoveFixtureAsync(root); }
            catch (Exception cleanup) when (primary is not null)
            {
                // Do not replace the actual assertion/native failure with a
                // subsequent cleanup exception; report both diagnostics.
                throw new AggregateException("Private seal and fixture cleanup both failed.", primary, cleanup);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task VerifyOrdinaryReviewedRecordsAsync(string root)
    {
        foreach (string kind in new[] { "pointer", "source" })
        {
            // Normal files inherit their immediate directory ACL. This test
            // must not substitute the private file-creation primitive.
            string exactRoot = NewSlot(root, "ordinary-" + kind);
            string destination = OrdinaryPath(exactRoot, kind);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, OldOrdinary);
            byte[] acl = new FileInfo(destination).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
            RefusedOrdinary(() => ReplaceOrdinary(exactRoot, kind, Digest(NewOrdinary)));
            Require(File.ReadAllBytes(destination).SequenceEqual(OldOrdinary), "Stale digest changed the ordinary record.");
            using (var occupied = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None))
                RefusedOrdinary(() => ReplaceOrdinary(exactRoot, kind, Digest(OldOrdinary)));
            Require(File.ReadAllBytes(destination).SequenceEqual(OldOrdinary), "Sharing failure changed ordinary record.");
            ReplaceOrdinary(exactRoot, kind, Digest(OldOrdinary), validateOnly:true);
            Require(File.ReadAllBytes(destination).SequenceEqual(OldOrdinary) &&
                Directory.GetFiles(Path.GetDirectoryName(destination)!, ".m5-*.tmp").Length == 0,
                "Eligibility check mutated the canonical record or left a stage.");
            File.SetAttributes(destination, File.GetAttributes(destination) | FileAttributes.ReadOnly);
            try { RefusedOrdinary(() => ReplaceOrdinary(exactRoot, kind, Digest(OldOrdinary), validateOnly:true)); }
            finally { File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly); }
            Require(File.ReadAllBytes(destination).SequenceEqual(OldOrdinary), "Read-only eligibility changed the record.");
            ReplaceOrdinary(exactRoot, kind, Digest(OldOrdinary));
            Require(File.ReadAllBytes(destination).SequenceEqual(NewOrdinary), "Exact ordinary replacement failed.");
            Require(new FileInfo(destination).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                .GetSecurityDescriptorBinaryForm().SequenceEqual(acl), "Ordinary owner/DACL changed.");
            RefusedOrdinary(() => ReplaceOrdinary(exactRoot, kind, Digest(OldOrdinary)));
            Require(File.ReadAllBytes(destination).SequenceEqual(NewOrdinary), "Stale A digest rolled B back.");

            // Ordinary user workspaces may inherit read/traverse access
            // for other local users. Preserve this without relaxing parent
            // validation to admit a non-trusted write trustee.
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new InvalidOperationException("Missing fixture SID.");
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            foreach (bool writable in new[] { false, true })
            {
                string sharedRoot = NewSlot(root, "ordinary-trust-" + kind + "-" + writable);
                string sharedPath = OrdinaryPath(sharedRoot, kind), sharedParent = Path.GetDirectoryName(sharedPath)!;
                Directory.CreateDirectory(sharedParent);
                var directoryAcl = new DirectorySecurity();
                directoryAcl.SetOwner(sid);
                directoryAcl.SetAccessRuleProtection(true, false);
                directoryAcl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                directoryAcl.AddAccessRule(new FileSystemAccessRule(users, writable ? FileSystemRights.Modify : FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(sharedParent).SetAccessControl(directoryAcl);
                File.WriteAllBytes(sharedPath, OldOrdinary);
                byte[] sharedAcl = new FileInfo(sharedPath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                    .GetSecurityDescriptorBinaryForm();
                if (writable) RefusedOrdinary(() => ReplaceOrdinary(sharedRoot, kind, Digest(OldOrdinary)));
                else ReplaceOrdinary(sharedRoot, kind, Digest(OldOrdinary));
                Require(File.ReadAllBytes(sharedPath).SequenceEqual(writable ? OldOrdinary : NewOrdinary) &&
                    new FileInfo(sharedPath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                        .GetSecurityDescriptorBinaryForm().SequenceEqual(sharedAcl), "Ordinary parent trustee policy failed.");
            }

            string missingRoot = NewSlot(root, "ordinary-missing-" + kind);
            string missingPath = OrdinaryPath(missingRoot, kind);
            Directory.CreateDirectory(Path.GetDirectoryName(missingPath)!);
            RefusedOrdinary(() => ReplaceOrdinary(missingRoot, kind, Digest(OldOrdinary)));
            Require(!File.Exists(missingPath), "Missing ordinary record was fabricated.");

            string unusualRoot = NewSlot(root, "ordinary-custom-" + kind);
            string unusualPath = OrdinaryPath(unusualRoot, kind);
            Directory.CreateDirectory(Path.GetDirectoryName(unusualPath)!);
            File.WriteAllBytes(unusualPath, OldOrdinary);
            var ordinarySecurity = new FileInfo(unusualPath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            ordinarySecurity.SetAccessRuleProtection(true, true);
            new FileInfo(unusualPath).SetAccessControl(ordinarySecurity);
            byte[] unusualAcl = new FileInfo(unusualPath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
            RefusedOrdinary(() => ReplaceOrdinary(unusualRoot, kind, Digest(OldOrdinary), validateOnly:true));
            Require(Directory.GetFiles(Path.GetDirectoryName(unusualPath)!, ".m5-*.tmp").Length == 0,
                "Failed validation left its staging file.");
            RefusedOrdinary(() => ReplaceOrdinary(unusualRoot, kind, Digest(OldOrdinary)));
            Require(File.ReadAllBytes(unusualPath).SequenceEqual(OldOrdinary) &&
                new FileInfo(unusualPath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                    .GetSecurityDescriptorBinaryForm().SequenceEqual(unusualAcl), "Custom ordinary ACL was silently replaced.");

            string aliasRoot = NewSlot(root, "ordinary-alias-" + kind);
            string aliasPath = OrdinaryPath(aliasRoot, kind);
            Directory.CreateDirectory(Path.GetDirectoryName(aliasPath)!);
            File.WriteAllBytes(aliasPath, OldOrdinary);
            string secondName = aliasPath + ".alias";
            if (!CreateHardLinkW(secondName, aliasPath, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            RefusedOrdinary(() => ReplaceOrdinary(aliasRoot, kind, Digest(OldOrdinary)));
            Require(File.ReadAllBytes(aliasPath).SequenceEqual(OldOrdinary) &&
                File.ReadAllBytes(secondName).SequenceEqual(OldOrdinary), "Aliased ordinary record changed.");

            foreach (var point in new[] { WindowsPrivateStorage.SealBoundary.BeforeRename, WindowsPrivateStorage.SealBoundary.AfterRename })
            {
                string fixture = NewSlot(root, "ordinary-" + kind + "-" + point);
                string target = OrdinaryPath(fixture, kind);
                string parent = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(parent);
                File.WriteAllBytes(target, OldOrdinary);
                await KillAtBoundaryAsync(fixture, kind, point, ordinaryMode:true);
                await AwaitReleasedRecordAsync(target, point);
                bool committed = point == WindowsPrivateStorage.SealBoundary.AfterRename;
                Require(File.ReadAllBytes(target).SequenceEqual(committed ? NewOrdinary : OldOrdinary),
                    "Terminated ordinary record writer left a partial or wrong decision.");
                var remnants = Directory.GetFiles(parent, ".m5-*.tmp");
                Require(remnants.Length == (committed ? 0 : 1), "Unexpected reviewed record staging state.");
                if (!committed)
                {
                    await AwaitReleasedRecordAsync(remnants[0], point);
                    Require(File.ReadAllBytes(remnants[0]).SequenceEqual(NewOrdinary), "Previous staged bytes not preserved.");
                    ReplaceOrdinary(fixture, kind, Digest(OldOrdinary));
                    Require(File.Exists(remnants[0]), "Retry removed unclaimed evidence.");
                }
                else RefusedOrdinary(() => ReplaceOrdinary(fixture, kind, Digest(OldOrdinary)));
                Require(File.ReadAllBytes(target).SequenceEqual(NewOrdinary), "Exact B record did not remain.");
                Console.WriteLine("WINDOWS_NATIVE_REVIEWED_RECORD " + kind + " process interruption " + point);
            }
        }
    }

    private static string OrdinaryPath(string root, string kind) => kind == "pointer"
        ? Path.Combine(root, ProjectUuid, "metadata", "published.json")
        : Path.Combine(root, "ProjectSettings", "TeamForgeProject.json");

    [SupportedOSPlatform("windows")]
    private static void ReplaceOrdinary(string root, string kind, string digest, Action<WindowsPrivateStorage.SealBoundary>? observe = null, bool validateOnly = false)
    {
        if (kind == "pointer") WindowsPrivateStorage.ReplaceReviewedPublishedPointer(root, ProjectUuid, digest, NewOrdinary, observe, validateOnly);
        else WindowsPrivateStorage.ReplaceReviewedSourceDescriptor(root, digest, NewOrdinary, observe, validateOnly);
    }

    private static void RefusedOrdinary(Action operation)
    {
        try { operation(); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) { return; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Unsafe reviewed ordinary replacement succeeded.");
    }

    private static bool IsTransientSharing(IOException error) =>
        (error.HResult & 0xffff) is 32 or 33;

    private static async Task AwaitReleasedRecordAsync(string record, WindowsPrivateStorage.SealBoundary point)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var file = new FileStream(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (deadline.ElapsedMilliseconds >= 50)
                    Console.WriteLine($"NOTE private fixture {point} handle release {deadline.ElapsedMilliseconds} ms");
                return;
            }
            catch (IOException error) when (IsTransientSharing(error) && deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(50);
            }
            catch (IOException error)
            {
                throw new IOException("Exact killed fixture record did not become exclusively reopenable: " + point, error);
            }
        }
    }

    private static async Task RemoveFixtureAsync(string root)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try { Directory.Delete(root, recursive: true); return; }
            catch (IOException error) when (IsTransientSharing(error) && deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(50);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string NewSlot(string root, string name)
    {
        string slot = Path.Combine(root, name);
        WindowsPrivateStorage.CreateNewPrivateDirectory(root, slot);
        return slot;
    }

    [SupportedOSPlatform("windows")]
    private static string NewStage(string root, string slot, byte[] bytes)
    {
        string stage = Path.Combine(slot, ".candidate-" + Guid.NewGuid().ToString("D") + ".tmp");
        WindowsPrivateStorage.WriteNewStagedRecord(root, stage, bytes);
        return stage;
    }

    [SupportedOSPlatform("windows")]
    private static async Task KillAtBoundaryAsync(string root, string stage, WindowsPrivateStorage.SealBoundary point, bool chunkMode=false, bool ordinaryMode=false)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable unavailable.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        info.ArgumentList.Add(ordinaryMode ? "--reviewed-record-crash-fixture" : chunkMode ? "--private-chunk-crash-fixture" : "--private-seal-crash-fixture");
        info.ArgumentList.Add(root);
        info.ArgumentList.Add(stage);
        info.ArgumentList.Add(point.ToString());
        EnvironmentPolicy.Scrub(info.Environment);
        using Process child = Process.Start(info) ?? throw new InvalidOperationException("Private seal fixture did not start.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            string? line = await child.StandardOutput.ReadLineAsync(deadline.Token);
            Require(line == "BOUNDARY:" + point && !child.HasExited, "Child did not reach the real seal boundary.");
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(deadline.Token);
            Require(child.HasExited && child.ExitCode != 0, "Seal fixture did not terminate abnormally.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

    internal static int RunChild(string root, string stage, string point)
    {
        if (!OperatingSystem.IsWindows() ||
            !Enum.TryParse<WindowsPrivateStorage.SealBoundary>(point, out var boundary) ||
            !Enum.IsDefined(boundary)) return 2;
        WindowsPrivateStorage.SealCandidateRecord(root, stage, Bytes, observeBoundary: at =>
        {
            if (at != boundary) return;
            Console.WriteLine("BOUNDARY:" + at);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        return 3;
    }

    internal static int RunOrdinaryChild(string root, string kind, string point)
    {
        if (!OperatingSystem.IsWindows() || kind is not ("pointer" or "source") ||
            !Enum.TryParse<WindowsPrivateStorage.SealBoundary>(point, out var boundary) || !Enum.IsDefined(boundary)) return 2;
        ReplaceOrdinary(root, kind, Digest(OldOrdinary), at =>
        {
            if (at != boundary) return;
            Console.WriteLine("BOUNDARY:" + at);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        return 3;
    }

    internal static int RunChunkChild(string root,string hash,string point)
    {
        if(!OperatingSystem.IsWindows() ||
           !Enum.TryParse<WindowsPrivateStorage.SealBoundary>(point,out var boundary) ||
           !Enum.IsDefined(boundary)) return 2;
        var pin=WindowsPrivateStorage.InspectPrivateRoot(root);
        WindowsPrivateStorage.PutChunk(root,hash,Bytes,pin,observeBoundary:at=>
        {
            if(at!=boundary)return;
            Console.WriteLine("BOUNDARY:"+at);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        return 3;
    }

    [SupportedOSPlatform("windows")]
    private static void Refused(Func<WindowsPrivateStorage.SealResult> operation)
    {
        try { _ = operation(); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) { return; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Unsafe private seal succeeded.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);
}
