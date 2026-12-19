// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The planner always shows a time (user decision 2026-11-25). A pipeline with no successful run takes the execution time of its
/// latest completed run, whatever its end; only a pipeline that never completed a run keeps the planned default. The latest run of
/// a block says its execution time and, apart, the time it waited for a runner. The real repository over an in-memory database
/// proves the reading rules; the plan service over a double of it proves which duration a task gets.
/// </summary>
public sealed class PipelineScheduleDurationFallbackTests : IDisposable
{
    private static readonly DateTime Night = new(2027, 1, 4, 1, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private int _nextId = 1;

    public void Dispose() => _db.Dispose();

    private int SeedPipeline()
    {
        var pipeline = new Pipeline { Id = _nextId++, Name = "nightly" };
        _db.Pipelines.Add(pipeline);
        return pipeline.Id;
    }

    private void SeedRun(int pipelineId, int daysAgo, int launched, int? completed, PipelineStatus status, params (int Start, int? End)[] steps)
    {
        var day = Night.AddDays(-daysAgo);
        var run = new PipelineRun
        {
            Id = _nextId++,
            PipelineId = pipelineId,
            BuildNumber = _nextId,
            Status = status,
            StartedAt = day.AddMinutes(launched),
            CompletedAt = completed is { } minute ? day.AddMinutes(minute) : null
        };
        _db.PipelineRuns.Add(run);
        var order = 0;
        foreach (var (start, end) in steps)
        {
            _db.PipelineStepRuns.Add(new PipelineStepRun
            {
                Id = _nextId++,
                PipelineRunId = run.Id,
                StageName = "Build",
                StepName = $"step-{order}",
                Order = order++,
                Status = TaskExecutionStatus.Success,
                StartedAt = day.AddMinutes(start),
                CompletedAt = end is { } ended ? day.AddMinutes(ended) : null
            });
        }
    }

    private async Task<PipelineScheduleRepository> RepositoryAsync()
    {
        await _db.SaveChangesAsync(Ct);
        return new PipelineScheduleRepository(_db);
    }

    [Fact]
    public async Task APipelineWhoseRunsAllFailed_TakesTheExecutionTimeOfItsLatestCompletedRun()
    {
        var pipeline = SeedPipeline();
        // The older failure: 40 minutes of steps. The latest: launched at 01:00, steps from 02:00 to 02:22, over at 02:22.
        SeedRun(pipeline, 2, launched: 0, completed: 40, PipelineStatus.Failed, (0, 40));
        SeedRun(pipeline, 1, launched: 0, completed: 82, PipelineStatus.Failed, (60, 70), (70, 82));
        // A run still in progress is not a completed one.
        SeedRun(pipeline, 0, launched: 0, completed: null, PipelineStatus.Running, (0, null));

        var repository = await RepositoryAsync();

        Assert.Empty(await repository.GetLastSuccessMinutesAsync([pipeline], Ct));
        Assert.Equal(22, (await repository.GetLastCompletedMinutesAsync([pipeline], Ct))[pipeline]);
    }

    [Fact]
    public async Task APipelineThatNeverCompletedARun_HasNoLastCompletedTime()
    {
        var running = SeedPipeline();
        SeedRun(running, 0, launched: 0, completed: null, PipelineStatus.Running, (0, null));
        var never = SeedPipeline();

        var repository = await RepositoryAsync();

        Assert.Empty(await repository.GetLastCompletedMinutesAsync([running, never], Ct));
    }

    [Fact]
    public async Task TheLatestRun_SaysItsExecutionTime_AndTheTimeItWaitedApart()
    {
        var pipeline = SeedPipeline();
        // Launched at 01:00, an agent took it at 04:56, over at 05:18: 22 minutes of work after 236 minutes of wait.
        SeedRun(pipeline, 1, launched: 0, completed: 258, PipelineStatus.Success, (236, 250), (250, 258));

        var run = (await (await RepositoryAsync()).GetLastRunsAsync([pipeline], Ct))[pipeline];

        Assert.Equal(22, run.DurationMinutes);
        Assert.Equal(236, run.QueuedMinutes);
    }

    [Fact]
    public async Task ALatestRunThatDidNotWait_HasNoQueuedMinutes_AndARunNotOverHasNoDuration()
    {
        var ran = SeedPipeline();
        SeedRun(ran, 1, launched: 0, completed: 12, PipelineStatus.Success, (0, 12));
        var running = SeedPipeline();
        SeedRun(running, 0, launched: 0, completed: null, PipelineStatus.Running, (0, null));

        var runs = await (await RepositoryAsync()).GetLastRunsAsync([ran, running], Ct);

        Assert.Equal(12, runs[ran].DurationMinutes);
        Assert.Null(runs[ran].QueuedMinutes);
        Assert.Null(runs[running].DurationMinutes);
        Assert.Null(runs[running].QueuedMinutes);
    }

    [Fact]
    public async Task ThePlan_UsesTheLastSuccess_ThenTheLastRun_ThenThePlannedDefault()
    {
        var repository = new FakeRepository();
        var clock = new FakeTimeProvider(new DateTimeOffset(Night.AddDays(-1)));
        var reader = new ServerActionPlanReader(new ServerActionScheduleRepository(_db), clock, Options.Create(new VulnerabilityWatchOptions()));
        var service = new PipelineSchedulePlanService(repository, reader, Substitute.For<IPipelineGitService>(), clock);

        var plan = await service.GetPlanAsync(1, Night.Date, Night.Date.AddDays(1), null, ServerActionScope.None, null, Ct);

        var byName = plan.Tasks.ToDictionary(task => task.PipelineName);
        Assert.Equal((22, ScheduleDurationSource.LastSuccess, false), Shape(byName["succeeded"]));
        Assert.Equal((185, ScheduleDurationSource.LastRun, false), Shape(byName["failed"]));
        Assert.Equal((ScheduleDefaults.PlannedMinutes, ScheduleDurationSource.Planned, true), Shape(byName["never"]));
        // The block of the failed pipeline is as long as its last run.
        var occurrence = Assert.Single(byName["failed"].Occurrences);
        Assert.Equal(185, (occurrence.EndUtc - occurrence.StartUtc).TotalMinutes);
        // The last completed run is only asked for the pipelines with no successful run.
        Assert.Equal([2, 3], repository.AskedLastCompleted.Order());
        // The floor: a 3-minute last success is planned and drawn as 15 minutes.
        Assert.Equal((ScheduleDefaults.MinimumMinutes, ScheduleDurationSource.LastSuccess, false), Shape(byName["short"]));
        var shortRun = Assert.Single(byName["short"].Occurrences);
        Assert.Equal(15, (shortRun.EndUtc - shortRun.StartUtc).TotalMinutes);
    }

    /// <summary>Three scheduled pipelines: one with a successful run, one whose last completed run failed, one that never
    /// completed a run.</summary>
    private sealed class FakeRepository : IPipelineScheduleRepository
    {
        public List<int> AskedLastCompleted { get; } = [];

        private static PipelineScheduleRow Row(int id, string name) =>
            new(id, name, PipelineTriggerType.Schedule, "name: x\ntrigger: schedule\nschedule: \"0 0 1 * * *\"\nstages: []");

        public Task<PipelineScheduleTargetRow?> GetTargetAsync(int pipelineId, CancellationToken ct) =>
            Task.FromResult<PipelineScheduleTargetRow?>(null);

        public Task<List<PipelineScheduleRow>> GetCandidatesAsync(
            int organizationId, IReadOnlyCollection<int>? accessiblePipelineIds, CancellationToken ct) =>
            Task.FromResult<List<PipelineScheduleRow>>([Row(1, "succeeded"), Row(2, "failed"), Row(3, "never"), Row(4, "short")]);

        public Task<int> GetExecutionCapacityAsync(int organizationId, CancellationToken ct) => Task.FromResult(1);

        public Task<Dictionary<int, ScheduleLastRunDto>> GetLastRunsAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<int, ScheduleLastRunDto>());

        public Task<Dictionary<int, int>> GetLastSuccessMinutesAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<int, int> { [1] = 22, [4] = 3 });

        public Task<Dictionary<int, int>> GetLastCompletedMinutesAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default)
        {
            AskedLastCompleted.AddRange(pipelineIds);
            return Task.FromResult(new Dictionary<int, int> { [2] = 185 });
        }
    }

    private static (int Minutes, ScheduleDurationSource Source, bool IsPlanned) Shape(ScheduledTaskDto task) =>
        (task.DurationMinutes, task.DurationSource, task.IsPlanned);
}
