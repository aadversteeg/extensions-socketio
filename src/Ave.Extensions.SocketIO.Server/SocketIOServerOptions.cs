using System.Collections.Generic;

namespace Ave.Extensions.SocketIO.Server;

/// <summary>
/// Configuration options for the Socket.IO server.
/// </summary>
public class SocketIOServerOptions
{
    /// <summary>
    /// Gets or sets the path prefix for Socket.IO requests. Defaults to "/socket.io/".
    /// </summary>
    public string Path { get; set; } = "/socket.io/";

    /// <summary>
    /// Gets or sets the ping interval in milliseconds. Defaults to 25000.
    /// </summary>
    public int PingInterval { get; set; } = 25000;

    /// <summary>
    /// Gets or sets the ping timeout in milliseconds. Defaults to 20000.
    /// Pings and pongs go ahead of the messages still queued for a client; the message being written and what the
    /// transport has already buffered go first. On Engine.IO v4 a client that does not take those within one ping
    /// timeout is closed; on v3 the client's own pings decide.
    /// A client that takes nothing at all is closed by the ping timeout on Engine.IO v4; an Engine.IO v3 client that
    /// keeps pinging without reading is ended only when its queue passes <see cref="MaxSendQueueBytes"/>.
    /// </summary>
    public int PingTimeout { get; set; } = 20000;

    /// <summary>
    /// Gets or sets the bound on the data waiting for one client, counted as text characters plus binary bytes; text
    /// costs about twice that in memory. A packet (an event or acknowledgement with its binary attachments) that finds
    /// packets already waiting and would take the waiting size past the bound closes that client's session, and what
    /// waited is dropped. A packet that finds nothing waiting is always accepted, whatever its size, and the packet
    /// being written does not count. Senders never wait for a client; this bound and the heartbeat are what end a
    /// client that does not take its data. Set it well above the largest packets sent in a row: with packets larger
    /// than the bound, whether a healthy client is cut depends on how far its writer has got. Zero or less disables
    /// the bound. Defaults to 16 MiB.
    /// </summary>
    public int MaxSendQueueBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the maximum payload size in bytes. Defaults to 1MB.
    /// </summary>
    public int MaxPayload { get; set; } = 1_000_000;

    /// <summary>
    /// Gets or sets the allowed transport protocols.
    /// </summary>
    public ISet<TransportProtocol> Transports { get; set; } = new HashSet<TransportProtocol>
    {
        TransportProtocol.Polling,
        TransportProtocol.WebSocket,
    };

    /// <summary>
    /// Gets or sets the allowed Engine.IO protocol versions.
    /// </summary>
    public ISet<EngineIOVersion> AllowedEIOVersions { get; set; } = new HashSet<EngineIOVersion>
    {
        EngineIOVersion.V3,
        EngineIOVersion.V4,
    };

    /// <summary>
    /// Gets or sets whether transport upgrades (polling to WebSocket) are allowed.
    /// </summary>
    public bool AllowUpgrades { get; set; } = true;
}
