using Microsoft.Win32;
using System.IO;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private async void CreateRecoveryCopy_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !_runtimeReady || _receiving || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        var creationRequested = false;
        try
        {
            var root = RequireManagedRoot();
            var dialog = new TransitionInspectionDialog(TransitionInspectionMode.Copy) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Request is not { } request ||
                dialog.TargetSide is not { } side || !IsCurrentUnityOperation(operation)) return;
            var folder = new OpenFolderDialog
            {
                Title = "Choose an existing folder outside the original project for a separate recovery copy",
                Multiselect = false,
            };
            if (folder.ShowDialog(this) != true || !IsCurrentUnityOperation(operation)) return;
            var parent = DestinationPolicy.ValidateManagedRoot(folder.FolderName, AppContext.BaseDirectory);
            if (!Directory.Exists(parent)) throw new InvalidDataException("Choose an existing recovery folder.");
            var fields = request.BridgeFields(root, _userPaths.StateDirectory);
            fields["recoveryParent"] = parent;
            fields["targetSide"] = side;
            StatusText.Text = "Verifying cached signed files for review. No copy has been created…";
            var preview = await bridge.SendRequestAsync("preview_recovery_copy", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            var review = RecoveryCopyReview.FromResponse(preview, request, side);
            if (MessageBox.Show(this, review.Summary + $"\n\nCreate a new folder under:\n{parent}?",
                "Review separate recovery copy", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes || !IsCurrentUnityOperation(operation))
            {
                if (IsCurrentUnityOperation(operation)) StatusText.Text = "Recovery copy declined. No files were changed.";
                return;
            }
            fields["review"] = review.ApprovedSummary;
            creationRequested = true;
            StatusText.Text = "Creating separate signed recovery copy. Keep Unity closed until the operation completes…";
            var result = await bridge.SendRequestAsync("create_recovery_copy", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            StatusText.Text = review.DescribeResult(result, parent);
            AppendDiagnostic("recovery_copy_response_received");
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or BridgeException or OperationCanceledException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            StatusText.Text = creationRequested
                ? "Recovery copy could not be confirmed. Keep the original files and inspect the chosen destination for a partial copy before retrying."
                : "Recovery copy review could not complete. No copy was requested. Keep existing files.";
            AppendDiagnostic("recovery_copy_unavailable");
        }
        finally { FinishUnityOperation(operation); }
    }
}
