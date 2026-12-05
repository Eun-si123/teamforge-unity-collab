using System.Text;
using System.Text.Json;
using TeamForge.Launcher.Core;

if (args is ["--host-recovery-fixture", var recoveryMode])
{
    Environment.ExitCode = await HostRecoveryTests.RunChildAsync(recoveryMode);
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

var tests = new (string Name, Func<Task> Run)[]
{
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
    ("bridge shutdown retires pending and queued requests", BridgeClientTests.ShutdownPendingAsync),
    ("bridge interrupted frame retires transport", BridgeClientTests.InterruptedFrameAsync),
    ("bridge cancellation retires a backpressured OS pipe", BridgeClientTests.PipeBackpressureCancellationAsync),
    ("known folder defaults", TestKnownFoldersAsync),
    ("launcher uses the known profile when Documents is unavailable", TestMissingDocumentsDefaultsAsync),
    ("environment scrub", TestEnvironmentScrubAsync),
    ("opt-in one-paste share parser accepts only bounded signed invite envelope", TestGuestShareEnvelopeAsync),
    ("path containment boundary", TestPathContainmentAsync),
    ("destination rejects Launcher subtrees", TestDestinationPolicyAsync),
    ("destination rejects UNC and device roots", TestDestinationAliasPolicyAsync),
    ("trust contract shows publisher mismatch", TestTrustContractAsync),
    ("project update review bounds signed revision metadata and safely presents changed files", TestProjectUpdateReviewAsync),
    ("verified runtime and process policy", TestRuntimeAndProcessPolicyAsync),
    ("runtime tamper rejected", TestRuntimeTamperAsync),
    ("runtime extra file rejected", TestRuntimeExtraFileAsync),
    ("verified Active and handoff", TestVerifiedActiveAsync),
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
    ("M5 Host recovery rejects changed scope, invalid roster and forged permission", HostRecoveryTests.ReviewAsync),
    ("M5 Host recovery owned process handles EOF, nonzero result and cancellation", HostRecoveryTests.ProcessAsync),
    ("M5 Host recovery runtime pins and argument boundaries", HostRecoveryTests.RuntimeAsync),
    ("M5 enrollment copies only exact public fields and validates Project/key binding", TestParticipantEnrollmentAsync),
    ("M5 transition inspection accepts only scoped non-authoritative requests and observations", TestTransitionInspectionAsync),
    ("M5 recovery selection review binds Host scope, exact observation and fenced result", TestRecoverySelectionReviewAsync),
    ("M5 signed receipt review rejects mismatched scope and private output", TestReconciliationReceiptReviewAsync),
    ("M5 retained version review rejects forged scope and permissions", TestRetainedVersionReviewAsync),
    ("M5 separate recovery copy binds exact review and local output location", TestRecoveryCopyReviewAsync),
    ("receive progress separates transfer bytes from verification and rejects non-finite counters", TestReceiveProgressAsync),
    ("WP5 diagnostics are bounded and secret safe", TestWp5DiagnosticRedactionAsync),
    ("WP5 Unity path budget is actionable", TestWp5PathBudgetAsync),
    ("WP5 existing verified Active opens without session bypass", TestWp5ExistingActiveAsync),
    ("WP5.1 risky existing verified Active opens through short alias", TestRiskyExistingActiveLaunchPreparationAsync),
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
    ("WP5.1 risky verified Active launches through short alias", TestRiskyActiveLaunchPreparationAsync),
};

// Platform-specific tests must never report a successful execution
// when the native operation was not run.
var windowsOnly = new HashSet<Func<Task>>
{
    // Native Windows path and FileShare semantics, not portable fake signals.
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
Console.WriteLine($"EVIDENCE registered={tests.Length} executed={executed} skipped={skipped} failed={failures.Count}");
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
    foreach (var code in new[] { "project_update_declined", "project_update_stale" })
    {
        var recovery = RecoveryUx.Resolve(code, previous);
        True(recovery.Actions.Contains(RecoveryActionKind.OpenExistingVerifiedProject));
        True(recovery.Actions.Contains(RecoveryActionKind.UseLatestProject));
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

    var version = RecoveryUx.Resolve("teamforge_version_mismatch", new DiagnosticContext
    {
        LauncherVersion = "0.5.0",
        InviteProductVersion = "0.5.1",
    });
    Equal("TeamForge version mismatch", version.Title);
    True(version.Message.Contains("Invite: TeamForge 0.5.1", StringComparison.Ordinal));
    True(version.Message.Contains("Launcher: TeamForge 0.5.0", StringComparison.Ordinal));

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
    var wrongEditor = RecoveryUx.Resolve("unity_version_mismatch", new DiagnosticContext());
    False(string.Equals(wrongEditor.Title, slowEditor.Title, StringComparison.Ordinal));

    var wrongCode = RecoveryUx.Resolve("access_code_incorrect", new DiagnosticContext());
    True(wrongCode.Actions.Contains(RecoveryActionKind.EnterAccessCodeAgain));
    True(wrongCode.Actions.Contains(RecoveryActionKind.Retry));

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

static Task TestParticipantEnrollmentAsync()
{
    var project = Guid.NewGuid().ToString("D");
    var der = Convert.FromHexString("302A300506032B6570032100" + new string('1', 64));
    var keyId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(der));
    var envelope = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["projectUuid"] = project, ["ownerKeyId"] = new string('a', 64),
        ["participantId"] = keyId, ["keyId"] = keyId, ["publicKey"] = Convert.ToBase64String(der),
        ["hostApprovalRequired"] = true,
    };
    var valid = JsonSerializer.SerializeToElement(envelope);
    using var copied = JsonDocument.Parse(ParticipantEnrollment.ValidateAndSerialize(valid, project));
    Equal(keyId, copied.RootElement.GetProperty("keyId").GetString());
    True(!copied.RootElement.TryGetProperty("privateKey", out _));
    foreach (var pair in new Dictionary<string, object?>
    {
        ["privateKey"] = "do-not-copy", ["hostApprovalRequired"] = false, ["schemaVersion"] = "1",
        ["projectUuid"] = Guid.NewGuid().ToString("D"), ["participantId"] = "other",
        ["keyId"] = new string('b', 64), ["ownerKeyId"] = keyId, ["publicKey"] = "not-a-key"
    })
    {
        var invalid = new Dictionary<string, object?>(envelope) { [pair.Key] = pair.Value };
        Throws<InvalidDataException>(() => ParticipantEnrollment.ValidateAndSerialize(JsonSerializer.SerializeToElement(invalid), project));
    }
    var recovery = RecoveryUx.Resolve("host_transition_recovery_required", new DiagnosticContext
    {
        PreviousVerifiedActiveAvailable = true, ActivePath = "previous",
    });
    True(recovery.Actions.SequenceEqual(new[] { RecoveryActionKind.CopyDiagnostics }));
    return Task.CompletedTask;
}

static Task TestTransitionInspectionAsync()
{
    var requestFields = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["projectId"] = "shared-project",
        ["projectUuid"] = Guid.NewGuid().ToString("D"), ["transitionId"] = Guid.NewGuid().ToString("D"),
        ["previousDescriptorHash"] = new string('a', 64), ["candidateDescriptorHash"] = new string('b', 64),
    };
    var request = TransitionInspectionRequest.Parse(JsonSerializer.Serialize(requestFields));
    Equal("shared-project", request.ProjectId);
    Equal("local-projects", request.BridgeFields("local-projects", "local-state")["managedRoot"]);
    foreach (var change in new Dictionary<string, object?>
    {
        ["managedRoot"] = "/unexpected", ["accessCode"] = "secret",
        ["schemaVersion"] = "1", ["projectId"] = "bad\nproject",
        ["projectUuid"] = Guid.NewGuid().ToString("D").ToUpperInvariant(),
        ["transitionId"] = "invalid", ["previousDescriptorHash"] = new string('b', 64),
    })
    {
        var invalid = new Dictionary<string, object?>(requestFields) { [change.Key] = change.Value };
        Throws<InvalidDataException>(() => TransitionInspectionRequest.Parse(JsonSerializer.Serialize(invalid)));
    }
    var raw = JsonSerializer.Serialize(requestFields);
    Throws<InvalidDataException>(() => TransitionInspectionRequest.Parse(raw[..^1] + ",\"projectId\":\"duplicate\"}"));
    Throws<InvalidDataException>(() => TransitionInspectionRequest.Parse(new string('x', 4097)));
    var report = new Dictionary<string, object?>(requestFields)
    {
        ["status"] = "guest_saved_manifest_differs", ["editorResumePermitted"] = false,
        ["automaticActivationPermitted"] = false, ["automaticRollbackPermitted"] = false,
        ["unsavedEditorStateVerified"] = false, ["activeSide"] = "previous",
        ["activeDescriptorHash"] = request.PreviousDescriptorHash, ["activeBaselineRevision"] = 1,
        ["trustState"] = "match",
    };
    TransitionInspectionPresentation Present(Dictionary<string, object?> fields) =>
        TransitionInspectionPresentation.FromResponse(JsonSerializer.SerializeToElement(fields), request);
    var dirty = Present(report);
    True(dirty.Summary.Contains("Preserve local work", StringComparison.Ordinal));
    True(dirty.Summary.Contains("Unsaved Unity edits were not verified", StringComparison.Ordinal));
    using var copied = JsonDocument.Parse(dirty.PublicReport);
    True(!copied.RootElement.GetProperty("editorResumePermitted").GetBoolean());
    foreach (var change in new Dictionary<string, object?>
    {
        ["editorResumePermitted"] = true, ["automaticActivationPermitted"] = true,
        ["automaticRollbackPermitted"] = true, ["unsavedEditorStateVerified"] = true,
        ["transitionId"] = Guid.NewGuid().ToString("D"), ["activeSide"] = "candidate",
        ["activeBaselineRevision"] = 0, ["activeDescriptorHash"] = new string('c', 64),
        ["trustState"] = "mismatch", ["localPath"] = "must-not-copy", ["status"] = "unknown",
    })
    {
        var invalid = new Dictionary<string, object?>(report) { [change.Key] = change.Value };
        Throws<InvalidDataException>(() => Present(invalid));
    }
    report["status"] = "guest_trust_review_required";
    foreach (var trust in new[] { "missing", "invalid", "mismatch", "owner_conflict" })
    {
        report["trustState"] = trust;
        True(Present(report).Summary.Contains("Local trust", StringComparison.Ordinal));
    }
    var absent = new Dictionary<string, object?>(requestFields)
    {
        ["status"] = "guest_project_missing", ["editorResumePermitted"] = false,
        ["automaticActivationPermitted"] = false, ["automaticRollbackPermitted"] = false,
        ["unsavedEditorStateVerified"] = false,
    };
    True(Present(absent).Summary.Contains("not in the selected", StringComparison.Ordinal));
    return Task.CompletedTask;
}

static Task TestRecoveryCopyReviewAsync()
{
    var request = new TransitionInspectionRequest("project", Guid.NewGuid().ToString("D"),
        Guid.NewGuid().ToString("D"), new string('a', 64), new string('b', 64));
    var fields = new Dictionary<string, object?>
    {
        ["transitionId"] = request.TransitionId, ["projectUuid"] = request.ProjectUuid,
        ["targetSide"] = "previous", ["targetDescriptorHash"] = request.PreviousDescriptorHash,
        ["observedActiveDescriptorHash"] = request.CandidateDescriptorHash, ["targetRevision"] = 1,
        ["totalFiles"] = 12, ["totalBytes"] = 3456,
        ["originalSavedState"] = "guest_saved_manifest_differs", ["originalPreserved"] = true,
        ["unsavedEditorStateVerified"] = false, ["copiesSignedBaselineOnly"] = true, ["editorResumePermitted"] = false,
    };
    RecoveryCopyReview Review(Dictionary<string, object?> review) => RecoveryCopyReview.FromResponse(
        JsonSerializer.SerializeToElement(new { status = "guest_recovery_copy_review", review }), request, "previous");
    var valid = Review(fields);
    True(valid.Summary.Contains("not local or unsaved edits", StringComparison.Ordinal));
    foreach (var change in new Dictionary<string, object?>
    {
        ["targetSide"] = "candidate", ["targetDescriptorHash"] = request.CandidateDescriptorHash,
        ["observedActiveDescriptorHash"] = new string('c',64), ["transitionId"] = "other",
        ["totalFiles"] = -1, ["totalBytes"] = long.MaxValue, ["targetRevision"] = 0,
        ["originalPreserved"] = false, ["unsavedEditorStateVerified"] = true,
        ["editorResumePermitted"] = true, ["copiesSignedBaselineOnly"] = false,
        ["originalSavedState"] = "unknown", ["privatePath"] = "unexpected",
    })
        Throws<InvalidDataException>(() => Review(new Dictionary<string, object?>(fields) { [change.Key] = change.Value }));
    var parent = Path.Combine(Path.GetTempPath(), "tf-copy-review-" + Guid.NewGuid().ToString("N"));
    var root = Path.Combine(parent, "teamforge-recovery-test");
    Directory.CreateDirectory(root);
    try
    {
        var result = new Dictionary<string, object?>
        {
            ["status"] = "guest_recovery_copy_created", ["recoveryRoot"] = root,
            ["review"] = fields, ["originalPreserved"] = true, ["editorResumePermitted"] = false,
        };
        string Describe(Dictionary<string, object?> values) => valid.DescribeResult(JsonSerializer.SerializeToElement(values), parent);
        True(Describe(result).Contains("copy created", StringComparison.Ordinal));
        result["status"] = "guest_recovery_copy_incomplete";
        True(Describe(result).Contains("incomplete", StringComparison.Ordinal));
        foreach (var change in new Dictionary<string, object?>
        {
            ["recoveryRoot"] = parent, ["editorResumePermitted"] = true, ["originalPreserved"] = false,
            ["review"] = new Dictionary<string, object?>(fields) { ["targetRevision"] = 2 },
            ["activePath"] = "unexpected",
        })
            Throws<InvalidDataException>(() => Describe(new Dictionary<string, object?>(result) { [change.Key] = change.Value }));
        True(Describe(new() { ["status"] = "guest_recovery_copy_review_changed", ["editorResumePermitted"] = false })
            .Contains("No copy was created", StringComparison.Ordinal));
    }
    finally { Directory.Delete(parent, recursive: true); }
    return Task.CompletedTask;
}

static Task TestRetainedVersionReviewAsync()
{
    var request = new TransitionInspectionRequest("project", Guid.NewGuid().ToString("D"),
        Guid.NewGuid().ToString("D"), new string('a', 64), new string('b', 64));
    var review = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "guest_transition_rebind",
        ["projectId"] = request.ProjectId, ["projectUuid"] = request.ProjectUuid,
        ["transitionId"] = request.TransitionId, ["previousDescriptorHash"] = request.PreviousDescriptorHash,
        ["candidateDescriptorHash"] = request.CandidateDescriptorHash,
        ["targetSide"] = "previous", ["fromDescriptorHash"] = request.CandidateDescriptorHash,
        ["targetDescriptorHash"] = request.PreviousDescriptorHash, ["targetRevision"] = 1,
        ["retainedSavedTreesMatch"] = true, ["editorResumePermitted"] = false,
    };
    var response = new Dictionary<string, object?>
    {
        ["status"] = "guest_transition_rebind_review", ["transitionId"] = request.TransitionId,
        ["targetDescriptorHash"] = request.PreviousDescriptorHash, ["review"] = review,
        ["editorResumePermitted"] = false, ["automaticActivationPermitted"] = false,
        ["automaticRollbackPermitted"] = false, ["unsavedEditorStateVerified"] = false,
    };
    RetainedVersionReview Parse(Dictionary<string, object?> fields) =>
        RetainedVersionReview.FromResponse(JsonSerializer.SerializeToElement(fields), request, "previous");
    True(Parse(response).Summary.Contains("No version was switched", StringComparison.Ordinal));
    foreach (var change in new Dictionary<string, object?>
    {
        ["status"] = "guest_transition_rebound", ["transitionId"] = "other",
        ["targetDescriptorHash"] = request.CandidateDescriptorHash,
        ["editorResumePermitted"] = true, ["automaticActivationPermitted"] = true,
        ["automaticRollbackPermitted"] = true, ["unsavedEditorStateVerified"] = true,
        ["activePath"] = "unexpected",
    })
        Throws<InvalidDataException>(() => Parse(new(response) { [change.Key] = change.Value }));
    foreach (var change in new Dictionary<string, object?>
    {
        ["schemaVersion"] = 2, ["kind"] = "other", ["projectId"] = "other", ["projectUuid"] = "other",
        ["transitionId"] = "other", ["previousDescriptorHash"] = request.CandidateDescriptorHash,
        ["candidateDescriptorHash"] = request.PreviousDescriptorHash,
        ["targetSide"] = "candidate", ["fromDescriptorHash"] = new string('c', 64),
        ["targetDescriptorHash"] = request.CandidateDescriptorHash, ["targetRevision"] = 0,
        ["retainedSavedTreesMatch"] = false, ["editorResumePermitted"] = true, ["privatePath"] = "unexpected",
    })
        Throws<InvalidDataException>(() => Parse(new(response) { ["review"] = new Dictionary<string, object?>(review) { [change.Key] = change.Value } }));
    foreach (var key in response.Keys)
    {
        var missing = new Dictionary<string, object?>(response);
        missing.Remove(key);
        Throws<InvalidDataException>(() => Parse(missing));
    }
    return Task.CompletedTask;
}

static Task TestReconciliationReceiptReviewAsync()
{
    var uuid = Guid.NewGuid().ToString("D");
    var transition = Guid.NewGuid().ToString("D");
    var round = Guid.NewGuid().ToString("D");
    var key = new string('c', 64);
    var previous = new string('a', 64);
    var candidate = new string('b', 64);
    var signature = Convert.ToBase64String(new byte[64]);
    var expiry = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeMilliseconds();
    var body = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "teamforge-guest-reconciliation-v1",
        ["projectId"] = "project", ["projectUuid"] = uuid, ["transitionId"] = transition,
        ["previousDescriptorHash"] = previous, ["candidateDescriptorHash"] = candidate,
        ["targetDescriptorHash"] = candidate, ["targetBaselineRevision"] = 2,
        ["sqliteStage"] = "sqlite_committed", ["journalHash"] = new string('d', 64),
        ["hostPointerHash"] = new string('e', 64), ["ownerKeyId"] = new string('1', 64),
        ["publisherKeyId"] = new string('2', 64), ["roundId"] = round, ["nonce"] = new string('3', 64),
        ["issuedAtUnixMs"] = expiry - 180000, ["expiresAtUnixMs"] = expiry,
        ["participants"] = new[] { new { participantId = key, keyId = key, publicKey = "test-public-key" } },
    };
    string Challenge(Dictionary<string, object?> fields) =>
        JsonSerializer.Serialize(new { body = fields, ownerPublicKey = "test-owner-key", signature });
    var request = ReconciliationReceiptRequest.Parse(Challenge(body));
    Throws<InvalidDataException>(() => ReconciliationReceiptRequest.Parse(Challenge(new(body) { ["localPath"] = "secret" })));
    Throws<InvalidDataException>(() => ReconciliationReceiptRequest.Parse(Challenge(new(body) { ["participants"] =
        new[] { new { participantId = key, keyId = key, publicKey = "test", privateKey = "secret" } } })));
    var review = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "guest_reconciliation_receipt_review",
        ["projectId"] = "project", ["projectUuid"] = uuid, ["transitionId"] = transition, ["roundId"] = round,
        ["roundHash"] = new string('4', 64), ["participantId"] = key, ["keyId"] = key,
        ["ownerKeyId"] = body["ownerKeyId"], ["publisherKeyId"] = body["publisherKeyId"],
        ["targetDescriptorHash"] = candidate, ["targetBaselineRevision"] = 2,
        ["sqliteStage"] = "sqlite_committed", ["expiresAtUnixMs"] = expiry,
        ["savedManifestMatches"] = true, ["unsavedEditorStateVerified"] = false, ["editorResumePermitted"] = false,
    };
    ReconciliationReceiptReview Review(Dictionary<string, object?> fields) =>
        ReconciliationReceiptReview.FromResponse(JsonSerializer.SerializeToElement(new
            { status = "guest_transition_receipt_review", review = fields, editorResumePermitted = false }), request);
    var parsed = Review(review);
    True(parsed.Summary.Contains("does not switch versions", StringComparison.Ordinal));
    foreach (var change in new Dictionary<string, object?>
    {
        ["roundId"] = "other", ["roundHash"] = "bad", ["participantId"] = "other", ["keyId"] = new string('5',64),
        ["targetDescriptorHash"] = previous, ["targetBaselineRevision"] = 1, ["sqliteStage"] = "sqlite_rolled_back",
        ["expiresAtUnixMs"] = expiry + 1, ["savedManifestMatches"] = false,
        ["unsavedEditorStateVerified"] = true, ["editorResumePermitted"] = true, ["privateKey"] = "secret",
    })
        Throws<InvalidDataException>(() => Review(new(review) { [change.Key] = change.Value }));
    var receipt = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "teamforge-guest-reconciliation-receipt-v1",
        ["roundHash"] = review["roundHash"], ["participantId"] = key, ["keyId"] = key,
        ["activeDescriptorHash"] = candidate, ["activeBaselineRevision"] = 2,
        ["savedManifestMatches"] = true, ["signature"] = signature,
    };
    string Receipt(Dictionary<string, object?> fields) => parsed.ValidateAndSerializeReceipt(
        JsonSerializer.SerializeToElement(new { status = "guest_transition_receipt_signed", receipt = fields, editorResumePermitted = false }));
    True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(receipt), JsonSerializer.Deserialize<JsonElement>(Receipt(receipt))));
    foreach (var change in new Dictionary<string, object?>
    {
        ["roundHash"] = new string('5',64), ["participantId"] = "other", ["keyId"] = new string('5',64),
        ["activeDescriptorHash"] = previous, ["activeBaselineRevision"] = 1, ["savedManifestMatches"] = false,
        ["signature"] = "bad", ["privateKey"] = "secret", ["activePath"] = "secret",
    })
        Throws<InvalidDataException>(() => Receipt(new(receipt) { [change.Key] = change.Value }));
    return Task.CompletedTask;
}

static Task TestRecoverySelectionReviewAsync()
{
    var uuid = Guid.NewGuid().ToString("D");
    var transition = Guid.NewGuid().ToString("D");
    var round = Guid.NewGuid().ToString("D");
    var previous = new string('a',64);
    var candidate = new string('b',64);
    var participant = new string('c',64);
    var expiry = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeMilliseconds();
    var body = new Dictionary<string, object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "teamforge-guest-reconciliation-v1",
        ["projectId"] = "project", ["projectUuid"] = uuid, ["transitionId"] = transition,
        ["previousDescriptorHash"] = previous, ["candidateDescriptorHash"] = candidate,
        ["targetDescriptorHash"] = previous, ["targetBaselineRevision"] = 1,
        ["sqliteStage"] = "sqlite_rolled_back", ["journalHash"] = new string('d',64),
        ["hostPointerHash"] = new string('e',64), ["ownerKeyId"] = new string('1',64),
        ["publisherKeyId"] = new string('2',64), ["roundId"] = round, ["nonce"] = new string('3',64),
        ["issuedAtUnixMs"] = expiry-180000, ["expiresAtUnixMs"] = expiry,
        ["participants"] = new[] { new { participantId = participant, keyId = participant, publicKey = "test-key" } },
    };
    var request = ReconciliationReceiptRequest.Parse(JsonSerializer.Serialize(new
        { body, ownerPublicKey = "test-owner", signature = Convert.ToBase64String(new byte[64]) }));
    var review = new Dictionary<string,object?>
    {
        ["schemaVersion"] = 1, ["kind"] = "guest_transition_rebind", ["projectId"] = "project",
        ["projectUuid"] = uuid, ["transitionId"] = transition, ["previousDescriptorHash"] = previous,
        ["candidateDescriptorHash"] = candidate, ["targetSide"] = "previous", ["fromDescriptorHash"] = candidate,
        ["targetDescriptorHash"] = previous, ["targetRevision"] = 1, ["retainedSavedTreesMatch"] = true,
        ["editorResumePermitted"] = false, ["selectionObservationHash"] = new string('4',64),
        ["roundId"] = round, ["participantId"] = participant, ["expiresAtUnixMs"] = expiry,
        ["challengeHash"] = new string('5',64), ["requiresCurrentHostDecisionAttestation"] = true,
        ["requiresAllWritersStoppedAttestation"] = true,
    };
    var envelope = new Dictionary<string,object?>
    {
        ["status"] = "guest_transition_selection_review", ["transitionId"] = transition,
        ["targetDescriptorHash"] = previous, ["editorResumePermitted"] = false,
        ["automaticActivationPermitted"] = false, ["automaticRollbackPermitted"] = false,
        ["unsavedEditorStateVerified"] = false,
    };
    RecoverySelectionReview Parse(Dictionary<string,object?> fields) => RecoverySelectionReview.FromResponse(
        JsonSerializer.SerializeToElement(new Dictionary<string,object?>(envelope){["review"] = fields}), request);
    var parsed = Parse(review);
    True(parsed.Summary.Contains("revoked",StringComparison.Ordinal));
    foreach (var change in new Dictionary<string,object?>
    {
        ["roundId"] = "other", ["targetSide"] = "candidate", ["targetDescriptorHash"] = candidate,
        ["fromDescriptorHash"] = new string('6',64), ["targetRevision"] = 2, ["participantId"] = new string('7',64),
        ["expiresAtUnixMs"] = expiry+1, ["selectionObservationHash"] = "bad", ["challengeHash"] = "bad",
        ["requiresCurrentHostDecisionAttestation"] = false, ["requiresAllWritersStoppedAttestation"] = false,
        ["editorResumePermitted"] = true, ["retainedSavedTreesMatch"] = false, ["activePath"] = "unexpected",
    })
        Throws<InvalidDataException>(() => Parse(new(review){[change.Key] = change.Value}));
    var result = new Dictionary<string,object?>(envelope)
    {
        ["status"] = "guest_transition_rebound", ["pointerChanged"] = true,
        ["replayed"] = false, ["selectedBaselineRevision"] = 1,
    };
    string Result(Dictionary<string,object?> fields) => parsed.ValidateResult(JsonSerializer.SerializeToElement(fields));
    True(Result(result).Contains("Keep Unity closed",StringComparison.Ordinal));
    foreach (var change in new Dictionary<string,object?>
    {
        ["targetDescriptorHash"] = candidate, ["transitionId"] = "other", ["editorResumePermitted"] = true,
        ["automaticActivationPermitted"] = true, ["automaticRollbackPermitted"] = true,
        ["unsavedEditorStateVerified"] = true, ["pointerChanged"] = false, ["replayed"] = true,
        ["selectedBaselineRevision"] = 2, ["activePath"] = "unexpected", ["status"] = "guest_ready",
    })
        Throws<InvalidDataException>(() => Result(new(result){[change.Key] = change.Value}));
    True(Result(new(envelope){["status"] = "guest_transition_selection_review_changed"}).Contains("Review again",StringComparison.Ordinal));
    var already = Parse(new(review){["fromDescriptorHash"] = previous});
    True(already.ValidateResult(JsonSerializer.SerializeToElement(new Dictionary<string,object?>(envelope)
        {["status"] = "guest_transition_already_selected", ["pointerChanged"] = false})).Contains("Keep Unity closed",StringComparison.Ordinal));
    return Task.CompletedTask;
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

    public static async Task<RuntimeFixture> CreateAsync(bool includeHostRecovery = false)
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
        var files = new List<object>
        {
            new { path = "platforms/win-x64/node.exe", size = new FileInfo(node).Length, sha256 = nodeHash },
            new { path = "backend/project-peer/src/guest-orchestrator-cli.mjs", size = new FileInfo(bridge).Length, sha256 = bridgeHash },
        };
        if (includeHostRecovery)
        {
            var worker = Path.Combine(runtimeRoot, "backend", "server", "src", "host-recovery-cli.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            await File.WriteAllTextAsync(worker, "export {};\n");
            files.Add(new { path = "backend/server/src/host-recovery-cli.mjs", size = new FileInfo(worker).Length,
                sha256 = await PathSafety.Sha256FileAsync(worker) });
        }
        var manifest = new
        {
            schemaVersion = 1, productVersion = "0.5.1", backendContractVersion = 1,
            guestBridgeRelativePath = "backend/project-peer/src/guest-orchestrator-cli.mjs",
            platforms = new[] { new { id = "win-x64", os = "win32", architecture = "x64", executable = "platforms/win-x64/node.exe", sha256 = nodeHash } },
            files,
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
        string? handoffProjectUuid = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "teamforge-launcher-active-tests", rootPadding, Guid.NewGuid().ToString("N"));
        var managed = Path.Combine(root, "TeamForge Projects");
        var state = Path.Combine(root, "LocalState");
        var active = Path.Combine(managed, projectUuid, "active", activeName);
        Directory.CreateDirectory(Path.Combine(active, "Assets"));
        Directory.CreateDirectory(Path.Combine(active, "Packages"));
        Directory.CreateDirectory(Path.Combine(active, "ProjectSettings"));
        await File.WriteAllTextAsync(Path.Combine(active, "Packages", "manifest.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(active, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.65f1\n");
        var handoff = Path.Combine(state, "guest-core", "handoff", "guest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(handoff)!);
        var originalHandoffJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            projectUuid = handoffProjectUuid ?? projectUuid,
            baselineRevision = 3,
            manifestHash = new string('a', 64),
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
            unityVersion = "6000.0.65f1",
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
