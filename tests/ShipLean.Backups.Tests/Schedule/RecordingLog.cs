using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Tests.Schedule;

// Every line the services of a test log, with whether an exception object came with it.
public sealed class RecordingLog
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _lines = new();

    public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Lines => [.. _lines];

    public ILogger<T> For<T>() => new Logger<T>(this);

    private sealed class Logger<T>(RecordingLog log) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => log._lines.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
