using System.Text.Json;

namespace TeamForge.Launcher.Core;

// A local saved-content copy is intentionally not a VerifiedActiveProject.
// The bridge verifies the source; the UI validates the correlated result and
// its committed report before exposing a folder for inspection only.
public sealed record SavedProjectCopyResult(string DirectoryPath, long SourceRevision,
    string SourceDescriptorHash, long Files, long Bytes, long OmittedImportedAssets, string SourceRevisionName)
{
    private const string State = "unvalidated_saved_copy";
    private const string Prefix = "TeamForge-SavedCopy-";
    // Same bound as the signed publication metadata reader's default.
    private const int ReportMaximumBytes = 65_536;

    public static SavedProjectCopyResult FromBridgeResult(JsonElement message, string outputParent, string activePath)
    {
        if (message.ValueKind != JsonValueKind.Object || message.EnumerateObject().Count() != 8 ||
            Text(message, "state") != State || !True(message, "requiresUnityReview"))
            throw new InvalidDataException("The runtime did not return a detached saved copy.");
        if (!Path.IsPathFullyQualified(outputParent)) throw new InvalidDataException("The selected copy parent must be absolute.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputParent));
        var directory = Path.TrimEndingDirectorySeparator(PathSafety.NormalizeAbsolute(Text(message, "output"), "Saved copy folder"));
        var name = Path.GetFileName(directory);
        if (!string.Equals(Path.GetDirectoryName(directory), parent, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !name.StartsWith(Prefix, StringComparison.Ordinal) || name.Length <= Prefix.Length)
            throw new InvalidDataException("The saved copy must be a new child of the selected folder.");
        var result = new SavedProjectCopyResult(directory, Count(message, "sourceRevision", 1),
            PathSafety.RequireSha256(Text(message, "sourceDescriptorHash"), "Source descriptor"),
            Count(message, "files", 1), Count(message, "bytes"), Count(message, "omittedImportedAssets"),
            Path.GetFileName(Path.TrimEndingDirectorySeparator(PathSafety.NormalizeAbsolute(activePath, "Selected signed revision"))));
        result.ValidateFolder();
        return result;
    }

    public void ValidateFolder()
    {
        var candidate = Path.Combine(DirectoryPath, "candidate");
        var settings = Path.Combine(candidate, "ProjectSettings");
        PathSafety.RequireNoReparsePointsOnExistingPath(settings);
        if (!Directory.Exists(settings) || !Directory.Exists(Path.Combine(candidate, "Assets")) ||
            Directory.EnumerateFileSystemEntries(settings).Any(p =>
                string.Equals(Path.GetFileName(p), "TeamForgeProject.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(p), "TeamForgeProject.json.lock", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The detached candidate is unavailable or has an Active identity.");
        PathSafety.RequireNoReparsePointsOnExistingPath(Path.Combine(candidate, "Assets"));
        var reportPath = Path.Combine(DirectoryPath, "saved-copy.json");
        PathSafety.RequireRegularFile(reportPath, ReportMaximumBytes);
        using var reportStream = new FileStream(reportPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[ReportMaximumBytes + 1];
        var length = reportStream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length > ReportMaximumBytes) throw new InvalidDataException("The saved-copy report is too large.");
        using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
        var report = document.RootElement;
        if (report.ValueKind != JsonValueKind.Object || Count(report, "schemaVersion", 1) != 1 || Text(report, "state") != State ||
            !True(report, "savedUnityContentOnly") || !True(report, "requiresUnityReview") ||
            !report.TryGetProperty("includesUnsavedChanges", out var unsaved) || unsaved.ValueKind != JsonValueKind.False ||
            Count(report, "sourceRevision", 1) != SourceRevision || Text(report, "sourceDescriptorHash") != SourceDescriptorHash ||
            Count(report, "files", 1) != Files || Count(report, "bytes") != Bytes || Count(report, "omittedImportedAssets") != OmittedImportedAssets)
            throw new InvalidDataException("The saved-copy report does not match the result.");
        var manifest = PathSafety.RequireSha256(Text(report, "sourceManifestHash"), "Source manifest");
        PathSafety.RequireSha256(Text(report, "snapshotManifestHash"), "Snapshot manifest");
        if (SourceRevisionName != FormattableString.Invariant($"{SourceRevision}-{manifest[..12]}"))
            throw new InvalidDataException("The saved copy is not from the selected revision.");
    }

    public string GetCandidateFolder()
    {
        ValidateFolder();
        return Path.Combine(DirectoryPath, "candidate");
    }

    private static string Text(JsonElement source, string key) =>
        source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            ? text : throw new InvalidDataException("The saved-copy result contains invalid text.");
    private static bool True(JsonElement source, string key) => source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    private static long Count(JsonElement source, string key, long minimum = 0)
    {
        if (!source.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var count) ||
            count < minimum || count > 9_007_199_254_740_991L)
            throw new InvalidDataException("The saved-copy result contains invalid counts.");
        return count;
    }
}
