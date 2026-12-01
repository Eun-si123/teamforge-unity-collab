using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private async void InspectTransition_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !_runtimeReady || _receiving || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        try
        {
            var root = RequireManagedRoot();
            var dialog = new TransitionInspectionDialog { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Request is not { } request ||
                !IsCurrentUnityOperation(operation)) return;
            // A diagnostic must not be treated as a verified receive or handoff.
            StatusText.Text = "Inspecting saved files without changing the selected project…";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var response = await bridge.SendRequestAsync("inspect_transition",
                request.BridgeFields(root, _userPaths.StateDirectory), timeout.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            var presentation = TransitionInspectionPresentation.FromResponse(response, request);
            StatusText.Text = presentation.Summary;
            AppendDiagnostic("transition_inspection_completed");
            if (MessageBox.Show(this, presentation.Summary + "\n\nCopy this unsigned observation to share with your Host?",
                "Saved project inspection", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes &&
                IsCurrentUnityOperation(operation))
                Clipboard.SetText(presentation.PublicReport);
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or BridgeException or OperationCanceledException or COMException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            StatusText.Text = "Inspection or report copy could not complete. No repair was attempted. Keep existing files and ask the Host.";
            AppendDiagnostic("transition_inspection_unavailable");
        }
        finally { FinishUnityOperation(operation); }
    }

    private async void ReviewRetainedVersions_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !_runtimeReady || _receiving || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        try
        {
            var root = RequireManagedRoot();
            var dialog = new TransitionInspectionDialog(TransitionInspectionMode.ReviewVersions) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Request is not { } request ||
                dialog.TargetSide is not { } side || !IsCurrentUnityOperation(operation)) return;
            var fields = request.BridgeFields(root, _userPaths.StateDirectory);
            fields["targetSide"] = side;
            StatusText.Text = "Verifying both retained signed versions without changing the selected project…";
            var result = await bridge.SendRequestAsync("preview_transition_rebind", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            var review = RetainedVersionReview.FromResponse(result, request, side);
            StatusText.Text = review.Summary;
            AppendDiagnostic("retained_version_review_completed");
            MessageBox.Show(this, review.Summary, "Retained project versions",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or BridgeException or OperationCanceledException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            StatusText.Text = "Both versions could not be verified. Keep all existing files. If saved files differ, review a separate recovery copy with your Host. No version was selected.";
            AppendDiagnostic("retained_version_review_unavailable");
        }
        finally { FinishUnityOperation(operation); }
    }

    private async void ReviewReconciliationReceipt_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !_runtimeReady || _receiving || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        try
        {
            var root = RequireManagedRoot();
            var dialog = new TransitionInspectionDialog(TransitionInspectionMode.Receipt) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.ReceiptRequest is not { } request ||
                !IsCurrentUnityOperation(operation)) return;
            var fields = new Dictionary<string, object?>
            {
                ["managedRoot"] = root, ["stateRoot"] = _userPaths.StateDirectory, ["challenge"] = request.Challenge,
            };
            StatusText.Text = "Verifying the signed Host round and selected saved project…";
            var preview = await bridge.SendRequestAsync("preview_transition_receipt", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            var review = ReconciliationReceiptReview.FromResponse(preview, request);
            if (MessageBox.Show(this, review.Summary + "\n\nSign and copy this public receipt to share with the Host?",
                "Review signed recovery receipt", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes || !IsCurrentUnityOperation(operation) ||
                !ReferenceEquals(bridge, _bridge))
            {
                if (IsCurrentUnityOperation(operation)) StatusText.Text = "Receipt declined. No project was changed.";
                return;
            }
            fields["review"] = review.ApprovedReview;
            StatusText.Text = "Rechecking saved files before signing…";
            var result = await bridge.SendRequestAsync("sign_transition_receipt", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            Clipboard.SetText(review.ValidateAndSerializeReceipt(result));
            StatusText.Text = "Signed receipt copied. Share it with the Host for verification. Keep Unity closed until recovery is resolved.";
            AppendDiagnostic("transition_receipt_copied");
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or BridgeException or OperationCanceledException or COMException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            StatusText.Text = "Could not verify or copy a signed receipt. Keep existing files and request a fresh Host round if needed. No version was selected.";
            AppendDiagnostic("transition_receipt_unavailable");
        }
        finally { FinishUnityOperation(operation); }
    }
}
