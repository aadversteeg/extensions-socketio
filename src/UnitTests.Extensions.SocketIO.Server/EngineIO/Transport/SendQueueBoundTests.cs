using System;
using System.Linq;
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
/// The bound on a session's queue, the orderly close and the polling transport. A unit is refused, and the
/// session closed, when units are already waiting and the waiting size with this unit would pass the bound; a
/// unit that finds nothing waiting is always accepted, and the unit being written does not count.
/// </summary>
public class SendQueueBoundTests
{
    private const string OverflowWarning = "Send queue overflow for session sid-1: 90 bytes waiting, limit 100; closing";

    private readonly WebSocketTransportHandler _sut = new(
        NullLogger<WebSocketTransportHandler>.Instance,
        new WebSocketFrameCodecV3(),
        new WebSocketFrameCodecV4());

    private static EngineIOSession NewSession(ILogger logger, TransportProtocol transport = TransportProtocol.WebSocket) =>
        new("sid-1", EngineIOVersion.V4, transport, new SocketIOServerOptions { MaxSendQueueBytes = 100 }, logger);

    /// <summary>A text message of exactly <paramref name="length"/> characters.</summary>
    private static string Text(char c, int length) => new string(c, length);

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

    private static string[] Warnings(ListLogger<EngineIOSession> logger) => logger.Entries
        .Where(e => e.Level == LogLevel.Warning)
        .Select(e => e.Message)
        .ToArray();

    [Fact(DisplayName = "SQ-006: the unit that passes the bound closes the session off the sender's stack; what waited is dropped")]
    public async Task SQ006()
    {
        var logger = new ListLogger<EngineIOSession>();
        var session = NewSession(logger);
        var closes = 0;
        var closedOnSenderStack = false;
        var onSenderStack = new ThreadLocal<bool>();
        session.OnClose = () =>
        {
            closedOnSenderStack |= onSenderStack.Value;
            Interlocked.Increment(ref closes);
        };
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        await session.SendAsync(Text('a', 50), CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        socket.SendsEntered.Should().Be(1, "the first unit is in flight and no longer counts");
        await session.SendAsync(Text('b', 60), CancellationToken.None);
        await session.SendAsync(Text('c', 30), CancellationToken.None);
        session.IsOpen.Should().BeTrue("90 bytes wait, within the bound of 100");

        onSenderStack.Value = true;
        var overflow = session.SendAsync(Text('d', 20), CancellationToken.None);
        onSenderStack.Value = false;

        overflow.Status.Should().Be(TaskStatus.RanToCompletion, "the sender is not failed by the overflow");
        session.IsOpen.Should().BeFalse("the session is marked closed at once");
        socket.State.Should().Be(System.Net.WebSockets.WebSocketState.Aborted, "and its socket aborted at once");
        await WaitUntilAsync(() => Volatile.Read(ref closes) == 1 && Warnings(logger).Length == 1, 2000);
        Volatile.Read(ref closes).Should().Be(1, "the close callback runs once");
        closedOnSenderStack.Should().BeFalse("the close callback runs application code, never on the sender's stack");
        Warnings(logger).Should().Equal(OverflowWarning);

        await session.SendAsync(Text('e', 10), CancellationToken.None);
        await WithTimeoutAsync(loop, 2000, "the pump and the writer end with the session");
        socket.ReleaseSends();
        await Task.Delay(100);
        socket.SentText.Should().BeEmpty("the unit in flight was aborted and what waited was dropped, also later sends");
        Volatile.Read(ref closes).Should().Be(1, "a later send closes nothing");
        Warnings(logger).Should().ContainSingle("one warning per closed session");
    }

    [Fact(DisplayName = "SQ-007: a unit larger than the bound is written when nothing waits; the unit in flight does not count")]
    public async Task SQ007()
    {
        var logger = new ListLogger<EngineIOSession>();
        var session = NewSession(logger);
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        await session.SendAsync(Text('a', 1000), CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        session.IsOpen.Should().BeTrue("a unit that finds nothing waiting is accepted, whatever its size");

        await session.SendAsync(Text('b', 90), CancellationToken.None);
        session.IsOpen.Should().BeTrue("the 1000 bytes in flight do not count; 90 wait");

        socket.ReleaseSends();
        await WaitUntilAsync(() => socket.SentText.Count == 2, 2000);
        socket.SentText.Should().Equal(Text('a', 1000), Text('b', 90));
        Warnings(logger).Should().BeEmpty();

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "SQ-008: a logger that throws on the overflow warning does not keep the session registered")]
    public async Task SQ008()
    {
        var session = new EngineIOSession(
            "sid-1", EngineIOVersion.V4, TransportProtocol.Polling,
            new SocketIOServerOptions { MaxSendQueueBytes = 100 }, new ThrowingLogger());
        var closes = 0;
        session.OnClose = () => Interlocked.Increment(ref closes);

        await session.SendAsync(Text('a', 60), CancellationToken.None);
        await session.SendAsync(Text('b', 30), CancellationToken.None);
        var overflow = session.SendAsync(Text('c', 20), CancellationToken.None);

        overflow.Status.Should().Be(TaskStatus.RanToCompletion, "the logger's failure never reaches the sender");
        await WaitUntilAsync(() => Volatile.Read(ref closes) == 1, 2000);
        Volatile.Read(ref closes).Should().Be(1, "the close callback runs, so the session is unregistered");
    }

    [Fact(DisplayName = "SQ-009: polling: heartbeat frames first, units in order, the same bound; nothing is handed out after a close")]
    public async Task SQ009()
    {
        var logger = new ListLogger<EngineIOSession>();
        var session = NewSession(logger, TransportProtocol.Polling);

        // A request that waits gets the next unit at once.
        var waiting = session.DrainAsync(CancellationToken.None);
        waiting.IsCompleted.Should().BeFalse("nothing is queued yet");
        await session.SendAsync(Text('x', 500), CancellationToken.None);
        (await WaitAsync(waiting)).Select(m => m.Text).Should().Equal(Text('x', 500));

        await session.SendAsync(Text('a', 60), CancellationToken.None);
        await session.SendAsync("2", CancellationToken.None);
        await session.SendAsync(Text('b', 30), CancellationToken.None);
        (await session.DrainAsync(CancellationToken.None)).Select(m => m.Text).Should().Equal("2", Text('a', 60), Text('b', 30));

        await session.SendAsync(Text('a', 60), CancellationToken.None);
        await session.SendAsync(Text('b', 30), CancellationToken.None);
        session.IsOpen.Should().BeTrue("90 bytes wait, within the bound");
        await session.SendAsync(Text('c', 20), CancellationToken.None);
        session.IsOpen.Should().BeFalse("the unit that passes the bound closes the session");
        await WaitUntilAsync(() => Warnings(logger).Length == 1, 2000);
        Warnings(logger).Should().Equal(OverflowWarning);
        (await WaitAsync(session.DrainAsync(CancellationToken.None))).Should().BeEmpty("what waited was dropped");

        var closed = NewSession(logger, TransportProtocol.Polling);
        await closed.SendAsync(Text('a', 10), CancellationToken.None);
        await closed.CloseAsync();
        (await WaitAsync(closed.DrainAsync(CancellationToken.None))).Should().BeEmpty("a close drops what waits");
        await closed.SendAsync(Text('b', 10), CancellationToken.None);
        (await WaitAsync(closed.DrainAsync(CancellationToken.None))).Should().BeEmpty("a closed session takes nothing");

        static async Task<ProtocolMessage[]> WaitAsync(Task<ProtocolMessage[]> drain)
        {
            var completed = await Task.WhenAny(drain, Task.Delay(2000));
            completed.Should().BeSameAs(drain, "the drain answers");
            return await drain;
        }
    }

    [Fact(DisplayName = "SQ-010: the send queue bound configured through AddSocketIO reaches the sessions")]
    public async Task SQ010()
    {
        using var provider = new ServiceCollection()
            .AddSocketIO(o => o.MaxSendQueueBytes = 100)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IEngineIOSessionStore>();
        var session = store.Create(EngineIOVersion.V4, TransportProtocol.Polling);

        await session.SendAsync(Text('a', 60), CancellationToken.None);
        await session.SendAsync(Text('b', 60), CancellationToken.None);

        session.IsOpen.Should().BeFalse("120 bytes would wait against a bound of 100");
    }

    [Fact(DisplayName = "SQ-011: CloseWhenSentAsync: what waits is written, then the close frame; later sends are dropped")]
    public async Task SQ011()
    {
        var session = NewSession(NullLogger.Instance);
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        await session.SendAsync("42[\"a\"]", CancellationToken.None);
        await session.SendAsync("42[\"b\"]", CancellationToken.None);
        await session.CloseWhenSentAsync();
        await session.SendAsync("42[\"late\"]", CancellationToken.None);
        session.IsOpen.Should().BeTrue("the session stays open while what was sent before the close is written");

        socket.ReleaseSends();
        await WaitUntilAsync(() => socket.CloseOutputs == 1, 2000);
        socket.SentText.Should().Equal(new[] { "42[\"a\"]", "42[\"b\"]" }, "what was sent before the close, nothing after");
        socket.CloseOutputs.Should().Be(1, "then the close frame");

        // A frame from the client before its answer to the close frame does not cut the connection.
        socket.QueueText("3");
        await Task.Delay(100);
        session.IsOpen.Should().BeTrue("the session ends with the client's answer to the close frame");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 2000, "the client's answer ends the pump");
        session.IsOpen.Should().BeFalse("and the session");

        var polling = NewSession(NullLogger.Instance, TransportProtocol.Polling);
        await polling.SendAsync("42[\"a\"]", CancellationToken.None);
        await polling.CloseWhenSentAsync();
        polling.IsOpen.Should().BeTrue("a polling session closes with the request that takes what waits");
        (await polling.DrainAsync(CancellationToken.None)).Select(m => m.Text).Should().Equal("42[\"a\"]");
        polling.IsOpen.Should().BeFalse("that request carried the last messages");

        var idle = NewSession(NullLogger.Instance, TransportProtocol.Polling);
        await idle.CloseWhenSentAsync();
        idle.IsOpen.Should().BeFalse("with nothing waiting the close is immediate");
    }

    [Fact(DisplayName = "SQ-013: 100 000 pings on v3 behind a blocked write leave one pong waiting; released, one pong is written")]
    public async Task SQ013()
    {
        const int Pings = 100_000;
        var session = new EngineIOSession("sid-1", EngineIOVersion.V3, TransportProtocol.WebSocket);
        using var heartbeat = new HeartbeatV3Manager(
            new SocketIOServerOptions { PingInterval = 60_000, PingTimeout = 60_000 }, NullLogger<HeartbeatV3Manager>.Instance);
        var pingsHandled = 0;
        session.OnMessage = msg =>
        {
            if (msg.Text == "2")
            {
                heartbeat.HandlePing();
                Interlocked.Increment(ref pingsHandled);
            }

            return Task.CompletedTask;
        };
        heartbeat.Start(session);
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        await session.SendAsync("42[\"a\"]", CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        for (var i = 0; i < Pings; i++) socket.QueueText("2");
        await WaitUntilAsync(() => Volatile.Read(ref pingsHandled) == Pings, 20_000);
        Volatile.Read(ref pingsHandled).Should().Be(Pings, "every ping was handled and answered");

        session.SendQueueSnapshot().Should().Be((1, 0, 0L), "one pong waits, however many pings asked for one");

        socket.ReleaseSends();
        await WaitUntilAsync(() => socket.SentText.Count == 2, 2000);
        await Task.Delay(100);
        socket.SentText.Should().Equal(new[] { "42[\"a\"]", "3" }, "one pong is written");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "SQ-014: after an orderly close began, pongs on v4 do not keep the session alive and events are not dispatched")]
    public async Task SQ014()
    {
        var session = NewSession(NullLogger.Instance);
        using var heartbeat = new HeartbeatV4Manager(
            new SocketIOServerOptions { PingInterval = 100, PingTimeout = 300 }, NullLogger<HeartbeatV4Manager>.Instance);
        var dispatched = 0;
        session.OnMessage = msg =>
        {
            if (msg.Text == "3") heartbeat.HandlePong();
            else Interlocked.Increment(ref dispatched);
            return Task.CompletedTask;
        };
        heartbeat.Start(session);
        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var client = PeerAsync(socket, "3", stop.Token);

        await Task.Delay(600);
        session.IsOpen.Should().BeTrue("a client that answers on time stays connected");
        Volatile.Read(ref dispatched).Should().BeGreaterThan(0, "its events are dispatched");

        await session.CloseWhenSentAsync();
        var closeBegan = DateTime.UtcNow;
        var dispatchedAtClose = Volatile.Read(ref dispatched);
        await WaitUntilAsync(() => !session.IsOpen, 3000);
        var took = DateTime.UtcNow - closeBegan;
        stop.Cancel();
        await client;

        session.IsOpen.Should().BeFalse("the pongs after the close began are not taken, so the pong timeout ends it");
        took.Should().BeLessThan(TimeSpan.FromMilliseconds(1500), "one ping interval plus one ping timeout, and a margin");
        socket.CloseOutputs.Should().Be(1, "the close frame was sent");
        Volatile.Read(ref dispatched).Should().Be(dispatchedAtClose, "nothing the client sent after the close began is dispatched");
        await WithTimeoutAsync(loop, 2000, "the pump ends with the session");
    }

    [Fact(DisplayName = "SQ-015: after an orderly close began, pings on v3 do not keep the session alive and events are not dispatched")]
    public async Task SQ015()
    {
        var session = new EngineIOSession(
            "sid-1", EngineIOVersion.V3, TransportProtocol.WebSocket, new SocketIOServerOptions(), NullLogger.Instance);
        using var heartbeat = new HeartbeatV3Manager(
            new SocketIOServerOptions { PingInterval = 100, PingTimeout = 300 }, NullLogger<HeartbeatV3Manager>.Instance);
        var dispatched = 0;
        session.OnMessage = msg =>
        {
            if (msg.Text == "2") heartbeat.HandlePing();
            else Interlocked.Increment(ref dispatched);
            return Task.CompletedTask;
        };
        heartbeat.Start(session);
        var socket = new FakeWebSocket();
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var client = PeerAsync(socket, "2", stop.Token);

        await Task.Delay(600);
        session.IsOpen.Should().BeTrue("a client that pings on time stays connected");

        await session.CloseWhenSentAsync();
        var closeBegan = DateTime.UtcNow;
        var dispatchedAtClose = Volatile.Read(ref dispatched);
        await WaitUntilAsync(() => !session.IsOpen, 3000);
        var took = DateTime.UtcNow - closeBegan;
        stop.Cancel();
        await client;

        session.IsOpen.Should().BeFalse("the pings after the close began are not taken, so the ping timeout ends it");
        took.Should().BeLessThan(TimeSpan.FromMilliseconds(1500), "one ping interval plus one ping timeout, and a margin");
        Volatile.Read(ref dispatched).Should().Be(dispatchedAtClose, "nothing the client sent after the close began is dispatched");
        await WithTimeoutAsync(loop, 2000, "the pump ends with the session");
    }

    [Fact(DisplayName = "SQ-016: a close callback that throws on the overflow task or in the writer is logged at Error; the writer does not fault")]
    public async Task SQ016()
    {
        var logger = new ListLogger<EngineIOSession>();
        var overflowed = NewSession(logger, TransportProtocol.Polling);
        overflowed.OnClose = () => throw new InvalidOperationException("close callback failed");
        await overflowed.SendAsync(Text('a', 60), CancellationToken.None);
        await overflowed.SendAsync(Text('b', 30), CancellationToken.None);
        await overflowed.SendAsync(Text('c', 20), CancellationToken.None);
        await WaitUntilAsync(() => Errors(logger).Length == 1, 2000);
        Errors(logger).Should().Equal("Close callback for session sid-1 failed");

        var broken = NewSession(logger);
        broken.OnClose = () => throw new InvalidOperationException("close callback failed");
        var writer = broken.AttachWriter((_, __) => throw new System.Net.WebSockets.WebSocketException("broken"));
        await broken.SendAsync("42[\"a\"]", CancellationToken.None);
        await WithTimeoutAsync(writer, 2000, "the writer ends");
        writer.Status.Should().Be(TaskStatus.RanToCompletion, "the callback's exception does not fault the writer");
        Errors(logger).Should().Equal("Close callback for session sid-1 failed", "Close callback for session sid-1 failed");

        static string[] Errors(ListLogger<EngineIOSession> logger) =>
            logger.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToArray();
    }

    [Fact(DisplayName = "SQ-017: polling drain: one ping and one pong at most, ping first, then the data; a lone pong is handed out")]
    public async Task SQ017()
    {
        var queue = new SendQueue(100);
        foreach (var text in new[] { "3", "2", "2", "42[\"a\"]" })
        {
            queue.Add(new[] { new ProtocolMessage { Type = ProtocolMessageType.Text, Text = text } }, out _);
        }

        var drained = await queue.DrainAsync(CancellationToken.None, out _);
        drained.Select(m => m.Text).Should().Equal(new[] { "2", "3", "42[\"a\"]" },
            "the second ping finds one waiting; ping and pong each keep their place, both ahead of the data");

        queue.Add(new[] { new ProtocolMessage { Type = ProtocolMessageType.Text, Text = "3" } }, out _);
        var alone = queue.DrainAsync(CancellationToken.None, out _);
        alone.IsCompleted.Should().BeTrue("a pong with no data behind it is handed out at once");
        (await alone).Select(m => m.Text).Should().Equal("3");
    }

    /// <summary>A client that never answers the close frame: sends the heartbeat frame and an event every 50 ms.</summary>
    private static async Task PeerAsync(FakeWebSocket socket, string heartbeatFrame, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                socket.QueueText(heartbeatFrame);
                socket.QueueText("42[\"evt\"]");
                await Task.Delay(50, stop);
            }
        }
        catch (OperationCanceledException)
        {
            // The test is done.
        }
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Send queue overflow", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("logger failed");
            }
        }
    }
}
