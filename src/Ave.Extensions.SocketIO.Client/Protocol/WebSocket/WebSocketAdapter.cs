using System;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Protocol;

namespace Ave.Extensions.SocketIO.Client.Protocol.WebSocket;

/// <summary>
/// WebSocket transport adapter implementation.
/// </summary>
/// <remarks>
/// The receive path is split in two: a PUMP that does nothing but read frames off the socket, and a
/// DISPATCHER task that runs the message chain (deserialize → session → application handlers) one
/// message at a time. Engine.IO heartbeat frames are handled by the pump itself, so a slow application
/// handler can never delay the pong — that delay is what made a busy client miss pings it had every
/// intention of answering, get killed at the server's ping timeout, reconnect, and wedge again on the
/// next queued request.
/// </remarks>
public class WebSocketAdapter : ProtocolAdapter, IWebSocketAdapter, IDisposable
{
    /// <summary>
    /// Capacity of the inbound application-message queue. Wait-to-write, never drop: acks and durable
    /// event payloads ride this path. A queue that stays full simply backpressures the pump, which is
    /// the same shape the transport already has when the peer outruns us.
    /// </summary>
    private const int AppMessageQueueCapacity = 1024;

    private readonly ILogger<WebSocketAdapter> _logger;
    private readonly IWebSocketClientAdapter _clientAdapter;
    private readonly CancellationTokenSource _receiveCancellationTokenSource = new CancellationTokenSource();

    /// <summary>
    /// Serializes outbound sends. Concurrent sends on one <c>ClientWebSocket</c> are illegal, and after
    /// the pump/dispatch split the senders are: the pump (pong, from the heartbeat fast path), the
    /// dispatcher (acks emitted by application handlers), and any application thread calling emit.
    /// </summary>
    /// <remarks>
    /// Never disposed: a disposed <see cref="SemaphoreSlim"/> never completes the waiters already parked on
    /// it, so disposing it would strand every queued send for good. Waiters leave through
    /// <see cref="_lifetime"/> instead.
    /// </remarks>
    private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);

    /// <summary>
    /// Cancelled by <see cref="Dispose"/>. Every send links it into its wait for the gate and into its write,
    /// so disposing releases all of them at once. Not disposed for the same reason as the gate; it owns no
    /// timer, so there is nothing to free.
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebSocketAdapter"/> class.
    /// </summary>
    public WebSocketAdapter(ILogger<WebSocketAdapter> logger, IWebSocketClientAdapter clientAdapter)
    {
        _logger = logger;
        _clientAdapter = clientAdapter;
    }

    /// <inheritdoc />
    public async Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        await _clientAdapter.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        var token = _receiveCancellationTokenSource.Token;

        var appMessages = Channel.CreateBounded<ProtocolMessage>(
            new BoundedChannelOptions(AppMessageQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

        var dispatcher = RunDispatchLoopAsync(appMessages.Reader, token);
        _ = ReceiveAsync(appMessages.Writer, dispatcher, token).ConfigureAwait(false);
    }

    private async Task ReceiveAsync(
        ChannelWriter<ProtocolMessage> writer, Task dispatcher, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var message = await _clientAdapter.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    var protocolMessage = new ProtocolMessage();
                    switch (message.Type)
                    {
                        case WebSocketMessageType.Text:
                            protocolMessage.Type = ProtocolMessageType.Text;
                            protocolMessage.Text = Encoding.UTF8.GetString(message.Bytes);
                            break;
                        case WebSocketMessageType.Binary:
                            protocolMessage.Type = ProtocolMessageType.Bytes;
                            protocolMessage.Bytes = message.Bytes;
                            break;
                        default:
                            throw new ArgumentException();
                    }

                    if (protocolMessage.Type == ProtocolMessageType.Text
                        && IsHeartbeatFrame(protocolMessage.Text))
                    {
                        // Handled on the pump: the pong must not wait behind application work.
                        await OnNextAsync(protocolMessage).ConfigureAwait(false);
                    }
                    else
                    {
                        await writer.WriteAsync(protocolMessage, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogError("Failed to receive message");
                    _logger.LogError(e.ToString());
                    OnDisconnected();
                    throw;
                }
            }
        }
        finally
        {
            // Both teardown paths land here — cancellation and the rethrow above — so the dispatcher is
            // completed and awaited exactly once and never outlives the connection.
            writer.TryComplete();
            await dispatcher.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Engine.IO ping ("2") and pong ("3") packets. Recognised before the serializer, because the whole
    /// point is that they never enter the application queue.
    /// </summary>
    private static bool IsHeartbeatFrame(string? text) => text == "2" || text == "3";

    /// <summary>
    /// Drains the inbound application queue serially — one message at a time, in arrival order — so the
    /// ordering the single-threaded receive loop used to provide is unchanged.
    /// </summary>
    private async Task RunDispatchLoopAsync(ChannelReader<ProtocolMessage> reader, CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out var message))
                {
                    await OnNextAsync(message).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on teardown.
        }
        catch (Exception e)
        {
            // A handler that throws used to kill the receive loop and disconnect; it still does.
            _logger.LogError("Failed to dispatch message");
            _logger.LogError(e.ToString());
            OnDisconnected();
            CancelReceive();
        }
    }

    private void CancelReceive()
    {
        try
        {
            _receiveCancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed; the pump is gone either way.
        }
    }

    /// <inheritdoc />
    public async Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        var isTextButNull = message.Type == ProtocolMessageType.Text && message.Text == null;
        var isBytesButNull = message.Type == ProtocolMessageType.Bytes && message.Bytes == null;
        if (isTextButNull || isBytesButNull)
        {
            throw new ArgumentNullException();
        }

        if (_disposed) return;

        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var holdsGate = false;
        try
        {
            await _sendGate.WaitAsync(sendCts.Token).ConfigureAwait(false);
            holdsGate = true;

            // Re-checked inside the gate: a send can be handed the gate by the write that dispose just
            // cancelled, before its own cancellation lands.
            if (_lifetime.IsCancellationRequested) return;

            _logger.LogDebug("Sending {type} message...", message.Type);
            if (message.Type == ProtocolMessageType.Text)
            {
                var data = Encoding.UTF8.GetBytes(message.Text!);
                await _clientAdapter.SendAsync(data, WebSocketMessageType.Text, sendCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _clientAdapter
                    .SendAsync(message.Bytes!, WebSocketMessageType.Binary, sendCts.Token)
                    .ConfigureAwait(false);
            }
            _logger.LogDebug("Sent {type} message.", message.Type);
        }
        catch (Exception) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Disposed while this send waited or wrote. Dropped, the same as a send after dispose.
        }
        finally
        {
            if (holdsGate) _sendGate.Release();
        }
    }

    /// <inheritdoc />
    public override void SetDefaultHeader(string name, string value) => _clientAdapter.SetDefaultHeader(name, value);

    /// <summary>
    /// Disposes resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _receiveCancellationTokenSource.Cancel();
        _receiveCancellationTokenSource.Dispose();
    }
}
