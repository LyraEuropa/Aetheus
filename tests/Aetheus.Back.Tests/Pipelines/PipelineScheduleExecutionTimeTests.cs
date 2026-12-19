// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-38: the length of a pipeline's block on the planner is the time its latest successful run really executed, not the
/// time from their launch. A run is created (<see cref="PipelineRun.StartedAt"/>) when it is launched, then waits for a free
/// runner, for instance behind the other nightlies launched at the same minute; its steps start when an agent takes them. The
/// real repository over an in-memory database: what is proved is the reading rule, not the SQL the provider writes.
/// No average is taken since the user decision of 2026-11-27: the latest successful run alone gives the duration.
/// </summary>
public sealed class PipelineScheduleExecutionTimeTests : IDisposable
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

    /// <summary>A run launched at <paramref name="launched"/> (minutes after 01:00), over at <paramref name="completed"/>, with steps
    /// started and ended at the given minutes.</summary>
    private void SeedRun(int pipelineId, int daysAgo, int launched, int completed, PipelineStatus status = PipelineStatus.Success,
        params (int Start, int? End)[] steps)
    {
        var day = Night.AddDays(-daysAgo);
        var run = new PipelineRun
        {
            Id = _nextId++,
            PipelineId = pipelineId,
            Status = status,
            StartedAt = day.AddMinutes(launched),
            CompletedAt = day.AddMinutes(completed)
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
                CompletedAt = end is { } minute ? day.AddMinutes(minute) : null
            });
        }
    }

    private async Task<int?> LastSuccessAsync(int pipelineId)
    {
        await _db.SaveChangesAsync(Ct);
        var durations = await new PipelineScheduleRepository(_db).GetLastSuccessMinutesAsync([pipelineId], Ct);
        return durations.TryGetValue(pipelineId, out var minutes) ? minutes : null;
    }

    [Fact]
    public async Task TheAtsNightly_TakesItsLatestSuccess_NotTheAverageOfOlderSlowerOnes()
    {
        var pipeline = SeedPipeline();
        // Pipeline 268 (ats-nightly), 2026-11-27: successes of 145, 88, 267 then 42 minutes, oldest first. Their average
        // (136 minutes, shown as 2 h 16) was skewed by the old slow runs; the planner now takes the latest one.
        SeedRun(pipeline, 4, launched: 0, completed: 145, steps: [(0, 145)]);
        SeedRun(pipeline, 3, launched: 0, completed: 88, steps: [(0, 88)]);
        SeedRun(pipeline, 2, launched: 0, completed: 267, steps: [(0, 267)]);
        SeedRun(pipeline, 1, launched: 0, completed: 42, steps: [(0, 42)]);
        // A later failure is no success: it does not replace the latest successful run.
        SeedRun(pipeline, 0, launched: 0, completed: 5, status: PipelineStatus.Failed, steps: [(0, 5)]);

        Assert.Equal(42, await LastSuccessAsync(pipeline));
    }

    [Fact]
    public async Task ANightlyThatWaitedInTheQueue_LastsTheTimeItsStepsRan_NotTheTimeSinceItsLaunch()
    {
        var pipeline = SeedPipeline();
        // Launched at 01:00 with the other nightlies, the first step taken by an agent at 01:50, over at 02:00: ten minutes of work.
        SeedRun(pipeline, 1, launched: 0, completed: 60, steps: [(50, 55), (55, 60)]);
        // The night before: launched at 01:00, waited 30 minutes, then 20 minutes of work; older, so it does not count.
        SeedRun(pipeline, 2, launched: 0, completed: 50, steps: [(30, 40), (40, 50)]);

        Assert.Equal(10, await LastSuccessAsync(pipeline));
    }

    [Fact]
    public async Task AWaitBetweenTwoStages_ForAFreeRunner_IsNotCounted()
    {
        var pipeline = SeedPipeline();
        // 5 minutes of build, 25 minutes waiting for a runner, 5 minutes of tests.
        SeedRun(pipeline, 1, launched: 0, completed: 35, steps: [(0, 5), (30, 35)]);

        Assert.Equal(10, await LastSuccessAsync(pipeline));
    }

    [Fact]
    public async Task StepsThatRanSideBySide_CountOnce()
    {
        var pipeline = SeedPipeline();
        // Two legs of a matrix from 01:00 to 01:12 and 01:02 to 01:10, then a step to 01:20.
        SeedRun(pipeline, 1, launched: 0, completed: 20, steps: [(0, 12), (2, 10), (12, 20)]);

        Assert.Equal(20, await LastSuccessAsync(pipeline));
    }

    [Fact]
    public async Task AStepWithoutAnEnd_EndsWithItsRun()
    {
        var pipeline = SeedPipeline();
        SeedRun(pipeline, 1, launched: 0, completed: 30, steps: [(20, null)]);

        Assert.Equal(10, await LastSuccessAsync(pipeline));
    }

    [Fact]
    public async Task ARunWithoutAnyStartedStep_KeepsItsLaunchToEndTime_AndAFailedRunIsNotCounted()
    {
        var pipeline = SeedPipeline();
        SeedRun(pipeline, 1, launched: 0, completed: 12);
        SeedRun(pipeline, 2, launched: 0, completed: 300, status: PipelineStatus.Failed, steps: [(0, 300)]);

        Assert.Equal(12, await LastSuccessAsync(pipeline));
    }
}
