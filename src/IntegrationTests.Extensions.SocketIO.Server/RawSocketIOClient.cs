using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntegrationTests.Extensions.SocketIO.Server;

/// <summary>
/// A bare Engine.IO v4 / Socket.IO client on a <see cref="ClientWebSocket"/>, so a test can decide exactly
/// when the client stops reading. A peer that stops reading is what fills the TCP window and parks the
/// server's write: no full client library exposes that switch.
/// </summary>
internal sealed class RawSocketIOClient : IAsyncDisposable
{
    private const int PaceUnit = 64 * 1024;

    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, DateTime> _events = new();
    private readonly ConcurrentDictionary<string, int> _lengths = new();
    private volatile bool _stopReading;
    private volatile bool _disconnected;
    private Task? _readLoop;
    private int _unpacedBytes;

    private RawSocketIOClient()
    {
    }

    /// <summary>
    /// Connects, reads the Engine.IO open packet and sends the Socket.IO connect for the default namespace.
    /// Reads nothing after that until <see cref="StartReading"/> is called.
    /// </summary>
    public static async Task<RawSocketIOClient> ConnectAsync(int port, string name)
    {
        var client = new RawSocketIOClient();
        var uri = new Uri($"ws://127.0.0.1:{port}/socket.io/?EIO=4&transport=websocket&name={name}");
        await client._ws.ConnectAsync(uri, CancellationToken.None).ConfigureAwait(false);

        var open = await client.ReceiveTextAsync(CancellationToken.None).ConfigureAwait(false);
        if (open == null || !open.StartsWith("0", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected an Engine.IO open packet, got '{open}'");
        }

        await client.SendTextAsync("40").ConfigureAwait(false);
        return client;
    }

    /// <summary>
    /// Reads every frame: answers pings, records the first argument of each event (the test's label) with
    /// its arrival time.
    /// </summary>
    public void StartReading() => _readLoop = Task.Run(ReadLoopAsync);

    /// <summary>
    /// Stops reading after the frame that is currently awaited. Pings go unanswered from then on.
    /// </summary>
    public void StopReading() => _stopReading = true;

    /// <summary>
    /// Pause after every 64 KB read: a client that keeps reading, at a limited rate. Zero reads at full speed.
    /// </summary>
    public TimeSpan ReadDelay { get; set; }

    /// <summary>Number of distinct events received so far.</summary>
    public int EventCount => _events.Count;

    /// <summary>Arrival time of the event whose first argument is <paramref name="label"/>, if it arrived.</summary>
    public bool TryGetArrival(string label, out DateTime arrivedAt) => _events.TryGetValue(label, out arrivedAt);

    /// <summary>Length in characters of the frame of the event whose first argument is <paramref name="label"/>.</summary>
    public bool TryGetLength(string label, out int length) => _lengths.TryGetValue(label, out length);

    /// <summary>True once the server's Socket.IO disconnect packet ("41") has arrived.</summary>
    public bool Disconnected => _disconnected;

    public async Task<bool> WaitForEventAsync(string label, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_events.ContainsKey(label)) return true;
            await Task.Delay(5).ConfigureAwait(false);
        }

        return _events.ContainsKey(label);
    }

    public async ValueTask DisposeAsync()
    {
        _stopReading = true;
        _cts.Cancel();
        _ws.Abort();
        if (_readLoop != null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch { /* aborted on purpose */ }
        }
        _ws.Dispose();
        _cts.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stopReading && _ws.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(_cts.Token).ConfigureAwait(false);
                if (text == null || _stopReading) return;

                if (text == "2")
                {
                    await SendTextAsync("3").ConfigureAwait(false);
                }
                else if (text.StartsWith("42", StringComparison.Ordinal))
                {
                    var label = LabelOf(text);
                    _lengths.TryAdd(label, text.Length);
                    _events.TryAdd(label, DateTime.UtcNow);
                }
                else if (text == "41")
                {
                    _disconnected = true;
                }
            }
        }
        catch (Exception e) when (e is WebSocketException || e is OperationCanceledException || e is ObjectDisposedException)
        {
            // The server closed us, or the test is done.
        }
    }

    /// <summary>
    /// The label is the event's first argument, a string written by the test: <c>42["evt","label",...]</c>.
    /// Cut by hand so a multi-megabyte payload is never parsed.
    /// </summary>
    private static string LabelOf(string frame)
    {
        var comma = frame.IndexOf(',');
        if (comma < 0) return string.Empty;
        var start = frame.IndexOf('"', comma) + 1;
        var end = frame.IndexOf('"', start);
        return start > 0 && end > start ? frame.Substring(start, end - start) : string.Empty;
    }

    private async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            await PaceAsync(result.Count, cancellationToken).ConfigureAwait(false);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>Applies <see cref="ReadDelay"/> once per 64 KB, however the socket splits the reads.</summary>
    private async Task PaceAsync(int bytesRead, CancellationToken cancellationToken)
    {
        if (ReadDelay <= TimeSpan.Zero) return;

        _unpacedBytes += bytesRead;
        while (_unpacedBytes >= PaceUnit)
        {
            _unpacedBytes -= PaceUnit;
            await Task.Delay(ReadDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task SendTextAsync(string text) =>
        _ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None);
}
