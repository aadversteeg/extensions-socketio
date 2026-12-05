using System;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Engine.IO v4 heartbeat manager. Server sends ping, expects client pong within timeout.
/// </summary>
/// <remarks>
/// The ping goes out on a timer thread and the pong is handled on the receive pump, so the two meet on the
/// timers; <see cref="_lock"/> serializes them. The pong timer is armed before the ping is sent, because the
/// answer can arrive before the timer thread gets past the send.
/// </remarks>
public class HeartbeatV4Manager : IHeartbeatManager
{
    private readonly int _pingInterval;
    private readonly int _pingTimeout;
    private readonly ILogger<HeartbeatV4Manager> _logger;
    private readonly object _lock = new object();
    private Timer? _pingTimer;
    private Timer? _pongTimer;
    private long _pingsSent;
    private long _pingsAnswered;
    private IEngineIOSession? _session;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="HeartbeatV4Manager"/> class.
    /// </summary>
    public HeartbeatV4Manager(SocketIOServerOptions options, ILogger<HeartbeatV4Manager> logger)
    {
        _pingInterval = options.PingInterval;
        _pingTimeout = options.PingTimeout;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Start(IEngineIOSession session)
    {
        lock (_lock)
        {
            _session = session;
            SchedulePing();
        }
    }

    /// <inheritdoc />
    public void HandlePing()
    {
        // In v4, client doesn't send ping — this is a no-op
    }

    /// <inheritdoc />
    public void HandlePong()
    {
        lock (_lock)
        {
            _pingsAnswered = _pingsSent;
            _pongTimer?.Dispose();
            _pongTimer = null;
            SchedulePing();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _pingTimer?.Dispose();
            _pongTimer?.Dispose();
        }
    }

    /// <summary>Called with <see cref="_lock"/> held.</summary>
    private void SchedulePing()
    {
        if (_disposed || _session == null || !_session.IsOpen) return;

        _pingTimer?.Dispose();
        _pingTimer = new Timer(SendPing, null, _pingInterval, Timeout.Infinite);
    }

    private void SendPing(object? state)
    {
        IEngineIOSession session;
        lock (_lock)
        {
            if (_disposed || _session == null || !_session.IsOpen) return;
            session = _session;

            // Armed before the ping is sent, so the pong always finds the timer it must stop.
            var ping = ++_pingsSent;
            _pongTimer?.Dispose();
            _pongTimer = new Timer(OnPongTimeout, ping, _pingTimeout, Timeout.Infinite);
        }

        _logger.LogDebug("Sending ping to session {Sid}", session.Sid);
        session.SendAsync("2", CancellationToken.None).ConfigureAwait(false);
    }

    private void OnPongTimeout(object? state)
    {
        IEngineIOSession session;
        lock (_lock)
        {
            if (_disposed || _session == null || !_session.IsOpen) return;

            // A pong that came in while this callback was already on its way.
            if (_pingsAnswered >= (long)state!) return;
            session = _session;
        }

        _logger.LogWarning("Pong timeout for session {Sid}", session.Sid);
        session.CloseAsync().ConfigureAwait(false);
    }
}
