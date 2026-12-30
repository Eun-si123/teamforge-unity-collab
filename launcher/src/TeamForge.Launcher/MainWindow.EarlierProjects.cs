using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private EarlierProjects? _earlierProjects;
    private CancellationTokenSource? _earlierProjectsLook;

    // What earlier versions of this Project take on the disk. Nothing waits for it.
    private async void ShowEarlierProjects(string? currentPath)
    {
        _earlierProjectsLook?.Cancel();
        var look = _earlierProjectsLook = new CancellationTokenSource();
        _earlierProjects = null;
        EarlierProjectsText.Visibility = OpenEarlierProjectsButton.Visibility = Visibility.Collapsed;
        if (currentPath is null) return;
        EarlierProjects? found;
        try { found = await Task.Run(() => EarlierProjects.Look(currentPath, look.Token)); }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException) { return; }
        if (_closing || look != _earlierProjectsLook || found is null) return;
        _earlierProjects = found;
        EarlierProjectsText.Text = found.Text;
        EarlierProjectsText.Visibility = OpenEarlierProjectsButton.Visibility = Visibility.Visible;
    }

    private void OpenEarlierProjects_Click(object sender, RoutedEventArgs e)
    {
        if (_earlierProjects is not { } earlier) return;
        try { using var folder = Process.Start(new ProcessStartInfo(earlier.Folder) { UseShellExecute = true }); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            StatusText.Text = Of("Windows could not open the folder of the earlier versions.");
        }
    }
}
