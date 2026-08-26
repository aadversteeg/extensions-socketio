using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Engine.IO session implementation managing transport-level communication with a single client.
/// </summary>
public class EngineIOSession : IEngineIOSession
{
    private readonly ConcurrentQueue<ProtocolMessage> _sendQueue = new ConcurrentQueue<ProtocolMessage>();

    /// <summary>
    /// Serializes outbound sends for this session. Concurrent <c>SendAsync</c> calls on a single
    /// <see cref="System.Net.WebSockets.WebSocket"/> are ILLEGAL per the API contract — the second one
    /// throws (`already one outstanding SendAsync call`) or corrupts the frame stream — and nothing in
    /// the type system shows that, because the senders never meet in one file. They are: the receive
    /// pump (Engine.IO v3 answers a client ping with a pong inline), the heartbeat managers' <c>Timer</c>
    /// threads (v4 pings), the per-connection dispatch task (application handlers emitting), and the
    /// relay server's detached RPC ack continuations. All of them funnel through
    /// <see cref="SendAsync(ProtocolMessage, CancellationToken)"/>, so this one gate covers every path.
    /// </summary>
    private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);

    private TaskCompletionSource<bool>? _pollTcs;
    private readonly object _pollLock = new object();
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSession"/> class.
    /// </summary>
    public EngineIOSession(string sid, EngineIOVersion version, TransportProtocol transport)
    {
        Sid = sid;
        Version = version;
        CurrentTransport = transport;
        IsOpen = true;
    }

    /// <inheritdoc />
    public string Sid { get; }

    /// <inheritdoc />
    public EngineIOVersion Version { get; }

    /// <inheritdoc />
    public TransportProtocol CurrentTransport { get; private set; }

    /// <inheritdoc />
    public bool IsOpen { get; private set; }

    /// <inheritdoc />
    public bool IsUpgrading { get; private set; }

    /// <inheritdoc />
    public Func<ProtocolMessage, Task>? OnMessage { get; set; }

    /// <inheritdoc />
    public Action? OnClose { get; set; }

    /// <summary>
    /// Gets or sets the send callback for WebSocket transport.
    /// When set, messages are sent directly via this callback instead of being queued.
    /// </summary>
    public Func<ProtocolMessage, CancellationToken, Task>? WebSocketSend { get; set; }

    /// <inheritdoc />
    public async Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        if (_disposed || !IsOpen) return;

        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session was disposed while this send was queuing behind another one.
            return;
        }

        try
        {
            // Re-checked inside the gate: the session can close while a send waits its turn.
            if (!IsOpen) return;

            if (CurrentTransport == TransportProtocol.WebSocket && WebSocketSend != null)
            {
                await WebSocketSend(message, cancellationToken).ConfigureAwait(false);
                return;
            }

            _sendQueue.Enqueue(message);
            SignalPoll();
        }
        finally
        {
            try
            {
                _sendGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed underneath us during teardown; nothing left to release.
            }
        }
    }

    /// <inheritdoc />
    public Task SendAsync(string text, CancellationToken cancellationToken)
    {
        return SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = text }, cancellationToken);
    }

    /// <inheritdoc />
    public Task SendAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        return SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Bytes, Bytes = bytes }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ReceiveAsync(ProtocolMessage message)
    {
        if (!IsOpen) return;

        var handler = OnMessage;
        if (handler != null)
        {
            await handler(message).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<ProtocolMessage[]> DrainAsync(CancellationToken cancellationToken)
    {
        // If there are already queued messages, return them immediately
        if (!_sendQueue.IsEmpty)
        {
            return Task.FromResult(DrainQueue());
        }

        // Otherwise wait for messages to arrive
        TaskCompletionSource<bool> tcs;
        lock (_pollLock)
        {
            if (!_sendQueue.IsEmpty)
            {
                return Task.FromResult(DrainQueue());
            }

            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pollTcs = tcs;
        }

        cancellationToken.Register(() => tcs.TrySetCanceled());

        return tcs.Task.ContinueWith(_ => DrainQueue(), TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <inheritdoc />
    public void UpgradeTransport()
    {
        IsUpgrading = false;
        CurrentTransport = TransportProtocol.WebSocket;
    }

    /// <inheritdoc />
    public Task CloseAsync()
    {
        if (!IsOpen) return Task.CompletedTask;

        IsOpen = false;
        SignalPoll();
        OnClose?.Invoke();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsOpen = false;
        SignalPoll();
        _sendGate.Dispose();
    }

    private ProtocolMessage[] DrainQueue()
    {
        var messages = _sendQueue.ToArray();
        while (_sendQueue.TryDequeue(out _)) { }
        return messages;
    }

    private void SignalPoll()
    {
        lock (_pollLock)
        {
            _pollTcs?.TrySetResult(true);
            _pollTcs = null;
        }
    }
}
