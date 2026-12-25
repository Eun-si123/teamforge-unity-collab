using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class WindowsPrivateStorageProtocolTests
{
    internal static Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return RunOnWindowsAsync();
    }

    internal static async Task RunNodeCrossAsync(string? publishedHelper = null, string? packagedNode = null, string? manifestPin = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        await RunNodeCrossOnWindowsAsync(publishedHelper, packagedNode, manifestPin);
        // Close really stops A. Use a fresh disposable actual packaged
        // fixture so the independent live-health refusal test is retained.
        if (manifestPin is not null)
        {
            await RunNodeCrossOnWindowsAsync(publishedHelper, packagedNode, manifestPin, verifyClose: true);
            // A real owned Coordinator interruption cannot reuse the normal-B
            // fixture: its committed pointer and potential WAL aftermath must
            // remain untouched until the independent assertions finish.
            await RunNodeCrossOnWindowsAsync(publishedHelper, packagedNode, manifestPin, verifyClose: true, verifyPointerKill: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunNodeCrossOnWindowsAsync(string? publishedHelper, string? packagedNode, string? manifestPin, bool verifyClose = false, bool verifyPointerKill = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No current user SID.");
        string root = Path.Combine(Path.GetTempPath(), "teamforge-storage-node-cross-" + Guid.NewGuid().ToString("N"));
        CreateRoot(root, owner);
        try
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "private-storage-helper");
            if (manifestPin is not null)
            {
                // A private native failure is intentionally generic on the
                // wire. Diagnose the known-folder prerequisite directly in
                // this disposable Windows fixture without printing paths or
                // SIDs. The actual package operation still has to succeed.
                try
                {
                    var direct = WindowsPrivateStorage.EnsureAppPrivateRoot();
                    Console.WriteLine("NOTE app-root direct known-folder proof " + (direct.Created ? "created" : "reopened"));
                    if (direct.Created) Directory.Delete(direct.Path, recursive: false);
                }
                catch (UnauthorizedAccessException denied)
                {
                    var reason = System.Text.RegularExpressions.Regex.Match(denied.Message,
                        @"^Private Windows storage is not verified \(([a-z_]+)\)\.$");
                    Console.WriteLine("NOTE app-root direct refusal: " + (reason.Success ? reason.Groups[1].Value : "access_denied"));
                }
                catch (IOException error)
                {
                    Console.WriteLine("NOTE app-root direct IO refusal: " +
                        (error.InnerException is System.ComponentModel.Win32Exception native ? native.NativeErrorCode : error.HResult));
                }
                catch (ArgumentException) { Console.WriteLine("NOTE app-root direct invalid known-folder path"); }
            }
            if (publishedHelper is not null)
            {
                Require(packagedNode is not null && Path.IsPathFullyQualified(packagedNode), "Packaged Node must have an explicit absolute path.");
            }
            var info = new ProcessStartInfo(packagedNode ?? "node")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.ArgumentList.Add(Path.Combine(directory, "windows-private-storage-node-cross.mjs"));
            if (publishedHelper is not null)
            {
                Require(Path.IsPathFullyQualified(publishedHelper), "Published helper must have an explicit absolute path.");
                info.ArgumentList.Add(publishedHelper);
                info.ArgumentList.Add(root);
                info.ArgumentList.Add(manifestPin is null ? "--published" : "--bundle");
                if (manifestPin is not null) info.ArgumentList.Add(manifestPin);
            }
            else
            {
                info.ArgumentList.Add(Path.Combine(directory, "TeamForge.PrivateStorage.exe"));
                info.ArgumentList.Add(root);
            }
            EnvironmentPolicy.Scrub(info.Environment);
            info.Environment.Remove("TEAMFORGE_TEST_CLOSED_A");
            info.Environment.Remove("TEAMFORGE_TEST_POINTER_KILL");
            if (verifyClose) info.Environment["TEAMFORGE_TEST_CLOSED_A"] = "1";
            if (verifyPointerKill) info.Environment["TEAMFORGE_TEST_POINTER_KILL"] = "1";
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Pinned Node fixture did not start.");
            // The close/commit fixtures additionally check two independently
            // signed Guests, real Host shutdown/restart and native recovery.
            // The existing normal-B fixture took 109.5s in a passing run
            // and hit the 120s aggregate limit on another runner. Keep the
            // helper and non-close limits and all operation-level deadlines.
            // The real pointer-kill case now verifies refused nonempty/busy
            // inputs, performs owner-local zero-WAL recovery, then launches B
            // and receives it as a fresh Guest. Prior clean fixture measured
            // 178.3s with the old aggregate limit. Budget these extra native
            // verifications without changing any production IPC deadlines.
            int timeoutSeconds = manifestPin is null ? 60 : verifyClose ? 240 : 120;
            string fixture = verifyPointerKill ? "bundle-pointer-kill" : verifyClose ? "bundle-close" :
                manifestPin is null ? "helper" : "bundle-prepare";
            var elapsed = Stopwatch.StartNew();
            string lastStage = "started";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            Console.WriteLine($"NOTE native storage fixture {fixture} started ({timeoutSeconds}s limit)");
            Task<string> output = ReadFixtureOutputAsync(process.StandardOutput, stage =>
            {
                lastStage = stage;
                Console.WriteLine($"NOTE native storage fixture {fixture} {stage} ({elapsed.Elapsed.TotalSeconds:F1}s)");
            });
            Task<string> errors = process.StandardError.ReadToEndAsync();
            Task exit = process.WaitForExitAsync();
            try
            {
                await Task.WhenAll(output, errors, exit).WaitAsync(deadline.Token);
                string stdout = await output;
                string stderr = await errors;
                if (process.ExitCode != 0) throw new InvalidOperationException("Node/native storage cross test failed: " + stderr);
                Require(stdout.Contains("PASS actual Windows Node to native private storage helper", StringComparison.Ordinal),
                    "Node/native helper proof was missing.");
                if (manifestPin is not null && !verifyClose)
                    Require(stdout.Contains("WINDOWS_NATIVE_REVIEW_PIN:", StringComparison.Ordinal),
                        "Native exact reviewed successor preparation proof was missing.");
                if (verifyPointerKill)
                {
                    Require(stdout.Contains("WINDOWS_NATIVE_POINTER_PROCESS_KILL:", StringComparison.Ordinal),
                        "Native pointer process-kill proof was missing.");
                    Require(stdout.Contains("WINDOWS_NATIVE_ZERO_WAL_PREFLIGHT:", StringComparison.Ordinal),
                        "Native interrupted-generation observation proof was missing.");
                    Require(stdout.Contains("WINDOWS_NATIVE_LOGICAL_ZERO_WAL_PREFLIGHT:", StringComparison.Ordinal),
                        "Immutable signed interrupted-generation logical proof was missing.");
                    Require(stdout.Contains("WINDOWS_NATIVE_ZERO_WAL_RECOVERY:", StringComparison.Ordinal),
                        "Actual zero-WAL recovery proof was missing.");
                    Require(stdout.Contains("WINDOWS_NATIVE_POINTER_RECOVERED_NORMAL_B:", StringComparison.Ordinal),
                        "Recovered B normal Host and fresh Guest proof was missing.");
                }
                Console.WriteLine(stdout.Trim());
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Node/native storage fixture {fixture} exceeded its {timeoutSeconds}s deadline; last observed stage: {lastStage}; exited={process.HasExited}, outputComplete={output.IsCompleted}, errorComplete={errors.IsCompleted}.");
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                // Keep pipes draining while the owned fixture is terminated,
                // but never wait indefinitely for a surviving inherited pipe.
                try { await Task.WhenAll(output, errors, exit).WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException) { Console.WriteLine($"NOTE native storage fixture {fixture} cleanup drain timed out."); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> ReadFixtureOutputAsync(StreamReader reader, Action<string> progress)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is string line)
        {
            output.AppendLine(line);
            // Only known static stage identifiers are streamed; neither
            // arbitrary child output nor paths/identifiers are echoed here.
            string stage = line.Split(':', 2)[0];
            if (stage is "WINDOWS_NATIVE_BEGIN_BUNDLE" or "WINDOWS_NATIVE_BEGIN_CLOSE" or
                "WINDOWS_NATIVE_BEGIN_COMMIT" or "WINDOWS_NATIVE_BEGIN_SYNTHETIC_RECOVERY" or
                "WINDOWS_NATIVE_BEGIN_NORMAL_B" or "WINDOWS_NATIVE_BEGIN_POINTER_RECOVERY" or
                "WINDOWS_NATIVE_MANAGED_ROUTE" or "WINDOWS_NATIVE_REVIEWED_PROTOCOL" or
                "WINDOWS_NATIVE_HOST_HISTORICAL_RECORD" or "WINDOWS_NATIVE_EMPTY_GENERATION" or
                "WINDOWS_NATIVE_MANAGED_CONTENT_DRAFT" or "WINDOWS_NATIVE_MANAGED_GENERATION" or
                "WINDOWS_NATIVE_HOST_PREPARED_B" or "WINDOWS_NATIVE_REVIEW_OBSERVATION" or "WINDOWS_NATIVE_REVIEW_PIN" or
                "WINDOWS_NATIVE_CLOSED_A_RECEIPT" or "WINDOWS_NATIVE_CLEAN_RECONCILIATION" or
                "WINDOWS_NATIVE_NORMAL_B" or "WINDOWS_NATIVE_BLOCKED_B" or
                "WINDOWS_NATIVE_COMMITTED_B_BLOCKED" or "WINDOWS_NATIVE_POINTER_PROCESS_KILL" or
                "WINDOWS_NATIVE_PREPARE_FINAL_HEALTH_REFUSAL" or "WINDOWS_NATIVE_ZERO_WAL_PREFLIGHT" or "WINDOWS_NATIVE_LOGICAL_ZERO_WAL_PREFLIGHT")
                progress(stage);
        }
        return output.ToString();
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunOnWindowsAsync()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No current user SID.");
        string root = Path.Combine(Path.GetTempPath(), "teamforge-storage-pipe-" + Guid.NewGuid().ToString("N"));
        string moved = root + "-old";
        CreateRoot(root, owner);
        try
        {
            VerifyZeroWalObservation(root);
            await using (var helper = new Helper())
            {
                var bytes = "exact private candidate"u8.ToArray();
                string data = Convert.ToBase64String(bytes);
                string stage = "work\\.candidate-" + Guid.NewGuid().ToString("D") + ".tmp";
                async Task<JsonElement> Request(object request, int id, string state)
                {
                    JsonElement reply = await helper.CallAsync(request);
                    Require(reply.GetProperty("v").GetInt32() == 1 && reply.GetProperty("id").GetInt32() == id,
                        "Reply did not correlate.");
                    Require(reply.GetProperty("ok").GetBoolean(), "Expected private storage success.");
                    var result = reply.GetProperty("result");
                    Require(result.GetProperty("state").GetString() == state, "Wrong private storage state.");
                    return result;
                }

                await Request(new { v = 1, id = 1, op = "bind", root }, 1, "bound");
                await Request(new { v = 1, id = 2, op = "createDirectory", path = "work" }, 2, "created");
                await Request(new { v = 1, id = 3, op = "writeStage", path = stage, data }, 3, "staged");
                var loaded = await Request(new { v = 1, id = 4, op = "read", path = stage, maximumBytes = 1024 }, 4, "read");
                Require(Convert.FromBase64String(loaded.GetProperty("data").GetString()!).SequenceEqual(bytes),
                    "Actual helper returned different staging bytes.");
                await Request(new { v = 1, id = 5, op = "seal", path = stage, data, recover = false }, 5, "sealed");
                await Request(new { v = 1, id = 6, op = "seal", path = stage, data, recover = true }, 6, "alreadySealed");
                await Refused(new { v = 1, id = 7, op = "createDirectory", path = "..\\escape" }, 7);
                await Refused(new { v = 1, id = 8, op = "writeStage", path = "work\\candidate.json", data }, 8);
                await Refused(new { v = 1, id = 9, op = "bind", root = moved }, 9);
                loaded = await Request(new { v = 1, id = 10, op = "read", path = "work\\candidate.json", maximumBytes = 1024 }, 10, "read");
                Require(Convert.FromBase64String(loaded.GetProperty("data").GetString()!).SequenceEqual(bytes),
                    "Refused command changed the sealed record.");
                // The helper connection binds actual root identity. Moving
                // the owner-private root and creating another at the same
                // spelling must not redirect a later command.
                Directory.Move(root, moved);
                CreateRoot(root, owner);
                await Refused(new { v = 1, id = 11, op = "createDirectory", path = "unwanted" }, 11);
                Require(!Directory.Exists(Path.Combine(root, "unwanted")), "Root replacement redirected the helper.");
                Require(File.ReadAllBytes(Path.Combine(moved, "work", "candidate.json")).SequenceEqual(bytes),
                    "Previous private root was changed.");
                await helper.FinishAsync(0);

                async Task Refused(object request, int id)
                {
                    var reply = await helper.CallAsync(request);
                    Require(reply.GetProperty("id").GetInt32() == id && !reply.GetProperty("ok").GetBoolean() &&
                        reply.GetProperty("error").GetString() == "private_storage_refused" && !reply.TryGetProperty("result", out _),
                        "Unsafe request did not return a correlated private refusal.");
                }
            }
            // App-root selection accepts no caller path, even before bind.
            // A refused bind leaves the child available for a valid request.
            await using (var helper = new Helper())
            {
                var invalid = await helper.CallAsync(new { v = 1, id = 1, op = "bindAppRoot", root = moved });
                Require(!invalid.GetProperty("ok").GetBoolean() &&
                    invalid.GetProperty("error").GetString() == "private_storage_refused", "App-root bind accepted arbitrary path.");
                var bound = await helper.CallAsync(new { v = 1, id = 2, op = "bind", root });
                Require(bound.GetProperty("ok").GetBoolean(), "Rejected app-root argument contaminated helper state.");
                await helper.FinishAsync(0);
            }
            // Duplicate JSON keys and a replayed request ID are protocol
            // faults, not executable commands. The child must terminate.
            await using (var helper = new Helper())
            {
                var bound = await helper.CallAsync(new { v = 1, id = 1, op = "bind", root });
                Require(bound.GetProperty("ok").GetBoolean(), "Second helper did not bind.");
                await helper.SendRawAsync("{\"v\":1,\"id\":1,\"id\":2,\"op\":\"createDirectory\",\"path\":\"replayed\"}"u8.ToArray());
                await helper.ExpectEofAsync(3);
                Require(!Directory.Exists(Path.Combine(root, "replayed")), "Duplicate/replayed command was executed.");
            }
            await using (var helper = new Helper())
            {
                byte[] header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, 24 * 1024 * 1024 + 1);
                await helper.SendHeaderAsync(header);
                await helper.ExpectEofAsync(3);
            }
            Console.WriteLine("PASS native storage helper executable framing, bound-root replacement, exact seal and refusal");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(moved)) Directory.Delete(moved, recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyZeroWalObservation(string fixture)
    {
        string managed = Path.Combine(fixture, "observation-fixture");
        string descriptor = new('a', 64);
        string generation = Path.Combine(managed, ".teamforge-coordinator", "generations", descriptor);
        Directory.CreateDirectory(generation);
        string main = Path.Combine(generation, "durable-sessions.sqlite");
        byte[] original = "synthetic closed bytes; not SQLite proof"u8.ToArray();
        File.WriteAllBytes(main, original);
        // Do not set the owner on this ordinary SQLite-shaped file: Windows
        // can legitimately use a privileged default owner on elevated hosts.
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No current user SID.");
        var actualOwner = new FileInfo(main).GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        Require(actualOwner is SecurityIdentifier sid && (sid.Equals(owner) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)),
            "Ordinary fixture must have a trusted owner.");
        string wal = main + "-wal", shm = main + "-shm";
        var clean = Observe();
        Require(clean.DatabaseLength == original.Length && clean.WalToken is null && clean.ShmToken is null,
            "Clean generation should yield only a main observation.");
        File.WriteAllBytes(shm, new byte[32768]);
        Refused(); // orphan SHM
        File.WriteAllBytes(wal, []);
        var interrupted = Observe();
        Require(interrupted.WalToken is not null && interrupted.ShmToken is not null && Observe() == interrupted,
            "Zero WAL and exact SHM must have stable observations.");
        File.WriteAllBytes(wal, [1]);
        Refused();
        Require(File.ReadAllBytes(wal).SequenceEqual(new byte[] { 1 }), "Observation modified a nonempty WAL.");
        File.WriteAllBytes(wal, []);
        File.WriteAllBytes(shm, [1]);
        Refused();
        File.WriteAllBytes(shm, new byte[32768]);
        string journal = main + "-journal";
        File.WriteAllBytes(journal, []);
        Refused();
        Require(File.Exists(journal), "Observation removed a journal.");
        File.Delete(journal);
        string unknown = Path.Combine(generation, "unexpected");
        File.WriteAllBytes(unknown, []);
        Refused();
        Require(File.Exists(unknown), "Observation removed an unknown file.");
        File.Delete(unknown);
        var walFile = new FileInfo(wal);
        var originalAcl = walFile.GetAccessControl();
        var modifiedAcl = walFile.GetAccessControl();
        modifiedAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Write, AccessControlType.Allow));
        walFile.SetAccessControl(modifiedAcl);
        try { Refused(); }
        finally { walFile.SetAccessControl(originalAcl); }
        using (var busy = new FileStream(main, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Refused();
        Require(File.ReadAllBytes(main).SequenceEqual(original) && new FileInfo(wal).Length == 0 &&
            new FileInfo(shm).Length == 32768, "Read-only observation modified generation bytes.");
        Console.WriteLine("PASS native zero-WAL eligibility refuses orphan, nonempty, journal, unknown, untrusted ACL and busy files unchanged.");

        WindowsPrivateStorage.ZeroWalInspection Observe() => WindowsPrivateStorage.InspectZeroWalGeneration(managed, descriptor, successor: false);
        void Refused()
        {
            try { _ = Observe(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("Unsafe interrupted generation was observed as eligible.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateRoot(string root, SecurityIdentifier owner)
    {
        var acl = new DirectorySecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(acl);
    }

    private sealed class Helper : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Stream input;
        private readonly Stream output;
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));

        internal Helper()
        {
            string executable = Path.Combine(AppContext.BaseDirectory, "private-storage-helper", "TeamForge.PrivateStorage.exe");
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            EnvironmentPolicy.Scrub(info.Environment);
            process = Process.Start(info) ?? throw new InvalidOperationException("Native private storage helper did not start.");
            input = process.StandardInput.BaseStream;
            output = process.StandardOutput.BaseStream;
        }

        internal async Task<JsonElement> CallAsync(object request)
        {
            await SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(request));
            byte[] header = new byte[4];
            await output.ReadExactlyAsync(header, deadline.Token);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            Require(size is > 0 and <= 24 * 1024 * 1024, "Invalid actual helper response length.");
            byte[] bytes = new byte[size];
            await output.ReadExactlyAsync(bytes, deadline.Token);
            using var decoded = JsonDocument.Parse(bytes);
            return decoded.RootElement.Clone();
        }

        internal async Task SendRawAsync(byte[] bytes)
        {
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await input.WriteAsync(header, deadline.Token);
            await input.WriteAsync(bytes, deadline.Token);
            await input.FlushAsync(deadline.Token);
        }

        internal async Task SendHeaderAsync(byte[] bytes)
        {
            await input.WriteAsync(bytes, deadline.Token);
            await input.FlushAsync(deadline.Token);
        }

        internal async Task ExpectEofAsync(int expectedCode)
        {
            byte[] one = new byte[1];
            Require(await output.ReadAsync(one, deadline.Token) == 0, "Protocol fault emitted unexpected bytes.");
            await FinishAsync(expectedCode);
        }

        internal async Task FinishAsync(int expectedCode)
        {
            input.Close();
            await process.WaitForExitAsync(deadline.Token);
            string diagnostics = await process.StandardError.ReadToEndAsync(deadline.Token);
            Require(process.ExitCode == expectedCode && diagnostics.Length == 0,
                $"Unexpected helper exit {process.ExitCode} (expected {expectedCode}).");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            finally { process.Dispose(); deadline.Dispose(); }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
