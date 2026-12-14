using System.Reflection;
using System.Text.Json;
using TeamForge.Launcher.Core;

// Inventory of the Launcher's JSON string readers. The four private helpers are
// not interchangeable: BridgeClient/MainWindow keep any string (including an
// empty one) and throw on a non-object frame, the receive-progress reader
// collapses whitespace and returns null for a non-object, and the project-update
// review reader refuses a missing or non-string member. These cases freeze that
// split so a later "cleanup" has to decide it instead of silently harmonizing it.
internal static class JsonReadContractTests
{
    private static readonly BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;

    public static Task ReaderContractsAsync()
    {
        var read = typeof(BridgeClient).GetMethod("ReadString", StaticNonPublic);
        Require(read is not null, "BridgeClient.ReadString moved; update this JSON reader inventory.");
        var reader = read!;

        Require(Read(reader, "{\"value\":\"text\"}") == "text", "A string member must be returned verbatim.");
        Require(Read(reader, "{\"value\":\"\"}") == "", "An empty string is kept by this reader.");
        Require(Read(reader, "{\"value\":\"  \"}") == "  ", "Whitespace is kept by this reader.");
        Require(Read(reader, "{}") is null, "A missing member is null.");
        Require(Read(reader, "{\"value\":null}") is null, "A JSON null is null.");
        Require(Read(reader, "{\"value\":12}") is null, "A number is not a string.");
        Require(Read(reader, "{\"value\":true}") is null, "A boolean is not a string.");
        Require(ThrowsNonObject(reader), "A non-object frame makes this reader throw; the bridge refuses the frame first.");

        using (var progressText = JsonDocument.Parse("\"text\""))
        {
            var progress = ReceiveProgressPresentation.FromMessage(progressText.RootElement);
            Require(progress.TransferState == "receiving", "The progress reader must not throw on a non-object message.");
            Require(progress.StatusText == "Receiving project data…", "The progress reader falls back to its default text.");
        }
        using (var blankProgress = JsonDocument.Parse("{\"state\":\"  \"}"))
        {
            var progress = ReceiveProgressPresentation.FromMessage(blankProgress.RootElement);
            Require(progress.TransferState == "receiving", "Whitespace collapses to the default progress phase.");
        }
        using (var verifying = JsonDocument.Parse("{\"state\":\"verifying\"}"))
        {
            Require(ReceiveProgressPresentation.FromMessage(verifying.RootElement).TransferState == "verifying",
                "A known progress phase is still mapped.");
        }
        using (var reviewText = JsonDocument.Parse("\"text\""))
        {
            Require(ThrowsInvalidData(() => ProjectUpdateReviewPresentation.FromBridgeEvent(reviewText.RootElement)),
                "The review reader refuses a non-object message.");
        }
        using (var reviewNull = JsonDocument.Parse("{\"challengeId\":null}"))
        {
            Require(ThrowsInvalidData(() => ProjectUpdateReviewPresentation.FromBridgeEvent(reviewNull.RootElement)),
                "The review reader refuses a missing or non-string member.");
        }

        return Task.CompletedTask;
    }

    public static Task DuplicateNamePolicyAsync()
    {
        // BridgeClient parses with default JsonDocumentOptions, so a repeated
        // name in one frame resolves to its last value before any reader runs.
        // This Launcher path has no exact-field admission check; the four
        // readers above only see the already-resolved tree.
        var read = typeof(BridgeClient).GetMethod("ReadString", StaticNonPublic);
        Require(read is not null, "BridgeClient.ReadString moved; update this duplicate-name contract.");
        Require(Read(read!, "{\"value\":\"first\",\"value\":\"second\"}") == "second",
            "The frame parser keeps the last duplicate name.");
        using (var document = JsonDocument.Parse("{\"value\":\"first\",\"value\":\"second\"}"))
        {
            Require(document.RootElement.GetProperty("value").GetString() == "second",
                "The parsed tree itself holds the last duplicate value.");
        }

        return Task.CompletedTask;
    }

    public static Task Sha256IdentityContractAsync()
    {
        const string valid = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        Require(PathSafety.MatchesSha256Syntax(valid), "Lowercase hex digest is accepted.");
        Require(PathSafety.RequireSha256(valid, "test field") == valid, "The validator returns the exact original digest.");
        foreach (var rejected in new[] { string.Empty, valid[..^1], valid + "0", valid.ToUpperInvariant(),
            " " + valid, valid + " ", valid[..^1] + "g", valid[..^1] + "ａ", valid[..32] + "\n" + valid[33..] })
        {
            Require(!PathSafety.MatchesSha256Syntax(rejected), "Invalid digest fails the shared check.");
            Require(ThrowsInvalidData(() => PathSafety.RequireSha256(rejected, "test field")),
                "The throwing boundary retains InvalidDataException.");
        }
        return Task.CompletedTask;
    }

    private static string? Read(MethodInfo reader, string json)
    {
        using var document = JsonDocument.Parse(json);
        return (string?)reader.Invoke(null, new object[] { document.RootElement, "value" });
    }

    private static bool ThrowsNonObject(MethodInfo reader)
    {
        using var document = JsonDocument.Parse("[]");
        try
        {
            reader.Invoke(null, new object[] { document.RootElement, "value" });
            return false;
        }
        catch (TargetInvocationException exception)
        {
            return exception.InnerException is InvalidOperationException;
        }
    }

    private static bool ThrowsInvalidData(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
