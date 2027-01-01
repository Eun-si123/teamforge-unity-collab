using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

public static partial class UnityLaunchPolicy
{
    // The saved path is never authority to launch. Ask the local Project Peer
    // to verify the owned store, approval and signed current marker before and
    // after Editor selection/path preparation, both of which can take time.
    public static Task<ProcessStartInfo?> PrepareRememberedOpenAsync(
        string path, Func<string, string, CancellationToken, Task<JsonElement>> inspectLocalActive,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> chooseEditor,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> preparePath,
        CancellationToken cancellationToken) =>
        WithRememberedOpenAsync(path, inspectLocalActive, chooseEditor, preparePath, null,
            (_, _, info) => info, cancellationToken);

    // Deterministic final-boundary seam shared with the WPF native route:
    // the native lease must be the same
    // project-peer metadata/activation.lock, not a Launcher-only lock.
    // reserveAndStart must reserve the selected revision's durable startup
    // guard before Process.Start, and retain/reconcile it independently of
    // the short activation lease. No launch capability escapes this callback.
    // Source wiring does not establish native Windows lease/guard proof.
    internal static Task<Process?> CommitRememberedOpenAsync(
        string path, Func<string, string, CancellationToken, Task<JsonElement>> inspectLocalActive,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> chooseEditor,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> preparePath,
        Func<VerifiedExistingProject, IDisposable> acquireActivation,
        Func<VerifiedExistingProject, string, ProcessStartInfo, Process> reserveAndStart,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acquireActivation);
        ArgumentNullException.ThrowIfNull(reserveAndStart);
        return WithRememberedOpenAsync(path, inspectLocalActive, chooseEditor, preparePath, acquireActivation,
            reserveAndStart, cancellationToken);
    }

    // The production WPF route supplies the native Guest activation lease.
    // Test-only delegates exercise the UI without pretending to run Unity.
    [SupportedOSPlatform("windows")]
    internal static Task<GuestLaunchCommit?> CommitRememberedWindowsAsync(
        string path, string verifiedStateRoot, Func<string, string, string, bool, CancellationToken, Task<JsonElement>> inspectLocalActive,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> chooseEditor,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> preparePath,
        Func<VerifiedExistingProject, string, IGuestLaunchLease> acquire,
        Func<ProcessStartInfo, Process?> start, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        IGuestLaunchLease? lease = null;
        bool preflight = true;
        return WithRememberedOpenAsync(path,
            (root, active, token) =>
            {
                bool prepare = preflight;
                preflight = false;
                return inspectLocalActive(root, verifiedStateRoot, active, prepare, token);
            }, chooseEditor, preparePath,
            selected => lease = acquire(selected, verifiedStateRoot),
            (selected, descriptor, info) => lease!.ReserveAndStart(selected, descriptor, info, start),
            cancellationToken);
    }

    // An explicit retained offline selection has its own signed identity.
    // It need not equal current, but must never change to a different copy.
    internal static async Task<(string Descriptor, bool IsCurrent)> InspectSelectedRevisionAsync(VerifiedExistingProject selected,
        Func<CancellationToken, Task<JsonElement>> inspect, CancellationToken cancellationToken)
    {
        var value = await inspect(cancellationToken);
        var (actual, descriptor) = await ReadLocalIdentityAsync(selected.ProjectsRoot, selected.ActivePath,
            value, cancellationToken);
        if (actual.ProjectUuid != selected.ProjectUuid || actual.BaselineRevision != selected.BaselineRevision ||
            actual.ManifestSha256 != selected.ManifestSha256 || actual.UnityVersion != selected.UnityVersion)
            throw new InvalidDataException("The selected verified Unity revision changed.");
        if (!value.TryGetProperty("isCurrent", out var current) ||
            current.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("The selected Unity revision classification is missing.");
        return (descriptor, current.GetBoolean());
    }

    [SupportedOSPlatform("windows")]
    internal static Task<(GuestLaunchCommit Commit, bool IsCurrent)> CommitExistingWindowsAsync(VerifiedExistingProject selected,
        string stateRoot, string expectedDescriptor, VerifiedUnityEditor editor, PreparedUnityLaunchPath prepared,
        Func<CancellationToken, Task<JsonElement>> inspect, Func<VerifiedExistingProject, string, IGuestLaunchLease> acquire,
        Func<ProcessStartInfo, Process?> start, CancellationToken cancellationToken) =>
        CommitPreparedWindowsAsync(selected, stateRoot, expectedDescriptor, editor, prepared, null, null,
            inspect, acquire, start, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal static async Task<GuestLaunchCommit> CommitOnlineWindowsAsync(VerifiedActiveProject project,
        VerifiedUnityEditor editor, PreparedUnityLaunchPath prepared, string? authenticationToken,
        Func<CancellationToken, Task<JsonElement>> inspect, Func<VerifiedExistingProject, string, IGuestLaunchLease> acquire,
        Func<ProcessStartInfo, Process?> start, CancellationToken cancellationToken) =>
        (await CommitPreparedWindowsAsync(new VerifiedExistingProject(project.ProjectsRoot, project.ActivePath,
            project.UnityVersion, project.ProjectUuid, project.BaselineRevision, project.ManifestSha256),
            project.LauncherStateRoot, project.DescriptorSha256, editor, prepared, project, authenticationToken,
            inspect, acquire, start, cancellationToken)).Commit;

    [SupportedOSPlatform("windows")]
    private static async Task<(GuestLaunchCommit Commit, bool IsCurrent)> CommitPreparedWindowsAsync(VerifiedExistingProject selected,
        string stateRoot, string expectedDescriptor, VerifiedUnityEditor editor, PreparedUnityLaunchPath prepared,
        VerifiedActiveProject? online, string? authenticationToken, Func<CancellationToken, Task<JsonElement>> inspect,
        Func<VerifiedExistingProject, string, IGuestLaunchLease> acquire, Func<ProcessStartInfo, Process?> start,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = acquire(selected, stateRoot);
        // Preserve the stable superseded-online error when B committed first.
        if (online is not null) await RequireCurrentOnlineProjectAsync(online, cancellationToken);
        var (descriptor, isCurrent) = await InspectSelectedRevisionAsync(selected, inspect, cancellationToken);
        if (descriptor != expectedDescriptor || (online is not null && !isCurrent))
            throw new InvalidDataException("The selected signed Unity revision changed.");
        cancellationToken.ThrowIfCancellationRequested();
        if (online is not null)
        {
            PathSafety.RequireRegularFile(online.HandoffPath, MaximumHandoffBytes);
            if (await PathSafety.Sha256FileAsync(online.HandoffPath, cancellationToken) != online.HandoffSha256)
                throw new InvalidDataException("The refreshed Unity handoff changed before launch.");
        }
        var info = online is null ? CreateExistingProjectOpenStartInfo(editor, selected, prepared) :
            CreateUnityOpenStartInfo(editor, online, authenticationToken, prepared);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (lease.ReserveAndStart(selected, descriptor, info, start), isCurrent);
        }
        finally { info.Environment.Remove(GuestAuthenticationEnvironmentVariable); }
    }

    // Mirrors the managed-project receiver's optional donor-cache exclusion.
    // The path is derived only from a previously validated canonical revision.
    internal static string StartupRevisionName(VerifiedExistingProject project) =>
        FormattableString.Invariant($"{project.BaselineRevision}-{PathSafety.RequireSha256(project.ManifestSha256, "Startup manifest")[..12]}");

    internal static string StartupReservationPath(VerifiedExistingProject project) =>
        Path.Combine(project.ProjectsRoot, project.ProjectUuid, "metadata",
            "startup-" + StartupRevisionName(project) + ".lock");

    private static async Task<T?> WithRememberedOpenAsync<T>(
        string path, Func<string, string, CancellationToken, Task<JsonElement>> inspectLocalActive,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> chooseEditor,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> preparePath,
        Func<VerifiedExistingProject, IDisposable>? acquireActivation,
        Func<VerifiedExistingProject, string, ProcessStartInfo, T> commit,
        CancellationToken cancellationToken) where T : class
    {
        var active = PathSafety.NormalizeAbsolute(path, "Last received project");
        var projects = Directory.GetParent(active)?.Parent?.Parent?.FullName ??
            throw new InvalidDataException("The saved path is not a managed project.");
        async Task<(VerifiedExistingProject Project, string Descriptor)> Inspect() =>
            await ReadLocalIdentityAsync(projects, active, await inspectLocalActive(projects, active, cancellationToken), cancellationToken);

        var first = await Inspect();
        var editor = await chooseEditor(first.Project.UnityVersion, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (editor is null) return null;
        var prepared = await preparePath(first.Project, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var activation = acquireActivation?.Invoke(first.Project);
        if (acquireActivation is not null && activation is null)
            throw new InvalidOperationException("The activation lease was not acquired.");
        var last = await Inspect();
        cancellationToken.ThrowIfCancellationRequested();
        if (first.Descriptor != last.Descriptor)
            throw new InvalidDataException("The received project changed while choosing Unity.");
        var info = CreateExistingProjectOpenStartInfo(editor, last.Project, prepared);
        cancellationToken.ThrowIfCancellationRequested();
        return commit(last.Project, last.Descriptor, info);
    }

    private static async Task<(VerifiedExistingProject Project, string Descriptor)> ReadLocalIdentityAsync(
        string projects, string active, JsonElement value, CancellationToken cancellationToken)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(active, ReadRequiredString(value, "activePath"), comparison) ||
            !value.TryGetProperty("activeRevision", out var revision) || !revision.TryGetInt64(out var number))
            throw new InvalidDataException("The selected folder does not match the local verification.");
        var project = await ValidateExistingActiveAsync(projects, active, ReadRequiredString(value, "activeUnityVersion"),
            ReadRequiredString(value, "projectUuid"), number, ReadRequiredString(value, "activeManifestHash"), cancellationToken);
        if (IsOpenInUnity(active)) throw new IOException("The received project is already open in Unity.");
        return (project, PathSafety.RequireSha256(ReadRequiredString(value, "descriptorHash"), "Local revision descriptor"));
    }

}
