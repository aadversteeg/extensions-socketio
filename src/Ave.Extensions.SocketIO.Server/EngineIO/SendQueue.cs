using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ave.Extensions.SocketIO.Protocol;

namespace Ave.Extensions.SocketIO.Server.EngineIO;

/// <summary>
/// The outgoing messages of one session, waiting for the one consumer that takes them: the WebSocket writer, or
/// before that the polling requests. Adding never waits.
/// </summary>
/// <remarks>
/// Two lanes. Engine.IO ping and pong frames go ahead of waiting data, so a long queue does not delay the
/// heartbeat; only the unit being written can. At most one ping and one pong wait: a frame that finds the same frame
/// already waiting is dropped, so a client that pings in a loop and never reads holds nothing. A data unit is one
/// Socket.IO packet: its text message and its
/// binary attachments, taken and written together. The bound applies to data units only: a unit is refused when
/// units are already waiting and the waiting size with this unit would pass the limit. A unit that finds nothing
/// waiting is always accepted, and a unit the consumer has taken no longer counts. Sizes are text characters plus
/// binary bytes.
/// </remarks>
internal sealed class SendQueue
{
    private static readonly IReadOnlyList<ProtocolMessage> Ping = Frame("2");
    private static readonly IReadOnlyList<ProtocolMessage> Pong = Frame("3");

    private readonly object _lock = new object();
    private readonly Queue<Unit> _units = new Queue<Unit>();
    private readonly long _limit;
    private long _waitingBytes;
    private bool _pingWaiting;
    private bool _pongWaiting;
    private State _state;
    private bool _hasWriter;
    private TaskCompletionSource<bool>? _writerWake;
    private TaskCompletionSource<ProtocolMessage[]>? _poll;

    public SendQueue(long limit)
    {
        _limit = limit;
    }

    private enum State
    {
        /// <summary>Takes heartbeat frames and data units.</summary>
        Open,

        /// <summary>Takes heartbeat frames only; ends once the data units waiting have been taken.</summary>
        Closing,

        /// <summary>Takes nothing.</summary>
        Ended,
    }

    /// <summary>Engine.IO ping ("2") and pong ("3") packets, which carry no payload.</summary>
    public static bool IsHeartbeatFrame(string? text) => text == "2" || text == "3";

    /// <summary>
    /// Adds one unit. Returns <see cref="AddResult.Overflow"/> once, for the unit that passed the bound; the queue
    /// has then dropped everything and takes nothing more. <paramref name="waitingBytes"/> is the size that was
    /// waiting when the unit was refused.
    /// </summary>
    public AddResult Add(IReadOnlyList<ProtocolMessage> messages, out long waitingBytes)
    {
        waitingBytes = 0;
        var heartbeat = messages.Count == 1 && IsHeartbeatFrame(messages[0].Text);
        TaskCompletionSource<bool>? wake = null;
        lock (_lock)
        {
            if (_state == State.Ended || (_state == State.Closing && !heartbeat)) return AddResult.Dropped;

            if (heartbeat)
            {
                var ping = messages[0].Text == "2";
                if (ping ? _pingWaiting : _pongWaiting) return AddResult.Dropped;
                if (ping) _pingWaiting = true;
                else _pongWaiting = true;
            }
            else
            {
                var bytes = SizeOf(messages);
                if (_limit > 0 && _units.Count > 0 && _waitingBytes + bytes > _limit)
                {
                    waitingBytes = _waitingBytes;
                    EndLocked();
                    return AddResult.Overflow;
                }

                _units.Enqueue(new Unit(messages, bytes));
                _waitingBytes += bytes;
            }

            if (_hasWriter)
            {
                wake = _writerWake;
                _writerWake = null;
            }
            else if (_poll != null)
            {
                // Completed under the lock, so a request that is cancelled at the same moment cannot lose what it
                // was handed. Its continuations run asynchronously.
                _poll.TrySetResult(TakeAllLocked());
                _poll = null;
            }
        }

        wake?.TrySetResult(true);
        return AddResult.Accepted;
    }

    /// <summary>
    /// Stops taking data units. Returns true when nothing is waiting, so the caller can close now; otherwise the
    /// consumer that takes the last unit learns that the close is due.
    /// </summary>
    public bool BeginClose()
    {
        TaskCompletionSource<bool>? wake;
        lock (_lock)
        {
            if (_state != State.Open) return false;
            if (_units.Count == 0 && !_hasWriter)
            {
                EndLocked();
                return true;
            }

            _state = State.Closing;
            wake = _writerWake;
            _writerWake = null;
        }

        wake?.TrySetResult(true);
        return false;
    }

    /// <summary>Drops everything waiting and takes nothing more. A waiting polling request gets nothing.</summary>
    public void End()
    {
        lock (_lock)
        {
            EndLocked();
        }
    }

    /// <summary>
    /// The WebSocket writer becomes the one consumer: from now on polling requests get nothing.
    /// </summary>
    public void AttachWriter()
    {
        lock (_lock)
        {
            _hasWriter = true;
        }
    }

    /// <summary>
    /// For the writer: the next unit to write, heartbeat frames first. Waits while nothing is waiting. Returns null
    /// once, when a close was asked for and every unit before it has been taken: the writer closes its output then.
    /// </summary>
    public async Task<IReadOnlyList<ProtocolMessage>?> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TaskCompletionSource<bool> wake;
            lock (_lock)
            {
                if (_pingWaiting)
                {
                    _pingWaiting = false;
                    return Ping;
                }

                if (_pongWaiting)
                {
                    _pongWaiting = false;
                    return Pong;
                }

                if (_units.Count > 0)
                {
                    var unit = _units.Dequeue();
                    _waitingBytes -= unit.Bytes;
                    return unit.Messages;
                }

                if (_state == State.Closing)
                {
                    _state = State.Ended;
                    return null;
                }

                wake = _writerWake ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            using (cancellationToken.Register(s => ((TaskCompletionSource<bool>)s!).TrySetCanceled(), wake))
            {
                await wake.Task.ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// For a polling request: everything waiting, heartbeat frames first, or when nothing waits the next unit that
    /// is added. <paramref name="closeNow"/> is true when a close was asked for and this took the last unit.
    /// </summary>
    public Task<ProtocolMessage[]> DrainAsync(CancellationToken cancellationToken, out bool closeNow)
    {
        closeNow = false;
        TaskCompletionSource<ProtocolMessage[]> poll;
        lock (_lock)
        {
            if (!_hasWriter && (_pingWaiting || _pongWaiting || _units.Count > 0))
            {
                var messages = TakeAllLocked();
                if (_state == State.Closing)
                {
                    _state = State.Ended;
                    closeNow = true;
                }

                return Task.FromResult(messages);
            }

            if (_state == State.Ended) return Task.FromResult(Array.Empty<ProtocolMessage>());

            // One request waits at a time; one that is still parked is answered with nothing.
            _poll?.TrySetResult(Array.Empty<ProtocolMessage>());
            poll = _poll = new TaskCompletionSource<ProtocolMessage[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        cancellationToken.Register(() =>
        {
            lock (_lock)
            {
                if (poll.TrySetCanceled() && _poll == poll) _poll = null;
            }
        });
        return poll.Task;
    }

    /// <summary>Heartbeat frames and units waiting, and the waiting size. For tests.</summary>
    public (int Heartbeats, int Units, long WaitingBytes) Snapshot()
    {
        lock (_lock)
        {
            return ((_pingWaiting ? 1 : 0) + (_pongWaiting ? 1 : 0), _units.Count, _waitingBytes);
        }
    }

    private static IReadOnlyList<ProtocolMessage> Frame(string text) =>
        new[] { new ProtocolMessage { Type = ProtocolMessageType.Text, Text = text } };

    private static long SizeOf(IReadOnlyList<ProtocolMessage> messages)
    {
        long bytes = 0;
        foreach (var message in messages)
        {
            bytes += message.Type == ProtocolMessageType.Text
                ? message.Text?.Length ?? 0
                : message.Bytes?.Length ?? 0;
        }

        return bytes;
    }

    private ProtocolMessage[] TakeAllLocked()
    {
        var messages = new List<ProtocolMessage>();
        if (_pingWaiting) messages.AddRange(Ping);
        if (_pongWaiting) messages.AddRange(Pong);
        _pingWaiting = _pongWaiting = false;
        while (_units.Count > 0) messages.AddRange(_units.Dequeue().Messages);
        _waitingBytes = 0;
        return messages.ToArray();
    }

    private void EndLocked()
    {
        _state = State.Ended;
        _pingWaiting = _pongWaiting = false;
        _units.Clear();
        _waitingBytes = 0;
        _writerWake?.TrySetResult(true);
        _writerWake = null;
        _poll?.TrySetResult(Array.Empty<ProtocolMessage>());
        _poll = null;
    }

    private readonly struct Unit
    {
        public Unit(IReadOnlyList<ProtocolMessage> messages, long bytes)
        {
            Messages = messages;
            Bytes = bytes;
        }

        public IReadOnlyList<ProtocolMessage> Messages { get; }

        public long Bytes { get; }
    }
}

/// <summary>What <see cref="SendQueue.Add"/> did with a unit.</summary>
internal enum AddResult
{
    /// <summary>Queued, or handed to a waiting polling request.</summary>
    Accepted,

    /// <summary>Not queued: the session is closing or closed.</summary>
    Dropped,

    /// <summary>Refused: it would pass the bound. The queue has ended.</summary>
    Overflow,
}
