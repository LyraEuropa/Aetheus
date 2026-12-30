// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Monitoring;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Monitoring;

/// <summary>D19-1: the dashboard's recent runs read the runs in progress first (newest start first), then the finished ones, the
/// most recently finished first (not the newest started), and the tile's cut keeps that order.</summary>
public sealed class RecentRunsOrderTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Dictionary<string, int>> SeedAsync()
    {
        var pipeline = new Pipeline { Name = "candidate", YamlDefinition = "name: candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);

        // "Old start, late end" must read before "recent start, early end": the order is the end, not the start.
        var runs = new Dictionary<string, PipelineRun>
        {
            ["finished-early"] = Run(pipeline.Id, PipelineStatus.Success, Now.AddHours(-3), Now.AddHours(-1)),
            ["finished-late"] = Run(pipeline.Id, PipelineStatus.Failed, Now.AddHours(-5), Now.AddMinutes(-30)),
            ["cancelled-no-end"] = Run(pipeline.Id, PipelineStatus.Cancelled, Now.AddHours(-2), completedAt: null),
            ["running-old"] = Run(pipeline.Id, PipelineStatus.Running, Now.AddHours(-10), completedAt: null),
            ["running-new"] = Run(pipeline.Id, PipelineStatus.Running, Now.AddHours(-1), completedAt: null),
            ["waiting"] = Run(pipeline.Id, PipelineStatus.WaitingForApproval, Now.AddHours(-4), completedAt: null)
        };
        _db.PipelineRuns.AddRange(runs.Values);
        await _db.SaveChangesAsync(Ct);
        return runs.ToDictionary(pair => pair.Key, pair => pair.Value.Id);
    }

    private static PipelineRun Run(int pipelineId, PipelineStatus status, DateTime startedAt, DateTime? completedAt) => new()
    {
        PipelineId = pipelineId,
        Status = status,
        StartedAt = startedAt,
        CompletedAt = completedAt
    };

    [Fact]
    public async Task RecentRuns_ListTheRunsInProgressFirst_ThenTheMostRecentlyFinished()
    {
        var ids = await SeedAsync();

        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(10, null, null, Ct);

        Assert.Equal(
            [ids["running-new"], ids["waiting"], ids["running-old"], ids["finished-late"], ids["finished-early"], ids["cancelled-no-end"]],
            runs.Select(run => run.Id));
    }

    [Fact]
    public async Task RecentRuns_TheCut_KeepsTheRunsInProgressAndTheMostRecentlyFinished()
    {
        var ids = await SeedAsync();

        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(4, null, null, Ct);

        Assert.Equal(
            [ids["running-new"], ids["waiting"], ids["running-old"], ids["finished-late"]],
            runs.Select(run => run.Id));
    }

    [Fact]
    public async Task RecentRuns_AFinishedRoot_WhoseTriggeredRunIsInProgress_ReadsAmongTheGroupsInProgress_AndSurvivesTheCut()
    {
        var pipeline = new Pipeline { Name = "candidate", YamlDefinition = "name: candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);
        // The candidate finished long ago and chained a deployment still running: the group is in progress.
        var candidate = Run(pipeline.Id, PipelineStatus.Success, Now.AddHours(-9), Now.AddHours(-8));
        var finishedRecent = Run(pipeline.Id, PipelineStatus.Success, Now.AddMinutes(-50), Now.AddMinutes(-10));
        var runningRoot = Run(pipeline.Id, PipelineStatus.Running, Now.AddHours(-2), completedAt: null);
        _db.PipelineRuns.AddRange(candidate, finishedRecent, runningRoot);
        await _db.SaveChangesAsync(Ct);
        var deploy = Run(pipeline.Id, PipelineStatus.WaitingForApproval, Now.AddHours(-8), completedAt: null);
        _db.PipelineRuns.Add(deploy);
        await _db.SaveChangesAsync(Ct);
        _db.PipelineStepRuns.Add(new PipelineStepRun { PipelineRunId = candidate.Id, StageName = "s", StepName = "chain", TriggeredRunId = deploy.Id });
        await _db.SaveChangesAsync(Ct);

        // Two groups only: the two in progress win over the most recently finished root.
        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(2, null, null, Ct);

        Assert.Equivalent(new[] { runningRoot.Id, candidate.Id, deploy.Id }, runs.Select(run => run.Id));
        Assert.DoesNotContain(finishedRecent.Id, runs.Select(run => run.Id));
    }

    [Fact]
    public async Task RecentRuns_TheDefaultCut_IsTwentyGroups()
    {
        var pipeline = new Pipeline { Name = "candidate", YamlDefinition = "name: candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);
        _db.PipelineRuns.AddRange(Enumerable.Range(1, 25).Select(i =>
            Run(pipeline.Id, PipelineStatus.Success, Now.AddHours(-i - 1), Now.AddHours(-i))));
        await _db.SaveChangesAsync(Ct);

        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(DashboardRunGroupLimits.Default, null, null, Ct);

        Assert.Equal(20, DashboardRunGroupLimits.Default);
        Assert.Equal(20, runs.Count);
    }

    public void Dispose() => _db.Dispose();
}
