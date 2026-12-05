using System;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;
using Ave.Extensions.SocketIO.Server.EngineIO;

namespace UnitTests.Extensions.SocketIO.Server.EngineIO;

internal static class SessionWriter
{
    /// <summary>
    /// Starts the session's writer on a test write callback, the way the WebSocket transport does with a socket.
    /// Returns the writer.
    /// </summary>
    public static Task AttachWriter(
        this EngineIOSession session,
        Func<ProtocolMessage, CancellationToken, Task> write,
        Func<CancellationToken, Task>? closeOutput = null) =>
        session.AttachWebSocket(write, closeOutput ?? (_ => Task.CompletedTask), () => { });
}
