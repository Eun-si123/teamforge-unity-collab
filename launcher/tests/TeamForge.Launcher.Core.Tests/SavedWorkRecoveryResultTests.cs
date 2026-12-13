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
            if (result.SemanticMerged is not null || result.RemappedScenes is not null || result.ReferenceReview is not null || result.DirectoryPath != output || result.Applied != 4 || result.Conflicts != 2 ||
                result.CurrentRevision != 2 || result.CheckedMetadata != 10 || result.UnidentifiedMetadata != 1)
                throw new Exception("The actual detached result must preserve its path and counts.");
            if (result.ReviewGuideAvailable || result.HasPreservedFiles ||
                result.GetReviewDirectory(SavedWorkReviewTarget.Review) != output ||
                result.GetReviewDirectory(SavedWorkReviewTarget.Candidate) != Path.Combine(output, "candidate"))
                throw new Exception("Older results must still expose only valid folders.");
            Reject(() => result.GetReviewDirectory(SavedWorkReviewTarget.Preserved));
            Reject(() => result.GetReviewDirectory((SavedWorkReviewTarget)999));
            payload["reviewGuideAvailable"] = true;
            Reject(Decode);
            File.WriteAllText(Path.Combine(output, "recovery-review.txt"), "Review before use");
            Directory.CreateDirectory(Path.Combine(output, "unmerged-local"));
            result = Decode();
            if (!result.ReviewGuideAvailable || !result.HasPreservedFiles ||
                result.GetReviewDirectory(SavedWorkReviewTarget.Preserved) != Path.Combine(output, "unmerged-local"))
                throw new Exception("The guide and preserved folder must be available.");
            Directory.Delete(Path.Combine(output, "unmerged-local"));
            Reject(() => result.GetReviewDirectory(SavedWorkReviewTarget.Preserved));
            if (!OperatingSystem.IsWindows())
            {
                // Windows symlink creation can require extra privileges.
                var redirected = Path.Combine(output, "unmerged-local");
                Directory.CreateSymbolicLink(redirected, root);
                Reject(() => result.GetReviewDirectory(SavedWorkReviewTarget.Preserved));
                Directory.Delete(redirected);
            }
            payload["semanticMerged"] = 2;
            payload["remappedScenes"] = 1;
            if (Decode().SemanticMerged != 2 || Decode().RemappedScenes != 1) throw new Exception("Semantic merge count must remain distinct from whole-file changes.");
            payload["referenceReview"] = new { scanned = 2, partial = 1, outsideFormat = 6, metadataExcluded = 4, skipped = 1, potentialIssues = 3, unverified = 5 };
            if (Decode().ReferenceReview != new SavedWorkReferenceSummary(2, 1, 6, 4, 1, 3, 5))
                throw new Exception("Offline reference counts must be distinct from merge conflicts.");
            foreach (var (value, expected) in new (object? Value, SavedWorkTagDefinitionCoverage Expected)[]
            {
                ("canonical_settings_compared", SavedWorkTagDefinitionCoverage.CanonicalSettingsCompared),
                ("not_applicable", SavedWorkTagDefinitionCoverage.NotApplicable),
                ("unverified_settings", SavedWorkTagDefinitionCoverage.Unverified),
                ("future_status", SavedWorkTagDefinitionCoverage.Unverified),
                (null, SavedWorkTagDefinitionCoverage.Unverified),
            })
            {
                var before = payload["referenceReview"];
                payload["referenceReview"] = new
                {
                    scanned = 2, partial = 0, outsideFormat = 0, metadataExcluded = 0,
                    skipped = 0, potentialIssues = 0, unverified = 0, tagDefinitionCoverage = value,
                };
                var refs = Decode().ReferenceReview!;
                if (refs.TagDefinitionCoverage != expected ||
                    refs.RequiresTagDefinitionReview != (expected == SavedWorkTagDefinitionCoverage.Unverified))
                    throw new Exception("Zero reference findings must not hide unavailable tag-definition coverage.");
                payload["referenceReview"] = before;
            }
            foreach (var (key, invalid) in new (string Key, object? Value)[]
            {
                ("reviewGuideAvailable", "true"),
                ("state", "Complete"),
                ("output", root),
                ("output", Path.Combine(root, "TeamForge-Recovery-test", "TeamForge-Recovery-nested")),
                ("output", Path.Combine(root, "..", "TeamForge-Recovery-outside")),
                ("currentRevision", 0),
                ("applied", -1),
                ("conflicts", "2"),
                ("semanticMerged", -1),
                ("semanticMerged", "2"),
                ("referenceReview", "unknown"),
                ("referenceReview", new { scanned = 2 }),
                ("referenceReview", new { scanned = 2, partial = 0, outsideFormat = 0, metadataExcluded = 0, skipped = 0, potentialIssues = -1, unverified = 0 }),
                ("referenceReview", new { scanned = 0, partial = 0, outsideFormat = 0, metadataExcluded = 0, skipped = 0, potentialIssues = 1, unverified = 0 }),
                ("remappedScenes", -1),
                ("remappedScenes", 3),
                ("remappedScenes", "1"),
                ("semanticMerged", 0),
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

    public static Task RevisionListAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "teamforge-revision-list");
        var uuid = "00000000-0000-4000-8000-000000000001";
        var path = Path.Combine(root, uuid, "active", "1-aaaaaaaaaaaa");
        var row = new Dictionary<string, object?>
        {
            ["projectId"] = "Example project", ["projectUuid"] = uuid, ["previousPath"] = path,
            ["previousRevision"] = 1, ["currentRevision"] = 2,
            ["previousDescriptorHash"] = new string('a', 64), ["currentDescriptorHash"] = new string('b', 64),
        };
        var payload = new Dictionary<string, object?>
        {
            ["state"] = "recovery_revision_list", ["revisions"] = new[] { row }, ["unavailable"] = 1, ["omitted"] = 0,
        };
        SavedWorkRevisionList Decode() => SavedWorkRevisionList.FromBridgeResult(JsonSerializer.SerializeToElement(payload), root);
        var list = Decode();
        if (list.Revisions.Count != 1 || list.Revisions[0].PreviousPath != path ||
            list.Revisions[0].CurrentRevision != 2 || list.Unavailable != 1 ||
            list.Revisions[0].CurrentDescriptorHash != new string('b',64))
            throw new Exception("Revision list did not preserve the selected identity.");
        foreach (var (key, invalid) in new (string Key, object? Value)[]
        {
            ("projectUuid", "../escape"),
            ("previousPath", Path.Combine(root, "other", "active", "1-aaaaaaaaaaaa")),
            ("previousPath", Path.Combine(root, uuid, "active", "1-aaaaaaaaaaaa", "1-bbbbbbbbbbbb")),
            ("previousPath", Path.Combine(root, uuid, "active", "2-aaaaaaaaaaaa")),
            ("previousRevision", 2), ("currentRevision", "2"),
            ("previousDescriptorHash", "bad"), ("currentDescriptorHash", new string('B', 64)),
            ("projectId", "unsafe\nname"),
        })
        {
            var before = row[key]; row[key] = invalid;
            Reject(Decode);
            row[key] = before;
        }
        payload["revisions"] = new[] { row, row };
        Reject(Decode);
        payload["revisions"] = Array.Empty<object>();
        if (Decode().Revisions.Count != 0) throw new Exception("Empty revision list must be valid.");
        return Task.CompletedTask;
    }

    private static void Reject<T>(Func<T> decode)
    {
        try { _ = decode(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid or incomplete recovery result was accepted.");
    }
}
