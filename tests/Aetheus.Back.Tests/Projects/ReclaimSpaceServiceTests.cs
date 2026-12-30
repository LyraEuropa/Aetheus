// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using Aetheus.Back.Components.AppMonitoring;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary> « Récupérer la place » is a queue: every request is accepted, they run one at a time in order, never
/// while a pipeline runs, survive a restart, and the same table is never run twice for one double click. </summary>
public sealed class ReclaimSpaceServiceTests : IDisposable
{
    private readonly QueueRepository _repository = new();
    private readonly SerialLease _lease = new();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly ReclaimSpaceSignal _signal = new();

    public void Dispose()
    {
        _signal.Dispose();
        _lease.Dispose();
        _turn.Dispose();
    }

    private readonly PurgedTablesTurn _turn = new();

    private ReclaimSpaceQueue Queue() => new(_repository, _lease, TimeProvider.System, _audit, NullLogger<ReclaimSpaceQueue>.Instance);

    private ReclaimSpaceService Service() => new(_repository, Queue(), _signal, _audit, TimeProvider.System);

    private ReclaimSpaceRunner Runner() => new(_repository, Queue(), _audit, TimeProvider.System,
        new PurgedTablesGate(Queue(), _lease, _turn), NullLogger<ReclaimSpaceRunner>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task DrainAsync()
    {
        while (await Runner().RunNextAsync(Ct)) { }
    }

    private Task<ReclaimSpaceRequestResultDto> Request(string table) => Service().RequestAsync(table, "admin", Ct);

    [Fact]
    public async Task ATableTheRetentionDoesNotPurge_IsRefused()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => Request("Users"));
        Assert.Empty(_repository.Stored);
    }

    [Fact]
    public async Task D22_TwoTasksStartedTogether_AreBothAccepted_AndRunOneAfterTheOtherInOrder()
    {
        var answers = await Task.WhenAll(Request("AnalysisMetrics"), Request("AppMetricSamples"));
        Assert.All(answers, answer => Assert.False(answer.AlreadyRequested));
        var order = _repository.Stored.Select(task => task.Table).ToList();

        await DrainAsync();

        Assert.Equal(order, _repository.Vacuumed);
        Assert.Equal(1, _repository.MostAtOnce);
        Assert.All(_repository.Stored, task => Assert.Equal(ReclaimSpaceState.Succeeded, task.State));
    }

    [Fact]
    public async Task D22_ATaskAskedWhileAnotherRuns_Waits_ThenRuns()
    {
        var release = new TaskCompletionSource();
        _repository.OnVacuum = table => table == "AnalysisMetrics" ? release.Task : Task.CompletedTask;
        await Request("AnalysisMetrics");
        var first = Runner().RunNextAsync(Ct);
        await _repository.VacuumStarted.Task.WaitAsync(Ct);

        await Request("AppMetricSamples");

        Assert.Equal([ReclaimSpaceState.Running, ReclaimSpaceState.Waiting], _repository.Stored.Select(task => task.State));
        release.SetResult();
        await first;
        await DrainAsync();
        Assert.Equal(["AnalysisMetrics", "AppMetricSamples"], _repository.Vacuumed);
    }

    [Fact]
    public async Task D22_ADoubleClick_QueuesTheTableOnce()
    {
        var answers = await Task.WhenAll(Request("AnalysisMetrics"), Request("AnalysisMetrics"));

        await DrainAsync();

        Assert.Single(answers, answer => answer.AlreadyRequested);
        Assert.Equal(answers[0].Task.Id, answers[1].Task.Id);
        Assert.Equal(["AnalysisMetrics"], _repository.Vacuumed);
        await _audit.Received(1).LogAsync("ReclaimSpaceQueued", "Database", null, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task D22_AFailedTask_IsReported_AndTheNextOneRuns()
    {
        _repository.OnVacuum = table => table == "AppLogEntries"
            ? Task.FromException(new InvalidOperationException("lock timeout"))
            : Task.CompletedTask;
        await Request("AppLogEntries");
        await Request("AnalysisMetrics");

        await DrainAsync();

        var failed = _repository.Stored.Single(task => task.Table == "AppLogEntries");
        Assert.Equal((ReclaimSpaceState.Failed, ReclaimSpaceFailure.Database, "lock timeout"), (failed.State, failed.Failure!.Value, failed.Error));
        Assert.Equal(ReclaimSpaceState.Succeeded, _repository.Stored.Single(task => task.Table == "AnalysisMetrics").State);
        await _audit.Received(1).LogAsync("ReclaimSpaceFailed", "Database", null, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task D22_WhileAPipelineRuns_TheTaskWaits_ThenRuns()
    {
        _repository.ActiveRuns = 2;
        await Request("AnalysisMetrics");

        Assert.False(await Runner().RunNextAsync(Ct));
        Assert.Empty(_repository.Vacuumed);
        Assert.Equal(ReclaimSpaceState.Waiting, Assert.Single(_repository.Stored).State);

        _repository.ActiveRuns = 0;
        Assert.True(await Runner().RunNextAsync(Ct));
        Assert.Equal(["AnalysisMetrics"], _repository.Vacuumed);
    }

    [Fact]
    public async Task D22_AServerStop_LeavesTheTaskRunning_AndTheNextLeaderRunsItAgain()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _repository.OnVacuum = _ =>
        {
            stop.Cancel();
            return Task.FromException(new OperationCanceledException(stop.Token));
        };
        await Request("AnalysisMetrics");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunNextAsync(stop.Token));
        Assert.Equal(ReclaimSpaceState.Running, Assert.Single(_repository.Stored).State);

        _repository.OnVacuum = _ => Task.CompletedTask;
        await DrainAsync();

        var task = Assert.Single(_repository.Stored);
        Assert.Equal((ReclaimSpaceState.Succeeded, 1), (task.State, task.Interruptions));
    }

    [Fact]
    public async Task D22_ATaskCutShortTwice_IsGivenUp_AndTheQueueGoesOn()
    {
        _repository.Stored =
        [
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AnalysisMetrics", State = ReclaimSpaceState.Running, Interruptions = 1, StartedAt = DateTime.UtcNow },
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AppLogEntries" }
        ];

        await DrainAsync();

        Assert.Equal((ReclaimSpaceState.Failed, ReclaimSpaceFailure.Interrupted),
            (_repository.Stored[0].State, _repository.Stored[0].Failure!.Value));
        Assert.Equal(["AppLogEntries"], _repository.Vacuumed);
    }

    [Fact]
    public async Task ATask_IsMeasuredBeforeAndAfter_AndAuditedAtEachStep()
    {
        _repository.Sizes["AnalysisMetrics"] = new Queue<long>([2_500_000_000L, 2_500_000_000L, 300_000_000L]);
        await Request("AnalysisMetrics");

        await DrainAsync();

        var task = Assert.Single(_repository.Stored);
        Assert.Equal((2_500_000_000L, 300_000_000L), (task.BytesBefore!.Value, task.BytesAfter!.Value));
        Assert.Equal("admin", task.RequestedBy);
        await _audit.Received(1).LogAsync("ReclaimSpaceStarted", "Database", null,
            Arg.Is<string>(details => details.Contains("before=2500000000", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("ReclaimSpaceCompleted", "Database", null,
            Arg.Is<string>(details => details.Contains("after=300000000", StringComparison.Ordinal)
                && details.Contains("requested by=admin", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheStatus_DoesNotReadTheSizeOfAQueuedOrRewrittenTable()
    {
        // Its size is behind the lock of the rewrite: the read would wait for the end.
        _repository.Stored =
        [
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AnalysisMetrics", State = ReclaimSpaceState.Running, BytesBefore = 42 },
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AppLogEntries", BytesBefore = 7 }
        ];

        var status = await Service().GetStatusAsync(Ct);

        Assert.DoesNotContain("AnalysisMetrics", _repository.SizeReads);
        Assert.DoesNotContain("AppLogEntries", _repository.SizeReads);
        Assert.Equal(42, status.Tables.Single(table => table.Table == "AnalysisMetrics").Bytes);
        Assert.Equal(7, status.Tables.Single(table => table.Table == "AppLogEntries").Bytes);
        Assert.Equal(5, status.Tables.Count);
    }

    [Fact]
    public async Task TheHistory_KeepsTheLatestFinishedTasksOnly()
    {
        for (var index = 0; index <= ReclaimSpaceQueue.HistorySize; index++)
        {
            await Request("AnalysisMetrics");
            await DrainAsync();
        }

        Assert.Equal(ReclaimSpaceQueue.HistorySize, _repository.Stored.Count);
    }

    [Fact]
    public async Task TheWorker_RunsEveryQueuedTask()
    {
        await Request("AnalysisMetrics");
        await Request("AppLogEntries");
        var services = new ServiceCollection();
        services.AddScoped<IReclaimSpaceRunner>(_ => Runner());
        await using var provider = services.BuildServiceProvider();
        using var worker = new ReclaimSpaceQueueWorker(
            provider.GetRequiredService<IServiceScopeFactory>(), _signal,
            NullLogger<ReclaimSpaceQueueWorker>.Instance, _lease);

        await worker.DrainAsync(Ct);

        Assert.Equal(["AnalysisMetrics", "AppLogEntries"], _repository.Vacuumed);
    }

    [Fact]
    public async Task D22_AnUnknownTableAtTheHead_EndsAsFailed_AndTheNextOneRuns()
    {
        _repository.ActiveRuns = 0;
        _repository.Stored =
        [
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "zz-gone", RequestedBy = "admin" },
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AppLogEntries" }
        ];

        await DrainAsync();

        Assert.Equal((ReclaimSpaceState.Failed, ReclaimSpaceFailure.UnknownTable),
            (_repository.Stored[0].State, _repository.Stored[0].Failure!.Value));
        Assert.Equal(["AppLogEntries"], _repository.Vacuumed);
        await _audit.Received(1).LogAsync("ReclaimSpaceFailed", "Database", null,
            Arg.Is<string>(details => details.Contains("table=zz-gone", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task D22_WhenTheStartCannotBeAudited_TheTaskWaitsAgain_WithoutAUsedAttempt()
    {
        var broken = true;
        _audit.LogAsync("ReclaimSpaceStarted", "Database", null, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => broken ? Task.FromException(new InvalidOperationException("audit down")) : Task.CompletedTask);
        await Request("AnalysisMetrics");

        for (var pass = 0; pass <= ReclaimSpaceRunner.MaxInterruptions; pass++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => Runner().RunNextAsync(Ct));

        var waiting = Assert.Single(_repository.Stored);
        Assert.Equal((ReclaimSpaceState.Waiting, 0), (waiting.State, waiting.Interruptions));
        Assert.Empty(_repository.Vacuumed);
        broken = false;
        await DrainAsync();
        Assert.Equal(ReclaimSpaceState.Succeeded, Assert.Single(_repository.Stored).State);
    }

    [Fact]
    public async Task D22_ATaskCutBeforeItsRewriteBegan_WaitsAgain_WithoutAUsedAttempt()
    {
        // The backend died between the claim and the start: no start time, and one real attempt already used.
        _repository.Stored =
        [
            new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AnalysisMetrics", State = ReclaimSpaceState.Running, Interruptions = 1 }
        ];

        await DrainAsync();

        var task = Assert.Single(_repository.Stored);
        Assert.Equal((ReclaimSpaceState.Succeeded, 1), (task.State, task.Interruptions));
    }

    [Fact]
    public async Task D22_AWaitingTask_IsRemovedFromTheQueue_AuditedAndNeverRun()
    {
        var removed = (await Request("AnalysisMetrics")).Task;
        await Request("AppLogEntries");

        await Service().RemoveAsync(removed.Id, Ct);
        await DrainAsync();

        Assert.Equal(["AppLogEntries"], _repository.Vacuumed);
        Assert.DoesNotContain(_repository.Stored, task => task.Id == removed.Id);
        await _audit.Received(1).LogAsync("ReclaimSpaceRemoved", "Database", null,
            Arg.Is<string>(details => details.Contains("table=AnalysisMetrics", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task D22_ATaskRemovedWhileTheRunnerTakesIt_IsNotRun()
    {
        var first = (await Request("AnalysisMetrics")).Task;
        await Request("AppLogEntries");
        // The removal lands after the runner chose the task and before it claims it.
        _repository.OnSizeRead = async table =>
        {
            if (table == "AnalysisMetrics") await Service().RemoveAsync(first.Id, Ct);
        };

        await DrainAsync();

        Assert.Equal(["AppLogEntries"], _repository.Vacuumed);
        Assert.DoesNotContain(_repository.Stored, task => task.Id == first.Id);
    }

    [Fact]
    public async Task D22_ARunningOrFinishedOrUnknownTask_CannotBeRemoved()
    {
        var release = new TaskCompletionSource();
        _repository.OnVacuum = _ => release.Task;
        var running = (await Request("AnalysisMetrics")).Task;
        var run = Runner().RunNextAsync(Ct);
        await _repository.VacuumStarted.Task.WaitAsync(Ct);

        await Assert.ThrowsAsync<ConflictException>(() => Service().RemoveAsync(running.Id, Ct));
        release.SetResult();
        await run;
        await Assert.ThrowsAsync<ConflictException>(() => Service().RemoveAsync(running.Id, Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => Service().RemoveAsync(Guid.NewGuid(), Ct));

        Assert.Single(_repository.Stored);
        await _audit.DidNotReceive().LogAsync("ReclaimSpaceRemoved", "Database", null, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnreadableStoredQueue_IsReplacedByAnEmptyOne_AndReportedOnce()
    {
        _repository.Unreadable = "{not json";

        var statuses = await Task.WhenAll(Service().GetStatusAsync(Ct), Service().GetStatusAsync(Ct));
        await Request("AnalysisMetrics");
        await DrainAsync();

        Assert.All(statuses, status => Assert.Empty(status.Tasks));
        Assert.Equal(["AnalysisMetrics"], _repository.Vacuumed);
        await _audit.Received(1).LogAsync("ReclaimSpaceQueueReset", "Database", null,
            Arg.Is<string>(details => details.Contains("{not json", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ReclaimSpaceState.Running, null)]
    [InlineData(ReclaimSpaceState.Waiting, 0L)]
    public async Task D22_TheMonitoringSummary_DoesNotSizeTheTables_WhileTheStoredQueueSaysOneIsRewritten(
        ReclaimSpaceState state, long? expected)
    {
        // Written by the queue's own repository, read by the monitoring one: the two must agree on the stored form.
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await new ReclaimSpaceRepository(db).SaveTasksAsync(
            [new ReclaimSpaceTaskDto { Id = Guid.NewGuid(), Table = "AppLogEntries", State = state }], DateTime.UtcNow, Ct);

        Assert.Equal(expected, await new AppMonitoringRepository(db).GetTelemetryStorageBytesAsync(Ct));
    }

    /// <summary>One operation at a time per name, as the database lock does.</summary>
    private sealed class SerialLease : IPostgresLeaderLease, IDisposable
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public Task RunAsLeaderAsync(string leaseName, Func<CancellationToken, Task> leaderWork, CancellationToken stoppingToken) =>
            leaderWork(stoppingToken);

        public async Task RunSerializedAsync(string operationName, Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            var gate = _gates.GetOrAdd(operationName, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                await operation(cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }

        public void Dispose()
        {
            foreach (var gate in _gates.Values) gate.Dispose();
        }
    }

    /// <summary>The stored queue in memory (a copy is handed out, as a database read does) and the vacuums seen.</summary>
    private sealed class QueueRepository : IReclaimSpaceRepository
    {
        private int _running;

        public List<ReclaimSpaceTaskDto> Stored { get; set; } = [];
        public List<string> Vacuumed { get; } = [];
        public ConcurrentQueue<string> SizeReads { get; } = new();
        public Dictionary<string, Queue<long>> Sizes { get; } = [];
        public int ActiveRuns { get; set; }
        public int MostAtOnce { get; private set; }
        public Func<string, Task> OnVacuum { get; set; } = _ => Task.CompletedTask;
        public TaskCompletionSource VacuumStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> CountActiveRunsAsync(CancellationToken ct = default) => Task.FromResult(ActiveRuns);

        public Func<string, Task> OnSizeRead { get; set; } = _ => Task.CompletedTask;

        /// <summary>A stored value that cannot be read back, until the queue is saved over it.</summary>
        public string? Unreadable { get; set; }

        public async Task<long?> GetTableBytesAsync(string table, CancellationToken ct = default)
        {
            SizeReads.Enqueue(table);
            var size = Sizes.TryGetValue(table, out var sizes) ? sizes.Dequeue() : 1;
            await OnSizeRead(table);
            return size;
        }

        public async Task VacuumFullAsync(string table, CancellationToken ct = default)
        {
            Vacuumed.Add(table);
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
            VacuumStarted.TrySetResult();
            try
            {
                await Task.Yield();
                await OnVacuum(table);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public async Task<List<ReclaimSpaceTaskDto>> GetTasksAsync(CancellationToken ct = default)
        {
            await Task.Yield();
            if (Unreadable is not null) throw new ReclaimQueueUnreadableException(Unreadable, null);
            return [.. Stored];
        }

        public Task SaveTasksAsync(IReadOnlyList<ReclaimSpaceTaskDto> tasks, DateTime nowUtc, CancellationToken ct = default)
        {
            Unreadable = null;
            Stored = [.. tasks];
            return Task.CompletedTask;
        }
    }
}
