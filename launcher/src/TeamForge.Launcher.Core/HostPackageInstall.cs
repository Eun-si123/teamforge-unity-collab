using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

public sealed record HostPackagePin(string InventoryPath, string Sha256, int Size, string ProductVersion);
public sealed record HostInstallResult(bool AlreadyInstalled, string PackagePath, string? Warning);

public sealed class HostInstallPlan
{
    internal HostInstallPlan(VerifiedHostPackage package, HostPackagePin pin, string project, string unityVersion,
        string destination, string versionHash, string manifestHash, string? lockHash, bool alreadyInstalled)
    {
        Package = package;
        Pin = pin;
        Project = project;
        UnityVersion = unityVersion;
        Destination = destination;
        VersionHash = versionHash;
        ManifestHash = manifestHash;
        LockHash = lockHash;
        AlreadyInstalled = alreadyInstalled;
    }
    internal VerifiedHostPackage Package { get; }
    internal HostPackagePin Pin { get; }
    internal string VersionHash { get; }
    internal string ManifestHash { get; }
    internal string? LockHash { get; }
    public string Project { get; }
    public string UnityVersion { get; }
    public string Destination { get; }
    public bool AlreadyInstalled { get; }
    public long PackageBytes => Package.Files.Sum(file => file.Size);
}

// No modification is performed until a caller explicitly approves the prepared
// project. The existing dependency manifests are never rewritten.
public static class HostPackageInstall
{
    private const string PackageName = HostPackageInventory.PackageName;

    public static async Task<HostInstallPlan> PrepareAsync(string packageRoot, HostPackagePin pin, string selectedProject,
        CancellationToken cancellationToken = default)
    {
        var package = await Verify(packageRoot, pin, cancellationToken).ConfigureAwait(false);
        var project = PathSafety.NormalizeAbsolute(selectedProject, "Host project");
        if (string.Equals(project, package.Root, StringComparison.OrdinalIgnoreCase) ||
            PathSafety.IsContainedBy(project, package.Root) || PathSafety.IsContainedBy(package.Root, project))
            throw new InvalidDataException("Choose a Unity project separate from the release package.");
        var packageLine = await ReadPinnedUnityLine(package, cancellationToken).ConfigureAwait(false);
        var snapshot = await ReadProject(project, packageLine, cancellationToken).ConfigureAwait(false);
        var destination = Path.Combine(project, "Packages", PackageName);
        var exists = EntryExists(destination);
        if (snapshot.HasOtherEmbedded)
            throw new InvalidDataException("Another embedded TeamForge package already exists.");
        if (exists)
        {
            // Same version is insufficient: do not replace a custom or edited package.
            await Verify(destination, pin, cancellationToken).ConfigureAwait(false);
        }
        else if (snapshot.HasReference)
            throw new InvalidDataException("The project already references TeamForge. Review that dependency before installation.");
        return new HostInstallPlan(package, pin, project, snapshot.UnityVersion, destination,
            snapshot.VersionHash, snapshot.ManifestHash, snapshot.LockHash, exists);
    }

    // Explicit post-install open: a fresh review after the Editor probe proves the
    // project still contains the exact package and has not been opened or replaced.
    public static async Task<ProcessStartInfo> CreateInstalledProjectOpenStartInfoAsync(
        string packageRoot, HostPackagePin pin, string selectedProject, VerifiedUnityEditor editor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var plan = await PrepareAsync(packageRoot, pin, selectedProject, cancellationToken).ConfigureAwait(false);
        if (!plan.AlreadyInstalled || !string.Equals(plan.UnityVersion, editor.Version, StringComparison.Ordinal))
            throw new InvalidDataException("The installed package or exact Unity version changed. Review the project again.");
        cancellationToken.ThrowIfCancellationRequested();
        if (UnityLaunchPolicy.IsOpenInUnity(plan.Project))
            throw new InvalidDataException("Close Unity for this project before installing TeamForge.");
        var executable = PathSafety.NormalizeAbsolute(editor.ExecutablePath, "Unity Editor");
        PathSafety.RequireRegularFile(executable, 4L * 1024 * 1024 * 1024);
        var info = new ProcessStartInfo
        {
            FileName = executable, WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false,
        };
        info.ArgumentList.Add("-projectPath");
        info.ArgumentList.Add(plan.Project);
        EnvironmentPolicy.Scrub(info.Environment);
        return info;
    }

    public static async Task<HostInstallResult> InstallAsync(HostInstallPlan plan, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var package = await Verify(plan.Package.Root, plan.Pin, cancellationToken).ConfigureAwait(false);
        var line = await ReadPinnedUnityLine(package, cancellationToken).ConfigureAwait(false);
        await Recheck(plan, line, cancellationToken).ConfigureAwait(false);
        if (plan.AlreadyInstalled)
        {
            await Verify(plan.Destination, plan.Pin, cancellationToken).ConfigureAwait(false);
            return new HostInstallResult(true, plan.Destination, null);
        }

        // Staging stays outside Packages, on the selected project's volume.
        var stage = Path.Combine(plan.Project, ".teamforge-host-install-" + Guid.NewGuid().ToString("N"));
        if (EntryExists(stage)) throw new IOException("A staging folder already exists.");
        Directory.CreateDirectory(stage);
        var stagedPackage = Path.Combine(stage, PackageName);
        var committed = false;
        Exception? failure = null;
        string? warning = null;
        try
        {
            Directory.CreateDirectory(stagedPackage);
            long copied = 0;
            foreach (var record in package.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = HostPackageInventory.Resolve(package.Root, record.Path);
                var target = HostPackageInventory.Resolve(stagedPackage, record.Path);
                PathSafety.RequireRegularFile(source, record.Size);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                PathSafety.RequireNoReparsePointsOnExistingPath(Path.GetDirectoryName(target)!);
                await using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (from.Length != record.Size) throw new InvalidDataException("The package changed while staging.");
                await from.CopyToAsync(to, cancellationToken).ConfigureAwait(false);
                if (to.Length != record.Size) throw new InvalidDataException("The staged package size differs.");
                copied = checked(copied + record.Size);
                progress?.Report(copied);
            }
            await Verify(stagedPackage, plan.Pin, cancellationToken).ConfigureAwait(false);
            await Recheck(plan, line, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Windows directory move refuses an occupied destination; never use
            // overwrite/replace or restore prior manifests on another writer's behalf.
            Directory.Move(stagedPackage, plan.Destination);
            committed = true;
            // From this point cancellation cannot turn a committed result into a canceled one.
            try
            {
                await Verify(plan.Destination, plan.Pin, CancellationToken.None).ConfigureAwait(false);
                var after = await ReadProject(plan.Project, line, CancellationToken.None).ConfigureAwait(false);
                if (!SameSnapshot(plan, after) || after.HasOtherEmbedded)
                    warning = "Package committed, but project metadata changed during installation. Review the project before opening Unity.";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
            {
                warning = "Package committed, but final verification could not complete. Review the project before opening Unity.";
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            // This invocation owns only its randomly named staging folder. If
            // cleanup cannot be safely completed, leave it rather than deleting other paths.
            try
            {
                PathSafety.RequireNoReparsePointsOnExistingPath(stage);
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (committed) warning = (warning is null ? "" : warning + " ") + "Temporary installation files could not be removed.";
                else throw new IOException("Installation did not commit. Temporary installation files could not be removed.", failure ?? exception);
            }
        }
        return new HostInstallResult(false, plan.Destination, warning);
    }

    private static Task<VerifiedHostPackage> Verify(string root, HostPackagePin pin, CancellationToken token) =>
        HostPackageInventory.VerifyAsync(root, pin.InventoryPath, pin.Sha256, pin.Size, pin.ProductVersion, token);

    private static async Task<string> ReadPinnedUnityLine(VerifiedHostPackage package, CancellationToken token)
    {
        var record = package.Files.Single(file => file.Path == "package.json");
        var path = HostPackageInventory.Resolve(package.Root, record.Path);
        PathSafety.RequireRegularFile(path, record.Size);
        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        if (bytes.LongLength != record.Size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != record.Sha256)
            throw new InvalidDataException("The package metadata changed after verification.");
        using var document = JsonDocument.Parse(bytes);
        var line = ReadUniqueProperty(document.RootElement, "unity")?.GetString()
            ?? throw new InvalidDataException("The package does not declare a Unity line.");
        var parts = line.Split('.');
        if (parts.Length != 2 || parts.Any(part => part.Length == 0 || part.Any(c => !char.IsAsciiDigit(c))))
            throw new InvalidDataException("The package Unity line is invalid.");
        return line;
    }

    private sealed record ProjectSnapshot(string UnityVersion, string VersionHash, string ManifestHash, string? LockHash, bool HasReference, bool HasOtherEmbedded);

    private static async Task<ProjectSnapshot> ReadProject(string project, string line, CancellationToken token)
    {
        PathSafety.RequireNoReparsePointsOnExistingPath(project);
        UnityLaunchPolicy.RequireUnityProjectShape(project);
        PathSafety.RequireNoReparsePointsOnExistingPath(Path.Combine(project, "Temp", "UnityLockfile"));
        if (UnityLaunchPolicy.IsOpenInUnity(project))
            throw new InvalidDataException("Close Unity for this project before installing TeamForge.");
        var versionFile = Path.Combine(project, "ProjectSettings", "ProjectVersion.txt");
        PathSafety.RequireRegularFile(versionFile, UnityLaunchPolicy.MaximumProjectVersionBytes);
        var versionBytes = await File.ReadAllBytesAsync(versionFile, token).ConfigureAwait(false);
        // StreamReader handles the UTF-8 BOM in the same way as File.ReadAllText.
        using var versionReader = new StreamReader(new MemoryStream(versionBytes), detectEncodingFromByteOrderMarks: true);
        var version = UnityLaunchPolicy.ParseUnityVersion(await versionReader.ReadToEndAsync(token).ConfigureAwait(false));
        if (!version.StartsWith(line + ".", StringComparison.Ordinal))
            throw new InvalidDataException("The selected project Unity version differs from the packaged Unity line.");
        var manifest = await ReadDependencyFile(Path.Combine(project, "Packages", "manifest.json"), token).ConfigureAwait(false);
        var lockPath = Path.Combine(project, "Packages", "packages-lock.json");
        (string Sha, bool HasReference)? locked = EntryExists(lockPath)
            ? await ReadDependencyFile(lockPath, token).ConfigureAwait(false) : null;
        return new ProjectSnapshot(version, Convert.ToHexStringLower(SHA256.HashData(versionBytes)), manifest.Sha,
            locked?.Sha, manifest.HasReference || locked?.HasReference == true,
            await HasOtherEmbeddedPackage(project, token).ConfigureAwait(false));
    }

    private static async Task<bool> HasOtherEmbeddedPackage(string project, CancellationToken token)
    {
        foreach (var entry in new DirectoryInfo(Path.Combine(project, "Packages")).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(entry.Name, PackageName, StringComparison.Ordinal)) continue;
            if (string.Equals(entry.Name, PackageName, StringComparison.OrdinalIgnoreCase)) return true;
            if ((entry.Attributes & FileAttributes.Directory) == 0) continue;
            if (CloudFolder.IsLink(entry.FullName, entry.Attributes))
                throw new InvalidDataException("An existing embedded package is redirected. Review it before installing TeamForge.");
            var metadata = Path.Combine(entry.FullName, "package.json");
            if (!EntryExists(metadata)) continue;
            PathSafety.RequireRegularFile(metadata, long.MaxValue);
            await using var stream = File.OpenRead(metadata);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (string.Equals(ReadUniqueProperty(document.RootElement, "name")?.GetString(), PackageName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<(string Sha, bool HasReference)> ReadDependencyFile(string path, CancellationToken token)
    {
        PathSafety.RequireRegularFile(path, long.MaxValue);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        var dependencies = ReadUniqueProperty(document.RootElement, "dependencies")
            ?? throw new InvalidDataException("The project dependency file has no dependencies object.");
        var reference = ReadUniqueProperty(dependencies, PackageName) is not null;
        stream.Position = 0;
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        return (sha, reference);
    }

    private static JsonElement? ReadUniqueProperty(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a dependency metadata object.");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        JsonElement? result = null;
        foreach (var property in value.EnumerateObject())
        {
            if (!keys.Add(property.Name)) throw new InvalidDataException("Ambiguous duplicate metadata key.");
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) result = property.Value;
        }
        return result;
    }

    private static bool SameSnapshot(HostInstallPlan plan, ProjectSnapshot snapshot) =>
        plan.VersionHash == snapshot.VersionHash && plan.ManifestHash == snapshot.ManifestHash && plan.LockHash == snapshot.LockHash;

    private static async Task Recheck(HostInstallPlan plan, string line, CancellationToken token)
    {
        var snapshot = await ReadProject(plan.Project, line, token).ConfigureAwait(false);
        if (!SameSnapshot(plan, snapshot) || snapshot.HasOtherEmbedded || EntryExists(plan.Destination) != plan.AlreadyInstalled ||
            !plan.AlreadyInstalled && snapshot.HasReference)
            throw new InvalidDataException("The project changed since review. Review the installation again.");
    }

    private static bool EntryExists(string path)
    {
        PathSafety.RequireNoReparsePointsOnExistingPath(path);
        try
        {
            var attributes = File.GetAttributes(path);
            if (CloudFolder.IsLink(path, attributes)) throw new InvalidDataException("A symbolic link or reparse point is not allowed.");
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}
