using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    // This test executable stands in for the chosen Editor. Check the child side
    // of Windows argument and environment delivery without logging local paths.
    private const string ExpectedProject = "TEAMFORGE_UI_EXPECTED_PROJECT";
    private const string ExpectedFile = "TEAMFORGE_UI_EXPECTED_HANDOFF";
    private const string ExpectedDigest = "TEAMFORGE_UI_EXPECTED_DIGEST";

    internal static int RunGuestLaunchChild(string[] args)
    {
        if (args is not ["-projectPath", var project] || project != Environment.GetEnvironmentVariable(ExpectedProject))
            return 2;
        if (Environment.GetEnvironmentVariable(ExpectedOfflineFiles) is { } offline)
        {
            var result = CheckOfflineFiles(project, offline);
            if (result != OfflineFilesVerified || Environment.GetEnvironmentVariable(HoldSignedOfflineChild) != "1") return result;
            Console.WriteLine("CHILD_READY");
            Console.Out.Flush();
            if (Console.ReadLine() != "VERIFY") return 15;
            result = CheckOfflineFiles(project, offline);
            if (result == OfflineFilesVerified) { Console.WriteLine("CHILD_UNCHANGED"); Console.Out.Flush(); }
            return result;
        }
        if (Environment.GetEnvironmentVariable(ExpectedFile) is not { Length: > 0 } path ||
            Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_PATH") != path)
            return 3;
        if (Environment.GetEnvironmentVariable(ExpectedDigest) is not { Length: 64 } hash ||
            Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_SHA256") != hash)
            return 4;
        var signed = Environment.GetEnvironmentVariable(ExpectedSignedFiles);
        return signed is null ? 0 : CheckSignedFiles(project, path, hash, signed);
    }

    private static void InstallLaunchChild(Fixture f, string activePath, string? approved = null,
        bool useCurrentPreparation = false)
    {
        PreparedUnityLaunchPath? prepared = null;
        var prepare = f.PrepareActive;
        f.PrepareActive = async (project, token) => prepared = useCurrentPreparation
            ? await prepare(project, token) : await f.Prepare(project);
        f.Install(info =>
        {
            Require(info.FileName == Environment.ProcessPath && !f.TokenSeen, "Only the unauthenticated UI test child may start.");
            Require(prepared?.CanonicalActivePath == activePath, "Prepared a different revision.");
            var refreshed = f.Refreshed ?? throw new InvalidOperationException("Expected the refreshed handoff.");
            info.Environment[ExpectedProject] = prepared!.UnityVisiblePath;
            info.Environment[ExpectedFile] = refreshed.HandoffPath;
            info.Environment[ExpectedDigest] = refreshed.HandoffSha256;
            if (approved is not null) info.Environment[ExpectedSignedFiles] = approved;
            return StartGuestTestChild(info, approved is null ? 0 : SignedFilesVerified);
        });
    }

    private static Process StartGuestTestChild(ProcessStartInfo info, int expectedExitCode)
    {
        var child = Process.Start(info) ?? throw new InvalidOperationException("Guest test child did not start.");
        try
        {
            if (!child.WaitForExit(8000))
            {
                child.Kill(entireProcessTree: true);
                throw new TimeoutException("Guest test child did not report its result.");
            }
            Require(child.ExitCode == expectedExitCode, $"Guest test child rejected the launch ({child.ExitCode}).");
            return child; // Disposed by the normal WPF open handler.
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    public static void ManualGuestLaunch(Action pump)
    {
        using var f = new Fixture(pump, useTestChild: true);
        Set(f.Window, "_pendingAccessCode", null);
        var previous = Path.Combine(Path.GetDirectoryName(f.Project.ActivePath)!, "2-cccccccccccc", "Assets");
        Directory.CreateDirectory(previous);
        var saved = Path.Combine(previous, "Main.unity");
        File.WriteAllText(saved, "m_Name: Earlier local edit");
        var before = File.ReadAllBytes(saved);
        // Enough that the user is told of it.
        using (var video = File.Create(Path.Combine(previous, "Intro.mp4"))) video.SetLength(EarlierProjects.WorthSayingBytes);

        var searches = 0;
        f.FindEditor = (_, _) => { searches++; return Task.FromResult<VerifiedUnityEditor?>(null); };
        var selections = 0;
        f.VerifyEditor = (path, version, _) =>
        {
            Require(version == Version && path == f.Editor.ExecutablePath, "Unexpected Editor selection.");
            if (++selections == 2) throw new InvalidDataException("Wrong Editor version");
            return Task.FromResult(f.Editor);
        };
        InstallLaunchChild(f, f.Project.ActivePath);
        f.Wait(f.CompleteReceive());
        var open = (Button)f.Window.FindName("OpenUnityButton");
        var select = (Button)f.Window.FindName("ReadyChooseUnityButton");
        var folder = (TextBlock)f.Window.FindName("ReadyFolderText");
        var editor = (TextBlock)f.Window.FindName("ReadyEditorText");
        var details = (TextBox)f.Window.FindName("UnityEditorTextBox");
        var summary = (TextBlock)f.Window.FindName("ReadySummaryText");
        Require(searches == 1 && f.Starts == 0 && select.IsEnabled && open.IsEnabled &&
            folder.Text == f.Project.ActivePath && summary.Text.Contains("Revision 3") && summary.Text.Contains(Version),
            "Missing automatic Editor must keep the exact received revision available.");
        f.Wait(f.VerifyChosenEditor());
        Require(editor.Text.Contains(f.Editor.ExecutablePath) && details.Text == f.Editor.ExecutablePath,
            "The verified selection must be visible before opening.");
        f.Wait(f.VerifyChosenEditor());
        Require(!editor.Text.Contains(f.Editor.ExecutablePath) && details.Text.Length == 0 && select.IsEnabled &&
            f.Starts == 0 && f.Refreshed is null && File.Exists(f.Project.HandoffPath),
            "A failed replacement must clear the stale executable and preserve the received project.");
        f.Wait(f.VerifyChosenEditor());
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(() => Get(f.Window, "_unityOperation") is null, pump, "Manual open did not finish.");
        Require(searches == 1 && selections == 3 && f.Starts == 1 && f.Status.Text.StartsWith($"Unity {Version} started") &&
            !open.IsEnabled && !select.IsEnabled && folder.Text.Length == 0 && details.Text.Length == 0,
            "Manual opening must launch once and clear the completed selection.");
        var lastPath = (TextBox)f.Window.FindName("LastOpenedProjectPath");
        var lastPanel = (StackPanel)f.Window.FindName("LastOpenedProjectPanel");
        Require(lastPanel.Visibility == Visibility.Visible && lastPath.IsReadOnly && lastPath.Text == f.Project.ActivePath,
            "Closing the ready action must leave the exact canonical local project folder visible.");
        var stored = ((LauncherStateStore)Get(f.Window, "_stateStore")!).Load();
        Require(stored.LastOpenedProjectPath == f.Project.ActivePath,
            "The next Launcher session must be able to recover the canonical path without a handoff.");
        Require(Get(f.Window, "_pendingAccessCode") is null && Get(f.Window, "_readyProject") is null,
            "The read-only project receipt must not retain a ready action or access code.");
        var reopened = new TeamForge.Launcher.MainWindow((LauncherUserPaths)Get(f.Window, "_userPaths")!);
        try
        {
            Require(((StackPanel)reopened.FindName("LastOpenedProjectPanel")).Visibility == Visibility.Visible &&
                ((TextBox)reopened.FindName("LastOpenedProjectPath")).Text == f.Project.ActivePath &&
                Get(reopened, "_readyProject") is null && Get(reopened, "_pendingAccessCode") is null &&
                !((Button)reopened.FindName("OpenUnityButton")).IsEnabled,
                "A fresh Launcher must find the exact folder without resurrecting session access or a stale launch.");
        }
        finally { reopened.Close(); }
        Require(File.ReadAllBytes(saved).SequenceEqual(before), "Opening the new revision changed the earlier Scene.");
        var earlier = (TextBlock)f.Window.FindName("EarlierProjectsText");
        WaitUntil(() => earlier.Visibility == Visibility.Visible, pump, "The earlier version was not mentioned.");
        Require(earlier.Text.Contains("1.0 GB") && earlier.Text.Contains("'3-aaaaaaaaaaaa'") &&
            ((Button)f.Window.FindName("OpenEarlierProjectsButton")).Visibility == Visibility.Visible, earlier.Text);
    }
}
