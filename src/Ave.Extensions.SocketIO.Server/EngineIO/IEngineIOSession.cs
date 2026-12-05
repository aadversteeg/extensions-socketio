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
    /// Closes the session once everything queued before this call has been written. From this call on no more data is
    /// queued (the server's own ping still goes out) and nothing more is taken from the client: its messages are
    /// dropped, heartbeat frames included. On the WebSocket transport the close frame follows the last message. The
    /// session ends when the client answers the close frame, when the connection drops, or by the heartbeat at the
    /// latest, at least one ping timeout and at most one ping interval plus one ping timeout after this call. Only one
    /// ping timeout is sure for writing what is still queued; what is not written by then is lost.
    /// </summary>
    Task CloseWhenSentAsync();
}
