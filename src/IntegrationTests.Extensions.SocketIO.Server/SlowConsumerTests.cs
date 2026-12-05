using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Server;

namespace IntegrationTests.Extensions.SocketIO.Server;

/// <summary>
/// A client that stops reading fills its TCP window, and the server's next write to it parks. These tests
/// pin what must happen then, on a real Kestrel with real sockets: the other clients in the room are not
/// held up, the stalled client is cut, and every sender that queued behind the parked write completes.
/// They use bare WebSocket clients (no Node.js) so the moment a client stops reading is under test control.
/// </summary>
public class SlowConsumerTests
{
    /// <summary>The default of <see cref="SocketIOServerOptions"/>' send deadline.</summary>
    private const int DefaultSendTimeoutMs = 5000;

    private const string Room = "room";

    private readonly ConcurrentDictionary<string, IServerSocket> _sockets = new();
    private readonly ConcurrentDictionary<string, DateTime> _disconnectedAt = new();

    private Task<ServerTestHelper> StartServerAsync(Action<SocketIOServerOptions> configure) =>
        ServerTestHelper.CreateAndStartAsync(configure, server =>
        {
            server.OnConnection(async socket =>
            {
                var name = socket.Handshake.Query != null && socket.Handshake.Query.TryGetValue("name", out var n)
                    ? n
                    : socket.Id;
                socket.OnDisconnect(_ =>
                {
                    _disconnectedAt.TryAdd(name, DateTime.UtcNow);
                    return Task.CompletedTask;
                });
                await socket.JoinAsync(Room);
                _sockets[name] = socket;
            });
        });

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    [Fact(DisplayName = "SSC-001: a client that stops reading is cut at the send deadline and never delays the others")]
    public async Task SSC001()
    {
        // Pings far apart, so the stalled client can only be cut by the send deadline, not by a pong timeout.
        await using var helper = await StartServerAsync(o => o.PingInterval = 120_000);
        var payload = new string('x', 512 * 1024);

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a"); // never reads
        await using var b = await RawSocketIOClient.ConnectAsync(helper.Port, "b");
        b.StartReading();
        await WaitUntilAsync(() => _sockets.Count == 2, 5000);
        _sockets.Should().HaveCount(2, "both clients must have joined the room");

        var slowest = TimeSpan.Zero;
        var slowestStarted = DateTime.MinValue;
        var broadcastsAfterCut = 0;

        for (var i = 0; i < 400 && broadcastsAfterCut < 3; i++)
        {
            var label = $"m{i}";
            var started = DateTime.UtcNow;
            var emit = helper.Server.To(Room).EmitAsync("big", new object[] { label, payload });

            var finished = await Task.WhenAny(emit, Task.Delay(DefaultSendTimeoutMs + 3000)) == emit;
            finished.Should().BeTrue($"broadcast {label} must never take longer than the send deadline");
            await emit;

            var took = DateTime.UtcNow - started;
            took.Should().BeLessThan(TimeSpan.FromMilliseconds(DefaultSendTimeoutMs + 1000),
                $"broadcast {label} is bounded by the send deadline");
            if (took > slowest)
            {
                slowest = took;
                slowestStarted = started;
            }

            (await b.WaitForEventAsync(label, TimeSpan.FromSeconds(1))).Should().BeTrue(
                $"client b must receive {label} even while client a is stalled");
            b.TryGetArrival(label, out var arrivedAt);
            (arrivedAt - started).Should().BeLessThan(TimeSpan.FromSeconds(1),
                $"client b receives {label} within 1 s of its send");

            if (_disconnectedAt.ContainsKey("a")) broadcastsAfterCut++;
        }

        _disconnectedAt.Should().ContainKey("a", "the server must cut the client that stopped reading");
        slowest.Should().BeGreaterThan(TimeSpan.FromMilliseconds(DefaultSendTimeoutMs - 1000),
            "one broadcast must have parked on the stalled client until the deadline, or the test proved nothing");
        (_disconnectedAt["a"] - slowestStarted).Should().BeLessThan(TimeSpan.FromMilliseconds(DefaultSendTimeoutMs + 1000),
            "the stalled client is cut within the deadline plus a margin");
        _disconnectedAt.Should().NotContainKey("b", "the healthy client stays connected");
        SendTimeoutWarnings(helper).Should().ContainSingle("the missed deadline is logged once for the cut session")
            .Which.Should().EndWith("after 5s; closing");
    }

    [Fact(DisplayName = "SSC-002: a pong timeout during a stalled broadcast completes every waiting sender; the room still works")]
    public async Task SSC002()
    {
        // The pong timeout (ping every 500 ms, 1.5 s budget) closes the stalled client well before the
        // 5 s send deadline could, so the close under test is the heartbeat's, not the deadline's.
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 500;
            o.PingTimeout = 1500;
        });
        var payload = new string('x', 512 * 1024);

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a");
        await using var b = await RawSocketIOClient.ConnectAsync(helper.Port, "b");
        a.StartReading();
        b.StartReading();
        await WaitUntilAsync(() => _sockets.Count == 2, 5000);
        _sockets.Should().HaveCount(2, "both clients must have joined the room");

        a.StopReading();
        var broadcasts = Enumerable
            .Range(0, 40)
            .Select(i => Task.Run(() => helper.Server.To(Room).EmitAsync("big", new object[] { $"m{i}", payload })))
            .ToArray();

        await Task.Delay(300);
        broadcasts.Count(t => !t.IsCompleted).Should().BeGreaterThan(0,
            "the broadcasts must queue behind the stalled client, or the test proved nothing");

        var all = Task.WhenAll(broadcasts);
        var finished = await Task.WhenAny(all, Task.Delay(DefaultSendTimeoutMs - 1000)) == all;
        finished.Should().BeTrue("closing the stalled client must complete every broadcast that waited on it");
        await all;

        await WaitUntilAsync(() => _disconnectedAt.ContainsKey("a"), 1000);
        _disconnectedAt.Should().ContainKey("a", "the stalled client was closed by its pong timeout");

        var fresh = helper.Server.To(Room).EmitAsync("fresh", new object[] { "fresh" });
        (await Task.WhenAny(fresh, Task.Delay(1000)) == fresh).Should().BeTrue("a new broadcast must not hang");
        await fresh;
        (await b.WaitForEventAsync("fresh", TimeSpan.FromSeconds(1))).Should().BeTrue(
            "the healthy client must receive a broadcast sent after the stalled one was closed");
        _disconnectedAt.Should().NotContainKey("b", "the healthy client stays connected");
    }

    [Fact(DisplayName = "SSC-003: a client that reads steadily but slowly receives a whole burst; nothing is dropped")]
    public async Task SSC003()
    {
        // 40 events of 512 KB queued at once for a client that reads about 2.5 MB/s: after the socket buffers
        // fill, the burst takes seconds to deliver, several times the 1 s send deadline, while every single
        // write takes about 0.2 s. Pings far apart: on Engine.IO v4 a ping queued behind this burst would end the
        // session by pong timeout (see SocketIOServerOptions.PingTimeout); this test is about the send deadline.
        const int Burst = 40;
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 120_000;
            o.SendTimeout = 1000;
        });
        var payload = new string('x', 512 * 1024);

        await using var b = await RawSocketIOClient.ConnectAsync(helper.Port, "b");
        b.ReadDelay = TimeSpan.FromMilliseconds(25);
        b.StartReading();
        await WaitUntilAsync(() => _sockets.Count == 1, 5000);
        _sockets.Should().HaveCount(1, "the client must have joined the room");

        var started = DateTime.UtcNow;
        var broadcasts = Enumerable
            .Range(0, Burst)
            .Select(i => Task.Run(() => helper.Server.To(Room).EmitAsync("big", new object[] { $"m{i}", payload })))
            .ToArray();
        var all = Task.WhenAll(broadcasts);
        (await Task.WhenAny(all, Task.Delay(30_000)) == all).Should().BeTrue("the burst must be delivered");
        await all;
        await WaitUntilAsync(() => b.EventCount == Burst, 5000);
        (DateTime.UtcNow - started).Should().BeGreaterThan(TimeSpan.FromMilliseconds(2000),
            "the burst must take well over the send deadline, or the test proved nothing");
        b.EventCount.Should().Be(Burst, "a client that keeps reading receives every event of the burst");
        _disconnectedAt.Should().NotContainKey("b", "the send deadline does not cut a slow client that keeps making progress");
        SendTimeoutWarnings(helper).Should().BeEmpty("no single write missed the deadline");
    }

    [Fact(DisplayName = "SSC-004: the emit whose write misses the deadline throws TimeoutException; the warning is logged once")]
    public async Task SSC004()
    {
        // On a real socket the cancelled write aborts the socket, and the receive pump closes the session
        // at the same moment. The sender must report the missed deadline whoever closes the session.
        const int Clients = 5;
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 120_000;
            o.SendTimeout = 500;
        });
        var payload = new string('x', 512 * 1024);

        for (var c = 0; c < Clients; c++)
        {
            var name = $"a{c}";
            await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, name); // never reads
            await WaitUntilAsync(() => _sockets.ContainsKey(name), 5000);
            _sockets.Should().ContainKey(name, "the client must have connected");

            Exception? failure = null;
            for (var i = 0; i < 100 && failure == null && !_disconnectedAt.ContainsKey(name); i++)
            {
                try
                {
                    await _sockets[name].EmitAsync("big", new object[] { $"m{i}", payload });
                }
                catch (Exception e)
                {
                    failure = e;
                }
            }

            failure.Should().BeOfType<TimeoutException>(
                $"the emit to {name} that parked until the deadline must report it");
            await WaitUntilAsync(() => _disconnectedAt.ContainsKey(name), 2000);
            _disconnectedAt.Should().ContainKey(name, "the missed deadline closes the session");
            SendTimeoutWarnings(helper).Should().HaveCount(c + 1, "one warning per cut session");
        }

        SendTimeoutWarnings(helper).Should().OnlyContain(m => m.EndsWith("after 0.5s; closing"));
    }

    private static string[] SendTimeoutWarnings(ServerTestHelper helper) => helper.Logs
        .Where(e => e.Level == LogLevel.Warning && e.Message.StartsWith("Send timeout for session", StringComparison.Ordinal))
        .Select(e => e.Message)
        .ToArray();
}
