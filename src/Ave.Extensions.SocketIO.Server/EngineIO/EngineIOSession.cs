using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
    /// <remarks>
    /// Never disposed: a disposed <see cref="SemaphoreSlim"/> never completes the waiters already parked on
    /// it, so disposing it on close would strand every queued sender for good. Waiters leave through
    /// <see cref="_lifetime"/> instead.
    /// </remarks>
    private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);

    /// <summary>
    /// Cancelled when the session closes or is disposed. Every send links it into its wait for the gate and
    /// into its write, so a close releases all of them at once. Not disposed for the same reason as the gate:
    /// a send may still be linking to it; it owns no timer, so there is nothing to free.
    /// </summary>
    /// <remarks>
    /// This token, with the caller's, is the only thing that ends a wait for the gate. The send deadline is
    /// armed once the gate is taken and bounds that one write: a write that misses it closes the session,
    /// and the close releases the waiters. So the send deadline never cuts a peer that is slow but keeps
    /// taking writes, however long the queue behind it. The heartbeat still can: on Engine.IO v4 the server's
    /// ping waits at this gate behind the queued writes, and its pong timeout runs from the moment the ping is
    /// queued, so a peer with more than one ping timeout of writes queued ahead of the ping is closed by the
    /// pong timeout, even while it reads steadily.
    /// </remarks>
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

    private TaskCompletionSource<bool>? _pollTcs;
    private readonly object _pollLock = new object();
    private bool _disposed;
    private int _shutDown;
    private Action? _abortTransport;
    private TimeSpan _sendTimeout = Timeout.InfiniteTimeSpan;
    private ILogger _logger = NullLogger.Instance;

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

    /// <summary>
    /// Wires the WebSocket transport: the write callback, how to abort the socket when the session closes,
    /// and the deadline for one write.
    /// </summary>
    internal void AttachWebSocket(
        Func<ProtocolMessage, CancellationToken, Task> send, Action abort, TimeSpan sendTimeout, ILogger logger)
    {
        _abortTransport = abort;
        _sendTimeout = sendTimeout;
        _logger = logger;

        // Last: a send that sees the callback must also see the deadline and the logger.
        WebSocketSend = send;

        // Closed before the transport was attached: the socket must not outlive the session.
        if (Volatile.Read(ref _shutDown) == 1) abort();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A send on a closed session completes without writing and without an error, whether the session was
    /// closed before the call, while the send waited for the gate, or while its write was in flight. On the
    /// WebSocket transport the send deadline bounds the write, not the wait for the gate: a write that is not
    /// done in time closes the session and its sender gets a <see cref="TimeoutException"/>, also when the
    /// aborted socket made the receive pump close the session first.
    /// </remarks>
    public async Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        if (_disposed || !IsOpen) return;

        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        CancellationTokenSource? deadline = null;
        CancellationTokenSource? writeCts = null;
        var sendTimeout = Timeout.InfiniteTimeSpan;
        var holdsGate = false;
        try
        {
            await _sendGate.WaitAsync(sendCts.Token).ConfigureAwait(false);
            holdsGate = true;

            // Re-checked inside the gate: the session can close while a send waits its turn.
            if (!IsOpen) return;

            if (CurrentTransport == TransportProtocol.WebSocket && WebSocketSend != null)
            {
                var writeToken = sendCts.Token;
                sendTimeout = _sendTimeout;
                if (sendTimeout > TimeSpan.Zero)
                {
                    deadline = new CancellationTokenSource(sendTimeout);
                    writeCts = CancellationTokenSource.CreateLinkedTokenSource(sendCts.Token, deadline.Token);
                    writeToken = writeCts.Token;
                }

                await WebSocketSend(message, writeToken).ConfigureAwait(false);
                return;
            }

            _sendQueue.Enqueue(message);
            SignalPoll();
        }
        catch (Exception) when (deadline?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            // This write missed its own deadline. Its cancellation aborted the socket, so the receive pump may
            // have closed the session already; the timeout is still this sender's to report. Logged once per
            // session: the gate admits one write at a time and the session is closed before the gate is
            // released, so no later write can start. The close callback runs before the log, so a logger that
            // throws cannot leave the session registered.
            if (ShutDown()) OnClose?.Invoke();
            _logger.LogWarning(
                "Send timeout for session {Sid} after {Seconds}s; closing", Sid, sendTimeout.TotalSeconds);
            throw new TimeoutException(string.Format(
                CultureInfo.InvariantCulture,
                "Send to session {0} did not complete within {1}s; the session was closed.",
                Sid, sendTimeout.TotalSeconds));
        }
        catch (Exception) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Closed while this send waited or wrote. Dropped, the same as a send after the close.
        }
        finally
        {
            writeCts?.Dispose();
            deadline?.Dispose();
            if (holdsGate) _sendGate.Release();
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
        if (ShutDown())
        {
            OnClose?.Invoke();
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ShutDown();
    }

    /// <summary>
    /// Marks the session closed, fails every sender (waiting or writing) and aborts the socket so a write
    /// parked on a peer that stopped reading ends now. Returns true for the first caller only.
    /// </summary>
    private bool ShutDown()
    {
        if (Interlocked.Exchange(ref _shutDown, 1) == 1) return false;

        IsOpen = false;
        _lifetime.Cancel();
        _abortTransport?.Invoke();
        SignalPoll();
        return true;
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
