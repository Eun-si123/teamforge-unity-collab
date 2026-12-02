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

    private async void SelectRecoveryVersion_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !_runtimeReady || _receiving || _previewOperation is not null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        var attempted = false;
        try
        {
            var root = RequireManagedRoot();
            var dialog = new TransitionInspectionDialog(TransitionInspectionMode.SelectVersion) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.ReceiptRequest is not { } request ||
                !IsCurrentUnityOperation(operation)) return;
            var fields = new Dictionary<string, object?>
            {
                ["managedRoot"] = root, ["stateRoot"] = _userPaths.StateDirectory, ["challenge"] = request.Challenge,
            };
            StatusText.Text = "Checking both retained versions and the signed Host decision…";
            var preview = await bridge.SendRequestAsync("preview_transition_selection", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            var review = RecoverySelectionReview.FromResponse(preview, request);
            if (MessageBox.Show(this, review.Summary + "\n\nI confirm all other writers are stopped, I checked the current decision directly with the Host, and I want to select this exact version.",
                "Confirm offline recovery selection", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes || !IsCurrentUnityOperation(operation) ||
                !ReferenceEquals(bridge, _bridge))
            {
                if (IsCurrentUnityOperation(operation)) StatusText.Text = "Recovery selection declined.";
                return;
            }
            fields["review"] = review.ApprovedReview;
            fields["currentHostDecisionAttested"] = true;
            fields["allWritersStoppedAttested"] = true;
            // Any uncertain outcome may have changed the durable pointer. Retire
            // all prior launch/preview state before this operation releases UI.
            attempted = true;
            StatusText.Text = "Rechecking the exact recovery decision before selection…";
            var result = await bridge.SendRequestAsync("select_transition_version", fields, operation.Token);
            if (!IsCurrentUnityOperation(operation) || !ReferenceEquals(bridge, _bridge)) return;
            StatusText.Text = review.ValidateResult(result);
            AppendDiagnostic("transition_selection_reviewed");
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or BridgeException or OperationCanceledException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            StatusText.Text = "Recovery selection could not complete or be confirmed. Keep Unity closed, preserve both versions and inspect the recovery state with your Host.";
            AppendDiagnostic("transition_selection_unavailable");
        }
        finally
        {
            if (attempted && !_closing)
            {
                // Invalidation cancels the completed operation but must occur
                // before FinishUnityOperation enables any launch action again.
                InvalidateReadyProject();
                InviteTextBox.Clear();
                ClearFailure();
            }
            FinishUnityOperation(operation);
        }
    }

    private void HostRecovery_Click(object sender,RoutedEventArgs e)
    {
        if(!_runtimeReady||_bridge is null||_previewOperation is not null)return;
        var operation=BeginUnityOperation();
        if(operation is null)return;
        HostRecoveryWindow? dialog=null;
        try
        {
            var pins=new RuntimeTrustPins(RuntimePins.ManifestSha256,RuntimePins.LoaderSha256,"0.5.1",1,
                "backend/project-peer/src/guest-orchestrator-cli.mjs");
            dialog=new HostRecoveryWindow(pins,operation.Token){Owner=this};
            using var registration=operation.Token.Register(()=>Dispatcher.BeginInvoke(new Action(()=>dialog.RequestClose())));
            dialog.ShowDialog();
        }
        catch(Exception ex) when(ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException)
        {
            if(!_closing)StatusText.Text="Host recovery window could not open safely.";
        }
        finally
        {
            if(dialog is not null&&(dialog.FinalizationAttempted||dialog.CleanupUncertain)&&!_closing)
            {
                InvalidateReadyProject();
                InviteTextBox.Clear();
                ClearFailure();
                StatusText.Text=dialog.CleanupUncertain?"Host recovery worker exit is uncertain. Keep writers stopped and inspect the recovery state.":"Host recovery was attempted. Use fresh verified startup and invites after checking recovery state.";
            }
            FinishUnityOperation(operation);
        }
    }
}
