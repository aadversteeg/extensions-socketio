using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Server;
using Ave.Extensions.SocketIO.Server.EngineIO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using UnitTests.Extensions.SocketIO.Server.EngineIO.Transport;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Engine.IO v4 heartbeat: the server pings on a timer thread, the pong is handled on the receive pump. The
/// two threads meet on the pong timer, so a client that answers every ping must never be timed out,
/// whichever thread gets there first.
/// </summary>
public class HeartbeatV4ManagerTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private static string[] PongTimeouts(ListLogger<HeartbeatV4Manager> logger) => logger.Entries
        .Where(e => e.Level == LogLevel.Warning && e.Message.StartsWith("Pong timeout", StringComparison.Ordinal))
        .Select(e => e.Message)
        .ToArray();

    [Fact(DisplayName = "HB4-001: a pong that is handled before the ping's send returns does not time the client out")]
    public async Task HB4001()
    {
        // The defaults ping every 25 s with a 20 s budget: the interval is longer than the budget. Scaled
        // down here. The pong is handled inside the ping's send, which is the order a real server gets when
        // the client answers before the timer thread has moved past the send.
        var options = new SocketIOServerOptions { PingInterval = 100, PingTimeout = 50 };
        var logger = new ListLogger<HeartbeatV4Manager>();
        using var heartbeat = new HeartbeatV4Manager(options, logger);
        using var session = new EngineIOSession("sid-1", EngineIOVersion.V4, TransportProtocol.WebSocket);
        var pings = 0;
        _ = session.AttachWriter((message, _) =>
        {
            if (message.Text == "2")
            {
                Interlocked.Increment(ref pings);
                heartbeat.HandlePong();
            }
            return Task.CompletedTask;
        });

        heartbeat.Start(session);
        await WaitUntilAsync(() => Volatile.Read(ref pings) >= 8 || !session.IsOpen, 3000);

        PongTimeouts(logger).Should().BeEmpty("the client answered every ping");
        session.IsOpen.Should().BeTrue("a client that answers every ping stays connected");
        Volatile.Read(ref pings).Should().BeGreaterThanOrEqualTo(8, "the server kept pinging");
    }

    [Fact(DisplayName = "HB4-002: a pong that races the ping on another thread does not time the client out")]
    public async Task HB4002()
    {
        // Interval shorter than the budget, the pong handled concurrently with the rest of the ping: probes
        // the unsynchronised pong timer. A pong timer orphaned by the race fires one budget after its ping.
        var options = new SocketIOServerOptions { PingInterval = 5, PingTimeout = 300 };
        var logger = new ListLogger<HeartbeatV4Manager>();
        using var heartbeat = new HeartbeatV4Manager(options, logger);
        using var session = new EngineIOSession("sid-1", EngineIOVersion.V4, TransportProtocol.WebSocket);
        var pings = 0;
        _ = session.AttachWriter((message, ct) =>
        {
            if (message.Text == "2")
            {
                Interlocked.Increment(ref pings);
                _ = Task.Run(heartbeat.HandlePong, CancellationToken.None);
            }
            return Task.CompletedTask;
        });

        heartbeat.Start(session);
        await WaitUntilAsync(() => Volatile.Read(ref pings) >= 300 || !session.IsOpen, 10_000);
        await Task.Delay(options.PingTimeout + 200);

        PongTimeouts(logger).Should().BeEmpty("the client answered every ping");
        session.IsOpen.Should().BeTrue("a client that answers every ping stays connected");
    }

    [Fact(DisplayName = "HB4-003: a client that stops answering is timed out once")]
    public async Task HB4003()
    {
        var options = new SocketIOServerOptions { PingInterval = 50, PingTimeout = 100 };
        var logger = new ListLogger<HeartbeatV4Manager>();
        using var heartbeat = new HeartbeatV4Manager(options, logger);
        using var session = new EngineIOSession("sid-1", EngineIOVersion.V4, TransportProtocol.WebSocket);
        var pings = 0;
        _ = session.AttachWriter((message, _) =>
        {
            // Answers the first two pings, then goes silent.
            if (message.Text == "2" && Interlocked.Increment(ref pings) <= 2) heartbeat.HandlePong();
            return Task.CompletedTask;
        });

        heartbeat.Start(session);
        await WaitUntilAsync(() => !session.IsOpen, 3000);

        session.IsOpen.Should().BeFalse("an unanswered ping closes the session");
        PongTimeouts(logger).Should().Equal("Pong timeout for session sid-1");
        Volatile.Read(ref pings).Should().Be(3, "no ping is sent after the unanswered one");
    }
}
