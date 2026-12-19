// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Tests.TestDoubles;

/// <summary>One line a <see cref="RecordingLogger"/> received.</summary>
internal sealed record RecordedLog(LogLevel Level, string Message, Exception? Exception);

/// <summary>
/// Keeps every line written to it, at every level, so a test can assert that a handled failure left
/// its Debug line (STD-NOSUPPRESS, O-39) and that an unexpected one left a Warning. Thread-safe: the
/// background loops under test log from the thread pool.
/// </summary>
internal sealed class RecordingLogger : ILogger, ILoggerProvider
{
    private readonly List<RecordedLog> _entries = [];
    private readonly StateSignal _logged = new();

    public IReadOnlyList<RecordedLog> Entries
    {
        get { lock (_entries) return [.. _entries]; }
    }

    /// <summary>A real logger factory whose every category writes here, Trace included.</summary>
    public ILoggerFactory AsFactory() =>
        new LoggerFactory([this], new LoggerFilterOptions { MinLevel = LogLevel.Trace });

    /// <summary>Completes once a line satisfying <paramref name="match"/> was written.</summary>
    public Task WhenLoggedAsync(Func<RecordedLog, bool> match, string what) =>
        _logged.WhenAsync(() => Entries.Any(match), what);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add(new RecordedLog(logLevel, formatter(state, exception), exception));
        _logged.Pulse();
    }

    ILogger ILoggerProvider.CreateLogger(string categoryName) => this;

    void IDisposable.Dispose()
    {
        // The recorder owns no resource; the factory disposing its providers has nothing to release.
    }
}
