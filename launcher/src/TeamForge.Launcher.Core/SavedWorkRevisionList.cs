using System.Text.Json;
using System.Text.RegularExpressions;

namespace TeamForge.Launcher.Core;

public sealed record SavedWorkRevisionChoice(string ProjectId, string ProjectUuid, string PreviousPath,
    long PreviousRevision, long CurrentRevision, string PreviousDescriptorHash, string CurrentDescriptorHash)
{
    public string DisplayName => $"{ProjectId}  —  revision {PreviousRevision:N0} → {CurrentRevision:N0}  ({PreviousDescriptorHash[..8]})";
}

public sealed record SavedWorkRevisionList(IReadOnlyList<SavedWorkRevisionChoice> Revisions, long Unavailable, long Omitted)
{
    public static SavedWorkRevisionList FromBridgeResult(JsonElement message, string managedRoot)
    {
        if (message.ValueKind != JsonValueKind.Object || ReadString(message, "state", 64) != "recovery_revision_list" ||
            !message.TryGetProperty("revisions", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The runtime did not return a saved revision list.");
        var root = PathSafety.NormalizeAbsolute(managedRoot, "Projects root");
        var entries = new List<SavedWorkRevisionChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            var projectId = ReadString(row, "projectId", 128);
            var uuid = ReadString(row, "projectUuid", 36);
            if (!Guid.TryParseExact(uuid, "D", out var id) || uuid != id.ToString("D"))
                throw new InvalidDataException("The revision list contains an invalid Project UUID.");
            var previous = ReadCount(row, "previousRevision", 1);
            var current = ReadCount(row, "currentRevision", 1);
            var path = PathSafety.NormalizeAbsolute(ReadString(row, "previousPath", 4096), "Retained revision");
            var activeRoot = Path.Combine(root, uuid, "active");
            var expectedPrefix = previous.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-";
            var folderName = Path.GetFileName(path);
            if (previous >= current || !PathSafety.IsContainedBy(path, activeRoot) ||
                !string.Equals(Path.GetDirectoryName(path), activeRoot, StringComparison.OrdinalIgnoreCase) ||
                !folderName.StartsWith(expectedPrefix, StringComparison.Ordinal) ||
                !Regex.IsMatch(folderName[expectedPrefix.Length..], "^[0-9a-f]{12}$") || !seen.Add(path))
                throw new InvalidDataException("The revision list contains an invalid or duplicate retained path.");
            var previousHash = ReadString(row, "previousDescriptorHash", 64);
            var currentHash = ReadString(row, "currentDescriptorHash", 64);
            PathSafety.RequireSha256(previousHash, "Previous descriptor");
            PathSafety.RequireSha256(currentHash, "Current descriptor");
            entries.Add(new SavedWorkRevisionChoice(projectId, uuid, path, previous, current, previousHash, currentHash));
        }
        return new SavedWorkRevisionList(entries.AsReadOnly(), ReadCount(message, "unavailable"), ReadCount(message, "omitted"));
    }

    private static string ReadString(JsonElement source, string key, int max)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
            string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(c => c <= 0x1f || c == 0x7f))
            throw new InvalidDataException("The revision list contains invalid text.");
        return text;
    }

    private static long ReadCount(JsonElement source, string key, long minimum = 0)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var count) ||
            count < minimum || count > 9_007_199_254_740_991L)
            throw new InvalidDataException("The revision list contains invalid counts.");
        return count;
    }
}
