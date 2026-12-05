using TeamForge.Launcher.Core;

internal static class ProjectUuidCompatibilityTests
{
    public static async Task PeerUuidVersionsAsync()
    {
        const string version = "6000.0.65f1";
        var manifest = new string('a', 64);
        foreach (var uuid in new[]
        {
            "123e4567-e89b-42d3-a456-426614174000", // Existing v4
            "123e4567-e89b-62d3-a456-426614174000",
            Guid.CreateVersion7().ToString("D"),
            "123e4567-e89b-82d3-a456-426614174000",
        })
        {
            await using var fixture = await ActiveFixture.CreateAsync(activeName: "3-aaaaaaaaaaaa", projectUuid: uuid);
            var received = await UnityLaunchPolicy.ValidateActiveResultAsync(
                fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
            var recovered = await UnityLaunchPolicy.ValidateExistingActiveAsync(
                fixture.ManagedRoot, fixture.ActivePath, version, uuid, 3, manifest);
            if (received.ProjectUuid != uuid || recovered.ProjectUuid != uuid)
                throw new InvalidOperationException("Launcher changed the canonical Project UUID.");

            var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), version);
            var start = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, recovered);
            if (start.ArgumentList[1] != fixture.ActivePath ||
                start.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH") ||
                start.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable))
                throw new InvalidOperationException("Offline opening changed its project path or inherited collaboration state.");

            await RejectAsync(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
                fixture.ManagedRoot, fixture.ActivePath, version, "123e4567-e89b-72d3-b456-426614174001", 3, manifest));
        }

        foreach (var uuid in new[]
        {
            "123e4567-e89b-92d3-a456-426614174000", // Unknown version
            "123e4567-e89b-72d3-7456-426614174000", // Non-RFC variant
        })
        {
            await using var fixture = await ActiveFixture.CreateAsync(activeName: "3-aaaaaaaaaaaa", projectUuid: uuid);
            await RejectAsync(() => UnityLaunchPolicy.ValidateActiveResultAsync(
                fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement));
            await RejectAsync(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
                fixture.ManagedRoot, fixture.ActivePath, version, uuid, 3, manifest));

            // Keep the managed path valid to exercise the separate handoff guard.
            await using var invalidHandoff = await ActiveFixture.CreateAsync(
                activeName: "3-aaaaaaaaaaaa", handoffProjectUuid: uuid);
            await RejectAsync(() => UnityLaunchPolicy.ValidateActiveResultAsync(
                invalidHandoff.ManagedRoot, invalidHandoff.StateRoot, invalidHandoff.Result.RootElement));
        }
    }

    private static async Task RejectAsync(Func<Task> validate)
    {
        try
        {
            await validate();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("Launcher accepted an invalid or mismatched Project UUID.");
    }
}
