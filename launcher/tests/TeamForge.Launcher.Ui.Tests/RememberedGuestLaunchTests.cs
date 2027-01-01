using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private static BridgeClient StartRememberedBridge()
    {
        var info = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../../../project-peer/src/guest-orchestrator-cli.mjs")));
        EnvironmentPolicy.Scrub(info.Environment);
        var runtime = Process.Start(info) ?? throw new InvalidOperationException("Test Guest bridge did not start.");
        var bridge = (BridgeClient)typeof(BridgeClient).GetConstructor(Private, null, new[] { typeof(Process) }, null)!
            .Invoke(new object[] { runtime });
        return bridge;
    }

    private static void CheckRememberedOpen(Fixture f, Action pump, string active, string earlier, JsonElement approved)
    {
        var bridge = StartRememberedBridge();
        Set(f.Window, "_bridge", bridge);
        Set(f.Window, "_runtimeReady", true);
        Set(f.Window, "_existingVerifiedProject", null);
        Set(f.Window, "_readyProject", null);
        Set(f.Window, "_pendingAccessCode", null);
        var receipt = (TextBox)f.Window.FindName("LastOpenedProjectPath");
        var open = (Button)f.Window.FindName("OpenRememberedProjectButton");
        var message = (TextBlock)f.Window.FindName("LastOpenedProjectMessage");
        var before = f.Starts;
        var marker = Path.Combine(active, "ProjectSettings", "TeamForgeProject.json");
        var original = File.ReadAllBytes(marker);
        var prior = File.ReadAllBytes(Path.Combine(earlier, "ProjectSettings", "TeamForgeProject.json"));
        var didChoose = false;
        f.FindEditor = (version, _) =>
        {
            Require(version == Version, "Unexpected Unity version requested for remembered open.");
            didChoose = true;
            File.WriteAllBytes(marker, prior);
            return Task.FromResult<VerifiedUnityEditor?>(f.Editor);
        };
        f.PrepareExisting = (project, _) => f.Prepare(project);
        Process? StartRememberedChild(ProcessStartInfo start)
        {
            start.Environment[ExpectedProject] = start.ArgumentList[1];
            start.Environment[ExpectedOfflineFiles] = approved.GetRawText();
            return StartGuestTestChild(start, OfflineFilesVerified);
        }
        f.Install(StartRememberedChild);
        typeof(TeamForge.Launcher.MainWindow).GetMethod("UpdateButtons", Private)!.Invoke(f.Window, null);
        void Click()
        {
            Require(open.IsEnabled, "The separate local-open action must not need an invite.");
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => Get(f.Window, "_unityOperation") is null, pump, "Remembered open did not finish.");
        }
        receipt.Text = earlier;
        Click();
        Require(f.Starts == before && !didChoose, "Historical A must not silently start B.");
        receipt.Text = active;
        try
        {
            Click();
            Require(f.Starts == before && didChoose, "A marker changed while choosing Unity was not refused.");
        }
        finally { File.WriteAllBytes(marker, original); }
        f.FindEditor = (version, _) =>
        {
            Require(version == Version, "Unexpected Unity version requested for remembered open.");
            return Task.FromResult<VerifiedUnityEditor?>(f.Editor);
        };
        f.Install(StartRememberedChild);
        Click();
        Require(f.Starts == before + 1 && message.Text.Contains(LauncherLanguage.T("No session invitation", "세션 참가 초대")),
            "The remembered signed B must start exactly once, without any Guest credentials.");

        // A new Launcher must recover the preference itself and become ready
        // through the ordinary bridge health handshake, not injected UI state.
        f.Wait(bridge.DisposeAsync().AsTask());
        Set(f.Window, "_bridge", null);
        var paths = (LauncherUserPaths)Get(f.Window, "_userPaths")!;
        Require(new LauncherStateStore(paths).Load().LastOpenedProjectPath == active &&
            new LauncherStateStore(paths).Load().LastOpenedRetainedProjectPath == earlier,
            "The real receive must persist the last opened path to the next Launcher state file.");
        var scene = Path.Combine(active, "Assets", "Main.unity");
        File.AppendAllText(scene, "\n# Guest-only edit after last launch\n");
        var edit = File.ReadAllBytes(scene);
        var meta = File.ReadAllBytes(scene + ".meta");
        var proof = System.Text.Json.Nodes.JsonNode.Parse(approved.GetRawText())!.AsObject();
        proof["sceneHash"] = Hash(edit);
        var reopened = new TeamForge.Launcher.MainWindow(paths);
        var closed = false;
        reopened.Closed += (_, _) => closed = true;
        var freshOpen = (Button)reopened.FindName("OpenRememberedProjectButton");
        try
        {
            Require(((TextBox)reopened.FindName("LastOpenedProjectPath")).Text == active &&
                ((TextBox)reopened.FindName("LastOpenedRetainedProjectPath")).Text == earlier &&
                ((StackPanel)reopened.FindName("LastOpenedRetainedProjectPanel")).Visibility == Visibility.Visible &&
                !freshOpen.IsEnabled && Get(reopened, "_pendingAccessCode") is null &&
                Get(reopened, "_readyProject") is null,
                "The fresh window must remember only the folder, not a stale launch or credentials.");
            f.Install(start =>
            {
                start.Environment[ExpectedProject] = start.ArgumentList[1];
                start.Environment[ExpectedOfflineFiles] = proof.ToJsonString();
                return StartGuestTestChild(start, OfflineFilesVerified);
            }, reopened);
            // As in the runtime lifecycle tests, replace only the packaged
            // verifier seam. Start a fresh real Node bridge and await its health.
            var initialize = (Task)typeof(TeamForge.Launcher.MainWindow).GetMethod("InitializeRuntimeAsync", Private)!
                .Invoke(reopened, new object[] { (Func<Task<VerifiedRuntimeLayout>>)(() => Task.FromResult<VerifiedRuntimeLayout>(null!)),
                    (Func<VerifiedRuntimeLayout, BridgeClient>)(_ => StartRememberedBridge()) })!;
            f.Wait(initialize);
            Require(freshOpen.IsEnabled && !((Button)reopened.FindName("OpenUnityButton")).IsEnabled,
                "The local-open action must become ready without a new invite after startup.");
            var starts = f.Starts;
            freshOpen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => Get(reopened, "_unityOperation") is null, pump, "Fresh Launcher local open did not finish.");
            Require(f.Starts == starts + 1 && !f.TokenSeen && File.ReadAllBytes(scene).SequenceEqual(edit) &&
                File.ReadAllBytes(scene + ".meta").SequenceEqual(meta) &&
                ((TextBlock)reopened.FindName("LastOpenedProjectMessage")).Text.Contains(
                    LauncherLanguage.T("No session invitation", "세션 참가 초대")),
                "Fresh Launcher must start the exact edited local project without sending credentials or replacing edits.");
        }
        finally
        {
            reopened.Close();
            WaitUntil(() => closed, pump, "Fresh Launcher did not finish closing.");
        }
    }
}
