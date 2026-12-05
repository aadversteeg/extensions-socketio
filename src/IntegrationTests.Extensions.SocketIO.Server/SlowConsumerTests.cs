using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Server;
using Ave.Extensions.SocketIO.Server.EngineIO;

namespace IntegrationTests.Extensions.SocketIO.Server;

/// <summary>
/// A client that reads slowly, or stops reading, fills its TCP window and the server's writes to it park. These
/// tests pin what must happen then, on a real Kestrel with real sockets: no sender waits for that client, the other
/// clients in the room are not held up, a slow client still gets everything, and a client that takes nothing is
/// ended by its queue bound or the heartbeat. They use bare WebSocket clients (no Node.js) so the moment a client
/// stops reading is under test control.
/// </summary>
public class SlowConsumerTests
{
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

    [Fact(DisplayName = "SSC-002: a pong timeout closes a client that stopped reading during a burst; the room still works")]
    public async Task SSC002()
    {
        // The bound is off, so the close under test is the heartbeat's (ping every 500 ms, 1.5 s budget).
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 500;
            o.PingTimeout = 1500;
            o.MaxSendQueueBytes = 0;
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
        var all = Task.WhenAll(broadcasts);
        (await Task.WhenAny(all, Task.Delay(2000)) == all).Should().BeTrue("a broadcast never waits for the stalled client");
        await all;

        await WaitUntilAsync(() => _disconnectedAt.ContainsKey("a"), 5000);
        _disconnectedAt.Should().ContainKey("a", "the stalled client was closed by its pong timeout");
        helper.Logs.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.StartsWith("Pong timeout for session", StringComparison.Ordinal));

        var fresh = helper.Server.To(Room).EmitAsync("fresh", new object[] { "fresh" });
        (await Task.WhenAny(fresh, Task.Delay(1000)) == fresh).Should().BeTrue("a new broadcast must not hang");
        await fresh;
        (await b.WaitForEventAsync("fresh", TimeSpan.FromSeconds(10))).Should().BeTrue(
            "the healthy client must receive a broadcast sent after the stalled one was closed");
        b.EventCount.Should().Be(41, "the healthy client received the whole burst and the fresh event");
        _disconnectedAt.Should().NotContainKey("b", "the healthy client stays connected");
    }

    [Fact(DisplayName = "SSC-003: a client that reads steadily but slowly receives a whole burst; nothing is dropped")]
    public async Task SSC003()
    {
        // 24 events of 512 KB, 12 MB, queued at once for a client that reads about 2.5 MB/s: the burst takes
        // seconds to deliver and stays within the default bound of 16 MiB. Pings far apart: a client must take
        // any single message within one ping timeout, and these each take about 0.2 s.
        const int Burst = 24;
        await using var helper = await StartServerAsync(o => o.PingInterval = 120_000);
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
        (await Task.WhenAny(all, Task.Delay(2000)) == all).Should().BeTrue("the broadcasts only queue");
        await all;
        await WaitUntilAsync(() => b.EventCount == Burst, 30_000);
        (DateTime.UtcNow - started).Should().BeGreaterThan(TimeSpan.FromMilliseconds(2000),
            "the burst must take a while to deliver, or the test proved nothing");
        b.EventCount.Should().Be(Burst, "a client that keeps reading receives every event of the burst");
        _disconnectedAt.Should().NotContainKey("b", "nothing cuts a slow client that keeps making progress");
        helper.Logs.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact(DisplayName = "SSC-005: one message that takes well over 5 s to read arrives whole; meanwhile nobody waits for that client")]
    public async Task SSC005()
    {
        // 12 MiB for a client that reads about 1.3 MB/s: about 10 s, long after the socket buffers are full. The
        // default heartbeat (ping every 25 s) leaves the one message its time.
        await using var helper = await StartServerAsync(_ => { });
        var payload = new string('x', 12 * 1024 * 1024);

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a");
        await using var b = await RawSocketIOClient.ConnectAsync(helper.Port, "b");
        a.ReadDelay = TimeSpan.FromMilliseconds(50);
        a.StartReading();
        b.StartReading();
        await WaitUntilAsync(() => _sockets.Count == 2, 5000);
        _sockets.Should().HaveCount(2, "both clients must have joined the room");

        var started = DateTime.UtcNow;
        var big = _sockets["a"].EmitAsync("big", new object[] { "big", payload });
        (await Task.WhenAny(big, Task.Delay(100)) == big).Should().BeTrue("the emit only queues");
        await big;

        var ticks = 0;
        var slowestEmit = TimeSpan.Zero;
        while (!a.TryGetArrival("big", out _) && DateTime.UtcNow - started < TimeSpan.FromSeconds(60))
        {
            var label = $"t{ticks++}";
            var emitStarted = DateTime.UtcNow;
            await helper.Server.To(Room).EmitAsync("tick", new object[] { label });
            var took = DateTime.UtcNow - emitStarted;
            if (took > slowestEmit) slowestEmit = took;

            (await b.WaitForEventAsync(label, TimeSpan.FromSeconds(1))).Should().BeTrue(
                $"client b receives {label} within 1 s while client a reads its large message");
            await Task.Delay(200);
        }

        a.TryGetArrival("big", out var arrivedAt).Should().BeTrue("the large message arrives");
        (arrivedAt - started).Should().BeGreaterThan(TimeSpan.FromSeconds(6), "it took well over 5 s, or the test proved nothing");
        a.TryGetLength("big", out var length).Should().BeTrue();
        length.Should().BeGreaterThan(payload.Length, "the message arrived whole");
        slowestEmit.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "no emit waits for a client");
        (await a.WaitForEventAsync($"t{ticks - 1}", TimeSpan.FromSeconds(5))).Should().BeTrue(
            "the ticks queued behind the large message reach client a too");
        _disconnectedAt.Should().BeEmpty("nobody is cut");
        helper.Logs.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact(DisplayName = "SSC-006: a client that never reads in a busy room is closed by its queue bound; the others miss nothing")]
    public async Task SSC006()
    {
        // Pings far apart, so only the bound (default 16 MiB) can close the client that never reads.
        await using var helper = await StartServerAsync(o => o.PingInterval = 120_000);
        var payload = new string('x', 512 * 1024);

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a"); // never reads
        await using var b = await RawSocketIOClient.ConnectAsync(helper.Port, "b");
        b.StartReading();
        await WaitUntilAsync(() => _sockets.Count == 2, 5000);
        _sockets.Should().HaveCount(2, "both clients must have joined the room");

        var sent = 0;
        var afterClose = 0;
        var slowestEmit = TimeSpan.Zero;
        for (var i = 0; i < 200 && afterClose < 3; i++)
        {
            var started = DateTime.UtcNow;
            await helper.Server.To(Room).EmitAsync("big", new object[] { $"m{i}", payload });
            var took = DateTime.UtcNow - started;
            if (took > slowestEmit) slowestEmit = took;
            sent++;

            (await b.WaitForEventAsync($"m{i}", TimeSpan.FromSeconds(1))).Should().BeTrue(
                $"client b receives m{i} within 1 s even while client a takes nothing");
            if (_disconnectedAt.ContainsKey("a")) afterClose++;
        }

        _disconnectedAt.Should().ContainKey("a", "the client that never reads is closed");
        helper.Logs.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).Should().ContainSingle()
            .Which.Should().StartWith("Send queue overflow for session").And.EndWith("limit 16777216; closing");
        b.EventCount.Should().Be(sent, "the healthy client missed nothing");
        slowestEmit.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "no emit waits for a client");
        _disconnectedAt.Should().NotContainKey("b", "the healthy client stays connected");
    }

    [Fact(DisplayName = "SSC-007: a client that never reads in a quiet room is closed by the pong timeout")]
    public async Task SSC007()
    {
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 300;
            o.PingTimeout = 700;
        });

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a"); // never reads
        await WaitUntilAsync(() => _sockets.ContainsKey("a"), 5000);
        var connectedAt = DateTime.UtcNow;

        await WaitUntilAsync(() => _disconnectedAt.ContainsKey("a"), 5000);
        _disconnectedAt.Should().ContainKey("a", "nothing else is needed to end a client that takes nothing");
        (_disconnectedAt["a"] - connectedAt).Should().BeLessThan(TimeSpan.FromSeconds(3), "one ping interval and one ping timeout");
        // Named by its session id: the helper's readiness probe leaves a polling session that times out the same way.
        helper.Logs.Should().Contain(e => e.Level == LogLevel.Warning && e.Message == $"Pong timeout for session {a.Sid}",
            "it was this client's pong timeout");
        helper.Logs.Should().NotContain(e => e.Message.StartsWith("Send queue overflow", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "SSC-008: an event followed by DisconnectAsync(true): the event, the disconnect packet, the close frame, 20 of 20; the session ends")]
    public async Task SSC008()
    {
        const int Runs = 20;
        await using var helper = await StartServerAsync(o => o.PingInterval = 120_000);
        var payload = new string('x', 64 * 1024);

        var delivered = 0;
        for (var run = 0; run < Runs; run++)
        {
            var name = $"o{run}";
            await using var client = await RawSocketIOClient.ConnectAsync(helper.Port, name);
            client.AnswerClose = true;
            client.StartReading();
            await WaitUntilAsync(() => _sockets.ContainsKey(name), 5000);
            _sockets.Should().ContainKey(name, "the client must have connected");

            // What consumers do: tell the client why, then disconnect it.
            await _sockets[name].EmitAsync("error", new object[] { "bye", payload });
            await _sockets[name].DisconnectAsync(true);

            await WaitUntilAsync(() => client.Frames.Contains("close"), 5000);
            var frames = client.Frames.SkipWhile(f => !f.StartsWith("40", StringComparison.Ordinal)).Skip(1).ToArray();
            frames.Should().Equal(new[] { "42:bye", "41", "close" }, "run {0}: the event, the disconnect packet, then the close frame", run);
            await WaitUntilAsync(() => helper.Store.Get(client.Sid) == null, 2000);
            helper.Store.Get(client.Sid).Should().BeNull("run {0}: the session ends once the client answers the close frame", run);
            delivered++;
        }

        delivered.Should().Be(Runs, "the event and the disconnect packet are written before the connection closes");
    }

    [Fact(DisplayName = "SSC-009: an Engine.IO v3 client that pings in a loop and never reads holds nothing; silent, it is ended")]
    public async Task SSC009()
    {
        // The writer is parked on a large message first, so every pong the flood asks for has to wait.
        await using var helper = await StartServerAsync(o =>
        {
            o.PingInterval = 300;
            o.PingTimeout = 600;
        });

        await using var a = await RawSocketIOClient.ConnectAsync(helper.Port, "a", eio: 3); // never reads
        var pinging = true;
        var keepAlive = Task.Run(async () =>
        {
            while (Volatile.Read(ref pinging) && await a.TrySendAsync("2")) await Task.Delay(100);
        });
        await WaitUntilAsync(() => _sockets.ContainsKey("a"), 5000);
        _sockets.Should().ContainKey("a", "the client must have connected");
        await _sockets["a"].EmitAsync("big", new object[] { "big", new string('x', 8 * 1024 * 1024) });
        await Task.Delay(300);
        var session = (EngineIOSession)helper.Store.Get(a.Sid)!;

        Volatile.Write(ref pinging, false);
        await keepAlive;
        long pings = 0;
        var flood = Task.Run(async () =>
        {
            var until = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < until && await a.TrySendAsync("2")) pings++;
        });
        var heartbeats = 0;
        long waitingBytes = 0;
        while (!flood.IsCompleted)
        {
            var snapshot = session.SendQueueSnapshot();
            heartbeats = Math.Max(heartbeats, snapshot.Heartbeats);
            waitingBytes = Math.Max(waitingBytes, snapshot.WaitingBytes);
            await Task.Delay(100);
        }

        await flood;
        pings.Should().BeGreaterThan(10_000, "the client must really have flooded, or the test proved nothing");
        heartbeats.Should().BeLessThanOrEqualTo(1, "at most one pong waits, however many pings arrive");
        waitingBytes.Should().Be(0, "nothing else waits: the large message is being written");

        var silentAt = DateTime.UtcNow;
        await WaitUntilAsync(() => helper.Store.Get(a.Sid) == null, 3000);
        helper.Store.Get(a.Sid).Should().BeNull("a v3 client that stops pinging is ended by its heartbeat");
        (DateTime.UtcNow - silentAt).Should().BeLessThan(TimeSpan.FromMilliseconds(2000), "one ping interval plus one ping timeout, and a margin");
    }

    [Theory(DisplayName = "SSC-010: after DisconnectAsync(true) a client that ignores the close frame but keeps the heartbeat going is ended; nothing of it is handled")]
    [InlineData("v4-unsolicited-pongs")]
    [InlineData("v3-keeps-pinging")]
    public async Task SSC010(string mode)
    {
        var connections = 0;
        var callsAfterKick = 0;
        var kicked = false;
        await using var helper = await ServerTestHelper.CreateAndStartAsync(
            o =>
            {
                o.PingInterval = 300;
                o.PingTimeout = 600;
            },
            server => server.OnConnection(socket =>
            {
                Interlocked.Increment(ref connections);
                socket.On("evt", _ =>
                {
                    if (Volatile.Read(ref kicked)) Interlocked.Increment(ref callsAfterKick);
                    return Task.CompletedTask;
                });
                _sockets["k"] = socket;
                return Task.CompletedTask;
            }));

        var v3 = mode.StartsWith("v3", StringComparison.Ordinal);
        await using var client = await RawSocketIOClient.ConnectAsync(helper.Port, "k", eio: v3 ? 3 : 4);
        client.StartReading(); // reads, answers pings, never answers the close frame
        var stop = false;
        var heartbeat = Task.Run(async () =>
        {
            while (!Volatile.Read(ref stop))
            {
                await client.TrySendAsync(v3 ? "2" : "3");
                await Task.Delay(100);
            }
        });
        await WaitUntilAsync(() => _sockets.ContainsKey("k"), 5000);
        _sockets.Should().ContainKey("k", "the client must have connected");
        await Task.Delay(500);
        helper.Store.Get(client.Sid).Should().NotBeNull("the heartbeat keeps the client connected before the kick");

        await _sockets["k"].EmitAsync("error", new object[] { "denied" });
        await _sockets["k"].DisconnectAsync(true);
        Volatile.Write(ref kicked, true);
        var kickedAt = DateTime.UtcNow;

        var reconnectSent = false;
        while (helper.Store.Get(client.Sid) != null && DateTime.UtcNow - kickedAt < TimeSpan.FromSeconds(5))
        {
            await client.TrySendAsync("42[\"evt\",1]");
            if (!reconnectSent && DateTime.UtcNow - kickedAt > TimeSpan.FromMilliseconds(300))
            {
                reconnectSent = await client.TrySendAsync("40");
            }

            await Task.Delay(100);
        }

        var took = DateTime.UtcNow - kickedAt;
        Volatile.Write(ref stop, true);
        await heartbeat;
        helper.Store.Get(client.Sid).Should().BeNull("the session ends although the client keeps its heartbeat going");
        took.Should().BeLessThan(TimeSpan.FromMilliseconds(2500), "within one ping interval plus one ping timeout, and a margin");
        client.Frames.Should().Contain("close", "the close frame was sent");
        reconnectSent.Should().BeTrue("the client tried to connect again, or the test proved nothing");
        Volatile.Read(ref callsAfterKick).Should().Be(0, "nothing the client sent after the kick was handled");
        Volatile.Read(ref connections).Should().Be(1, "a second connect after the kick does not run the connection handler");
        await WaitUntilAsync(() => helper.InFlight == 0, 2000);
        helper.InFlight.Should().Be(0, "the connection's request has ended");
    }
}
