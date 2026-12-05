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
using Ave.Extensions.SocketIO.Server.Middleware;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    [Fact(DisplayName = "WST-005: closing the session completes every sender queued behind a blocked write; the pump ends")]
    public async Task WST005()
    {
        const int Waiters = 40;

        var session = NewSession();
        session.OnClose = session.Dispose; // what the session store does when a session closes
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        var holder = session.SendAsync("42[\"first\"]", CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        socket.SendsEntered.Should().Be(1, "the first write must be parked on the stalled socket");

        var waiters = Enumerable
            .Range(0, Waiters)
            .Select(i => session.SendAsync($"42[\"e{i}\"]", CancellationToken.None))
            .ToArray();
        await Task.Delay(100);
        waiters.Should().OnlyContain(t => !t.IsCompleted, "every other sender queues behind the parked write");

        await session.CloseAsync();

        await WithTimeoutAsync(Task.WhenAll(waiters.Append(holder)), 1000,
            "a closed session must release the parked write and every queued sender within 1 s");
        await WithTimeoutAsync(loop, 1000, "the receive pump must end once its session is closed");
        socket.SendsEntered.Should().Be(1, "nothing is written after the close");
    }

    [Fact(DisplayName = "WST-006: a handler that never returns does not keep the connection from closing")]
    public async Task WST006()
    {
        var session = NewSession();
        var handlerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnMessage = _ =>
        {
            handlerEntered.TrySetResult(true);
            return never.Task;
        };

        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        socket.QueueText("42[\"stuck\"]");
        await WithTimeoutAsync(handlerEntered.Task, 2000, "the handler must have started");
        socket.QueueClose();

        await WithTimeoutAsync(loop, 8000, "the pump waits for the dispatcher only for a bounded time");
        session.IsOpen.Should().BeFalse("the session is closed even though its dispatcher is stuck");

        never.TrySetResult(true);
    }

    [Fact(DisplayName = "WST-007: a send that misses the deadline closes the session and throws; the senders behind it complete")]
    public async Task WST007()
    {
        var logger = new ListLogger<WebSocketTransportHandler>();
        var sut = new WebSocketTransportHandler(
            logger, new WebSocketFrameCodecV3(), new WebSocketFrameCodecV4(),
            new SocketIOServerOptions { SendTimeout = 300 });

        var session = NewSession();
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = sut.HandleAsync(socket, session, CancellationToken.None);

        var started = DateTime.UtcNow;
        var holder = session.SendAsync("42[\"first\"]", CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        var sends = Enumerable
            .Range(0, 5)
            .Select(i => session.SendAsync($"42[\"e{i}\"]", CancellationToken.None))
            .Prepend(holder)
            .ToArray();

        var all = Task.WhenAll(sends);
        var completed = await Task.WhenAny(all, Task.Delay(2000));
        completed.Should().BeSameAs(all, "every send is bounded by the deadline");
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromMilliseconds(1500), "the deadline is 300 ms");

        // The deadline bounds the write in flight: the holder misses it and reports it; the senders behind it
        // were waiting for the gate when the session closed.
        holder.IsFaulted.Should().BeTrue("the sender whose write missed the deadline reports it");
        sends.Count(t => t.IsFaulted && t.Exception!.InnerException is TimeoutException).Should().Be(1,
            "exactly one sender reports the missed deadline");
        sends.Count(t => t.Status == TaskStatus.RanToCompletion).Should().Be(sends.Length - 1,
            "the others complete quietly, as on any closed session");
        session.IsOpen.Should().BeFalse("a missed deadline closes the session");
        await WithTimeoutAsync(loop, 1000, "the receive pump ends with its session");
        logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).Should().Equal(
            new[] { "Send timeout for session sid-1 after 0.3s; closing" }, "one warning per closed session");
    }

    [Fact(DisplayName = "WST-008: the send deadline defaults to 5 s")]
    public void WST008()
    {
        new SocketIOServerOptions().SendTimeout.Should().Be(5000);
    }

    [Fact(DisplayName = "WST-009: the send deadline configured through AddSocketIO reaches the transport")]
    public async Task WST009()
    {
        using var provider = new ServiceCollection()
            .AddSocketIO(o => o.SendTimeout = 300)
            .BuildServiceProvider();
        var sut = provider.GetRequiredService<IWebSocketTransportHandler>();

        var session = NewSession();
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = sut.HandleAsync(socket, session, CancellationToken.None);

        var send = async () => await WithTimeoutAsync(
            session.SendAsync("42[\"first\"]", CancellationToken.None), 2000, "the configured deadline applies");
        await send.Should().ThrowAsync<TimeoutException>();
        await WithTimeoutAsync(loop, 1000, "the receive pump ends with its session");
    }

    [Fact(DisplayName = "WST-010: the sender whose write missed the deadline reports it, also when the pump closed the session first")]
    public async Task WST010()
    {
        var logger = new ListLogger<WebSocketTransportHandler>();
        var sut = new WebSocketTransportHandler(
            logger, new WebSocketFrameCodecV3(), new WebSocketFrameCodecV4(),
            new SocketIOServerOptions { SendTimeout = 300 });

        var session = NewSession();
        var closes = 0;
        session.OnClose = () => Interlocked.Increment(ref closes);

        // A real socket leaves the order to chance; this one fixes it to the common case: the cancelled write
        // aborts the socket, the pump's read fails at once and the pump closes the session, all before the
        // write's own exception reaches the sender.
        var socket = new FakeWebSocket { BlockSends = true };
        socket.OnSendCancelled = () => WaitUntilAsync(() => !session.IsOpen, 2000);
        var loop = sut.HandleAsync(socket, session, CancellationToken.None);

        var send = async () => await WithTimeoutAsync(
            session.SendAsync("42[\"first\"]", CancellationToken.None), 2000, "the send is bounded by the deadline");
        await send.Should().ThrowAsync<TimeoutException>();

        await WithTimeoutAsync(loop, 1000, "the receive pump ends with its session");
        Volatile.Read(ref closes).Should().Be(1, "the session is closed once");
        logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).Should().Equal(
            new[] { "Send timeout for session sid-1 after 0.3s; closing" }, "the missed deadline is logged once");
    }

    [Fact(DisplayName = "WST-011: the send deadline does not cut a slow peer that keeps taking writes, however long the queue behind it")]
    public async Task WST011()
    {
        // 40 writes of 50 ms each, all queued at once: about 2 s in total against a 1 s deadline. Each write
        // makes progress well inside the deadline, so nothing is dropped. No heartbeat runs here; on Engine.IO
        // v4 the pong timeout still bounds such a queue (see SocketIOServerOptions.PingTimeout).
        const int Sends = 40;
        var logger = new ListLogger<WebSocketTransportHandler>();
        var sut = new WebSocketTransportHandler(
            logger, new WebSocketFrameCodecV3(), new WebSocketFrameCodecV4(),
            new SocketIOServerOptions { SendTimeout = 1000 });

        var session = NewSession();
        var socket = new FakeWebSocket { SendDelay = TimeSpan.FromMilliseconds(50) };
        var loop = sut.HandleAsync(socket, session, CancellationToken.None);

        var started = DateTime.UtcNow;
        var sends = Enumerable
            .Range(0, Sends)
            .Select(i => session.SendAsync($"42[\"e{i}\"]", CancellationToken.None))
            .ToArray();
        await WithTimeoutAsync(Task.WhenAll(sends), 20_000, "every send completes");
        (DateTime.UtcNow - started).Should().BeGreaterThan(TimeSpan.FromMilliseconds(1000),
            "the queue must take longer than the deadline, or the test proved nothing");

        session.IsOpen.Should().BeTrue("the send deadline does not cut a peer that keeps making progress");
        socket.SentText.Should().HaveCount(Sends, "nothing is dropped");
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "WST-012: a handler that returns after the bounded drain logs no dispatch failure")]
    public async Task WST012()
    {
        var logger = new ListLogger<WebSocketTransportHandler>();
        var sut = new WebSocketTransportHandler(
            logger, new WebSocketFrameCodecV3(), new WebSocketFrameCodecV4());

        var session = NewSession();
        var handlerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = 0;
        session.OnMessage = async _ =>
        {
            handlerEntered.TrySetResult(true);
            await release.Task;
            Interlocked.Increment(ref handled);
        };

        var socket = new FakeWebSocket();
        var loop = sut.HandleAsync(socket, session, CancellationToken.None);

        socket.QueueText("42[\"slow\"]");
        await WithTimeoutAsync(handlerEntered.Task, 2000, "the handler must have started");
        socket.QueueClose();
        await WithTimeoutAsync(loop, 8000, "the pump waits for the dispatcher only for a bounded time");

        // The pump is gone; now the handler returns and the dispatcher finds the session closed.
        release.TrySetResult(true);
        await WaitUntilAsync(() => Volatile.Read(ref handled) == 1, 2000);
        await Task.Delay(200);

        Volatile.Read(ref handled).Should().Be(1, "the handler did return");
        logger.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle(
            "the bounded drain is logged once");
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error,
            "a handler that finishes late on a closed session is not a dispatch failure");
    }

    [Fact(DisplayName = "WST-013: closing an idle session from outside ends the pump; the socket is aborted")]
    public async Task WST013()
    {
        // No write in flight, a peer that sends nothing: what a pong timeout closes. Only aborting the
        // socket ends the pump's pending read.
        var session = NewSession();
        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);
        await Task.Delay(100);

        await session.CloseAsync();

        await WithTimeoutAsync(loop, 1000, "the receive pump must end once its session is closed");
        socket.State.Should().Be(System.Net.WebSockets.WebSocketState.Aborted, "the close aborts the socket");
    }

    [Fact(DisplayName = "WST-014: a logger that throws on the send-timeout warning does not stop the session from closing")]
    public async Task WST014()
    {
        var sut = new WebSocketTransportHandler(
            new ThrowingLogger(), new WebSocketFrameCodecV3(), new WebSocketFrameCodecV4(),
            new SocketIOServerOptions { SendTimeout = 300 });

        var session = NewSession();
        var closes = 0;
        session.OnClose = () => Interlocked.Increment(ref closes);

        // The pump's read stays pending after the abort, so the sender whose write missed the deadline is the
        // one that closes the session; the pump cannot run the close callback in its place.
        var socket = new FakeWebSocket { BlockSends = true, AbortLeavesReadPending = true };
        using var stop = new CancellationTokenSource();
        var loop = sut.HandleAsync(socket, session, stop.Token);

        var send = session.SendAsync("42[\"first\"]", CancellationToken.None);
        var completed = await Task.WhenAny(send, Task.Delay(2000));
        completed.Should().BeSameAs(send, "the send is bounded by the deadline");
        send.IsFaulted.Should().BeTrue("the sender still gets a failure");
        session.IsOpen.Should().BeFalse("a missed deadline closes the session");
        Volatile.Read(ref closes).Should().Be(1, "the close callback runs, so the session is unregistered");

        stop.Cancel();
        await WithTimeoutAsync(loop, 1000, "the receive pump ends");
        Volatile.Read(ref closes).Should().Be(1, "the session is closed once");
    }

    private sealed class ThrowingLogger : ILogger<WebSocketTransportHandler>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Send timeout", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("logger failed");
            }
        }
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
