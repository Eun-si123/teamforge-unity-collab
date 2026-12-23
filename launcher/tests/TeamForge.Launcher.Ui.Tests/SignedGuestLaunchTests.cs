using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private const string ExpectedSignedFiles = "TEAMFORGE_UI_EXPECTED_SIGNED_FILES";
    // A separate exit value prevents a missing signed-input check from passing
    // as the simpler argument-only launch test.
    private const int SignedFilesVerified = 10;

    public static void SignedGuestLaunch(Action pump)
    {
        using var f = new Fixture(pump, useTestChild: true);
        var root = Path.Combine(f.OwnedRoot, "signed");
        using var receipt = ReceiveSignedProjects(root);
        var earlier = receipt.RootElement.GetProperty("earlier");
        var saved = earlier.GetProperty("saved").GetString()!;
        var result = receipt.RootElement.GetProperty("result");
        var approved = receipt.RootElement.GetProperty("approved");
        var projects = Path.Combine(root, "Guest 작업");
        var state = Path.Combine(root, "state");
        var active = result.GetProperty("activePath").GetString()!;
        var source = result.GetProperty("handoffPath").GetString()!;

        Require(CheckSignedFiles(earlier.GetProperty("activePath").GetString()!, source,
            result.GetProperty("handoffSha256").GetString()!, approved.GetRawText()) == 6,
            "An earlier folder with the same project UUID must fail the signed identity check.");

        // Use the reviewed Guest result at the same point as the WPF receive
        // completion callback. Only Editor discovery uses the UI test executable.
        ((TextBox)f.Window.FindName("DestinationTextBox")).Text = projects;
        Set(f.Window, "_userPaths", new LauncherUserPaths(projects, state, Path.Combine(state, "state.json")));
        Set(f.Window, "_pendingAccessCode", null);
        Set(f.Window, "_existingVerifiedProject", null);
        var probes = 0;
        f.FindEditor = (version, _) =>
        {
            Require(version == Version, "Unexpected Unity version requested.");
            probes++;
            return Task.FromResult<VerifiedUnityEditor?>(f.Editor);
        };
        // An independently completed receive of B has already published the real
        // current pointer. Do not replace it with synthetic metadata for this test.
        var stale = earlier.GetProperty("result");
        var staleHandoff = stale.GetProperty("handoffPath").GetString()!;
        var staleBytes = File.ReadAllBytes(staleHandoff);
        var currentPointer = Path.Combine(projects, approved.GetProperty("projectUuid").GetString()!, "metadata", "current.json");
        var currentBytes = File.ReadAllBytes(currentPointer);
        f.UseProductionOnlinePreparation();
        f.Wait(f.CompleteReceive(projects, stale));
        Require(probes == 1 && f.Starts == 0 && f.Refreshed is null &&
            File.ReadAllBytes(staleHandoff).SequenceEqual(staleBytes) &&
            ((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: guest_online_project_superseded",
            "The received A must fail the real current-pointer guard before refreshing or starting.");
        var offlineButton = (Button)f.Window.FindName("OpenExistingProjectButton");
        Require(Get(f.Window, "_existingVerifiedProject") is VerifiedExistingProject previous &&
            previous.BaselineRevision == 1 && previous.ActivePath == earlier.GetProperty("activePath").GetString() &&
            offlineButton.Visibility == System.Windows.Visibility.Visible && offlineButton.IsEnabled &&
            File.ReadAllBytes(currentPointer).SequenceEqual(currentBytes) &&
            Hash(File.ReadAllBytes(saved)) == earlier.GetProperty("editHash").GetString(),
            "The earlier real A copy must remain available for explicit offline recovery.");
        InstallLaunchChild(f, active, approved.GetRawText(), useCurrentPreparation: true);
        f.Wait(f.CompleteReceive(projects, result));
        Require(probes == 2 && f.Starts == 1 && f.Status.Text.StartsWith($"Unity {Version} started") &&
            f.Refreshed?.BaselineRevision == 2 && !File.Exists(source),
            "The reviewed receive must refresh and launch B exactly once.");
        Require(Hash(File.ReadAllBytes(saved)) == earlier.GetProperty("editHash").GetString(),
            "The earlier Guest Scene edit changed during the launch.");
    }

    private static JsonDocument ReceiveSignedProjects(string root)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../signed-guest-launch.mjs"));
        var info = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(script);
        info.ArgumentList.Add(root);
        EnvironmentPolicy.Scrub(info.Environment);
        using var guest = Process.Start(info) ?? throw new InvalidOperationException("Guest fixture did not start.");
        if (!guest.WaitForExit(120_000))
        {
            guest.Kill(entireProcessTree: true);
            guest.WaitForExit();
            throw new TimeoutException("Guest fixture did not complete.");
        }
        Require(guest.ExitCode == 0, "Signed Guest receive failed.");
        return JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "receipt.json")));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Read the actual folder passed through -projectPath, including any Windows
    // execution alias. The expected hashes come from the publisher, before launch.
    private static int CheckSignedFiles(string project, string handoffPath, string digest, string expected)
    {
        try
        {
            var bytes = File.ReadAllBytes(handoffPath);
            if (Hash(bytes) != digest) return 5;
            using var proof = JsonDocument.Parse(expected);
            using var handoff = JsonDocument.Parse(bytes);
            using var descriptor = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project, "ProjectSettings", "TeamForgeProject.json")));
            string Pin(string field) => proof.RootElement.GetProperty(field).GetString()!;
            var data = handoff.RootElement;
            var identity = descriptor.RootElement;
            foreach (var key in new[] { "projectUuid", "descriptorHash", "manifestHash" })
                if (data.GetProperty(key).GetString() != Pin(key) || identity.GetProperty(key).GetString() != Pin(key)) return 6;
            if (data.GetProperty("baselineRevision").GetInt64() != 2 || identity.GetProperty("baselineRevision").GetInt64() != 2 ||
                data.GetProperty("activeProjectPath").GetString() != Pin("activePath") ||
                data.GetProperty("ownerKeyId").GetString() != Pin("ownerKeyId") ||
                data.GetProperty("publisherKeyId").GetString() != Pin("publisherKeyId") ||
                identity.GetProperty("unityVersion").GetString() != Version) return 7;
            if (Hash(Encoding.UTF8.GetBytes(data.GetProperty("sessionJoinCode").GetString()!)) != Pin("joinHash")) return 8;
            var scene = Path.Combine(project, "Assets", "Main.unity");
            if (Hash(File.ReadAllBytes(scene)) != Pin("sceneHash") || Hash(File.ReadAllBytes(scene + ".meta")) != Pin("metaHash"))
                return 9;
            return SignedFilesVerified;
        }
        catch (Exception) { return 11; } // Never log private handoff contents or paths.
    }
}
