using System.Security.Cryptography;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

public sealed record HostPackageFile(string Path, long Size, string Sha256);

public sealed class VerifiedHostPackage
{
    internal VerifiedHostPackage(string root, IReadOnlyList<HostPackageFile> files)
    {
        Root = root;
        Files = files;
    }

    public string Root { get; }
    public IReadOnlyList<HostPackageFile> Files { get; }
}

// The pin is generated before building the Launcher, not read from the
// externally mutable release-manifest. This verifies without changing any project.
public static class HostPackageInventory
{
    public const string PackageName = "com.eunsung.teamforge";
    public static async Task<VerifiedHostPackage> VerifyAsync(
        string packageRoot, string inventoryPath, string inventorySha256, int inventorySize,
        string expectedVersion, CancellationToken cancellationToken = default)
    {
        PathSafety.RequireSha256(inventorySha256, "Host inventory pin");
        if (inventorySize <= 0) throw new InvalidDataException("Host package is not pinned in this Launcher.");
        var root = PathSafety.NormalizeAbsolute(packageRoot, "Host package root");
        PathSafety.RequireNoReparsePointsOnExistingPath(root);
        if (!Directory.Exists(root)) throw new InvalidDataException("Host package is missing.");
        PathSafety.RequireRegularFile(inventoryPath, inventorySize);
        var bytes = new byte[inventorySize];
        await using (var input = new FileStream(inventoryPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (input.Length != inventorySize) throw new InvalidDataException("Host inventory length differs from the pin.");
            await input.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (input.ReadByte() != -1) throw new InvalidDataException("Host inventory grew while reading.");
        }
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), inventorySha256, StringComparison.Ordinal))
            throw new InvalidDataException("Host package inventory failed its compiled integrity pin.");

        using var inventory = JsonDocument.Parse(bytes);
        var element = inventory.RootElement;
        RequireKeys(element, "schemaVersion", "name", "version", "files");
        if (element.GetProperty("schemaVersion").GetInt32() != 1 ||
            element.GetProperty("name").GetString() != PackageName ||
            element.GetProperty("version").GetString() != expectedVersion)
            throw new InvalidDataException("Host package inventory has the wrong identity.");
        var files = new List<HostPackageFile>();
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var caseFolded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in element.GetProperty("files").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireKeys(record, "path", "size", "sha256");
            var relative = record.GetProperty("path").GetString() ?? throw new InvalidDataException("Missing package path.");
            RequirePortablePath(relative);
            var size = record.GetProperty("size").GetInt64();
            var sha = PathSafety.RequireSha256(record.GetProperty("sha256").GetString() ?? "", "Host package file hash");
            if (size < 0 || !expected.Add(relative) || !caseFolded.Add(relative))
                throw new InvalidDataException("Duplicate or invalid package file record.");
            var filePath = Resolve(root, relative);
            PathSafety.RequireRegularFile(filePath, size);
            if (new FileInfo(filePath).Length != size ||
                await PathSafety.Sha256FileAsync(filePath, cancellationToken).ConfigureAwait(false) != sha)
                throw new InvalidDataException("Host package file differs from its compiled inventory.");
            files.Add(new HostPackageFile(relative, size, sha));
        }
        if (!expected.Contains("package.json") || !expected.Contains("Runtime~/runtime-manifest.json"))
            throw new InvalidDataException("Host package metadata or Runtime is missing.");
        var pending = new Stack<string>();
        pending.Push(root);
        var actual = new HashSet<string>(StringComparer.Ordinal);
        var actualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                RequirePortablePath(relative);
                if (CloudFolder.IsLink(entry.FullName, entry.Attributes) || !actualNames.Add(relative))
                    throw new InvalidDataException("Host package contains a link or case-insensitive collision.");
                if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(entry.FullName);
                else if (entry is not FileInfo || !expected.Contains(relative) || !actual.Add(relative))
                    throw new InvalidDataException("Host package contains an unlisted file.");
            }
        }
        if (!actual.SetEquals(expected)) throw new InvalidDataException("Host package file set differs from the inventory.");
        return new VerifiedHostPackage(root, files.AsReadOnly());
    }

    internal static string Resolve(string root, string relative)
    {
        RequirePortablePath(relative);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        PathSafety.RequireContainedBy(full, root, "Host package file");
        return full;
    }

    private static void RequirePortablePath(string relative)
    {
        RuntimeTrustPins.RequireSafeManifestRelativePath(relative, "Host package file path");
        foreach (var part in relative.Split('/'))
        {
            if (part.Any(c => c < 32 || "\\:<>|?*\"".Contains(c)) || part.EndsWith('.') || part.EndsWith(' '))
                throw new InvalidDataException("Host package contains a Windows-unsafe path.");
            var stem = part.Split('.')[0];
            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
                || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9')
                throw new InvalidDataException("Host package contains a reserved Windows path.");
        }
    }

    private static void RequireKeys(JsonElement value, params string[] names)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => !found.Add(p.Name)) || !found.SetEquals(names))
            throw new InvalidDataException("Host package inventory contains unexpected or duplicate fields.");
    }
}
