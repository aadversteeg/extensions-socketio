using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// Thread-safe in-memory store for Engine.IO sessions.
/// </summary>
public class EngineIOSessionStore : IEngineIOSessionStore
{
    private readonly ConcurrentDictionary<string, IEngineIOSession> _sessions =
        new ConcurrentDictionary<string, IEngineIOSession>();

    private readonly ISessionIdGenerator _idGenerator;
    private readonly ILogger<EngineIOSessionStore> _logger;
    private readonly SocketIOServerOptions _options;
    private readonly ILogger<EngineIOSession> _sessionLogger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSessionStore"/> class.
    /// </summary>
    public EngineIOSessionStore(ISessionIdGenerator idGenerator)
        : this(idGenerator, NullLogger<EngineIOSessionStore>.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSessionStore"/> class.
    /// </summary>
    public EngineIOSessionStore(ISessionIdGenerator idGenerator, ILogger<EngineIOSessionStore> logger)
    {
        _idGenerator = idGenerator;
        _logger = logger;
        _options = new SocketIOServerOptions();
        _sessionLogger = NullLogger<EngineIOSession>.Instance;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EngineIOSessionStore"/> class whose sessions take the server
    /// options, which carry the send queue bound.
    /// </summary>
    public EngineIOSessionStore(
        ISessionIdGenerator idGenerator, SocketIOServerOptions options, ILoggerFactory loggerFactory)
    {
        _idGenerator = idGenerator;
        _logger = loggerFactory.CreateLogger<EngineIOSessionStore>();
        _options = options;
        _sessionLogger = loggerFactory.CreateLogger<EngineIOSession>();
    }

    /// <inheritdoc />
    public IEngineIOSession Create(EngineIOVersion version, TransportProtocol transport)
    {
        var sid = _idGenerator.Generate();
        var session = new EngineIOSession(sid, version, transport, _options, _sessionLogger);
        _sessions.TryAdd(sid, session);
        _logger.LogDebug("Engine.IO session created: sid={Sid}, version={Version}, transport={Transport}", sid, version, transport);
        return session;
    }

    /// <inheritdoc />
    public IEngineIOSession? Get(string sid)
    {
        _sessions.TryGetValue(sid, out var session);
        return session;
    }

    /// <inheritdoc />
    public bool Remove(string sid)
    {
        if (_sessions.TryRemove(sid, out var session))
        {
            session.Dispose();
            _logger.LogDebug("Engine.IO session removed: sid={Sid}", sid);
            return true;
        }
        return false;
    }

    /// <inheritdoc />
    public int Count => _sessions.Count;
}
