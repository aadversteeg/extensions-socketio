using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Represents an Engine.IO transport session for a single client.
/// </summary>
public interface IEngineIOSession : IDisposable
{
    /// <summary>
    /// Gets the session identifier.
    /// </summary>
    string Sid { get; }

    /// <summary>
    /// Gets the Engine.IO protocol version for this session.
    /// </summary>
    EngineIOVersion Version { get; }

    /// <summary>
    /// Gets the current transport protocol.
    /// </summary>
    TransportProtocol CurrentTransport { get; }

    /// <summary>
    /// Gets whether the session is currently open.
    /// </summary>
    bool IsOpen { get; }

    /// <summary>
    /// Gets whether the session is in the process of upgrading transport.
    /// </summary>
    bool IsUpgrading { get; }

    /// <summary>
    /// Queues a protocol message for the client. See <see cref="SendAsync(IReadOnlyList{ProtocolMessage}, CancellationToken)"/>.
    /// </summary>
    Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Queues a text message for the client. See <see cref="SendAsync(IReadOnlyList{ProtocolMessage}, CancellationToken)"/>.
    /// </summary>
    Task SendAsync(string text, CancellationToken cancellationToken);

    /// <summary>
    /// Queues binary data for the client. See <see cref="SendAsync(IReadOnlyList{ProtocolMessage}, CancellationToken)"/>.
    /// </summary>
    Task SendAsync(byte[] bytes, CancellationToken cancellationToken);

    /// <summary>
    /// Queues messages for the client as one unit, written back to back: one Socket.IO packet with its binary
    /// attachments. Never waits for the client: the returned task is complete when the unit is queued, not when it
    /// is written. Returns a cancelled task only when <paramref name="cancellationToken"/> is already cancelled;
    /// after that the token is not used. On a closed or closing session the unit is dropped without an error. A unit
    /// that would pass the send queue bound closes the session instead.
    /// </summary>
    Task SendAsync(IReadOnlyList<ProtocolMessage> messages, CancellationToken cancellationToken);

    /// <summary>
    /// Processes an incoming message from the client transport.
    /// </summary>
    Task ReceiveAsync(ProtocolMessage message);

    /// <summary>
    /// Waits for and dequeues pending messages for polling transport.
    /// </summary>
    Task<ProtocolMessage[]> DrainAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Upgrades the transport to WebSocket.
    /// </summary>
    void UpgradeTransport();

    /// <summary>
    /// Sets the callback invoked when a Socket.IO-level message is received.
    /// </summary>
    Func<ProtocolMessage, Task>? OnMessage { get; set; }

    /// <summary>
    /// Sets the callback invoked when the session is closed.
    /// </summary>
    Action? OnClose { get; set; }

    /// <summary>
    /// Closes the session now: what is queued is dropped.
    /// </summary>
    Task CloseAsync();

    /// <summary>
    /// Closes the session once everything queued before this call has been written; nothing queued after it is
    /// taken. On the WebSocket transport the close frame follows the last message, and the session ends when the
    /// client answers it or, for a client that does not, by the heartbeat.
    /// </summary>
    Task CloseWhenSentAsync();
}
