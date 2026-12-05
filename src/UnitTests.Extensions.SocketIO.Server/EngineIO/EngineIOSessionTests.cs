using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Server.EngineIO;
using FluentAssertions;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Outbound sends are queued per session and written by one writer. Concurrent <c>SendAsync</c> calls on one
/// <see cref="System.Net.WebSockets.WebSocket"/> are illegal, and this session has several independent
/// senders — the receive pump, heartbeat <c>Timer</c> threads, the dispatch task, and application code —
/// none of which can see each other.
/// </summary>
public class EngineIOSessionTests
{
    private static EngineIOSession NewWebSocketSession() =>
        new("sid-1", EngineIOVersion.V4, TransportProtocol.WebSocket);

    [Fact(DisplayName = "EIS-001: concurrent sends, heartbeat frames among them, never overlap inside the transport write")]
    public async Task EIS001()
    {
        const int Senders = 50;

        using var session = NewWebSocketSession();

        var inSend = 0;
        var overlaps = 0;
        var sent = new List<string>();

        _ = session.AttachWriter(async (msg, _) =>
        {
            if (Interlocked.Increment(ref inSend) > 1)
            {
                Interlocked.Increment(ref overlaps);
            }

            // Force a real suspension point: with a second writer, other sends walk straight in here.
            await Task.Yield();
            await Task.Delay(1);

            lock (sent) { sent.Add(msg.Text!); }
            Interlocked.Decrement(ref inSend);
        });

        var sends = Enumerable
            .Range(0, Senders)
            .Select(i => Task.Run(() => session.SendAsync(i % 5 == 0 ? "2" : $"4{i}", CancellationToken.None)))
            .ToArray();

        // Ten of the sends are pings; a ping that finds another one waiting is dropped, the data sends never are.
        const int DataSends = Senders - Senders / 5;
        await Task.WhenAll(sends);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline) { lock (sent) { if (sent.Count(t => t != "2") == DataSends) break; } await Task.Delay(10); }
        await Task.Delay(50);

        Volatile.Read(ref overlaps).Should().Be(0, "concurrent SendAsync on one WebSocket is illegal");
        lock (sent)
        {
            sent.Where(t => t != "2").Should().OnlyHaveUniqueItems().And.HaveCount(DataSends, "serializing must not drop or duplicate a send");
            sent.Should().Contain("2", "the pings were written too");
        }
    }

    [Fact(DisplayName = "EIS-002: a send that is still in flight does not block an unrelated receive")]
    public async Task EIS002()
    {
        using var session = NewWebSocketSession();

        var releaseSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;

        _ = session.AttachWriter(async (_, __) =>
        {
            sendEntered.TrySetResult(true);
            await releaseSend.Task;
        });
        session.OnMessage = _ =>
        {
            Interlocked.Increment(ref received);
            return Task.CompletedTask;
        };

        var blockedSend = session.SendAsync("41", CancellationToken.None);
        await sendEntered.Task;

        // The receive path must not touch the send gate — a stuck send may not stall inbound frames.
        var receive = session.ReceiveAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = "3" });
        var completed = await Task.WhenAny(receive, Task.Delay(2000));
        completed.Should().BeSameAs(receive, "receiving must not wait behind an in-flight send");

        Volatile.Read(ref received).Should().Be(1);

        releaseSend.TrySetResult(true);
        await blockedSend;
    }

    [Fact(DisplayName = "EIS-003: sends after the session closes are dropped, not written to a dead transport")]
    public async Task EIS003()
    {
        using var session = NewWebSocketSession();

        var writes = 0;
        var writer = session.AttachWriter((_, __) =>
        {
            Interlocked.Increment(ref writes);
            return Task.CompletedTask;
        });

        await session.SendAsync("41", CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref writes) == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        await session.CloseAsync();
        await session.SendAsync("42", CancellationToken.None);
        await writer;

        Volatile.Read(ref writes).Should().Be(1, "a closed session writes nothing further");
    }
}
