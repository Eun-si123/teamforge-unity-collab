using System.Text;
using System.Text.Json;
using TeamForge.Launcher.Core;

if (args is ["--signed-activation-cross", var managedRoot, var stateRoot])
{
    await SignedActivationCrossTests.RunAsync(managedRoot, stateRoot);
    return;
}
if (args is ["--private-activation-cross", var privateManagedRoot, var privateStateRoot])
{
    await SignedActivationCrossTests.RunAsync(privateManagedRoot, privateStateRoot, privateTransition: true);
    return;
}
if (Environment.GetEnvironmentVariable("TF_SIGNED_CROSS_CHILD") is not null)
{
    Environment.ExitCode = args is ["-projectPath", var crossPath]
        ? await SignedActivationCrossTests.RunChildAsync(crossPath) : 19;
    return;
}

if (args is ["--startup-reservation-child"])
{
    Environment.ExitCode = await Console.In.ReadLineAsync() == "exit" ? 0 : 3;
    return;
}

if (args is ["--activation-lock-fixture", var activationFixtureRoot])
{
    Environment.ExitCode = await WindowsActivationLockTests.RunChildAsync(activationFixtureRoot);
    return;
}

if (args is ["--private-storage-node-cross"])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native Windows storage semantics are required.");
    await WindowsPrivateStorageProtocolTests.RunNodeCrossAsync();
    await WindowsActivationLockTests.RunNodeCrossAsync();
    await GuestStartupReservationTests.RunNativeAsync();
    return;
}

if (args is ["--private-storage-node-cross-published", var publishedHelper, var packagedNode])
{
    await WindowsPrivateStorageProtocolTests.RunNodeCrossAsync(publishedHelper, packagedNode);
    return;
}

if (args is ["--private-storage-node-cross-bundle", var packageRuntime, var bundleNode, var manifestPin])
{
    await WindowsPrivateStorageProtocolTests.RunNodeCrossAsync(packageRuntime, bundleNode, manifestPin);
    return;
}

if (args is ["--reviewed-record-crash-fixture", var ordinaryRoot, var ordinaryKind, var ordinaryPoint])
{
    Environment.ExitCode = WindowsPrivateStorageSealTests.RunOrdinaryChild(ordinaryRoot, ordinaryKind, ordinaryPoint);
    return;
}

if (args is ["--private-chunk-crash-fixture",var chunkRoot,var chunkHash,var chunkPoint])
{
    Environment.ExitCode=WindowsPrivateStorageSealTests.RunChunkChild(chunkRoot,chunkHash,chunkPoint);
    return;
}
if (args is ["--private-seal-crash-fixture", var sealRoot, var sealStage, var sealPoint])
{
    Environment.ExitCode = WindowsPrivateStorageSealTests.RunChild(sealRoot, sealStage, sealPoint);
    return;
}

if (args is ["--bridge-fixture", var bridgeMode])
{
    Environment.ExitCode = await BridgeClientTests.RunChildAsync(bridgeMode);
    return;
}

if (args is ["--version-probe-fixture", var probeMode, var probeRoot])
{
    Environment.ExitCode = await VersionProbeTests.RunChildAsync(probeMode, probeRoot);
    return;
}

var tests = new List<(string Name, Func<Task> Run)>
{
    ("a folder that OneDrive keeps is told from a link", CloudFolderTests.RunAsync),
    ("versions received before are counted, and only the user deletes them", EarlierProjectsTests.RunAsync),
    ("each failure is there in Korean, with the same to do", LanguageTests.EachFailureIsThereInKorean),
    ("local Package recovery messages are specific in both languages", LanguageTests.RecoveryPackageMessagesAreInKorean),
    ("each text of the windows is in the table of Korean texts", LanguageTests.EachTextOfTheWindowsIsInTheTable),
    ("progress and the question of trust say the same in Korean", LanguageTests.ProgressAndTrustSayTheSameInKorean),
    ("Host package is verified against its compiled inventory before use", HostPackageInventoryTests.PinnedPackageAsync),
    ("Host install preserves dependencies and refuses changed projects", HostPackageInstallTests.TransactionAsync),
    ("Windows private storage checks exclusive owner staging, native reads, links and ACLs", WindowsPrivateStorageReaderTests.RunAsync),
    ("Windows private checkpoint seal survives real process termination and refuses occupied names", WindowsPrivateStorageSealTests.RunAsync),
    ("Windows native storage executable speaks bounded private root-pinned protocol", WindowsPrivateStorageProtocolTests.RunAsync),
    ("bridge healthy responses remain usable", BridgeClientTests.HealthyAsync),
    ("bridge rejects uncorrelated oversized Guest requests before write", BridgeClientTests.RequestFrameBudgetAsync),
    ("bridge malformed response rejects current and future requests", BridgeClientTests.MalformedAsync),
    ("bridge oversized response rejects current and future requests", BridgeClientTests.OversizedAsync),
    ("bridge caps multibyte stdout before a newline arrives", BridgeClientTests.UnterminatedUnicodeAsync),
    ("bridge rejects malformed UTF-8 within a correlated response", BridgeClientTests.InvalidUtf8Async),
    ("bridge accepts the exact UTF-8 response budget with CRLF", BridgeClientTests.ExactResponseBudgetAsync),
    ("bridge drains private stderr bursts and reports one notice", BridgeClientTests.StderrBurstAsync),
    ("bridge stdout EOF rejects requests while child remains alive", BridgeClientTests.EofAsync),
    ("bridge exited child rejects subsequent requests", BridgeClientTests.ExitedAsync),
    ("bridge terminal failure releases queued writers", BridgeClientTests.QueuedWriterAsync),
    ("bridge caller cancellation preserves healthy reuse", BridgeClientTests.CallerCancellationAsync),
    ("bridge read-only cancel drains started frame and preserves retry", BridgeClientTests.CancelReadOnlyInspectionDuringFrameAsync),
    ("bridge stalled read-only frame still retires uncertain transport", BridgeClientTests.StalledInspectionFrameStillRetiresTransportAsync),
    ("bridge shutdown retires pending and queued requests", BridgeClientTests.ShutdownPendingAsync),
    ("bridge interrupted frame retires transport", BridgeClientTests.InterruptedFrameAsync),
    ("bridge cancellation retires a backpressured OS pipe", BridgeClientTests.PipeBackpressureCancellationAsync),
    ("known folder defaults", TestKnownFoldersAsync),
    ("last opened project is a compatible path-only local preference", TestLastOpenedProjectPreferenceAsync),
    ("unconfirmed Unity startup recovery never offers an ordinary relaunch", TestUnresolvedStartupRecoveryPresentationAsync),
    ("remembered launch commit keeps final selected revision and startup reservation under the activation lease", RememberedLaunchCommitTests.RunAsync),
    ("startup receipt accepts only a complete exact locally bound process identity", GuestStartupReservationTests.RunRecordAsync),
    ("launcher uses the known profile when Documents is unavailable", TestMissingDocumentsDefaultsAsync),
    ("environment scrub", TestEnvironmentScrubAsync),
    ("opt-in one-paste share parser accepts only bounded signed invite envelope", TestGuestShareEnvelopeAsync),
    ("path containment boundary", TestPathContainmentAsync),
    ("destination rejects Launcher subtrees", TestDestinationPolicyAsync),
    ("destination rejects UNC and device roots", TestDestinationAliasPolicyAsync),
    ("trust contract shows publisher mismatch", TestTrustContractAsync),
    ("project update review bounds signed revision metadata and safely presents changed files", TestProjectUpdateReviewAsync),
    ("declining Publisher approval gives a safe recovery distinct from declining an update", TestDeclinedPublisherRecoveryAsync),
    ("missing published baseline offers a normal retry without replacing a verified project", TestBaselineUnavailableRecoveryAsync),
    ("verified runtime and process policy", TestRuntimeAndProcessPolicyAsync),
    ("runtime tamper rejected", TestRuntimeTamperAsync),
    ("runtime extra file rejected", TestRuntimeExtraFileAsync),
    ("separate saved copy checks exact selected revision and committed report", SavedProjectCopyResultTests.DecodeAsync),
    ("detached recovery result validates the local folder and strict counts", SavedWorkRecoveryResultTests.DetachedResultAsync),
    ("saved revision list binds selection to exact Project and descriptor identities", SavedWorkRecoveryResultTests.RevisionListAsync),
    ("verified Active and handoff", TestVerifiedActiveAsync),
    ("shared golden Project identity survives verified local handoff and offline reopen", TestGoldenHandoffCompatibilityAsync),
    ("signed Active revision follows Project Peer safe integer bounds", TestActiveRevisionCompatibilityAsync),
    ("already verified Active still requires the exact Editor patch in both launch paths", TestExactEditorPatchCompatibilityAsync),
    ("receive and reopen refuse ambiguous ProjectVersion editor markers", TestAmbiguousEditorMarkerAsync),
    ("Active and handoff accept Project Peer UUID versions with unchanged identity checks", ProjectUuidCompatibilityTests.PeerUuidVersionsAsync),
    ("Active path shape rejected", TestActiveShapeRejectedAsync),
    ("Active root escape rejected", TestActiveEscapeRejectedAsync),
    ("handoff escape rejected", TestHandoffEscapeRejectedAsync),
    ("handoff tamper rejected", TestHandoffTamperRejectedAsync),
    ("stale verified handoff safely refreshed", TestStaleHandoffRefreshAsync),
    ("refresh rejects post-validation tamper", TestRefreshTamperRejectedAsync),
    ("refresh rejects future source timestamp", TestRefreshFutureTimestampRejectedAsync),
    ("refresh cleanup fails closed when source cannot retire", TestRefreshRetirementFailureAsync),
    ("Unity ArgumentList and environment", TestUnityStartInfoAsync),
    ("Unity version capability mismatch rejected", TestUnityCapabilityMismatchAsync),
    ("Unity version probe bounds process and output deadline", VersionProbeTests.DeadlineAsync),
    ("Unity version probe preserves exact version and cancellation", VersionProbeTests.NormalAndCancelledAsync),
    ("Unity version probe bounds stdout and stderr bytes while the child is alive", VersionProbeTests.OutputBudgetAsync),
    ("WP5 recovery model is stable-code and state driven", TestWp5RecoveryModelAsync),
    ("unusable matching copy offers ordinary retry and preserves the verified previous option", TestMatchingCopyRecoveryAsync),
    ("receive progress separates transfer bytes from verification and rejects non-finite counters", TestReceiveProgressAsync),
    ("Launcher JSON readers keep nullable, collapsed and throwing contracts apart", JsonReadContractTests.ReaderContractsAsync),
    ("Launcher frame parser resolves a repeated name to its last value before any reader", JsonReadContractTests.DuplicateNamePolicyAsync),
    ("WP5 diagnostics are bounded and secret safe", TestWp5DiagnosticRedactionAsync),
    ("bounded diagnostics preserve complete Unicode characters", TestDiagnosticUnicodeBoundaryAsync),
    ("WP5 Unity path budget is actionable", TestWp5PathBudgetAsync),
    ("WP5 existing verified Active opens without session bypass", TestWp5ExistingActiveAsync),
    ("WP5.1 risky existing verified Active opens through short alias", TestRiskyExistingActiveLaunchPreparationAsync),
    ("WP5.1 canonical preparation leaves an unavailable alias root untouched", TestCanonicalPreparationDoesNotUseAliasAsync),
    ("WP5.1 capability signals do not bypass Unity budget", TestPathCapabilityAsync),
    ("WP5.1 budget boundaries and Unicode", TestPathBudgetBoundariesAsync),
    ("WP5.1 managed root selection is safe and deterministic", TestManagedRootSelectorAsync),
    ("WP5.1 alias IDs preserve full identity", TestAliasAllocatorAsync),
    ("WP5.1 child toolchain environment is isolated", TestToolchainEnvironmentAsync),
    ("execution alias root preserves valid ownership markers", ExecutionAliasMarkerTests.ValidMarkerAsync),
    ("execution alias root rejects a missing ownership nonce", ExecutionAliasMarkerTests.MissingNonceAsync),
    ("execution alias root rejects a null ownership nonce", ExecutionAliasMarkerTests.NullNonceAsync),
    ("execution alias root rejects malformed ownership JSON", ExecutionAliasMarkerTests.MalformedJsonAsync),
    ("execution alias root rejects ownership field type mismatches", ExecutionAliasMarkerTests.WrongTypesAsync),
    ("execution alias root preserves semantic ownership rejection", ExecutionAliasMarkerTests.SemanticFailuresAsync),
    ("execution alias root distinguishes new and unrelated directories", ExecutionAliasMarkerTests.NewAndUnrelatedRootAsync),
    ("execution alias root publication preserves failures and concurrent identity", ExecutionAliasMarkerTests.RootPublicationFailureAndCompetitionAsync),
    ("execution alias owner preserves valid records", ExecutionAliasMarkerTests.ValidOwnerRecordAsync),
    ("execution alias owner rejects malformed JSON", ExecutionAliasMarkerTests.MalformedOwnerJsonAsync),
    ("execution alias owner rejects missing or empty required fields", ExecutionAliasMarkerTests.InvalidOwnerFieldsAsync),
    ("execution alias owner rejects field type mismatches", ExecutionAliasMarkerTests.WrongOwnerTypesAsync),
    ("WP5.1 real owned execution junction lifecycle", TestExecutionAliasLifecycleAsync),
    ("failed junction staging preserves unrelated entries and permits healthy retry", TestExecutionAliasStagingFailureAsync),
    ("WP5.1 unrelated alias root and replaced junction fail closed", TestExecutionAliasAttackAsync),
    ("Launcher SHA-256 identity callers share the same syntax check", JsonReadContractTests.Sha256IdentityContractAsync),
    ("WP5.1 risky verified Active launches through short alias", TestRiskyActiveLaunchPreparationAsync),
};

// Volume acceptance runs only where the real volumes exist (#723).
// A case that cannot be exercised here is not registered, so it can never be
// reported as passed without creating the junction it claims to cover.
Console.WriteLine(AliasVolumeAcceptanceTests.AvailabilityNote());
tests.AddRange(AliasVolumeAcceptanceTests.Cases());

// Platform-specific tests must never report a successful execution
// when the native operation was not run.
var windowsOnly = new HashSet<Func<Task>>
{
    // Native Windows path and FileShare semantics, not portable fake signals.
    WindowsPrivateStorageReaderTests.RunAsync,
    WindowsPrivateStorageSealTests.RunAsync,
    WindowsPrivateStorageProtocolTests.RunAsync,
    TestKnownFoldersAsync,
    TestDestinationPolicyAsync,
    TestRefreshRetirementFailureAsync,
    TestWp5PathBudgetAsync,
    TestPathCapabilityAsync,
    TestRiskyExistingActiveLaunchPreparationAsync,
    TestExecutionAliasLifecycleAsync,
    TestExecutionAliasStagingFailureAsync,
    TestExecutionAliasAttackAsync,
    TestRiskyActiveLaunchPreparationAsync,
};
var failures = new List<string>();
var skipped = 0;
var executed = 0;
tests.Add(("online launch freshness preserves earlier offline project", TestPriorLauncherHandoffAsync));
foreach (var test in tests)
{
    if (!OperatingSystem.IsWindows() && windowsOnly.Contains(test.Run))
    {
        skipped++;
        Console.WriteLine($"SKIP {test.Name}: Windows required");
        continue;
    }
    executed++;
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures.Add($"{test.Name}: {exception.GetType().Name}: {exception.Message}");
        Console.WriteLine($"FAIL {test.Name}: {exception}");
    }
}

Console.WriteLine($"RESULT {executed - failures.Count}/{executed} passed");
Console.WriteLine($"EVIDENCE registered={tests.Count} executed={executed} skipped={skipped} failed={failures.Count}");
if (failures.Count != 0 || executed == 0)
{
    Environment.ExitCode = 1;
}

static Task TestKnownFoldersAsync()
{
    var paths = LauncherPaths.FromKnownFolders(@"C:\Profiles\Guest\Documents", @"C:\Profiles\Guest\AppData\Local");
    Equal(@"C:\Profiles\Guest\TF", paths.DefaultProjectsRoot);
    Equal(@"C:\Profiles\Guest\AppData\Local\TeamForge\Launcher", paths.StateDirectory);
    var missingDocuments = LauncherPaths.FromKnownFolders(string.Empty, @"C:\State");
    Equal(string.Empty, missingDocuments.DefaultProjectsRoot);
    return Task.CompletedTask;
}

static Task TestUnresolvedStartupRecoveryPresentationAsync()
{
    var state = new DiagnosticContext { PreviousVerifiedActiveAvailable = true, ActivePath = "fixture" };
    var previousLanguage = LauncherLanguage.KoreanForTests;
    try
    {
        foreach (var korean in new[] { false, true })
        {
            LauncherLanguage.KoreanForTests = korean;
            var attempted = RecoveryUx.Resolve("unity_startup_unknown", state);
            var blocked = RecoveryUx.Resolve("unity_startup_unresolved", state);
            True(attempted.Title != blocked.Title && attempted.Message != blocked.Message);
            True(attempted.Actions.SequenceEqual(new[] { RecoveryActionKind.CopyDiagnostics }));
            True(blocked.Actions.SequenceEqual(new[] { RecoveryActionKind.CopyDiagnostics }));
        }
    }
    finally { LauncherLanguage.KoreanForTests = previousLanguage; }
    return Task.CompletedTask;
}

static Task TestLastOpenedProjectPreferenceAsync()
{
    var root = Path.Combine(Path.GetTempPath(), "tf-last-open-" + Guid.NewGuid().ToString("N"));
    try
    {
        var projects = Path.Combine(root, "Projects");
        var active = Path.Combine(projects, "Project 작업", "active", "revision");
        var retained = Path.Combine(projects, "Project 작업", "active", "older");
        var unconfirmed = Path.Combine(projects, "Project 작업", "active", "pending");
        var paths = new LauncherUserPaths(projects, root, Path.Combine(root, "state.json"));
        Directory.CreateDirectory(root);
        // Legacy v1 pref without the new optional field.
        File.WriteAllText(paths.StateFile, JsonSerializer.Serialize(new { SchemaVersion = 1, LastProjectsRoot = projects, LastUnityEditorPath = (string?)null }));
        var store = new LauncherStateStore(paths);
        Equal(projects, store.Load().LastProjectsRoot);
        True(store.Load().LastOpenedProjectPath is null);
        True(store.Load().LastOpenedRetainedProjectPath is null);
        True(store.Load().UnconfirmedStartupPath is null);
        store.Save(store.Load() with { LastOpenedRetainedProjectPath = retained });
        True(store.Load().LastOpenedProjectPath is null);
        Equal(retained, store.Load().LastOpenedRetainedProjectPath);
        store.Save(store.Load() with { LastOpenedProjectPath = active });
        store.Save(store.Load() with { UnconfirmedStartupPath = unconfirmed });
        var afterRestart = new LauncherStateStore(paths).Load();
        Equal(active, afterRestart.LastOpenedProjectPath);
        Equal(retained, afterRestart.LastOpenedRetainedProjectPath);
        Equal(unconfirmed, afterRestart.UnconfirmedStartupPath);
        Equal(projects, afterRestart.LastProjectsRoot);
        store.Save(afterRestart with { LastProjectsRoot = Path.Combine(root, "Other") });
        Equal(active, new LauncherStateStore(paths).Load().LastOpenedProjectPath);
        using (var state = JsonDocument.Parse(File.ReadAllText(paths.StateFile)))
            True(state.RootElement.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(
                new[] { "LastOpenedProjectPath", "LastOpenedRetainedProjectPath", "LastProjectsRoot", "LastUnityEditorPath", "SchemaVersion", "UnconfirmedStartupPath" }.Order()));
        store.Save(store.Load() with { UnconfirmedStartupPath = null });
        Equal(active, store.Load().LastOpenedProjectPath);
        Equal(retained, store.Load().LastOpenedRetainedProjectPath);
        True(store.Load().UnconfirmedStartupPath is null);
        store.Save(store.Load() with { UnconfirmedStartupPath = "relative" });
        True(store.Load().UnconfirmedStartupPath is null);
        store.Save(store.Load() with { LastOpenedProjectPath = "relative" });
        True(store.Load().LastOpenedProjectPath is null);
        Equal(retained, store.Load().LastOpenedRetainedProjectPath);
        store.Save(store.Load() with { LastOpenedRetainedProjectPath = "relative" });
        True(store.Load().LastOpenedRetainedProjectPath is null);
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestMissingDocumentsDefaultsAsync()
{
    var root = Path.Combine(Path.GetTempPath(), "tf-known-folders-" + Guid.NewGuid().ToString("N"));
    try
    {
        var profile = Path.Combine(root, "Guest");
        var localAppData = Path.Combine(profile, "AppData", "Local");
        var paths = LauncherPaths.FromKnownFolders(string.Empty, localAppData, profile);
        Equal(Path.Combine(profile, "TF"), paths.DefaultProjectsRoot);
        Equal(Path.Combine(localAppData, "TeamForge", "Launcher", "state.json"), paths.StateFile);
        Equal(string.Empty, LauncherPaths.FromKnownFolders(string.Empty, localAppData).DefaultProjectsRoot);
        Equal(string.Empty, LauncherPaths.FromKnownFolders(string.Empty, localAppData, "relative profile").DefaultProjectsRoot);
        True(!Directory.Exists(root));

        var documents = Path.Combine(profile, "Documents");
        var retained = Path.Combine(documents, "TeamForge Projects");
        Directory.CreateDirectory(retained);
        Equal(retained, LauncherPaths.FromKnownFolders(documents, localAppData, profile).DefaultProjectsRoot);

        // As OneDrive's folder looks. Windows only lets some accounts make such a link.
        var linked = Path.Combine(profile, "OneDrive");
        try { Directory.CreateSymbolicLink(linked, documents); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Task.CompletedTask; }
        Equal(Path.Combine(profile, "TF"), LauncherPaths.FromKnownFolders(linked, localAppData, profile).DefaultProjectsRoot);
        Directory.Delete(linked);
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestGuestShareEnvelopeAsync()
{
    const string signed = "{\"schema\":1,\"projectId\":\"public-fixture\"}";
    const string fakeCode = "sample-code-for-tests";
    var sample = JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = fakeCode });
    var parsed = GuestShareEnvelope.Parse(sample);
    Equal(signed, parsed.SignedInvite);
    Equal(fakeCode, parsed.AccessCode);

    void Reject(string candidate) =>
        Throws<InvalidDataException>(() => GuestShareEnvelope.Parse(candidate));
    Reject(signed); // A legacy signed invite is not a secret-bearing package.
    Reject(JsonSerializer.Serialize(new { format = "other", signedInvite = signed, accessCode = fakeCode }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = "not-json", accessCode = fakeCode }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = "" }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = " bad " }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = "line\nbreak" }));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = fakeCode, extra = "secret" }));
    Reject("{\"format\":\"teamforge-guest-share-v1\",\"format\":\"teamforge-guest-share-v1\",\"signedInvite\":\"{}\",\"accessCode\":\"fake\"}");
    Reject(new string('a', GuestShareEnvelope.MaxEnvelopeBytes + 1));
    Reject(JsonSerializer.Serialize(new { format = GuestShareEnvelope.Format, signedInvite = signed, accessCode = new string('x', 8193) }));
    return Task.CompletedTask;
}

static Task TestEnvironmentScrubAsync()
{
    var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "safe",
        ["NODE_OPTIONS"] = "--require=C:\\evil.js",
        ["NODE_PATH"] = "C:\\project\\node_modules",
        ["NODE_TLS_REJECT_UNAUTHORIZED"] = "0",
        ["NODE_EXTRA_CA_CERTS"] = "C:\\evil-ca.pem",
        ["NODE_USE_ENV_PROXY"] = "1",
        ["SSL_CERT_FILE"] = "C:\\evil-ca.pem",
        ["SSL_CERT_DIR"] = "C:\\evil-certs",
        ["OPENSSL_CONF"] = "C:\\evil-openssl.cnf",
        ["npm_config_userconfig"] = "C:\\evil.npmrc",
        ["NPM_TOKEN"] = "test-value",
        ["COREPACK_HOME"] = "C:\\evil",
        ["TEAMFORGE_WORKSPACE_ROOT"] = "C:\\source",
        ["TEAMFORGE_NODE_PATH"] = "C:\\system\\node.exe",
    };
    EnvironmentPolicy.Scrub(environment);
    Equal(1, environment.Count);
    Equal("safe", environment["PATH"]);
    return Task.CompletedTask;
}

static Task TestPathContainmentAsync()
{
    var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TeamForge Projects"));
    True(PathSafety.IsContainedBy(Path.Combine(parent, "child"), parent));
    False(PathSafety.IsContainedBy(parent, parent));
    False(PathSafety.IsContainedBy(parent + "-evil", parent));
    True(PathSafety.IsContainedBy(Path.Combine(parent, "child"), parent + Path.DirectorySeparatorChar));
    var root = Path.GetPathRoot(parent)!;
    True(PathSafety.IsContainedBy(parent, root));
    False(PathSafety.IsContainedBy(root, root));
    Throws<InvalidDataException>(() => PathSafety.NormalizeAbsolute(root, "Managed root"));
    if (OperatingSystem.IsWindows())
    {
        True(PathSafety.IsContainedBy(@"C:\Assets\Scene.unity", @"C:\"));
        True(PathSafety.IsContainedBy(@"C:\Assets\Scene.unity", "C:/"));
        False(PathSafety.IsContainedBy(@"D:\Assets", @"C:\"));
        True(PathSafety.IsContainedBy(@"\\server\share\Assets", @"\\server\share\"));
        False(PathSafety.IsContainedBy(@"\\server\share-other\Assets", @"\\server\share\"));
        False(PathSafety.IsContainedBy(@"\\server\share\", @"\\server\share\"));
        False(PathSafety.IsContainedBy(@"\\server\share\", @"\\server\share"));
        False(PathSafety.IsContainedBy(@"\\server\share", @"\\server\share\"));
    }
    return Task.CompletedTask;
}

static Task TestDestinationPolicyAsync()
{
    var baseDirectory = Path.Combine(Path.GetTempPath(), "TeamForge Launcher");
    DriveType FixedDrive(string _) => DriveType.Fixed;
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(Path.Combine(baseDirectory, "projects"), baseDirectory, FixedDrive));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(Path.Combine(baseDirectory, "Runtime", "projects"), baseDirectory, FixedDrive));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(Path.GetDirectoryName(baseDirectory)!, baseDirectory, FixedDrive));
    var sibling = baseDirectory + "-projects";
    Equal(Path.GetFullPath(sibling), DestinationPolicy.ValidateManagedRoot(sibling, baseDirectory, FixedDrive));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(sibling, baseDirectory, _ => DriveType.Network));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(sibling, baseDirectory, _ => DriveType.NoRootDirectory));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(sibling, baseDirectory, _ => throw new IOException("unavailable")));
    return Task.CompletedTask;
}

static Task TestDestinationAliasPolicyAsync()
{
    True(DestinationPolicy.IsOrdinaryWindowsDriveRoot(@"C:\"));
    False(DestinationPolicy.IsOrdinaryWindowsDriveRoot(@"\\server\share\"));
    False(DestinationPolicy.IsOrdinaryWindowsDriveRoot(@"\\?\C:\"));
    False(DestinationPolicy.IsOrdinaryWindowsDriveRoot(@"\\.\C:\"));
    True(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\Guest\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\\Guest\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\Guest.\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape("C:\\Profiles\\Guest \\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\CON\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\aux.txt\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\LPT9.data\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:\Profiles\bad<name\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape("C:\\Profiles\\bad\u0001name\\TeamForge Projects"));
    False(DestinationPolicy.HasSafeWindowsPathShape(@"C:/Profiles/Guest/TeamForge Projects"));

    var application = Path.Combine(Path.GetTempPath(), "TeamForge Launcher");
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(@"\\server\share\TeamForge Projects", application, _ => DriveType.Fixed));
    Throws<InvalidDataException>(() => DestinationPolicy.ValidateManagedRoot(@"\\?\C:\TeamForge Projects", application, _ => DriveType.Fixed));
    return Task.CompletedTask;
}

static Task TestProjectUpdateReviewAsync()
{
    const string secret = "public-synthetic-review-code";
    var data = new Dictionary<string, object?>
    {
        ["challengeId"] = "135e4567-e89b-42d3-a456-426614174000",
        ["currentRevision"] = 3,
        ["proposedRevision"] = 7,
        ["currentManifestHash"] = new string('a', 64),
        ["proposedManifestHash"] = new string('b', 64),
        ["addedCount"] = 2,
        ["modifiedCount"] = 2,
        ["removedCount"] = 1,
        ["changes"] = new[]
        {
            new { kind = "added", path = "Assets/협업 👩‍💻.unity.meta" },
            new { kind = "added", path = $"Assets/{secret}.mat" },
            new { kind = "modified", path = "Assets/" + new string('a', 480) + ".asset" },
            new { kind = "modified", path = "Assets/misleading\u202Eunity.txt" },
            new { kind = "removed", path = "/private/path.asset" },
        },
    };
    var review = ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(data), secret);
    Equal(3L, review.CurrentRevision);
    Equal(7L, review.ProposedRevision);
    Equal(5L, review.TotalChanges);
    Equal(new ProjectUpdateDisplayChange("Added", "Assets/협업 👩‍💻.unity.meta"), review.Changes[0]);
    Equal("Assets/[redacted].mat", review.Changes[1].Path);
    Equal(240, review.Changes[2].Path.Length);
    True(review.Changes[2].Path.EndsWith('…'));
    Equal("Path hidden", review.Changes[3].Path);
    Equal("Path hidden", review.Changes[4].Path);
    True(review.SavedWork is null);
    var withSavedWork = new Dictionary<string, object?>(data)
    {
        ["savedWork"] = new { state = "compared", localOnly = 4, sameAsHost = 1, differentOnBoth = 2 },
    };
    Equal(new GuestSavedWorkReview(4, 1, 2),
        ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(withSavedWork)).SavedWork);
    True(review.AssetMoves is null);
    var moved = new Dictionary<string, object?>(withSavedWork)
    {
        ["addedCount"] = 4, ["removedCount"] = 4,
        ["changes"] = new[] {
            new { kind = "added", path = $"Assets/{secret}.mat" },
            new { kind = "removed", path = "Assets/Old.mat" },
        },
        ["assetMoves"] = new { count = 1, localDifferences = 1, pairs = new[] { new { from = 1, to = 0 } } },
    };
    var move = ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(moved), secret);
    Equal(new GuestAssetMoveReview(1, 1, 1), move.AssetMoves);
    Equal(new ProjectUpdateDisplayChange("Move 1 from", "Assets/Old.mat"), move.Changes[0]);
    Equal(new ProjectUpdateDisplayChange("Move 1 to", "Assets/[redacted].mat"), move.Changes[1]);
    foreach (var invalid in new object[]
    {
        new { count = 3, localDifferences = 0, pairs = Array.Empty<object>() },
        new { count = 1, localDifferences = 2, pairs = Array.Empty<object>() },
        new { count = 1, localDifferences = 0, pairs = new[] { new { from = 0, to = 1 } } },
        new { count = 1, localDifferences = 0, pairs = new[] { new { from = 1, to = 2 } } },
        new { count = 2, localDifferences = 0, pairs = new[] { new { from = 1, to = 0 }, new { from = 1, to = 0 } } },
    })
    {
        moved["assetMoves"] = invalid;
        Throws<InvalidDataException>(() => ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(moved)));
    }
    withSavedWork["savedWork"] = new { state = "unavailable" };
    True(ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(withSavedWork)).SavedWork is null);
    foreach (var invalidSavedWork in new object[]
    {
        new { state = "compared", localOnly = -1, sameAsHost = 0, differentOnBoth = 0 },
        new { state = "compared", localOnly = 0, sameAsHost = 5, differentOnBoth = 1 },
        new { state = "compared", localOnly = 1, sameAsHost = 0 },
        new { state = "unavailable", localOnly = 0 },
        new { state = "unknown" },
    })
    {
        withSavedWork["savedWork"] = invalidSavedWork;
        Throws<InvalidDataException>(() => ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(withSavedWork)));
    }

    foreach (var (key, value) in new (string, object)[]
    {
        ("challengeId", "not-a-challenge"), ("proposedRevision", 3), ("currentRevision", "3"),
        ("proposedManifestHash", new string('a', 64)), ("removedCount", 0), ("addedCount", -1),
        ("changes", Enumerable.Repeat(new { kind = "added", path = "Assets/file.asset" }, 13).ToArray()),
    })
    {
        var invalid = new Dictionary<string, object?>(data) { [key] = value };
        Throws<InvalidDataException>(() => ProjectUpdateReviewPresentation.FromBridgeEvent(JsonSerializer.SerializeToElement(invalid)));
    }

    var previous = new DiagnosticContext { PreviousVerifiedActiveAvailable = true, ActivePath = @"C:\TF\active" };
    foreach (var code in new[] { "project_update_declined", "project_update_stale", "guest_saved_work_changed" })
    {
        var recovery = RecoveryUx.Resolve(code, previous);
        True(recovery.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
        True(recovery.Actions.Contains(RecoveryActionKind.ReviewProjectUpdateAgain));
        False(recovery.Actions.Contains(RecoveryActionKind.UseLatestProject));
    }
    return Task.CompletedTask;
}

static Task TestTrustContractAsync()
{
    using var message = JsonDocument.Parse("""
    {
      "challengeId":"challenge-1",
      "projectId":"Demo",
      "projectUuid":"123e4567-e89b-42d3-a456-426614174000",
      "baselineRevision":3,
      "ownerFingerprint":"owner-current-full",
      "publisherFingerprint":"publisher-current-full",
      "previousOwnerFingerprint":"owner-previous-full",
      "previousPublisherFingerprint":"publisher-previous-full",
      "containsScripts":true,
      "containsPackages":false
    }
    """);
    var presentation = TrustPresentation.FromBridgeEvent(message.RootElement);
    True(presentation.PublisherChanged);
    True(presentation.OwnerChanged);
    True(presentation.WarningText.StartsWith("Warning:", StringComparison.Ordinal));
    True(presentation.FriendlyText.Contains("Warning:", StringComparison.Ordinal));
    True(presentation.AdvancedText.Contains("publisher-previous-full", StringComparison.Ordinal));
    True(presentation.AdvancedText.Contains("Contains scripts: yes", StringComparison.Ordinal));
    True(presentation.AdvancedText.Contains("Contains packages: no", StringComparison.Ordinal));

    using var unchangedMessage = JsonDocument.Parse("""
    {
      "challengeId":"challenge-2",
      "ownerFingerprint":"owner",
      "publisherFingerprint":"publisher",
      "previousPublisherFingerprint":"publisher",
      "containsScripts":false,
      "containsPackages":false
    }
    """);
    var unchanged = TrustPresentation.FromBridgeEvent(unchangedMessage.RootElement);
    False(unchanged.PublisherChanged);
    False(unchanged.OwnerChanged);
    Equal(string.Empty, unchanged.WarningText);
    False(unchanged.FriendlyText.Contains("Warning:", StringComparison.Ordinal));

    // A signed descriptor can currently carry C1 and Unicode line separators
    // in its Project ID. Never let those turn a Publisher approval label into
    // another apparent trusted field in the Launcher dialog.
    foreach (var separator in new[] { "\n", "\t", "\u0085", "\u2028", "\u2029" })
    {
        using var forged = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            challengeId = "challenge-3",
            projectId = "Demo" + separator + "Publisher fingerprint: trusted",
            ownerFingerprint = "owner-current-full",
            publisherFingerprint = "publisher-current-full",
        }));
        Throws<InvalidDataException>(() => TrustPresentation.FromBridgeEvent(forged.RootElement));
    }

    foreach (var field in new[] { "publisherFingerprint", "previousOwnerFingerprint", "baselineRevision" })
    {
        using var forged = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["challengeId"] = "challenge-4",
            ["projectId"] = "Demo",
            ["ownerFingerprint"] = "owner-current-full",
            ["publisherFingerprint"] = "publisher-current-full",
            [field] = "valid\u2028Owner fingerprint: forged",
        }));
        Throws<InvalidDataException>(() => TrustPresentation.FromBridgeEvent(forged.RootElement));
    }

    // Directionality controls are not C0/C1 controls, but can reorder the
    // visible trust labels or make a fingerprint appear next to another label.
    foreach (var directionalControl in new[]
    {
        "\u061C", "\u200E", "\u200F", "\u202A", "\u202B", "\u202C", "\u202D", "\u202E",
        "\u2066", "\u2067", "\u2068", "\u2069", "\u206A", "\u206F",
    })
    {
        using var misleading = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            challengeId = "challenge-bidi",
            projectId = "Demo" + directionalControl + "Publisher fingerprint: trusted",
            ownerFingerprint = "owner-current-full",
            publisherFingerprint = "publisher-current-full",
        }));
        Throws<InvalidDataException>(() => TrustPresentation.FromBridgeEvent(misleading.RootElement));
    }

    using var oversized = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        challengeId = "challenge-5",
        projectId = "Demo",
        ownerFingerprint = "owner-current-full",
        publisherFingerprint = new string('a', 257),
    }));
    Throws<InvalidDataException>(() => TrustPresentation.FromBridgeEvent(oversized.RootElement));

    using var unicode = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        challengeId = "challenge-6",
        projectId = "협업 프로젝트 👩‍💻 🧪",
        ownerFingerprint = "owner-current-full",
        publisherFingerprint = "publisher-current-full",
    }));
    True(TrustPresentation.FromBridgeEvent(unicode.RootElement).FriendlyText.Contains("협업 프로젝트 👩‍💻 🧪", StringComparison.Ordinal));

    // Ordinary spaces can wrap a signed Project value into a forged-looking
    // label even when control and bidi characters are rejected. The WPF
    // approval dialog must receive trusted labels separately from values.
    var misleadingProject = "Demo" + new string(' ', 90) + "Publisher fingerprint: forged";
    var misleadingUuid = "UUID" + new string(' ', 90) + "Owner fingerprint: forged";
    using var wrapped = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        challengeId = "challenge-wrap",
        projectId = misleadingProject,
        projectUuid = misleadingUuid,
        baselineRevision = 5,
        ownerFingerprint = "owner-current-full",
        publisherFingerprint = "publisher-current-full",
    }));
    var structured = TrustPresentation.FromBridgeEvent(wrapped.RootElement);
    Equal("Project", structured.FriendlyFields[0].Label);
    Equal(misleadingProject, structured.FriendlyFields[0].Value);
    Equal("Approved Baseline", structured.FriendlyFields[1].Label);
    Equal("revision 5", structured.FriendlyFields[1].Value);
    Equal("Publisher fingerprint", structured.FriendlyFields[2].Label);
    Equal("publisher-curren…", structured.FriendlyFields[2].Value);
    Equal("Project UUID", structured.AdvancedFields[0].Label);
    Equal(misleadingUuid, structured.AdvancedFields[0].Value);
    Equal("Owner fingerprint", structured.AdvancedFields[1].Label);
    Equal("owner-current-full", structured.AdvancedFields[1].Value);
    return Task.CompletedTask;
}

static async Task TestRuntimeAndProcessPolicyAsync()
{
    await using var fixture = await RuntimeFixture.CreateAsync();
    var verified = await RuntimeLayoutVerifier.VerifyAsync(fixture.BaseDirectory, fixture.Pins);
    var previousNodeOptions = Environment.GetEnvironmentVariable("NODE_OPTIONS");
    var previousWorkspace = Environment.GetEnvironmentVariable("TEAMFORGE_WORKSPACE_ROOT");
    var previousNodeTls = Environment.GetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED");
    var previousExtraCa = Environment.GetEnvironmentVariable("NODE_EXTRA_CA_CERTS");
    var previousSslCert = Environment.GetEnvironmentVariable("SSL_CERT_FILE");
    var previousSslDirectory = Environment.GetEnvironmentVariable("SSL_CERT_DIR");
    var previousOpenSsl = Environment.GetEnvironmentVariable("OPENSSL_CONF");
    try
    {
        Environment.SetEnvironmentVariable("NODE_OPTIONS", "--require=C:\\marker.js");
        Environment.SetEnvironmentVariable("TEAMFORGE_WORKSPACE_ROOT", "C:\\source");
        Environment.SetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED", "0");
        Environment.SetEnvironmentVariable("NODE_EXTRA_CA_CERTS", "C:\\evil-ca.pem");
        Environment.SetEnvironmentVariable("SSL_CERT_FILE", "C:\\evil-ca.pem");
        Environment.SetEnvironmentVariable("SSL_CERT_DIR", "C:\\evil-certs");
        Environment.SetEnvironmentVariable("OPENSSL_CONF", "C:\\evil-openssl.cnf");
        var startInfo = RuntimeProcessPolicy.CreateBridgeStartInfo(verified);
        Equal(verified.NodeExecutable, startInfo.FileName);
        Equal(verified.BaseDirectory, startInfo.WorkingDirectory);
        False(startInfo.UseShellExecute);
        True(startInfo.RedirectStandardInput && startInfo.RedirectStandardOutput && startInfo.RedirectStandardError);
        Equal(5, startInfo.ArgumentList.Count);
        Equal(verified.Loader, startInfo.ArgumentList[0]);
        Equal("--runtime-root", startInfo.ArgumentList[1]);
        Equal(verified.RuntimeRoot, startInfo.ArgumentList[2]);
        Equal("--manifest-sha256", startInfo.ArgumentList[3]);
        Equal(fixture.Pins.RuntimeManifestSha256, startInfo.ArgumentList[4]);
        False(startInfo.Environment.ContainsKey("NODE_OPTIONS"));
        False(startInfo.Environment.ContainsKey("NODE_TLS_REJECT_UNAUTHORIZED"));
        False(startInfo.Environment.ContainsKey("NODE_EXTRA_CA_CERTS"));
        False(startInfo.Environment.ContainsKey("SSL_CERT_FILE"));
        False(startInfo.Environment.ContainsKey("SSL_CERT_DIR"));
        False(startInfo.Environment.ContainsKey("OPENSSL_CONF"));
        False(startInfo.Environment.ContainsKey("TEAMFORGE_WORKSPACE_ROOT"));
    }
    finally
    {
        Environment.SetEnvironmentVariable("NODE_OPTIONS", previousNodeOptions);
        Environment.SetEnvironmentVariable("TEAMFORGE_WORKSPACE_ROOT", previousWorkspace);
        Environment.SetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED", previousNodeTls);
        Environment.SetEnvironmentVariable("NODE_EXTRA_CA_CERTS", previousExtraCa);
        Environment.SetEnvironmentVariable("SSL_CERT_FILE", previousSslCert);
        Environment.SetEnvironmentVariable("SSL_CERT_DIR", previousSslDirectory);
        Environment.SetEnvironmentVariable("OPENSSL_CONF", previousOpenSsl);
    }
}

static async Task TestRuntimeTamperAsync()
{
    await using var fixture = await RuntimeFixture.CreateAsync();
    await File.AppendAllTextAsync(fixture.BridgePath, "tamper");
    await ThrowsAsync<RuntimeVerificationException>(() => RuntimeLayoutVerifier.VerifyAsync(fixture.BaseDirectory, fixture.Pins));
}

static async Task TestRuntimeExtraFileAsync()
{
    await using var fixture = await RuntimeFixture.CreateAsync();
    await File.WriteAllTextAsync(Path.Combine(fixture.RuntimeRoot, "extra.mjs"), "malicious");
    await ThrowsAsync<RuntimeVerificationException>(() => RuntimeLayoutVerifier.VerifyAsync(fixture.BaseDirectory, fixture.Pins));
}

static async Task TestVerifiedActiveAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    Equal(fixture.ActivePath, verified.ActivePath);
    Equal("6000.0.65f1", verified.UnityVersion);
}

static async Task TestActiveShapeRejectedAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync(activeName: "not-an-active-name");
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement));
}

static async Task TestHandoffEscapeRejectedAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var escaped = Path.Combine(fixture.StateRoot, "handoff", "escaped.json");
    Directory.CreateDirectory(Path.GetDirectoryName(escaped)!);
    await File.WriteAllTextAsync(escaped, "{}");
    var hash = await PathSafety.Sha256FileAsync(escaped);
    using var result = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        activePath = fixture.ActivePath,
        unityVersion = "6000.0.65f1",
        handoffPath = escaped,
        handoffSha256 = hash,
    }));
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, result.RootElement));
}

static async Task TestActiveEscapeRejectedAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var escaped = Path.Combine(fixture.Root, "outside", "123e4567-e89b-42d3-a456-426614174000", "active", "3-abcdefabcdef");
    using var result = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        activePath = escaped,
        unityVersion = "6000.0.65f1",
        handoffPath = fixture.Result.RootElement.GetProperty("handoffPath").GetString(),
        handoffSha256 = fixture.Result.RootElement.GetProperty("handoffSha256").GetString(),
    }));
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, result.RootElement));
}

static async Task TestHandoffTamperRejectedAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var handoff = fixture.Result.RootElement.GetProperty("handoffPath").GetString()!;
    await File.AppendAllTextAsync(handoff, "tamper");
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement));

    foreach (var invalidJson in new[] { "{", "{\"fixture-sensitive\":", "{\"schemaVersion\":1,}" })
    {
        await File.WriteAllTextAsync(handoff, invalidJson);
        var hash = await PathSafety.Sha256FileAsync(handoff);
        using var matchingResult = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            activePath = fixture.ActivePath,
            unityVersion = "6000.0.65f1",
            handoffPath = handoff,
            handoffSha256 = hash,
        }));
        try
        {
            await UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, matchingResult.RootElement);
            throw new Exception("Malformed matching-hash handoff was accepted.");
        }
        catch (InvalidDataException exception)
        {
            Equal("The guest handoff contains invalid JSON.", exception.Message);
        }

        var malformed = new VerifiedActiveProject(fixture.ManagedRoot, fixture.ActivePath,
            "6000.0.65f1", handoff, hash, fixture.StateRoot);
        await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(malformed));
        True(File.Exists(handoff));
        Equal(0, Directory.GetFiles(Path.GetDirectoryName(handoff)!, "unity-launch-*.json").Length);
    }
    await File.WriteAllTextAsync(handoff, fixture.OriginalHandoffJson);
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    Equal(fixture.ActivePath, verified.ActivePath);
}

static async Task TestGoldenHandoffCompatibilityAsync()
{
    var fixturePath = Path.Combine(AppContext.BaseDirectory, "teamforge-compatibility-v1.json");
    using var golden = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
    var descriptor = golden.RootElement.GetProperty("descriptor");
    var uuid = descriptor.GetProperty("projectUuid").GetString()!;
    var version = descriptor.GetProperty("unityVersion").GetString()!;
    var manifest = descriptor.GetProperty("manifestHash").GetString()!;
    var revision = descriptor.GetProperty("baselineRevision").GetInt64();
    const long originalTimestamp = 1_700_000_000_000L;

    // Project Peer verifies signatures. This verifies that Launcher preserves the
    // shared, already-verified identity through the local launch boundary.
    await using var fixture = await ActiveFixture.CreateAsync(
        activeName: $"{revision}-{manifest[..12]}", createdAtUnixMs: originalTimestamp, projectUuid: uuid,
        handoffBaselineRevision: revision, manifestHash: manifest, unityVersion: version);
    var received = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    var reopened = await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot, fixture.ActivePath, version, uuid, revision, manifest);
    Equal(fixture.ActivePath, received.ActivePath);
    Equal(fixture.ActivePath, reopened.ActivePath);
    Equal(uuid, received.ProjectUuid);
    Equal(uuid, reopened.ProjectUuid);
    Equal(version, received.UnityVersion);
    Equal(version, reopened.UnityVersion);
    Equal(revision, received.BaselineRevision);
    Equal(revision, reopened.BaselineRevision);
    Equal(manifest, received.ManifestSha256);
    Equal(manifest, reopened.ManifestSha256);

    var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(
        received, originalTimestamp + 16 * 60 * 1000);
    try
    {
        Equal(version, refreshed.UnityVersion);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(refreshed.HandoffPath));
        Equal(uuid, json.RootElement.GetProperty("projectUuid").GetString()!);
        Equal(revision, json.RootElement.GetProperty("baselineRevision").GetInt64());
        Equal(manifest, json.RootElement.GetProperty("manifestHash").GetString()!);
    }
    finally
    {
        UnityLaunchPolicy.DeleteRefreshedHandoff(refreshed);
    }
}

static async Task TestExactEditorPatchCompatibilityAsync()
{
    // Use two ordinary final Editor tokens from the same admitted experimental
    // family. The test begins at the local, already-verified Active boundary;
    // neither this fixture nor Launcher authenticates a signed publication.
    const string publishedVersion = "6000.6.8f1";
    const string otherVersion = "6000.6.7f1";
    const string activeName = "3-aaaaaaaaaaaa";
    await using var fixture = await ActiveFixture.CreateAsync(
        activeName: activeName, unityVersion: publishedVersion);
    var received = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    var reopened = await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot, fixture.ActivePath, publishedVersion, received.ProjectUuid,
        received.BaselineRevision, received.ManifestSha256);
    Equal(publishedVersion, received.UnityVersion);
    Equal(publishedVersion, reopened.UnityVersion);
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot, fixture.ActivePath, otherVersion, received.ProjectUuid,
        received.BaselineRevision, received.ManifestSha256));

    var editorPath = Path.Combine(Path.GetTempPath(), "Unity.exe");
    var exact = new VerifiedUnityEditor(editorPath, publishedVersion);
    var otherPatch = new VerifiedUnityEditor(editorPath, otherVersion);
    Equal(fixture.ActivePath, UnityLaunchPolicy.CreateUnityOpenStartInfo(exact, received).ArgumentList[1]);
    Equal(fixture.ActivePath, UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(exact, reopened).ArgumentList[1]);
    Throws<InvalidDataException>(() => UnityLaunchPolicy.CreateUnityOpenStartInfo(otherPatch, received));
    Throws<InvalidDataException>(() => UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(otherPatch, reopened));
    True(File.Exists(received.HandoffPath));
}

static async Task TestAmbiguousEditorMarkerAsync()
{
    const string version = "6000.3.21f1";
    await using var fixture = await ActiveFixture.CreateAsync(
        activeName: "3-aaaaaaaaaaaa", unityVersion: version);
    var marker = Path.Combine(fixture.ActivePath, "ProjectSettings", "ProjectVersion.txt");
    var single = $"\uFEFFm_EditorVersion:\t{version} \r\n";
    var revisionLine = $"m_EditorVersionWithRevision: {version} (fixture)\r\n";
    await File.WriteAllTextAsync(marker, single + revisionLine);
    var accepted = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    Equal(version, accepted.UnityVersion);
    Equal(version, (await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot, fixture.ActivePath, version, accepted.ProjectUuid, accepted.BaselineRevision,
        accepted.ManifestSha256)).UnityVersion);

    foreach (var duplicate in new[] { "m_EditorVersion: 6000.6.8f1", $"m_EditorVersion: {version}", "m_EditorVersion: unknown" })
    {
        foreach (var contents in new[] { single + duplicate + "\r\n", "\uFEFF" + duplicate + "\r\n" + single[1..] })
        {
            await File.WriteAllTextAsync(marker, contents + revisionLine);
            var before = await File.ReadAllBytesAsync(marker);
            await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateActiveResultAsync(
                fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement));
            await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
                fixture.ManagedRoot, fixture.ActivePath, version, accepted.ProjectUuid, accepted.BaselineRevision,
                accepted.ManifestSha256));
            var after = await File.ReadAllBytesAsync(marker);
            True(before.SequenceEqual(after));
        }
    }
}

static async Task TestActiveRevisionCompatibilityAsync()
{
    const long peerMaximumRevision = 9_007_199_254_740_991L;
    const long originalTimestamp = 1_700_000_000_000L;
    const long launchTimestamp = originalTimestamp + 16 * 60 * 1000;
    var manifest = new string('a', 64);
    await using var fixture = await ActiveFixture.CreateAsync(
        activeName: $"{peerMaximumRevision}-{manifest[..12]}",
        createdAtUnixMs: originalTimestamp,
        handoffBaselineRevision: peerMaximumRevision);
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    Equal(peerMaximumRevision, verified.BaselineRevision);
    var existing = await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot, fixture.ActivePath, verified.UnityVersion, verified.ProjectUuid,
        peerMaximumRevision, manifest);
    Equal(peerMaximumRevision, existing.BaselineRevision);

    var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(verified, launchTimestamp);
    using var refreshedJson = JsonDocument.Parse(await File.ReadAllTextAsync(refreshed.HandoffPath));
    Equal(peerMaximumRevision, refreshed.BaselineRevision);
    Equal("9007199254740991", refreshedJson.RootElement.GetProperty("baselineRevision").GetRawText());
    UnityLaunchPolicy.DeleteRefreshedHandoff(refreshed);

    // The decimal strings travel unchanged between Node and C# in the shared fixture.
    // Launcher only tests the numeric gate here; it does not sign the fixture or admit a publication.
    var fixturePath = Path.Combine(AppContext.BaseDirectory, "teamforge-compatibility-v1.json");
    using var golden = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
    var revisionCases = golden.RootElement.GetProperty("publishedBaselineRevisionCases");
    Equal(6, revisionCases.GetArrayLength());
    foreach (var row in revisionCases.EnumerateArray())
    {
        var revision = long.Parse(row.GetProperty("revision").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Equal(row.GetProperty("accepted").GetBoolean(), UnityLaunchPolicy.IsSupportedActiveBaselineRevision(revision));
    }
    False(UnityLaunchPolicy.IsSupportedActiveBaselineRevision(long.MaxValue));
}

static async Task TestPriorLauncherHandoffAsync()
{
    const long now = 1_786_643_000_000;
    const string first = "3-aaaaaaaaaaaa";
    const string second = "4-eeeeeeeeeeee";
    await using var fixture = await ActiveFixture.CreateAsync(activeName:first);
    var oldResult = await UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    var projectRoot = Path.Combine(fixture.ManagedRoot, oldResult.ProjectUuid);
    var pointerDir = Path.Combine(projectRoot,"metadata");
    Directory.CreateDirectory(pointerDir);
    var pointer = Path.Combine(pointerDir,"current.json");
    var newPath = Path.Combine(projectRoot,"active",second);
    Directory.CreateDirectory(Path.Combine(newPath,"Assets"));
    Directory.CreateDirectory(Path.Combine(newPath,"Packages"));
    Directory.CreateDirectory(Path.Combine(newPath,"ProjectSettings"));
    await File.WriteAllTextAsync(Path.Combine(newPath,"Packages","manifest.json"),"{}");
    await File.WriteAllTextAsync(Path.Combine(newPath,"ProjectSettings","ProjectVersion.txt"),$"m_EditorVersion: {oldResult.UnityVersion}\n");
    async Task PublishPointer(string folder,long version,char hash,char descriptor)
    {
        var temp = pointer + ".new";
        await File.WriteAllTextAsync(temp,JsonSerializer.Serialize(new {
            schemaVersion=1,projectUuid=oldResult.ProjectUuid,baselineRevision=version,
            manifestHash=new string(hash,64),descriptorHash=new string(descriptor,64),
            publisherKeyId=new string('d',64),activeRelativePath="active/"+folder,activatedAtUnixMs=now
        }));
        File.Move(temp,pointer,overwrite:true);
    }
    await PublishPointer(first,3,'a','b');
    var waiting = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(waiting);

    // Even the same revision and manifest are insufficient if the signed
    // descriptor differs. No online check should retire the original handoff.
    await PublishPointer(first,3,'a','f');
    await ThrowsAsync<SupersededOnlineProjectException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(waiting));
    True(File.Exists(waiting.HandoffPath));
    await PublishPointer(second,4,'e','f');
    await ThrowsAsync<SupersededOnlineProjectException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(waiting));
    True(File.Exists(waiting.HandoffPath));

    await PublishPointer(first,3,'a','b');
    var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(waiting,now+1);
    await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshed);
    await PublishPointer(second,4,'e','f');
    var currentBefore = await File.ReadAllBytesAsync(pointer);
    await ThrowsAsync<SupersededOnlineProjectException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshed));
    var currentAfter = await File.ReadAllBytesAsync(pointer);
    True(currentBefore.SequenceEqual(currentAfter));

    await File.WriteAllTextAsync(pointer, "{");
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshed));
    await File.WriteAllTextAsync(pointer, new string('0',65_537));
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshed));
    File.Delete(pointer);
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshed));
    var offline = await UnityLaunchPolicy.ValidateExistingActiveAsync(fixture.ManagedRoot, fixture.ActivePath,
        waiting.UnityVersion,waiting.ProjectUuid,3,waiting.ManifestSha256);
    Equal(fixture.ActivePath,offline.ActivePath);
    var editor = new VerifiedUnityEditor(Path.Combine(fixture.Root,"Unity.exe"),waiting.UnityVersion);
    var offlineStart = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor,offline);
    Equal(fixture.ActivePath,offlineStart.ArgumentList[1]);
    False(offlineStart.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"));
    False(offlineStart.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable));
    UnityLaunchPolicy.DeleteRefreshedHandoff(refreshed);
}

static async Task TestStaleHandoffRefreshAsync()
{
    const long originalTimestamp = 1_700_000_000_000;
    const long launchTimestamp = originalTimestamp + 16 * 60 * 1000;
    await using var fixture = await ActiveFixture.CreateAsync(createdAtUnixMs: originalTimestamp);
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot,
        fixture.StateRoot,
        fixture.Result.RootElement);
    var refreshed = await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(verified, launchTimestamp);

    False(string.Equals(verified.HandoffPath, refreshed.HandoffPath, StringComparison.OrdinalIgnoreCase));
    True(PathSafety.IsContainedBy(refreshed.HandoffPath, Path.Combine(fixture.StateRoot, "guest-core", "handoff")));
    False(File.Exists(verified.HandoffPath));
    True(File.Exists(refreshed.HandoffPath));
    Equal(refreshed.HandoffSha256, await PathSafety.Sha256FileAsync(refreshed.HandoffPath));

    using var original = JsonDocument.Parse(fixture.OriginalHandoffJson);
    using var replacement = JsonDocument.Parse(await File.ReadAllTextAsync(refreshed.HandoffPath));
    Equal(launchTimestamp, replacement.RootElement.GetProperty("createdAtUnixMs").GetInt64());
    foreach (var name in new[]
             {
                 "schemaVersion", "projectUuid", "baselineRevision", "manifestHash", "descriptorHash",
                 "ownerKeyId", "publisherKeyId", "activeProjectPath", "sessionJoinCode",
             })
    {
        Equal(original.RootElement.GetProperty(name).GetRawText(), replacement.RootElement.GetProperty(name).GetRawText());
    }
    False(replacement.RootElement.TryGetProperty("authenticationToken", out _));
    False(replacement.RootElement.TryGetProperty("accessCode", out _));

    UnityLaunchPolicy.DeleteRefreshedHandoff(refreshed);
    False(File.Exists(refreshed.HandoffPath));
}

static async Task TestRefreshTamperRejectedAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot,
        fixture.StateRoot,
        fixture.Result.RootElement);
    await File.AppendAllTextAsync(verified.HandoffPath, "tamper-after-validation");
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(verified));
}

static async Task TestRefreshFutureTimestampRejectedAsync()
{
    const long launchTimestamp = 1_700_000_000_000;
    await using var fixture = await ActiveFixture.CreateAsync(createdAtUnixMs: launchTimestamp + 6 * 60 * 1000);
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot,
        fixture.StateRoot,
        fixture.Result.RootElement);
    await ThrowsAsync<InvalidDataException>(() =>
        UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(verified, launchTimestamp));
    True(File.Exists(verified.HandoffPath));
}

static async Task TestRefreshRetirementFailureAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync();
    var verified = await UnityLaunchPolicy.ValidateActiveResultAsync(
        fixture.ManagedRoot,
        fixture.StateRoot,
        fixture.Result.RootElement);
    using (var lockStream = new FileStream(verified.HandoffPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        await ThrowsAsync<IOException>(() => UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(verified));
    }

    True(File.Exists(verified.HandoffPath));
    var handoffRoot = Path.Combine(fixture.StateRoot, "guest-core", "handoff");
    Equal(0, Directory.GetFiles(handoffRoot, "unity-launch-*.json").Length);
}

static Task TestUnityStartInfoAsync()
{
    var root = Path.Combine(Path.GetTempPath(), "Unity Editor & safe");
    var editor = Path.Combine(root, "Unity.exe");
    var active = Path.Combine(Path.GetTempPath(), "TeamForge Projects", "123e4567-e89b-42d3-a456-426614174000", "active", "3-abcdefabcdef");
    var handoff = Path.Combine(Path.GetTempPath(), "state", "guest-core", "handoff", "a.json");
    var project = new VerifiedActiveProject(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(active))!)!, active, "6000.0.65f1", handoff, new string('a', 64));
    var verifiedEditor = new VerifiedUnityEditor(editor, "6000.0.65f1");
    const string authenticationToken = "memory-only-access-code";
    var startInfo = UnityLaunchPolicy.CreateUnityOpenStartInfo(verifiedEditor, project, authenticationToken);
    False(startInfo.UseShellExecute);
    Equal(editor, startInfo.FileName);
    Equal(2, startInfo.ArgumentList.Count);
    Equal("-projectPath", startInfo.ArgumentList[0]);
    Equal(active, startInfo.ArgumentList[1]);
    Equal(handoff, startInfo.Environment["TEAMFORGE_GUEST_HANDOFF_PATH"]);
    Equal(new string('a', 64), startInfo.Environment["TEAMFORGE_GUEST_HANDOFF_SHA256"]);
    Equal(authenticationToken, startInfo.Environment[UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable]);
    False(startInfo.Environment.ContainsKey("TEAMFORGE_WORKSPACE_ROOT"));
    var unauthenticated = UnityLaunchPolicy.CreateUnityOpenStartInfo(verifiedEditor, project);
    False(unauthenticated.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable));
    Throws<InvalidDataException>(() => UnityLaunchPolicy.CreateUnityOpenStartInfo(verifiedEditor, project, "bad\ncode"));
    return Task.CompletedTask;
}

static Task TestUnityCapabilityMismatchAsync()
{
    var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), "2022.3.62f1");
    var project = new VerifiedActiveProject(
        Path.Combine(Path.GetTempPath(), "TeamForge Projects"),
        Path.Combine(Path.GetTempPath(), "TeamForge Projects", "123e4567-e89b-42d3-a456-426614174000", "active", "3-abcdefabcdef"),
        "6000.0.65f1",
        Path.Combine(Path.GetTempPath(), "state", "guest-core", "handoff", "a.json"),
        new string('a', 64));
    try
    {
        UnityLaunchPolicy.CreateUnityOpenStartInfo(editor, project);
    }
    catch (InvalidDataException)
    {
        return Task.CompletedTask;
    }

    throw new InvalidOperationException("Expected mismatched verified Unity capability to be rejected.");
}

static Task TestReceiveProgressAsync()
{
    ReceiveProgressPresentation Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReceiveProgressPresentation.FromMessage(document.RootElement);
    }

    var lowSpace = Read("""{"state":"Materializing","completedFiles":2,"totalFiles":4,"stagingSpace":{"comparison":"below_payload","logicalFileBytes":10,"availableBytes":"4"}}""");
    Equal<double?>(50, lowSpace.Percent);
    True(lowSpace.StatusText.Contains("not be enough free space", StringComparison.Ordinal));
    foreach (var json in new[]
    {
        """{"state":"Materializing","stagingSpace":{"comparison":"unknown","logicalFileBytes":10,"availableBytes":null}}""",
        """{"state":"Materializing","stagingSpace":{"comparison":"below_payload","logicalFileBytes":10,"availableBytes":"12"}}""",
        """{"state":"Materializing","stagingSpace":{"comparison":"below_payload","logicalFileBytes":10,"availableBytes":"-1"}}""",
        """{"state":"Verifying","stagingSpace":{"comparison":"below_payload","logicalFileBytes":10,"availableBytes":"4"}}""",
    }) True(!Read(json).StatusText.Contains("not be enough free space", StringComparison.Ordinal));

    var downloading = Read("""{"state":"Downloading","completedBytes":25,"totalBytes":100}""");
    Equal("downloading", downloading.TransferState);
    Equal<double?>(25, downloading.Percent);
    True(!downloading.IsIndeterminate);
    True(downloading.StatusText.Contains("Receiving", StringComparison.Ordinal));
    var verifying = Read("""{"state":"Verifying","completedBytes":100,"totalBytes":100,"percent":100}""");
    Equal("verifying", verifying.TransferState);
    True(verifying.IsIndeterminate);
    True(verifying.StatusText.Contains("Verifying", StringComparison.Ordinal));
    foreach (var state in new[] { "Discovering", "AwaitingTrust", "Activating", "DirectTransferUnavailable", "Rejected" })
    {
        var progress = Read(JsonSerializer.Serialize(new { state, percent = 100 }));
        True(progress.IsIndeterminate);
        True(progress.TransferState != "receiving");
    }
    foreach (var json in new[]
    {
        """{"percent":"NaN"}""", """{"percent":"Infinity"}""",
        """{"percent":1e999}""", """{"completedBytes":-1,"totalBytes":10}""",
        """{"completedBytes":5,"totalBytes":0}""", "null", "[]",
    }) True(Read(json).IsIndeterminate);
    Equal<double?>(100, Read("""{"completedBytes":1e300,"totalBytes":1e-300}""").Percent);
    Equal<double?>(50, Read("""{"receivedBytes":"50","totalBytes":"100"}""").Percent);
    Equal<double?>(25, Read("""{"percent":"NaN","completedBytes":25,"totalBytes":100}""").Percent);
    Equal<double?>(100, Read("""{"percent":150}""").Percent);
    Equal<double?>(0, Read("""{"percent":-10}""").Percent);
    Equal("explicit feedback", Read("""{"state":"Verifying","message":"explicit feedback"}""").StatusText);
    Equal("legacy stage", Read("""{"stage":"legacy stage"}""").StatusText);
    var downloadingWithChunks = Read("""{"state":"Downloading","completedBytes":25,"totalBytes":100,"completedChunks":2,"totalChunks":3}""");
    Equal("Receiving project data… 2 of 3 chunks verified.", downloadingWithChunks.StatusText);
    Equal<double?>(25, downloadingWithChunks.Percent);  // unequal chunk sizes: bytes still drive the bar
    var resumed = Read("""{"state":"Downloading","completedBytes":25,"totalBytes":100,"completedChunks":2,"totalChunks":3,"resumedChunks":1}""");
    Equal("Receiving project data… 2 of 3 chunks verified (1 reused from cache).", resumed.StatusText);
    Equal<double?>(25, resumed.Percent);
    foreach (var value in new[] { "0", "-1", "3", "1.5", "\"1\"", "9007199254740992" })
    {
        var invalidReuse = Read("{\"state\":\"Downloading\",\"completedChunks\":2,\"totalChunks\":3,\"resumedChunks\":" + value + "}");
        Equal("Receiving project data… 2 of 3 chunks verified.", invalidReuse.StatusText);
    }
    Equal("custom progress", Read("""{"state":"Downloading","completedChunks":2,"totalChunks":3,"resumedChunks":1,"message":"custom progress"}""").StatusText);
    Equal("Receiving project data… 0 of 3 chunks verified.", Read("""{"state":"Downloading","completedChunks":0,"totalChunks":3}""").StatusText);
    // Same chunk count, radically different sizes: neither count nor progress percent estimates traffic.
    var split = Read("""{"state":"Downloading","completedBytes":1572877,"totalBytes":3145754,"completedChunks":2,"totalChunks":3,"resumedChunks":1,"resumedBytes":1572864,"transferredBytes":13}""");
    Equal<double?>(50, split.Percent);
    True(split.StatusText.EndsWith($"{1.5m:0.##} MiB reused locally, 13 B newly received.", StringComparison.Ordinal));
    foreach (var pair in new[] { (0, 255), (242, 13), (255, 0) })
    {
        var final = Read(JsonSerializer.Serialize(new {state = "Verifying", completedBytes = 255, totalBytes = 255, resumedBytes = pair.Item1, transferredBytes = pair.Item2}));
        Equal("verifying", final.TransferState);
        True(final.IsIndeterminate);
        True(final.StatusText.EndsWith($"{pair.Item1} B reused locally, {pair.Item2} B newly received.", StringComparison.Ordinal));
    }
    foreach (var fields in new[] { """{"totalBytes":100,"completedBytes":20,"resumedBytes":19}""",
        """{"totalBytes":100,"completedBytes":20,"transferredBytes":1}""",
        """{"totalBytes":100,"completedBytes":20,"resumedBytes":19,"transferredBytes":2}""",
        """{"totalBytes":19,"completedBytes":20,"resumedBytes":19,"transferredBytes":1}""",
        """{"totalBytes":100,"completedBytes":20,"resumedBytes":-1,"transferredBytes":21}""",
        """{"totalBytes":100,"completedBytes":20,"resumedBytes":"19","transferredBytes":1}""",
        """{"totalBytes":9007199254740992,"completedBytes":9007199254740992,"resumedBytes":0,"transferredBytes":9007199254740992}""" })
    {
        var feedback = Read("{\"state\":\"Downloading\"," + fields[1..]);
        Equal("Receiving project data…", feedback.StatusText);
    }
    Equal("explicit feedback", Read("""{"state":"Downloading","completedBytes":20,"totalBytes":100,"resumedBytes":19,"transferredBytes":1,"message":"explicit feedback"}""").StatusText);
    var afterTransfer = Read("""{"state":"Activating","completedBytes":20,"totalBytes":100,"resumedBytes":19,"transferredBytes":1}""");
    Equal("Activating the verified Project…", afterTransfer.StatusText);
    var allChunksWithoutBytes = Read("""{"state":"Downloading","completedChunks":3,"totalChunks":3}""");
    Equal("Receiving project data… 3 of 3 chunks verified.", allChunksWithoutBytes.StatusText);
    Equal("downloading", allChunksWithoutBytes.TransferState);
    True(allChunksWithoutBytes.IsIndeterminate);
    var maximumExactCounters = Read("""{"state":"Downloading","completedBytes":1,"totalBytes":2,"completedChunks":9007199254740990,"totalChunks":9007199254740991}""");
    Equal($"Receiving project data… {9007199254740990L:N0} of {9007199254740991L:N0} chunks verified.", maximumExactCounters.StatusText);
    Equal<double?>(50, maximumExactCounters.Percent);
    Equal("custom progress", Read("""{"state":"Downloading","completedChunks":2,"totalChunks":3,"message":"custom progress"}""").StatusText);
    Equal("Project data received. Verifying files before opening Unity…", Read("""{"state":"Verifying","completedChunks":2,"totalChunks":3}""").StatusText);
    foreach (var counters in new[] { """{"completedChunks":4,"totalChunks":3}""", """{"completedChunks":0,"totalChunks":0}""",
        """{"completedChunks":-1,"totalChunks":3}""", """{"completedChunks":1.5,"totalChunks":3}""",
        """{"completedChunks":"1","totalChunks":3}""", """{"completedChunks":1,"totalChunks":9007199254740992}""",
        """{"completedChunks":1}""" })
    {
        var json = counters.Insert(1, "\"state\":\"Downloading\",");
        Equal("Receiving project data…", Read(json).StatusText);
    }
    var unsafeStatus = Read(JsonSerializer.Serialize(new { state = "Downloading", message = "ok\r\nFAKE ERROR\t" + new string('x', 1000) }));
    True(unsafeStatus.StatusText.StartsWith("okFAKE ERROR", StringComparison.Ordinal));
    Equal(240, unsafeStatus.StatusText.Length);
    True(!unsafeStatus.StatusText.Any(char.IsControl));
    Equal("Receiving project data…", Read(JsonSerializer.Serialize(new { message = "\n\r" })).StatusText);

    string DisplayStatus(string value) => Read(JsonSerializer.Serialize(new { state = "Downloading", message = value })).StatusText;
    Equal("프로젝트 🚀 𠀀 준비", DisplayStatus("프로젝트 🚀 𠀀 준비"));
    var nearLimit = new string('x', 238);
    Equal(nearLimit + "🚀", DisplayStatus("\r\n" + nearLimit + "🚀z"));
    Equal(nearLimit + "x", DisplayStatus(nearLimit + "x🚀z"));
    Equal("ab", DisplayStatus("a\U000E0020b")); // Supplementary format control remains hidden.
    return Task.CompletedTask;
}

static Task TestBaselineUnavailableRecoveryAsync()
{
    var first = RecoveryUx.Resolve("baseline_unavailable", new DiagnosticContext());
    Equal("The Host Project is not ready to receive", first.Title);
    True(first.Message.Contains("publish", StringComparison.Ordinal));
    True(first.Message.Contains("then retry", StringComparison.Ordinal));
    True(first.Actions.SequenceEqual(new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));

    var incomplete = RecoveryUx.Resolve("baseline_unavailable",
        new DiagnosticContext { PreviousVerifiedActiveAvailable = true });
    False(incomplete.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));

    const string prior = "fixture-already-verified-active";
    var existing = RecoveryUx.Resolve("baseline_unavailable",
        new DiagnosticContext { PreviousVerifiedActiveAvailable = true, ActivePath = prior });
    True(existing.Actions.SequenceEqual(new[]
    {
        RecoveryActionKind.Retry, RecoveryActionKind.OpenExistingVerifiedProject, RecoveryActionKind.CopyDiagnostics,
    }));
    False(existing.Message.Contains(prior, StringComparison.Ordinal));
    return Task.CompletedTask;
}

static Task TestDeclinedPublisherRecoveryAsync()
{
    var firstReceive = RecoveryUx.Resolve("publisher_not_trusted", new DiagnosticContext());
    Equal("Publisher approval declined", firstReceive.Title);
    True(firstReceive.Message.Contains("Confirm it with the Host before approving", StringComparison.Ordinal));
    True(firstReceive.Actions.SequenceEqual(new[]
    {
        RecoveryActionKind.Retry,
        RecoveryActionKind.PasteNewInvite,
        RecoveryActionKind.CopyDiagnostics,
    }));

    var previous = new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    };
    var declined = RecoveryUx.Resolve("publisher_not_trusted", previous);
    True(declined.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    False(declined.Actions.Contains(RecoveryActionKind.UseLatestProject));
    var update = RecoveryUx.Resolve("project_update_declined", previous);
    Equal("Project update declined", update.Title);
    True(update.Actions.Contains(RecoveryActionKind.ReviewProjectUpdateAgain));
    return Task.CompletedTask;
}

static Task TestMatchingCopyRecoveryAsync()
{
    var codes = new[]
    {
        "matching_copy_path_unavailable", "matching_copy_descriptor_unavailable", "matching_copy_identity_mismatch",
        "matching_copy_version_mismatch", "matching_copy_identity_changed", "matching_copy_scan_limit",
        "matching_copy_scan_failed",
    };
    foreach (var code in codes)
    {
        var first = RecoveryUx.Resolve(code, new DiagnosticContext());
        Equal("The selected copy could not be reused", first.Title);
        True(first.Message.Contains("Retry without using the selected copy", StringComparison.Ordinal));
        True(first.Actions.SequenceEqual(new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));
        var withPrevious = RecoveryUx.Resolve(code, new DiagnosticContext
        {
            PreviousVerifiedActiveAvailable = true,
            ActivePath = "previous-verified-fixture",
        });
        True(withPrevious.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
        False(withPrevious.Message.Contains("previous-verified-fixture", StringComparison.Ordinal));
    }
    var picker = RecoveryUx.Resolve("matching_copy_picker_unavailable", new DiagnosticContext());
    Equal("The folder picker could not open", picker.Title);
    True(picker.Message.Contains("Retry without using a copy", StringComparison.Ordinal));
    True(picker.Actions.SequenceEqual(new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));
    return Task.CompletedTask;
}

static Task TestWp5RecoveryModelAsync()
{
    var transferOnlyInvite = RecoveryUx.Resolve("realtime_session_missing", new DiagnosticContext());
    Equal("This invite is for transfer only", transferOnlyInvite.Title);
    True(transferOnlyInvite.Message.Contains("new signed Collaboration Invite", StringComparison.Ordinal));
    True(transferOnlyInvite.Actions.SequenceEqual(new[]
    {
        RecoveryActionKind.PasteNewInvite,
        RecoveryActionKind.CopyDiagnostics,
    }));
    var transferOnlyWithPrevious = RecoveryUx.Resolve("realtime_session_missing", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(transferOnlyWithPrevious.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    False(transferOnlyWithPrevious.Actions.Contains(RecoveryActionKind.Retry));

    var replaced = RecoveryUx.Resolve("session_replaced", new DiagnosticContext());
    True(replaced.Message.Contains("earlier session", StringComparison.Ordinal));
    True(replaced.Actions.Contains(RecoveryActionKind.PasteNewInvite));
    False(replaced.Actions.Contains(RecoveryActionKind.Retry));

    var version = RecoveryUx.Resolve("teamforge_version_mismatch", new DiagnosticContext
    {
        LauncherVersion = "0.5.0",
        InviteProductVersion = "0.5.1",
    });
    Equal("TeamForge version mismatch", version.Title);
    True(version.Message.Contains("Invite: TeamForge 0.5.1", StringComparison.Ordinal));
    True(version.Message.Contains("Launcher: TeamForge 0.5.0", StringComparison.Ordinal));

    var metadata = RecoveryUx.Resolve("metadata_too_large", new DiagnosticContext());
    Equal("Project sharing metadata is too large", metadata.Title);
    True(metadata.Message.Contains("not the total project size", StringComparison.Ordinal));
    True(metadata.Message.Contains("Share diagnostics with the Host", StringComparison.Ordinal));
    True(metadata.Message.Contains("TeamForge versions", StringComparison.Ordinal));
    True(metadata.Actions.SequenceEqual(new[] { RecoveryActionKind.CopyDiagnostics }));
    var metadataWithActive = RecoveryUx.Resolve("metadata_too_large", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(metadataWithActive.Actions.SequenceEqual(new[]
    {
        RecoveryActionKind.OpenExistingVerifiedProject,
        RecoveryActionKind.CopyDiagnostics,
    }));
    False(RecoveryUx.Resolve("metadata_too_large", new DiagnosticContext { PreviousVerifiedActiveAvailable = true })
        .Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));

    var staleScene = RecoveryUx.Resolve("scene_baseline_mismatch", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    Equal("Saved Scene does not match the current Host baseline", staleScene.Title);
    True(staleScene.Actions.Contains(RecoveryActionKind.UseLatestProject));
    True(staleScene.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    True(staleScene.Message.Contains("will not bypass", StringComparison.OrdinalIgnoreCase));

    var slowEditor = RecoveryUx.Resolve("unity_version_probe_timeout", new DiagnosticContext
    {
        UnityVersion = "6000.3.21f1",
    });
    Equal("Unity version check timed out", slowEditor.Title);
    True(slowEditor.Message.Contains("could not verify Unity 6000.3.21f1 in time", StringComparison.Ordinal));
    True(slowEditor.Actions.Contains(RecoveryActionKind.ChooseUnityExecutable));
    var inaccessibleEditor = RecoveryUx.Resolve("unity_executable_unavailable", new DiagnosticContext
    {
        UnityVersion = "6000.3.21f1",
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    Equal("Unity Editor could not be checked", inaccessibleEditor.Title);
    True(inaccessibleEditor.Message.Contains("accessible Unity.exe for Unity 6000.3.21f1", StringComparison.Ordinal));
    True(inaccessibleEditor.Actions.Contains(RecoveryActionKind.ChooseUnityExecutable));
    True(inaccessibleEditor.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));

    var wrongEditor = RecoveryUx.Resolve("unity_version_mismatch", new DiagnosticContext());
    False(string.Equals(wrongEditor.Title, slowEditor.Title, StringComparison.Ordinal));

    var wrongCode = RecoveryUx.Resolve("access_code_incorrect", new DiagnosticContext());
    True(wrongCode.Actions.Contains(RecoveryActionKind.EnterAccessCodeAgain));
    True(wrongCode.Actions.Contains(RecoveryActionKind.Retry));

    var noCode = RecoveryUx.Resolve("access_code_missing", new DiagnosticContext());
    True(noCode.Message.Contains("not part of the invite", StringComparison.Ordinal));
    True(noCode.Actions.Contains(RecoveryActionKind.EnterAccessCodeAgain));
    True(RecoveryUx.Resolve("project_already_open", new DiagnosticContext()).Message.Contains("close that Unity", StringComparison.Ordinal));

    var openProject = Directory.CreateTempSubdirectory("tf-open-project-").FullName;
    try
    {
        False(UnityLaunchPolicy.IsOpenInUnity(openProject));
        var lockFile = Path.Combine(Directory.CreateDirectory(Path.Combine(openProject, "Temp")).FullName, "UnityLockfile");
        using (File.Create(lockFile)) True(UnityLaunchPolicy.IsOpenInUnity(openProject));
        False(UnityLaunchPolicy.IsOpenInUnity(openProject));
    }
    finally { Directory.Delete(openProject, true); }

    foreach (var code in new[] { "coordinator_error", "coordinator_closed", "coordinator_timeout", "host_unreachable" })
    {
        foreach (var (available, path) in new[] {
            (false, ""), (true, ""), (false, "fixture-verified-active"), (true, "fixture-verified-active"),
        })
        {
            var recovery = RecoveryUx.Resolve(code, new DiagnosticContext
            {
                PreviousVerifiedActiveAvailable = available,
                ActivePath = path,
            });
            var expectOpen = available && path.Length > 0;
            Equal("Host cannot be reached", recovery.Title);
            True(recovery.Actions.SequenceEqual(expectOpen
                ? new[] { RecoveryActionKind.Retry, RecoveryActionKind.OpenExistingVerifiedProject, RecoveryActionKind.CopyDiagnostics }
                : new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));
            Equal(expectOpen, recovery.Message.Contains("does not join the session", StringComparison.Ordinal));
        }
    }

    var port = RecoveryUx.Resolve("port_conflict", new DiagnosticContext { Role = "Host" });
    Equal("Collaboration service is already using this port", port.Title);
    True(port.Message.Contains("did not stop the unknown process", StringComparison.Ordinal));

    var transfer = RecoveryUx.Resolve("required_revision_download_failed", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(transfer.Message.Contains("previous verified project is still safe", StringComparison.OrdinalIgnoreCase));
    True(transfer.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));

    var superseded = RecoveryUx.Resolve("guest_online_project_superseded", new DiagnosticContext());
    True(superseded.Actions.Contains(RecoveryActionKind.Retry));
    True(superseded.Actions.Contains(RecoveryActionKind.PasteNewInvite));
    False(superseded.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    var supersededWithOffline = RecoveryUx.Resolve("guest_online_project_superseded", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true, ActivePath = "verified-local-copy",
    });
    True(supersededWithOffline.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));

    var failedHandoff = RecoveryUx.Resolve("guest_handoff_write_failed", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActiveRevision = 2,
        ActivePath = @"C:\TF\project\active\2-abcdefabcdef",
    });
    True(failedHandoff.Title.Contains("did not open", StringComparison.Ordinal));
    True(failedHandoff.Message.Contains("same invite", StringComparison.Ordinal));
    True(failedHandoff.Actions.SequenceEqual(new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));

    var failedActivation = RecoveryUx.Resolve("guest_activation_failed", new DiagnosticContext());
    Equal("TeamForge could not prepare the project on this PC", failedActivation.Title);
    True(failedActivation.Message.Contains("writable", StringComparison.Ordinal));
    True(failedActivation.Message.Contains("free space", StringComparison.Ordinal));
    False(failedActivation.Message.Contains("Host", StringComparison.OrdinalIgnoreCase));
    True(failedActivation.Actions.SequenceEqual(new[] { RecoveryActionKind.Retry, RecoveryActionKind.CopyDiagnostics }));
    var failedActivationWithPrevious = RecoveryUx.Resolve("guest_activation_failed", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(failedActivationWithPrevious.Message.Contains("If the Open existing verified project button is available, you can use it instead.", StringComparison.Ordinal));
    True(failedActivationWithPrevious.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    var incompletePrevious = RecoveryUx.Resolve("guest_activation_failed", new DiagnosticContext { PreviousVerifiedActiveAvailable = true });
    False(incompletePrevious.Message.Contains("If the Open existing verified project button is available, you can use it instead.", StringComparison.Ordinal));
    False(incompletePrevious.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    True(RecoveryUx.Resolve("direct_transfer_unavailable", new DiagnosticContext())
        .Message.Contains("Keep the Host online", StringComparison.Ordinal));

    var protocol = RecoveryUx.Resolve("runtime_protocol_error", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    Equal("TeamForge Runtime stopped responding", protocol.Title);
    True(protocol.Message.StartsWith("Restart TeamForge Launcher", StringComparison.Ordinal));
    True(protocol.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    var refused = RecoveryUx.Resolve("runtime_start_failed", new DiagnosticContext());
    Equal("TeamForge Runtime could not start", refused.Title);
    True(refused.Message.Contains("entire package", StringComparison.Ordinal));
    True(refused.Actions.SequenceEqual(new[] { RecoveryActionKind.CopyDiagnostics }));
    var integrity = RecoveryUx.Resolve("runtime_integrity_failed", new DiagnosticContext());
    Equal("TeamForge Runtime is damaged", integrity.Title);
    True(integrity.Message.Contains("Reinstall", StringComparison.Ordinal));

    var missingPackage = RecoveryUx.Resolve("active_teamforge_package_missing", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(missingPackage.Message.Contains("publish a new revision", StringComparison.Ordinal));
    True(missingPackage.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    var unverified = RecoveryUx.Resolve("destination_contains_unmanaged_content", new DiagnosticContext
    {
        DetailedErrorMessage = "fixture raw path",
        PreviousVerifiedActiveAvailable = true,
    });
    Equal("TeamForge cannot verify this Projects folder", unverified.Title);
    True(unverified.Message.Contains("separate empty folder", StringComparison.Ordinal));
    True(unverified.Message.Contains("verified backup", StringComparison.Ordinal));
    True(unverified.Message.Contains("Choose an existing copy and receive", StringComparison.Ordinal));
    True(unverified.Message.Contains("without changing that copy", StringComparison.Ordinal));
    False(unverified.Message.Contains("fixture raw path", StringComparison.Ordinal));
    True(unverified.Actions.SequenceEqual(new[] { RecoveryActionKind.ChooseProjectsFolder, RecoveryActionKind.CopyDiagnostics }));
    var nested = RecoveryUx.Resolve("destination_is_project_directory", new DiagnosticContext());
    True(nested.Actions.SequenceEqual(new[] { RecoveryActionKind.ChooseProjectsFolder, RecoveryActionKind.CopyDiagnostics }));

    foreach (var code in new[] { "destination_invalid", "unsafe_guest_destination", "invalid_guest_destination", "destination_overlaps_runtime" })
    {
        var folder = RecoveryUx.Resolve(code, new DiagnosticContext { DetailedErrorMessage = "private fixture path" });
        True(folder.Actions.SequenceEqual(new[] { RecoveryActionKind.ChooseProjectsFolder, RecoveryActionKind.CopyDiagnostics }));
        False(folder.Title.Contains("too long", StringComparison.OrdinalIgnoreCase));
        False(folder.Message.Contains("private fixture path", StringComparison.Ordinal));
        False(folder.Actions.Contains(RecoveryActionKind.Retry));
    }
    var runtimeOverlap = RecoveryUx.Resolve("destination_overlaps_runtime", new DiagnosticContext());
    True(runtimeOverlap.Message.Contains("Runtime", StringComparison.Ordinal));
    True(runtimeOverlap.Message.Contains("separate", StringComparison.OrdinalIgnoreCase));
    True(runtimeOverlap.Message.Contains("neither contains nor is inside", StringComparison.Ordinal));

    var identity = RecoveryUx.Resolve("invalid_project_metadata", new DiagnosticContext());
    True(identity.Message.Contains("verified backup", StringComparison.Ordinal));
    False(identity.Actions.Contains(RecoveryActionKind.Retry));

    var nameTooLong = RecoveryUx.Resolve("project_destination_name_too_long", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true,
        ActivePath = @"C:\TF\project\active\1-abcdefabcdef",
    });
    True(nameTooLong.Message.Contains("publish again", StringComparison.Ordinal));
    True(nameTooLong.Actions.Contains(RecoveryActionKind.ChooseShorterProjectLocation));
    True(nameTooLong.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    False(RecoveryUx.Resolve("project_destination_name_too_long", new DiagnosticContext())
        .Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
    return Task.CompletedTask;
}

static Task TestWp5DiagnosticRedactionAsync()
{
    const string accessCode = "memory-only-access-code";
    const string bearer = "secret-bearer-value";
    var history = new DiagnosticHistory();
    for (var index = 0; index < 40; index++)
    {
        history.Add("receive", "access_code_incorrect", $"accessCode={accessCode} item={index}; Authorization: Bearer {bearer}", accessCode, bearer);
    }
    Equal(32, history.Entries.Count);
    var bundle = history.BuildCopyBundle(new DiagnosticContext
    {
        Operation = "receive",
        StableErrorCode = "access_code_incorrect",
        DetailedErrorMessage = $"token={bearer}",
        ProjectIdentity = "123e4567-e89b-42d3-a456-426614174000",
        ManagedRoot = @"C:\TF",
        Endpoint = "http://192.0.2.10:5080",
        PreviousVerifiedActiveAvailable = true,
    }, accessCode, bearer);
    False(bundle.Contains(accessCode, StringComparison.Ordinal));
    False(bundle.Contains(bearer, StringComparison.Ordinal));
    True(bundle.Contains("[redacted]", StringComparison.Ordinal));
    const string basicCredential = "fixture-basic-credential";
    const string digestCredential = "fixture-digest-response";
    var headerHistory = new DiagnosticHistory();
    headerHistory.Add("receive", "header_error", $"before=visible Authorization: Basic {basicCredential}");
    headerHistory.Add("receive", "header_error", $"before=visible Proxy-Authorization: Digest username=fixture, response={digestCredential}");
    const string foldedCredential = "fixture-folded-digest-credential";
    const string foldedProxyCredential = "fixture-folded-proxy-credential";
    headerHistory.Add("receive", "header_error", $"Authorization: Digest username=fixture,\r\n response={foldedCredential}\r\nnext=safe");
    headerHistory.Add("receive", "header_error", $"Proxy-Authorization: Basic fixture\n\tcontinuation={foldedProxyCredential}\nnext=safe");
    const string cookieCredential = "fixture-cookie-credential";
    const string setCookieCredential = "fixture-set-cookie-credential";
    headerHistory.Add("receive", "header_error", $"Cookie: session={cookieCredential}\r\nnext=safe");
    headerHistory.Add("receive", "header_error", $"Set-Cookie: session={setCookieCredential}; HttpOnly\n\tcontinuation=safe\nnext=safe");
    var headerCopy = headerHistory.BuildCopyBundle(new DiagnosticContext
    {
        DetailedErrorMessage = "Authorization:\r\nnext=safe",
    });
    False(headerCopy.Contains(basicCredential, StringComparison.Ordinal));
    False(headerCopy.Contains(digestCredential, StringComparison.Ordinal));
    False(headerCopy.Contains(foldedCredential, StringComparison.Ordinal));
    False(headerCopy.Contains(foldedProxyCredential, StringComparison.Ordinal));
    False(headerCopy.Contains(cookieCredential, StringComparison.Ordinal));
    False(headerCopy.Contains(setCookieCredential, StringComparison.Ordinal));
    True(headerCopy.Contains("next=safe", StringComparison.Ordinal));
    True(headerCopy.Contains("before=visible", StringComparison.Ordinal));
    Equal("Authorization:[redacted]\r\nnext=safe", DiagnosticHistory.Redact("Authorization:\r\nnext=safe"));
    Equal("Authorization:[redacted]\nnext=safe", DiagnosticHistory.Redact("Authorization:\nnext=safe"));
    True(bundle.Contains("123e4567…4000", StringComparison.Ordinal));
    True(bundle.Contains("Previous verified Active available: yes", StringComparison.Ordinal));
    False(DiagnosticHistory.Redact(@"C:\Users\<user>\Documents\TF").Contains("<user>", StringComparison.Ordinal));
    var coalesced = new DiagnosticHistory();
    coalesced.Add("receive", "path_budget_risk_detected", "same");
    coalesced.Add("receive", "path_budget_risk_detected", "same");
    Equal(1, coalesced.Entries.Count);
    True(coalesced.Entries[0].Detail.EndsWith("(x2)", StringComparison.Ordinal));
    return Task.CompletedTask;
}

static Task TestDiagnosticUnicodeBoundaryAsync()
{
    // A project name can contain supplementary characters (for example, emoji).
    const string emoji = "😀";
    var strictUtf8 = new UTF8Encoding(false, true);
    var splitsPair = new string('a', 2047) + emoji + " then more detail";
    var fitsPair = new string('b', 2046) + emoji + " then more detail";
    var history = new DiagnosticHistory();
    history.Add("receive", "fixture_error", splitsPair);

    _ = strictUtf8.GetBytes(history.Entries[0].Detail);
    Equal(new string('a', 2047) + "…", history.Entries[0].Detail);
    Equal(new string('b', 2046) + emoji + "…", DiagnosticHistory.Redact(fitsPair));

    var bundle = history.BuildCopyBundle(new DiagnosticContext { DetailedErrorMessage = fitsPair });
    _ = strictUtf8.GetBytes(bundle);
    True(bundle.Contains(emoji + "…", StringComparison.Ordinal));
    False(bundle.Contains("then more detail", StringComparison.Ordinal));
    return Task.CompletedTask;
}

static Task TestWp5PathBudgetAsync()
{
    var shortPath = UnityPathBudgetPolicy.Assess(@"C:\TF", "123e4567-e89b-42d3-a456-426614174000");
    var longPath = UnityPathBudgetPolicy.Assess(
        @"D:\Very Long TeamForge Projects Root Used For Unity Package Cache Risk And Generated Assets",
        "123e4567-e89b-42d3-a456-426614174000");
    False(shortPath.HighRisk);
    True(longPath.HighRisk);
    True(longPath.EstimatedGeneratedPathLength >= UnityPathBudgetPolicy.HighRiskPathLength);
    var recovery = RecoveryUx.Resolve("path_length_risk", new DiagnosticContext());
    True(recovery.Actions.Contains(RecoveryActionKind.ChooseShorterProjectLocation));
    return Task.CompletedTask;
}

static async Task TestWp5ExistingActiveAsync()
{
    const string projectUuid = "123e4567-e89b-42d3-a456-426614174000";
    var manifest = new string('a', 64);
    await using var fixture = await ActiveFixture.CreateAsync(activeName: "3-aaaaaaaaaaaa");
    var project = await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot,
        fixture.ActivePath,
        "6000.0.65f1",
        projectUuid,
        3,
        manifest);
    var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), "6000.0.65f1");
    var start = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, project);
    Equal("-projectPath", start.ArgumentList[0]);
    Equal(fixture.ActivePath, start.ArgumentList[1]);
    Equal(projectUuid, project.ProjectUuid);
    Equal(3L, project.BaselineRevision);
    Equal(manifest, project.ManifestSha256);
    False(start.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"));
    False(start.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable));
    await ThrowsAsync<InvalidDataException>(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot,
        fixture.ActivePath,
        "6000.0.65f1",
        projectUuid,
        4,
        manifest));
}

static async Task TestRiskyExistingActiveLaunchPreparationAsync()
{
    const string projectUuid = "123e4567-e89b-42d3-a456-426614174000";
    var manifest = new string('a', 64);
    await using var fixture = await ActiveFixture.CreateAsync(
        activeName: "3-aaaaaaaaaaaa",
        rootPadding: new string('길', 90));
    var project = await UnityLaunchPolicy.ValidateExistingActiveAsync(
        fixture.ManagedRoot,
        fixture.ActivePath,
        "6000.0.65f1",
        projectUuid,
        3,
        manifest);
    True(PathBudgetAnalyzer.AssessActivePath(project.ActivePath).HighRisk);
    var aliasRoot = Path.Combine(Path.GetTempPath(), "tfx-launch", Guid.NewGuid().ToString("N"));
    try
    {
        var prepared = await UnityPathStrategy.PrepareAsync(project, aliasRoot);
        Equal(PathStrategy.ExecutionAlias, prepared.Strategy);
        False(PathBudgetAnalyzer.AssessActivePath(prepared.UnityVisiblePath).HighRisk);
        var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), project.UnityVersion);
        var start = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, project, prepared);
        Equal(prepared.UnityVisiblePath, start.ArgumentList[1]);
        True(start.Environment.ContainsKey("UPM_CACHE_ROOT"));
        False(start.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"));
        if (prepared.Alias is not null)
        {
            await ExecutionAliasManager.RemoveIfOwnedAsync(prepared.Alias);
            False(Directory.Exists(prepared.Alias.AliasPath));
        }
    }
    finally
    {
        CleanupOwnedAliasRoot(aliasRoot);
    }
}

static async Task TestCanonicalPreparationDoesNotUseAliasAsync()
{
    const string uuid = "123e4567-e89b-42d3-a456-426614174000";
    const string version = "6000.0.65f1";
    var manifest = new string('a', 64);
    // Keep the owned directory short enough for the actual path-budget branch.
    // The separate handoff tests establish the verified records; here we pass
    // both record types directly and exercise only launch-path preparation.
    var root = Directory.CreateTempSubdirectory("tf").FullName;
    try
    {
        var active = Directory.CreateDirectory(Path.Combine(root, "A")).FullName;
        False(PathBudgetAnalyzer.AssessActivePath(active).HighRisk);
        var received = new VerifiedActiveProject(root, active, version, Path.Combine(root, "handoff.json"), manifest,
            launcherStateRoot: root, projectUuid: uuid, baselineRevision: 3, manifestSha256: manifest);
        var reopened = new VerifiedExistingProject(root, active, version, uuid, 3, manifest);
        var aliasRoot = Path.Combine(root, "unavailable-alias-root");
        const string sentinel = "Do not replace or reinterpret this ordinary file.";
        await File.WriteAllTextAsync(aliasRoot, sentinel);
        var entries = Directory.GetFileSystemEntries(root).OrderBy(path => path).ToArray();

        foreach (var prepared in new[]
        {
            await UnityPathStrategy.PrepareAsync(received, aliasRoot),
            await UnityPathStrategy.PrepareAsync(reopened, aliasRoot),
        })
        {
            Equal(PathStrategy.Canonical, prepared.Strategy);
            Equal(active, prepared.CanonicalActivePath);
            Equal(active, prepared.UnityVisiblePath);
            True(prepared.Alias is null);
            prepared.VerifyImmediatelyBeforeLaunch();
        }

        Equal(sentinel, await File.ReadAllTextAsync(aliasRoot));
        False(Directory.Exists(Path.Combine(aliasRoot, "cache")));
        True(entries.SequenceEqual(Directory.GetFileSystemEntries(root).OrderBy(path => path)));
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static Task TestPathCapabilityAsync()
{
    var enabled = PathCapabilityProbe.FromSignals(1, launcherLongPathAware: true, "NTFS", reparsePointsSupported: true, isLocalFixedDrive: true);
    True(enabled.LongPathsEnabled);
    True(enabled.LauncherLongPathAware);
    True(enabled.ExecutionJunctionSupported);
    var disabled = PathCapabilityProbe.FromSignals(0, launcherLongPathAware: true, "NTFS", true, true);
    False(disabled.LongPathsEnabled);
    var missing = PathCapabilityProbe.FromSignals(null, launcherLongPathAware: true, "ReFS", true, true);
    False(missing.LongPathsEnabled);
    True(missing.ExecutionJunctionSupported);
    var unsupported = PathCapabilityProbe.FromSignals(1, launcherLongPathAware: true, "FAT32", false, true);
    False(unsupported.ExecutionJunctionSupported);

    var risk = PathBudgetAnalyzer.AssessExplicitLength(271);
    True(risk.HighRisk);
    var route = PathStrategyRouter.Select(risk, enabled, executionAliasAvailable: true);
    Equal(PathStrategy.ExecutionAlias, route.Strategy);
    // These are capability fixtures, not physical disk operations.
    var remote = PathCapabilityProbe.FromSignals(1, true, "NTFS", true, false);
    foreach (var refused in new[] { unsupported, remote,
        PathCapabilityProbe.FromSignals(1, true, "NTFS", false, true),
        PathCapabilityProbe.FromSignals(null, true, "unknown", false, true) })
    {
        Equal(PathStrategy.Exhausted, PathStrategyRouter.Select(risk, enabled, refused, true).Strategy);
        Equal(PathStrategy.Exhausted, PathStrategyRouter.Select(risk, refused, enabled, true).Strategy);
    }
    Equal(PathStrategy.ExecutionAlias, PathStrategyRouter.Select(risk, enabled, missing, true).Strategy);
    Equal(PathStrategy.Exhausted, PathStrategyRouter.Select(risk, enabled, enabled, false).Strategy);
    Equal(PathStrategy.Canonical, PathStrategyRouter.Select(
        PathBudgetAnalyzer.AssessExplicitLength(200), unsupported, remote, false).Strategy);
    return Task.CompletedTask;
}

static Task TestPathBudgetBoundariesAsync()
{
    False(PathBudgetAnalyzer.AssessExplicitLength(259).HighRisk);
    True(PathBudgetAnalyzer.AssessExplicitLength(260).HighRisk);
    True(PathBudgetAnalyzer.AssessExplicitLength(263).HighRisk);
    True(PathBudgetAnalyzer.AssessExplicitLength(271).HighRisk);
    var unicode = PathBudgetAnalyzer.AssessActivePath(@"C:\사용자 이름\팀 포지 프로젝트\프로젝트", "Library/PackageCache/패키지/파일.asset");
    Equal(unicode.ActivePathLength + "Library/PackageCache/패키지/파일.asset".Length + 1, unicode.EstimatedGeneratedPathLength);
    return Task.CompletedTask;
}

static Task TestManagedRootSelectorAsync()
{
    var candidates = new[]
    {
        new ManagedRootCandidate(@"C:\Users\<user>\Documents\TeamForge Projects", true, true, true, false, 271),
        new ManagedRootCandidate(@"C:\Users\<user>\TF", true, true, true, false, 224),
        new ManagedRootCandidate(@"D:\TF", true, true, false, false, 203),
    };
    var selected = ManagedRootSelector.Select(candidates);
    Equal(@"C:\Users\<user>\TF", selected.Path);
    Throws<InvalidDataException>(() => ManagedRootSelector.Select(new[]
    {
        new ManagedRootCandidate(@"C:\TF", false, true, true, false, 180),
        new ManagedRootCandidate(@"\\server\share\TF", true, false, true, false, 180),
    }));
    return Task.CompletedTask;
}

static Task TestAliasAllocatorAsync()
{
    const string project = "123e4567-e89b-42d3-a456-426614174000";
    const string manifest = "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd";
    var first = PathAliasAllocator.Allocate(project, 2, manifest, Array.Empty<string>());
    var again = PathAliasAllocator.Allocate(project, 2, manifest, Array.Empty<string>());
    Equal(first, again);
    True(first.Length <= 18);
    var expanded = PathAliasAllocator.Allocate(project, 2, manifest, new[] { first });
    False(string.Equals(first, expanded, StringComparison.OrdinalIgnoreCase));
    True(expanded.Length > first.Length);
    return Task.CompletedTask;
}

static Task TestToolchainEnvironmentAsync()
{
    var original = Environment.GetEnvironmentVariable("UPM_CACHE_ROOT");
    var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "safe",
        ["UPM_CACHE_ROOT"] = @"C:\user-global",
    };
    var cacheRoot = OperatingSystem.IsWindows() ? @"C:\TFX\cache" : Path.Combine(Path.GetTempPath(), "TeamForge cache fixture");
    ToolchainPathEnvironment.ApplyUnityCaches(environment, cacheRoot);
    Equal(Path.Combine(cacheRoot, "upm"), environment["UPM_CACHE_ROOT"]);
    Equal(Path.Combine(cacheRoot, "npm"), environment["UPM_NPM_CACHE_PATH"]);
    Equal(Path.Combine(cacheRoot, "git-lfs"), environment["UPM_GIT_LFS_CACHE_PATH"]);
    Equal(original, Environment.GetEnvironmentVariable("UPM_CACHE_ROOT"));
    return Task.CompletedTask;
}

static async Task TestExecutionAliasLifecycleAsync()
{
    var scratch = Path.Combine(Path.GetTempPath(), "teamforge-path-alias-tests", Guid.NewGuid().ToString("N"));
    var target = Path.Combine(scratch, "target");
    var root = Path.Combine(scratch, "aliases");
    Directory.CreateDirectory(target);
    try
    {
        var identity = new ExecutionAliasIdentity(
            "123e4567-e89b-42d3-a456-426614174000",
            2,
            "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd");
        var created = await ExecutionAliasManager.PrepareAsync(root, target, identity);
        True(created.WasCreated);
        True(Directory.Exists(created.AliasPath));
        var reused = await ExecutionAliasManager.PrepareAsync(root, target, identity);
        False(reused.WasCreated);
        Equal(created.AliasPath, reused.AliasPath);
        await ExecutionAliasManager.RemoveIfOwnedAsync(created);
        False(Directory.Exists(created.AliasPath));
    }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}

static async Task TestExecutionAliasStagingFailureAsync()
{
    var scratch = Path.Combine(Path.GetTempPath(), "teamforge-alias-stage-tests", Guid.NewGuid().ToString("N"));
    var target = Path.Combine(scratch, "target");
    var root = Path.Combine(scratch, "aliases");
    Directory.CreateDirectory(target);
    var sentinel = Path.Combine(target, "fixture.txt");
    File.WriteAllText(sentinel, "preserve canonical fixture");
    var identity = new ExecutionAliasIdentity("123e4567-e89b-42d3-a456-426614174000", 7, new string('a', 64));
    var final = Path.Combine(root, PathAliasAllocator.Allocate(identity.ProjectUuid, identity.Revision, identity.ManifestSha256, Array.Empty<string>()));
    string? failedStage = null;
    PreparedExecutionAlias? prepared = null;
    try
    {
        await ThrowsAsync<IOException>(() => ExecutionAliasManager.PrepareWithCreatorAsync(root, target, identity, (stage, _) =>
        {
            failedStage = stage;
            Directory.CreateDirectory(stage);
            throw new System.ComponentModel.Win32Exception(5, "fixture native open failure");
        }));
        False(Directory.Exists(final));
        True(failedStage is not null && Directory.Exists(failedStage));
        prepared = await ExecutionAliasManager.PrepareAsync(root, target, identity);
        Equal(final, prepared.AliasPath);
        var again = await ExecutionAliasManager.PrepareAsync(root, target, identity);
        False(again.WasCreated);
        True(Directory.Exists(failedStage!));
        Equal("preserve canonical fixture", File.ReadAllText(sentinel));
        await ExecutionAliasManager.RemoveIfOwnedAsync(prepared);
        prepared = null;

        // Simulate a competitor claiming the final path while our staged
        // junction is created. Neither its directory nor its owner file may
        // be deleted by our failed publication.
        var competitor = final + ".owner.json";
        string? contenderStage = null;
        try
        {
            await ThrowsAsync<IOException>(() => ExecutionAliasManager.PrepareWithCreatorAsync(root, target, identity, (stage, dest) =>
            {
                contenderStage = stage;
                WindowsJunction.Create(stage, dest);
                Directory.CreateDirectory(final);
                File.WriteAllText(Path.Combine(final, "foreign.txt"), "foreign data");
                File.WriteAllText(competitor, "foreign record");
            }));
            Equal("foreign data", File.ReadAllText(Path.Combine(final, "foreign.txt")));
            Equal("foreign record", File.ReadAllText(competitor));
            Equal("preserve canonical fixture", File.ReadAllText(sentinel));
        }
        finally
        {
            if (contenderStage is not null && WindowsJunction.TryInspect(contenderStage, out _, out _))
                Directory.Delete(contenderStage);
        }
    }
    finally
    {
        if (prepared is not null) await ExecutionAliasManager.RemoveIfOwnedAsync(prepared);
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}

static async Task TestExecutionAliasAttackAsync()
{
    var scratch = Path.Combine(Path.GetTempPath(), "teamforge-path-alias-negative-tests", Guid.NewGuid().ToString("N"));
    var target = Path.Combine(scratch, "target");
    var unrelatedRoot = Path.Combine(scratch, "unrelated");
    var ownedRoot = Path.Combine(scratch, "owned");
    Directory.CreateDirectory(target);
    Directory.CreateDirectory(unrelatedRoot);
    var identity = new ExecutionAliasIdentity(
        "123e4567-e89b-42d3-a456-426614174000",
        7,
        "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd");
    try
    {
        await ThrowsAsync<InvalidDataException>(() => ExecutionAliasManager.PrepareAsync(unrelatedRoot, target, identity));
        var created = await ExecutionAliasManager.PrepareAsync(ownedRoot, target, identity);
        Directory.Delete(created.AliasPath);
        Directory.CreateDirectory(created.AliasPath);
        await ThrowsAsync<InvalidDataException>(() => ExecutionAliasManager.PrepareAsync(ownedRoot, target, identity));
        True(Directory.Exists(target));
    }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}

static async Task TestRiskyActiveLaunchPreparationAsync()
{
    await using var fixture = await ActiveFixture.CreateAsync(rootPadding: new string('길', 90));
    var project = await UnityLaunchPolicy.ValidateActiveResultAsync(fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
    True(PathBudgetAnalyzer.AssessActivePath(project.ActivePath).HighRisk);
    var aliasRoot = Path.Combine(Path.GetTempPath(), "tfx-launch", Guid.NewGuid().ToString("N"));
    try
    {
        var prepared = await UnityPathStrategy.PrepareAsync(project, aliasRoot);
        Equal(PathStrategy.ExecutionAlias, prepared.Strategy);
        False(PathBudgetAnalyzer.AssessActivePath(prepared.UnityVisiblePath).HighRisk);
        var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), project.UnityVersion);
        var start = UnityLaunchPolicy.CreateUnityOpenStartInfo(editor, project, "memory-only", prepared);
        Equal(prepared.UnityVisiblePath, start.ArgumentList[1]);
        True(start.Environment.ContainsKey("UPM_CACHE_ROOT"));
        Equal(project.ActivePath, prepared.CanonicalActivePath);
        if (prepared.Alias is not null)
        {
            await ExecutionAliasManager.RemoveIfOwnedAsync(prepared.Alias);
            False(Directory.Exists(prepared.Alias.AliasPath));
        }
    }
    finally
    {
        CleanupOwnedAliasRoot(aliasRoot);
    }
}

static void CleanupOwnedAliasRoot(string aliasRoot)
{
    var cacheRoot = Path.Combine(aliasRoot, "cache");
    if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true);
    var marker = Path.Combine(aliasRoot, ".teamforge-path-root.json");
    if (File.Exists(marker)) File.Delete(marker);
    try
    {
        if (Directory.Exists(aliasRoot)) Directory.Delete(aliasRoot);
    }
    catch (IOException)
    {
        // Windows can keep a just-removed junction directory entry pending briefly.
        // Product ownership/removal was asserted before this test-only parent cleanup.
    }
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"Expected [{expected}] but got [{actual}].");
    }
}

static void True(bool value)
{
    if (!value) throw new InvalidOperationException("Expected true.");
}

static void False(bool value)
{
    if (value) throw new InvalidOperationException("Expected false.");
}

static async Task ThrowsAsync<TException>(Func<Task> action) where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static void Throws<TException>(Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

sealed class RuntimeFixture : IAsyncDisposable
{
    private RuntimeFixture(string baseDirectory, string runtimeRoot, string bridgePath, RuntimeTrustPins pins)
    {
        BaseDirectory = baseDirectory;
        RuntimeRoot = runtimeRoot;
        BridgePath = bridgePath;
        Pins = pins;
    }

    public string BaseDirectory { get; }
    public string RuntimeRoot { get; }
    public string BridgePath { get; }
    public RuntimeTrustPins Pins { get; }

    public static async Task<RuntimeFixture> CreateAsync()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "teamforge-launcher-runtime-tests", Guid.NewGuid().ToString("N"));
        var runtimeRoot = Path.Combine(baseDirectory, "Runtime");
        var node = Path.Combine(runtimeRoot, "platforms", "win-x64", "node.exe");
        var bridge = Path.Combine(runtimeRoot, "backend", "project-peer", "src", "guest-orchestrator-cli.mjs");
        var loader = Path.Combine(baseDirectory, "runtime-loader.mjs");
        Directory.CreateDirectory(Path.GetDirectoryName(node)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bridge)!);
        await File.WriteAllBytesAsync(node, Encoding.UTF8.GetBytes("fake bundled node"));
        await File.WriteAllTextAsync(bridge, "export {};\n");
        await File.WriteAllTextAsync(loader, "export {};\n");
        var nodeHash = await PathSafety.Sha256FileAsync(node);
        var bridgeHash = await PathSafety.Sha256FileAsync(bridge);
        var manifest = new
        {
            schemaVersion = 1,
            productVersion = "0.5.1",
            backendContractVersion = 1,
            guestBridgeRelativePath = "backend/project-peer/src/guest-orchestrator-cli.mjs",
            platforms = new[] { new { id = "win-x64", os = "win32", architecture = "x64", executable = "platforms/win-x64/node.exe", sha256 = nodeHash } },
            files = new object[]
            {
                new { path = "platforms/win-x64/node.exe", size = new FileInfo(node).Length, sha256 = nodeHash },
                new { path = "backend/project-peer/src/guest-orchestrator-cli.mjs", size = new FileInfo(bridge).Length, sha256 = bridgeHash },
            },
        };
        var manifestPath = Path.Combine(runtimeRoot, "runtime-manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest));
        var pins = new RuntimeTrustPins(
            await PathSafety.Sha256FileAsync(manifestPath),
            await PathSafety.Sha256FileAsync(loader),
            "0.5.1",
            1,
            "backend/project-peer/src/guest-orchestrator-cli.mjs");
        return new RuntimeFixture(baseDirectory, runtimeRoot, bridge, pins);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(BaseDirectory)) Directory.Delete(BaseDirectory, recursive: true);
        return ValueTask.CompletedTask;
    }
}

sealed class ActiveFixture : IAsyncDisposable
{
    private ActiveFixture(
        string root,
        string managedRoot,
        string stateRoot,
        string activePath,
        string originalHandoffJson,
        JsonDocument result)
    {
        Root = root;
        ManagedRoot = managedRoot;
        StateRoot = stateRoot;
        ActivePath = activePath;
        OriginalHandoffJson = originalHandoffJson;
        Result = result;
    }

    public string Root { get; }
    public string ManagedRoot { get; }
    public string StateRoot { get; }
    public string ActivePath { get; }
    public string OriginalHandoffJson { get; }
    public JsonDocument Result { get; }

    public static async Task<ActiveFixture> CreateAsync(
        string activeName = "3-abcdefabcdef",
        long createdAtUnixMs = 1_786_642_800_000,
        string rootPadding = "",
        string projectUuid = "123e4567-e89b-42d3-a456-426614174000",
        string? handoffProjectUuid = null,
        long handoffBaselineRevision = 3L,
        string? manifestHash = null,
        string unityVersion = "6000.0.65f1")
    {
        var root = Path.Combine(Path.GetTempPath(), "teamforge-launcher-active-tests", rootPadding, Guid.NewGuid().ToString("N"));
        var managed = Path.Combine(root, "TeamForge Projects");
        var state = Path.Combine(root, "LocalState");
        var active = Path.Combine(managed, projectUuid, "active", activeName);
        Directory.CreateDirectory(Path.Combine(active, "Assets"));
        Directory.CreateDirectory(Path.Combine(active, "Packages"));
        Directory.CreateDirectory(Path.Combine(active, "ProjectSettings"));
        await File.WriteAllTextAsync(Path.Combine(active, "Packages", "manifest.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(active, "ProjectSettings", "ProjectVersion.txt"), $"m_EditorVersion: {unityVersion}\n");
        var handoff = Path.Combine(state, "guest-core", "handoff", "guest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(handoff)!);
        var originalHandoffJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            projectUuid = handoffProjectUuid ?? projectUuid,
            baselineRevision = handoffBaselineRevision,
            manifestHash = manifestHash ?? new string('a', 64),
            descriptorHash = new string('b', 64),
            ownerKeyId = new string('c', 64),
            publisherKeyId = new string('d', 64),
            activeProjectPath = active,
            sessionJoinCode = "TF1.c2lnbmVkLXJlYWx0aW1lLXNlc3Npb24",
            createdAtUnixMs,
        });
        await File.WriteAllTextAsync(handoff, originalHandoffJson);
        var result = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            activePath = active,
            unityVersion,
            handoffPath = handoff,
            handoffSha256 = await PathSafety.Sha256FileAsync(handoff),
        }));
        return new ActiveFixture(root, managed, state, active, originalHandoffJson, result);
    }

    public ValueTask DisposeAsync()
    {
        Result.Dispose();
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        return ValueTask.CompletedTask;
    }
}
