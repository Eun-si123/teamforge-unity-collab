using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher;
using TeamForge.Launcher.Core;

internal static partial class UnityLaunchTests
{
    private const string HoldSignedOfflineChild = "TEAMFORGE_UI_HOLD_SIGNED_OFFLINE_CHILD";
    // This test deliberately holds the real final launch callback until a
    // separately running full receiver reaches its activation boundary. The
    // production callback has no test wait; the child is a real Windows test
    // process, not Unity and never an existing user's project.
    public static void ConcurrentSignedGuestLaunch(Action pump)
    {
        using var f = new Fixture(pump, useTestChild: true);
        var root = Path.Combine(f.OwnedRoot, "concurrent");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../signed-guest-launch.mjs"));
        var receiveInfo = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        receiveInfo.ArgumentList.Add(script);
        receiveInfo.ArgumentList.Add(root);
        receiveInfo.ArgumentList.Add("--concurrent");
        EnvironmentPolicy.Scrub(receiveInfo.Environment);
        using var receiver = Process.Start(receiveInfo) ?? throw new InvalidOperationException("Concurrent receiver did not start.");
        // Drain stderr without exposing receipt paths or inputs in diagnostics.
        var errors = receiver.StandardError.ReadToEndAsync();
        Process? ownedChild = null;
        StreamReader? childOutput = null;
        StreamWriter? childInput = null;
        BridgeClient? bridge = null;
        try
        {
            Require(ReadLine(receiver.StandardOutput) == "Guest received signed revision 1 and saved a local Scene change.", "Actual signed A receive missing.");
            Require(ReadLine(receiver.StandardOutput) == "RACE_READY", "Receiver did not prepare B.");
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "race-before.json")));
            var a = receipt.RootElement.GetProperty("earlier");
            var activeA = a.GetProperty("activePath").GetString()!;
            var activeB = receipt.RootElement.GetProperty("activeB").GetString()!;
            var projects = Path.Combine(root, "Guest 작업");
            var state = Path.Combine(root, "state");
            var uuid = a.GetProperty("projectUuid").GetString()!;
            var metadata = Path.Combine(projects, uuid, "metadata");
            var pointer = Path.Combine(metadata, "current.json");
            var marker = Path.Combine(metadata, "startup-" + Path.GetFileName(activeA) + ".lock");
            var activation = Path.Combine(metadata, "activation.lock");
            var saved = a.GetProperty("saved").GetString()!;
            var handoff = a.GetProperty("result").GetProperty("handoffPath").GetString()!;
            var handoffBytes = File.ReadAllBytes(handoff);
            var before = File.ReadAllBytes(pointer);
            var paths = new LauncherUserPaths(projects, state, Path.Combine(state, "state.json"));
            var store = new LauncherStateStore(paths);
            store.Save(store.Load() with { LastOpenedProjectPath = activeA });
            Set(f.Window, "_userPaths", paths);
            Set(f.Window, "_stateStore", store);
            Set(f.Window, "_readyProject", null);
            Set(f.Window, "_readyResult", null);
            Set(f.Window, "_existingVerifiedProject", null);
            Set(f.Window, "_pendingAccessCode", null);
            Set(f.Window, "_runtimeReady", true);
            bridge = StartRememberedBridge();
            Set(f.Window, "_bridge", bridge);
            f.UseNativeLaunchLease = true;
            f.FindEditor = (version, _) =>
            {
                Require(version == Version, "Unexpected signed A Editor.");
                return Task.FromResult<VerifiedUnityEditor?>(f.Editor);
            };
            f.PrepareExisting = (project, _) => f.Prepare(project);
            typeof(MainWindow).GetMethod("ShowLastOpenedProject", Private)!.Invoke(f.Window, new object[] { activeA });
            typeof(MainWindow).GetMethod("UpdateButtons", Private)!.Invoke(f.Window, null);
            var open = (Button)f.Window.FindName("OpenRememberedProjectButton");
            var status = (TextBlock)f.Window.FindName("LastOpenedProjectMessage");
            void Click()
            {
                Require(open.IsEnabled, "Remembered current open must be available without an invite.");
                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitUntil(() => Get(f.Window, "_unityOperation") is null, pump, "Native remembered launch did not finish.");
            }
            f.Install(info =>
            {
                Require(f.Starts == 1 && !f.TokenSeen && File.Exists(marker), "Actual start must reserve exact A before invocation.");
                info.Environment[ExpectedProject] = info.ArgumentList[1];
                info.Environment[ExpectedOfflineFiles] = JsonSerializer.Serialize(
                    new[] { "projectUuid", "descriptorHash", "manifestHash", "editHash", "metaHash" }
                        .ToDictionary(key => key, key => a.GetProperty(key).GetString()));
                info.Environment[HoldSignedOfflineChild] = "1";
                info.RedirectStandardInput = true;
                info.RedirectStandardOutput = true;
                info.CreateNoWindow = true;
                var child = Process.Start(info) ?? throw new InvalidOperationException("Actual owned fixture child did not start.");
                try
                {
                    ownedChild = Process.GetProcessById(child.Id);
                    // Open the independent observation handle while the gated
                    // child is alive. The production observer may dispose its
                    // own handle before this test reads the exact exit code.
                    _ = ownedChild.SafeHandle;
                    childOutput = child.StandardOutput;
                    childInput = child.StandardInput;
                    Require(ReadLine(childOutput) == "CHILD_READY", "A child did not verify actual local bytes and no join credentials.");
                    Send(receiver, "ATTEMPT");
                    Require(ReadLine(receiver.StandardOutput) == "RACE_BLOCKED", "Actual B receiver did not reach/refuse while native start callback held the lease.");
                    Require(File.ReadAllBytes(pointer).SequenceEqual(before) && !Directory.Exists(activeB) && !ownedChild.HasExited,
                        "B must not commit or start a different copy during A launch.");
                    return child;
                }
                catch { child.Dispose(); throw; }
            });
            Click();
            Require(f.Starts == 1 && ownedChild is { HasExited: false } && File.Exists(marker) && !File.Exists(activation) &&
                status.Text.Contains(LauncherLanguage.T("No session invitation", "세션 참가 초대")),
                "Actual callback must release the short activation lease, with the exact live child reservation still held.");
            var startupBytes = File.ReadAllBytes(marker);
            Click(); // Same A while its real child is still starting: no duplicate.
            Require(f.Starts == 1 && File.ReadAllBytes(marker).SequenceEqual(startupBytes), "Second remembered A replaced a live startup receipt.");
            Send(receiver, "RETRY");
            Require(ReadLine(receiver.StandardOutput) == "RACE_COMMITTED", "B retry did not commit after the short Launcher lease released.");
            Require(ReadLine(receiver.StandardOutput) == "Guest reviewed a moved Scene and a separate Scene edit, then reopened B through a fresh Guest. Both local edits and the moved Scene metadata survived.", "B signed result verification missing.");
            Require(receiver.WaitForExit(30000) && receiver.ExitCode == 0, "Receiver failed after B commit.");
            using var complete = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "receipt.json")));
            var b = complete.RootElement.GetProperty("approved");
            using var current = JsonDocument.Parse(File.ReadAllBytes(pointer));
            Require(current.RootElement.GetProperty("baselineRevision").GetInt32() == 2 &&
                current.RootElement.GetProperty("manifestHash").GetString() == b.GetProperty("manifestHash").GetString() &&
                current.RootElement.GetProperty("descriptorHash").GetString() == b.GetProperty("descriptorHash").GetString() &&
                b.GetProperty("activePath").GetString() == activeB && ownedChild is { HasExited: false } &&
                File.ReadAllBytes(marker).SequenceEqual(startupBytes) && File.ReadAllBytes(handoff).SequenceEqual(handoffBytes) &&
                Hash(File.ReadAllBytes(saved)) == a.GetProperty("editHash").GetString() &&
                new[] { "SourceAssetDB", "ArtifactDB", "Artifacts/asset" }.All(file =>
                    File.ReadAllText(Path.Combine(activeA, "Library", file)) == "fixture A " + file) &&
                !Directory.Exists(Path.Combine(activeB, "Library")),
                "B commit must preserve A identity, live startup receipt, cached data and handoff.");
            Click();
            Require(f.Starts == 1 && store.Load().LastOpenedProjectPath == activeA && store.Load().LastOpenedRetainedProjectPath is null,
                "Stale generic A must neither launch B nor rewrite either receipt after B was received.");
            childInput!.WriteLine("VERIFY"); childInput.Flush();
            Require(ReadLine(childOutput!) == "CHILD_UNCHANGED", "A child did not independently verify the same copy after B activation.");
            Require(ownedChild!.WaitForExit(10000) && ownedChild.ExitCode == OfflineFilesVerified, "A child did not close normally.");
            WaitUntil(() => !File.Exists(marker), pump, "Exact observed child receipt did not retire after normal exit.");
            Console.WriteLine("WPF_CONCURRENT_SIGNED: A starts once, B fails while the native commit is held, B retry commits while A lives, A bytes/cache retained, exact child exit retires receipt.");
        }
        finally
        {
            if (ownedChild is not null)
            {
                using (ownedChild) if (!ownedChild.HasExited) { ownedChild.Kill(entireProcessTree: true); ownedChild.WaitForExit(10000); }
            }
            if (!receiver.HasExited) { receiver.Kill(entireProcessTree: true); receiver.WaitForExit(10000); }
            _ = errors.GetAwaiter().GetResult();
            if (bridge is not null)
            {
                f.Wait(bridge.DisposeAsync().AsTask());
                Set(f.Window, "_bridge", null);
            }
            pump();
        }

        static string? ReadLine(StreamReader input) => input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(120)).GetAwaiter().GetResult();
        static void Send(Process child, string command) { child.StandardInput.WriteLine(command); child.StandardInput.Flush(); }
    }
}
