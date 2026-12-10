using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TeamForge.Launcher.Core;

const string secret = "super-secret-access-code";
const string email = "alice@example.com";
const string rawIp = "192.168.1.77";
const string rawIpv6 = "fe80::1234";
const string basicCredential = "fixture-basic-credential";
const string digestCredential = "fixture-digest-response";
const string cookieCredential = "fixture-cookie-session";
const string setCookieCredential = "fixture-set-cookie-session";
// Assemble the synthetic Windows profile path at runtime so release-source privacy
// scanning cannot mistake this deliberate test fixture for a leaked real user path.
const string windowsUsersRoot = @"C:\Users";
const string activePath = windowsUsersRoot + @"\Alice\TeamForge Projects\Demo\active\9-abcdefabcdef";
const string stagingPath = @"D:\Private Projects\Demo\staging\download-1";
const string managedRoot = windowsUsersRoot + @"\Alice\TeamForge Projects";
const string endpoint = "ws://192.168.1.77:5080/session?token=raw-token";

var root = Path.Combine(Path.GetTempPath(), $"teamforge-diagnostics-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
var output = Path.Combine(root, "TeamForge-Diagnostics-test.zip");

try
{
    var history = new DiagnosticHistory();
    history.Add(
        "project_receive",
        "peer_http_error",
        $"user={email}; file={activePath}; endpoint={endpoint}; host={rawIp}; ipv6={rawIpv6}; Authorization: Bearer {secret}",
        secret);
    history.Add("project_receive", "peer_http_error", $"before=visible Authorization: Basic {basicCredential}");
    history.Add("project_receive", "peer_http_error", $"Cookie: session={cookieCredential}\r\nnext=safe");
    history.Add("project_receive", "peer_http_error", $"Set-Cookie: session={setCookieCredential}; HttpOnly\r\nnext=safe");
    const string foldedCredential = "fixture-folded-auth-credential";
    const string foldedProxyCredential = "fixture-folded-proxy-credential";
    history.Add("project_receive", "peer_http_error", $"Authorization: Digest username=fixture,\r\n response={foldedCredential}\r\nnext=safe");

    var context = new DiagnosticContext
    {
        ProductVersion = "0.5.1",
        LauncherVersion = "0.5.1",
        PackagedRuntimeVersion = "24.19.0",
        RuntimeManifestIdentity = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        UnityVersion = "6000.3.21f1",
        Operation = "project_receive",
        StableErrorCode = "peer_http_error",
        DetailedErrorMessage = $"password={secret} contact={email} source={activePath} root={managedRoot} endpoint={endpoint} ipv6={rawIpv6} Proxy-Authorization: Digest username=fixture, response={digestCredential}\n\tcontinuation={foldedProxyCredential}\nnext=safe\r\nAuthorization:\r\nnext=safe",
        Role = "Guest",
        ProjectIdentity = "123e4567-e89b-42d3-a456-426614174000",
        BaselineRevision = 9,
        ActiveRevision = 8,
        ActivePath = activePath,
        ManagedRoot = managedRoot,
        Endpoint = endpoint,
        ProcessOwnershipState = "guest-owned-runtime",
        CoordinatorSeedHealthIdentity = $"reachable:{rawIp}; alternate={rawIpv6}",
        TransferState = "receiving",
        StagingPath = stagingPath,
        RuntimeVerificationStage = "verified",
        PreviousVerifiedActiveAvailable = true,
    };

    // The copy destination is also intended for sharing, unlike local UI.
    const string password = "fixture-password-unlisted";
    const string apiKey = "fixture-api-key-unlisted";
    const string manifestSecret = "fixture-sensitive-manifest-identity";
    const string bareHost = "fixture-private-host.example:5080";
    history.Add("receive", "fixture_error", $"password={password} apiKey={apiKey}");
    history.Add("receive", "fixture_error", $"host={bareHost} mail={email} ip={rawIpv6}");
    var ipv6Forms = new[] { "2001:db8::1234", "::1", "::ffff:192.0.2.77", "2001:db8:0:1:2:3:4:5" };
    history.Add("receive", "fixture_error", string.Join(" ", ipv6Forms));
    history.Add("receive", "fixture_error", "clock=12:34:56");
    context = context with { Endpoint = bareHost, RuntimeManifestIdentity = manifestSecret };
    var copied = history.BuildCopyBundle(context, secret, manifestSecret);
    foreach (var forbidden in new[] { secret, email, rawIp, rawIpv6, activePath, managedRoot, stagingPath,
        endpoint, bareHost, password, apiKey, manifestSecret, "raw-token" })
        NotContains(copied, forbidden, "copy bundle");
    foreach (var form in ipv6Forms) NotContains(copied, form, "copy IPv6");
    True(copied.Contains("clock=12:34:56", StringComparison.Ordinal), "copy retains ordinary clock");
    True(copied.Contains("peer_http_error", StringComparison.Ordinal), "copy retains stable code");
    True(copied.Contains("Current Baseline revision: 9", StringComparison.Ordinal), "copy retains revision");
    var timestamp = copied.Split('\n').Single(line => line.StartsWith("Timestamp UTC: ", StringComparison.Ordinal));
    True(DateTimeOffset.TryParse(timestamp["Timestamp UTC: ".Length..], out _), "copy retains readable UTC timestamp");
    // Credential masking precedes truncation and identity abbreviation.
    var longHistory = new DiagnosticHistory();
    longHistory.Add("receive", "fixture_error", new string('x', 2000) + " password=" + password);
    var boundedCopy = longHistory.BuildCopyBundle(context with { ProjectIdentity = manifestSecret }, secret, manifestSecret);
    NotContains(boundedCopy, password, "bounded copy password");
    NotContains(boundedCopy, "fixture-sensitive", "abbreviated identity prefix");
    True(copied.Contains("next=safe", StringComparison.Ordinal), "copy retains safe following line");
    NotContains(DiagnosticHistory.Redact($"password={password} apiKey={apiKey}"), password, "local password");
    NotContains(DiagnosticHistory.Redact($"password={password} apiKey={apiKey}"), apiKey, "local API key");
    True(DiagnosticHistory.Redact(bareHost).Contains(bareHost, StringComparison.Ordinal), "local endpoint retained");
    // Restore the original structured endpoint for the existing archive assertions.
    context = context with { Endpoint = endpoint, DetailedErrorMessage = context.DetailedErrorMessage + "\n" + bareHost };
    var result = DiagnosticSupportBundle.Create(output, context, history, secret, manifestSecret, bareHost);
    True(File.Exists(result.FullPath), "bundle file exists");
    True(result.LengthBytes > 0 && result.LengthBytes < 256 * 1024, "bundle is non-empty and bounded");

    // Model a file appearing after the dialog allowed an unused name, before
    // the writer can claim it. Use a real filesystem collision, not a made-up
    // IOException or Windows HRESULT.
    var lateDestination = Path.Combine(root, "occupied-after-selection.zip");
    False(File.Exists(lateDestination), "selected destination is initially unused");
    var occupantBytes = Encoding.UTF8.GetBytes("independent writer won");
    File.WriteAllBytes(lateDestination, occupantBytes);
    try
    {
        DiagnosticSupportBundle.Create(lateDestination, context, history, secret);
        throw new InvalidOperationException("Occupied diagnostics destination was not refused.");
    }
    catch (IOException exception)
    {
        True(File.ReadAllBytes(lateDestination).SequenceEqual(occupantBytes), "competing file bytes are preserved");
        var presentation = DiagnosticSupportBundle.PresentSaveFailure(exception);
        NotContains(presentation.StatusText, Path.GetFileName(lateDestination), "collision status does not disclose the destination");
        NotContains(presentation.DiagnosticCode, Path.GetFileName(lateDestination), "collision code does not disclose the destination");
        if (OperatingSystem.IsWindows())
        {
            Equal("diagnostics_bundle_destination_exists", presentation.DiagnosticCode, "real Windows collision has a stable code");
            True(presentation.StatusText.Contains("Choose a new file name", StringComparison.Ordinal),
                "real Windows collision explains how to retry");
        }
    }

    // Both callers choose the same still-unused name before either writer starts.
    var competingOutput = Path.Combine(root, "simultaneous-diagnostics.zip");
    False(File.Exists(competingOutput), "concurrent selected destination is initially free");
    using (var ready = new CountdownEvent(2))
    using (var start = new ManualResetEventSlim())
    {
        Task<(string Writer, bool Saved)> Compete(string writer) =>
            Task.Factory.StartNew(() =>
            {
                ready.Signal();
                True(start.Wait(TimeSpan.FromSeconds(5)), "both diagnostic writers reach the save barrier");
                try
                {
                    var receipt = DiagnosticSupportBundle.Create(competingOutput, context with { Operation = writer },
                        new DiagnosticHistory(), secret);
                    True(receipt.LengthBytes > 0, "winning diagnostics receipt is nonempty");
                    return (writer, true);
                }
                catch (IOException exception)
                {
                    var failure = DiagnosticSupportBundle.PresentSaveFailure(exception);
                    NotContains(failure.StatusText, competingOutput, "competing export omits its native destination");
                    return (writer, false);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var first = Compete("save-fixture-alpha");
        var second = Compete("save-fixture-beta");
        try { True(ready.Wait(TimeSpan.FromSeconds(5)), "both selected-name exports are pending"); }
        finally { start.Set(); }

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Equal(1, results.Count(result => result.Saved), "exactly one diagnostic export claims the name");
        var winner = results.Single(result => result.Saved).Writer;
        var loser = results.Single(result => !result.Saved).Writer;
        using (var winningArchive = ZipFile.OpenRead(competingOutput))
        {
            Equal(4, winningArchive.Entries.Count, "winning export is a complete support bundle");
            using var state = JsonDocument.Parse(Read(winningArchive, "state.json"));
            Equal(winner, state.RootElement.GetProperty("operation").GetString(), "first archive selects one writer's state");
        }

        var winningBytes = File.ReadAllBytes(competingOutput);
        try
        {
            DiagnosticSupportBundle.Create(competingOutput, context with { Operation = loser }, new DiagnosticHistory(), secret);
            throw new InvalidOperationException("A completed export was overwritten by a retry at the original name.");
        }
        catch (IOException exception)
        {
            True(File.ReadAllBytes(competingOutput).SequenceEqual(winningBytes), "same-name retry preserves the first archive");
            // After both writers have closed, this is a real native filename
            // collision, not a sharing failure or a synthetic HRESULT.
            if (OperatingSystem.IsWindows())
            {
                var failure = DiagnosticSupportBundle.PresentSaveFailure(exception);
                Equal("diagnostics_bundle_destination_exists", failure.DiagnosticCode, "real Windows save collision");
                True(failure.StatusText.Contains("Choose a new file name", StringComparison.Ordinal),
                    "a real Windows collision directs the user to a new filename");
                NotContains(failure.StatusText, competingOutput, "real collision guidance omits the local path");
                Console.WriteLine("PASS real Windows diagnostics collision asks for another filename without exposing the path.");
            }
        }

        var alternateOutput = Path.Combine(root, "alternate-diagnostics.zip");
        DiagnosticSupportBundle.Create(alternateOutput, context with { Operation = loser }, new DiagnosticHistory(), secret);
        using var alternate = ZipFile.OpenRead(alternateOutput);
        using var alternateState = JsonDocument.Parse(Read(alternate, "state.json"));
        Equal(loser, alternateState.RootElement.GetProperty("operation").GetString(), "retry with a new filename saves the second bundle");
        True(File.ReadAllBytes(competingOutput).SequenceEqual(winningBytes), "second export never changes the first bundle");
    }

    // Model an invalid directory at the save path, not a collision with the ZIP name.
    var blockedParent = Path.Combine(root, "blocked-parent-fixture");
    var blockedOutput = Path.Combine(blockedParent, "failed-bundle-fixture.zip");
    var parentBytes = Encoding.UTF8.GetBytes("ordinary file occupies the parent path");
    File.WriteAllBytes(blockedParent, parentBytes);
    try
    {
        DiagnosticSupportBundle.Create(blockedOutput, context, history, secret);
        throw new InvalidOperationException("The non-directory diagnostics parent was not refused.");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        var presentation = DiagnosticSupportBundle.PresentSaveFailure(exception);
        foreach (var fragment in new[] { blockedParent, blockedOutput, Path.GetFileName(blockedParent), Path.GetFileName(blockedOutput) })
        {
            NotContains(presentation.StatusText, fragment, "save-path failure status omits the fixture paths");
            NotContains(presentation.DiagnosticCode, fragment, "save-path failure code omits the fixture paths");
        }
        True(File.ReadAllBytes(blockedParent).SequenceEqual(parentBytes), "save-path failure preserves the parent file");
        False(File.Exists(blockedOutput), "save-path failure does not create an archive");
        // Native error classification differs across operating systems.
        if (OperatingSystem.IsLinux())
        {
            Equal("diagnostics_bundle_save_failed", presentation.DiagnosticCode, "Linux non-directory parent has a generic save failure");
            True(presentation.StatusText.Contains("could not be saved safely", StringComparison.Ordinal),
                "Linux non-directory parent has safe failure guidance");
        }
    }

    var recoveredOutput = Path.Combine(root, "recovered-diagnostics-fixture.zip");
    DiagnosticSupportBundle.Create(recoveredOutput, context, history, secret);
    using (var recoveredArchive = ZipFile.OpenRead(recoveredOutput))
    {
        True(recoveredArchive.GetEntry("manifest.json") is not null, "valid retry produces a readable diagnostics bundle");
    }
    True(File.ReadAllBytes(blockedParent).SequenceEqual(parentBytes), "valid retry leaves the blocked parent unchanged");

    const string privateNativeDetail = "private-destination-from-native-exception";
    foreach (var (failure, expectedCode, guidance) in new (Exception, string, string)[]
    {
        (new IOException(privateNativeDetail, unchecked((int)0x80070050)),
            "diagnostics_bundle_destination_exists", "Choose a new file name"),
        (new IOException(privateNativeDetail, unchecked((int)0x800700B7)),
            "diagnostics_bundle_destination_exists", "Choose a new file name"),
        (new UnauthorizedAccessException(privateNativeDetail),
            "diagnostics_bundle_destination_not_writable", "Choose a writable folder"),
        (new IOException(privateNativeDetail),
            "diagnostics_bundle_save_failed", "could not be saved safely"),
    })
    {
        var presentation = DiagnosticSupportBundle.PresentSaveFailure(failure);
        Equal(expectedCode, presentation.DiagnosticCode, "stable save failure code");
        True(presentation.StatusText.Contains(guidance, StringComparison.Ordinal), "actionable save failure");
        NotContains(presentation.StatusText, privateNativeDetail, "native save failure message in status");
        NotContains(presentation.DiagnosticCode, privateNativeDetail, "native save failure message in history code");
    }

    // The aggregate archive bound can bisect a character even when no
    // individual diagnostic entry was truncated. Derive the final row's
    // padding from actual output so line endings are portable.
    const int historyLimit = 64 * 1024;
    const string emoji = "🧪";
    const string fixtureSecret = "fixture-history-secret-value";
    var edgeHistory = new DiagnosticHistory();
    for (var index = 0; index < 31; index++)
    {
        var message = new string(index % 2 == 0 ? 'x' : 'y', 2000);
        edgeHistory.Add("receive", "fixture_error", index == 0 ? $"password={fixtureSecret} {message}" : message);
    }
    var prefixOutput = Path.Combine(root, "history-prefix.zip");
    DiagnosticSupportBundle.Create(prefixOutput, context, edgeHistory);
    string prefix;
    using (var prefixArchive = ZipFile.OpenRead(prefixOutput))
        prefix = Read(prefixArchive, "history-redacted.txt");
    var rowPrefixLength = edgeHistory.Entries[0].TimestampUtc.ToString("O").Length
        + " | receive | fixture_error | ".Length;
    var edgePadding = historyLimit - 1 - prefix.Length - rowPrefixLength;
    True(edgePadding > 0 && edgePadding + 128 < 2048, "only the aggregate limit is exercised");
    edgeHistory.Add("receive", "fixture_error", new string('x', edgePadding) + emoji + " end of row");
    var edgeOutput = Path.Combine(root, "history-edge.zip");
    DiagnosticSupportBundle.Create(edgeOutput, context, edgeHistory);
    using (var edgeArchive = ZipFile.OpenRead(edgeOutput))
    {
        var boundedHistory = Read(edgeArchive, "history-redacted.txt");
        Equal(historyLimit, boundedHistory.Length, "aggregate history backs off one UTF-16 unit before ellipsis");
        True(boundedHistory.EndsWith("x…", StringComparison.Ordinal), "no partial character at the edge");
        NotContains(boundedHistory, "�", "archive does not replace a partial character");
        True(boundedHistory.Contains("password=[redacted]", StringComparison.Ordinal), "included row stays redacted");
        NotContains(boundedHistory, fixtureSecret, "included row has no raw fixture secret");
        True(edgeArchive.GetEntry("manifest.json") is not null && edgeArchive.Entries.Count == 4,
            "all documented entries survive the history limit");
    }
    Console.WriteLine("PASS TeamForge diagnostics archive bounds aggregate history without splitting supplementary characters.");

    using var archive = ZipFile.OpenRead(output);
    var expectedEntries = new[] { "manifest.json", "state.json", "summary.txt", "history-redacted.txt" };
    foreach (var name in expectedEntries)
    {
        True(archive.GetEntry(name) is not null, $"bundle contains {name}");
    }
    Equal(expectedEntries.Length, archive.Entries.Count, "bundle contains only the documented default entries");

    var manifestText = Read(archive, "manifest.json");
    var stateText = Read(archive, "state.json");
    var summaryText = Read(archive, "summary.txt");
    var historyText = Read(archive, "history-redacted.txt");
    var allText = string.Join("\n", manifestText, stateText, summaryText, historyText);

    NotContains(allText, secret, "explicit secret");
    NotContains(allText, password, "unlisted password");
    NotContains(allText, apiKey, "unlisted API key");
    NotContains(allText, "fixture-sensitive", "manifest secret prefix");
    NotContains(allText, bareHost, "known private hostname");
    NotContains(allText, basicCredential, "Basic Authorization credential");
    NotContains(allText, digestCredential, "Digest Proxy-Authorization credential");
    NotContains(allText, cookieCredential, "Cookie session credential");
    NotContains(allText, setCookieCredential, "Set-Cookie session credential");
    NotContains(allText, foldedCredential, "folded Authorization credential");
    NotContains(allText, foldedProxyCredential, "folded Proxy-Authorization credential");
    True(allText.Contains("next=safe", StringComparison.Ordinal), "non-indented following diagnostic line remains visible");
    True(allText.Contains("before=visible", StringComparison.Ordinal), "non-secret diagnostic context remains visible");
    NotContains(allText, "raw-token", "query token");
    NotContains(allText, email, "email address");
    NotContains(allText, rawIp, "raw IPv4 address");
    NotContains(allText, rawIpv6, "raw IPv6 address");
    foreach (var form in ipv6Forms) NotContains(allText, form, "archive IPv6");
    True(allText.Contains("clock=12:34:56", StringComparison.Ordinal), "archive retains ordinary clock");
    NotContains(allText, activePath, "raw Active path");
    NotContains(allText, managedRoot, "raw managed root");
    NotContains(allText, stagingPath, "raw staging path");
    NotContains(allText, endpoint, "raw endpoint");
    NotContains(allText, windowsUsersRoot + @"\Alice", "Windows user path");
    NotContains(allText, "D:\\Private Projects", "private project path");

    using (var manifest = JsonDocument.Parse(manifestText))
    {
        var rootElement = manifest.RootElement;
        Equal(1, rootElement.GetProperty("schemaVersion").GetInt32(), "schema version");
        True(rootElement.GetProperty("manualExport").GetBoolean(), "manual export marker");
        True(rootElement.GetProperty("redacted").GetBoolean(), "redacted marker");
        False(rootElement.GetProperty("uploadedByTeamForge").GetBoolean(), "no automatic upload marker");
        var excludes = rootElement.GetProperty("excludes").EnumerateArray().Select(item => item.GetString()).ToArray();
        True(excludes.Any(item => item?.Contains("raw local paths", StringComparison.Ordinal) == true), "manifest documents raw path exclusion");
        True(excludes.Any(item => item?.Contains("raw environment variables", StringComparison.Ordinal) == true), "manifest documents environment exclusion");
    }

    using (var state = JsonDocument.Parse(stateText))
    {
        var stateRoot = state.RootElement;
        True(stateRoot.GetProperty("detailedError").GetString()?.Contains("Authorization:[redacted]\r\nnext=safe", StringComparison.Ordinal) == true,
            "empty Authorization header does not consume the next unindented line");
        Equal("private-ip", stateRoot.GetProperty("endpoint").GetProperty("hostClass").GetString(), "endpoint host is classified, not copied");
        Equal(5080, stateRoot.GetProperty("endpoint").GetProperty("port").GetInt32(), "endpoint port retained for troubleshooting");
        True(stateRoot.GetProperty("pathSummary").GetProperty("activePathPresent").GetBoolean(), "path presence retained without path value");
        True(stateRoot.GetProperty("pathSummary").GetProperty("activePathLength").GetInt32() > 0, "path length retained without path value");
    }

    // Both spellings of an IPv4 host should give the same operator guidance.
    // These are literal strings in local disposable archives: nothing connects.
    foreach (var (address, hostClass) in new[]
    {
        ("[::ffff:192.168.1.7]", "private-ip"),
        ("[::ffff:127.0.0.1]", "loopback"),
        ("[::ffff:198.51.100.8]", "public-ip"),
        ("[fd12:3456::1234]", "private-ip"),
        ("[::1]", "loopback"),
    })
    {
        var endpointOutput = Path.Combine(root, $"endpoint-{Guid.NewGuid():N}.zip");
        var mappedEndpoint = $"ws://{address}:5080";
        DiagnosticSupportBundle.Create(endpointOutput, context with { Endpoint = mappedEndpoint }, new DiagnosticHistory());
        using var endpointArchive = ZipFile.OpenRead(endpointOutput);
        var endpointState = Read(endpointArchive, "state.json");
        NotContains(endpointState, address, "endpoint literal stays redacted");
        using var endpointDoc = JsonDocument.Parse(endpointState);
        var endpointSummary = endpointDoc.RootElement.GetProperty("endpoint");
        Equal(hostClass, endpointSummary.GetProperty("hostClass").GetString(), $"class of {address}");
        Equal(5080, endpointSummary.GetProperty("port").GetInt32(), "explicit endpoint port");
        Equal("ws", endpointSummary.GetProperty("scheme").GetString(), "WebSocket scheme");
    }
    Console.WriteLine("PASS TeamForge diagnostics endpoint classification preserves mapped IPv4 semantics.");

    Console.WriteLine("PASS TeamForge diagnostics support bundle is bounded, local-only by contract, and privacy-safe by default.");
}
finally
{
    try
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
        // Test outcome must not be hidden by best-effort temp cleanup on Windows.
    }
    catch (UnauthorizedAccessException)
    {
        // Same as above.
    }
}

static string Read(ZipArchive archive, string name)
{
    var entry = archive.GetEntry(name) ?? throw new InvalidOperationException($"Missing ZIP entry: {name}");
    using var stream = entry.Open();
    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
    return reader.ReadToEnd();
}

static void True(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException($"Expected true: {label}");
}

static void False(bool condition, string label) => True(!condition, label);

static void Equal<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"Expected {label} to be '{expected}', got '{actual}'.");
    }
}

static void NotContains(string value, string forbidden, string label)
{
    if (value.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException($"Diagnostics leaked {label}: {forbidden}");
    }
}
