using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Messages;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Server;
using Ave.Extensions.SocketIO.Server.EngineIO;
using Ave.Extensions.SocketIO.Server.Middleware;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTests.Extensions.SocketIO.Server;

/// <summary>
/// Sending one event to many sockets: to a room (<c>To</c>) and to everyone (<c>EmitAsync</c> on the server
/// or a namespace). All receivers are sent to at once, so one receiver that does not take its write delays
/// nobody else; a receiver lost to its transport is skipped, any other failure reaches the caller.
/// </summary>
public class BroadcastOperatorTests : IDisposable
{
    private const string Room = "room";

    private readonly ServiceProvider _provider;
    private readonly SocketIOServer _server;
    private readonly MessageRouter _router;

    public BroadcastOperatorTests()
    {
        _provider = new ServiceCollection().AddSocketIO().BuildServiceProvider();
        _server = _provider.GetRequiredService<SocketIOServer>();
        _router = _provider.GetRequiredService<MessageRouter>();
        _server.OnConnection(socket => socket.JoinAsync(Room));
    }

    public void Dispose() => _provider.Dispose();

    [Fact(DisplayName = "BRO-001: server.EmitAsync starts every receiver at once; stalled receivers delay nobody")]
    public async Task BRO001()
    {
        var healthy = new[] { await ConnectAsync("h1"), await ConnectAsync("h2"), await ConnectAsync("h3") };
        var stalled = new[] { await ConnectAsync("s1"), await ConnectAsync("s2") };
        foreach (var receiver in stalled) receiver.Stall();

        var emit = _server.EmitAsync("evt", new object[] { "x" });

        // Two stalled receivers: whatever the order, a one-by-one loop never reaches the second one.
        await WaitUntilAsync(() => stalled.All(r => r.WritesEntered > 0) && healthy.All(r => r.Events.Count == 1), 1000);
        stalled.Should().OnlyContain(r => r.WritesEntered > 0, "every receiver is sent to at once");
        healthy.Should().OnlyContain(r => r.Events.Count == 1, "the healthy receivers get the event while the others stall");
        emit.IsCompleted.Should().BeFalse("the emit waits for every receiver");

        foreach (var receiver in stalled) receiver.Release();
        await WithTimeoutAsync(emit, 1000, "the emit completes once every receiver has taken its write");
    }

    [Fact(DisplayName = "BRO-002: a broadcast of a payload that cannot be serialized throws to the caller")]
    public async Task BRO002()
    {
        await ConnectAsync("a");
        await ConnectAsync("b");
        var loop = new SelfReference();
        loop.Self = loop;

        var toRoom = async () => await _server.To(Room).EmitAsync("evt", new object[] { loop });
        await toRoom.Should().ThrowAsync<JsonException>("a programming error is not a dead receiver");

        var toAll = async () => await _server.EmitAsync("evt", new object[] { loop });
        await toAll.Should().ThrowAsync<JsonException>("emit to everyone fans out the same way");
    }

    [Fact(DisplayName = "BRO-003: a failure that is not the transport's reaches the caller after every send has completed")]
    public async Task BRO003()
    {
        var failing = await ConnectAsync("failing");
        var slow = await ConnectAsync("slow");
        failing.FailWith(new InvalidOperationException("boom"));
        slow.Stall();

        var emit = _server.To(Room).EmitAsync("evt", new object[] { "x" });
        await WaitUntilAsync(() => slow.WritesEntered > 0, 1000);
        await Task.Delay(100);
        emit.IsCompleted.Should().BeFalse("the broadcast waits for every receiver before it reports a failure");

        slow.Release();
        var act = async () => await WithTimeoutAsync(emit, 1000, "the broadcast completes once every send has");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        slow.Events.Should().ContainSingle("the other receiver still got the event");
    }

    [Fact(DisplayName = "BRO-004: receivers lost to their transport are skipped; the broadcast completes for the others")]
    public async Task BRO004()
    {
        var failures = new Exception[]
        {
            new TimeoutException(),
            new OperationCanceledException(),
            new WebSocketException(),
            new IOException(),
            new ObjectDisposedException("socket"),
        };
        var lost = new List<Receiver>();
        for (var i = 0; i < failures.Length; i++)
        {
            var receiver = await ConnectAsync($"lost{i}");
            receiver.FailWith(failures[i]);
            lost.Add(receiver);
        }
        var healthy = await ConnectAsync("healthy");

        await WithTimeoutAsync(_server.To(Room).EmitAsync("evt", new object[] { "x" }), 1000,
            "transport failures do not fail the broadcast");
        await WithTimeoutAsync(_server.EmitAsync("evt", new object[] { "y" }), 1000,
            "nor the emit to everyone");
        healthy.Events.Should().HaveCount(2);
    }

    private async Task<Receiver> ConnectAsync(string sid)
    {
        var receiver = new Receiver(sid);
        await _router.RouteAsync(new ConnectedMessage { Namespace = "/" }, receiver.Session, new Handshake());
        receiver.Events.Clear(); // the CONNECT answer
        return receiver;
    }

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

    private sealed class SelfReference
    {
        public SelfReference? Self { get; set; }
    }

    /// <summary>One WebSocket session whose writes the test controls.</summary>
    private sealed class Receiver
    {
        private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _stalled;
        private volatile Exception? _failure;
        private int _writesEntered;

        public Receiver(string sid)
        {
            Session = new EngineIOSession(sid, EngineIOVersion.V4, TransportProtocol.WebSocket);
            Session.WebSocketSend = async (message, _) =>
            {
                if (message.Text!.StartsWith("42", StringComparison.Ordinal)) Interlocked.Increment(ref _writesEntered);
                if (_failure != null) throw _failure;
                if (_stalled) await _released.Task.ConfigureAwait(false);
                lock (Events) { Events.Add(message.Text!); }
            };
        }

        public EngineIOSession Session { get; }

        public List<string> Events { get; } = new();

        /// <summary>Event writes started, parked ones included.</summary>
        public int WritesEntered => Volatile.Read(ref _writesEntered);

        /// <summary>Writes park until <see cref="Release"/>: a peer that stopped reading.</summary>
        public void Stall() => _stalled = true;

        public void Release() => _released.TrySetResult(true);

        public void FailWith(Exception failure) => _failure = failure;
    }
}
