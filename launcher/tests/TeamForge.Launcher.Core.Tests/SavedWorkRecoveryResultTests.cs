using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class SavedWorkRecoveryResultTests
{
    public static Task DetachedResultAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "teamforge-recovery-result-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var output = Path.Combine(root, "TeamForge-Recovery-test");
            Directory.CreateDirectory(Path.Combine(output, "candidate", "ProjectSettings"));
            File.WriteAllText(Path.Combine(output, "recovery-review.json"), "{}");
            var payload = new Dictionary<string, object?>
            {
                ["state"] = "unvalidated_recovery_candidate", ["output"] = output,
                ["currentRevision"] = 2, ["applied"] = 4, ["alreadyEqual"] = 1, ["conflicts"] = 2,
                ["guidReview"] = new { checkedMetadata = 10, unidentifiedMetadata = 1, duplicateGuids = 0 },
            };
            SavedWorkRecoveryResult Decode() => SavedWorkRecoveryResult.FromBridgeResult(
                JsonSerializer.SerializeToElement(payload), root);
            var result = Decode();
            if (result.DirectoryPath != output || result.Applied != 4 || result.Conflicts != 2 ||
                result.CurrentRevision != 2 || result.CheckedMetadata != 10 || result.UnidentifiedMetadata != 1)
                throw new Exception("The actual detached result must preserve its path and counts.");
            foreach (var (key, invalid) in new (string Key, object? Value)[]
            {
                ("state", "Complete"),
                ("output", root),
                ("output", Path.Combine(root, "TeamForge-Recovery-test", "TeamForge-Recovery-nested")),
                ("output", Path.Combine(root, "..", "TeamForge-Recovery-outside")),
                ("currentRevision", 0),
                ("applied", -1),
                ("conflicts", "2"),
                ("alreadyEqual", 9_007_199_254_740_992L),
                ("guidReview", new { checkedMetadata = 10, unidentifiedMetadata = 0 }),
                ("guidReview", new { checkedMetadata = 10, unidentifiedMetadata = 0, duplicateGuids = -1 }),
            })
            {
                var previous = payload[key];
                payload[key] = invalid;
                Reject(Decode);
                payload[key] = previous;
            }
            File.WriteAllText(Path.Combine(output, "candidate", "ProjectSettings", "TeamForgeProject.json"), "{}");
            Reject(Decode);
            File.Delete(Path.Combine(output, "candidate", "ProjectSettings", "TeamForgeProject.json"));
            File.Delete(Path.Combine(output, "recovery-review.json"));
            Reject(Decode);
        }
        finally { Directory.Delete(root, recursive: true); }
        return Task.CompletedTask;
    }

    private static void Reject(Func<SavedWorkRecoveryResult> decode)
    {
        try { _ = decode(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid or incomplete recovery result was accepted.");
    }
}
