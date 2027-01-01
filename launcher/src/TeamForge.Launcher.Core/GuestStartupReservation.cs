using System.Globalization;
using System.Text;

namespace TeamForge.Launcher.Core;

// Local, bounded process receipt. The pending frame alone never authorizes
// reclaim. An interrupted append is intentionally treated as unknown.
internal readonly record struct GuestStartupChild(int Pid, long CreationFileTime)
{
    internal string Suffix => FormattableString.Invariant($"{Pid}:{CreationFileTime}\n");
}

internal sealed record GuestStartupReservation(string ProjectUuid, string ActiveName,
    string ManifestHash, string DescriptorHash, uint MetadataVolume, ulong MetadataIndex,
    uint ActiveVolume, ulong ActiveIndex, uint StateVolume, ulong StateIndex)
{
    // Fixed schema has fewer than 400 ASCII bytes with max-width numbers.
    // Bound a read, not a project or a child process lifetime.
    internal const int MaximumBytes = 512;

    private string Prefix => FormattableString.Invariant(
        $"teamforge-unity-startup-v1\n{ProjectUuid}\n{ActiveName}\n{ManifestHash}\n{DescriptorHash}\n{MetadataVolume:x8}:{MetadataIndex:x16}\n{ActiveVolume:x8}:{ActiveIndex:x16}\n{StateVolume:x8}:{StateIndex:x16}\n");

    internal byte[] Pending(Guid operation) => Encoding.ASCII.GetBytes(Prefix + operation.ToString("N") + "\n");

    internal byte[] Completed(Guid operation, GuestStartupChild child) =>
        Encoding.ASCII.GetBytes(Prefix + operation.ToString("N") + "\n" + child.Suffix);

    internal GuestStartupChild? ReadCompleted(byte[] bytes)
    {
        if (bytes.Length > MaximumBytes) return null;
        var text = Encoding.ASCII.GetString(bytes);
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var fields = text[Prefix.Length..].Split('\n');
        if (fields.Length != 3 || fields[2].Length != 0 ||
            !Guid.TryParseExact(fields[0], "N", out var operation)) return null;
        var childFields = fields[1].Split(':');
        if (childFields.Length != 2 ||
            !int.TryParse(childFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !long.TryParse(childFields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long created) || created <= 0)
            return null;
        var child = new GuestStartupChild(pid, created);
        // Precisely one canonical completed record. No extra fields, duplicate
        // frames, partial append, alternate encodings or guessed ownership.
        return bytes.AsSpan().SequenceEqual(Completed(operation, child)) ? child : null;
    }
}
