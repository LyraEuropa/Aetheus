// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;

namespace Aetheus.Agent.Core.Services;

internal sealed class BufferedLogForwarder(
    int taskId,
    IServerApiClient apiClient,
    TimeProvider timeProvider,
    ILogger logger,
    CancellationToken taskCancellation) : IAsyncDisposable
{
    // O-15: a step that prints fast used to send one request per 20 lines, enough to exhaust the agent's
    // request budget on the backend (HTTP 429 on log batches, heartbeats and status reads, production
    // 2026-11-27 and 2026-11-28). The periodic flush keeps the output live; the size trigger only fires
    // when a batch is full, so a request carries up to the backend's limit.
    internal const int BatchSize = AppendLogRequest.MaxBatchSize;
    internal const int MaxBufferedLines = 2000;
    internal static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    // O-18: room kept for the truncation marker, sized for the widest count it can carry.
    private static readonly int TruncationMarkerRoom = TruncationMarker(int.MaxValue).Length;

    private readonly List<AppendLogRequest> _buffer = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _timerCts = new();
    private Task? _timerLoop;
    private int _droppedLines;
    private DateTimeOffset _retryNotBefore = DateTimeOffset.MinValue;

    public async Task OnOutputAsync(string message, TaskLogLevel level)
    {
        var log = new AppendLogRequest { TaskId = taskId, Level = level, Message = FitToBackendLimit(message) };
        LogBatch? batch = null;
        lock (_lock)
        {
            // Lazily start the periodic flush on first output: a step slower than the
            // batch threshold would otherwise show nothing live until it finishes.
            _timerLoop ??= TimerLoopAsync();
            _buffer.Add(log);
            // After a refused or failed send, a full buffer waits for the periodic flush: retrying on every new
            // line would turn a backend refusal (429, outage) into one request per line printed.
            if (_buffer.Count >= BatchSize && timeProvider.GetUtcNow() >= _retryNotBefore)
                batch = TakeBufferLocked();
        }
        if (batch is not null)
            await TrySendAsync(batch, taskCancellation).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken flushCt)
    {
        // Stop the periodic timer first: after this returns, the terminal flush is the sole writer.
        await StopTimerAsync().ConfigureAwait(false);
        while (true)
        {
            LogBatch? remaining;
            lock (_lock)
            {
                remaining = _buffer.Count > 0 || _droppedLines > 0 ? TakeBufferLocked() : null;
            }
            if (remaining is null)
                return;
            try
            {
                await SendLogBatchAsync(apiClient, remaining.Lines, flushCt, SendTimeout)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException refusal) when (IsRefusedForGood(refusal))
            {
                // O-18: the refused lines are counted and the next round says so. A refusal of that notice alone
                // ends the flush: it would be refused again, forever.
                if (remaining.CarriesOnlyTheNotice)
                    return;
                lock (_lock)
                {
                    _droppedLines += remaining.LostLineCount;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (HttpRequestException closed) when (closed.StatusCode == HttpStatusCode.Conflict)
        {
            // 409: the backend no longer holds the task for this agent's session (it ended, timed out or was
            // handed back), so it accepts no more of its log. That is how a task the server stopped ends, not a
            // failure of the agent: said at Information, never as a runtime warning.
            logger.LogInformation(
                "The backend closed the log of task {TaskId} (HTTP 409, the task is no longer held by this agent); its last buffered lines are not stored",
                taskId);
        }
        catch (Exception ex)
        {
            // PollingService publishes terminal diagnostics independently. Disposal must never
            // replace the original executor exception with a best-effort log failure, so it is logged.
            logger.LogWarning(ex, "The final log flush of task {TaskId} failed; its last buffered lines are lost", taskId);
        }
        _timerCts.Dispose();
    }

    /// <summary>O-18: a line longer than the backend accepts made it refuse the whole batch (HTTP 400), which the
    /// agent then sent again every 1.5 s for the rest of the run (5792 refusals on 2026-12-04). The line is cut to
    /// the limit, and its end says how many characters were cut.</summary>
    internal static string FitToBackendLimit(string message)
    {
        if (message.Length <= AppendLogRequest.MaxMessageLength)
            return message;
        var kept = AppendLogRequest.MaxMessageLength - TruncationMarkerRoom;
        // Never cut a surrogate pair in two: half a character is not text the backend can store.
        if (char.IsHighSurrogate(message[kept - 1]))
            kept--;
        return string.Concat(message.AsSpan(0, kept), TruncationMarker(message.Length - kept));
    }

    private static string TruncationMarker(int removed) =>
        string.Create(CultureInfo.InvariantCulture, $"... [truncated {removed} chars]");

    /// <summary>O-18: a refusal that the same batch would meet again however often it is sent (the backend's
    /// validation, a payload too large). A conflict (409, the task lease), a rate limit (429), a timeout (408), a
    /// server error or a network failure may pass on a later attempt and keep the retry.</summary>
    internal static bool IsRefusedForGood(Exception exception) =>
        exception is HttpRequestException
        {
            StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity
        };

    private async Task StopTimerAsync()
    {
        if (!_timerCts.IsCancellationRequested)
            await _timerCts.CancelAsync().ConfigureAwait(false);
        // The loop ends normally once the token is cancelled (TimerLoopAsync), so a fault it carries is real.
        if (_timerLoop is not null)
            await _timerLoop.ConfigureAwait(false);
    }

    private async Task TimerLoopAsync()
    {
        while (!_timerCts.IsCancellationRequested)
        {
            // The delay can only end early by cancellation, read just below: no exception for the normal stop.
            await Task.Delay(FlushInterval, timeProvider, _timerCts.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (_timerCts.IsCancellationRequested)
                break;
            LogBatch? pending;
            lock (_lock)
            {
                pending = _buffer.Count > 0 ? TakeBufferLocked() : null;
            }
            if (pending is not null)
                await TrySendAsync(pending, taskCancellation).ConfigureAwait(false);
        }
    }

    // Log forwarding is best-effort: a backend blip must never fail a real build.
    // Failed batches are re-queued with a bounded outage buffer; a batch refused for good is counted as lost (O-18).
    private async Task TrySendAsync(LogBatch batch, CancellationToken token)
    {
        try
        {
            await SendLogBatchAsync(apiClient, batch.Lines, token, SendTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception refusal) when (IsRefusedForGood(refusal))
        {
            lock (_lock)
            {
                _droppedLines += batch.LostLineCount;
            }
        }
        catch (Exception)
        {
            lock (_lock)
            {
                _retryNotBefore = timeProvider.GetUtcNow() + FlushInterval;
                _buffer.InsertRange(0, batch.Lines);
                var overflow = _buffer.Count - MaxBufferedLines;
                if (overflow > 0)
                {
                    _buffer.RemoveRange(0, overflow);
                    _droppedLines += overflow;
                }
            }
        }
    }

    // At most one backend batch: lines re-queued after an outage (up to MaxBufferedLines) leave in several
    // batches instead of one the backend would refuse as too long, forever.
    private LogBatch TakeBufferLocked()
    {
        var room = _droppedLines > 0 ? BatchSize - 1 : BatchSize;
        var count = Math.Min(room, _buffer.Count);
        List<AppendLogRequest> lines = _buffer.GetRange(0, count);
        _buffer.RemoveRange(0, count);
        var announced = _droppedLines;
        if (announced <= 0)
            return new LogBatch(lines, 0);
        lines.Insert(0, new AppendLogRequest
        {
            TaskId = taskId,
            Level = TaskLogLevel.Warning,
            Message = $"[agent] {announced} log line(s) dropped: the backend was unreachable or refused them"
        });
        _droppedLines = 0;
        return new LogBatch(lines, announced);
    }

    internal static async Task SendLogBatchAsync(
        IServerApiClient apiClient,
        List<AppendLogRequest> batch,
        CancellationToken token,
        TimeSpan sendTimeout)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(sendTimeout);
        // Every path to the backend fits its lines, the terminal diagnostic of PollingService included.
        List<AppendLogRequest> fitted = batch.ConvertAll(line =>
            line.Message.Length <= AppendLogRequest.MaxMessageLength ? line : line with { Message = FitToBackendLimit(line.Message) });
        await apiClient.AppendLogBatchAsync(fitted, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>The lines of one request; when <see cref="AnnouncedDrops"/> is positive, the first line is the notice
    /// that announces that many lost lines.</summary>
    private sealed record LogBatch(List<AppendLogRequest> Lines, int AnnouncedDrops)
    {
        public bool CarriesOnlyTheNotice => AnnouncedDrops > 0 && Lines.Count == 1;

        /// <summary>The lines lost when this batch is refused for good: its own, and those its notice announced.</summary>
        public int LostLineCount => AnnouncedDrops > 0 ? Lines.Count - 1 + AnnouncedDrops : Lines.Count;
    }
}
