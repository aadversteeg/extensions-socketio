using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Client.Infrastructure;
using Ave.Extensions.SocketIO.Client.Observers;
using Ave.Extensions.SocketIO.Client.Protocol.WebSocket;
using Ave.Extensions.SocketIO.Client.Session;
using Ave.Extensions.SocketIO.Client.Session.EngineIOAdapter;
using Ave.Extensions.SocketIO.Client.Session.WebSocket;
using Ave.Extensions.SocketIO.Client.Session.WebSocket.EngineIOAdapter;
using Ave.Extensions.SocketIO.Messages;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Serialization;
using Ave.Extensions.SocketIO.Serialization.Decapsulation;
using Ave.Extensions.SocketIO.Serialization.SystemTextJson;

namespace UnitTests.Extensions.SocketIO.Client.Protocol.WebSocket;

/// <summary>
/// The client receive path is a pump (reads frames, answers Engine.IO heartbeat itself) plus a
/// dispatcher task that runs the message chain one message at a time. These tests pin why: a client
/// whose application handler is busy must still answer the server's ping, or the server kills a
/// connection that was never actually unresponsive — and the client reconnects straight back into the
/// same wedge.
/// </summary>
public class WebSocketAdapterPumpTests
{
    /// <summary>Feeds frames to the pump and records what the client wrote back.</summary>
    private sealed class FakeClientAdapter : IWebSocketClientAdapter
    {
        private readonly Channel<WebSocketMessage> _inbound = Channel.CreateUnbounded<WebSocketMessage>();
        private readonly List<string> _sentText = new();
        private Exception? _failAfterQueue;

        public IReadOnlyList<string> SentText
        {
            get { lock (_sentText) { return _sentText.ToArray(); } }
        }

        public void QueueText(string text) => _inbound.Writer.TryWrite(new WebSocketMessage
        {
            Type = WebSocketMessageType.Text,
            Bytes = Encoding.UTF8.GetBytes(text),
        });

        public void QueueBinary(byte[] payload) => _inbound.Writer.TryWrite(new WebSocketMessage
        {
            Type = WebSocketMessageType.Binary,
            Bytes = payload,
        });

        /// <summary>After the queued frames are consumed, the socket fails — the server-closed path.</summary>
        public void FailWhenDrained(Exception exception) => _failAfterQueue = exception;

        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<WebSocketMessage> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (_failAfterQueue != null && _inbound.Reader.Count == 0)
            {
                throw _failAfterQueue;
            }

            return await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task SendAsync(byte[] data, WebSocketMessageType messageType, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
            {
                lock (_sentText) { _sentText.Add(Encoding.UTF8.GetString(data)); }
            }

            return Task.CompletedTask;
        }

        public void SetDefaultHeader(string name, string value)
        {
        }
    }

    private sealed class RecordingObserver : IMyObserver<ProtocolMessage>
    {
        private readonly Func<ProtocolMessage, Task> _onMessage;

        public RecordingObserver(Func<ProtocolMessage, Task> onMessage) => _onMessage = onMessage;

        public Task OnNextAsync(ProtocolMessage message) => _onMessage(message);
    }

    private sealed class MessageObserver : IMyObserver<IMessage>
    {
        private readonly Func<IMessage, Task> _onMessage;

        public MessageObserver(Func<IMessage, Task> onMessage) => _onMessage = onMessage;

        public Task OnNextAsync(IMessage message) => _onMessage(message);
    }

    private static WebSocketAdapter NewAdapter(IWebSocketClientAdapter clientAdapter) =>
        new(new Mock<ILogger<WebSocketAdapter>>().Object, clientAdapter);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    [Fact(DisplayName = "WSP-001: the client answers a ping while an application handler is blocked")]
    public async Task WSP001()
    {
        // Full client chain: adapter → session → Engine.IO v4 adapter → pong on the wire.
        var clientAdapter = new FakeClientAdapter();
        using var wsAdapter = NewAdapter(clientAdapter);

        var delay = new Mock<IDelay>();
        delay.Setup(d => d.DelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>((_, ct) =>
            {
                var tcs = new TaskCompletionSource<bool>();
                ct.Register(() => tcs.TrySetCanceled());
                return tcs.Task;
            });

        var serializer = new SystemJsonSerializer(new Decapsulator(), new JsonSerializerOptions());
        var engineIOAdapter = new WebSocketEngineIO4Adapter(
            new Mock<IStopwatch>().Object, serializer, delay.Object, wsAdapter);

        var engineIOAdapterFactory = new Mock<IEngineIOAdapterFactory>();
        engineIOAdapterFactory
            .Setup(f => f.Create<IWebSocketEngineIOAdapter>(It.IsAny<EngineIOCompatibility>()))
            .Returns(engineIOAdapter);

        var messageAdapterFactory = new EngineIOMessageAdapterFactory(
            _ => new SystemJsonEngineIO4MessageAdapter());

        var session = new WebSocketSession(
            new Mock<ILogger<WebSocketSession>>().Object,
            engineIOAdapterFactory.Object,
            wsAdapter,
            serializer,
            messageAdapterFactory);

        session.Options = new SessionOptions
        {
            ServerUri = new Uri("http://localhost"),
            EngineIO = EngineIOVersion.V4,
            Timeout = TimeSpan.FromSeconds(5),
        };

        var handlerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Stands in for a user `On("...")` handler that takes far longer than the ping budget.
        session.Subscribe(new MessageObserver(message =>
        {
            if (message.Type != MessageType.Event) return Task.CompletedTask;
            handlerEntered.TrySetResult(true);
            return releaseHandler.Task;
        }));

        await wsAdapter.ConnectAsync(new Uri("ws://localhost"), CancellationToken.None);

        clientAdapter.QueueText("42[\"slow-event\",{}]");
        var entered = await Task.WhenAny(handlerEntered.Task, Task.Delay(5000));
        entered.Should().BeSameAs(handlerEntered.Task, "the application handler must have started");

        // Server pings while the handler is still stuck.
        clientAdapter.QueueText("2");
        await WaitUntilAsync(() => clientAdapter.SentText.Contains("3"), 5000);

        clientAdapter.SentText.Should().Contain("3", "the pong must not queue behind application work");
        handlerEntered.Task.IsCompleted.Should().BeTrue();
        releaseHandler.Task.IsCompleted.Should().BeFalse("the handler is still blocked — that is the point");

        releaseHandler.TrySetResult(true);
        engineIOAdapter.Dispose();
    }

    [Fact(DisplayName = "WSP-002: text, binary and ack frames keep strict FIFO order under a slow handler")]
    public async Task WSP002()
    {
        var clientAdapter = new FakeClientAdapter();
        using var wsAdapter = NewAdapter(clientAdapter);

        var appOrder = new List<string>();
        var pings = 0;
        var dispatched = 0;

        wsAdapter.Subscribe(new RecordingObserver(async message =>
        {
            if (message.Type == ProtocolMessageType.Text && message.Text == "2")
            {
                Interlocked.Increment(ref pings);
                return;
            }

            // The first message is far slower than the rest: anything dispatching concurrently would
            // let the later ones overtake it.
            var index = Interlocked.Increment(ref dispatched) - 1;
            await Task.Delay(index == 0 ? 300 : 5);

            var label = message.Type == ProtocolMessageType.Text
                ? message.Text!
                : Encoding.UTF8.GetString(message.Bytes!);
            lock (appOrder) { appOrder.Add(label); }
        }));

        await wsAdapter.ConnectAsync(new Uri("ws://localhost"), CancellationToken.None);

        var expected = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            if (i % 3 == 1)
            {
                var label = $"bin-{i}";
                expected.Add(label);
                clientAdapter.QueueBinary(Encoding.UTF8.GetBytes(label));
            }
            else
            {
                // Mix events and acks — an ack overtaking its event would be a user-visible reorder.
                var text = i % 3 == 0 ? $"42[\"e{i}\"]" : $"43{i}[\"ack\"]";
                expected.Add(text);
                clientAdapter.QueueText(text);
            }

            clientAdapter.QueueText("2");
        }

        await WaitUntilAsync(() => { lock (appOrder) { return appOrder.Count >= expected.Count; } }, 10000);

        List<string> observed;
        lock (appOrder) { observed = appOrder.ToList(); }
        observed.Should().Equal(expected, "application messages must be delivered one at a time, in arrival order");
        Volatile.Read(ref pings).Should().BeGreaterThan(0, "heartbeat frames are delivered too — just not queued");
    }

    [Fact(DisplayName = "WSP-003: a server-side close drains the queue and completes the dispatcher")]
    public async Task WSP003()
    {
        var clientAdapter = new FakeClientAdapter();
        using var wsAdapter = NewAdapter(clientAdapter);

        var delivered = new List<string>();
        var inFlight = 0;
        var maxInFlight = 0;
        var disconnects = 0;

        wsAdapter.OnDisconnected = () => Interlocked.Increment(ref disconnects);
        wsAdapter.Subscribe(new RecordingObserver(async message =>
        {
            var current = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, current);
            await Task.Delay(150);
            lock (delivered) { delivered.Add(message.Text!); }
            Interlocked.Decrement(ref inFlight);
        }));

        await wsAdapter.ConnectAsync(new Uri("ws://localhost"), CancellationToken.None);

        clientAdapter.QueueText("42[\"a\"]");
        clientAdapter.QueueText("42[\"b\"]");
        clientAdapter.QueueText("42[\"c\"]");
        clientAdapter.FailWhenDrained(new InvalidOperationException("socket closed"));

        await WaitUntilAsync(() => { lock (delivered) { return delivered.Count >= 3; } }, 10000);

        lock (delivered)
        {
            delivered.Should().Equal(new[] { "42[\"a\"]", "42[\"b\"]", "42[\"c\"]" },
                "frames already queued must still be delivered when the socket dies");
        }
        maxInFlight.Should().Be(1, "the dispatcher runs one message at a time");
        Volatile.Read(ref disconnects).Should().BeGreaterThan(0, "the receive failure still disconnects");

        // Nothing is left running behind the connection: further frames are never dispatched.
        var deliveredAtTeardown = delivered.Count;
        wsAdapter.Dispose();
        clientAdapter.QueueText("42[\"after-close\"]");
        await Task.Delay(300);
        lock (delivered) { delivered.Should().HaveCount(deliveredAtTeardown, "the dispatcher is gone with the connection"); }
    }

    [Fact(DisplayName = "WSP-004: concurrent sends never overlap on the client socket")]
    public async Task WSP004()
    {
        const int Senders = 50;

        var overlaps = 0;
        var inSend = 0;
        var clientAdapter = new Mock<IWebSocketClientAdapter>();
        clientAdapter
            .Setup(c => c.SendAsync(It.IsAny<byte[]>(), It.IsAny<WebSocketMessageType>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref inSend) > 1) Interlocked.Increment(ref overlaps);
                await Task.Yield();
                await Task.Delay(1);
                Interlocked.Decrement(ref inSend);
            });

        using var wsAdapter = NewAdapter(clientAdapter.Object);

        var sends = Enumerable.Range(0, Senders)
            .Select(i => Task.Run(() => wsAdapter.SendAsync(
                new ProtocolMessage { Type = ProtocolMessageType.Text, Text = $"4{i}" }, CancellationToken.None)))
            .ToArray();

        await Task.WhenAll(sends);

        Volatile.Read(ref overlaps).Should().Be(0,
            "the pump (pong), the dispatcher (acks) and application threads all send on one socket");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value)
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current) return;
        }
    }
}
