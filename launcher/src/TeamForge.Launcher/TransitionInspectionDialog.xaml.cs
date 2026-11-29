using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class TransitionInspectionDialog : Window
{
    public TransitionInspectionRequest? Request { get; private set; }

    public string? TargetSide { get; private set; }
    private readonly bool _copyMode;

    public TransitionInspectionDialog(bool copyMode = false)
    {
        InitializeComponent();
        _copyMode = copyMode;
        if (!copyMode) return;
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
        if (_copyMode && TargetSideBox.SelectedIndex is not (0 or 1))
        {
            ErrorText.Text = "Choose the previous or candidate signed version.";
            return;
        }
        try
        {
            TargetSide = _copyMode ? (TargetSideBox.SelectedIndex == 0 ? "previous" : "candidate") : null;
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
