using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Keeps what a host logs, to show when a test fails and to look for secrets in.
public sealed class AppLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _lines = new();

    public string Text => string.Join(Environment.NewLine, _lines);

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            _lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }

    // The package and the host keep no state here that needs closing.
    public void Dispose() => GC.SuppressFinalize(this);
}
