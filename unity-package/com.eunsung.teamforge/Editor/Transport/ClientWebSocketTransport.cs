using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EunSung.TeamForge
{
    internal sealed class ClientWebSocketTransport : IRealtimeTransport
    {
        private const int ReceiveBufferSize = 8 * 1024;
        private const int MaximumReceivedMessageBytes = 1024 * 1024;

        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetimeCancellation = new CancellationTokenSource();
        private readonly Uri _endpoint;
        private readonly ClientWebSocket _socket;
        private readonly string _bearerToken;
        private int _closedRaised;
        private int _disconnectStarted;
        private readonly TaskCompletionSource<bool> _disconnectCompletion =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _connectStarted;
        private int _disposed;

        internal ClientWebSocketTransport(Uri endpoint, ClientWebSocket socket, string bearerToken = null)
        {
            _bearerToken = bearerToken;
            _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        }

        public event Action Connected;
        public event Action<string> TextReceived;
        public event Action<string> Closed;
        public event Action<Exception> Faulted;

        public async Task ConnectAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (_connectStarted)
            {
                throw new InvalidOperationException("Transport can only connect once.");
            }

            _connectStarted = true;
            try
            {
                await _socket.ConnectAsync(_endpoint, cancellationToken).ConfigureAwait(false);
            }
            // Something answered, but not as a WebSocket. Unity then says the same as for a Host that is
            // not there, except that nothing is behind it.
            catch (WebSocketException exception) when (exception.InnerException == null)
            {
                if (await AskWhyAsync(cancellationToken).ConfigureAwait(false) is not { } status) throw;
                throw new WebSocketException($"The server returned status code '{status}' when status code '101' was expected.", exception);
            }

            Connected?.Invoke();
            _ = ReceiveLoopAsync(_socket, _lifetimeCancellation.Token);
        }

        // The Host says it to an ordinary request for the same address too. Null when it does not.
        private async Task<int?> AskWhyAsync(CancellationToken cancellationToken)
        {
            var address = new UriBuilder(_endpoint) { Scheme = _endpoint.Scheme == "wss" ? "https" : "http" };
            var request = WebRequest.CreateHttp(address.Uri);
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            if (!string.IsNullOrEmpty(_bearerToken)) request.Headers[HttpRequestHeader.Authorization] = "Bearer " + _bearerToken;
            using (cancellationToken.Register(request.Abort))
            {
                try
                {
                    using (await request.GetResponseAsync().ConfigureAwait(false)) return null;
                }
                catch (WebException exception)
                {
                    using (var response = exception.Response as HttpWebResponse)
                        return response?.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable
                            ? (int)response.StatusCode : (int?)null;
                }
            }
        }

        public async Task SendTextAsync(string text, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _disconnectStarted) != 0)
                throw new InvalidOperationException("WebSocket is disconnecting.");
            var socket = _socket;
            if (socket == null || socket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("WebSocket is not open.");
            }

            var payload = Encoding.UTF8.GetBytes(text ?? string.Empty);
            using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifetimeCancellation.Token);
            var operationToken = operationCancellation.Token;
            await _sendGate.WaitAsync(operationToken).ConfigureAwait(false);
            try
            {
                // Admission before disconnect permits the existing final-frame
                // drain, but no waiter may write after the socket is retired.
                operationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                if (socket.State != WebSocketState.Open)
                    throw new InvalidOperationException("WebSocket is not open.");
                await socket.SendAsync(
                        new ArraySegment<byte>(payload),
                        WebSocketMessageType.Text,
                        true,
                        operationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken)
        {
            // The first caller owns the close deadline; subsequent callers
            // observe the same outcome instead of starting another close.
            if (Interlocked.Exchange(ref _disconnectStarted, 1) == 0)
            {
                try
                {
                    await DisconnectCoreAsync(cancellationToken).ConfigureAwait(false);
                    _disconnectCompletion.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    _disconnectCompletion.TrySetException(exception);
                }
            }
            await _disconnectCompletion.Task.ConfigureAwait(false);
        }

        private async Task DisconnectCoreAsync(CancellationToken cancellationToken)
        {
            var socket = _socket;
            if (socket == null)
            {
                RaiseClosed("Disconnected.");
                return;
            }

            using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifetimeCancellation.Token);
            var operationToken = operationCancellation.Token;
            var sendGateHeld = false;
            try
            {
                // Wait for already queued final Transform/lock-release frames. New sends
                // are rejected by ConnectionService once Disconnecting begins.
                await _sendGate.WaitAsync(operationToken).ConfigureAwait(false);
                sendGateHeld = true;
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", operationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                socket.Abort();
            }
            catch (WebSocketException)
            {
                socket.Abort();
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
                // Synchronous Dispose may interrupt a graceful close.
            }
            finally
            {
                try
                {
                    // Retire lifetime while still owning the send gate. Queued
                    // operations must observe cancellation before touching it.
                    _lifetimeCancellation.Cancel();
                    socket.Dispose();
                }
                finally
                {
                    if (sendGateHeld) _sendGate.Release();
                    RaiseClosed("Disconnected.");
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lifetimeCancellation.Cancel();
            try
            {
                _socket?.Abort();
            }
            catch
            {
                // Best-effort synchronous shutdown during assembly reload/editor quit.
            }
            _socket?.Dispose();
            // In-flight waiters, gate holders and token registrations still own
            // these managed primitives. We use no WaitHandle or timer; let them
            // retire with the transport rather than racing WaitAsync/Release or
            // linked-token registration. The actual socket is disposed above.
            RaiseClosed("Transport disposed.");
        }

        private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            var buffer = new byte[ReceiveBufferSize];
            try
            {
                while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    using (var message = new MemoryStream())
                    {
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                                .ConfigureAwait(false);

                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                RaiseClosed($"Remote close: {result.CloseStatus} {result.CloseStatusDescription}".Trim());
                                return;
                            }

                            if (result.MessageType != WebSocketMessageType.Text)
                            {
                                throw new WebSocketException("Only UTF-8 text messages are supported.");
                            }

                            message.Write(buffer, 0, result.Count);
                            if (message.Length > MaximumReceivedMessageBytes)
                            {
                                // Name the bytes and the remedy: an Editor that
                                // only reports "safety limit" sends the operator
                                // hunting for which server budget to lower (#658).
                                throw new WebSocketException(
                                    $"Received a {message.Length}-byte message, above the {MaximumReceivedMessageBytes}-byte " +
                                    "client safety limit. Lower the server's outbound message and snapshot budgets so each " +
                                    "snapshot fits one frame.");
                            }
                        }
                        while (!result.EndOfMessage);

                        TextReceived?.Invoke(Encoding.UTF8.GetString(message.ToArray()));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected during disconnect/reload.
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
            {
                // Expected during synchronous editor shutdown.
            }
            catch (Exception exception)
            {
                Faulted?.Invoke(exception);
            }
            finally
            {
                RaiseClosed("Receive loop ended.");
            }
        }

        private void RaiseClosed(string reason)
        {
            if (Interlocked.Exchange(ref _closedRaised, 1) == 0)
            {
                Closed?.Invoke(reason);
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ClientWebSocketTransport));
            }
        }
    }
}
