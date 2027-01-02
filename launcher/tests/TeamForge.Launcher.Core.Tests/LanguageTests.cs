using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using TeamForge.Launcher.Core;

internal static class LanguageTests
{
    private static readonly Regex Hangul = new("[가-힣]");

    internal static Task EachFailureIsThereInKorean()
    {
        var source = File.ReadAllText(Path.Combine(Sources(), "TeamForge.Launcher.Core", "DiagnosticsRecovery.cs"));
        source = source[..source.IndexOf("class DiagnosticHistory", StringComparison.Ordinal)];
        var codes = Regex.Matches(source, "case \"([a-z_]+)\":").Select(match => match.Groups[1].Value).ToArray();
        Require(codes.Length > 60, "The failure codes are found in the source.");
        foreach (var code in codes.Append("a_code_of_tomorrow"))
            foreach (var existing in new[] { false, true })
            {
                var state = new DiagnosticContext
                {
                    LauncherVersion = "9.8.7", InviteProductVersion = existing ? "6.5.4" : string.Empty, UnityVersion = "6000.3.28f1",
                    RuntimeVerificationStage = existing ? "stage-x" : string.Empty,
                    PreviousVerifiedActiveAvailable = existing, ActivePath = existing ? @"C:\Projects\one" : string.Empty,
                };
                var english = In(false, () => RecoveryUx.Resolve(code, state));
                var korean = In(true, () => RecoveryUx.Resolve(code, state));
                Require(korean.Actions.SequenceEqual(english.Actions), $"{code}: the same can be done in both.");
                Require(!Hangul.IsMatch(english.Title + english.Message), $"{code}: English stays English.");
                Require(Hangul.IsMatch(korean.Title) && Hangul.IsMatch(korean.Message), $"{code}: said in Korean.");
                foreach (var value in new[] { "9.8.7", "6.5.4", "6000.3.28f1", "stage-x" })
                    Require(english.Message.Contains(value) == korean.Message.Contains(value), $"{code}: {value} is in both.");
                if (code != "a_code_of_tomorrow")
                    Require(korean.Title != In(true, () => RecoveryUx.Resolve("a_code_of_tomorrow", state)).Title, $"{code}: has a text of its own.");
            }
        return Task.CompletedTask;
    }

    internal static Task EachTextOfTheWindowsIsInTheTable()
    {
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Sources(), "*.cs", SearchOption.AllDirectories).Where(file => !IsBuilt(file)))
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "\\bOf\\(\"((?:[^\"\\\\]|\\\\.)*)\"\\)"))
                if (!LauncherLanguage.Korean.ContainsKey(Regex.Unescape(match.Groups[1].Value))) missing.Add(match.Groups[1].Value);
        var layouts = 0;
        foreach (var file in Directory.EnumerateFiles(Sources(), "*.xaml", SearchOption.AllDirectories).Where(file => !IsBuilt(file)))
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "\\s(?:Text|Content|Header|ToolTip|Title|AutomationProperties\\.Name)=\"([^\"{]*[a-z][^\"{]*)\""))
            {
                layouts++;
                var text = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
                if (text != "TeamForge" && !LauncherLanguage.Korean.ContainsKey(text)) missing.Add(text);
            }
        foreach (var active in new[] { false, true })
            foreach (var alias in new[] { false, true })
                if (new ExecutionAliasUnavailableException(active, alias).Message is var reason && !LauncherLanguage.Korean.ContainsKey(reason)) missing.Add(reason);
        Require(layouts > 50, "The texts of the layouts are found in the source.");
        Require(missing.Count == 0, "Without Korean: " + string.Join(" | ", missing));
        foreach (var (english, korean) in LauncherLanguage.Korean)
        {
            Require(korean.Length > 0 && (english is "Project" or "Project UUID" || Hangul.IsMatch(korean)), $"'{english}' is said in Korean.");
            // What follows a | is what a file dialog looks for.
            if (english.Contains("|*.")) Require(english[english.IndexOf('|')..].Split('|').Where(part => part.StartsWith("*.")).SequenceEqual(
                korean[korean.IndexOf('|')..].Split('|').Where(part => part.StartsWith("*."))), $"'{english}' finds the same files.");
        }
        return Task.CompletedTask;
    }

    internal static Task RecoveryPackageMessagesAreInKorean()
    {
        foreach (var english in new[]
        {
            "A referenced local Package is not included in the project files that TeamForge can copy. Keep the original. Use a Package folder inside the project outside excluded or generated folders, update the dependency reference, then retry.",
            "This version cannot copy a referenced compressed local Package. Keep the original. Use its unpacked Package folder inside the project and update the dependency reference, then retry.",
        })
        {
            const string fallback = "일반 오류";
            var korean = In(true, () => LauncherLanguage.OfRuntime(english, fallback));
            Require(korean != fallback && Hangul.IsMatch(korean) && korean.Contains("Package") && korean.Contains("원본"),
                "Package recovery guidance must be actionable Korean rather than generic fallback.");
            Require(In(false, () => LauncherLanguage.OfRuntime(english, fallback)) == english,
                "English recovery guidance must remain unchanged.");
        }
        return Task.CompletedTask;
    }

    internal static Task ProgressAndTrustSayTheSameInKorean()
    {
        using var progress = JsonDocument.Parse("""{"state":"downloading","completedBytes":3072,"totalBytes":4096,"resumedBytes":1024,"transferredBytes":2048,"completedChunks":3,"totalChunks":4,"resumedChunks":1}""");
        var english = In(false, () => ReceiveProgressPresentation.FromMessage(progress.RootElement));
        var korean = In(true, () => ReceiveProgressPresentation.FromMessage(progress.RootElement));
        Require(english.StatusText == "Receiving project data… 3 of 4 chunks verified (1 reused from cache). 1 KiB reused locally, 2 KiB newly received.", english.StatusText);
        Require(korean.StatusText == "Project를 받는 중… 4조각 중 3조각 확인 (전에 받은 것 1개). 전에 받은 것 1 KiB, 새로 받은 것 2 KiB.", korean.StatusText);
        Require(korean.Percent == english.Percent && korean.TransferState == english.TransferState, "Only the text differs.");

        using var trust = JsonDocument.Parse("""{"challengeId":"c","projectId":"none","projectUuid":"u","publisherFingerprint":"new","ownerFingerprint":"same","previousPublisherFingerprint":"old","previousOwnerFingerprint":"same","baselineRevision":7,"containsScripts":true}""");
        var asked = In(true, () => TrustPresentation.FromBridgeEvent(trust.RootElement));
        Require(asked.PublisherChanged && !asked.OwnerChanged && asked.WarningText.Contains("보낸 사람의 지문") && !asked.WarningText.Contains("소유자"), "The warning names what changed.");
        Require(asked.FriendlyFields[0].Value == "none", "The name of a Project is never translated.");
        Require(asked.AdvancedFields.Any(field => field is { Label: "스크립트 포함", Value: "예" }), "Scripts are named.");
        Require(In(false, () => TrustPresentation.FromBridgeEvent(trust.RootElement)).WarningText.StartsWith("Warning: the publisher"), "English as before.");
        return Task.CompletedTask;
    }

    private static T In<T>(bool korean, Func<T> read)
    {
        LauncherLanguage.KoreanForTests = korean;
        try { return read(); }
        finally { LauncherLanguage.KoreanForTests = null; }
    }

    private static bool IsBuilt(string file) => file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin");

    private static string Sources([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src"));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
