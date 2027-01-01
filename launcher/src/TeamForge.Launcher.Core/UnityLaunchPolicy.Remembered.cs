using System.Diagnostics;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

public static partial class UnityLaunchPolicy
{
    // The saved path is never authority to launch. Ask the local Project Peer
    // to verify the owned store, approval and signed current marker before and
    // after Editor selection/path preparation, both of which can take time.
    public static async Task<ProcessStartInfo?> PrepareRememberedOpenAsync(
        string path, Func<string, string, CancellationToken, Task<JsonElement>> inspectLocalActive,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> chooseEditor,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> preparePath,
        CancellationToken cancellationToken)
    {
        var active = PathSafety.NormalizeAbsolute(path, "Last received project");
        var projects = Directory.GetParent(active)?.Parent?.Parent?.FullName ??
            throw new InvalidDataException("The saved path is not a managed project.");
        async Task<(VerifiedExistingProject Project, string Descriptor)> Inspect()
        {
            var value = await inspectLocalActive(projects, active, cancellationToken);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(active, ReadRequiredString(value, "activePath"), comparison) ||
                !value.TryGetProperty("activeRevision", out var revision) || !revision.TryGetInt64(out var number))
                throw new InvalidDataException("The remembered folder does not match the local verification.");
            var project = await ValidateExistingActiveAsync(projects, active, ReadRequiredString(value, "activeUnityVersion"),
                ReadRequiredString(value, "projectUuid"), number, ReadRequiredString(value, "activeManifestHash"), cancellationToken);
            if (IsOpenInUnity(active)) throw new IOException("The received project is already open in Unity.");
            return (project, PathSafety.RequireSha256(ReadRequiredString(value, "descriptorHash"), "Local Active descriptor"));
        }

        var first = await Inspect();
        var editor = await chooseEditor(first.Project.UnityVersion, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (editor is null) return null;
        var prepared = await preparePath(first.Project, cancellationToken);
        var last = await Inspect();
        cancellationToken.ThrowIfCancellationRequested();
        if (first.Descriptor != last.Descriptor)
            throw new InvalidDataException("The received project changed while choosing Unity.");
        return CreateExistingProjectOpenStartInfo(editor, last.Project, prepared);
    }
}
