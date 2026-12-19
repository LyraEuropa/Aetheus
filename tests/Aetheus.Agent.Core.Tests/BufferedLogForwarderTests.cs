// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>O-15: a step that prints fast must not exhaust the agent's request budget on the backend (HTTP 429 on
/// log batches, heartbeats and status reads in production, 2026-11-27 and 2026-11-28). Lines leave in full batches
/// of the backend's limit, never one longer, and a refused send is not retried on every new line.</summary>
public sealed class BufferedLogForwarderTests
{
    private readonly IServerApiClient _api = Substitute.For<IServerApiClient>();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 21, 0, 0, TimeSpan.Zero));
    private readonly List<int> _sentBatchSizes = [];

    public BufferedLogForwarderTests() =>
        _api.AppendLogBatchAsync(Arg.Do<List<AppendLogRequest>>(batch => _sentBatchSizes.Add(batch.Count)), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

    private readonly RecordingLogger<BufferedLogForwarder> _logger = new();

    private BufferedLogForwarder Forwarder() => new(42, _api, _time, _logger, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Dispose_WhenTheFinalFlushFails_DoesNotThrow_AndLogsTheLostLines()
    {
        // Disposal must not replace the executor's own outcome, but the failed final flush is said, not swallowed.
        var forwarder = Forwarder();
        await forwarder.OnOutputAsync("last line", TaskLogLevel.Info);
        var outage = new HttpRequestException("backend down", null, System.Net.HttpStatusCode.InternalServerError);
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(outage));

        await forwarder.DisposeAsync();

        var warning = Assert.Single(_logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Same(outage, warning.Exception);
        Assert.Contains("42", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_WhenTheBackendClosedTheTaskLog_LogsInformation_NotAWarning()
    {
        // 409: the backend no longer holds the task for this agent (it ended, timed out or was handed back). The
        // refused final flush is the normal end of such a task, not a runtime warning.
        var forwarder = Forwarder();
        await forwarder.OnOutputAsync("last line", TaskLogLevel.Info);
        var closed = new HttpRequestException("task lease gone", null, System.Net.HttpStatusCode.Conflict);
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(closed));

        await forwarder.DisposeAsync();

        Assert.DoesNotContain(_logger.Entries, entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        var information = Assert.Single(_logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Information);
        Assert.Contains("42", information.Message, StringComparison.Ordinal);
        Assert.Contains("409", information.Message, StringComparison.Ordinal);
    }

    private static async Task PrintAsync(BufferedLogForwarder forwarder, int lines)
    {
        for (var line = 0; line < lines; line++)
            await forwarder.OnOutputAsync($"line {line}", TaskLogLevel.Warning);
    }

    [Fact]
    public async Task AFastStep_SendsOneRequestPerFullBatchOfTheBackendLimit()
    {
        await using var forwarder = Forwarder();

        await PrintAsync(forwarder, 2 * AppendLogRequest.MaxBatchSize);

        // The previous 20-line trigger sent 50 requests for these 1000 lines.
        Assert.Equal([AppendLogRequest.MaxBatchSize, AppendLogRequest.MaxBatchSize], _sentBatchSizes);
    }

    [Fact]
    public async Task AnIncompleteBatch_WaitsForThePeriodicFlushOrTheEnd()
    {
        var forwarder = Forwarder();
        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize - 1);
        Assert.Empty(_sentBatchSizes);

        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal([AppendLogRequest.MaxBatchSize - 1], _sentBatchSizes);
        await forwarder.DisposeAsync();
    }

    [Fact]
    public async Task ARefusedSend_IsNotRetriedOnEveryNewLine_AndTheBacklogLeavesInBatchesTheBackendAccepts()
    {
        var refusals = 0;
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                refusals++;
                return Task.FromException(new HttpRequestException("429 Too Many Requests"));
            });
        var forwarder = Forwarder();

        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize + 300);

        // One attempt for the first full batch; the 300 lines printed during the backoff did not retry it.
        Assert.Equal(1, refusals);

        List<int> sizes = [];
        _api.AppendLogBatchAsync(Arg.Do<List<AppendLogRequest>>(batch => sizes.Add(batch.Count)), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AppendLogRequest.MaxBatchSize + 300, sizes.Sum());
        Assert.All(sizes, size => Assert.InRange(size, 1, AppendLogRequest.MaxBatchSize));
        await forwarder.DisposeAsync();
    }

    [Fact]
    public async Task TheBackoff_EndsAfterOneFlushInterval()
    {
        var fail = true;
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail ? Task.FromException(new HttpRequestException("outage")) : Task.CompletedTask);
        var forwarder = Forwarder();
        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize);
        _api.ClearReceivedCalls();
        fail = false;

        await PrintAsync(forwarder, 1);
        Assert.Empty(_api.ReceivedCalls());

        // Time moves without firing the periodic flush's timer callbacks out of order: the next line after the
        // interval sends the full batch at once.
        _time.AdjustTime(_time.GetUtcNow() + BufferedLogForwarder.FlushInterval);
        await PrintAsync(forwarder, 1);

        Assert.Single(_api.ReceivedCalls());
        await forwarder.DisposeAsync();
    }

    [Fact]
    public async Task LinesDroppedDuringALongOutage_AreAnnouncedWithinABatchOfTheLimit()
    {
        var fail = true;
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail ? Task.FromException(new HttpRequestException("outage")) : Task.CompletedTask);
        var forwarder = Forwarder();
        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize);
        for (var round = 0; round < 5; round++)
        {
            _time.AdjustTime(_time.GetUtcNow() + BufferedLogForwarder.FlushInterval);
            await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize);
        }

        fail = false;
        List<List<AppendLogRequest>> sent = [];
        _api.AppendLogBatchAsync(Arg.Do<List<AppendLogRequest>>(sent.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        Assert.All(sent, batch => Assert.InRange(batch.Count, 1, AppendLogRequest.MaxBatchSize));
        var notice = sent[0][0].Message;
        Assert.Contains("log line(s) dropped", notice, StringComparison.Ordinal);
        var dropped = int.Parse(notice.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(dropped > 0);
        // Every printed line was either sent or counted in the notice, which is the only extra entry.
        Assert.Equal(6 * AppendLogRequest.MaxBatchSize, sent.Sum(batch => batch.Count) - 1 + dropped);
        await forwarder.DisposeAsync();
    }

    private static HttpRequestException Refusal(System.Net.HttpStatusCode status) =>
        new($"HTTP {(int)status} - POST /api/logs/batch", null, status);

    private static int DroppedCount(AppendLogRequest notice)
    {
        Assert.Contains("log line(s) dropped", notice.Message, StringComparison.Ordinal);
        return int.Parse(notice.Message.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>O-18: one line over the backend's <c>[StringLength]</c> made it refuse the whole batch (HTTP 400). The
    /// line leaves cut to the limit, and its end says how much was cut.</summary>
    [Fact]
    public async Task O18_ALineLongerThanTheBackendLimit_LeavesCutToTheLimit_WithAVisibleMarker()
    {
        List<AppendLogRequest> sent = [];
        _api.AppendLogBatchAsync(Arg.Do<List<AppendLogRequest>>(sent.AddRange), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var line = new string('x', AppendLogRequest.MaxMessageLength + 10_000);
        var forwarder = Forwarder();

        await forwarder.OnOutputAsync(line, TaskLogLevel.Info);
        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        var message = Assert.Single(sent).Message;
        Assert.InRange(message.Length, AppendLogRequest.MaxMessageLength - 64, AppendLogRequest.MaxMessageLength);
        var kept = message.IndexOf("... [truncated ", StringComparison.Ordinal);
        Assert.True(kept > 0);
        Assert.Equal(line[..kept], message[..kept]);
        Assert.EndsWith($"... [truncated {line.Length - kept} chars]", message, StringComparison.Ordinal);
        await forwarder.DisposeAsync();
    }

    [Fact]
    public async Task O18_ALineWithinTheLimit_LeavesWhole()
    {
        List<AppendLogRequest> sent = [];
        _api.AppendLogBatchAsync(Arg.Do<List<AppendLogRequest>>(sent.AddRange), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var line = new string('y', AppendLogRequest.MaxMessageLength);
        var forwarder = Forwarder();

        await forwarder.OnOutputAsync(line, TaskLogLevel.Info);
        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal(line, Assert.Single(sent).Message);
        await forwarder.DisposeAsync();
    }

    /// <summary>O-18: production 2026-12-04, 5792 refusals "HTTP 400 for POST /api/logs/batch" in one run: a batch the
    /// backend refuses for good was put back and sent again every 1.5 s. It is now sent once, dropped, and the loss
    /// is said in the task log.</summary>
    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest)]
    [InlineData(System.Net.HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(System.Net.HttpStatusCode.UnprocessableEntity)]
    public async Task O18_ABatchRefusedForGood_IsSentOnce_ThenDropped_AndTheLossIsAnnounced(System.Net.HttpStatusCode status)
    {
        List<List<AppendLogRequest>> attempts = [];
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var batch = call.Arg<List<AppendLogRequest>>();
                attempts.Add(batch);
                return batch.Any(log => log.Message == "line 0")
                    ? Task.FromException(Refusal(status))
                    : Task.CompletedTask;
            });
        var forwarder = Forwarder();

        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize);
        _time.AdjustTime(_time.GetUtcNow() + BufferedLogForwarder.FlushInterval);
        await forwarder.OnOutputAsync("after the refusal", TaskLogLevel.Info);
        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        // The refused batch went once; nothing of it was sent again.
        Assert.Single(attempts, batch => batch.Any(log => log.Message == "line 0"));
        var last = attempts[^1];
        Assert.Equal(AppendLogRequest.MaxBatchSize, DroppedCount(last[0]));
        Assert.Equal("after the refusal", last[1].Message);
        await forwarder.DisposeAsync();
    }

    /// <summary>O-18: the end-of-task flush drops a refused batch too, says so, and does not throw the rest away.</summary>
    [Fact]
    public async Task O18_TheFinalFlush_DropsARefusedBatch_AndAnnouncesTheLoss()
    {
        List<List<AppendLogRequest>> delivered = [];
        var refuse = true;
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (refuse)
                {
                    refuse = false;
                    return Task.FromException(Refusal(System.Net.HttpStatusCode.BadRequest));
                }
                delivered.Add(call.Arg<List<AppendLogRequest>>());
                return Task.CompletedTask;
            });
        var forwarder = Forwarder();
        await PrintAsync(forwarder, 10);

        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        var notice = Assert.Single(Assert.Single(delivered));
        Assert.Equal(10, DroppedCount(notice));
        await forwarder.DisposeAsync();
    }

    /// <summary>O-18: a refusal that may pass later (a conflict on the task lease, a rate limit, a timeout, a server
    /// error) keeps today's retry: the lines are sent again, none is counted as lost.</summary>
    [Theory]
    [InlineData(System.Net.HttpStatusCode.RequestTimeout)]
    [InlineData(System.Net.HttpStatusCode.Conflict)]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    public async Task O18_ATransientRefusal_KeepsTheLinesForTheRetry(System.Net.HttpStatusCode status)
    {
        var refuse = true;
        List<AppendLogRequest> delivered = [];
        _api.AppendLogBatchAsync(Arg.Any<List<AppendLogRequest>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (refuse)
                    return Task.FromException(Refusal(status));
                delivered.AddRange(call.Arg<List<AppendLogRequest>>());
                return Task.CompletedTask;
            });
        var forwarder = Forwarder();
        await PrintAsync(forwarder, AppendLogRequest.MaxBatchSize);
        refuse = false;

        await forwarder.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AppendLogRequest.MaxBatchSize, delivered.Count);
        Assert.DoesNotContain(delivered, log => log.Message.Contains("dropped", StringComparison.Ordinal));
        await forwarder.DisposeAsync();
    }
}
