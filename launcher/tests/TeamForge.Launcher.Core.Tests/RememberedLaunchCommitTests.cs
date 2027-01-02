using System.Diagnostics;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class RememberedLaunchCommitTests
{
    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // Deterministic ordering oracle for the candidate Core boundary. The
    // actual native OS lease, child lifecycle and signed bridge are separate
    // tests. No Unity executable or real project is started or modified.
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("tf").FullName;
        const string version = "6000.3.21f1";
        var uuid = Guid.NewGuid().ToString();
        var manifestA = new string('a', 64);
        var manifestB = new string('b', 64);
        var descriptorA = new string('c', 64);
        var descriptorB = new string('d', 64);
        var project = Path.Combine(root, uuid);
        var activeA = Path.Combine(project, "active", "1-" + manifestA[..12]);
        var activeB = Path.Combine(project, "active", "2-" + manifestB[..12]);
        var current = activeA;
        var descriptor = descriptorA;
        bool held = false;
        int starts = 0;
        bool choose = true;
        bool acquire = true;
        bool switchBeforeLock = false;
        bool changeDescriptor = false;
        bool failAfterReservation = false;
        bool aFirstReceiverBlocked = false;
        PreparedUnityLaunchPath? prepared = null;
        var createdAliases = new List<PreparedExecutionAlias>();
        bool TryActivateB()
        {
            if (held) return false;
            current = activeB;
            descriptor = descriptorB;
            return true;
        }
        bool shouldCancel = false;
        using var cancellation = new CancellationTokenSource();
        var marker = Path.Combine(project, "metadata", "startup-" + Path.GetFileName(activeA) + ".lock");
        try
        {
            foreach (var path in new[] { activeA, activeB })
            {
                foreach (var directory in new[] { "Assets", "Packages", "ProjectSettings" })
                    Directory.CreateDirectory(Path.Combine(path, directory));
                File.WriteAllText(Path.Combine(path, "Packages", "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: " + version);
            }
            Directory.CreateDirectory(Path.Combine(project, "metadata"));
            var scene = Path.Combine(activeA, "Assets", "Scene.unity");
            var meta = scene + ".meta";
            File.WriteAllText(scene, "local scene");
            File.WriteAllText(meta, "local GUID");

            // The signed bridge is validated separately by the A/B fixture.
            // Its classification controls the preference only after the same
            // exact selected identity passes validation; no inferred default.
            var selectedA = new VerifiedExistingProject(root, activeA, version, uuid, 1, manifestA);
            JsonElement Classification(object? classification) => JsonSerializer.SerializeToElement(new {
                activePath = activeA, activeRevision = 1, projectUuid = uuid, activeUnityVersion = version,
                activeManifestHash = manifestA, descriptorHash = descriptorA, isCurrent = classification
            });
            foreach (var currentAtInspection in new[] { true, false })
            {
                var identity = await UnityLaunchPolicy.InspectSelectedRevisionAsync(selectedA,
                    _ => Task.FromResult(Classification(currentAtInspection)), cancellation.Token);
                Require(identity.Descriptor == descriptorA && identity.IsCurrent == currentAtInspection,
                    "Current status must come from the exact verified selection.");
            }
            foreach (var invalid in new object?[] { null, "true", 1 })
            {
                bool refused = false;
                try { await UnityLaunchPolicy.InspectSelectedRevisionAsync(selectedA,
                    _ => Task.FromResult(Classification(invalid)), cancellation.Token); }
                catch (InvalidDataException) { refused = true; }
                Require(refused, "Missing or malformed current classification cannot update a preference.");
            }

            async Task<Process?> Run() => await UnityLaunchPolicy.CommitRememberedOpenAsync(activeA,
                (_, selected, _) =>
                {
                    Require(selected == activeA, "must inspect the selected A, not substitute B");
                    return Task.FromResult(JsonSerializer.SerializeToElement(new {
                        activePath = current, activeRevision = current == activeA ? 1 : 2,
                        projectUuid = uuid, activeUnityVersion = version,
                        activeManifestHash = current == activeA ? manifestA : manifestB, descriptorHash = descriptor
                    }));
                },
                (requestedVersion, _) =>
                {
                    Require(!held && requestedVersion == version, "Editor choice must precede activation lock");
                    return Task.FromResult(choose ? new VerifiedUnityEditor(Path.Combine(root, "Unity.exe"), version) : null);
                },
                async (selected, _) =>
                {
                    Require(!held && selected.ActivePath == activeA, "path preparation must precede lock");
                    var path = await UnityPathStrategy.PrepareAsync(selected, Path.Combine(root, "alias"));
                    if (path.Alias is { WasCreated: true } alias) createdAliases.Add(alias);
                    prepared = path;
                    return path;
                },
                selected =>
                {
                    Require(!held && selected.ActivePath == activeA, "acquire exact selected A once");
                    if (!acquire) throw new IOException("another activation owns the lease");
                    if (switchBeforeLock) Require(TryActivateB(), "B can commit before A obtains lease");
                    if (changeDescriptor) descriptor = descriptorB;
                    held = true;
                    if (shouldCancel) cancellation.Cancel();
                    return new Lease(() => held = false);
                },
                (selected, finalDescriptor, info) =>
                {
                    Require(held && selected.ActivePath == activeA && current == activeA && finalDescriptor == descriptorA, "actual start is inside final A lease");
                    Require(!info.UseShellExecute && prepared is not null && info.ArgumentList.SequenceEqual(new[] { "-projectPath", prepared.UnityVisiblePath }),
                        "use existing safe exact project launch");
                    Require(!info.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable) &&
                            !info.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH"), "local launch must not join");
                    Require(UnityLaunchPolicy.StartupReservationPath(selected) == marker, "reserve exact A, not B");
                    using (var reservation = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { reservation.WriteByte(1); reservation.Flush(true); }
                    // A competing receiver cannot commit while final launch lease held.
                    aFirstReceiverBlocked = !TryActivateB();
                    if (failAfterReservation) throw new IOException("ambiguous start outcome; retain intent");
                    starts++;
                    return Process.GetCurrentProcess(); // owned stand-in, never a native Unity start
                }, cancellation.Token);

            // Cancel selection, busy activation, B-first, same-path descriptor
            // replacement, and cancellation: no reservation or start escapes.
            choose = false;
            Require(await Run() is null && !held, "cancel choice releases no unowned lease");
            choose = true; acquire = false;
            await MustFail<IOException>(Run); acquire = true;
            switchBeforeLock = true;
            await MustFail<InvalidDataException>(Run); switchBeforeLock = false;
            current = activeA; descriptor = descriptorA;
            changeDescriptor = true;
            await MustFail<InvalidDataException>(Run); changeDescriptor = false; descriptor = descriptorA;
            Require(starts == 0 && !held && !File.Exists(marker), "rejected launch cannot reserve/start");

            // A-first: lease releases immediately after start while startup
            // guard survives. A second launcher must not start the same A.
            using (var process = await Run()) Require(process is not null, "A starts");
            Require(starts == 1 && !held && aFirstReceiverBlocked && File.Exists(marker), "guard outlives short lease");
            await MustFail<IOException>(Run);
            Require(starts == 1 && !held && File.ReadAllBytes(marker).SequenceEqual(new byte[] {1}), "duplicate cannot replace guard");
            Require(TryActivateB(), "B may commit as soon as Process.Start returns");
            await MustFail<InvalidDataException>(Run);
            Require(File.Exists(marker), "receiver moving current does not consume A startup marker");

            // Only fixture owns this marker; simulate proven child exit.
            File.Delete(marker); current = activeA; descriptor = descriptorA;
            failAfterReservation = true;
            await MustFail<IOException>(Run);
            Require(File.Exists(marker) && !held && starts == 1, "uncertain start must not erase startup intent");
            File.Delete(marker); failAfterReservation = false;
            shouldCancel = true;
            await MustFail<OperationCanceledException>(Run);
            Require(!held && starts == 1 && !File.Exists(marker), "cancellation releases lock and never starts");
            Require(File.ReadAllText(scene) == "local scene" && File.ReadAllText(meta) == "local GUID", "A local bytes preserved");

            async Task MustFail<T>(Func<Task<Process?>> operation) where T : Exception
            {
                try { using var unexpected = await operation(); }
                catch (T) { Require(!held, "failure must release activation"); return; }
                throw new InvalidOperationException("Expected " + typeof(T).Name);
            }
        }
        finally
        {
            foreach (var alias in createdAliases.DistinctBy(alias => alias.AliasPath))
                await ExecutionAliasManager.RemoveIfOwnedAsync(alias);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
