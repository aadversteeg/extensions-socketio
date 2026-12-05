using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Ave.Extensions.SocketIO;
using Ave.Extensions.SocketIO.Client;
using Ave.Extensions.SocketIO.Messages;

namespace IntegrationTests.Extensions.SocketIO.Client;

[Collection("SocketIO Integration Tests")]
public class AcknowledgementTests : IntegrationTestBase
{
    public AcknowledgementTests(SocketIOServerFixture fixture) : base(fixture) { }

    [Fact(DisplayName = "IAK-001: Emit with ack callback — callback invoked with server response")]
    public async Task IAK001()
    {
        if (ShouldSkip) return;

        using var client = CreateClient();
        var ackReceived = new TaskCompletionSource<bool>();

        await client.ConnectAsync();

        await client.EmitAsync("message-with-ack", Array.Empty<object>(), (IDataMessage _) =>
        {
            ackReceived.TrySetResult(true);
            return Task.CompletedTask;
        });

        var completed = await Task.WhenAny(ackReceived.Task, Task.Delay(5000));
        completed.Should().Be(ackReceived.Task, "ack callback should have been invoked");

        await client.DisconnectAsync();
    }

    [Fact(DisplayName = "IAK-002: Emit with ack and data — data echoed in ack")]
    public async Task IAK002()
    {
        if (ShouldSkip) return;

        using var client = CreateClient();
        var ackData = new TaskCompletionSource<string?>();

        await client.ConnectAsync();

        await client.EmitAsync("message-with-ack", new object[] { "ack-data" }, (IDataMessage msg) =>
        {
            var value = msg.GetValue<string>(0);
            ackData.TrySetResult(value);
            return Task.CompletedTask;
        });

        var completed = await Task.WhenAny(ackData.Task, Task.Delay(5000));
        completed.Should().Be(ackData.Task, "ack callback should have been invoked with data");

        var value = await ackData.Task;
        value.Should().Be("ack-data");

        await client.DisconnectAsync();
    }

    [Fact(DisplayName = "IAK-003: Ack with string parameter — echoed back via 1:ack")]
    public async Task IAK003()
    {
        if (ShouldSkip) return;

        using var client = CreateClient();
        var ackData = new TaskCompletionSource<string?>();

        await client.ConnectAsync();

        await client.EmitAsync("1:ack", new object[] { "action" }, (IDataMessage msg) =>
        {
            var value = msg.GetValue<string>(0);
            ackData.TrySetResult(value);
            return Task.CompletedTask;
        });

        var completed = await Task.WhenAny(ackData.Task, Task.Delay(5000));
        completed.Should().Be(ackData.Task, "ack callback should have been invoked with data");

        var value = await ackData.Task;
        value.Should().Be("action");

        await client.DisconnectAsync();
    }

    [Fact(DisplayName = "IAK-004: Server-side ack — client sends ack data, server echoes result")]
    public async Task IAK004()
    {
        if (ShouldSkip) return;

        using var client = CreateClient();
        var resultReceived = new TaskCompletionSource<IEventContext>();

        client.On("ack-on-client", async ctx =>
        {
            await ctx.SendAckDataAsync(new object[] { 1, 2 });
        });
        client.On("end-ack-on-client", ctx =>
        {
            resultReceived.TrySetResult(ctx);
            return Task.CompletedTask;
        });

        await client.ConnectAsync();
        await client.EmitAsync("begin-ack-on-client");

        var completed = await Task.WhenAny(resultReceived.Task, Task.Delay(5000));
        completed.Should().Be(resultReceived.Task, "end-ack-on-client event should have been received");

        var ctx = await resultReceived.Task;
        ctx.GetValue<int>(0).Should().Be(1);
        ctx.GetValue<int>(1).Should().Be(2);

        await client.DisconnectAsync();
    }

    [Fact(DisplayName = "IAK-005: Concurrent emits with ack — every emit gets its own answer")]
    public async Task IAK005()
    {
        if (ShouldSkip) return;

        // Each emit sends a value no other emit sends and the server echoes it in the ack, so an answer
        // delivered to the wrong callback fails the test as well as an answer that never comes.
        const int Threads = 16;
        const int EmitsPerThread = 200;

        using var client = CreateClient();
        string? disconnectReason = null;
        client.OnDisconnected += (_, reason) => Volatile.Write(ref disconnectReason, reason);
        await client.ConnectAsync();

        var answers = new TaskCompletionSource<bool>[Threads * EmitsPerThread];
        var received = new string?[answers.Length];
        for (var i = 0; i < answers.Length; i++)
        {
            answers[i] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // An async start gate: a blocking one would hold thread-pool threads the client needs to answer the
        // test server's pings (200 ms timeout).
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var senders = Enumerable.Range(0, Threads).Select(t => Task.Run(async () =>
        {
            await start.Task;
            for (var i = 0; i < EmitsPerThread; i++)
            {
                var n = t * EmitsPerThread + i;
                await client.EmitAsync("message-with-ack", new object[] { $"{t}-{i}" }, (IDataMessage msg) =>
                {
                    Volatile.Write(ref received[n], msg.GetValue<string>(0));
                    answers[n].TrySetResult(true);
                    return Task.CompletedTask;
                });
            }
        })).ToArray();
        start.SetResult(true);
        var sent = Task.WhenAll(senders);
        await Task.WhenAny(sent);
        Volatile.Read(ref disconnectReason).Should().BeNull("the client must stay connected during the burst");
        await sent;

        var all = Task.WhenAll(answers.Select(a => a.Task));
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30)));

        var missing = answers.Count(a => !a.Task.IsCompleted);
        var crossed = Enumerable.Range(0, answers.Length).Count(n =>
            answers[n].Task.IsCompleted
            && Volatile.Read(ref received[n]) != $"{n / EmitsPerThread}-{n % EmitsPerThread}");
        (missing, crossed).Should().Be((0, 0),
            $"each of the {answers.Length} acked emits must get its own answer (missing {missing}, crossed {crossed})");

        await client.DisconnectAsync();
    }
}
