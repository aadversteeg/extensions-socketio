using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ave.Extensions.SocketIO.Client.Infrastructure;
using Ave.Extensions.SocketIO.Client.Observers;
using Ave.Extensions.SocketIO.Client.Session;
using Ave.Extensions.SocketIO.Messages;

namespace Ave.Extensions.SocketIO.Client;

/// <summary>
/// Socket.IO client implementation.
/// </summary>
public class SocketIOClient : ISocketIOClient, IInternalSocketIOClient
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SocketIOClient> _logger;
    private readonly IRandom _random;
    private readonly IDelay _delay;
    private readonly IEventRunner _eventRunner;
    private readonly object _disconnectLock = new object();
    private readonly object _ackHandlerLock = new object();

    private ISession? _session;
    private IServiceScope? _scope;

    private int _packetId;
    private string? _namespace;
    private Uri _serverUri = null!;

    private readonly Dictionary<int, Func<IDataMessage, Task>> _ackHandlers = new Dictionary<int, Func<IDataMessage, Task>>();
    private readonly Dictionary<string, Func<IEventContext, Task>> _eventHandlers = new Dictionary<string, Func<IEventContext, Task>>();
    private readonly HashSet<string> _onceEvents = new HashSet<string>();
    private readonly List<Func<string, IEventContext, Task>> _onAnyHandlers = new List<Func<string, IEventContext, Task>>();

    private TaskCompletionSource<bool>? _sessionCompletionSource;
    private TaskCompletionSource<Exception?>? _connCompletionSource;

    /// <summary>
    /// Initializes a new instance of the <see cref="SocketIOClient"/> class.
    /// </summary>
    public SocketIOClient(Uri uri, SocketIOClientOptions options, Action<IServiceCollection>? configure = null)
    {
        ServerUri = uri;
        Options = options;
        var services = new ServiceCollection();
        _serviceProvider = ServiceCollectionExtensions.BuildServiceProvider(services, configure);
        _logger = _serviceProvider.GetRequiredService<ILogger<SocketIOClient>>();
        _random = _serviceProvider.GetRequiredService<IRandom>();
        _delay = _serviceProvider.GetRequiredService<IDelay>();
        _eventRunner = _serviceProvider.GetRequiredService<IEventRunner>();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SocketIOClient"/> class.
    /// </summary>
    public SocketIOClient(Uri uri, Action<IServiceCollection> configure) : this(uri, new SocketIOClientOptions(), configure)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SocketIOClient"/> class.
    /// </summary>
    public SocketIOClient(Uri uri) : this(uri, new SocketIOClientOptions())
    {
    }

    int IInternalSocketIOClient.PacketId
    {
        get { lock (_ackHandlerLock) { return _packetId; } }
    }

    /// <inheritdoc />
    public bool Connected { get; private set; }

    /// <inheritdoc />
    public string? Id { get; private set; }

    private Uri ServerUri
    {
        get => _serverUri;
        set
        {
            if (_serverUri == value) return;
            _serverUri = value;
            if (value.AbsolutePath != "/")
            {
                _namespace = value.AbsolutePath.TrimEnd('/');
            }
        }
    }

    int IInternalSocketIOClient.AckHandlerCount
    {
        get { lock (_ackHandlerLock) { return _ackHandlers.Count; } }
    }

    /// <inheritdoc />
    public SocketIOClientOptions Options { get; }

    /// <summary>
    /// Occurs when a reconnection attempt fails.
    /// </summary>
    public event EventHandler<Exception>? OnReconnectError;

    /// <summary>
    /// Occurs when a ping is sent.
    /// </summary>
    public event EventHandler? OnPing;

    /// <summary>
    /// Occurs when a pong is received.
    /// </summary>
    public event EventHandler<TimeSpan>? OnPong;

    /// <summary>
    /// Occurs when the client is connected.
    /// </summary>
    public event EventHandler? OnConnected;

    /// <summary>
    /// Occurs when the client is disconnected.
    /// </summary>
    public event EventHandler<string>? OnDisconnected;

    /// <summary>
    /// Occurs when an error message is received.
    /// </summary>
    public event EventHandler<string>? OnError;

    /// <summary>
    /// Occurs when a reconnection attempt is made.
    /// </summary>
    public event EventHandler<int>? OnReconnectAttempt;

    /// <inheritdoc />
    public async Task ConnectAsync()
    {
        await ConnectAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (Connected)
        {
            return;
        }

        _connCompletionSource = new TaskCompletionSource<Exception?>();
        _sessionCompletionSource = new TaskCompletionSource<bool>();
        var timeout = (int)(Options.ConnectionTimeout.TotalMilliseconds * 1.02);
        if (Options.Reconnection)
        {
            timeout *= Options.ReconnectionAttempts;
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        timeoutCts.Token.Register(() => _connCompletionSource.SetResult(new TimeoutException()));

        cancellationToken.Register(() => _connCompletionSource.SetResult(new TaskCanceledException()));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var ctsToken = cts.Token;

        _ = ConnectCoreAsync(ctsToken).ConfigureAwait(false);
        _logger.LogDebug("Waiting for socket.io connection result...");
        var task = Task.Run(async () => await _connCompletionSource.Task.ConfigureAwait(false), ctsToken);
        var ex = await task.ConfigureAwait(false);
        _logger.LogDebug("Got socket.io connection result");
        if (ex != null)
        {
            _logger.LogDebug(ex.ToString());
            throw ex;
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        var attempts = Options.Reconnection ? Options.ReconnectionAttempts : 1;
        for (int i = 0; i < attempts; i++)
        {
            ReconnectAttempt(i, attempts);
            var session = NewSessionWithCancellationToken(cancellationToken);

            using var cts = new CancellationTokenSource(Options.ConnectionTimeout);
            var timeoutCancellationToken = cts.Token;
            try
            {
                await TryConnectAsync(session, timeoutCancellationToken).ConfigureAwait(false);
                break;
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, e.Message);
                var ex = new ConnectionException($"Cannot connect to server '{ServerUri}'", e);
                _eventRunner.RunInBackground(OnReconnectError, this, ex);
                if (i == attempts - 1)
                {
                    _connCompletionSource!.SetResult(ex);
                    throw ex;
                }

                var delay = _random.Next(Options.ReconnectionDelayMax);
                await _delay.DelayAsync(delay, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private void ReconnectAttempt(int i, int attempts)
    {
        var times = i + 1;
        _logger.LogDebug("ConnectCoreAsync attempt {Progress} / {Total}", times, attempts);
        _eventRunner.RunInBackground(OnReconnectAttempt, this, times);
    }

    private async Task TryConnectAsync(ISession session, CancellationToken cancellationToken)
    {
        session.Subscribe(this);
        // Capture the TCS before ConnectAsync, because during auto-upgrade the
        // fire-and-forget response handler may replace _sessionCompletionSource
        // with a new instance before this method resumes.
        var sessionTcs = _sessionCompletionSource!;
        _logger.LogDebug("Session connecting...");
        await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
        _session = session;
        sessionTcs.TrySetResult(true);
        _logger.LogDebug("Session connected");
    }

    private ISession NewSessionWithCancellationToken(CancellationToken cancellationToken)
    {
        ISession session;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session = NewSession();
        }
        catch (Exception ex)
        {
            _connCompletionSource!.SetResult(ex);
            throw;
        }

        return session;
    }

    private ISession NewSession()
    {
        _scope?.Dispose();
        _scope = _serviceProvider.CreateScope();
        _logger.LogDebug("Creating session...");
        var session = _scope.ServiceProvider.GetRequiredKeyedService<ISession>(Options.Transport);
        session.Options = new SessionOptions
        {
            ServerUri = ServerUri,
            Path = Options.Path,
            Query = Options.Query,
            Timeout = Options.ConnectionTimeout,
            EngineIO = Options.EIO,
            ExtraHeaders = Options.ExtraHeaders,
            Namespace = _namespace,
            Auth = Options.Auth,
            AutoUpgrade = Options.AutoUpgrade,
        };
        _logger.LogDebug("Session created: {Type}", session.GetType().Name);
        return session;
    }

    private void ThrowIfNotConnected()
    {
        if (Connected)
        {
            return;
        }

        throw new InvalidOperationException("SocketIO is not connected.");
    }

    private static void ThrowIfDataIsNull(object data)
    {
        if (data is null)
        {
            throw new ArgumentNullException(nameof(data));
        }
    }

    private void CheckStatusAndData(object data)
    {
        ThrowIfNotConnected();
        ThrowIfDataIsNull(data);
    }

    private static object[] MergeEventData(string eventName, IEnumerable<object> data)
    {
        return new[] { eventName }.Concat(data).ToArray();
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, IEnumerable<object> data, CancellationToken cancellationToken)
    {
        CheckStatusAndData(data);
        var sessionData = MergeEventData(eventName, data);
        await _session!.SendAsync(sessionData, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, IEnumerable<object> data)
    {
        await EmitAsync(eventName, data, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, CancellationToken cancellationToken)
    {
        await EmitAsync(eventName, Enumerable.Empty<object>(), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName)
    {
        await EmitAsync(eventName, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(
        string eventName,
        IEnumerable<object> data,
        Func<IDataMessage, Task> ack,
        CancellationToken cancellationToken)
    {
        CheckStatusAndData(data);

        // Taken once under the lock: the id the callback is registered under is the id that is sent. Reading
        // the field again after the lock picks up a concurrent emit's id.
        int packetId;
        lock (_ackHandlerLock)
        {
            packetId = ++_packetId;
            _ackHandlers.Add(packetId, ack);
        }
        var sessionData = MergeEventData(eventName, data);
        await _session!.SendAsync(sessionData, packetId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, IEnumerable<object> data, Func<IDataMessage, Task> ack)
    {
        await EmitAsync(eventName, data, ack, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, Func<IDataMessage, Task> ack, CancellationToken cancellationToken)
    {
        await EmitAsync(eventName, Enumerable.Empty<object>(), ack, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmitAsync(string eventName, Func<IDataMessage, Task> ack)
    {
        await EmitAsync(eventName, ack, CancellationToken.None).ConfigureAwait(false);
    }

    async Task IInternalSocketIOClient.SendAckDataAsync(int packetId, IEnumerable<object> data)
    {
        await SendAckDataAsync(packetId, data, CancellationToken.None).ConfigureAwait(false);
    }

    async Task IInternalSocketIOClient.SendAckDataAsync(int packetId, IEnumerable<object> data,
        CancellationToken cancellationToken)
    {
        await SendAckDataAsync(packetId, data, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendAckDataAsync(int packetId, IEnumerable<object> data, CancellationToken cancellationToken)
    {
        CheckStatusAndData(data);
        await _session!.SendAckDataAsync(data.ToArray(), packetId, cancellationToken).ConfigureAwait(false);
    }

    async Task IMyObserver<IMessage>.OnNextAsync(IMessage message)
    {
        await OnNextAsync(message).ConfigureAwait(false);
    }

    private async Task OnNextAsync(IMessage message)
    {
        switch (message.Type)
        {
            case MessageType.Opened:
                await HandleOpenedMessage(message).ConfigureAwait(false);
                break;
            case MessageType.Ping:
                OnPing?.Invoke(this, EventArgs.Empty);
                break;
            case MessageType.Pong:
                HandlePongMessage(message);
                break;
            case MessageType.Connected:
                await HandleConnectedMessage(message).ConfigureAwait(false);
                break;
            case MessageType.Disconnected:
                InvokeOnDisconnected(DisconnectReason.IOServerDisconnect);
                break;
            case MessageType.Event:
            case MessageType.Binary:
                await HandleEventMessage(message).ConfigureAwait(false);
                break;
            case MessageType.Ack:
            case MessageType.BinaryAck:
                await HandleAckMessage(message).ConfigureAwait(false);
                break;
            case MessageType.Error:
                HandleErrorMessage(message);
                break;
        }
    }

    private async Task HandleOpenedMessage(IMessage message)
    {
        if (!Options.AutoUpgrade)
        {
            return;
        }

        var openedMessage = (OpenedMessage)message;
        if (!openedMessage.Upgrades.Contains("websocket"))
        {
            return;
        }

        Options.Transport = TransportProtocol.WebSocket;
        await UpgradeTransportAsync(openedMessage).ConfigureAwait(false);
    }

    private async Task UpgradeTransportAsync(OpenedMessage message)
    {
        _logger.LogDebug("Transport upgrading...");
        using var timeoutCts = new CancellationTokenSource(Options.ConnectionTimeout);
        timeoutCts.Token.Register(() => _connCompletionSource!.TrySetResult(new TimeoutException()));
        var cancellationToken = timeoutCts.Token;
        var session = NewSessionWithCancellationToken(cancellationToken);
        session.Options.Sid = message.Sid;
        session.SetOpenedMessage(message);
        _sessionCompletionSource = new TaskCompletionSource<bool>();
        await TryConnectAsync(session, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Transport upgraded");
    }

    private async Task HandleEventMessage(IMessage message)
    {
        var eventMessage = (IEventMessage)message;
        var ctx = new EventContext(eventMessage, this);

        await InvokeOnAnyHandlersAsync(eventMessage, ctx).ConfigureAwait(false);
        await InvokeEventHandlersAsync(eventMessage, ctx).ConfigureAwait(false);
    }

    private async Task InvokeEventHandlersAsync(IEventMessage eventMessage, IEventContext ctx)
    {
        if (_eventHandlers.TryGetValue(eventMessage.Event, out var eventHandler))
        {
            var isOnce = _onceEvents.Contains(eventMessage.Event);
            if (isOnce)
            {
                _eventHandlers.Remove(eventMessage.Event);
            }

            try
            {
                await eventHandler(ctx).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "An error occured in the event handler, event name: '{Event}'", eventMessage.Event);
            }
        }
    }

    private async Task InvokeOnAnyHandlersAsync(IEventMessage eventMessage, IEventContext ctx)
    {
        foreach (var handler in _onAnyHandlers)
        {
            try
            {
                await handler(eventMessage.Event, ctx).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "An error occured in one of the OnAny handlers");
            }
        }
    }

    private async Task HandleAckMessage(IMessage message)
    {
        var ackMessage = (IDataMessage)message;
        Func<IDataMessage, Task>? handler;
        lock (_ackHandlerLock)
        {
            if (_ackHandlers.TryGetValue(ackMessage.Id, out handler))
            {
                _ackHandlers.Remove(ackMessage.Id);
            }
        }

        if (handler != null)
        {
            await handler(ackMessage).ConfigureAwait(false);
        }
    }

    private async Task HandleConnectedMessage(IMessage message)
    {
        await _sessionCompletionSource!.Task.ConfigureAwait(false);
        var connectedMessage = (ConnectedMessage)message;
        Id = connectedMessage.Sid;
        Connected = true;
        _eventRunner.RunInBackground(OnConnected, this, EventArgs.Empty);
        _connCompletionSource!.TrySetResult(null);
        _session!.OnDisconnected = () => InvokeOnDisconnected(DisconnectReason.TransportError);
    }

    private void InvokeOnDisconnected(string reason)
    {
        if (!Connected)
        {
            return;
        }
        lock (_disconnectLock)
        {
            if (!Connected)
            {
                return;
            }

            Connected = false;
        }
        Id = null;

        // Under the lock: an acked emit or an ack arriving at the same time writes the same dictionary.
        lock (_ackHandlerLock)
        {
            _packetId = 0;
            _ackHandlers.Clear();
        }
        _eventRunner.RunInBackground(OnDisconnected, this, reason);
        _session?.Unsubscribe(this);
        var isNormalDisconnected =
            DisconnectReason.IOClientDisconnect.Equals(reason, StringComparison.OrdinalIgnoreCase)
            || DisconnectReason.IOServerDisconnect.Equals(reason, StringComparison.OrdinalIgnoreCase);
        if (Options.Reconnection && !isNormalDisconnected)
        {
            _ = ConnectAsync();
        }
    }

    private void HandlePongMessage(IMessage message)
    {
        var pong = (PongMessage)message;
        OnPong?.Invoke(this, pong.Duration);
    }

    private void HandleErrorMessage(IMessage message)
    {
        var err = (ErrorMessage)message;
        _connCompletionSource!.SetResult(new ConnectionException(err.Error));
        OnError?.Invoke(this, err.Error);
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        await TrySendDisconnectMessageAsync(cancellationToken).ConfigureAwait(false);
        InvokeOnDisconnected(DisconnectReason.IOClientDisconnect);
    }

    private async Task TrySendDisconnectMessageAsync(CancellationToken cancellationToken)
    {
        if (_session is not null)
        {
            try
            {
                await _session.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e.ToString());
            }
        }
    }

    /// <inheritdoc />
    public void On(string eventName, Func<IEventContext, Task> handler)
    {
        ThrowIfInvalidEventNameHandler(eventName, handler);
        _eventHandlers[eventName] = handler;
        _onceEvents.Remove(eventName);
    }

    private static void ThrowIfInvalidEventNameHandler(string eventName, Func<IEventContext, Task> handler)
    {
        if (string.IsNullOrEmpty(eventName))
        {
            throw new ArgumentException("Invalid event name", nameof(eventName));
        }

        if ((object)handler == null)
        {
            throw new ArgumentNullException(nameof(handler));
        }
    }

    /// <inheritdoc />
    public void OnAny(Func<string, IEventContext, Task> handler)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        _onAnyHandlers.Add(handler);
    }

    /// <inheritdoc />
    public IEnumerable<Func<string, IEventContext, Task>> ListenersAny => _onAnyHandlers;

    /// <inheritdoc />
    public void OffAny(Func<string, IEventContext, Task> handler)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        _onAnyHandlers.Remove(handler);
    }

    /// <inheritdoc />
    public void PrependAny(Func<string, IEventContext, Task> handler)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        _onAnyHandlers.Insert(0, handler);
    }

    /// <inheritdoc />
    public void Once(string eventName, Func<IEventContext, Task> handler)
    {
        On(eventName, handler);
        _onceEvents.Add(eventName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _scope?.Dispose();
    }
}
