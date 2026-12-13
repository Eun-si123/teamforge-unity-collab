using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EunSung.TeamForge
{
    [Serializable]
    internal sealed class TeamForgeHostControlHandshake
    {
        public int controlVersion;
        public string controlProtocol;
        public string state;
        public int bridgePid;
        public long bridgeStartedAtUnixMs;
        public string workspaceRootHash;
    }

    // Loopback NDJSON client for a Host runtime that outlived the Editor domain.
    // The retained bridge keeps the orchestrator and its owned children; this
    // client proves it holds the per-run control secret and that the answering
    // process is the exact bridge recorded before the reload. It can never
    // publish, plan or re-arm a Host: the bridge refuses every other operation.
    internal sealed class TeamForgeHostControlClient : IDisposable
    {
        internal const int MaximumFrameBytes = 1_048_576;
        private const int MaximumHandshakeBytes = 4_096;
        private const string UnauthorizedCode = "host_control_unauthorized";
        private const string UnavailableCode = "host_control_unavailable";

        private readonly TcpClient _client;
        private readonly Dictionary<string, TaskCompletionSource<string>> _pending =
            new Dictionary<string, TaskCompletionSource<string>>(StringComparer.Ordinal);
        private readonly object _gate = new object();
        private NetworkStream _stream;
        private Exception _failure;
        private bool _disposed;

        internal int BridgePid { get; }
        internal long BridgeStartedAtUnixMs { get; }
        internal string WorkspaceRootHash { get; }

        private TeamForgeHostControlClient(TcpClient client, TeamForgeHostControlHandshake handshake)
        {
            _client = client;
            BridgePid = handshake.bridgePid;
            BridgeStartedAtUnixMs = handshake.bridgeStartedAtUnixMs;
            WorkspaceRootHash = handshake.workspaceRootHash ?? string.Empty;
        }

        internal bool IsAlive
        {
            get
            {
                lock (_gate) return !_disposed && _failure == null && _client.Connected;
            }
        }

        internal static async Task<TeamForgeHostControlClient> AttachAsync(
            string host, int port, string secret, int timeoutMilliseconds)
        {
            if (string.IsNullOrEmpty(secret))
                throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host control secret is missing.");
            if (port < 1 || port > 65535)
                throw new TeamForgeRuntimeException(UnavailableCode, "The retained Host control port is invalid.");

            var client = new TcpClient();
            try
            {
                var connect = client.ConnectAsync(host, port);
                if (await Task.WhenAny(connect, Task.Delay(timeoutMilliseconds)) != connect)
                    throw new TeamForgeRuntimeException(UnavailableCode, "The retained Host runtime did not accept a control connection.");
                await connect;
                client.NoDelay = true;
                var stream = client.GetStream();
                var handshakeRequest = "{\"controlVersion\":1,\"token\":\"" + secret + "\",\"requestId\":\"attach\"}";
                var bytes = Encoding.UTF8.GetBytes(handshakeRequest + "\n");
                await stream.WriteAsync(bytes, 0, bytes.Length);
                await stream.FlushAsync();
                var line = await ReadHandshakeLineAsync(stream, timeoutMilliseconds);
                var handshake = UnityEngine.JsonUtility.FromJson<TeamForgeHostControlHandshake>(line);
                if (handshake == null || handshake.controlVersion != 1)
                    throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host runtime did not answer the control handshake.");
                if (!string.Equals(handshake.state, "control_attached", StringComparison.Ordinal))
                    throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host runtime refused the control secret.");
                if (!string.Equals(handshake.controlProtocol, TeamForgeHostRuntimeRecordStore.ControlProtocol,
                        StringComparison.Ordinal))
                    throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host runtime uses an unsupported control protocol.");

                var attached = new TeamForgeHostControlClient(client, handshake);
                attached.StartPump(stream);
                return attached;
            }
            catch (TeamForgeRuntimeException)
            {
                client.Dispose();
                throw;
            }
            catch (Exception exception)
            {
                client.Dispose();
                throw new TeamForgeRuntimeException(UnavailableCode,
                    $"The retained Host runtime control connection failed ({exception.GetType().Name}).");
            }
        }

        private static async Task<string> ReadHandshakeLineAsync(NetworkStream stream, int timeoutMilliseconds)
        {
            var buffer = new byte[512];
            using (var frame = new MemoryStream())
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
                while (DateTime.UtcNow < deadline)
                {
                    if (frame.Length > MaximumHandshakeBytes)
                        throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host handshake exceeded its limit.");
                    var read = stream.ReadAsync(buffer, 0, buffer.Length);
                    if (await Task.WhenAny(read, Task.Delay(250)) != read) continue;
                    var count = await read;
                    if (count == 0) break;
                    for (var index = 0; index < count; index++)
                    {
                        if (buffer[index] != (byte)'\n')
                        {
                            frame.WriteByte(buffer[index]);
                            continue;
                        }
                        return Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length).TrimEnd('\r');
                    }
                }
            }
            throw new TeamForgeRuntimeException(UnauthorizedCode, "The retained Host runtime did not answer the control handshake.");
        }

        private void StartPump(NetworkStream stream)
        {
            _stream = stream;
            Task.Run(async () =>
            {
                try
                {
                    await TeamForgeHostBridgeOutput.ReadFramesAsync(stream, MaximumFrameBytes, Complete);
                    FailAll(new IOException("The retained Host control stream closed."));
                }
                catch (Exception exception)
                {
                    FailAll(exception);
                }
            });
        }

        private void Complete(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            string requestId;
            try
            {
                var response = UnityEngine.JsonUtility.FromJson<ControlEnvelope>(line);
                requestId = response?.requestId ?? string.Empty;
            }
            catch
            {
                return;
            }
            if (string.IsNullOrEmpty(requestId)) return;
            TaskCompletionSource<string> completion;
            lock (_gate)
            {
                if (!_pending.TryGetValue(requestId, out completion)) return;
                _pending.Remove(requestId);
            }
            completion.TrySetResult(line);
        }

        private void FailAll(Exception failure)
        {
            List<TaskCompletionSource<string>> pending;
            lock (_gate)
            {
                if (_failure == null) _failure = failure;
                pending = new List<TaskCompletionSource<string>>(_pending.Values);
                _pending.Clear();
            }
            foreach (var completion in pending) completion.TrySetException(failure);
        }

        internal async Task<string> RequestAsync(string requestId, string requestJson, int timeoutMilliseconds)
        {
            if (string.IsNullOrEmpty(requestId)) throw new ArgumentException("A control request needs an ID.", nameof(requestId));
            if (Encoding.UTF8.GetByteCount(requestJson) > MaximumFrameBytes)
                throw new TeamForgeRuntimeException(UnavailableCode, "The retained Host control request exceeds its frame limit.");

            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            NetworkStream stream;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(TeamForgeHostControlClient));
                if (_failure != null) throw new TeamForgeRuntimeException(UnavailableCode, "The retained Host control stream is unavailable.");
                if (!_pending.TryAdd(requestId, completion))
                    throw new InvalidOperationException("Duplicate retained Host control request ID.");
                stream = _stream;
            }
            try
            {
                var bytes = Encoding.UTF8.GetBytes(requestJson + "\n");
                await stream.WriteAsync(bytes, 0, bytes.Length);
                await stream.FlushAsync();
                if (await Task.WhenAny(completion.Task, Task.Delay(timeoutMilliseconds)) != completion.Task)
                {
                    lock (_gate) _pending.Remove(requestId);
                    throw new TimeoutException("The retained Host control request timed out.");
                }
                return await completion.Task;
            }
            catch
            {
                lock (_gate) _pending.Remove(requestId);
                throw;
            }
        }

        public void Dispose()
        {
            List<TaskCompletionSource<string>> pending;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                pending = new List<TaskCompletionSource<string>>(_pending.Values);
                _pending.Clear();
            }
            foreach (var completion in pending)
                completion.TrySetException(new IOException("The retained Host control connection was closed."));
            try { _client.Client?.Shutdown(SocketShutdown.Both); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            try { _client.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        [Serializable]
        private sealed class ControlEnvelope
        {
            public string requestId;
        }
    }
}
