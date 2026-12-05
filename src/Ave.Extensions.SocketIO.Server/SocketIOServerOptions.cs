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
    /// On Engine.IO v4 the timeout runs from the moment the server queues its ping, and the ping waits behind
    /// the writes already queued for that client, so a client with more than one ping timeout of writes queued
    /// is closed, even when it reads steadily.
    /// </summary>
    public int PingTimeout { get; set; } = 20000;

    /// <summary>
    /// Gets or sets the send deadline in milliseconds: how long one write to a WebSocket client may take.
    /// The time a send waits for its turn behind earlier writes does not count, so the deadline does not cut a
    /// client that is slow but keeps reading, however much is queued for it; on Engine.IO v4 the heartbeat
    /// still does (see <see cref="PingTimeout"/>). A write that misses the deadline closes that
    /// client's session, which releases every send queued behind it, so a client that stops reading holds
    /// up its senders for one deadline at most. Zero or less disables the deadline. Defaults to 5000.
    /// </summary>
    public int SendTimeout { get; set; } = 5000;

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
