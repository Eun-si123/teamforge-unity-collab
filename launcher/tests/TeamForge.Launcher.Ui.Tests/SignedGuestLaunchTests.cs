using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private const string ExpectedSignedFiles = "TEAMFORGE_UI_EXPECTED_SIGNED_FILES";
    // A separate exit value prevents a missing signed-input check from passing
    // as the simpler argument-only launch test.
    private const int SignedFilesVerified = 10;
    private const int OfflineFilesVerified = 12;
    private const string ExpectedOfflineFiles = "TEAMFORGE_UI_EXPECTED_OFFLINE_FILES";

    public static void SignedGuestLaunch(Action pump)
    {
        using var f = new Fixture(pump, useTestChild: true);
        var root = Path.Combine(f.OwnedRoot, "signed");
        using var receipt = ReceiveSignedProjects(root);
        var preview = ProjectUpdateReviewPresentation.FromBridgeEvent(receipt.RootElement.GetProperty("review"));
        var dialog = new ProjectUpdateReviewDialog(preview);
        var moves = (TextBlock)dialog.FindName("AssetMovesText");
        Require(moves.Visibility == Visibility.Visible && moves.Text.Contains("Local edits affect 1") &&
            preview.Changes.Contains(new ProjectUpdateDisplayChange("Move 1 from", "Assets/Courtyard.unity")) &&
            preview.Changes.Contains(new ProjectUpdateDisplayChange("Move 1 to", "Assets/광장.unity")),
            "The signed update dialog must link the moved Scene and warn about retained local edits.");
        dialog.Close();
        Console.WriteLine("WPF_GUEST_MOVE: signed Scene rename and retained local edit shown in the update dialog.");
        var earlier = receipt.RootElement.GetProperty("earlier");
        var saved = earlier.GetProperty("saved").GetString()!;
        var result = receipt.RootElement.GetProperty("result");
        var approved = receipt.RootElement.GetProperty("approved");
        var projects = Path.Combine(root, "Guest 작업");
        var state = Path.Combine(root, "state");
        var active = result.GetProperty("activePath").GetString()!;
        var source = result.GetProperty("handoffPath").GetString()!;
        // The signed fixture uses the actual local bridge and native lease
        // on fresh B, retained A and remembered B; no fake native grant.
        f.UseNativeLaunchLease = true;
        var signedBridge = StartRememberedBridge();
        Set(f.Window, "_bridge", signedBridge);

        Require(CheckSignedFiles(earlier.GetProperty("activePath").GetString()!, source,
            result.GetProperty("handoffSha256").GetString()!, approved.GetRawText()) == 6,
            "An earlier folder with the same project UUID must fail the signed identity check.");

        // Use the reviewed Guest result at the same point as the WPF receive
        // completion callback. Only Editor discovery uses the UI test executable.
        ((TextBox)f.Window.FindName("DestinationTextBox")).Text = projects;
        var userPaths = new LauncherUserPaths(projects, state, Path.Combine(state, "state.json"));
        Set(f.Window, "_userPaths", userPaths);
        var stateStore = new LauncherStateStore(userPaths);
        Set(f.Window, "_stateStore", stateStore);
        // A prior current-copy preference must survive the explicitly selected older launch.
        stateStore.Save(stateStore.Load() with { LastOpenedProjectPath = active });
        typeof(MainWindow).GetMethod("ShowLastOpenedProject", Private)!.Invoke(f.Window, new object[] { active });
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
        CheckSeparateSavedCopies(f, projects, stateStore, active, earlier.GetProperty("activePath").GetString()!, currentPointer, source, staleHandoff);
        f.UseProductionOnlinePreparation();
        f.Wait(f.CompleteReceive(projects, stale));
        Require(probes == 1 && f.Starts == 0 && f.Refreshed is null &&
            File.ReadAllBytes(staleHandoff).SequenceEqual(staleBytes) &&
            ((TextBlock)f.Window.FindName("FailureCodeText")).Text == "Code: guest_online_project_superseded",
            "The received A must fail the real current-pointer guard before refreshing or starting.");
        var offlineButton = (Button)f.Window.FindName("OpenExistingProjectButton");
        var summary = (TextBlock)f.Window.FindName("ExistingProjectSummaryText");
        Require(summary.Visibility == Visibility.Visible && summary.Text.Contains("Revision 1") &&
            summary.Text.Contains(Version) && summary.Text.EndsWith(earlier.GetProperty("activePath").GetString()!) &&
            Get(f.Window, "_existingVerifiedProject") is VerifiedExistingProject previous &&
            previous.BaselineRevision == 1 && previous.ActivePath == earlier.GetProperty("activePath").GetString() &&
            offlineButton.Visibility == Visibility.Visible && offlineButton.IsEnabled &&
            File.ReadAllBytes(currentPointer).SequenceEqual(currentBytes) &&
            Hash(File.ReadAllBytes(saved)) == earlier.GetProperty("editHash").GetString(),
            "The earlier real A copy must remain available for explicit offline recovery.");

        var pendingBytes = File.ReadAllBytes(source);
        InstallOfflineChild(f, earlier);
        offlineButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(() => Get(f.Window, "_unityOperation") is null, pump, "Offline open did not finish.");
        Require(probes == 2 && f.Starts == 1 && f.ExistingValidated && f.Refreshed is null &&
            f.Status.Text.Contains("does not join") && summary.Visibility == Visibility.Collapsed &&
            summary.Text.Length == 0 && offlineButton.Visibility == Visibility.Collapsed &&
            File.ReadAllBytes(staleHandoff).SequenceEqual(staleBytes) &&
            File.ReadAllBytes(source).SequenceEqual(pendingBytes) &&
            File.ReadAllBytes(currentPointer).SequenceEqual(currentBytes),
            "Explicit offline A must leave both handoffs and the current B pointer untouched.");

        var retainedPath = earlier.GetProperty("activePath").GetString()!;
        Require(((TextBox)f.Window.FindName("LastOpenedProjectPath")).Text == active &&
            ((TextBox)f.Window.FindName("LastOpenedRetainedProjectPath")).Text == retainedPath &&
            ((StackPanel)f.Window.FindName("LastOpenedRetainedProjectPanel")).Visibility == Visibility.Visible &&
            stateStore.Load().LastOpenedProjectPath == active &&
            stateStore.Load().LastOpenedRetainedProjectPath == retainedPath,
            "A successful explicit older launch must be recorded separately from the generic current preference.");

        InstallLaunchChild(f, active, approved.GetRawText(), useCurrentPreparation: true);
        f.Wait(f.CompleteReceive(projects, result));
        Require(probes == 3 && f.Starts == 2 && f.Status.Text.StartsWith($"Unity {Version} started") &&
            f.Refreshed?.BaselineRevision == 2 && !File.Exists(source),
            "The reviewed receive must refresh and launch B exactly once.");
        Require(Hash(File.ReadAllBytes(saved)) == earlier.GetProperty("editHash").GetString() &&
            File.ReadAllBytes(staleHandoff).SequenceEqual(staleBytes) &&
            File.ReadAllBytes(currentPointer).SequenceEqual(currentBytes),
            "Opening B must preserve the earlier local edit, A handoff and current pointer.");
        Require(stateStore.Load().LastOpenedRetainedProjectPath == retainedPath &&
            stateStore.Load().LastOpenedProjectPath == active, "Fresh current B must preserve the historical receipt.");
        f.Wait(signedBridge.DisposeAsync().AsTask());
        Set(f.Window, "_bridge", null);
        CheckRememberedOpen(f, pump, active, earlier.GetProperty("activePath").GetString()!, approved);
        Console.WriteLine("WPF_SIGNED_GUEST: stale A blocked, offline A child read local edit without join, signed B child verified Scene and handoff.");
    }

    private static void CheckSeparateSavedCopies(Fixture f, string projects, LauncherStateStore stateStore,
        string current, string retained, string pointer, string currentHandoff, string retainedHandoff)
    {
        var parent = Directory.CreateDirectory(Path.Combine(f.OwnedRoot, "saved-copy-output")).FullName;
        var originalPointer = File.ReadAllBytes(pointer);
        var currentReceipt = File.ReadAllBytes(currentHandoff); var retainedReceipt = File.ReadAllBytes(retainedHandoff);
        Set(f.Window, "_runtimeReady", true);
        foreach (var source in new[] { current, retained })
        {
            var marker = Path.Combine(Path.GetDirectoryName(pointer)!, "startup-" + Path.GetFileName(source) + ".lock");
            const string markerText = "fixture unresolved startup";
            File.WriteAllText(marker, markerText);
            try
            {
                typeof(MainWindow).GetMethod("RememberStartupCheck", Private)!.Invoke(f.Window, new object[] { source });
                var button = (Button)f.Window.FindName("CreateSavedCopyButton");
                Require(button.IsEnabled && stateStore.Load().UnconfirmedStartupPath == source,
                    "The unresolved startup reminder must offer an explicit saved-copy action.");
                // Native UI tests use the same post-folder-selection method as
                // the click handler, without automating the OS folder dialog.
                var running = (Task)typeof(MainWindow).GetMethod("CreateSavedProjectCopyAsync", Private)!.Invoke(f.Window,
                    new object[] { projects, source, parent })!;
                f.Wait(running);
                var panel = (StackPanel)f.Window.FindName("SavedCopyResultPanel");
                var copied = ((TextBox)f.Window.FindName("SavedCopyResultPath")).Text;
                Require(panel.Visibility == Visibility.Visible && Directory.Exists(copied) &&
                    File.ReadAllBytes(Path.Combine(copied, "Assets", "Main.unity")).SequenceEqual(File.ReadAllBytes(Path.Combine(source, "Assets", "Main.unity"))) &&
                    File.ReadAllBytes(Path.Combine(copied, "Assets", "Main.unity.meta")).SequenceEqual(File.ReadAllBytes(Path.Combine(source, "Assets", "Main.unity.meta"))) &&
                    !File.Exists(Path.Combine(copied, "ProjectSettings", "TeamForgeProject.json")) && f.Starts == 0 &&
                    stateStore.Load().LastOpenedProjectPath == current && stateStore.Load().UnconfirmedStartupPath == source &&
                    File.ReadAllText(marker) == markerText && File.ReadAllBytes(pointer).SequenceEqual(originalPointer) &&
                    File.ReadAllBytes(currentHandoff).SequenceEqual(currentReceipt) && File.ReadAllBytes(retainedHandoff).SequenceEqual(retainedReceipt),
                    "Current and retained saved-copy actions must preserve original bytes, pointers, handoffs and startup record; no launch.");
            }
            finally { File.Delete(marker); } // Only this disposable fixture's own record.
        }
        typeof(MainWindow).GetMethod("ForgetStartupCheck", Private)!.Invoke(f.Window, null);
        Require(!((Button)f.Window.FindName("CreateSavedCopyButton")).IsEnabled && f.Starts == 0,
            "No remembered startup source means no copy action; the saved result remains available.");
        Console.WriteLine("WPF_SAVED_COPY: actual signed B and retained A copied and reviewed without startup or join.");
    }

    private static void InstallOfflineChild(Fixture f, JsonElement earlier)
    {
        PreparedUnityLaunchPath? prepared = null;
        f.PrepareExisting = async (project, _) => prepared = await f.Prepare(project);
        f.Install(info =>
        {
            Require(info.FileName == Environment.ProcessPath && !f.TokenSeen &&
                prepared?.CanonicalActivePath == earlier.GetProperty("activePath").GetString(),
                "Only the offline test child for A may start.");
            info.Environment[ExpectedProject] = prepared!.UnityVisiblePath;
            // Pass only public identity and content hashes, never the receive result.
            info.Environment[ExpectedOfflineFiles] = JsonSerializer.Serialize(
                new[] { "projectUuid", "descriptorHash", "manifestHash", "editHash", "metaHash" }
                    .ToDictionary(key => key, key => earlier.GetProperty(key).GetString()));
            return StartGuestTestChild(info, OfflineFilesVerified);
        });
    }

    private static int CheckOfflineFiles(string project, string expected)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_PATH") is not null ||
                Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_SHA256") is not null ||
                Environment.GetEnvironmentVariable(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable) is not null) return 13;
            using var proof = JsonDocument.Parse(expected);
            var current = proof.RootElement.TryGetProperty("sceneHash", out _);
            return MatchesProject(project, proof.RootElement, current ? 2 : 1, current ? "sceneHash" : "editHash") ? OfflineFilesVerified : 14;
        }
        catch (Exception) { return 11; } // Keep private paths out of child output.
    }

    // Read the actual -projectPath, including a Windows execution alias.
    // Both launches use the same signed identity checks. Only A has a local Scene edit.
    private static bool MatchesProject(string project, JsonElement proof, int revision, string sceneHash)
    {
        using var descriptor = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project, "ProjectSettings", "TeamForgeProject.json")));
        var identity = descriptor.RootElement;
        string Pin(string key) => proof.GetProperty(key).GetString()!;
        foreach (var key in new[] { "projectUuid", "descriptorHash", "manifestHash" })
            if (identity.GetProperty(key).GetString() != Pin(key)) return false;
        var scene = Path.Combine(project, "Assets", "Main.unity");
        return identity.GetProperty("baselineRevision").GetInt64() == revision &&
            identity.GetProperty("unityVersion").GetString() == Version &&
            Hash(File.ReadAllBytes(scene)) == Pin(sceneHash) &&
            Hash(File.ReadAllBytes(scene + ".meta")) == Pin("metaHash");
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

    private static int CheckSignedFiles(string project, string handoffPath, string digest, string expected)
    {
        try
        {
            var bytes = File.ReadAllBytes(handoffPath);
            if (Hash(bytes) != digest) return 5;
            using var proof = JsonDocument.Parse(expected);
            using var handoff = JsonDocument.Parse(bytes);
            if (!MatchesProject(project, proof.RootElement, 2, "sceneHash")) return 6;
            string Pin(string field) => proof.RootElement.GetProperty(field).GetString()!;
            var data = handoff.RootElement;
            foreach (var key in new[] { "projectUuid", "descriptorHash", "manifestHash" })
                if (data.GetProperty(key).GetString() != Pin(key)) return 6;
            if (data.GetProperty("baselineRevision").GetInt64() != 2 ||
                data.GetProperty("activeProjectPath").GetString() != Pin("activePath") ||
                data.GetProperty("ownerKeyId").GetString() != Pin("ownerKeyId") ||
                data.GetProperty("publisherKeyId").GetString() != Pin("publisherKeyId")) return 7;
            if (Hash(Encoding.UTF8.GetBytes(data.GetProperty("sessionJoinCode").GetString()!)) != Pin("joinHash")) return 8;
            return SignedFilesVerified;
        }
        catch (Exception) { return 11; } // Never log private handoff contents or paths.
    }
}
