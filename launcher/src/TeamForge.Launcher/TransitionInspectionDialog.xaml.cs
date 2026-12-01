using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public enum TransitionInspectionMode { Inspect, Copy, ReviewVersions, Receipt, SelectVersion }

public partial class TransitionInspectionDialog : Window
{
    public TransitionInspectionRequest? Request { get; private set; }

    public string? TargetSide { get; private set; }
    public ReconciliationReceiptRequest? ReceiptRequest { get; private set; }
    private readonly TransitionInspectionMode _mode;
    private readonly bool _chooseVersion;

    public TransitionInspectionDialog(TransitionInspectionMode mode = TransitionInspectionMode.Inspect)
    {
        InitializeComponent();
        _mode = mode;
        _chooseVersion = mode is TransitionInspectionMode.Copy or TransitionInspectionMode.ReviewVersions;
        if (mode is TransitionInspectionMode.Receipt or TransitionInspectionMode.SelectVersion)
        {
            Title = HeadingText.Text = "Review signed Host recovery round";
            InstructionsText.Text = "Save and close Unity and stop other project writers. Paste the exact signed Host round. The enrolled local key can sign a receipt only when the selected saved version matches.";
            if (mode == TransitionInspectionMode.SelectVersion)
            {
                Title = HeadingText.Text = "Select a retained recovery version";
                InstructionsText.Text = "Save and close Unity and stop other project writers. Paste the exact signed Host round. Verify both retained versions and confirm the current decision with your Host before selecting. Both versions will be retained.";
            }
            RequestBox.MaxLength = ReconciliationReceiptRequest.MaximumInputCharacters;
            InspectButton.Content = "Verify Host round";
            return;
        }
        if (!_chooseVersion) return;
        if (mode == TransitionInspectionMode.ReviewVersions)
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
            if (_mode is TransitionInspectionMode.Receipt or TransitionInspectionMode.SelectVersion)
                ReceiptRequest = ReconciliationReceiptRequest.Parse(RequestBox.Text);
            else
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
