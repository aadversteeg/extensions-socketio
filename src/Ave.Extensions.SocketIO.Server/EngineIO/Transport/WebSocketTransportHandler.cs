using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Server.EngineIO.Codec;

namespace Ave.Extensions.SocketIO.Server.EngineIO.Transport;

/// <summary>
/// Handles WebSocket transport for Engine.IO sessions.
/// </summary>
/// <remarks>
/// The receive loop is split in two: a PUMP that does nothing but read frames, and a per-connection
/// DISPATCHER task that runs the application handler chain one message at a time. Engine.IO control
/// frames ("2" ping / "3" pong) are handled by the pump itself, so the heartbeat can never end up
/// queued behind an application handler — a single slow handler used to stall the whole connection's
/// dispatch, which meant pongs arriving on time were not processed and the peer was killed for a
/// timeout it did not cause.
/// </remarks>
public class WebSocketTransportHandler : IWebSocketTransportHandler
{
    /// <summary>
    /// Capacity of the per-connection application-message queue. The queue is wait-to-write: a full
    /// queue backpressures the pump rather than dropping messages, because durable envelopes ride this
    /// path and losing one is worse than a slow connection. If it stays full past the pong budget, the
    /// connection dies by pong timeout — which is the correct outcome for a peer we cannot keep up with.
    /// </summary>
    private const int AppMessageQueueCapacity = 1024;

    /// <summary>
    /// How long the pump waits for the dispatcher to finish the queue once the connection ends, before it
    /// closes the session anyway. A handler that never returns must not keep its own connection open.
    /// </summary>
    private static readonly TimeSpan DispatcherDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<WebSocketTransportHandler> _logger;
    private readonly WebSocketFrameCodecV3 _frameCodecV3;
    private readonly WebSocketFrameCodecV4 _frameCodecV4;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebSocketTransportHandler"/> class.
    /// </summary>
    public WebSocketTransportHandler(
        ILogger<WebSocketTransportHandler> logger,
        WebSocketFrameCodecV3 frameCodecV3,
        WebSocketFrameCodecV4 frameCodecV4)
    {
        _logger = logger;
        _frameCodecV3 = frameCodecV3;
        _frameCodecV4 = frameCodecV4;
    }

    /// <inheritdoc />
    public async Task HandleAsync(WebSocket webSocket, IEngineIOSession session, CancellationToken cancellationToken)
    {
        var writer = AttachWebSocket(webSocket, session);

        await RunReceiveLoopAsync(webSocket, session, writer, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task HandleUpgradeAsync(WebSocket webSocket, IEngineIOSession session, CancellationToken cancellationToken)
    {
        // Step 1: Read probe ping from client ("2probe")
        var probeMessage = await ReceiveTextAsync(webSocket, cancellationToken).ConfigureAwait(false);
        if (probeMessage != "2probe")
        {
            _logger.LogWarning("Expected '2probe' during upgrade but got '{Message}'", probeMessage);
            return;
        }

        // Step 2: Send probe pong ("3probe")
        await SendTextAsync(webSocket, "3probe", cancellationToken).ConfigureAwait(false);

        // Step 3: Read upgrade packet ("5")
        var upgradeMessage = await ReceiveTextAsync(webSocket, cancellationToken).ConfigureAwait(false);
        if (upgradeMessage != "5")
        {
            _logger.LogWarning("Expected '5' (upgrade) during upgrade but got '{Message}'", upgradeMessage);
            return;
        }

        // Step 4: Send noop to flush polling ("6")
        await session.SendAsync("6", cancellationToken).ConfigureAwait(false);

        // Step 5: Complete upgrade
        session.UpgradeTransport();
        var writer = AttachWebSocket(webSocket, session);

        _logger.LogDebug("Transport upgraded to WebSocket for session {Sid}", session.Sid);

        // Continue with normal WebSocket message loop
        await RunReceiveLoopAsync(webSocket, session, writer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Hands the socket to the session's writer, the only code that writes to it from now on. Returns the writer.
    /// </summary>
    private Task AttachWebSocket(WebSocket webSocket, IEngineIOSession session)
    {
        return ((EngineIOSession)session).AttachWebSocket(
            (msg, ct) => SendWebSocketMessage(webSocket, session.Version, msg, ct),
            ct => CloseOutputAsync(webSocket, ct),
            webSocket.Abort);
    }

    private async Task RunReceiveLoopAsync(
        WebSocket webSocket, IEngineIOSession session, Task writer, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var frameCodec = GetFrameCodec(session.Version);

        var appMessages = Channel.CreateBounded<ProtocolMessage>(
            new BoundedChannelOptions(AppMessageQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

        // Cancelled by the dispatcher if a handler throws, so a failing handler still tears the
        // connection down instead of leaving the pump reading into a dead queue.
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var dispatcher = RunDispatchLoopAsync(session, appMessages.Reader, loopCts);

        try
        {
            // Reading goes on after an orderly close sent its close frame (CloseSent): the session ends when the peer
            // answers it, so what was written before it is not cut off.
            while ((webSocket.State == WebSocketState.Open || webSocket.State == WebSocketState.CloseSent)
                   && session.IsOpen && !loopCts.IsCancellationRequested)
            {
                var result = await webSocket.ReceiveAsync(
                    new ArraySegment<byte>(buffer), loopCts.Token).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // The session is closed in the finally, AFTER the queue has drained: closing first
                    // would make EngineIOSession.ReceiveAsync drop everything still queued.
                    if (webSocket.State == WebSocketState.CloseReceived)
                    {
                        await webSocket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure, "", cancellationToken).ConfigureAwait(false);
                    }
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string text;
                    if (result.EndOfMessage)
                    {
                        text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    }
                    else
                    {
                        using var ms = new MemoryStream();
                        ms.Write(buffer, 0, result.Count);
                        while (!result.EndOfMessage)
                        {
                            result = await webSocket.ReceiveAsync(
                                new ArraySegment<byte>(buffer), loopCts.Token).ConfigureAwait(false);
                            ms.Write(buffer, 0, result.Count);
                        }
                        text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    }

                    var message = new ProtocolMessage
                    {
                        Type = ProtocolMessageType.Text,
                        Text = text,
                    };

                    if (SendQueue.IsHeartbeatFrame(text))
                    {
                        // Handled on the pump: ping/pong must never wait behind application work.
                        await session.ReceiveAsync(message).ConfigureAwait(false);
                    }
                    else
                    {
                        await appMessages.Writer.WriteAsync(message, loopCts.Token).ConfigureAwait(false);
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    byte[] raw;
                    if (result.EndOfMessage)
                    {
                        raw = new byte[result.Count];
                        Buffer.BlockCopy(buffer, 0, raw, 0, result.Count);
                    }
                    else
                    {
                        using var ms = new MemoryStream();
                        ms.Write(buffer, 0, result.Count);
                        while (!result.EndOfMessage)
                        {
                            result = await webSocket.ReceiveAsync(
                                new ArraySegment<byte>(buffer), loopCts.Token).ConfigureAwait(false);
                            ms.Write(buffer, 0, result.Count);
                        }
                        raw = ms.ToArray();
                    }
                    var data = frameCodec.ReadFrame(raw);
                    await appMessages.Writer.WriteAsync(new ProtocolMessage
                    {
                        Type = ProtocolMessageType.Bytes,
                        Bytes = data,
                    }, loopCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "WebSocket error for session {Sid}", session.Sid);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown, and on a handler failure that cancelled the loop.
        }
        finally
        {
            appMessages.Writer.TryComplete();

            try
            {
                // The dispatcher owns the tail of the queue, so it gets the chance to deliver it before the
                // session closes; a handler failure surfaces here, the same way it used to surface out of
                // the pump. The wait is bounded: a handler that never returns must not keep the
                // connection, and every sender queued on it, alive.
                if (await WaitBoundedAsync(dispatcher, DispatcherDrainTimeout).ConfigureAwait(false))
                {
                    await dispatcher.ConfigureAwait(false);
                }
                else
                {
                    _logger.LogWarning(
                        "Message dispatch for session {Sid} did not finish within {Seconds}s of the connection ending; closing",
                        session.Sid, DispatcherDrainTimeout.TotalSeconds);

                    // Still observed when it ends; the dispatcher logged a failure itself.
                    _ = dispatcher.ContinueWith(
                        t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
            finally
            {
                if (session.IsOpen)
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }

                // The closed session ends its writer; the socket is not given back while the writer still has it.
                await writer.ConfigureAwait(false);
            }
        }
    }

    /// <summary>True when <paramref name="task"/> completed within <paramref name="timeout"/>.</summary>
    private static async Task<bool> WaitBoundedAsync(Task task, TimeSpan timeout)
    {
        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(task, Task.Delay(timeout, delayCts.Token)).ConfigureAwait(false);
        delayCts.Cancel();
        return completed == task;
    }

    /// <summary>
    /// Drains the application-message queue serially — one message at a time, in arrival order — so the
    /// ordering guarantees the single-threaded pump used to provide are unchanged.
    /// </summary>
    private async Task RunDispatchLoopAsync(
        IEngineIOSession session,
        ChannelReader<ProtocolMessage> reader,
        CancellationTokenSource loopCts)
    {
        try
        {
            while (await reader.WaitToReadAsync(loopCts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var message))
                {
                    await session.ReceiveAsync(message).ConfigureAwait(false);

                    if (!session.IsOpen)
                    {
                        // A handler closed the session (Engine.IO "1", socket.io disconnect). The pump is
                        // parked in ReceiveAsync and would otherwise sit there until the peer happens to
                        // send another frame, so wake it and let the connection tear down.
                        CancelLoop(loopCts);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Message dispatch failed for session {Sid}", session.Sid);
            CancelLoop(loopCts);
            throw;
        }
    }

    /// <summary>
    /// Wakes the pump. A dispatcher that outlived the bounded drain finds the pump gone and its token source
    /// disposed; there is nothing left to wake then, and that is not a dispatch failure.
    /// </summary>
    private static void CancelLoop(CancellationTokenSource loopCts)
    {
        try
        {
            loopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The pump has already ended.
        }
    }

    private async Task SendWebSocketMessage(
        WebSocket webSocket, EngineIOVersion version, ProtocolMessage message, CancellationToken cancellationToken)
    {
        if (webSocket.State != WebSocketState.Open) return;

        if (message.Type == ProtocolMessageType.Text && message.Text != null)
        {
            var bytes = Encoding.UTF8.GetBytes(message.Text);
            await webSocket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                true,
                cancellationToken).ConfigureAwait(false);
        }
        else if (message.Type == ProtocolMessageType.Bytes && message.Bytes != null)
        {
            var frameCodec = GetFrameCodec(version);
            var framedBytes = frameCodec.WriteFrame(message.Bytes);
            await webSocket.SendAsync(
                new ArraySegment<byte>(framedBytes),
                WebSocketMessageType.Binary,
                true,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CloseOutputAsync(WebSocket webSocket, CancellationToken cancellationToken)
    {
        // A peer that closed first gets its answer from the receive pump.
        if (webSocket.State != WebSocketState.Open) return;

        await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket webSocket, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        var result = await webSocket.ReceiveAsync(
            new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    private static async Task SendTextAsync(WebSocket webSocket, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await webSocket.SendAsync(
            new ArraySegment<byte>(bytes),
            WebSocketMessageType.Text,
            true,
            cancellationToken).ConfigureAwait(false);
    }

    private IWebSocketFrameCodec GetFrameCodec(EngineIOVersion version)
    {
        return version == EngineIOVersion.V3 ? (IWebSocketFrameCodec)_frameCodecV3 : _frameCodecV4;
    }
}
