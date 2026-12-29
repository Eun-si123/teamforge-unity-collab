using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

// What a window's layout says, in the language of LauncherLanguage.
internal static class LauncherTexts
{
    // Right after InitializeComponent, so before anything else is shown there.
    internal static void Apply(DependencyObject root)
    {
        if (!LauncherLanguage.IsKorean) return;
        switch (root)
        {
            case Window window:
                window.Title = LauncherLanguage.Of(window.Title);
                break;
            case TextBlock text when !string.IsNullOrEmpty(text.Text):
                text.Text = LauncherLanguage.Of(text.Text);
                break;
            case HeaderedContentControl { Header: string header } headed:
                headed.Header = LauncherLanguage.Of(header);
                break;
            case ContentControl { Content: string content } control:
                control.Content = LauncherLanguage.Of(content);
                break;
        }
        if (root is FrameworkElement { ToolTip: string tip } element) element.ToolTip = LauncherLanguage.Of(tip);
        if (AutomationProperties.GetName(root) is { Length: > 0 } name) AutomationProperties.SetName(root, LauncherLanguage.Of(name));
        foreach (var child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject item) Apply(item);
    }
}
