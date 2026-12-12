using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

internal sealed class SavedWorkRevisionDialog : Window
{
    internal SavedWorkRevisionChoice? SelectedRevision { get; private set; }
    internal bool BrowseRequested { get; private set; }

    internal SavedWorkRevisionDialog(SavedWorkRevisionList revisions)
    {
        Title = "Choose saved work to recover";
        Width = 630;
        Height = 430;
        MinWidth = 440;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(20) };
        var description = new TextBlock
        {
            Text = revisions.Revisions.Count == 0
                ? "No verified older revisions were found in this Projects folder."
                : "Choose the older saved project and the current approved revision it will be compared with.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(description, Dock.Top);
        root.Children.Add(description);
        if (revisions.Unavailable > 0 || revisions.Omitted > 0)
        {
            var notice = new TextBlock
            {
                Text = $"Unavailable entries: {revisions.Unavailable:N0}. Omitted by response size: {revisions.Omitted:N0}. You can browse for a retained folder instead.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            };
            DockPanel.SetDock(notice, Dock.Top);
            root.Children.Add(notice);
        }
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        var list = new ListBox { ItemsSource = revisions.Revisions, DisplayMemberPath = nameof(SavedWorkRevisionChoice.DisplayName) };
        var choose = new Button { Content = "Choose revision", IsEnabled = false, IsDefault = true, Margin = new Thickness(4), Padding = new Thickness(9, 5, 9, 5) };
        var browse = new Button { Content = "Browse for folder…", Margin = new Thickness(4), Padding = new Thickness(9, 5, 9, 5) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(4), Padding = new Thickness(9, 5, 9, 5) };
        list.SelectionChanged += (_, _) => choose.IsEnabled = list.SelectedItem is SavedWorkRevisionChoice;
        choose.Click += (_, _) =>
        {
            if (list.SelectedItem is not SavedWorkRevisionChoice row) return;
            SelectedRevision = row;
            DialogResult = true;
        };
        browse.Click += (_, _) => { BrowseRequested = true; DialogResult = true; };
        buttons.Children.Add(choose);
        buttons.Children.Add(browse);
        buttons.Children.Add(cancel);
        root.Children.Add(list);
        Content = root;
    }
}
