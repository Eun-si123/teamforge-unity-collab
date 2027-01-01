using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private static void CheckRememberedOpen(Fixture f, Action pump, string active, string earlier, JsonElement approved)
    {
        var info = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../../../project-peer/src/guest-orchestrator-cli.mjs")));
        EnvironmentPolicy.Scrub(info.Environment);
        var runtime = Process.Start(info) ?? throw new InvalidOperationException("Test Guest bridge did not start.");
        var bridge = (BridgeClient)typeof(BridgeClient).GetConstructor(Private, null, new[] { typeof(Process) }, null)!
            .Invoke(new object[] { runtime });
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
        f.FindEditor = (_, _) => { didChoose = true; File.WriteAllBytes(marker, prior); return Task.FromResult<VerifiedUnityEditor?>(f.Editor); };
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
        f.FindEditor = (_, _) => Task.FromResult<VerifiedUnityEditor?>(f.Editor);
        f.Install(StartRememberedChild);
        Click();
        Require(f.Starts == before + 1 && message.Text.Contains(LauncherLanguage.T("No session invitation", "세션 참가 초대")),
            "The remembered signed B must start exactly once, without any Guest credentials.");
    }
}
