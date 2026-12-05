using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace IntegrationTests.Extensions.SocketIO.Server;

/// <summary>Records every log entry the server writes, with its level and formatted message.</summary>
internal sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly List<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get { lock (_entries) { return _entries.ToArray(); } }
    }

    public ILogger CreateLogger(string categoryName) => new ListLogger(this);

    public void Dispose()
    {
    }

    private sealed class ListLogger : ILogger
    {
        private readonly ListLoggerProvider _provider;

        public ListLogger(ListLoggerProvider provider) => _provider = provider;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_provider._entries) { _provider._entries.Add((logLevel, formatter(state, exception))); }
        }
    }
}
