using System.Text.Json;

namespace TeamForge.Launcher.Core;

public sealed class SupersededOnlineProjectException : IOException
{
    internal SupersededOnlineProjectException()
        : base("This received project is no longer the current version for online launch.") { }
}

public static partial class UnityLaunchPolicy
{
    private const int MaximumCurrentPointerBytes = 64 * 1024;

    // This is a freshness check against the pointer written by Project Peer,
    // not an alternative to signed receipt or Editor handoff validation.
    // The pointer can still change after the check returns.
    public static async Task RequireCurrentOnlineProjectAsync(
        VerifiedActiveProject project, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!UuidRegex().IsMatch(project.ProjectUuid) ||
            !IsSupportedActiveBaselineRevision(project.BaselineRevision) ||
            !PathSafety.MatchesSha256Syntax(project.ManifestSha256) ||
            !PathSafety.MatchesSha256Syntax(project.DescriptorSha256) ||
            !PathSafety.MatchesSha256Syntax(project.PublisherKeyId))
        {
            throw new InvalidDataException("The online Unity launch identity is incomplete.");
        }

        var projectRoot = Path.Combine(project.ProjectsRoot, project.ProjectUuid);
        var activeName = FormattableString.Invariant(
            $"{project.BaselineRevision}-{project.ManifestSha256[..12]}");
        var expectedPath = Path.Combine(projectRoot, "active", activeName);
        if (!string.Equals(project.ActivePath, expectedPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("The online Unity launch path does not match its verified identity.");
        }

        var pointer = Path.Combine(projectRoot, "metadata", "current.json");
        PathSafety.RequireRegularFile(pointer, MaximumCurrentPointerBytes);
        await using var stream = new FileStream(pointer, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var bytes = new byte[MaximumCurrentPointerBytes + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false,
            cancellationToken).ConfigureAwait(false);
        if (length > MaximumCurrentPointerBytes)
        {
            throw new InvalidDataException("The managed current pointer exceeds the safe size limit.");
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() != 8 ||
                !MatchesNumber(root, "schemaVersion", 1) ||
                !root.TryGetProperty("baselineRevision", out var revisionValue) ||
                revisionValue.ValueKind != JsonValueKind.Number || !revisionValue.TryGetInt64(out var revision) ||
                !IsSupportedActiveBaselineRevision(revision) ||
                !MatchesText(root, "projectUuid", project.ProjectUuid) ||
                !root.TryGetProperty("activatedAtUnixMs", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out var ms) ||
                !IsSupportedActiveBaselineRevision(ms))
            {
                throw new InvalidDataException("The managed current pointer identity is invalid.");
            }

            var manifest = PathSafety.RequireSha256(ReadRequiredString(root, "manifestHash"), "Current manifest hash");
            var descriptor = PathSafety.RequireSha256(ReadRequiredString(root, "descriptorHash"), "Current descriptor hash");
            var publisher = PathSafety.RequireSha256(ReadRequiredString(root, "publisherKeyId"), "Current publisher key ID");
            var relative = FormattableString.Invariant($"active/{revision}-{manifest[..12]}");
            if (!MatchesText(root, "activeRelativePath", relative))
                throw new InvalidDataException("The managed current pointer does not use its canonical path.");

            if (revision != project.BaselineRevision ||
                !string.Equals(manifest, project.ManifestSha256, StringComparison.Ordinal) ||
                !string.Equals(descriptor, project.DescriptorSha256, StringComparison.Ordinal) ||
                !string.Equals(publisher, project.PublisherKeyId, StringComparison.Ordinal))
                throw new SupersededOnlineProjectException();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The managed current pointer is not valid JSON.");
        }
    }

    private static bool MatchesText(JsonElement root, string key, string expected) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static bool MatchesNumber(JsonElement root, string key, long expected) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number == expected;
}
