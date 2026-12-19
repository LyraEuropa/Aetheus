// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Middleware;

/// <summary>
/// JSON file logger with a single background-drained channel writer. Log calls
/// only enqueue (non-blocking, drop-on-overflow) so request threads are never
/// blocked on disk I/O - the previous implementation serialized every write
/// through one lock + synchronous <c>File.AppendAllText</c>.
/// </summary>
public sealed class JsonFileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly string _stem;
    private readonly LogLevel _minLevel;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, JsonFileLogger> _loggers = new();
    private readonly Channel<string> _channel;
    private readonly Task _writerTask;
    private readonly LoggerDropCounter _dropCounter = new();
    private long _unwrittenEntries;
    private long _unwrittenSinceLastWarning;
    private string? _lastWriteError;

    public long DroppedEntries => Interlocked.Read(ref _dropCounter.Total);

    /// <summary>Entries lost because the log file could not be written (disk full, permissions, a path taken by a
    /// directory). A sink cannot log its own failure through itself: the count is written as a Warning entry with
    /// the next batch that does reach the file.</summary>
    public long UnwrittenEntries => Interlocked.Read(ref _unwrittenEntries);

    public JsonFileLoggerProvider(
        string directory,
        LogLevel minLevel = LogLevel.Information,
        TimeProvider? timeProvider = null,
        string? instance = null)
        : this(directory, minLevel, timeProvider, 8192, null, instance)
    {
    }

    internal JsonFileLoggerProvider(
        string directory,
        LogLevel minLevel,
        TimeProvider? timeProvider,
        int capacity,
        Task? drainGate,
        string? instance = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _directory = directory;
        _stem = FileStem(instance);
        _minLevel = minLevel;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(_directory);

        // Drop-on-full: a logging storm must never block or OOM the app; losing
        // some lines under extreme pressure beats stalling request threads.
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            // Wait mode makes TryWrite return false when full; Log remains non-blocking and can count
            // every rejected entry instead of silently losing data inside the channel implementation.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _writerTask = Task.Run(async () =>
        {
            if (drainGate is not null)
                await drainGate.ConfigureAwait(false);
            try
            {
                await DrainAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // A defect of the sink itself: it cannot log through itself, so the process error stream (the
                // container log) gets it, and the writer task ends faulted.
                await Console.Error.WriteLineAsync($"JsonFileLoggerProvider: the log writer stopped: {exception}").ConfigureAwait(false);
                throw;
            }
        });
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new JsonFileLogger(name, _minLevel, _channel.Writer, _timeProvider, _dropCounter));

    private async Task DrainAsync()
    {
        var reader = _channel.Reader;
        var sb = new StringBuilder();
        // The reader takes no token: the loop ends when Dispose completes the channel, never by cancellation.
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            sb.Clear();
            var lines = 0;
            while (reader.TryRead(out var line))
            {
                sb.Append(line).Append('\n');
                lines++;
            }

            var dropped = Interlocked.Exchange(ref _dropCounter.SinceLastWarning, 0);
            if (dropped > 0)
                sb.Append(SinkWarning($"File logger saturated: {dropped} entries were dropped (total {DroppedEntries}).")).Append('\n');

            var unwritten = Interlocked.Exchange(ref _unwrittenSinceLastWarning, 0);
            if (unwritten > 0)
                sb.Append(SinkWarning($"File logger could not write {unwritten} entries (total {UnwrittenEntries}); last error: {_lastWriteError}")).Append('\n');

            if (sb.Length == 0) continue;
            CleanupOldLogs(sb);
            var filePath = ResolveLogFilePath();
            try
            {
                await File.AppendAllTextAsync(filePath, sb.ToString()).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A logging sink must never throw into the app: the batch is counted as lost (its own pending
                // warning included) and reported with the next batch that reaches the file.
                _lastWriteError = $"{exception.GetType().Name}: {exception.Message}";
                Interlocked.Add(ref _unwrittenEntries, lines);
                Interlocked.Add(ref _unwrittenSinceLastWarning, unwritten + lines);
            }
        }
    }

    private string SinkWarning(string message) => JsonSerializer.Serialize(new
    {
        Timestamp = _timeProvider.GetUtcNow().UtcDateTime.ToString("O"),
        Level = "Warning",
        SourceContext = nameof(JsonFileLoggerProvider),
        Message = message,
        Exception = (string?)null
    });

    /// <summary>The file name prefix: <c>aetheus</c>, or <c>aetheus-{instance}</c> so two processes sharing one
    /// log volume (the blue and the green back-end) never append to the same file.</summary>
    internal static string FileStem(string? instance)
    {
        var clean = new string((instance ?? string.Empty)
            .Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            .ToArray()).Trim('.', '-', '_');
        return clean.Length == 0 ? "aetheus" : $"aetheus-{clean}";
    }

    private const long MaxFileSizeBytes = 100 * 1024 * 1024; // 100 MB
    private const int RetentionDays = 30;
    private DateTime _lastCleanup = DateTime.MinValue;

    private void CleanupOldLogs(StringBuilder batch)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if ((now - _lastCleanup).TotalHours < 1) return;
        _lastCleanup = now;
        try
        {
            var cutoff = now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(_directory, "aetheus-*.json"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort: an old file left behind costs disk only, and the next hour tries again. Said in the log
            // being written, since the sink cannot log through itself.
            batch.Append(SinkWarning($"Old log cleanup failed: {exception.GetType().Name}: {exception.Message}")).Append('\n');
        }
    }

    private string ResolveLogFilePath()
    {
        var dateStr = _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd");
        var basePath = Path.Combine(_directory, $"{_stem}-{dateStr}.json");
        if (!File.Exists(basePath) || new FileInfo(basePath).Length < MaxFileSizeBytes)
            return basePath;
        for (var i = 1; i < 100; i++)
        {
            var rotated = Path.Combine(_directory, $"{_stem}-{dateStr}.{i}.json");
            if (!File.Exists(rotated) || new FileInfo(rotated).Length < MaxFileSizeBytes)
                return rotated;
        }
        return basePath;
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        // Best-effort flush on shutdown, awaited without throwing: a writer that stopped on a defect already said so
        // on the error stream, and a flush longer than five seconds is abandoned.
        _writerTask.WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        _loggers.Clear();
    }
}

internal sealed class LoggerDropCounter
{
    public long Total;
    public long SinceLastWarning;
}

internal sealed class JsonFileLogger(
    string categoryName,
    LogLevel minLevel,
    ChannelWriter<string> writer,
    TimeProvider timeProvider,
    LoggerDropCounter dropCounter) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        if (IsDeliberateHubRefusalEcho(categoryName, exception)) return;

        var entry = new
        {
            Timestamp = timeProvider.GetUtcNow().UtcDateTime.ToString("O"),
            Level = logLevel switch
            {
                LogLevel.Trace => "Verbose",
                LogLevel.Debug => "Debug",
                LogLevel.Information => "Information",
                LogLevel.Warning => "Warning",
                LogLevel.Error => "Error",
                LogLevel.Critical => "Fatal",
                _ => logLevel.ToString()
            },
            SourceContext = categoryName,
            Message = formatter(state, exception),
            Exception = exception?.ToString(),
            CorrelationId = GetProperty(state, "CorrelationId")
        };

        // Non-blocking enqueue; drops if the bounded channel is saturated.
        if (!writer.TryWrite(JsonSerializer.Serialize(entry, JsonSerializerOptions.Default)))
        {
            Interlocked.Increment(ref dropCounter.Total);
            Interlocked.Increment(ref dropCounter.SinceLastWarning);
        }
    }

    /// <summary>SignalR's dispatcher logs every hub method exception at Error, including our own deliberate
    /// <see cref="HubException"/> refusals, which <c>HubRefusalLogFilter</c> already writes at Information.
    /// Dropped only when BOTH the dispatcher category and the exception type match.</summary>
    internal static bool IsDeliberateHubRefusalEcho(string category, Exception? exception) =>
        exception is HubException && category == "Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher";

    private static string? GetProperty<TState>(TState state, string name)
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> properties)
            return null;
        var value = properties.FirstOrDefault(property =>
            string.Equals(property.Key, name, StringComparison.Ordinal)).Value;
        return value?.ToString();
    }
}
