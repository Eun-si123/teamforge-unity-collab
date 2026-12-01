using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class TransitionInspectionDialog : Window
{
    public TransitionInspectionRequest? Request { get; private set; }

    public string? TargetSide { get; private set; }
    private readonly bool _chooseVersion;

    public TransitionInspectionDialog(bool copyMode = false, bool reviewVersions = false)
    {
        InitializeComponent();
        _chooseVersion = copyMode || reviewVersions;
        if (!_chooseVersion) return;
        if (reviewVersions)
        {
            Title = HeadingText.Text = "Review retained project versions";
            InstructionsText.Text = "Save and close Unity and stop other project writers. Paste the Host's exact transition request. Both retained versions will be checked without selecting or modifying either.";
            VersionLabel.Text = "Signed version to review";
            CopyOptions.Visibility = Visibility.Visible;
            InspectButton.Content = "Verify retained versions";
            return;
        }
        Title = HeadingText.Text = "Create separate recovery copy";
        InstructionsText.Text = "Save and close Unity and stop other project writers. Paste the Host's exact transition request. Choose a signed version; local edits remain in the original project.";
        CopyOptions.Visibility = Visibility.Visible;
        InspectButton.Content = "Review signed copy";
    }

    private void Inspect_Click(object sender, RoutedEventArgs e)
    {
        if (StoppedCheckBox.IsChecked != true)
        {
            ErrorText.Text = "Save and close Unity and stop other project writers before inspection.";
            return;
        }
        if (_chooseVersion && TargetSideBox.SelectedIndex is not (0 or 1))
        {
            ErrorText.Text = "Choose the previous or candidate signed version.";
            return;
        }
        try
        {
            TargetSide = _chooseVersion ? (TargetSideBox.SelectedIndex == 0 ? "previous" : "candidate") : null;
            Request = TransitionInspectionRequest.Parse(RequestBox.Text);
            RequestBox.Clear();
            DialogResult = true;
        }
        catch (InvalidDataException)
        {
            ErrorText.Text = "The request is invalid. Ask the Host for the exact recovery inspection request.";
        }
    }
}
