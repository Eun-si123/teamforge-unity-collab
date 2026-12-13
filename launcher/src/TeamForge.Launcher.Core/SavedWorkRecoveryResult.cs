using System.Text.Json;

namespace TeamForge.Launcher.Core;

// A detached draft is not a VerifiedActiveProject and must never reach the
// Unity launch or join path. Its path is only offered for local inspection.
public sealed record SavedWorkRecoveryResult(
    string DirectoryPath, long CurrentRevision, long Applied, long AlreadyEqual,
    long Conflicts, long CheckedMetadata, long UnidentifiedMetadata, long DuplicateGuids)
{
    // Null denotes older runtimes without content-level merge evidence.
    public long? SemanticMerged { get; init; }
    public long? RemappedScenes { get; init; }
    public SavedWorkReferenceSummary? ReferenceReview { get; init; }
    public bool ReviewGuideAvailable { get; init; }

    public static SavedWorkRecoveryResult FromBridgeResult(JsonElement message, string outputParent)
    {
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String ||
            state.GetString() != "unvalidated_recovery_candidate" ||
            !message.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.String ||
            !message.TryGetProperty("guidReview", out var guids) || guids.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The runtime did not return a detached recovery result.");
        if (!Path.IsPathFullyQualified(outputParent))
            throw new InvalidDataException("The selected recovery parent must be an absolute path.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputParent));
        var directory = Path.TrimEndingDirectorySeparator(PathSafety.NormalizeAbsolute(output.GetString()!, "Recovery folder"));
        PathSafety.RequireContainedBy(directory, parent, "Recovery folder");
        if (!string.Equals(Path.GetDirectoryName(directory), parent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(directory).StartsWith("TeamForge-Recovery-", StringComparison.Ordinal) ||
            Path.GetFileName(directory).Length <= "TeamForge-Recovery-".Length)
            throw new InvalidDataException("Recovery must return a new child of the selected directory.");
        var result = new SavedWorkRecoveryResult(directory, ReadCount(message, "currentRevision", 1),
            ReadCount(message, "applied"), ReadCount(message, "alreadyEqual"), ReadCount(message, "conflicts"),
            ReadCount(guids, "checkedMetadata"), ReadCount(guids, "unidentifiedMetadata"), ReadCount(guids, "duplicateGuids"))
        {
            SemanticMerged = message.TryGetProperty("semanticMerged", out _) ? ReadCount(message, "semanticMerged") : null,
            RemappedScenes = message.TryGetProperty("remappedScenes", out _) ? ReadCount(message, "remappedScenes") : null,
            ReferenceReview = message.TryGetProperty("referenceReview", out var review) ? ReadReferenceReview(review) : null,
            ReviewGuideAvailable = message.TryGetProperty("reviewGuideAvailable", out var guide)
                ? guide.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new InvalidDataException("The recovery guide availability is invalid."),
                } : false,
        };
        if (result.RemappedScenes is long remapped && (result.SemanticMerged is not long merged || remapped > merged))
            throw new InvalidDataException("The recovery result contains inconsistent Scene remap counts.");
        result.ValidateFolder();
        return result;
    }

    public void ValidateFolder()
    {
        PathSafety.RequireNoReparsePointsOnExistingPath(DirectoryPath);
        PathSafety.RequireRegularFile(Path.Combine(DirectoryPath, "recovery-review.json"), long.MaxValue);
        if (ReviewGuideAvailable)
            PathSafety.RequireRegularFile(Path.Combine(DirectoryPath, "recovery-review.txt"), 1024 * 1024);
        var candidate = Path.Combine(DirectoryPath, "candidate");
        PathSafety.RequireNoReparsePointsOnExistingPath(candidate);
        if (!Directory.Exists(candidate) ||
            File.Exists(Path.Combine(candidate, "ProjectSettings", "TeamForgeProject.json")))
            throw new InvalidDataException("The detached recovery candidate is unavailable or has an Active identity.");
    }

    public bool HasPreservedFiles => Directory.Exists(Path.Combine(DirectoryPath, "unmerged-local"));

    // Fixed folder names only. Never shell-open a path supplied by a report,
    // or launch the detached draft as Unity/Active.
    public string GetReviewDirectory(SavedWorkReviewTarget target)
    {
        ValidateFolder();
        var directory = target switch
        {
            SavedWorkReviewTarget.Review => DirectoryPath,
            SavedWorkReviewTarget.Candidate => Path.Combine(DirectoryPath, "candidate"),
            SavedWorkReviewTarget.Preserved => Path.Combine(DirectoryPath, "unmerged-local"),
            _ => throw new InvalidDataException("The requested recovery view is invalid."),
        };
        PathSafety.RequireNoReparsePointsOnExistingPath(directory);
        if (!Directory.Exists(directory))
            throw new InvalidDataException("The requested recovery folder is unavailable.");
        return directory;
    }

    private static SavedWorkReferenceSummary ReadReferenceReview(JsonElement review)
    {
        if (review.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The reference review is invalid.");
        var summary = new SavedWorkReferenceSummary(
            ReadCount(review, "scanned"), ReadCount(review, "partial"), ReadCount(review, "outsideFormat"), ReadCount(review, "metadataExcluded"),
            ReadCount(review, "skipped"), ReadCount(review, "potentialIssues"), ReadCount(review, "unverified"))
        {
            TagDefinitionCoverage = ReadTagDefinitionCoverage(review),
        };
        if (summary.Scanned == 0 && summary.Partial == 0 && (summary.PotentialIssues > 0 || summary.Unverified > 0))
            throw new InvalidDataException("Reference findings require scanned text.");
        return summary;
    }

    private static SavedWorkTagDefinitionCoverage ReadTagDefinitionCoverage(JsonElement review)
    {
        if (!review.TryGetProperty("tagDefinitionCoverage", out var value))
            return SavedWorkTagDefinitionCoverage.NotReported;
        return (value.ValueKind == JsonValueKind.String ? value.GetString() : null) switch
        {
            "not_applicable" => SavedWorkTagDefinitionCoverage.NotApplicable,
            "canonical_settings_compared" => SavedWorkTagDefinitionCoverage.CanonicalSettingsCompared,
            _ => SavedWorkTagDefinitionCoverage.Unverified,
        };
    }

    private static long ReadCount(JsonElement source, string key, long minimum = 0)
    {
        if (!source.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out var result) || result < minimum || result > 9_007_199_254_740_991L)
            throw new InvalidDataException("The recovery result contains invalid counts.");
        return result;
    }
}


public sealed record SavedWorkReferenceSummary(long Scanned, long Partial, long OutsideFormat, long MetadataExcluded,
    long Skipped, long PotentialIssues, long Unverified)
{
    public SavedWorkTagDefinitionCoverage TagDefinitionCoverage { get; init; }
    public bool RequiresTagDefinitionReview => TagDefinitionCoverage == SavedWorkTagDefinitionCoverage.Unverified;
}

public enum SavedWorkTagDefinitionCoverage { NotReported, NotApplicable, CanonicalSettingsCompared, Unverified }


public enum SavedWorkReviewTarget { Review, Candidate, Preserved }
