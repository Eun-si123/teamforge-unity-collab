using System;
using System.Net.WebSockets;

namespace EunSung.TeamForge
{
    internal interface IRealtimeTransportFactory
    {
        IRealtimeTransport Create(RealtimeConnectionAttempt attempt);
    }

    internal sealed class WebSocketTransportFactory : IRealtimeTransportFactory
    {
        public IRealtimeTransport Create(RealtimeConnectionAttempt attempt)
        {
            if (attempt == null)
            {
                throw new ArgumentNullException(nameof(attempt));
            }

            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(attempt.KeepAliveSeconds);
            var token = attempt.BearerToken?.Trim();
            if (!string.IsNullOrEmpty(token))
            {
                socket.Options.SetRequestHeader(
                    "Authorization",
                    $"Bearer {token}");
            }

            return new ClientWebSocketTransport(attempt.Endpoint, socket, token);
        }
    }
}
