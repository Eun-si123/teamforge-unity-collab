using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

internal sealed class HostPackageInstallDialog : Window
{
    private readonly string _packageRoot;
    private readonly HostPackagePin _pin;
    private readonly Button _choose = new() { Content = Of("Choose Unity project…") };
    private readonly Button _install = new() { Content = Of("Install TeamForge"), IsEnabled = false };
    private readonly Button _cancel = new() { Content = Of("Close") };
    private readonly TextBox _project = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _review = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Height = 10, Visibility = Visibility.Collapsed };
    private HostInstallPlan? _plan;
    private CancellationTokenSource? _operation;

    internal HostPackageInstallDialog(string packageRoot, HostPackagePin pin)
    {
        _packageRoot = packageRoot;
        _pin = pin;
        Title = Of("Set up a Host project");
        Width = 650;
        SizeToContent = SizeToContent.Height;
        MinWidth = 480;
        MaxHeight = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock { Text = Of("Install the verified TeamForge package in an existing Unity project. Close Unity for that project first. Your existing assets and package dependency files will not be replaced."), TextWrapping = TextWrapping.Wrap });
        _choose.Margin = new Thickness(0, 14, 0, 6);
        _choose.HorizontalAlignment = HorizontalAlignment.Left;
        root.Children.Add(_choose);
        _project.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_project);
        _review.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_review);
        root.Children.Add(_progress);
        _status.Margin = new Thickness(0, 8, 0, 10);
        root.Children.Add(_status);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _install.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(_install);
        buttons.Children.Add(_cancel);
        root.Children.Add(buttons);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _choose.Click += async (_, _) =>
        {
            if (_operation is not null) return;
            var dialog = new OpenFolderDialog { Title = Of("Choose Unity project…"), Multiselect = false, AddToRecent = false };
            if (dialog.ShowDialog(this) == true) await ReviewAsync(dialog.FolderName);
        };
        _install.Click += async (_, _) => await InstallReviewedAsync();
        _cancel.Click += (_, _) => { if (_operation is { } active) RequestCancellation(active); else Close(); };
        Closing += (_, e) =>
        {
            if (_operation is not { } active) return;
            e.Cancel = true;
            RequestCancellation(active);
        };
    }

    internal bool CanInstall => _install.IsEnabled;
    internal string Status => _status.Text;

    internal async Task ReviewAsync(string project)
    {
        if (_operation is not null) return;
        _plan = null;
        _project.Text = project;
        _review.Text = "";
        var operation = Begin(Of("Checking the release package and selected project…"));
        try
        {
            _plan = await HostPackageInstall.PrepareAsync(_packageRoot, _pin, project, operation.Token);
            _project.Text = _plan.Project;
            _review.Text = T($"Unity {_plan.UnityVersion} · {_pin.ProductVersion} · {_plan.PackageBytes / 1048576d:N1} MiB",
                $"Unity {_plan.UnityVersion} · TeamForge {_pin.ProductVersion} · {_plan.PackageBytes / 1048576d:N1} MiB")
                + Environment.NewLine + _plan.Destination;
            _status.Text = _plan.AlreadyInstalled
                ? Of("This exact TeamForge package is already installed. No files were changed.")
                : Of("Ready to install. Select Install TeamForge to add the package.");
        }
        catch (OperationCanceledException) { _status.Text = Of("Review canceled. No files were changed."); }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            _status.Text = T($"Could not review installation: {Of(exception.Message)}", $"설치를 확인하지 못했습니다: {Of(exception.Message)}");
        }
        finally { Finish(operation); }
    }

    internal async Task InstallReviewedAsync()
    {
        if (_operation is not null || _plan is not { AlreadyInstalled: false } plan) return;
        _plan = null;
        var operation = Begin(Of("Verifying and preparing installation…"));
        try
        {
            var progress = new Progress<long>(copied =>
            {
                if (!ReferenceEquals(_operation, operation) || operation.IsCancellationRequested) return;
                _progress.IsIndeterminate = false;
                _progress.Value = 100d * copied / plan.PackageBytes;
                _status.Text = copied < plan.PackageBytes
                    ? T($"Copying {copied / 1048576d:N1} / {plan.PackageBytes / 1048576d:N1} MiB", $"{copied / 1048576d:N1} / {plan.PackageBytes / 1048576d:N1} MiB 복사 중")
                    : Of("All bytes copied. Checking the package before committing…");
            });
            var result = await HostPackageInstall.InstallAsync(plan, progress, operation.Token);
            _status.Text = result.Warning is null
                ? Of("TeamForge was installed and the package verified. Open the project normally in Unity, then use TeamForge Home.")
                : Of(result.Warning);
        }
        catch (OperationCanceledException) { _status.Text = Of("Installation canceled before committing the package. You can review the project again."); }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            _status.Text = T($"Installation stopped: {Of(exception.Message)}", $"설치를 중지했습니다: {Of(exception.Message)}");
        }
        finally { Finish(operation); }
    }

    private CancellationTokenSource Begin(string status)
    {
        var operation = new CancellationTokenSource();
        _operation = operation;
        _choose.IsEnabled = _install.IsEnabled = false;
        _cancel.Content = Of("Cancel");
        _progress.Value = 0;
        _progress.IsIndeterminate = true;
        _progress.Visibility = Visibility.Visible;
        _status.Text = status;
        return operation;
    }

    private void Finish(CancellationTokenSource operation)
    {
        _operation = null;
        operation.Dispose();
        _choose.IsEnabled = true;
        _install.IsEnabled = _plan is { AlreadyInstalled: false };
        _cancel.Content = Of("Close");
        _progress.Visibility = Visibility.Collapsed;
    }

    private void RequestCancellation(CancellationTokenSource operation)
    {
        operation.Cancel();
        _status.Text = Of("Cancellation requested. Waiting for the operation to finish safely…");
    }

    private static bool IsExpectedFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException;
}
