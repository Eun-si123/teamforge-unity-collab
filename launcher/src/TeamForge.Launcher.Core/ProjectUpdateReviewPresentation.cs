using System.Text.Json;

namespace TeamForge.Launcher.Core;

public sealed record ProjectUpdateDisplayChange(string Label, string Path);

public sealed record GuestSavedWorkReview(long LocalOnly, long SameAsHost, long DifferentOnBoth);

public sealed record GuestAssetMoveReview(long Count, long LocalDifferences, int Shown);

public sealed record ProjectUpdateReviewPresentation(
    string ChallengeId,
    long CurrentRevision,
    long ProposedRevision,
    long AddedCount,
    long ModifiedCount,
    long RemovedCount,
    IReadOnlyList<ProjectUpdateDisplayChange> Changes)
{
    private const long MaximumSafeInteger = 9_007_199_254_740_991;
    private const int MaximumPathCharacters = 512;
    private const int MaximumPreviewCharacters = 240;
    private const string InvalidMessage = "The runtime returned an invalid project update review.";

    // Null means unavailable or an older runtime, never zero changes.
    public GuestSavedWorkReview? SavedWork { get; init; }

    public GuestAssetMoveReview? AssetMoves { get; init; }

    public long TotalChanges => AddedCount + ModifiedCount + RemovedCount;

    public static ProjectUpdateReviewPresentation FromBridgeEvent(JsonElement message, params string?[] secrets)
    {
        if (message.ValueKind != JsonValueKind.Object) throw new InvalidDataException(InvalidMessage);
        var challenge = ReadString(message, "challengeId");
        var currentRevision = ReadInteger(message, "currentRevision");
        var proposedRevision = ReadInteger(message, "proposedRevision");
        var currentHash = ReadString(message, "currentManifestHash");
        var proposedHash = ReadString(message, "proposedManifestHash");
        if (challenge.Length != 36 || !Guid.TryParseExact(challenge, "D", out var parsed) || parsed == Guid.Empty ||
            challenge != parsed.ToString("D") || currentRevision == 0 || proposedRevision <= currentRevision ||
            !IsDigest(currentHash) || !IsDigest(proposedHash) || currentHash == proposedHash ||
            !message.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array ||
            changes.GetArrayLength() > 12)
            throw new InvalidDataException(InvalidMessage);

        var added = ReadInteger(message, "addedCount");
        var modified = ReadInteger(message, "modifiedCount");
        var removed = ReadInteger(message, "removedCount");
        var available = new Dictionary<string, (string Label, long Count)>(StringComparer.Ordinal)
        {
            ["added"] = (LauncherLanguage.T("Added", "추가"), added),
            ["modified"] = (LauncherLanguage.T("Modified", "변경"), modified),
            ["removed"] = (LauncherLanguage.T("Removed", "삭제"), removed),
        };
        var displayed = new List<ProjectUpdateDisplayChange>(changes.GetArrayLength());
        foreach (var change in changes.EnumerateArray())
        {
            if (change.ValueKind != JsonValueKind.Object) throw new InvalidDataException(InvalidMessage);
            var kind = ReadString(change, "kind");
            if (!available.TryGetValue(kind, out var entry) || entry.Count == 0)
                throw new InvalidDataException(InvalidMessage);
            available[kind] = (entry.Label, entry.Count - 1);
            displayed.Add(new ProjectUpdateDisplayChange(entry.Label, DisplayPath(ReadString(change, "path"), secrets)));
        }

        GuestSavedWorkReview? savedWork = null;
        if (message.TryGetProperty("savedWork", out var work))
        {
            if (work.ValueKind != JsonValueKind.Object) throw new InvalidDataException(InvalidMessage);
            var state = ReadString(work, "state");
            if (state == "compared")
            {
                if (work.EnumerateObject().Count() != 4)
                    throw new InvalidDataException(InvalidMessage);
                var localOnly = ReadInteger(work, "localOnly");
                var sameAsHost = ReadInteger(work, "sameAsHost");
                var differentOnBoth = ReadInteger(work, "differentOnBoth");
                if (sameAsHost + differentOnBoth > added + modified + removed)
                    throw new InvalidDataException(InvalidMessage);
                savedWork = new GuestSavedWorkReview(localOnly, sameAsHost, differentOnBoth);
            }
            else if (state != "unavailable" || work.EnumerateObject().Count() != 1)
                throw new InvalidDataException(InvalidMessage);
        }

        GuestAssetMoveReview? moves = null;
        if (message.TryGetProperty("assetMoves", out var hints))
        {
            if (savedWork is null) throw new InvalidDataException(InvalidMessage);
            moves = ReadAssetMoves(hints, added, removed, savedWork, changes, displayed);
        }
        return new ProjectUpdateReviewPresentation(challenge, currentRevision, proposedRevision,
            added, modified, removed, displayed.AsReadOnly()) { SavedWork = savedWork, AssetMoves = moves };
    }

    // Each possible move accounts for an asset and its .meta on both sides.
    // Reuse only the already sanitized preview rows, never a second path source.
    private static GuestAssetMoveReview ReadAssetMoves(JsonElement hints, long added, long removed,
        GuestSavedWorkReview saved, JsonElement changes, List<ProjectUpdateDisplayChange> rows)
    {
        if (hints.ValueKind != JsonValueKind.Object || hints.EnumerateObject().Count() != 3 ||
            !hints.TryGetProperty("pairs", out var pairs) || pairs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(InvalidMessage);
        var count = ReadInteger(hints, "count");
        var differences = ReadInteger(hints, "localDifferences");
        if (count == 0 || count > Math.Min(added, removed) / 2 ||
            differences > Math.Min(count, saved.DifferentOnBoth) || pairs.GetArrayLength() > Math.Min(count, 3))
            throw new InvalidDataException(InvalidMessage);

        var paired = new HashSet<int>();
        var grouped = new List<ProjectUpdateDisplayChange>(rows.Count);
        var number = 0;
        foreach (var pair in pairs.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Object || pair.EnumerateObject().Count() != 2)
                throw new InvalidDataException(InvalidMessage);
            var from = ReadInteger(pair, "from");
            var to = ReadInteger(pair, "to");
            if (from >= rows.Count || to >= rows.Count ||
                !paired.Add((int)from) || !paired.Add((int)to) ||
                ReadString(changes[(int)from], "kind") != "removed" || ReadString(changes[(int)to], "kind") != "added")
                throw new InvalidDataException(InvalidMessage);
            number++;
            grouped.Add(rows[(int)from] with { Label = LauncherLanguage.T($"Move {number} from", $"이동 {number}: 원래 위치") });
            grouped.Add(rows[(int)to] with { Label = LauncherLanguage.T($"Move {number} to", $"이동 {number}: 새 위치") });
        }
        grouped.AddRange(rows.Where((_, index) => !paired.Contains(index)));
        rows.Clear();
        rows.AddRange(grouped);
        return new GuestAssetMoveReview(count, differences, number);
    }

    private static long ReadInteger(JsonElement message, string propertyName)
    {
        if (!message.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt64(out var value) || value is < 0 or > MaximumSafeInteger)
            throw new InvalidDataException(InvalidMessage);
        return value;
    }

    private static string ReadString(JsonElement message, string propertyName)
    {
        if (!message.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
            throw new InvalidDataException(InvalidMessage);
        return property.GetString()!;
    }

    private static bool IsDigest(string value) => value.Length == 64 &&
        value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string DisplayPath(string path, string?[] secrets)
    {
        if (path.Length is 0 or > MaximumPathCharacters || path.Any(character =>
                char.IsControl(character) || character is '\\' or ':' or '\u2028' or '\u2029' or
                '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u206F')) ||
            path.Split('/').Any(segment => segment is "" or "." or ".."))
            return "Path hidden";

        var redacted = DiagnosticHistory.Redact(path, secrets);
        if (redacted.Length <= MaximumPreviewCharacters) return redacted;
        var end = MaximumPreviewCharacters - 1;
        if (char.IsHighSurrogate(redacted[end - 1])) end--;
        return redacted[..end] + "…";
    }
}
