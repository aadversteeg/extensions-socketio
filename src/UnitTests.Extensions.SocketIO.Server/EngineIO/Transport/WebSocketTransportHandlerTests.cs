using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Server;
using Ave.Extensions.SocketIO.Server.EngineIO;
using Ave.Extensions.SocketIO.Server.EngineIO.Codec;
using Ave.Extensions.SocketIO.Server.EngineIO.Transport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO.Transport;

/// <summary>
/// The WebSocket receive path is split into a pump (reads frames, handles Engine.IO ping/pong itself) and
/// a per-connection dispatcher (runs application handlers serially off a bounded queue). These tests pin
/// the two properties that split exists for: the heartbeat survives a handler that blocks for longer than
/// the pong budget, and application messages are still delivered strictly in arrival order.
/// </summary>
public class WebSocketTransportHandlerTests
{
    private readonly WebSocketTransportHandler _sut = new(
        NullLogger<WebSocketTransportHandler>.Instance,
        new WebSocketFrameCodecV3(),
        new WebSocketFrameCodecV4());

    private static EngineIOSession NewSession() =>
        new("sid-1", EngineIOVersion.V4, TransportProtocol.WebSocket);

    private static async Task WithTimeoutAsync(Task task, int timeoutMs, string because)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        completed.Should().BeSameAs(task, because);
        await task;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    [Fact(DisplayName = "WST-001: pongs are handled while an application handler blocks past the pong timeout")]
    public async Task WST001()
    {
        // The client answers every 200ms, comfortably inside the 400ms pong budget — so the only way this
        // connection can die is the server failing to PROCESS a pong that arrived on time.
        var options = new SocketIOServerOptions { PingInterval = 100, PingTimeout = 400 };
        var session = NewSession();
        using var heartbeat = new HeartbeatV4Manager(options, NullLogger<HeartbeatV4Manager>.Instance);

        var pongs = 0;
        var handlerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Mirrors SocketIOMiddleware's routing: control packets go to the heartbeat, everything else is
        // application work — here, work that blocks for many times the pong budget.
        session.OnMessage = msg =>
        {
            if (msg.Text == "2") { heartbeat.HandlePing(); return Task.CompletedTask; }
            if (msg.Text == "3") { Interlocked.Increment(ref pongs); heartbeat.HandlePong(); return Task.CompletedTask; }

            handlerEntered.TrySetResult(true);
            return releaseHandler.Task;
        };
        heartbeat.Start(session);

        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        socket.QueueText("42[\"slow-event\",{}]");
        await WithTimeoutAsync(handlerEntered.Task, 2000, "the application handler must have started");

        // The client keeps answering on time for well over 2x PingTimeout while the handler is stuck.
        for (var i = 0; i < 10; i++)
        {
            socket.QueueText("3");
            await Task.Delay(200);
        }

        pongs.Should().BeGreaterThanOrEqualTo(5, "pongs must not queue behind application work");
        session.IsOpen.Should().BeTrue("a client that answers on time must not be killed for a pong timeout");
        socket.SentText.Should().Contain("2", "the server should still have been pinging");

        releaseHandler.TrySetResult(true);
        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "WST-002: interleaved text and binary application messages keep strict FIFO order")]
    public async Task WST002()
    {
        var session = NewSession();
        var received = new List<string>();
        var pongs = 0;
        var dispatched = 0;

        session.OnMessage = async msg =>
        {
            // Control packets return immediately, as SocketIOMiddleware does; they must never appear in
            // the application sequence.
            if (msg.Type == ProtocolMessageType.Text && msg.Text == "3")
            {
                Interlocked.Increment(ref pongs);
                return;
            }

            // The first message is deliberately far slower than the rest: anything that dispatches
            // concurrently would let the fast ones overtake it, and the order below would not hold.
            var index = Interlocked.Increment(ref dispatched) - 1;
            await Task.Delay(index == 0 ? 300 : 5);
            var label = msg.Type == ProtocolMessageType.Text
                ? msg.Text!
                : Encoding.UTF8.GetString(msg.Bytes!);
            lock (received) { received.Add(label); }
        };

        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        var expected = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            if (i % 2 == 0)
            {
                var text = $"42[\"e{i}\"]";
                expected.Add(text);
                socket.QueueText(text);
            }
            else
            {
                var label = $"bin-{i}";
                expected.Add(label);
                socket.QueueBinary(Encoding.UTF8.GetBytes(label));
            }

            // A pong in the middle of the stream: handled by the pump, so it must not appear in the
            // application sequence at all.
            socket.QueueText("3");
        }

        await WaitUntilAsync(() => { lock (received) { return received.Count >= expected.Count; } }, 5000);

        List<string> observed;
        lock (received) { observed = received.ToList(); }
        observed.Should().Equal(expected, "application messages must be delivered one at a time, in arrival order");
        Volatile.Read(ref pongs).Should().BeGreaterThan(0, "the interleaved pongs were still delivered, just not queued");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "WST-003: close waits for the dispatcher — queued messages are delivered, no task is left running")]
    public async Task WST003()
    {
        var session = NewSession();
        var delivered = new List<string>();
        var inFlight = 0;
        var maxInFlight = 0;

        session.OnMessage = async msg =>
        {
            var current = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, current);
            await Task.Delay(200);
            lock (delivered) { delivered.Add(msg.Text!); }
            Interlocked.Decrement(ref inFlight);
        };

        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        socket.QueueText("42[\"a\"]");
        socket.QueueText("42[\"b\"]");
        socket.QueueText("42[\"c\"]");
        socket.QueueClose();

        await WithTimeoutAsync(loop, 10000, "the receive loop must finish");

        // The loop only returns once the dispatcher has finished, so nothing is still running behind it.
        lock (delivered)
        {
            delivered.Should().Equal(new[] { "42[\"a\"]", "42[\"b\"]", "42[\"c\"]" },
                "queued messages must still be delivered when the peer closes");
        }
        Volatile.Read(ref inFlight).Should().Be(0, "no dispatch may outlive the receive loop");
        maxInFlight.Should().Be(1, "the dispatcher runs one message at a time");
        session.IsOpen.Should().BeFalse("the session is closed once the queue has drained");
    }

    [Fact(DisplayName = "WST-004: a throwing handler tears the connection down instead of faulting silently")]
    public async Task WST004()
    {
        var session = NewSession();
        session.OnMessage = _ => throw new InvalidOperationException("handler boom");

        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        socket.QueueText("42[\"explodes\"]");

        var act = async () => await WithTimeoutAsync(loop, 5000, "the failure must surface out of the receive loop");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler boom");
        session.IsOpen.Should().BeFalse("a failed dispatch closes the session, as it did when the pump ran handlers");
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
