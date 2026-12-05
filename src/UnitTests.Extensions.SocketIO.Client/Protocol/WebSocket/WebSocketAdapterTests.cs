using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Ave.Extensions.SocketIO.Client.Protocol.WebSocket;
using Ave.Extensions.SocketIO.Protocol;

namespace UnitTests.Extensions.SocketIO.Client.Protocol.WebSocket;

public class WebSocketAdapterTests : IDisposable
{
    private readonly Mock<IWebSocketClientAdapter> _mockClientAdapter;
    private readonly Mock<ILogger<WebSocketAdapter>> _mockLogger;
    private readonly WebSocketAdapter _sut;

    public WebSocketAdapterTests()
    {
        _mockClientAdapter = new Mock<IWebSocketClientAdapter>();
        _mockLogger = new Mock<ILogger<WebSocketAdapter>>();
        _sut = new WebSocketAdapter(_mockLogger.Object, _mockClientAdapter.Object);
    }

    public void Dispose()
    {
        _sut.Dispose();
    }

    [Fact(DisplayName = "WSA-001: SendAsync with text message should encode to UTF8 and send as Text")]
    public async Task WSA001()
    {
        var message = new ProtocolMessage
        {
            Type = ProtocolMessageType.Text,
            Text = "hello"
        };

        byte[]? capturedData = null;
        WebSocketMessageType capturedType = default;
        _mockClientAdapter.Setup(c => c.SendAsync(It.IsAny<byte[]>(), It.IsAny<WebSocketMessageType>(), It.IsAny<CancellationToken>()))
            .Callback<byte[], WebSocketMessageType, CancellationToken>((data, type, _) =>
            {
                capturedData = data;
                capturedType = type;
            })
            .Returns(Task.CompletedTask);

        await _sut.SendAsync(message, CancellationToken.None);

        capturedData.Should().NotBeNull();
        Encoding.UTF8.GetString(capturedData!).Should().Be("hello");
        capturedType.Should().Be(WebSocketMessageType.Text);
    }

    [Fact(DisplayName = "WSA-002: SendAsync with binary message should send as Binary")]
    public async Task WSA002()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var message = new ProtocolMessage
        {
            Type = ProtocolMessageType.Bytes,
            Bytes = bytes
        };

        byte[]? capturedData = null;
        WebSocketMessageType capturedType = default;
        _mockClientAdapter.Setup(c => c.SendAsync(It.IsAny<byte[]>(), It.IsAny<WebSocketMessageType>(), It.IsAny<CancellationToken>()))
            .Callback<byte[], WebSocketMessageType, CancellationToken>((data, type, _) =>
            {
                capturedData = data;
                capturedType = type;
            })
            .Returns(Task.CompletedTask);

        await _sut.SendAsync(message, CancellationToken.None);

        capturedData.Should().BeEquivalentTo(bytes);
        capturedType.Should().Be(WebSocketMessageType.Binary);
    }

    [Fact(DisplayName = "WSA-003: SendAsync with text message where Text is null should throw ArgumentNullException")]
    public async Task WSA003()
    {
        var message = new ProtocolMessage
        {
            Type = ProtocolMessageType.Text,
            Text = null
        };

        var act = () => _sut.SendAsync(message, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact(DisplayName = "WSA-004: SendAsync with bytes message where Bytes is null should throw ArgumentNullException")]
    public async Task WSA004()
    {
        var message = new ProtocolMessage
        {
            Type = ProtocolMessageType.Bytes,
            Bytes = null
        };

        var act = () => _sut.SendAsync(message, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact(DisplayName = "WSA-005: ConnectAsync should delegate to client adapter")]
    public async Task WSA005()
    {
        var uri = new Uri("ws://localhost");
        _mockClientAdapter.Setup(c => c.ConnectAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockClientAdapter.Setup(c => c.ReceiveAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<WebSocketMessage>().Task); // Never completes

        await _sut.ConnectAsync(uri, CancellationToken.None);

        _mockClientAdapter.Verify(c => c.ConnectAsync(uri, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact(DisplayName = "WSA-006: SetDefaultHeader should delegate to client adapter")]
    public void WSA006()
    {
        _sut.SetDefaultHeader("Authorization", "Bearer token");

        _mockClientAdapter.Verify(c => c.SetDefaultHeader("Authorization", "Bearer token"), Times.Once);
    }

    [Fact(DisplayName = "WSA-007: Dispose should not throw")]
    public void WSA007()
    {
        var adapter = new WebSocketAdapter(_mockLogger.Object, _mockClientAdapter.Object);

        var act = () => adapter.Dispose();

        act.Should().NotThrow();
    }

    [Fact(DisplayName = "WSA-008: Dispose completes every send queued behind a blocked write")]
    public async Task WSA008()
    {
        const int Waiters = 40;

        // A write that parks until it is cancelled: a server that has stopped reading.
        var writes = 0;
        _mockClientAdapter.Setup(c => c.SendAsync(It.IsAny<byte[]>(), It.IsAny<WebSocketMessageType>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], WebSocketMessageType, CancellationToken>((_, _, ct) =>
            {
                Interlocked.Increment(ref writes);
                return Task.Delay(Timeout.Infinite, ct);
            });

        var holder = _sut.SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = "first" }, CancellationToken.None);
        var waiters = Enumerable
            .Range(0, Waiters)
            .Select(i => _sut.SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = $"e{i}" }, CancellationToken.None))
            .ToArray();
        await Task.Delay(100);
        waiters.Should().OnlyContain(t => !t.IsCompleted, "every other send queues behind the parked write");

        _sut.Dispose();

        var all = Task.WhenAll(waiters.Append(holder));
        var completed = await Task.WhenAny(all, Task.Delay(1000));
        completed.Should().BeSameAs(all, "a disposed adapter must release the parked write and every queued send within 1 s");
        await all;
        Volatile.Read(ref writes).Should().Be(1, "nothing is written after dispose");
    }

    [Fact(DisplayName = "WSA-009: a send handed the gate during Dispose writes nothing")]
    public async Task WSA009()
    {
        // The parked write ends inside Dispose (its cancellation callback runs inline) and releases the gate
        // there. The waiter's own cancellation is still being processed by SemaphoreSlim, so the waiter can
        // be handed the gate after dispose. Which arm wins is up to the thread pool, so no single round is
        // deterministic: a round hands the gate over about once in a thousand. With the re-check removed,
        // 10 000 rounds caught it in 20 of 20 runs, at least twice per run.
        const int Rounds = 10_000;
        var roundsWithLateWrite = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var writes = 0;
            var clientAdapter = new Mock<IWebSocketClientAdapter>();
            clientAdapter.Setup(c => c.SendAsync(It.IsAny<byte[]>(), It.IsAny<WebSocketMessageType>(), It.IsAny<CancellationToken>()))
                .Returns<byte[], WebSocketMessageType, CancellationToken>((_, _, ct) =>
                {
                    Interlocked.Increment(ref writes);
                    var parked = new TaskCompletionSource(); // synchronous continuations, on purpose
                    ct.Register(() => parked.TrySetCanceled(ct));
                    return parked.Task;
                });
            var sut = new WebSocketAdapter(Mock.Of<ILogger<WebSocketAdapter>>(), clientAdapter.Object);

            var holder = sut.SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = "first" }, CancellationToken.None);
            var waiter = sut.SendAsync(new ProtocolMessage { Type = ProtocolMessageType.Text, Text = "second" }, CancellationToken.None);
            sut.Dispose();

            var both = Task.WhenAll(holder, waiter);
            (await Task.WhenAny(both, Task.Delay(1000))).Should().BeSameAs(both, "dispose releases both sends");
            await both;
            if (Volatile.Read(ref writes) > 1) roundsWithLateWrite++;
        }

        roundsWithLateWrite.Should().Be(0, "nothing is written after dispose");
    }
}
