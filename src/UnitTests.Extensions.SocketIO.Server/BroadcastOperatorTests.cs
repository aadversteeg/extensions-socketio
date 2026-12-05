using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using UnitTests.Extensions.SocketIO.Server.EngineIO;

namespace UnitTests.Extensions.SocketIO.Server;

/// <summary>
/// Sending one event to many sockets: to a room (<c>To</c>) and to everyone (<c>EmitAsync</c> on the server
/// or a namespace). The event is serialized once and queued for every receiver; queuing never waits, so one
/// receiver that does not take its writes delays nobody else.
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

    [Fact(DisplayName = "BRO-001: server.EmitAsync completes at once while receivers stall; the others get the event")]
    public async Task BRO001()
    {
        var healthy = new[] { await ConnectAsync("h1"), await ConnectAsync("h2"), await ConnectAsync("h3") };
        var stalled = new[] { await ConnectAsync("s1"), await ConnectAsync("s2") };
        foreach (var receiver in stalled) receiver.Stall();

        var emit = _server.EmitAsync("evt", new object[] { "x" });
        emit.Status.Should().Be(TaskStatus.RanToCompletion, "a broadcast only queues; it never waits for a receiver");

        await WaitUntilAsync(() => stalled.All(r => r.WritesEntered > 0) && healthy.All(r => r.Events.Count == 1), 1000);
        stalled.Should().OnlyContain(r => r.WritesEntered > 0, "every receiver's writer has the event");
        healthy.Should().OnlyContain(r => r.Events.Count == 1, "the healthy receivers get the event while the others stall");

        foreach (var receiver in stalled) receiver.Release();
        await WaitUntilAsync(() => stalled.All(r => r.Events.Count == 1), 1000);
        stalled.Should().OnlyContain(r => r.Events.Count == 1, "a stalled receiver gets the event once it takes it");
    }

    [Fact(DisplayName = "BRO-002: a broadcast of a payload that cannot be serialized throws to the caller; nobody gets anything")]
    public async Task BRO002()
    {
        var receivers = new[] { await ConnectAsync("a"), await ConnectAsync("b") };
        var loop = new SelfReference();
        loop.Self = loop;

        var toRoom = async () => await _server.To(Room).EmitAsync("evt", new object[] { loop });
        await toRoom.Should().ThrowAsync<JsonException>("a programming error is not a dead receiver");

        var toAll = async () => await _server.EmitAsync("evt", new object[] { loop });
        await toAll.Should().ThrowAsync<JsonException>("emit to everyone serializes the same way");

        await Task.Delay(100);
        receivers.Should().OnlyContain(r => r.WritesEntered == 0, "the payload fails before any receiver gets it");
    }

    [Fact(DisplayName = "BRO-005: a receiver whose write fails is closed; the broadcast completes and the others get the event")]
    public async Task BRO005()
    {
        var broken = await ConnectAsync("broken");
        var healthy = await ConnectAsync("healthy");
        broken.FailWith(new IOException("connection reset"));

        await WithTimeoutAsync(_server.To(Room).EmitAsync("evt", new object[] { "x" }), 1000,
            "a broadcast does not wait for the write");
        await WaitUntilAsync(() => !broken.Session.IsOpen && healthy.Events.Count == 1, 1000);

        broken.Session.IsOpen.Should().BeFalse("a failed write closes that receiver's session");
        healthy.Events.Should().ContainSingle("the other receiver still got the event");
    }

    [Fact(DisplayName = "BRO-006: a broadcast serializes once; every receiver is written the same messages")]
    public async Task BRO006()
    {
        var receivers = new[] { await ConnectAsync("a"), await ConnectAsync("b"), await ConnectAsync("c") };

        await _server.To(Room).EmitAsync("evt", new object[] { "x", new byte[] { 1, 2, 3 } });
        await WaitUntilAsync(() => receivers.All(r => r.Written.Count == 2), 1000);

        receivers.Should().OnlyContain(r => r.Written.Count == 2, "the text message and its attachment");
        foreach (var receiver in receivers.Skip(1))
        {
            receiver.Written.Should().Equal(receivers[0].Written, ReferenceEquals, "the one serialized packet is queued for everyone");
        }
    }

    private async Task<Receiver> ConnectAsync(string sid)
    {
        var receiver = new Receiver(sid);
        await _router.RouteAsync(new ConnectedMessage { Namespace = "/" }, receiver.Session, new Handshake());
        await WaitUntilAsync(() => receiver.Written.Count == 1, 1000);
        receiver.Written.Should().ContainSingle("the CONNECT answer is written");
        receiver.Clear();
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
        private readonly List<ProtocolMessage> _written = new();
        private readonly List<string> _events = new();
        private int _writesEntered;

        public Receiver(string sid)
        {
            Session = new EngineIOSession(sid, EngineIOVersion.V4, TransportProtocol.WebSocket);
            Session.AttachWriter(async (message, _) =>
            {
                if (message.Text?.StartsWith("4", StringComparison.Ordinal) == true
                    && !message.Text.StartsWith("40", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _writesEntered);
                }

                if (_failure != null) throw _failure;
                if (_stalled) await _released.Task.ConfigureAwait(false);
                lock (_written)
                {
                    _written.Add(message);
                    if (message.Text != null) _events.Add(message.Text);
                }
            });
        }

        public EngineIOSession Session { get; }

        /// <summary>Text messages written, in order.</summary>
        public IReadOnlyList<string> Events { get { lock (_written) { return _events.ToArray(); } } }

        /// <summary>Every message written, in order.</summary>
        public IReadOnlyList<ProtocolMessage> Written { get { lock (_written) { return _written.ToArray(); } } }

        public void Clear()
        {
            lock (_written)
            {
                _written.Clear();
                _events.Clear();
            }
        }

        /// <summary>Packet writes started other than the CONNECT answer, parked ones included.</summary>
        public int WritesEntered => Volatile.Read(ref _writesEntered);

        /// <summary>Writes park until <see cref="Release"/>: a peer that stopped reading.</summary>
        public void Stall() => _stalled = true;

        public void Release() => _released.TrySetResult(true);

        public void FailWith(Exception failure) => _failure = failure;
    }
}
