using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Host runtime is another process. This starts it, talks with it and ends it.
    public static partial class TeamForgeHostFlow
    {
        private static bool BridgeTokenMatches(Process bridge, string token) =>
            string.Equals(bridge.StartInfo.EnvironmentVariables[HostAuthenticationVariable] ?? string.Empty,
                token ?? string.Empty, StringComparison.Ordinal);

        private static void SetBridgeAuthentication(ProcessStartInfo start, string token)
        {
            // Empty settings must not accidentally inherit a stale parent token.
            if (string.IsNullOrEmpty(token)) start.EnvironmentVariables.Remove(HostAuthenticationVariable);
            else start.EnvironmentVariables[HostAuthenticationVariable] = token;
        }

        private static string CurrentEffectiveAuthenticationToken =>
            TeamForgeConnectionService.Settings.EffectiveAuthenticationToken ?? string.Empty;

        // A live bridge may only be reused while the effective token is exactly
        // the one it inherited at start. This is the single binding point used by
        // both the idle-rotation path and EnsureBridge itself.
        private static bool BridgeAuthenticationIsCurrent =>
            _bridge != null &&
            string.Equals(_bridgeAuthenticationToken ?? string.Empty, CurrentEffectiveAuthenticationToken,
                StringComparison.Ordinal);

        private static bool MatchesHostStartConfiguration(Process bridge) =>
            bridge != null && ReferenceEquals(_bridge, bridge) && !bridge.HasExited &&
            !_bridgeRetiring && BridgeAuthenticationIsCurrent;

        private static async Task EnsureBridgeForHostStartAsync()
        {
            var previous = _bridge;
            if (previous != null && !previous.HasExited && _bridgeResponseFailure != null)
                throw _bridgeResponseFailure;
            if (previous != null && !previous.HasExited &&
                (_bridgeRetiring || !BridgeAuthenticationIsCurrent ||
                 !BridgeTokenMatches(previous, CurrentEffectiveAuthenticationToken)))
            {
                if (_bridgeMayOwnChildren)
                    throw new InvalidOperationException("Host access configuration changed. Confirm Stop before restarting collaboration.");
                if (!_bridgeRetiring)
                {
                    _bridgeRetiring = true;
                    previous.StandardInput.Close();
                }
                // Await on the Editor context: an exit callback may retire
                // the old bridge while we yield. Never dispose a live bridge.
                var deadline = Stopwatch.StartNew();
                while (ReferenceEquals(_bridge, previous) && !previous.HasExited &&
                       deadline.ElapsedMilliseconds < 5000)
                {
                    await Task.Delay(50);
                }
                if (ReferenceEquals(_bridge, previous))
                {
                    if (!previous.HasExited)
                        throw new TimeoutException("Stopped Host bridge has not exited. Retry after it finishes.");
                    RetireBridge(previous);
                }
            }
            EnsureBridge();
        }

        private static void EnsureBridge()
        {
            if (_editorShuttingDown) throw new InvalidOperationException("Host Editor is shutting down.");
            if (_bridge != null && !_bridge.HasExited)
            {
                if (_bridgeResponseFailure != null) throw _bridgeResponseFailure;
                if (_bridgePipeSetupFailed)
                    throw new InvalidOperationException("Host bridge pipe setup failed; waiting for the owned process to exit.");
                if (_bridgeRetiring)
                    throw new InvalidOperationException("Host bridge is retiring; retry after it exits.");
                if (!BridgeAuthenticationIsCurrent)
                    throw new InvalidOperationException(
                        "Host access configuration changed. Confirm Stop before restarting collaboration.");
                return;
            }
            if (_bridge != null) RetireBridge(_bridge);
            var runtime = TeamForgeRuntimeDiscovery.Resolve();
            var start = new ProcessStartInfo
            {
                FileName = runtime.NodeExecutable,
                Arguments = Quote(runtime.BridgePath) + " --workspace-root " + Quote(runtime.WorkspaceRoot),
                WorkingDirectory = runtime.WorkspaceRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Node consumes and emits UTF-8 NDJSON; OS-default pipe encodings
                // can corrupt localized paths or invalidate the byte budget.
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            var token = CurrentEffectiveAuthenticationToken;
            SetBridgeAuthentication(start, token);
            start.EnvironmentVariables["TEAMFORGE_RUNTIME_KIND"] = runtime.RuntimeKind;
            var bridge = new Process { StartInfo = start, EnableRaisingEvents = true };
            var controlIdentity = new HostControlIdentity { Secret = CreateHostControlSecret() };
            lock (BridgeGate)
            {
                _bridge = bridge;
                _bridgeAuthenticationToken = token;
                _bridgePipeSetupFailed = false;
                _bridgeMayOwnChildren = false;
                _bridgeRetiring = false;
                _controlIdentity = controlIdentity;
                ClearStandardError();
            }
            PublishHostControlEnvironment(start);
            bridge.Exited += (_, __) => HandleBridgeExit(bridge);
            var started = false;
            try
            {
                if (!bridge.Start()) throw new InvalidOperationException("TeamForge Host orchestrator did not start.");
                started = true;
                _bridgeRuntime = runtime;
                _bridgeOutput = bridge.StandardOutput;
                _bridgeError = bridge.StandardError;
                var stdout = _bridgeOutput.BaseStream;
                var stderr = _bridgeError.BaseStream;
                _ = Task.Run(() => ReadBridgeResponsesAsync(bridge, stdout));
                _ = Task.Run(() => DrainBridgeDiagnosticsAsync(bridge, stderr));
            }
            catch
            {
                // A failed start has no owned process. If pipe setup failed
                // after start, retain ownership and request cooperative EOF.
                if (!started || bridge.HasExited) RetireBridge(bridge);
                else
                {
                    _bridgePipeSetupFailed = true;
                    CloseBridgeInput(bridge);
                }
                throw;
            }
        }

        private static async Task ReadBridgeResponsesAsync(Process bridge, Stream stream)
        {
            try
            {
                await TeamForgeHostBridgeOutput.ReadFramesAsync(stream, MaximumHostBridgeFrameBytes,
                    frame => HandleBridgeOutput(bridge, frame)).ConfigureAwait(false);
                lock (BridgeGate)
                {
                    if (!ReferenceEquals(_bridge, bridge) || _bridgeRetiring || bridge.HasExited) return;
                }
                HandleBridgeResponseFailure(bridge, "The Host runtime response stream closed unexpectedly.");
                return;
            }
            catch (Exception exception)
            {
                var detail = exception is DecoderFallbackException
                    ? "The Host runtime response contains invalid UTF-8."
                    : exception is InvalidDataException
                        ? exception.Message
                        : "The Host runtime response stream could not be read safely.";
                HandleBridgeResponseFailure(bridge, detail);
            }

            // The bridge can still finish owned-process cleanup and write its
            // diagnostics. Keep draining without queuing any further frames.
            try { await stream.CopyToAsync(Stream.Null, TeamForgeHostBridgeOutput.BufferBytes).ConfigureAwait(false); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static async Task DrainBridgeDiagnosticsAsync(Process bridge, Stream stream)
        {
            try
            {
                var buffer = new byte[TeamForgeHostBridgeOutput.BufferBytes];
                // A new operation can clear its earlier diagnostic notice.
                // Discard the bytes while still noticing subsequent output.
                while (await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) != 0)
                    HandleBridgeError(bridge);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static void HandleBridgeOutput(Process bridge, string line)
        {
            lock (BridgeGate)
            {
                if (ReferenceEquals(_bridge, bridge) && _bridgeResponseFailure == null) CompleteResponse(line);
            }
        }

        private static void HandleBridgeError(Process bridge)
        {
            lock (BridgeGate)
            {
                if (ReferenceEquals(_bridge, bridge)) _bridgeReportedStandardError = true;
            }
        }

        private static void HandleBridgeResponseFailure(Process bridge, string detail)
        {
            var failure = new TeamForgeRuntimeException(HostProtocolError, detail);
            lock (BridgeGate)
            {
                if (!ReferenceEquals(_bridge, bridge) || _bridgeResponseFailure != null) return;
                _bridgeResponseFailure = failure;
                _bridgeRetiring = true;
                FailBridgeRequests(failure);
            }

            // Closing stdin asks the same runtime to stop cooperatively. It
            // does not prove that the Seed stopped or authorize firewall cleanup.
            _unitySynchronizationContext?.Post(_ =>
            {
                if (!ReferenceEquals(_bridge, bridge)) return;
                CloseBridgeInput(bridge);
                if (!_editorShuttingDown && State == TeamForgeHostFlowState.Ready)
                    PresentHostTransportFailure(failure);
            }, null);
        }

        private static void PresentHostTransportFailure(TeamForgeRuntimeException failure)
        {
            var hadHostRun = State == TeamForgeHostFlowState.Ready || _bridgeMayOwnChildren;
            _collaborationInvite = string.Empty;
            _baselineRevision = 0;
            ForgetRetainedRuntimeRecord();
            _processOwnershipState = "owned_runtime_cleanup_unconfirmed";
            _healthIdentity = "host_runtime_unavailable";
            if (hadHostRun) TeamForgeConnectionService.Disconnect();
            var recovery = TeamForgeRecoveryUx.FromStableCode(failure.Code);
            SetState(TeamForgeHostFlowState.NeedsAction,
                $"{recovery.Title}\n{recovery.Message}\n\n{T("Code", "코드")}: {failure.Code}", failure.Code, failure.Message);
        }

        private static void FailBridgeRequests(Exception error = null)
        {
            error = error ?? new InvalidOperationException("Host orchestrator exited unexpectedly.");
            foreach (var pending in Pending)
                if (Pending.TryRemove(pending.Key, out var completion))
                    completion.TrySetException(error);
        }

        private static void HandleBridgeExit(Process bridge)
        {
            lock (BridgeGate)
            {
                if (!ReferenceEquals(_bridge, bridge)) return;
                FailBridgeRequests();
            }
            var context = _unitySynchronizationContext;
            context?.Post(_ => MarkUnexpectedBridgeExit(bridge), null);
        }

        // Called only for a confirmed exited process or a failed start.
        // Detach under the callback gate, then dispose outside it so pipe
        // cancellation cannot deadlock a callback waiting for this gate.
        private static void RetireBridge(Process bridge)
        {
            StreamReader output;
            StreamReader error;
            lock (BridgeGate)
            {
                if (!ReferenceEquals(_bridge, bridge)) return;
                _bridge = null;
                _bridgeAuthenticationToken = null;
                _bridgeRuntime = null;
                output = _bridgeOutput;
                error = _bridgeError;
                _bridgeOutput = null;
                _bridgeError = null;
                _bridgeResponseFailure = null;
                FailBridgeRequests();
            }
            try
            {
                // Process.Dispose does not own a caller-accessed StandardInput
                // writer on every runtime. Explicitly close it after exit.
                CloseBridgeInput(bridge);
                DisposeBridgeReader(output);
                DisposeBridgeReader(error);
            }
            finally { bridge.Dispose(); }
        }

        private static void CloseBridgeInput(Process bridge)
        {
            try { bridge.StandardInput.Close(); }
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }

        private static void DisposeBridgeReader(StreamReader reader)
        {
            try { reader?.Dispose(); }
            catch (IOException) { }
        }

        private static async Task<Response> SendAsync(string operation, Arguments arguments, int timeoutMilliseconds = 30000)
        {
            // After an Assembly Reload the only channel to the same owned runtime
            // is its authenticated control socket; it accepts health/snapshot/stop.
            if (_control != null) return await SendViaControlAsync(operation, arguments, timeoutMilliseconds);
            var requestId = Guid.NewGuid().ToString("N");
            var request = new Request { requestId = requestId, operation = operation, arguments = arguments };
            var json = JsonUtility.ToJson(request);
            // Oversized frames receive an empty requestId from Node by design.
            // Reject locally before registering a Pending response that cannot be matched.
            if (!HostRequestFitsBridgeFrameBudget(json))
            {
                throw new InvalidOperationException("Host bridge request exceeds the 1 MiB UTF-8 input limit.");
            }
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Process bridge;
            lock (BridgeGate)
            {
                if (_bridgeResponseFailure != null) throw _bridgeResponseFailure;
                bridge = _bridge;
                if (bridge == null || bridge.HasExited || _bridgeRetiring || _bridgePipeSetupFailed)
                {
                    if (operation == "stop")
                        throw new TeamForgeRuntimeException(HostStopUnconfirmed,
                            "The original Host runtime is unavailable to confirm Stop.");
                    throw new InvalidOperationException("Host orchestrator is unavailable.");
                }
                if (!Pending.TryAdd(requestId, completion)) throw new InvalidOperationException("Duplicate request ID.");
                // A timeout or failed commit does not prove the children stopped.
                if (operation == "commitHost") _bridgeMayOwnChildren = true;
            }
            try
            {
                bridge.StandardInput.WriteLine(json);
                bridge.StandardInput.Flush();
            }
            catch
            {
                Pending.TryRemove(requestId, out _);
                throw;
            }
            var timeout = Task.Delay(timeoutMilliseconds);
            var completed = await Task.WhenAny(completion.Task, timeout);
            if (completed == timeout)
            {
                Pending.TryRemove(requestId, out _);
                if (operation == "commitHost")
                    throw new TeamForgeRuntimeException(HostCommitReplyTimeout,
                        "The Editor stopped waiting for the Host start reply; the original runtime may still own the Coordinator or Seed.");
                throw new TimeoutException($"Host operation '{operation}' timed out.");
            }
            var response = JsonUtility.FromJson<Response>(await completion.Task);
            if (operation == "stop")
            {
                lock (BridgeGate)
                {
                    if (response?.operation != "stop" || !ReferenceEquals(_bridge, bridge) ||
                        _bridgeResponseFailure != null)
                        throw new TeamForgeRuntimeException(HostStopUnconfirmed,
                            "The original Host runtime did not confirm Stop.");
                    if (IsIdle(response)) _bridgeMayOwnChildren = false;
                }
            }
            return response;
        }

        internal static bool HostRequestFitsBridgeFrameBudget(string json)
        {
            return json != null && Encoding.UTF8.GetByteCount(json) <= MaximumHostBridgeFrameBytes;
        }

        private static void CompleteResponse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            string requestId;
            try
            {
                var response = JsonUtility.FromJson<Response>(line);
                if (response == null) throw new InvalidDataException();
                requestId = response.requestId;
            }
            catch
            {
                throw new InvalidDataException("The Host runtime response is not a valid JSON frame.");
            }
            if (!string.IsNullOrWhiteSpace(requestId) && Pending.TryRemove(requestId, out var completion))
            {
                completion.TrySetResult(line);
            }
        }

        private static string StandardErrorSnapshot()
        {
            lock (BridgeGate)
            {
                return _bridgeReportedStandardError ? "The Host runtime reported a diagnostic. Raw output is private." : string.Empty;
            }
        }

        private static void ClearStandardError()
        {
            lock (BridgeGate)
            {
                _bridgeReportedStandardError = false;
            }
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        internal static void MarkUnexpectedBridgeExit(Process bridge)
        {
            if (bridge == null || !ReferenceEquals(_bridge, bridge)) return;
            var responseFailure = _bridgeResponseFailure;
            RetireBridge(bridge);
            ForgetRetainedRuntimeRecord();
            if (_editorShuttingDown || State != TeamForgeHostFlowState.Ready) return;
            if (responseFailure != null)
            {
                PresentHostTransportFailure(responseFailure);
                return;
            }

            _collaborationInvite = string.Empty;
            _baselineRevision = 0;
            _processOwnershipState = "not_running";
            _healthIdentity = "host_orchestrator_exited_seed_unavailable";
            TeamForgeConnectionService.Disconnect();
            SetState(
                TeamForgeHostFlowState.NeedsAction,
                "Host runtime exited after Host Ready. The Direct Seed is no longer proven available; start collaboration again.",
                "host_runtime_exited",
                "The Host orchestrator exited after readiness, so TeamForge revoked the stale Ready state.");
        }

        private static void StopForEditorShutdown()
        {
            _editorShuttingDown = true;
            ClearCheckpointPreview();
            // The Editor process is ending: no later domain may adopt this
            // runtime, and the bridge stops itself when its owner disappears.
            ForgetRetainedRuntimeRecord();
            try
            {
                var control = _control;
                if (control != null)
                {
                    var controlRequest = new Request
                    {
                        requestId = Guid.NewGuid().ToString("N"),
                        operation = "stop",
                        arguments = new Arguments(),
                    };
                    // Never block a quitting Editor on a socket round trip; the
                    // bridge's owner-exit guard performs the same Stop.
                    _ = control.RequestAsync(controlRequest.requestId, JsonUtility.ToJson(controlRequest), 2000)
                        .ContinueWith(_ => { }, TaskScheduler.Default);
                    _control = null;
                    control.Dispose();
                }
                var bridge = _bridge;
                if (bridge == null) return;
                if (!HasBridgeExited(bridge))
                {
                    try
                    {
                        var request = new Request
                        {
                            requestId = Guid.NewGuid().ToString("N"),
                            operation = "stop",
                            arguments = new Arguments(),
                        };
                        WriteAndCloseEditorShutdownInput(bridge.StandardInput, JsonUtility.ToJson(request));
                    }
                    catch
                    {
                        // Teardown is best effort; neither Stop nor EOF confirms child exit here.
                    }
                }

                // Release the owned Process and both redirected pipe handles once the
                // child is proven exited. A live owner keeps its handles: disposing it
                // here would drop the only evidence that its Seed may still run.
                TryRetireBridgeAfterExit(bridge, HostShutdownExitWaitMilliseconds);
            }
            catch
            {
                // Editor teardown must not fail the reload or quit it is serving.
            }
        }

        private static bool HasBridgeExited(Process bridge)
        {
            try { return bridge.HasExited; }
            catch (InvalidOperationException)
            {
                // No OS process was associated (a start that failed before Start()).
                return true;
            }
        }

        // Bounded retirement used by Editor teardown: wait at most the given
        // budget for a confirmed exit, then dispose the Process and its readers.
        // Returns false and leaves ownership untouched while the child is live.
        private static bool TryRetireBridgeAfterExit(Process bridge, int timeoutMilliseconds)
        {
            bool exited;
            try
            {
                exited = bridge.HasExited || bridge.WaitForExit(timeoutMilliseconds);
            }
            catch (InvalidOperationException)
            {
                exited = true;
            }
            if (!exited) return false;
            RetireBridge(bridge);
            return true;
        }

        private static void WriteAndCloseEditorShutdownInput(TextWriter input, string message)
        {
            try
            {
                input.WriteLine(message);
                input.Flush();
            }
            finally
            {
                // Request cooperative shutdown via EOF even if writing or flushing failed.
                input.Close();
            }
        }
    }
}
