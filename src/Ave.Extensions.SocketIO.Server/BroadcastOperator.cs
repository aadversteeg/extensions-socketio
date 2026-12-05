using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Server.Rooms;

namespace Ave.Extensions.SocketIO.Server;

/// <summary>
/// Fluent builder for broadcasting events to targeted rooms.
/// </summary>
public class BroadcastOperator : IBroadcastOperator
{
    private readonly Namespace _namespace;
    private readonly IRoomManager _roomManager;
    private readonly HashSet<string> _targetRooms = new HashSet<string>();
    private readonly HashSet<string> _excludeRooms = new HashSet<string>();
    private readonly HashSet<string> _excludeSocketIds = new HashSet<string>();

    /// <summary>
    /// Initializes a new instance of the <see cref="BroadcastOperator"/> class.
    /// </summary>
    internal BroadcastOperator(Namespace ns, IRoomManager roomManager)
    {
        _namespace = ns;
        _roomManager = roomManager;
    }

    /// <summary>
    /// Adds a socket ID to the exclusion set.
    /// </summary>
    internal BroadcastOperator WithExclude(string socketId)
    {
        _excludeSocketIds.Add(socketId);
        return this;
    }

    /// <inheritdoc />
    public IBroadcastOperator To(string room)
    {
        _targetRooms.Add(room);
        return this;
    }

    /// <inheritdoc />
    public IBroadcastOperator To(IEnumerable<string> rooms)
    {
        foreach (var room in rooms)
        {
            _targetRooms.Add(room);
        }
        return this;
    }

    /// <inheritdoc />
    public IBroadcastOperator Except(string room)
    {
        _excludeRooms.Add(room);
        return this;
    }

    /// <inheritdoc />
    public IBroadcastOperator Except(IEnumerable<string> rooms)
    {
        foreach (var room in rooms)
        {
            _excludeRooms.Add(room);
        }
        return this;
    }

    /// <inheritdoc />
    /// <remarks>
    /// All receivers are sent to at once and awaited together, so one slow or dead receiver delays nobody
    /// else. A receiver lost to its transport (timed out, closed, aborted) is skipped: its own session closes
    /// it, and the broadcast still completes normally for the others. Any other failure, such as a payload
    /// that cannot be serialized, reaches the caller once every send has completed. The order of events per
    /// receiver is unchanged: the caller awaits the broadcast, and each receiver serializes its own sends.
    /// </remarks>
    public async Task EmitAsync(string eventName, IEnumerable<object> data)
    {
        var args = data as object[] ?? data.ToArray();
        var sends = new List<Task>();
        foreach (var socketId in ResolveTargetSocketIds())
        {
            var socket = _namespace.GetSocket(socketId);
            if (socket != null)
            {
                sends.Add(EmitToAsync(socket, eventName, args));
            }
        }

        await Task.WhenAll(sends).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName)
    {
        await EmitAsync(eventName, Enumerable.Empty<object>()).ConfigureAwait(false);
    }

    private async Task EmitToAsync(IServerSocket socket, string eventName, object[] args)
    {
        try
        {
            await socket.EmitAsync(eventName, args).ConfigureAwait(false);
        }
        catch (Exception e) when (IsTransportFailure(e))
        {
            _namespace.Logger.LogDebug(e, "Broadcast of '{Event}' to socket {SocketId} failed; skipped", eventName, socket.Id);
        }
    }

    /// <summary>What a dead, slow or closed receiver produces; nothing the caller could act on.</summary>
    private static bool IsTransportFailure(Exception e) =>
        e is TimeoutException
        || e is OperationCanceledException
        || e is WebSocketException
        || e is IOException
        || e is ObjectDisposedException;

    private HashSet<string> ResolveTargetSocketIds()
    {
        HashSet<string> targetIds;

        if (_targetRooms.Count > 0)
        {
            // Union of all target rooms
            targetIds = new HashSet<string>();
            foreach (var room in _targetRooms)
            {
                foreach (var id in _roomManager.GetSocketIds(room))
                {
                    targetIds.Add(id);
                }
            }
        }
        else
        {
            // All sockets in namespace
            targetIds = new HashSet<string>(_namespace.SocketIds);
        }

        // Exclude rooms
        foreach (var room in _excludeRooms)
        {
            foreach (var id in _roomManager.GetSocketIds(room))
            {
                targetIds.Remove(id);
            }
        }

        // Exclude individual sockets
        foreach (var id in _excludeSocketIds)
        {
            targetIds.Remove(id);
        }

        return targetIds;
    }
}
