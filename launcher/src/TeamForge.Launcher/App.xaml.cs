using System.Windows;
using System.Windows.Threading;
using System.Text.Json;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class App : Application
{
    private readonly string _instanceScope;
    private readonly Func<Window> _createMainWindow;
    private LauncherInstanceGate? _instanceGate;
    private LauncherStartupWindow? _startupWindow;
    private DispatcherOperation? _startupOperation;
    private bool _startupCancelled;

    public App() : this("Guest-v1", static () => new MainWindow()) { }

    internal App(string instanceScope, Func<Window> createMainWindow)
    {
        ArgumentNullException.ThrowIfNull(createMainWindow);
        _instanceScope = instanceScope;
        _createMainWindow = createMainWindow;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 1 && string.Equals(e.Args[0], "--self-test-runtime", StringComparison.Ordinal))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var exitCode = await RunRuntimeSelfTestAsync();
            Shutdown(exitCode);
            return;
        }

        if (e.Args.Length == 1 && string.Equals(e.Args[0], "--self-test-host-package", StringComparison.Ordinal))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await RunHostPackageSelfTestAsync());
            return;
        }

        if (e.Args.Length != 0)
        {
            Shutdown(64);
            return;
        }

        try
        {
            _instanceGate = new LauncherInstanceGate(_instanceScope);
            if (!_instanceGate.TryAcquire())
            {
                // Rapid clicks should focus the existing first process,
                // including when it is still showing its startup window.
                _instanceGate.RequestActivation();
                Shutdown();
                return;
            }

            _instanceGate.ListenForActivation(() =>
            {
                if (!Dispatcher.HasShutdownStarted)
                {
                    _ = Dispatcher.BeginInvoke(new Action(ActivateRunningWindow), DispatcherPriority.Normal);
                }
            });

            // Render a small first window before loading the full MainWindow
            // and validating the bundled Runtime.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _startupWindow = new LauncherStartupWindow();
            _startupWindow.Closed += StartupWindowClosed;
            MainWindow = _startupWindow;
            _startupWindow.Show();
            _startupOperation = Dispatcher.BeginInvoke(new Action(OpenMainWindow), DispatcherPriority.Background);
        }
        catch (Exception exception) when (exception is InvalidOperationException or
                                         UnauthorizedAccessException or System.IO.IOException or
                                         System.Threading.WaitHandleCannotBeOpenedException)
        {
            MessageBox.Show(Of("TeamForge could not initialize its Launcher. Close any stuck TeamForge process and try again."),
                "TeamForge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
        }
    }

    private void OpenMainWindow()
    {
        _startupOperation = null;
        if (_startupCancelled || Dispatcher.HasShutdownStarted) return;
        try
        {
            var window = _createMainWindow();
            // Construction can dispatch more work; cancellation must still win.
            if (_startupCancelled || Dispatcher.HasShutdownStarted)
            {
                window.Close();
                return;
            }
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
            var startup = _startupWindow;
            _startupWindow = null;
            if (startup is not null)
            {
                // This close completes promotion, rather than cancelling it.
                startup.Closed -= StartupWindowClosed;
                startup.Close();
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(T("TeamForge could not open its Launcher window (" + exception.GetType().Name + "). Try starting TeamForge again.",
                    "TeamForge 창을 열지 못했습니다 (" + exception.GetType().Name + "). 다시 열어 보세요."),
                "TeamForge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
        }
    }

    private void StartupWindowClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _startupWindow)) return;
        _startupWindow = null;
        _startupCancelled = true;
        _startupOperation?.Abort();
        _startupOperation = null;
        Shutdown();
    }

    private void ActivateRunningWindow()
    {
        if (_startupCancelled || Dispatcher.HasShutdownStarted) return;
        var owner = MainWindow ?? _startupWindow;
        if (owner is null or MainWindow { IsClosing: true }) return;
        if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
        var target = ResolveActivationTarget(owner);
        if (target is null) return;
        if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
        if (ReferenceEquals(target, owner)) target.Show();
        target.Activate();
    }

    internal static Window? ResolveActivationTarget(Window owner) => owner switch
    {
        MainWindow { IsClosing: true } => null,
        MainWindow { VisibleHostSetup: { } setup } => setup,
        MainWindow { VisibleProjectUpdateReview: { } review } => review,
        _ => owner,
    };

    protected override void OnExit(ExitEventArgs e)
    {
        _startupCancelled = true;
        _startupOperation?.Abort();
        _startupOperation = null;
        _instanceGate?.Dispose();
        _instanceGate = null;
        base.OnExit(e);
    }

    // Release verification calls the shipped executable, not a separate parser
    // or the source file used to generate its trust pin. Read-only; no project writes.
    private static async Task<int> RunHostPackageSelfTestAsync()
    {
        try
        {
            var pin = PackagedHostSetup.Pin;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await HostPackageInventory.VerifyAsync(PackagedHostSetup.PackageRoot, pin.InventoryPath,
                pin.Sha256, pin.Size, pin.ProductVersion, timeout.Token);
            Console.Out.WriteLine("{\"ok\":true,\"code\":\"host_package_verified\"}");
            return 0;
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or JsonException or ArgumentException or InvalidOperationException or OperationCanceledException)
        {
            Console.Out.WriteLine("{\"ok\":false,\"code\":\"host_package_invalid\"}");
            return 2;
        }
    }

    private static async Task<int> RunRuntimeSelfTestAsync()
    {
        try
        {
            var pins = new RuntimeTrustPins(
                RuntimePins.ManifestSha256,
                RuntimePins.LoaderSha256,
                "0.5.1",
                1,
                "backend/project-peer/src/guest-orchestrator-cli.mjs");
            var runtime = await RuntimeLayoutVerifier.VerifyAsync(AppContext.BaseDirectory, pins);
            await using var bridge = BridgeClient.Start(runtime);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = await bridge.SendRequestAsync("health", cancellationToken: timeout.Token);
            if (result.ValueKind != JsonValueKind.Object)
            {
                Console.Out.WriteLine("{\"ok\":false,\"code\":\"runtime_health_invalid\"}");
                return 3;
            }

            if (!RuntimeHealthContract.IsReady(result, pins.ExpectedProductVersion))
            {
                Console.Out.WriteLine("{\"ok\":false,\"code\":\"runtime_not_ready\"}");
                return 4;
            }

            Console.Out.WriteLine("{\"ok\":true,\"code\":\"runtime_self_test_passed\"}");
            return 0;
        }
        catch
        {
            Console.Out.WriteLine("{\"ok\":false,\"code\":\"runtime_self_test_failed\"}");
            return 2;
        }
    }

}
