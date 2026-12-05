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
    private readonly TaskCompletionSource<bool> _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocketState _state = WebSocketState.Open;
    private int _sendsEntered;

    public override WebSocketCloseStatus? CloseStatus { get; }

    public override string? CloseStatusDescription { get; }

    public override WebSocketState State => _state;

    public override string? SubProtocol { get; }

    /// <summary>Text frames the server wrote to this socket, in order (pings, acks, events).</summary>
    public IReadOnlyList<string> SentText
    {
        get { lock (_sentText) { return _sentText.ToArray(); } }
    }

    /// <summary>
    /// When set, every write parks until the socket is aborted or the write's token is cancelled — a peer
    /// that has stopped reading, with the TCP window full.
    /// </summary>
    public bool BlockSends { get; set; }

    /// <summary>Number of writes that have started (blocked ones included).</summary>
    public int SendsEntered => Volatile.Read(ref _sendsEntered);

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
        _inbound.Writer.TryComplete(new WebSocketException(WebSocketError.InvalidState, "aborted"));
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
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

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
            _state = WebSocketState.CloseReceived;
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

        if (BlockSends)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.WhenAny(_aborted.Task, cancelled.Task).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new WebSocketException(WebSocketError.InvalidState, "aborted");
        }

        if (messageType == WebSocketMessageType.Text)
        {
            var text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
            lock (_sentText) { _sentText.Add(text); }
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
