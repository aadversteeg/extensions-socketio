using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Messages;
using Ave.Extensions.SocketIO.Server;
using Ave.Extensions.SocketIO.Server.EngineIO;
using Ave.Extensions.SocketIO.Server.EngineIO.Codec;
using Ave.Extensions.SocketIO.Server.EngineIO.Transport;
using Ave.Extensions.SocketIO.Server.Middleware;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO.Transport;

/// <summary>
/// A send only queues: it never waits for the client. One writer per WebSocket session takes the queue, writes a
/// Socket.IO packet and its attachments back to back, lets heartbeat frames pass waiting data, and closes the
/// session whenever it stops for any reason other than the session closing.
/// </summary>
public class SendQueueTests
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

    [Fact(DisplayName = "SQ-001: sends to a session whose write is blocked complete at once; released, they are written in order")]
    public async Task SQ001()
    {
        const int Sends = 1000;
        var session = NewSession();
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        var sends = Enumerable
            .Range(0, Sends)
            .Select(i => session.SendAsync($"42[\"e\",{i}]", CancellationToken.None))
            .ToArray();

        sends.Should().OnlyContain(t => t.Status == TaskStatus.RanToCompletion,
            "a send queues and returns; it never waits for the client");
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        socket.SendsEntered.Should().Be(1, "the writer is parked on the first write");

        socket.ReleaseSends();
        await WaitUntilAsync(() => socket.SentText.Count == Sends, 5000);
        socket.SentText.Should().Equal(Enumerable.Range(0, Sends).Select(i => $"42[\"e\",{i}]"),
            "the queue is written in the order it was filled");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "SQ-002: parallel emitters keep their own order on the wire")]
    public async Task SQ002()
    {
        const int Emitters = 8;
        const int PerEmitter = 200;
        var session = NewSession();
        var socket = new FakeWebSocket { SendDelay = TimeSpan.FromMilliseconds(1) };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        using var start = new SemaphoreSlim(0, Emitters);
        var emitters = Enumerable.Range(0, Emitters).Select(k => Task.Run(async () =>
        {
            await start.WaitAsync();
            for (var i = 0; i < PerEmitter; i++)
            {
                await session.SendAsync($"42[\"e\",{k},{i}]", CancellationToken.None);
            }
        })).ToArray();
        start.Release(Emitters);
        await WithTimeoutAsync(Task.WhenAll(emitters), 5000, "the emitters only queue");

        await WaitUntilAsync(() => socket.SentText.Count == Emitters * PerEmitter, 20_000);
        var written = socket.SentText.Select(Parse).ToList();
        written.Should().HaveCount(Emitters * PerEmitter, "nothing is dropped");
        for (var k = 0; k < Emitters; k++)
        {
            var emitter = k;
            written.Where(w => w.Emitter == emitter).Select(w => w.Index).Should().Equal(
                Enumerable.Range(0, PerEmitter), $"emitter {emitter}'s sends arrive in the order it made them");
        }

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");

        static (int Emitter, int Index) Parse(string text)
        {
            var match = Regex.Match(text, @"^42\[""e"",(\d+),(\d+)\]$");
            return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
        }
    }

    [Fact(DisplayName = "SQ-003: a packet's binary attachments are written right behind it, also with 8 parallel emitters")]
    public async Task SQ003()
    {
        const int Emitters = 8;
        const int PerEmitter = 25;
        using var provider = new ServiceCollection().AddSocketIO().BuildServiceProvider();
        var server = provider.GetRequiredService<SocketIOServer>();
        var router = provider.GetRequiredService<MessageRouter>();
        IServerSocket? socketIO = null;
        server.OnConnection(s =>
        {
            socketIO = s;
            return Task.CompletedTask;
        });

        var session = NewSession();
        var socket = new FakeWebSocket { SendDelay = TimeSpan.FromMilliseconds(1) };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);
        await router.RouteAsync(new ConnectedMessage { Namespace = "/" }, session, new Handshake());
        socketIO.Should().NotBeNull("the socket must have connected");

        using var start = new SemaphoreSlim(0, Emitters);
        var emitters = Enumerable.Range(0, Emitters).Select(k => Task.Run(async () =>
        {
            await start.WaitAsync();
            for (var i = 0; i < PerEmitter; i++)
            {
                await socketIO!.EmitAsync("bin", new object[] { k, i, new[] { (byte)k, (byte)i }, new[] { (byte)k, (byte)i } });
            }
        })).ToArray();
        start.Release(Emitters);
        await WithTimeoutAsync(Task.WhenAll(emitters), 10_000, "the emitters complete");

        // The CONNECT answer, then three frames per packet.
        var expected = 1 + Emitters * PerEmitter * 3;
        await WaitUntilAsync(() => socket.Sent.Count >= expected, 20_000);
        var frames = socket.Sent.Skip(1).ToList();
        frames.Should().HaveCount(Emitters * PerEmitter * 3, "every packet and attachment is written once");
        for (var f = 0; f < frames.Count; f += 3)
        {
            var text = frames[f].Should().BeOfType<string>("frame {0} must start a packet", f).Subject;
            var match = Regex.Match(text, @"^452-\[""bin"",(\d+),(\d+),");
            match.Success.Should().BeTrue("frame {0} is a binary event: {1}", f, text);
            var owner = new[] { byte.Parse(match.Groups[1].Value), byte.Parse(match.Groups[2].Value) };
            frames[f + 1].Should().BeEquivalentTo(owner, "the first attachment of {0} follows it directly", text);
            frames[f + 2].Should().BeEquivalentTo(owner, "the second attachment of {0} follows it directly", text);
        }

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "SQ-004: a ping queued behind waiting data is the next frame written")]
    public async Task SQ004()
    {
        var session = NewSession();
        var socket = new FakeWebSocket { BlockSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        _ = session.SendAsync("42[\"a\"]", CancellationToken.None);
        await WaitUntilAsync(() => socket.SendsEntered == 1, 2000);
        socket.SendsEntered.Should().Be(1, "the first packet is in flight");
        _ = session.SendAsync("42[\"b\"]", CancellationToken.None);
        _ = session.SendAsync("42[\"c\"]", CancellationToken.None);
        _ = session.SendAsync("2", CancellationToken.None);
        await Task.Delay(50);

        socket.ReleaseSends();
        await WaitUntilAsync(() => socket.SentText.Count == 4, 2000);
        socket.SentText.Should().Equal(new[] { "42[\"a\"]", "2", "42[\"b\"]", "42[\"c\"]" },
            "the heartbeat passes the waiting data; only the packet in flight can delay it");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 5000, "the receive loop must finish after the close frame");
    }

    [Fact(DisplayName = "SQ-005: a write that fails closes the session once; the pump ends")]
    public async Task SQ005()
    {
        var session = NewSession();
        var closes = 0;
        session.OnClose = () => Interlocked.Increment(ref closes);
        var socket = new FakeWebSocket { FailSends = true };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);

        var send = session.SendAsync("42[\"a\"]", CancellationToken.None);
        send.Status.Should().Be(TaskStatus.RanToCompletion, "the sender does not see the write");

        await WaitUntilAsync(() => !session.IsOpen, 2000);
        session.IsOpen.Should().BeFalse("a session never stays open without its writer");
        await Task.Delay(100);
        Volatile.Read(ref closes).Should().Be(1, "the writer closed the session, once");

        await WithTimeoutAsync(loop, 2000, "the receive pump ends with its session");
        Volatile.Read(ref closes).Should().Be(1, "the session is closed once");
    }

    [Fact(DisplayName = "SQ-012: DisconnectAsync(true) writes what was sent before it, then its disconnect packet, then the close frame")]
    public async Task SQ012()
    {
        using var provider = new ServiceCollection().AddSocketIO().BuildServiceProvider();
        var server = provider.GetRequiredService<SocketIOServer>();
        var router = provider.GetRequiredService<MessageRouter>();
        IServerSocket? socketIO = null;
        server.OnConnection(s =>
        {
            socketIO = s;
            return Task.CompletedTask;
        });

        var session = NewSession();
        var closes = 0;
        session.OnClose = () => Interlocked.Increment(ref closes);
        var socket = new FakeWebSocket { SendDelay = TimeSpan.FromMilliseconds(50) };
        var loop = _sut.HandleAsync(socket, session, CancellationToken.None);
        await router.RouteAsync(new ConnectedMessage { Namespace = "/" }, session, new Handshake());
        await WaitUntilAsync(() => socket.SentText.Count == 1, 2000);

        // What consumers do: tell the client why, then disconnect it.
        var emit = socketIO!.EmitAsync("error", new object[] { "bye" });
        var disconnect = socketIO.DisconnectAsync(true);
        await WithTimeoutAsync(Task.WhenAll(emit, disconnect), 2000, "neither waits long for the client");

        await WaitUntilAsync(() => socket.CloseOutputs == 1, 2000);
        socket.SentText.Skip(1).Should().Equal(new[] { "42[\"error\",\"bye\"]", "41" },
            "the event and the disconnect packet are written, in that order");
        socket.CloseOutputs.Should().Be(1, "the close frame follows the disconnect packet");
        session.IsOpen.Should().BeTrue("the session waits for the client's answer to the close frame");

        socket.QueueClose();
        await WithTimeoutAsync(loop, 2000, "the client's answer ends the pump");
        session.IsOpen.Should().BeFalse("and the session");
        Volatile.Read(ref closes).Should().Be(1, "closed once");
    }
}
