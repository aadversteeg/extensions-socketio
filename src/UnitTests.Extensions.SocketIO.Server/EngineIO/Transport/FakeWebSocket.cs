using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO.Transport;

/// <summary>
/// A <see cref="WebSocket"/> whose inbound frames are queued by the test and whose outbound frames are
/// recorded. Frames are delivered one per <see cref="ReceiveAsync"/> call with EndOfMessage set, which is
/// what a real peer does for Engine.IO packets.
/// </summary>
internal sealed class FakeWebSocket : WebSocket
{
    private readonly Channel<Frame> _inbound = Channel.CreateUnbounded<Frame>();
    private readonly List<string> _sentText = new();
    private readonly List<object> _sent = new();
    private readonly TaskCompletionSource<bool> _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocketState _state = WebSocketState.Open;
    private int _sendsEntered;
    private int _closeOutputs;

    public override WebSocketCloseStatus? CloseStatus { get; }

    public override string? CloseStatusDescription { get; }

    public override WebSocketState State => _state;

    public override string? SubProtocol { get; }

    /// <summary>Text frames the server wrote to this socket, in order (pings, acks, events).</summary>
    public IReadOnlyList<string> SentText
    {
        get { lock (_sentText) { return _sentText.ToArray(); } }
    }

    /// <summary>Every frame the server wrote, in order: a string for a text frame, a byte array for a binary one.</summary>
    public IReadOnlyList<object> Sent
    {
        get { lock (_sentText) { return _sent.ToArray(); } }
    }

    /// <summary>
    /// When set, every write parks until <see cref="ReleaseSends"/>, or until the socket is aborted or the write's
    /// token is cancelled (which aborts the socket) — a peer that has stopped reading, with the TCP window full.
    /// </summary>
    public bool BlockSends { get; set; }

    /// <summary>When set, every write throws a <see cref="WebSocketException"/>: a connection that broke.</summary>
    public bool FailSends { get; set; }

    /// <summary>
    /// When set, every write takes this long before it completes: a peer that keeps reading, slowly.
    /// </summary>
    public TimeSpan SendDelay { get; set; }

    /// <summary>
    /// Runs after a cancelled write has aborted the socket and before that write throws. Lets a test fix the
    /// order a real socket leaves to chance: the receive pump sees the abort and closes the session first.
    /// </summary>
    public Func<Task>? OnSendCancelled { get; set; }

    /// <summary>
    /// When set, an abort fails the pending writes but leaves the pending read waiting. Lets a test fix the
    /// other order: the sender whose write missed the deadline closes the session, not the receive pump.
    /// </summary>
    public bool AbortLeavesReadPending { get; set; }

    /// <summary>Number of writes that have started (blocked ones included).</summary>
    public int SendsEntered => Volatile.Read(ref _sendsEntered);

    /// <summary>Lets the parked writes complete, and every later one go through.</summary>
    public void ReleaseSends() => _released.TrySetResult(true);

    public void QueueText(string text) =>
        _inbound.Writer.TryWrite(new Frame(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(text)));

    public void QueueBinary(byte[] payload) =>
        _inbound.Writer.TryWrite(new Frame(WebSocketMessageType.Binary, payload));

    public void QueueClose() =>
        _inbound.Writer.TryWrite(new Frame(WebSocketMessageType.Close, Array.Empty<byte>()));

    /// <summary>
    /// Like a real socket: an abort fails the pending read and every pending write.
    /// </summary>
    public override void Abort()
    {
        _state = WebSocketState.Aborted;
        _aborted.TrySetResult(true);
        if (!AbortLeavesReadPending)
        {
            _inbound.Writer.TryComplete(new WebSocketException(WebSocketError.InvalidState, "aborted"));
        }
    }

    public override Task CloseAsync(
        WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _closeOutputs);
        _state = _state == WebSocketState.CloseReceived ? WebSocketState.Closed : WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    /// <summary>Close frames the server sent.</summary>
    public int CloseOutputs => Volatile.Read(ref _closeOutputs);

    public override void Dispose() => _state = WebSocketState.Closed;

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        Frame frame;
        try
        {
            frame = await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException e) when (e.InnerException is WebSocketException aborted)
        {
            throw aborted;
        }

        if (frame.Type == WebSocketMessageType.Close)
        {
            _state = _state == WebSocketState.CloseSent ? WebSocketState.Closed : WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(
                0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, string.Empty);
        }

        Buffer.BlockCopy(frame.Payload, 0, buffer.Array!, buffer.Offset, frame.Payload.Length);
        return new WebSocketReceiveResult(frame.Payload.Length, frame.Type, true);
    }

    public override async Task SendAsync(
        ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sendsEntered);

        if (FailSends) throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "broken");

        if (BlockSends)
        {
            // Like a real socket: cancelling a write aborts the whole socket, which also fails the pending read.
            using (cancellationToken.Register(Abort))
            {
                await Task.WhenAny(_released.Task, _aborted.Task).ConfigureAwait(false);
            }

            if (_aborted.Task.IsCompleted)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (OnSendCancelled != null) await OnSendCancelled().ConfigureAwait(false);
                    throw new OperationCanceledException(cancellationToken);
                }

                throw new WebSocketException(WebSocketError.InvalidState, "aborted");
            }
        }

        if (SendDelay > TimeSpan.Zero)
        {
            using (cancellationToken.Register(Abort))
            {
                await Task.WhenAny(Task.Delay(SendDelay), _aborted.Task).ConfigureAwait(false);
            }

            if (_aborted.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new WebSocketException(WebSocketError.InvalidState, "aborted");
            }
        }

        lock (_sentText)
        {
            if (messageType == WebSocketMessageType.Text)
            {
                var text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
                _sentText.Add(text);
                _sent.Add(text);
            }
            else
            {
                _sent.Add(buffer.AsSpan().ToArray());
            }
        }
    }

    private readonly struct Frame
    {
        public Frame(WebSocketMessageType type, byte[] payload)
        {
            Type = type;
            Payload = payload;
        }

        public WebSocketMessageType Type { get; }

        public byte[] Payload { get; }
    }
}
