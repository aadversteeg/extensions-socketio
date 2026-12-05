using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Engine.IO session implementation managing transport-level communication with a single client.
/// </summary>
/// <remarks>
/// Every send goes into this session's queue and returns; a sender never waits for the client. On the WebSocket
/// transport one writer takes the queue and is the only code that writes to the socket. That matters because
/// concurrent <c>SendAsync</c> calls on one <see cref="System.Net.WebSockets.WebSocket"/> are illegal, and the
/// senders never meet in one file: the receive pump (Engine.IO v3 answers a client ping), the heartbeat timer
/// (v4 pings), the dispatch task (application handlers emitting) and any code of the application. On the polling
/// transport the requests take the queue instead. What ends a client that does not take its data is the bound
/// on the queue (<see cref="SocketIOServerOptions.MaxSendQueueBytes"/>) or the heartbeat.
/// </remarks>
public class EngineIOSession : IEngineIOSession
{
    private readonly SendQueue _queue;
    private readonly int _maxSendQueueBytes;
    private readonly ILogger _logger;

    /// <summary>
    /// Cancelled when the session closes: it ends the writer, cancelling its write in flight. Not disposed: a
    /// writer may still be registering on it, and it owns no timer.
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

    private int _shutDown;
    private int _closing;
    private Action? _abortTransport;

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSession"/> class with the default send queue bound
    /// and no logging.
    /// </summary>
    public EngineIOSession(string sid, EngineIOVersion version, TransportProtocol transport)
        : this(sid, version, transport, new SocketIOServerOptions(), NullLogger.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSession"/> class with the server options, which
    /// carry the send queue bound.
    /// </summary>
    public EngineIOSession(
        string sid, EngineIOVersion version, TransportProtocol transport, SocketIOServerOptions options, ILogger logger)
    {
        Sid = sid;
        Version = version;
        CurrentTransport = transport;
        IsOpen = true;
        _maxSendQueueBytes = options.MaxSendQueueBytes;
        _queue = new SendQueue(_maxSendQueueBytes);
        _logger = logger;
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
    /// Wires the WebSocket transport and starts the writer, which from now on takes this session's queue: what
    /// waits is written first. Returns the writer, which ends when the session closes.
    /// </summary>
    /// <param name="write">Writes one message to the socket.</param>
    /// <param name="closeOutput">Sends the WebSocket close frame, for an orderly close.</param>
    /// <param name="abort">Aborts the socket when the session closes.</param>
    internal Task AttachWebSocket(
        Func<ProtocolMessage, CancellationToken, Task> write, Func<CancellationToken, Task> closeOutput, Action abort)
    {
        _abortTransport = abort;
        _queue.AttachWriter();

        // Closed before the transport was attached: the socket must not outlive the session. The interlocked read
        // keeps the store above from moving past it.
        if (Interlocked.CompareExchange(ref _shutDown, 0, 0) == 1) abort();

        return Task.Run(() => RunWriterAsync(write, closeOutput));
    }

    /// <summary>Heartbeat frames and units waiting in this session's queue, and the waiting size. For tests.</summary>
    internal (int Heartbeats, int Units, long WaitingBytes) SendQueueSnapshot() => _queue.Snapshot();

    /// <inheritdoc />
    public Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        return SendAsync(new[] { message }, cancellationToken);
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
    public Task SendAsync(IReadOnlyList<ProtocolMessage> messages, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);

        if (_queue.Add(messages, out var waitingBytes) == AddResult.Overflow)
        {
            CloseForOverflow(waitingBytes);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Nothing is taken from the client once the session is closed or an orderly close has begun: the message is
    /// dropped, heartbeat frames included, so a client cannot keep a closing session alive.
    /// </remarks>
    public async Task ReceiveAsync(ProtocolMessage message)
    {
        if (!IsOpen || Volatile.Read(ref _closing) == 1) return;

        var handler = OnMessage;
        if (handler != null)
        {
            await handler(message).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<ProtocolMessage[]> DrainAsync(CancellationToken cancellationToken)
    {
        var drained = _queue.DrainAsync(cancellationToken, out var closeNow);

        // An orderly close on the polling transport: this request carries the last messages.
        if (closeNow && ShutDown()) OnClose?.Invoke();

        return drained;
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
    public Task CloseWhenSentAsync()
    {
        Volatile.Write(ref _closing, 1);
        if (_queue.BeginClose() && ShutDown())
        {
            OnClose?.Invoke();
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ShutDown();
    }

    /// <summary>
    /// The one writer of a WebSocket session: takes the queue unit by unit, heartbeat frames first, and writes each
    /// unit's messages back to back. It has no deadline of its own.
    /// </summary>
    private async Task RunWriterAsync(
        Func<ProtocolMessage, CancellationToken, Task> write, Func<CancellationToken, Task> closeOutput)
    {
        var token = _lifetime.Token;
        try
        {
            while (true)
            {
                var unit = await _queue.TakeAsync(token).ConfigureAwait(false);
                if (unit == null)
                {
                    // Everything sent before the orderly close is written. The peer's answer to the close frame,
                    // or the heartbeat, ends the session; nothing more is queued.
                    await closeOutput(token).ConfigureAwait(false);
                    continue;
                }

                foreach (var message in unit)
                {
                    await write(message, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // The session closed: the write in flight was cancelled and what waited was dropped.
            return;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Write to session {Sid} failed; closing", Sid);
        }

        // Every other end of the writer closes the session: an open session always has its writer.
        if (ShutDown()) InvokeOnCloseLogged();
    }

    /// <summary>
    /// The session is marked closed and its socket aborted on the sender's stack; the warning and the close
    /// callback, which runs application code, run off it. The callback runs even if the logger throws.
    /// </summary>
    private void CloseForOverflow(long waitingBytes)
    {
        if (!ShutDown()) return;

        _ = Task.Run(() =>
        {
            try
            {
                _logger.LogWarning(
                    "Send queue overflow for session {Sid}: {Waiting} bytes waiting, limit {Limit}; closing",
                    Sid, waitingBytes, _maxSendQueueBytes);
            }
            finally
            {
                InvokeOnCloseLogged();
            }
        });
    }

    /// <summary>
    /// Runs the close callback where no caller can take its exception (the writer, the overflow task): a failure is
    /// logged instead of left unobserved.
    /// </summary>
    private void InvokeOnCloseLogged()
    {
        try
        {
            OnClose?.Invoke();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Close callback for session {Sid} failed", Sid);
        }
    }

    /// <summary>
    /// Marks the session closed, ends the writer (cancelling its write in flight), aborts the socket and drops what
    /// waits. Returns true for the first caller only.
    /// </summary>
    private bool ShutDown()
    {
        if (Interlocked.Exchange(ref _shutDown, 1) == 1) return false;

        IsOpen = false;
        _lifetime.Cancel();
        _abortTransport?.Invoke();
        _queue.End();
        return true;
    }
}
