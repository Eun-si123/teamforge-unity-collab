using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

internal sealed class SavedWorkReviewDialog : Window
{
    internal SavedWorkReviewTarget? SelectedTarget { get; private set; }

    internal SavedWorkReviewDialog(SavedWorkRecoveryResult result, string summary)
    {
        Title = Of("Review recovered work");
        Width = 680;
        Height = 530;
        MinWidth = 430;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(20) };
        var introduction = new TextBlock
        {
            Text = result.ReviewGuideAvailable
                ? Of("Start with recovery-review.txt in the review folder. It lists related conflict paths and where to find the preserved work. Neither project was overwritten.")
                : Of("Start with recovery-review.json in the review folder. Neither project was overwritten."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(introduction, Dock.Top);
        root.Children.Add(introduction);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        void AddFolderButton(string label, SavedWorkReviewTarget target, bool enabled = true)
        {
            var button = new Button { Content = label, IsEnabled = enabled, Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(4) };
            button.Click += (_, _) => { SelectedTarget = target; DialogResult = true; };
            buttons.Children.Add(button);
        }
        AddFolderButton(Of("Open review folder"), SavedWorkReviewTarget.Review);
        AddFolderButton(Of("Open candidate folder"), SavedWorkReviewTarget.Candidate);
        AddFolderButton(Of("Open preserved files"), SavedWorkReviewTarget.Preserved, result.HasPreservedFiles);
        buttons.Children.Add(new Button { Content = Of("Close"), IsCancel = true, IsDefault = true,
            Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(4) });

        var details = new TextBlock
        {
            Text = summary + "\n\n" + result.DirectoryPath,
            TextWrapping = TextWrapping.Wrap,
        };
        root.Children.Add(new ScrollViewer
        {
            Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        Content = root;
    }
}
