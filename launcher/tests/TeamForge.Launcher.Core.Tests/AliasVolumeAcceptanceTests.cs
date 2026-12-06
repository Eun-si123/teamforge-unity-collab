using TeamForge.Launcher.Core;

/// <summary>
/// Issue #723 acceptance on real volumes. The execution-alias decision must be
/// made against the volume of the selected alias root, not the volume of the
/// verified Active path, so a mixed-volume launch is accepted only when both
/// sides can actually host the junction.
///
/// These cases create real junctions and need real NTFS/ReFS volumes, so they
/// are registered only where they can run. The runner never reports a case as
/// passed on a host that could not exercise it.
/// </summary>
internal static class AliasVolumeAcceptanceTests
{
    private const string ProjectUuid = "123e4567-e89b-42d3-a456-426614174000";
    private const string UnityVersion = "6000.0.65f1";
    private const uint MountPointReparseTag = 0xA0000003;
    private const string SentinelContents = "public unchanged Active project contents";
    private static readonly string ManifestSha256 = new('a', 64);

    /// <summary>
    /// Cases this host can actually execute. The unavailable-volume case needs a
    /// free drive letter; the mixed-volume case needs a second local fixed volume
    /// that both sides can write to.
    /// </summary>
    public static IReadOnlyList<(string Name, Func<Task> Run)> Cases()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<(string, Func<Task>)>();
        var cases = new List<(string, Func<Task>)>();
        if (FreeDriveLetter() is not null)
            cases.Add(("WP5.1 #723 unavailable alias-root volume refuses before creating an alias", UnavailableAliasRootVolumeAsync));
        if (MixedVolumePairs().Count != 0)
            cases.Add(("WP5.1 #723 mixed-volume alias root creates the junction on the selected volume", MixedVolumeAliasRootAsync));
        return cases;
    }

    /// <summary>Bounded, path-free note for the run log.</summary>
    public static string AvailabilityNote()
    {
        if (!OperatingSystem.IsWindows()) return "NOTE #723 volume acceptance: Windows required";
        var volumes = string.Join(",", JunctionVolumes().Select(volume => volume[..2]));
        var free = FreeDriveLetter() is { } letter ? $"{letter}:" : "none";
        return $"NOTE #723 volume acceptance: junction-capable volumes [{volumes}], free drive letter [{free}]";
    }

    /// <summary>
    /// Reopens a risky Active project from one volume through an alias root on
    /// another volume, in both directions, and proves the junction, the cache
    /// root and the short Unity-visible path all belong to the selected root.
    /// </summary>
    private static async Task MixedVolumeAliasRootAsync()
    {
        var pairs = MixedVolumePairs();
        Require(pairs.Count != 0, "Mixed-volume acceptance needs two local fixed NTFS/ReFS volumes.");
        var exercised = 0;
        foreach (var (activeVolume, aliasVolume) in pairs)
        {
            var activeBase = WritableBaseDirectory(activeVolume);
            var aliasBase = WritableBaseDirectory(aliasVolume);
            if (activeBase is null || aliasBase is null) continue;
            var activeRoot = CreatePaddedDirectory(activeBase, 120);
            var aliasRoot = Path.Combine(aliasBase, "a" + ShortId());
            PreparedUnityLaunchPath? prepared = null;
            try
            {
                var active = CreateActiveProject(activeRoot);
                var project = new VerifiedExistingProject(activeRoot, active, UnityVersion, ProjectUuid, 3, ManifestSha256);
                Require(PathBudgetAnalyzer.AssessActivePath(active).HighRisk,
                    "The mixed-volume fixture must require an execution alias.");

                prepared = await UnityPathStrategy.PrepareAsync(project, aliasRoot);

                Require(prepared.Strategy == PathStrategy.ExecutionAlias,
                    "A risky project on a junction-capable volume did not use the execution alias.");
                Require(prepared.Alias is not null, "The execution alias was not prepared.");
                Require(SamePath(prepared.CanonicalActivePath, active), "The canonical Active path changed.");
                Require(SamePath(prepared.Alias!.AliasRoot, aliasRoot),
                    "The alias was created outside the selected alias root.");
                Require(PathSafety.IsContainedBy(prepared.UnityVisiblePath, aliasRoot),
                    "The Unity-visible path is not inside the selected alias root.");
                Require(SamePath(prepared.CacheRoot, Path.Combine(aliasRoot, "cache")),
                    "The Unity cache root is not on the selected alias root volume.");
                Require(!PathBudgetAnalyzer.AssessActivePath(prepared.UnityVisiblePath).HighRisk,
                    "The Unity-visible alias path still exceeds the path budget.");
                Require(WindowsJunction.TryInspect(prepared.UnityVisiblePath, out var tag, out var resolved) &&
                    tag == MountPointReparseTag && SamePath(resolved, active),
                    "The cross-volume junction does not resolve to the verified Active project.");
                prepared.VerifyImmediatelyBeforeLaunch();
                Require(File.Exists(Path.Combine(active, "Packages", "manifest.json")) &&
                    File.ReadAllText(Path.Combine(active, "sentinel.txt")) == SentinelContents,
                    "Preparing a cross-volume alias changed the Active project.");
                exercised++;
            }
            finally
            {
                await CleanupAsync(prepared, aliasRoot, aliasBase, activeBase);
            }
        }
        Require(exercised != 0, "No mixed-volume direction could create a writable alias root.");
    }

    /// <summary>
    /// A risky project whose selected alias root sits on a volume that cannot
    /// host a junction is refused as an alias-drive problem, without touching the
    /// Active project. The same project with an available alias root still gets
    /// an alias, so the refusal is decided by the alias root volume itself.
    /// </summary>
    private static async Task UnavailableAliasRootVolumeAsync()
    {
        var letter = FreeDriveLetter() ?? throw new InvalidOperationException("A free drive letter is required.");
        var activeVolume = Path.GetPathRoot(Path.GetTempPath())
            ?? throw new InvalidDataException("The temporary volume has no root.");
        var activeBase = WritableBaseDirectory(activeVolume)
            ?? throw new InvalidDataException("The temporary volume is not writable.");
        var activeRoot = CreatePaddedDirectory(activeBase, 120);
        var unavailableRoot = letter + @":\tf-723-" + ShortId();
        var availableBase = WritableBaseDirectory(activeVolume)
            ?? throw new InvalidDataException("The temporary volume is not writable.");
        var availableRoot = Path.Combine(availableBase, "a" + ShortId());
        PreparedUnityLaunchPath? prepared = null;
        try
        {
            var active = CreateActiveProject(activeRoot);
            var project = new VerifiedExistingProject(activeRoot, active, UnityVersion, ProjectUuid, 3, ManifestSha256);
            Require(PathBudgetAnalyzer.AssessActivePath(active).HighRisk,
                "The unavailable-volume fixture must require an execution alias.");

            var refusal = await CaptureAsync(() => UnityPathStrategy.PrepareAsync(project, unavailableRoot));
            Require(refusal is ExecutionAliasUnavailableException,
                $"An unavailable alias-root volume was not refused as an alias-drive problem: {refusal?.GetType().Name ?? "no error"}");
            var message = refusal!.Message;
            Require(message.StartsWith("The execution alias drive does not support", StringComparison.Ordinal),
                "The refusal did not name the alias-root volume as unsupported.");
            Require(!message.Contains("verified Active project drive", StringComparison.Ordinal),
                "An available Active volume was reported as unsupported.");
            Require(message.Contains("Choose a shorter Projects folder", StringComparison.Ordinal),
                "The alias-volume refusal did not explain how to avoid needing an alias.");
            Require(File.ReadAllText(Path.Combine(active, "sentinel.txt")) == SentinelContents,
                "A refused alias-root volume changed the Active project.");

            prepared = await UnityPathStrategy.PrepareAsync(project, availableRoot);
            Require(prepared.Strategy == PathStrategy.ExecutionAlias,
                "The control alias root on a supported volume did not produce an alias.");
            Require(SamePath(prepared.Alias!.AliasRoot, availableRoot),
                "The control alias was not created under the selected root.");
        }
        finally
        {
            await CleanupAsync(prepared, availableRoot, aliasBase: availableBase, activeBaseRoot: activeBase);
        }
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    /// <summary>
    /// Volume pairs to exercise: the temporary volume against another
    /// junction-capable volume, and the reverse. Only fixed local NTFS/ReFS
    /// volumes can host a TeamForge execution alias.
    /// </summary>
    private static IReadOnlyList<(string ActiveVolume, string AliasVolume)> MixedVolumePairs()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<(string, string)>();
        var volumes = JunctionVolumes();
        if (volumes.Count < 2) return Array.Empty<(string, string)>();
        var temporary = Path.GetPathRoot(Path.GetTempPath()) ?? string.Empty;
        var first = volumes.FirstOrDefault(volume => SamePath(volume, temporary)) ?? volumes[0];
        var second = volumes.First(volume => !SamePath(volume, first));
        return new[] { (first, second), (second, first) };
    }

    private static IReadOnlyList<string> JunctionVolumes()
    {
        var volumes = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(drive.DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase)) continue;
                volumes.Add(drive.RootDirectory.FullName);
            }
            catch (IOException)
            {
                // A volume that cannot report its format cannot host a verified alias.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return volumes;
    }

    private static char? FreeDriveLetter()
    {
        var used = DriveInfo.GetDrives()
            .Select(drive => char.ToUpperInvariant(drive.Name[0]))
            .ToHashSet();
        foreach (var letter in "ZYXWVUTSRQPONMLKJIHGFED")
        {
            if (!used.Contains(letter)) return letter;
        }
        return null;
    }

    /// <summary>
    /// A throwaway directory on the given volume, or null when the volume root is
    /// not writable by this user. The temporary volume keeps its normal base so
    /// the test does not depend on permissions at a drive root.
    /// </summary>
    private static string? WritableBaseDirectory(string volumeRoot)
    {
        var temporaryRoot = Path.GetPathRoot(Path.GetTempPath()) ?? string.Empty;
        var baseDirectory = SamePath(volumeRoot, temporaryRoot)
            ? Path.Combine(Path.GetTempPath(), "t723-" + ShortId())
            : Path.Combine(volumeRoot, "t723-" + ShortId());
        try
        {
            Directory.CreateDirectory(baseDirectory);
            return baseDirectory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ShortId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>Creates a real directory whose full path reaches the requested length.</summary>
    private static string CreatePaddedDirectory(string baseDirectory, int targetLength)
    {
        var path = Path.TrimEndingDirectorySeparator(baseDirectory);
        while (path.Length < targetLength)
        {
            var remaining = targetLength - path.Length - 1;
            if (remaining <= 0) break;
            path = Path.Combine(path, new string('p', Math.Min(remaining, 40)));
        }
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateActiveProject(string paddedRoot)
    {
        var active = Path.Combine(paddedRoot, ProjectUuid, "active", "3-aaaaaaaaaaaa");
        Directory.CreateDirectory(Path.Combine(active, "Packages"));
        File.WriteAllText(Path.Combine(active, "Packages", "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(active, "sentinel.txt"), SentinelContents);
        return active;
    }

    private static async Task CleanupAsync(PreparedUnityLaunchPath? prepared, string aliasRoot, string? aliasBase,
        string? activeBaseRoot)
    {
        if (prepared?.Alias is not null)
        {
            await ExecutionAliasManager.RemoveIfOwnedAsync(prepared.Alias);
        }
        DeleteTree(Path.Combine(aliasRoot, "cache"));
        var marker = Path.Combine(aliasRoot, ".teamforge-path-root.json");
        if (File.Exists(marker)) File.Delete(marker);
        try
        {
            if (Directory.Exists(aliasRoot)) Directory.Delete(aliasRoot);
        }
        catch (IOException)
        {
            // Windows can keep a just-removed junction directory entry pending briefly.
            // Product ownership/removal was asserted before this test-only cleanup.
        }
        if (aliasBase is not null) DeleteTree(aliasBase);
        if (activeBaseRoot is not null) DeleteTree(activeBaseRoot);
    }

    private static void DeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
