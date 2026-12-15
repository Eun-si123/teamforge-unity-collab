using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class ProjectUuidCompatibilityTests
{
    private const string Version = "6000.0.65f1";
    private const string ActiveName = "3-aaaaaaaaaaaa";

    public static async Task PeerUuidVersionsAsync()
    {
        // Exercise the same launch identity rows as Project Peer and Unity,
        // starting at the Launcher's already-verified local boundary.
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "teamforge-compatibility-v1.json");
        using var golden = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var rows = golden.RootElement.GetProperty("launchProjectUuidCases");
        if (rows.GetArrayLength() == 0) throw new InvalidOperationException("Missing shared Project UUID cases.");
        var manifest = new string('a', 64);
        foreach (var row in rows.EnumerateArray())
        {
            var id = row.GetProperty("id").GetString() ?? throw new InvalidOperationException("Missing Project UUID case ID.");
            var uuid = row.GetProperty("projectUuid").GetString() ?? throw new InvalidOperationException("Missing Project UUID case value.");
            try
            {
                if (row.GetProperty("accepted").GetBoolean())
                    await AcceptAsync(uuid, manifest);
                else
                    await RejectCaseAsync(uuid, manifest);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Shared Project UUID case '{id}' did not match the Launcher.", exception);
            }
        }

        // Also exercise a freshly generated v7 rather than only fixed rows.
        await AcceptAsync(Guid.CreateVersion7().ToString("D"), manifest);
    }

    private static async Task AcceptAsync(string uuid, string manifest)
    {
        await using var fixture = await ActiveFixture.CreateAsync(activeName: ActiveName, projectUuid: uuid);
        var received = await UnityLaunchPolicy.ValidateActiveResultAsync(
            fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement);
        var recovered = await UnityLaunchPolicy.ValidateExistingActiveAsync(
            fixture.ManagedRoot, fixture.ActivePath, Version, uuid, 3, manifest);
        if (received.ProjectUuid != uuid || recovered.ProjectUuid != uuid)
            throw new InvalidOperationException("Launcher changed the canonical Project UUID.");

        var editor = new VerifiedUnityEditor(Path.Combine(Path.GetTempPath(), "Unity.exe"), Version);
        var start = UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor, recovered);
        if (start.ArgumentList[1] != fixture.ActivePath ||
            start.Environment.ContainsKey("TEAMFORGE_GUEST_HANDOFF_PATH") ||
            start.Environment.ContainsKey(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable))
            throw new InvalidOperationException("Offline opening changed its project path or inherited collaboration state.");

        await RejectAsync(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
            fixture.ManagedRoot, fixture.ActivePath, Version, "123e4567-e89b-72d3-b456-426614174001", 3, manifest));
    }

    private static async Task RejectCaseAsync(string uuid, string manifest)
    {
        await using var fixture = await ActiveFixture.CreateAsync(activeName: ActiveName, projectUuid: uuid);
        await RejectAsync(() => UnityLaunchPolicy.ValidateActiveResultAsync(
            fixture.ManagedRoot, fixture.StateRoot, fixture.Result.RootElement));
        await RejectAsync(() => UnityLaunchPolicy.ValidateExistingActiveAsync(
            fixture.ManagedRoot, fixture.ActivePath, Version, uuid, 3, manifest));

        // Keep the managed path valid to exercise the separate handoff guard.
        await using var invalidHandoff = await ActiveFixture.CreateAsync(
            activeName: ActiveName, handoffProjectUuid: uuid);
        await RejectAsync(() => UnityLaunchPolicy.ValidateActiveResultAsync(
            invalidHandoff.ManagedRoot, invalidHandoff.StateRoot, invalidHandoff.Result.RootElement));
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
