using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

/// <summary>Receive feedback only; progress never authorizes activation or Unity launch.</summary>
public sealed record ReceiveProgressPresentation(string TransferState, string StatusText, double? Percent)
{
    private const long MaximumBridgeCounter = 9_007_199_254_740_991; // JavaScript safe integer

    public bool IsIndeterminate => Percent is null;

    public static ReceiveProgressPresentation FromMessage(JsonElement message)
    {
        var phase = (ReadString(message, "state") ?? ReadString(message, "stage"))?.ToLowerInvariant();
        if (phase == "materializing")
        {
            var preparingFiles = LauncherLanguage.Of("Writing and verifying Project files…");
            var spaceWarning = HasLowStagingSpace(message)
                ? LauncherLanguage.Of(" There may not be enough free space to finish writing this Project.")
                : string.Empty;
            if (ReadFileCount(message, "completedFiles", out var completedFiles) &&
                ReadFileCount(message, "totalFiles", out var totalFiles) &&
                totalFiles > 0 && completedFiles >= 0 && completedFiles <= totalFiles)
            {
                return new ReceiveProgressPresentation(phase,
                    preparingFiles + LauncherLanguage.T($" {completedFiles:N0} of {totalFiles:N0} verified.", $" {totalFiles:N0}개 중 {completedFiles:N0}개 확인.") + spaceWarning,
                    (double)completedFiles / totalFiles * 100);
            }
            return new ReceiveProgressPresentation(phase, preparingFiles + spaceWarning, null);
        }

        var (state, explanation) = phase switch
        {
            "discovering" => ("discovering", LauncherLanguage.Of("Finding the Host's project data…")),
            "downloading" => ("downloading", LauncherLanguage.Of("Receiving project data…")),
            "verifying" => ("verifying", LauncherLanguage.Of("Project data received. Verifying files before opening Unity…")),
            "awaitingtrust" => ("awaiting_trust", LauncherLanguage.Of("Waiting for Publisher approval…")),
            "activating" => ("activating", LauncherLanguage.Of("Activating the verified Project…")),
            "directtransferunavailable" => ("unavailable", LauncherLanguage.Of("The Host cannot provide the remaining data. Retry to reuse verified progress.")),
            "rejected" => ("rejected", LauncherLanguage.Of("Project verification stopped. Review the error before retrying.")),
            _ => ("receiving", (string?)null),
        };

        double? percent = null;
        if (state is "receiving" or "downloading")
        {
            percent = ReadFiniteNumber(message, "percent");
            if (percent is null)
            {
                var completed = ReadFiniteNumber(message, "completedBytes") ?? ReadFiniteNumber(message, "receivedBytes");
                var total = ReadFiniteNumber(message, "totalBytes");
                if (completed is >= 0 && total is > 0)
                {
                    // Bound before dividing/multiplying so even extreme finite
                    // counters cannot overflow into a WPF-invalid NaN/Infinity.
                    percent = Math.Min(completed.Value, total.Value) / total.Value * 100;
                }
            }
            if (percent is not null) percent = Math.Clamp(percent.Value, 0, 100);
        }

        if (state == "downloading" &&
            ReadBridgeCount(message, "completedChunks") is long completedChunks &&
            ReadBridgeCount(message, "totalChunks") is long totalChunks &&
            totalChunks > 0 && completedChunks <= totalChunks)
        {
            // Progress is based on verified bytes; chunk sizes can differ.
            // This is an additional textual cue, not a readiness signal.
            var reused = ReadBridgeCount(message, "resumedChunks");
            var cacheDetail = reused is long resumed && resumed > 0 && resumed <= completedChunks
                ? LauncherLanguage.T($" ({resumed:N0} reused from cache)", $" (전에 받은 것 {resumed:N0}개)")
                : string.Empty;
            explanation = explanation + LauncherLanguage.T($" {completedChunks:N0} of {totalChunks:N0} chunks verified{cacheDetail}.", $" {totalChunks:N0}조각 중 {completedChunks:N0}조각 확인{cacheDetail}.");
        }

        // A verified chunk can be a few bytes or many MiB. Only describe the
        // split when the peer supplied a complete, consistent byte snapshot.
        // Newly received verified payload is not wire traffic (retries/headers).
        if (state is ("downloading" or "verifying") &&
            ReadBridgeCount(message, "completedBytes") is long complete && complete > 0 &&
            ReadBridgeCount(message, "totalBytes") is long totalBytes && complete <= totalBytes &&
            ReadBridgeCount(message, "resumedBytes") is long cached &&
            ReadBridgeCount(message, "transferredBytes") is long received &&
            cached <= complete && received == complete - cached)
        {
            explanation = explanation + LauncherLanguage.T($" {DisplayBytes(cached)} reused locally, {DisplayBytes(received)} newly received.", $" 전에 받은 것 {DisplayBytes(cached)}, 새로 받은 것 {DisplayBytes(received)}.");
        }

        var text = SafeStatusText(ReadString(message, "message")) ?? explanation ?? SafeStatusText(ReadString(message, "stage")) ?? LauncherLanguage.Of("Receiving project data…");
        return new ReceiveProgressPresentation(state, text, percent);
    }

    private static bool HasLowStagingSpace(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("stagingSpace", out var space) &&
        ReadString(space, "comparison") == "below_payload" &&
        ReadBridgeCount(space, "logicalFileBytes") is > 0 and var required &&
        ReadString(space, "availableBytes") is { Length: > 0 and <= 16 } availableText &&
        long.TryParse(availableText, NumberStyles.None, CultureInfo.InvariantCulture, out var available) &&
        available >= 0 && available < required;

    // Bridge status is display-only and may contain remote-origin text. Prevent
    // control-character spoofing and unbounded WPF text allocation.
    private static string? SafeStatusText(string? value)
    {
        if (value is null) return null;
        const int maximumLength = 240; // UTF-16 code units, without splitting a scalar.
        var clean = new StringBuilder(Math.Min(value.Length, maximumLength));
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty && clean.Length < maximumLength)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
            {
                remaining = remaining[1..];
                continue;
            }

            // Supplementary format controls were previously discarded along with
            // all surrogate pairs. Keep dropping those invisible controls.
            if (!Rune.IsControl(rune) &&
                (rune.IsBmp || Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format))
            {
                if (consumed > maximumLength - clean.Length) break;
                clean.Append(remaining[..consumed]);
            }
            remaining = remaining[consumed..];
        }

        var text = clean.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? ReadString(JsonElement message, string name)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String) return null;
        var value = property.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool ReadFileCount(JsonElement message, string name, out int count)
    {
        count = 0;
        return message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out count);
    }

    private static string DisplayBytes(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        decimal value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private static long? ReadBridgeCount(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var count) &&
        count is >= 0 and <= MaximumBridgeCounter ? count : null;

    private static double? ReadFiniteNumber(JsonElement message, string name)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty(name, out var property)) return null;
        double value;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value))
            return double.IsFinite(value) ? value : null;
        if (property.ValueKind == JsonValueKind.String && double.TryParse(property.GetString(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return double.IsFinite(value) ? value : null;
        return null;
    }
}
