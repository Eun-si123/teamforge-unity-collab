using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class ExecutionAliasMarkerTests
{
    private const string MarkerName = ".teamforge-path-root.json";
    private const string ValidNonce = "0123456789abcdef0123456789abcdef";

    public static Task ValidMarkerAsync()
    {
        foreach (var nonce in new[] { ValidNonce, ValidNonce.ToUpperInvariant() })
        {
            using var fixture = new Fixture(Marker(nonce));
            ValidateRoot(fixture.AliasRoot);
            fixture.AssertUnchanged();
        }
        return Task.CompletedTask;
    }

    public static Task MissingNonceAsync() => AssertRejectedAsync(JsonSerializer.Serialize(new
    {
        SchemaVersion = 1, Kind = "teamforge-execution-alias-root", CreatedAtUtc = DateTimeOffset.UtcNow,
    }));

    public static Task NullNonceAsync() => AssertRejectedAsync(Marker(null));
    public static Task MalformedJsonAsync() => AssertRejectedAsync("{public malformed marker");

    public static async Task WrongTypesAsync()
    {
        foreach (var json in new[]
        {
            "[]", "\"public scalar marker\"",
            Marker(123), Marker(ValidNonce).Replace("\"SchemaVersion\":1", "\"SchemaVersion\":\"1\"", StringComparison.Ordinal),
            Marker(ValidNonce).Replace("\"Kind\":\"teamforge-execution-alias-root\"", "\"Kind\":123", StringComparison.Ordinal),
        }) await AssertRejectedAsync(json);
    }

    public static async Task SemanticFailuresAsync()
    {
        foreach (var json in new[]
        {
            "null", Marker("short"), Marker(new string('z', 32)),
            Marker(ValidNonce).Replace("teamforge-execution-alias-root", "unrelated-owner", StringComparison.Ordinal),
            Marker(ValidNonce).Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2", StringComparison.Ordinal),
            Marker(ValidNonce, DateTimeOffset.UtcNow.AddHours(1)),
        }) await AssertRejectedAsync(json);
    }

    public static Task NewAndUnrelatedRootAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "teamforge-marker-create-" + Guid.NewGuid().ToString("N"));
        try
        {
            var newRoot = Path.Combine(scratch, "new-aliases");
            ValidateRoot(newRoot);
            var marker = Path.Combine(newRoot, MarkerName);
            var original = File.ReadAllBytes(marker);
            ValidateRoot(newRoot);
            Require(original.SequenceEqual(File.ReadAllBytes(marker)), "Valid new ownership marker was rewritten.");

            var unrelated = Path.Combine(scratch, "unrelated");
            Directory.CreateDirectory(unrelated);
            var sentinel = Path.Combine(unrelated, "public-sentinel.txt");
            File.WriteAllText(sentinel, "public unrelated contents");
            ExpectInvalidData(() => ValidateRoot(unrelated));
            Require(!File.Exists(Path.Combine(unrelated, MarkerName)), "Unrelated directory was silently claimed.");
            Require(File.ReadAllText(sentinel) == "public unrelated contents", "Unrelated directory contents changed.");
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
        return Task.CompletedTask;
    }

    public static async Task RootPublicationFailureAndCompetitionAsync()
    {
        await CanonicalWithoutUsableAliasRootAsync();

        // A refusal before any root is staged should name the failing side,
        // including mixed-volume cases that Linux cannot create natively.
        var aliasUnsupported = new ExecutionAliasUnavailableException(true, false).Message;
        Require(aliasUnsupported.StartsWith("The execution alias drive", StringComparison.Ordinal),
            "Unsupported alias drive was not distinguished from the verified Active project drive.");
        Require(aliasUnsupported.Contains("Choose a shorter Projects folder in Launcher", StringComparison.Ordinal),
            "Unsupported alias drive did not explain how to avoid needing an alias.");
        var activeUnsupported = new ExecutionAliasUnavailableException(false, true).Message;
        Require(activeUnsupported.StartsWith("The verified Active project drive", StringComparison.Ordinal),
            "Unsupported Active drive was not distinguished from the alias drive.");
        Require(activeUnsupported.Contains("on a local fixed NTFS or ReFS drive", StringComparison.Ordinal),
            "Unsupported Active drive did not explain where to receive again.");
        var bothUnsupported = new ExecutionAliasUnavailableException(false, false).Message;
        Require(bothUnsupported.Contains("Neither the verified Active project drive nor the execution alias drive", StringComparison.Ordinal),
            "The launch failure did not identify both unsupported drives.");
        foreach (var detail in new[] { aliasUnsupported, activeUnsupported, bothUnsupported })
            Require(detail.Contains("receive the project again. Leave the existing files untouched.", StringComparison.Ordinal),
                "Unsafe reuse or cleanup was suggested instead of recovering into a new Projects folder.");

        var scratch = Path.Combine(Path.GetTempPath(), "teamforge-root-publication-" + Guid.NewGuid().ToString("N"));
        try
        {
            var root = Path.Combine(scratch, "aliases");
            string? failedStage = null;
            try
            {
                ExecutionAliasManager.EnsureOwnedRootWithWriter(root, (marker, _) =>
                {
                    failedStage = Path.GetDirectoryName(marker);
                    File.WriteAllText(marker, "{public partial marker");
                    throw new IOException("public injected marker write failure");
                });
                throw new InvalidOperationException("Injected failure was ignored.");
            }
            catch (IOException exception) when (exception.Message == "public injected marker write failure") { }
            Require(!Directory.Exists(root), "Failed marker write occupied the final root.");
            Require(failedStage is not null && Directory.Exists(failedStage), "Ambiguous staging data was removed.");
            ValidateRoot(root);
            var original = File.ReadAllBytes(Path.Combine(root, MarkerName));
            ValidateRoot(root);
            Require(original.SequenceEqual(File.ReadAllBytes(Path.Combine(root, MarkerName))), "Retry rewrote valid marker.");

            var foreign = Path.Combine(scratch, "foreign");
            var sentinel = Path.Combine(foreign, "public-sentinel.txt");
            ExpectInvalidData(() => ExecutionAliasManager.EnsureOwnedRootWithWriter(foreign, (marker, record) =>
            {
                File.WriteAllText(marker, JsonSerializer.Serialize(record));
                Directory.CreateDirectory(foreign);
                File.WriteAllText(sentinel, "public competing directory");
            }));
            Require(!File.Exists(Path.Combine(foreign, MarkerName)), "Competing unrelated root was claimed.");
            Require(File.ReadAllText(sentinel) == "public competing directory", "Competing directory was modified.");

            var shared = Path.Combine(scratch, "shared");
            using var barrier = new Barrier(2);
            byte[]? first = null;
            var gate = new object();
            void Publish()
            {
                ExecutionAliasManager.EnsureOwnedRootWithWriter(shared, (marker, record) =>
                {
                    File.WriteAllText(marker, JsonSerializer.Serialize(record));
                    Require(barrier.SignalAndWait(TimeSpan.FromSeconds(10)), "Concurrent root fixture did not rendezvous.");
                });
                var published = File.ReadAllBytes(Path.Combine(shared, MarkerName));
                lock (gate)
                {
                    if (first is null) first = published;
                    else Require(first.SequenceEqual(published), "Concurrent preparations changed the published root identity.");
                }
            }
            await Task.WhenAll(Task.Run(Publish), Task.Run(Publish));
            ValidateRoot(shared);
            Require(first is not null && first.SequenceEqual(File.ReadAllBytes(Path.Combine(shared, MarkerName))), "Root identity did not remain stable.");
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }

        AliasSidecarStagingFailureAndCompetition();
    }

    private static async Task CanonicalWithoutUsableAliasRootAsync()
    {
        const string uuid = "123e4567-e89b-42d3-a456-426614174000";
        const string version = "6000.0.65f1";
        const string relativeAliasRoot = "relative-alias-fixture";
        var root = Directory.CreateTempSubdirectory("tf").FullName;
        try
        {
            var active = Directory.CreateDirectory(Path.Combine(root, "A")).FullName;
            Require(!PathBudgetAnalyzer.AssessActivePath(active).HighRisk, "Fixture requires a canonical path.");
            var manifest = new string('a', 64);
            var received = new VerifiedActiveProject(root, active, version, Path.Combine(root, "handoff.json"), manifest,
                launcherStateRoot: root, projectUuid: uuid, baselineRevision: 3, manifestSha256: manifest);
            var reopened = new VerifiedExistingProject(root, active, version, uuid, 3, manifest);
            var unusedAliasRoot = Path.Combine(root, "unused-alias");
            var withCacheHint = await UnityPathStrategy.PrepareAsync(reopened, unusedAliasRoot);
            Require(withCacheHint.CacheRoot == Path.Combine(unusedAliasRoot, "cache"),
                "An ordinary canonical result no longer retains the configured cache hint.");

            var newActive = await UnityPathStrategy.PrepareAsync(received, relativeAliasRoot);
            var existingActive = await UnityPathStrategy.PrepareAsync(reopened, Path.GetPathRoot(root));
            foreach (var prepared in new[] { newActive, existingActive })
            {
                Require(prepared.Strategy == PathStrategy.Canonical && prepared.UnityVisiblePath == active &&
                    prepared.Alias is null && prepared.CacheRoot.Length == 0,
                    "An unused invalid alias must not prevent a normal canonical launch or set a cache override.");
                prepared.VerifyImmediatelyBeforeLaunch();
            }
            var editor = new VerifiedUnityEditor(Path.Combine(root, "Unity.exe"), version);
            var launchingReceived = UnityLaunchPolicy.CreateUnityOpenStartInfo(editor, received, preparedPath: newActive);
            var launchingExisting = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, reopened, existingActive);
            var launchingWithCacheHint = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, reopened, withCacheHint);
            foreach (var info in new[] { launchingReceived, launchingExisting, launchingWithCacheHint })
            {
                Require(info.ArgumentList.SequenceEqual(new[] { "-projectPath", active }),
                    "Canonical startup must use the verified Active path.");
                foreach (var variable in new[] { "UPM_CACHE_ROOT", "UPM_NPM_CACHE_PATH", "UPM_GIT_LFS_CACHE_PATH" })
                {
                    info.Environment.TryGetValue(variable, out var value);
                    Require(value == Environment.GetEnvironmentVariable(variable),
                        "Canonical startup must leave inherited Unity cache locations unchanged.");
                }
            }
            Require(launchingReceived.Environment["TEAMFORGE_GUEST_HANDOFF_PATH"] == received.HandoffPath &&
                !launchingExisting.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"),
                "Only first launch forwards the prepared Guest handoff.");
            Require(!Directory.Exists(unusedAliasRoot), "Canonical preparation created an unused cache root.");

            var longPath = Directory.CreateDirectory(Path.Combine(root, new string('d', 112))).FullName;
            Require(PathBudgetAnalyzer.AssessActivePath(longPath).HighRisk, "Fixture requires a HighRisk path.");
            var needsAlias = new VerifiedExistingProject(root, longPath, version, uuid, 3, manifest);
            try
            {
                await UnityPathStrategy.PrepareAsync(needsAlias, relativeAliasRoot);
                throw new InvalidOperationException("A project requiring an alias accepted an invalid alias root.");
            }
            catch (InvalidDataException error) when (error.Message == "Execution alias root must be an absolute path.") { }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void AliasSidecarStagingFailureAndCompetition()
    {
        // Use ordinary sibling directories for the two-rename seam. No junction
        // or user/Active path is deleted, and native junction CI stays separate.
        using var fixture = new Fixture(Marker(ValidNonce));
        var root = fixture.AliasRoot;
        var final = Path.Combine(root, "alias");
        var attempt = Path.Combine(root, "first-stage");
        Directory.CreateDirectory(attempt);
        var sidecar = final + ".owner.json";
        var record = new ExecutionAliasRecord(1, ValidNonce, final, fixture.Target,
            "123e4567-e89b-42d3-a456-426614174000", 1, new string('a', 64),
            0xA0000003, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "active");
        try
        {
            ExecutionAliasManager.PublishPreparedAlias(attempt, final, record, (path, _) =>
            {
                File.WriteAllText(path, "{public partial marker");
                throw new IOException("public staged sidecar failure");
            });
            throw new InvalidOperationException("A staged write failure was ignored.");
        }
        catch (IOException exception) when (exception.Message == "public staged sidecar failure") { }
        Require(!Directory.Exists(final) && !File.Exists(sidecar), "Sidecar write failure occupied the final alias.");
        Require(Directory.Exists(attempt) && File.Exists(attempt + ".owner.json"), "Failed stage was removed or published.");

        var malformed = Path.Combine(root, "malformed-stage");
        Directory.CreateDirectory(malformed);
        ExpectInvalidData(() => ExecutionAliasManager.PublishPreparedAlias(malformed, final, record, (path, _) =>
            File.WriteAllText(path, "{public malformed owner record")));
        Require(!Directory.Exists(final) && !File.Exists(sidecar), "Malformed staged record occupied the final alias.");
        Require(File.ReadAllText(malformed + ".owner.json") == "{public malformed owner record", "Malformed staging data was altered.");

        var mismatched = Path.Combine(root, "mismatched-stage");
        Directory.CreateDirectory(mismatched);
        ExpectInvalidData(() => ExecutionAliasManager.PublishPreparedAlias(mismatched, final, record, (path, owner) =>
            File.WriteAllText(path, JsonSerializer.Serialize(owner with { Revision = owner.Revision + 1 }))));
        Require(!Directory.Exists(final) && !File.Exists(sidecar), "A mismatched owner record occupied the final alias.");

        var retry = Path.Combine(root, "retry-stage");
        Directory.CreateDirectory(retry);
        ExecutionAliasManager.PublishPreparedAlias(retry, final, record);
        Require(Directory.Exists(final) && !Directory.Exists(retry), "Healthy retry did not publish the alias.");
        Require(File.Exists(sidecar) && !File.Exists(retry + ".owner.json"), "Healthy retry did not move its owner record.");

        var foreignFinal = Path.Combine(root, "foreign-alias");
        var foreignRecord = foreignFinal + ".owner.json";
        var competitorStage = Path.Combine(root, "competing-stage");
        Directory.CreateDirectory(competitorStage);
        File.WriteAllText(foreignRecord, "public competing record");
        try
        {
            ExecutionAliasManager.PublishPreparedAlias(competitorStage, foreignFinal,
                record with { AliasPath = foreignFinal });
            throw new InvalidOperationException("A foreign marker was replaced.");
        }
        catch (IOException) { }
        Require(File.ReadAllText(foreignRecord) == "public competing record", "Foreign sidecar was altered.");
        Require(File.Exists(competitorStage + ".owner.json"), "Second rename failure discarded the staged record.");
        Require(Directory.Exists(foreignFinal), "The incomplete final alias was silently removed.");
        fixture.AssertUnchanged(expectNoAliasEntries: false);
    }

    public static Task ValidOwnerRecordAsync()
    {
        using var fixture = new Fixture(Marker(ValidNonce));
        var owner = Path.Combine(fixture.AliasRoot, "public.owner.json");
        File.WriteAllText(owner, OwnerRecord(fixture.AliasRoot, fixture.Target, ValidNonce));
        var original = File.ReadAllBytes(owner);
        Require(InvokePrivate("ReadRecord", owner) is not null, "Valid ownership record was not read.");
        Require(original.SequenceEqual(File.ReadAllBytes(owner)), "Valid ownership record was rewritten.");
        File.Delete(owner);
        fixture.AssertUnchanged();
        return Task.CompletedTask;
    }

    public static async Task MalformedOwnerJsonAsync()
    {
        await AssertOwnerRejectedAsync((_, _) => "{public malformed owner record");
        await AssertExistingAliasRecoveryGuidanceAsync((_, _) => null);
        await AssertExistingAliasRecoveryGuidanceAsync((alias, target) =>
            OwnerRecord(alias + "-different-path", target, ValidNonce));
        if (OperatingSystem.IsWindows())
            await AssertExistingAliasRecoveryGuidanceAsync((alias, target) => OwnerRecord(alias, target, ValidNonce));
    }

    private static async Task AssertExistingAliasRecoveryGuidanceAsync(Func<string, string, string?> createJson)
    {
        using var fixture = new Fixture(Marker(ValidNonce));
        var identity = new ExecutionAliasIdentity("123e4567-e89b-42d3-a456-426614174000", 1, new string('a', 64));
        var alias = Path.Combine(fixture.AliasRoot, PathAliasAllocator.Allocate(
            identity.ProjectUuid, identity.Revision, identity.ManifestSha256, Array.Empty<string>()));
        Directory.CreateDirectory(alias);
        var sentinel = Path.Combine(alias, "public-foreign-entry.txt");
        File.WriteAllText(sentinel, "foreign alias data");
        var owner = alias + ".owner.json";
        var json = createJson(alias, fixture.Target);
        if (json is not null) File.WriteAllText(owner, json);

        try
        {
            if (OperatingSystem.IsWindows())
                await ExpectAliasRecoveryGuidanceAsync(() => ExecutionAliasManager.PrepareAsync(fixture.AliasRoot, fixture.Target, identity));
            else
                ExpectAliasRecoveryGuidance(() => InvokePrivate("ReadVerifiedExistingRecord", alias));

            Require(File.ReadAllText(sentinel) == "foreign alias data", "An unverifiable alias was modified.");
            Require(File.Exists(owner) == (json is not null), "Existing marker presence changed.");
            if (json is not null) Require(File.ReadAllText(owner) == json, "Existing sidecar was rewritten.");
            Require(Directory.EnumerateFileSystemEntries(alias).SequenceEqual(new[] { sentinel }),
                "Retry wrote to an unverifiable alias.");
            Require(Directory.EnumerateFileSystemEntries(fixture.AliasRoot).Count() == (json is not null ? 3 : 2),
                "Retry created an alternate alias or ownership record.");
            fixture.AssertUnchanged(expectNoAliasEntries: false);
        }
        finally
        {
            if (json is not null) File.Delete(owner);
            File.Delete(sentinel);
            Directory.Delete(alias);
        }
    }

    public static async Task InvalidOwnerFieldsAsync()
    {
        foreach (var field in new[] { "alias", "target", "nonce" })
        foreach (var value in new string?[] { null, "", " " })
            await AssertOwnerRejectedAsync((alias, target) => OwnerRecord(
                field == "alias" ? value : alias,
                field == "target" ? value : target,
                field == "nonce" ? value : ValidNonce));
        await AssertOwnerRejectedAsync((alias, target) => OwnerRecord(alias, target, new string('z', 32)));
        foreach (var field in new[] { "alias", "target" })
        foreach (var value in new[] { "public-relative-path", Path.GetTempPath() + "public\0path" })
            await AssertOwnerRejectedAsync((alias, target) => OwnerRecord(
                field == "alias" ? value : alias, field == "target" ? value : target, ValidNonce));
    }

    public static async Task WrongOwnerTypesAsync()
    {
        await AssertOwnerRejectedAsync((_, _) => "[]");
        await AssertOwnerRejectedAsync((_, target) => OwnerRecord(123, target, ValidNonce));
        await AssertOwnerRejectedAsync((alias, _) => OwnerRecord(alias, false, ValidNonce));
        await AssertOwnerRejectedAsync((alias, target) => OwnerRecord(alias, target, 123));
    }

    private static async Task AssertOwnerRejectedAsync(Func<string, string, string> createJson)
    {
        using var fixture = new Fixture(Marker(ValidNonce));
        var identity = new ExecutionAliasIdentity("123e4567-e89b-42d3-a456-426614174000", 1, new string('a', 64));
        var alias = Path.Combine(fixture.AliasRoot, PathAliasAllocator.Allocate(
            identity.ProjectUuid, identity.Revision, identity.ManifestSha256, Array.Empty<string>()));
        // An existing plain directory exercises owner parsing before native
        // junction inspection. Invalid records must never cause it to be replaced.
        Directory.CreateDirectory(alias);
        var owner = alias + ".owner.json";
        File.WriteAllText(owner, createJson(alias, fixture.Target));
        var original = File.ReadAllBytes(owner);
        try
        {
            // Prove the reader rejects the malformed record itself, before a
            // plain directory could be rejected by the later junction check.
            ExpectInvalidData(() => InvokePrivate("ReadRecord", owner));
            if (OperatingSystem.IsWindows())
                await ExpectAliasRecoveryGuidanceAsync(() => ExecutionAliasManager.PrepareAsync(fixture.AliasRoot, fixture.Target, identity));
            else
                ExpectAliasRecoveryGuidance(() => InvokePrivate("ReadVerifiedExistingRecord", alias));
        }
        finally
        {
            Require(original.SequenceEqual(File.ReadAllBytes(owner)), "Invalid owner record was overwritten.");
            Require(Directory.Exists(alias) && !Directory.EnumerateFileSystemEntries(alias).Any(), "Existing alias directory was replaced or modified.");
            File.Delete(owner);
            Directory.Delete(alias);
            fixture.AssertUnchanged();
        }
    }

    private static string OwnerRecord(object? alias, object? target, object? nonce) => JsonSerializer.Serialize(new
    {
        SchemaVersion = 1, Nonce = nonce, AliasPath = alias, CanonicalTarget = target,
        ProjectUuid = "123e4567-e89b-42d3-a456-426614174000", Revision = 1, ManifestSha256 = new string('a', 64),
        ReparseTag = 0xA0000003u, CreatedAtUtc = DateTimeOffset.UtcNow,
        LastVerifiedAtUtc = DateTimeOffset.UtcNow, LifecycleState = "active",
    });

    private static async Task AssertRejectedAsync(string json)
    {
        using var fixture = new Fixture(json);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Exercise the real public entry point on Windows. Invalid root
                // metadata must fail before any junction or ownership is created.
                var identity = new ExecutionAliasIdentity("123e4567-e89b-42d3-a456-426614174000", 1, new string('a', 64));
                try
                {
                    await ExecutionAliasManager.PrepareAsync(fixture.AliasRoot, fixture.Target, identity);
                    throw new InvalidOperationException("Invalid marker was accepted by PrepareAsync.");
                }
                catch (InvalidDataException) { }
            }
            else ExpectInvalidData(() => ValidateRoot(fixture.AliasRoot));
        }
        finally { fixture.AssertUnchanged(); }
    }

    private static string Marker(object? nonce, DateTimeOffset? created = null) => JsonSerializer.Serialize(new
    {
        SchemaVersion = 1, Kind = "teamforge-execution-alias-root", Nonce = nonce,
        CreatedAtUtc = created ?? DateTimeOffset.UtcNow,
    });

    private static void ValidateRoot(string root)
    {
        // This filesystem-only private seam permits the same production marker
        // validation on non-Windows hosts without exposing a new product API.
        InvokePrivate("EnsureOwnedRoot", root);
    }

    private static object? InvokePrivate(string name, string path)
    {
        var method = typeof(ExecutionAliasManager).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        try { return method.Invoke(null, new object[] { path }); }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    private static void ExpectAliasRecoveryGuidance(Action action) =>
        ExpectAliasRecoveryGuidanceAsync(() =>
        {
            action();
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();

    private static async Task ExpectAliasRecoveryGuidanceAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException error)
        {
            Require(error.InnerException is not null &&
                error.Message.Contains("shorter Projects folder", StringComparison.Ordinal) &&
                error.Message.Contains("Leave the existing files untouched", StringComparison.Ordinal) &&
                !error.Message.Contains("another alias root", StringComparison.Ordinal),
                "Missing safe guidance for an unverifiable alias.");
            return;
        }
        throw new InvalidOperationException("An unverifiable alias was accepted.");
    }

    private static void ExpectInvalidData(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid ownership metadata was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _scratch = Path.Combine(Path.GetTempPath(), "teamforge-marker-negative-" + Guid.NewGuid().ToString("N"));
        private readonly string _marker;
        private readonly byte[] _originalMarker;
        public string AliasRoot { get; }
        public string Target { get; }

        public Fixture(string json)
        {
            AliasRoot = Path.Combine(_scratch, "aliases");
            Target = Path.Combine(_scratch, "target");
            Directory.CreateDirectory(AliasRoot);
            Directory.CreateDirectory(Target);
            _marker = Path.Combine(AliasRoot, MarkerName);
            File.WriteAllText(_marker, json);
            _originalMarker = File.ReadAllBytes(_marker);
            File.WriteAllText(Path.Combine(Target, "public-sentinel.txt"), "public unchanged project contents");
        }

        public void AssertUnchanged(bool expectNoAliasEntries = true)
        {
            Require(_originalMarker.SequenceEqual(File.ReadAllBytes(_marker)), "Invalid ownership marker was overwritten.");
            if (expectNoAliasEntries)
                Require(Directory.EnumerateFileSystemEntries(AliasRoot).Count() == 1, "Validation created an execution alias or extra owner file.");
            Require(Directory.EnumerateFileSystemEntries(Target).Count() == 1, "Validation changed the project directory.");
            Require(File.ReadAllText(Path.Combine(Target, "public-sentinel.txt")) == "public unchanged project contents", "Validation modified project contents.");
        }

        public void Dispose() => Directory.Delete(_scratch, recursive: true);
    }
}
