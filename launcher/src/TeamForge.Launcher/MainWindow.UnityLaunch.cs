using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class MainWindow
{
    private readonly UnityLaunchOperations _unityLaunchOperations = UnityLaunchOperations.Production;
    private object _unityProjectContext = new();
    private UnityLaunchOperation? _unityOperation;

    private async void ChooseUnity_Click(object sender, RoutedEventArgs e)
    {
        if (!CanMutateRecovery) return;
        var context = _unityProjectContext;
        var requiredUnityVersion = _readyProject?.UnityVersion ?? _existingVerifiedProject?.UnityVersion;
        if (string.IsNullOrWhiteSpace(requiredUnityVersion))
        {
            StatusText.Text = Of("Receive the verified project before selecting Unity.");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = T($"Select Unity {requiredUnityVersion}", $"Unity {requiredUnityVersion} 선택"),
            Filter = "Unity Editor (Unity.exe)|Unity.exe",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true || !CanMutateRecovery || !ReferenceEquals(context, _unityProjectContext)) return;
        await VerifyChosenUnityEditorAsync(dialog.FileName, requiredUnityVersion);
    }

    private void SetChosenUnityEditor(VerifiedUnityEditor? editor)
    {
        _explicitlyVerifiedEditor = editor;
        UnityEditorTextBox.Text = editor?.ExecutablePath ?? string.Empty;
        ReadyEditorText.Text = _readyProject is null ? string.Empty : editor is null
            ? Of("TeamForge will check the default Unity Hub location. To use another installation, select Unity.exe.")
            : T("Verified Editor", "확인한 Unity") + $"  ·  {editor.ExecutablePath}";
    }

    private async Task VerifyChosenUnityEditorAsync(string editorPath, string requiredUnityVersion)
    {
        var operation = BeginUnityOperation();
        if (operation is null) return;
        try
        {
            StatusText.Text = T($"Verifying Unity {requiredUnityVersion}…", $"Unity {requiredUnityVersion}이(가) 맞는지 확인하는 중…");
            var editor = await _unityLaunchOperations.VerifyEditor(editorPath, requiredUnityVersion, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            SetChosenUnityEditor(editor);
            StatusText.Text = Of("Exact Unity Editor verified. You can open the project now.");
            _diagnosticContext = _diagnosticContext with { UnityVersion = requiredUnityVersion, Operation = "unity_editor_verified" };
            AppendDiagnostic($"unity_editor_verified: {requiredUnityVersion}");
            ClearFailure();
            if (_readyProject is null && _existingVerifiedProject is not null)
            {
                // The verified Editor resolves only the executable problem.
                // The previous Active still needs an explicit offline open.
                _offerExistingRecovery = true;
                StatusText.Text = Of("Exact Unity Editor verified. Open the existing verified project without joining the failed session.");
                UpdateExistingRecoveryAction();
            }
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            SetChosenUnityEditor(null);
            _diagnosticContext = _diagnosticContext with { UnityVersion = requiredUnityVersion };
            var status = DescribeManualEditorVerificationFailure(exception, requiredUnityVersion);
            ShowFailure(status.Message, status.Code, exception.Message);
        }
        finally { FinishUnityOperation(operation); }
    }

    private static (string Message, string Code) DescribeManualEditorVerificationFailure(
        Exception exception, string requiredUnityVersion) => exception switch
    {
        TimeoutException => (T($"Unity {requiredUnityVersion} could not be verified in time.", $"Unity {requiredUnityVersion}인지 제때 확인하지 못했습니다."), "unity_version_probe_timeout"),
        UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } =>
            (Of("Windows denied access to the selected Unity Editor. Choose an accessible Unity.exe."), "unity_executable_unavailable"),
        IOException or Win32Exception or InvalidOperationException =>
            (Of("Windows could not open or inspect the selected Unity Editor. Choose an accessible Unity.exe and try again."),
                "unity_executable_unavailable"),
        _ => (T($"The selected executable could not be verified as Unity {requiredUnityVersion}. Choose its exact Unity.exe.",
            $"고른 파일은 Unity {requiredUnityVersion}이(가) 아닌 것 같습니다. 그 버전의 Unity.exe를 고르세요."),
            "unity_version_mismatch"),
    };

    private async void OpenUnity_Click(object sender, RoutedEventArgs e) => await TryOpenUnityAsync();
    private async void OpenExistingProjectRecovery_Click(object sender, RoutedEventArgs e) => await TryOpenExistingProjectAsync();

    // Unity itself would refuse, after the access code and the received project were given away.
    private bool IsAlreadyOpen(string activePath)
    {
        if (!UnityLaunchPolicy.IsOpenInUnity(activePath)) return false;
        ShowFailure(Of("Close the Unity that has this project open first."), "project_already_open", "Temp/UnityLockfile is in use.");
        return true;
    }

    // A receipt is only a local path, never a reusable launch or join capability.
    // Keep it separate from the expiring ready project and access code.
    private void ShowLastOpenedProject(string canonicalActivePath)
    {
        LastOpenedProjectPath.Text = canonicalActivePath;
        LastOpenedProjectMessage.Text = string.Empty;
        LastOpenedProjectPanel.Visibility = Visibility.Visible;
    }

    private void RememberLastOpenedProject(string canonicalActivePath)
    {
        ShowLastOpenedProject(canonicalActivePath);
        try
        {
            _stateStore.Save(_stateStore.Load() with { LastOpenedProjectPath = canonicalActivePath });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // A preference write must not turn an already started Unity into a failed launch.
            LastOpenedProjectMessage.Text = Of("TeamForge could not remember this folder for the next Launcher session. Copy the path before closing.");
        }
    }

    private void ShowLastOpenedRetainedProject(string canonicalActivePath)
    {
        LastOpenedRetainedProjectPath.Text = canonicalActivePath;
        LastOpenedRetainedProjectMessage.Text = string.Empty;
        LastOpenedRetainedProjectPanel.Visibility = Visibility.Visible;
    }

    private void RememberLastOpenedRetainedProject(string canonicalActivePath)
    {
        ShowLastOpenedRetainedProject(canonicalActivePath);
        try
        {
            _stateStore.Save(_stateStore.Load() with { LastOpenedRetainedProjectPath = canonicalActivePath });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            LastOpenedRetainedProjectMessage.Text = Of("TeamForge could not remember this folder for the next Launcher session. Copy the path before closing.");
        }
    }

    // This is a location receipt only. An unresolved process or its marker
    // cannot be declared gone from a remembered path, a restart, or a timer.
    private void ShowStartupCheck(string canonicalActivePath)
    {
        StartupCheckPath.Text = canonicalActivePath;
        StartupCheckMessage.Text = string.Empty;
        StartupCheckPanel.Visibility = Visibility.Visible;
        UpdateSavedWorkRecoveryActions();
    }

    private void RememberStartupCheck(string canonicalActivePath)
    {
        ShowStartupCheck(canonicalActivePath);
        try { _stateStore.Save(_stateStore.Load() with { UnconfirmedStartupPath = canonicalActivePath }); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { StartupCheckMessage.Text = Of("TeamForge could not remember this folder for the next Launcher session. Copy the path before closing."); }
    }

    private void UpdateStartupCheckAfterLaunch(GuestLaunchCommit commit, string canonicalActivePath)
    {
        if (!commit.RecoveryRecorded) RememberStartupCheck(canonicalActivePath);
        else if (string.Equals(StartupCheckPath.Text, canonicalActivePath, StringComparison.OrdinalIgnoreCase))
            ForgetStartupCheck();
    }

    private void ForgetStartupCheck()
    {
        try
        {
            // Clear only this local reminder. Never edit a startup record or
            // touch the project merely because the user hides its path.
            _stateStore.Save(_stateStore.Load() with { UnconfirmedStartupPath = null });
            StartupCheckPath.Text = string.Empty;
            StartupCheckMessage.Text = string.Empty;
            StartupCheckPanel.Visibility = Visibility.Collapsed;
            UpdateSavedWorkRecoveryActions();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { StartupCheckMessage.Text = Of("The reminder could not be removed. The startup record was not changed."); }
    }

    private void ShowStartupCheckFolder_Click(object sender, RoutedEventArgs e) =>
        ShowOpenedProjectFolder(StartupCheckPath.Text, StartupCheckMessage);

    private void HideStartupCheck_Click(object sender, RoutedEventArgs e)
    {
        if (CanMutateRecovery) ForgetStartupCheck();
    }

    private async void OpenRememberedProject_Click(object sender, RoutedEventArgs e)
    {
        var bridge = _bridge;
        if (bridge is null || !OpenRememberedProjectButton.IsEnabled || !CanMutateRecovery ||
            _previewOperation is not null || _savedWorkRecoveryRunning) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        try
        {
            var committed = await UnityLaunchPolicy.CommitRememberedWindowsAsync(LastOpenedProjectPath.Text, _userPaths.StateDirectory,
                (root, state, active, prepare, token) => _unityLaunchOperations.InspectLocal(bridge, root, state, active, false, prepare, token),
                async (version, token) =>
                {
                    var editor = await _unityLaunchOperations.FindEditor(version, token);
                    if (editor is not null || !IsCurrentUnityOperation(operation)) return editor;
                    var dialog = new OpenFileDialog { Title = T($"Select Unity {version}", $"Unity {version} 선택"),
                        Filter = "Unity Editor (Unity.exe)|Unity.exe", CheckFileExists = true };
                    if (dialog.ShowDialog(this) != true || !IsCurrentUnityOperation(operation)) return null;
                    return await _unityLaunchOperations.VerifyEditor(dialog.FileName, version, token);
                }, _unityLaunchOperations.PrepareExisting, _unityLaunchOperations.AcquireLaunchLease,
                _unityLaunchOperations.StartProcess, operation.Token);
            if (committed is null) return;
            ObserveGuestLaunch(committed);
            if (!IsCurrentUnityOperation(operation)) return;
            UpdateStartupCheckAfterLaunch(committed, LastOpenedProjectPath.Text);
            LastOpenedProjectMessage.Text = T("Unity started for the local copy. No session invitation was sent.",
                "이 로컬 프로젝트로 Unity를 시작했습니다. 런처는 세션 참가 초대를 전달하지 않았습니다.") + RecoveryReceiptNotice(committed);
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (GuestStartupOutcomeUnknownException)
        {
            if (IsCurrentUnityOperation(operation))
            {
                RememberStartupCheck(LastOpenedProjectPath.Text);
                LastOpenedProjectMessage.Text = UnknownStartupMessage();
            }
        }
        catch (GuestStartupBlockedException)
        {
            if (IsCurrentUnityOperation(operation))
            {
                RememberStartupCheck(LastOpenedProjectPath.Text);
                LastOpenedProjectMessage.Text = BlockedStartupMessage();
            }
        }
        catch (Exception ex) when (ex is BridgeException or IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException or Win32Exception or ArgumentException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            LastOpenedProjectMessage.Text = T("Couldn't safely open that local copy. Show the remembered folder if it still exists, find the moved folder yourself, or receive the current project with a fresh invite.",
                "이 로컬 사본을 안전하게 열 수 없습니다. 기억된 폴더가 남아 있다면 확인하고, 옮겼다면 직접 찾거나 새 초대로 현재 프로젝트를 받으세요.");
            AppendDiagnostic("remembered_local_open_failed");
        }
        finally { FinishUnityOperation(operation); }
    }

    private void ShowLastOpenedProject_Click(object sender, RoutedEventArgs e) =>
        ShowOpenedProjectFolder(LastOpenedProjectPath.Text, LastOpenedProjectMessage);

    private void ShowLastOpenedRetainedProject_Click(object sender, RoutedEventArgs e) =>
        ShowOpenedProjectFolder(LastOpenedRetainedProjectPath.Text, LastOpenedRetainedProjectMessage);

    private void ShowOpenedProjectFolder(string path, TextBlock message)
    {
        if (_closing || string.IsNullOrEmpty(path)) return;
        if (!Directory.Exists(path))
        {
            message.Text = Of("The last project folder is no longer available at this location.");
            return;
        }
        try
        {
            // Navigate Explorer to a folder; do not shell-execute the project path.
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!Path.IsPathFullyQualified(windows)) throw new InvalidOperationException("Windows directory unavailable.");
            var info = new ProcessStartInfo(Path.Combine(windows, "explorer.exe"))
            { UseShellExecute = false };
            info.ArgumentList.Add(path);
            using var explorer = Process.Start(info);
            message.Text = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            message.Text = Of("Windows could not show the project folder. You can copy its path instead.");
        }
    }

    private async Task TryOpenExistingProjectAsync()
    {
        if (_closing || _receiving || _unityOperation is not null) return;
        var source = _existingVerifiedProject;
        if (source is null)
        {
            ShowFailure(Of("No previously verified project is available to open."), "existing_active_unavailable",
                "The last inspected managed root did not expose a validated current Active.");
            return;
        }
        var operation = BeginUnityOperation();
        if (operation is null) return;
        var selectedEditor = _explicitlyVerifiedEditor;
        try
        {
            StatusText.Text = Of("Checking the existing local project before opening Unity…");
            var existing = await _unityLaunchOperations.ValidateExisting(source, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            if (IsAlreadyOpen(existing.ActivePath)) return;
            var (descriptor, _) = await UnityLaunchPolicy.InspectSelectedRevisionAsync(existing,
                token => _unityLaunchOperations.InspectLocal(_bridge, existing.ProjectsRoot, _userPaths.StateDirectory,
                    existing.ActivePath, true, true, token), operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            var editor = selectedEditor ?? await FindVerifiedUnityEditorAsync(existing.UnityVersion, operation, existingProject: true);
            if (!IsCurrentUnityOperation(operation) || editor is null) return;
            StatusText.Text = Of("Preparing the existing project without joining the session…");
            var preparedPath = await _unityLaunchOperations.PrepareExisting(existing, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            var (committed, isCurrent) = await UnityLaunchPolicy.CommitExistingWindowsAsync(existing, _userPaths.StateDirectory,
                descriptor, editor, preparedPath,
                token => _unityLaunchOperations.InspectLocal(_bridge, existing.ProjectsRoot, _userPaths.StateDirectory,
                    existing.ActivePath, true, false, token), _unityLaunchOperations.AcquireLaunchLease,
                _unityLaunchOperations.StartProcess, operation.Token);
            ObserveGuestLaunch(committed);
            if (!IsCurrentUnityOperation(operation)) return;
            if (isCurrent) RememberLastOpenedProject(existing.ActivePath);
            else RememberLastOpenedRetainedProject(existing.ActivePath);
            UpdateStartupCheckAfterLaunch(committed, existing.ActivePath);
            ClearPendingAccessCode();
            StatusText.Text = T($"Unity {existing.UnityVersion} started for the existing verified project. Wait for Unity to finish loading. This launch does not join the failed session.",
                $"Unity {existing.UnityVersion}을(를) 켰습니다. 이미 받은 Project가 다 열릴 때까지 기다리세요. 세션에는 참가하지 않습니다.") + RecoveryReceiptNotice(committed);
            _diagnosticContext = _diagnosticContext with { Operation = "existing_active_opened", StableErrorCode = "none" };
            AppendDiagnostic("existing_verified_active_open_started");
            ClearFailure();
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (GuestStartupOutcomeUnknownException)
        {
            if (IsCurrentUnityOperation(operation))
            {
                ClearPendingAccessCode();
                // A possible offline start does not replace either confirmed receipt.
                RememberStartupCheck(source.ActivePath);
                ShowFailure(UnknownStartupMessage(), "unity_startup_unknown", UnknownStartupMessage());
            }
        }
        catch (GuestStartupBlockedException)
        {
            if (IsCurrentUnityOperation(operation))
            {
                ClearPendingAccessCode();
                RememberStartupCheck(source.ActivePath);
                ShowFailure(BlockedStartupMessage(), "unity_startup_unresolved", BlockedStartupMessage());
            }
        }
        catch (Exception exception) when (exception is BridgeException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            var status = exception is ExecutionAliasUnavailableException
                ? exception.Message
                : "Unity could not open the existing verified project safely.";
            ShowFailure(status, "unity_open_failed", exception.Message);
        }
        finally { FinishUnityOperation(operation); }
    }

    private async Task TryOpenUnityAsync()
    {
        var source = _readyProject;
        var result = _readyResult;
        if (source is null || result is null) return;
        var operation = BeginUnityOperation();
        if (operation is null) return;
        var selectedEditor = _explicitlyVerifiedEditor;
        VerifiedActiveProject? sourceProject = null;
        VerifiedActiveProject? launchProject = null;
        var started = false;
        var startupOutcomeUnknown = false;
        try
        {
            StatusText.Text = Of("Checking the received project before opening Unity…");
            sourceProject = await _unityLaunchOperations.ValidateActive(
                source.ProjectsRoot, _userPaths.StateDirectory, result.Value, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            if (IsAlreadyOpen(sourceProject.ActivePath)) return;
            var editor = selectedEditor ?? await FindVerifiedUnityEditorAsync(sourceProject.UnityVersion, operation, existingProject: false);
            if (!IsCurrentUnityOperation(operation) || editor is null) return;
            StatusText.Text = Of("Preparing the received project for Unity…");
            // A short existing Node lock preflight may reclaim only a
            // recognized stale Node owner, before the one-shot handoff is
            // refreshed/retired. It never gives permission to start.
            await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(sourceProject, operation.Token);
            try
            {
                await _unityLaunchOperations.InspectLocal(_bridge, sourceProject.ProjectsRoot, _userPaths.StateDirectory,
                    sourceProject.ActivePath, false, true, operation.Token);
            }
            catch (BridgeException)
            {
                await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(sourceProject, operation.Token);
                throw;
            }
            if (!IsCurrentUnityOperation(operation)) return;
            launchProject = await _unityLaunchOperations.RefreshHandoff(sourceProject, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            var preparedPath = await _unityLaunchOperations.PrepareActive(launchProject, operation.Token);
            if (!IsCurrentUnityOperation(operation)) return;
            var committed = await UnityLaunchPolicy.CommitOnlineWindowsAsync(launchProject, editor, preparedPath,
                _pendingAccessCode, token => _unityLaunchOperations.InspectLocal(_bridge, launchProject.ProjectsRoot,
                    _userPaths.StateDirectory, launchProject.ActivePath, false, false, token),
                _unityLaunchOperations.AcquireLaunchLease, _unityLaunchOperations.StartProcess, operation.Token);
            started = true;
            ObserveGuestLaunch(committed);
            if (!IsCurrentUnityOperation(operation)) return;
            var openedVersion = sourceProject.UnityVersion;
            ClearPendingAccessCode();
            InvalidateReadyProject();
            RememberLastOpenedProject(launchProject.ActivePath);
            UpdateStartupCheckAfterLaunch(committed, launchProject.ActivePath);
            StatusText.Text = T($"Unity {openedVersion} started for the verified project. Wait for Unity to finish loading, then check the collaboration connection in TeamForge Home.",
                $"Unity {openedVersion}을(를) 켰습니다. 다 불러올 때까지 기다린 뒤, TeamForge 창에서 협업이 연결됐는지 확인하세요.") + RecoveryReceiptNotice(committed);
            _diagnosticContext = _diagnosticContext with { Operation = "unity_open_started", StableErrorCode = "none" };
            AppendDiagnostic("unity_open_started");
            ClearFailure();
        }
        catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { }
        catch (SupersededOnlineProjectException exception) when (sourceProject is not null)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            ClearPendingAccessCode();
            VerifiedExistingProject? offline = null;
            try
            {
                offline = await UnityLaunchPolicy.ValidateExistingActiveAsync(sourceProject.ProjectsRoot,
                    sourceProject.ActivePath, sourceProject.UnityVersion, sourceProject.ProjectUuid,
                    sourceProject.BaselineRevision, sourceProject.ManifestSha256, operation.Token);
            }
            catch (OperationCanceledException) when (!IsCurrentUnityOperation(operation)) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Failure to reverify the older folder removes the offline offer;
                // it cannot allow the stale online launch to resume.
            }
            if (!IsCurrentUnityOperation(operation)) return;
            InvalidateReadyProject();
            _existingVerifiedProject = offline;
            _diagnosticContext = _diagnosticContext with
            {
                PreviousVerifiedActiveAvailable = offline is not null,
                ActivePath = offline?.ActivePath ?? string.Empty,
                ActiveRevision = offline?.BaselineRevision ?? 0,
                UnityVersion = sourceProject.UnityVersion,
            };
            ShowFailure(Of("This project is no longer the current version. Receive it again to join online."),
                "guest_online_project_superseded", exception.Message);
        }
        catch (BridgeException exception) when (launchProject is null && exception.Code == "activation_busy")
        {
            if (IsCurrentUnityOperation(operation))
                ShowFailure(T("Another activation is in progress. Wait briefly and open Unity again.",
                    "다른 프로젝트 활성화가 진행 중입니다. 잠시 후 Unity를 다시 여세요."), "activation_busy", exception.UserMessage);
        }
        catch (GuestStartupOutcomeUnknownException)
        {
            // A child might already consume this handoff. Retain it, but
            // retire ready state and access-code copies; never start again.
            startupOutcomeUnknown = true;
            if (!IsCurrentUnityOperation(operation)) return;
            ClearPendingAccessCode();
            InvalidateReadyProject();
            if (launchProject is not null) RememberStartupCheck(launchProject.ActivePath);
            ShowFailure(UnknownStartupMessage(), "unity_startup_unknown", UnknownStartupMessage());
        }
        catch (GuestStartupBlockedException)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            // No new Process.Start was called. Only this attempt's verified
            // refreshed handoff may be retired by the existing finally block.
            ClearPendingAccessCode();
            InvalidateReadyProject();
            if (launchProject is not null) RememberStartupCheck(launchProject.ActivePath);
            ShowFailure(BlockedStartupMessage(), "unity_startup_unresolved", BlockedStartupMessage());
        }
        catch (Exception exception) when (exception is BridgeException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            if (!IsCurrentUnityOperation(operation)) return;
            try
            {
                // Redact with the still-live secret first, then retire it
                // before displaying or recording the failure.
                var safeDetail = DiagnosticHistory.Redact(exception.Message, _pendingAccessCode, AccessCodeBox.Password);
                ClearPendingAccessCode();
                InvalidateReadyProject();
                var status = exception is ExecutionAliasUnavailableException
                    ? safeDetail
                    : "Unity could not open the verified Active project safely. Receive it again before retrying.";
                ShowFailure(status, "unity_open_failed", safeDetail);
            }
            finally
            {
                // Keep fail-closed cleanup even if failure presentation throws.
                ClearPendingAccessCode();
                InvalidateReadyProject();
            }
        }
        finally
        {
            try
            {
                if (!started && !startupOutcomeUnknown && launchProject is not null) UnityLaunchPolicy.DeleteRefreshedHandoff(launchProject);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Cleanup is scoped to this task's verified refresh. Do not erase
                // a replacement context to present an old task's cleanup error.
                AppendDiagnostic("unity_handoff_cleanup_warning");
                if (IsCurrentUnityOperation(operation))
                {
                    try
                    {
                        var safeDetail = DiagnosticHistory.Redact(exception.Message, _pendingAccessCode, AccessCodeBox.Password);
                        ClearPendingAccessCode();
                        InvalidateReadyProject();
                        ShowFailure(Of("Unity handoff cleanup could not complete safely. Receive the project again."),
                            "unity_open_failed", safeDetail);
                    }
                    finally
                    {
                        // Never retain credentials when the recovery UI fails.
                        ClearPendingAccessCode();
                        InvalidateReadyProject();
                    }
                }
            }
            finally { FinishUnityOperation(operation); }
        }
    }

    private static string UnknownStartupMessage() => T(
        "Unity may already be starting. The project and startup record were kept; check the existing Unity window, do not start the same copy again.",
        "Unity가 이미 시작 중일 수 있습니다. 프로젝트와 시작 기록은 보존했습니다. 기존 Unity 창을 확인하고 같은 사본을 다시 열지 마세요.");

    private static string BlockedStartupMessage() => T(
        "No new Unity was started. TeamForge could not confirm that the previous startup ended. Check the existing Unity window and the project folder below.",
        "새 Unity를 실행하지 않았습니다. 이전 시작이 끝났는지 확인하지 못했습니다. 기존 Unity 창과 아래 Project 폴더를 확인하세요.");

    private static string RecoveryReceiptNotice(GuestLaunchCommit commit) => commit.RecoveryRecorded ? string.Empty : T(
        " The startup recovery record could not be confirmed.", " 시작 복구 기록을 확인하지 못했습니다.");

    private void ObserveGuestLaunch(GuestLaunchCommit commit)
    {
        if (commit.RetireAfterExit is null) { commit.Process.Dispose(); return; }
        _ = RetireWhenExitedAsync(commit);
    }

    private async Task RetireWhenExitedAsync(GuestLaunchCommit commit)
    {
        using var process = commit.Process;
        try
        {
            await process.WaitForExitAsync();
            commit.RetireAfterExit!();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or Win32Exception)
        {
            // A busy/unknown reservation remains protected for next launch.
            if (!_closing) AppendDiagnostic("unity_startup_receipt_retirement_deferred");
        }
    }

    private async Task<VerifiedUnityEditor?> FindVerifiedUnityEditorAsync(
        string version, UnityLaunchOperation operation, bool existingProject)
    {
        try
        {
            StatusText.Text = T($"Checking for Unity {version}…", $"Unity {version}을(를) 찾는 중…");
            var editor = await _unityLaunchOperations.FindEditor(version, operation.Token);
            if (editor is null && IsCurrentUnityOperation(operation)) ShowMissingUnityEditor(version);
            return editor;
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidDataException or Win32Exception or
            UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            if (!IsCurrentUnityOperation(operation)) return null;
            // No launch preparation has begun; preserve the verified project
            // and offer manual choice instead of treating this as a failed launch.
            _diagnosticContext = _diagnosticContext with { UnityVersion = version };
            var project = existingProject ? "existing verified project" : "received project";
            ShowFailure(T($"The standard Unity Editor could not be verified. Choose its exact Unity.exe to open the {project}.",
                "설치된 Unity를 확인하지 못했습니다. 맞는 버전의 Unity.exe를 직접 골라 Project를 여세요."),
                "unity_executable_unavailable", exception.Message);
            return null;
        }
    }

    private void ShowMissingUnityEditor(string version)
    {
        _diagnosticContext = _diagnosticContext with { UnityVersion = version };
        ShowFailure(Of("Unity version is not installed or cannot be found."), "unity_editor_missing",
            $"Expected Unity executable: {UnityLaunchPolicy.FindStandardEditor(version)}");
        AppendDiagnostic($"unity_editor_missing: {version}");
    }

    private UnityLaunchOperation? BeginUnityOperation()
    {
        if (!CanMutateRecovery) return null;
        var operation = new UnityLaunchOperation(_unityProjectContext);
        _unityOperation = operation;
        UpdateButtons();
        return operation;
    }

    private bool IsCurrentUnityOperation(UnityLaunchOperation operation) =>
        !_closing && ReferenceEquals(operation.Context, _unityProjectContext) && !operation.Token.IsCancellationRequested;

    private void FinishUnityOperation(UnityLaunchOperation operation)
    {
        if (ReferenceEquals(_unityOperation, operation)) _unityOperation = null;
        operation.Dispose();
        operation.Completion.TrySetResult(true);
        UpdateButtons();
    }

    private sealed class UnityLaunchOperation(object context) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        public object Context { get; } = context;
        public CancellationToken Token => _cancellation.Token;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Cancel() => _cancellation.Cancel();
        public void Dispose() => _cancellation.Dispose();
    }

    // Private asynchronous stage seams: production always uses the existing Core
    // policies. Tests gate completion/probe/start without a public injection API.
    private sealed record UnityLaunchOperations(
        Func<string, string, JsonElement, CancellationToken, Task<VerifiedActiveProject>> ValidateActive,
        Func<VerifiedExistingProject, CancellationToken, Task<VerifiedExistingProject>> ValidateExisting,
        Func<string, CancellationToken, Task<VerifiedUnityEditor?>> FindEditor,
        Func<string, string, CancellationToken, Task<VerifiedUnityEditor>> VerifyEditor,
        Func<VerifiedActiveProject, CancellationToken, Task<VerifiedActiveProject>> RefreshHandoff,
        Func<VerifiedActiveProject, CancellationToken, Task<PreparedUnityLaunchPath>> PrepareActive,
        Func<VerifiedExistingProject, CancellationToken, Task<PreparedUnityLaunchPath>> PrepareExisting,
        Func<ProcessStartInfo, Process?> StartProcess,
        Func<BridgeClient?, string, string, string, bool, bool, CancellationToken, Task<JsonElement>> InspectLocal,
        Func<VerifiedExistingProject, string, IGuestLaunchLease> AcquireLaunchLease)
    {
        public static UnityLaunchOperations Production { get; } = new(
            (projects, state, result, token) => UnityLaunchPolicy.ValidateActiveResultAsync(projects, state, result, token),
            (project, token) => UnityLaunchPolicy.ValidateExistingActiveAsync(project.ProjectsRoot,
                project.ActivePath, project.UnityVersion, project.ProjectUuid,
                project.BaselineRevision, project.ManifestSha256, token),
            FindEditorAsync,
            (path, version, token) => UnityLaunchPolicy.VerifyEditorAsync(path, version, token),
            async (project, token) =>
            {
                await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(project, token);
                return await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(project, cancellationToken: token);
            },
            async (project, token) =>
            {
                var prepared = await UnityPathStrategy.PrepareAsync(project);
                await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(project, token);
                return prepared;
            },
            (project, _) => UnityPathStrategy.PrepareAsync(project),
            Process.Start, InspectLocalAsync, WindowsPrivateStorage.AcquireGuestLaunchLease);

        private static Task<JsonElement> InspectLocalAsync(BridgeClient? bridge, string root, string state, string active,
            bool retained, bool prepare, CancellationToken token)
        {
            if (bridge is null) throw new InvalidOperationException("The local Guest runtime is unavailable.");
            var values = new Dictionary<string, object?> { ["managedRoot"] = root, ["stateRoot"] = state, ["activePath"] = active };
            if (prepare) values["allowRetained"] = retained;
            var command = prepare ? "prepare_local_launch" : retained ? "inspect_local_revision" : "inspect_local_active";
            return bridge.SendRequestAsync(command, values, token, finishStartedFrameOnCancellation: !prepare);
        }

        private static async Task<VerifiedUnityEditor?> FindEditorAsync(string version, CancellationToken token)
        {
            var path = UnityLaunchPolicy.FindStandardEditor(version);
            return string.IsNullOrEmpty(path) || !File.Exists(path)
                ? null
                : await UnityLaunchPolicy.VerifyEditorAsync(path, version, token);
        }
    }
}
