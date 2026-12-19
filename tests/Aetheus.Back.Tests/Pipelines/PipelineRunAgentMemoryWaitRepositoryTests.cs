// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Incident of 2026-11-27: while an agent keeps its queue waiting for memory, each run with a step queued for it
/// shows the wait (in the reader's language through <see cref="AgentMemoryWait"/>), and the wait disappears when
/// the agent reports memory back. Another stage's reason is never overwritten.
/// </summary>
public sealed class PipelineRunAgentMemoryWaitRepositoryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Now);
    private readonly AppDbContext _db;
    private readonly PipelineRunAgentMemoryWaitRepository _repository;

    public PipelineRunAgentMemoryWaitRepositoryTests()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            _time);
        _repository = new PipelineRunAgentMemoryWaitRepository(_db, _time);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync()
    {
        _db.Servers.AddRange(new Server { Id = 1, Name = "vps" }, new Server { Id = 2, Name = "other" });
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 10, PipelineId = 1, Status = PipelineStatus.Running },
            new PipelineRun { Id = 11, PipelineId = 1, Status = PipelineStatus.Running, WaitingReason = "Stage 'Deploy' waits for environment 'prod', held by x #1." },
            new PipelineRun { Id = 12, PipelineId = 1, Status = PipelineStatus.Running },
            new PipelineRun { Id = 13, PipelineId = 1, Status = PipelineStatus.Running });
        _db.Tasks.AddRange(
            new ServerTask { Id = 100, ServerId = 1, Name = "Compile", PipelineRunId = 10, Status = TaskExecutionStatus.Pending, CreatedAt = Now.UtcDateTime },
            new ServerTask { Id = 101, ServerId = 1, Name = "Deploy", PipelineRunId = 11, Status = TaskExecutionStatus.Pending, CreatedAt = Now.UtcDateTime },
            new ServerTask { Id = 102, ServerId = 1, Name = "Running", PipelineRunId = 12, Status = TaskExecutionStatus.Running, CreatedAt = Now.UtcDateTime },
            new ServerTask { Id = 103, ServerId = 2, Name = "Elsewhere", PipelineRunId = 13, Status = TaskExecutionStatus.Pending, CreatedAt = Now.UtcDateTime });
        await _db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Hold_ShowsTheWaitOnTheRunsQueuedForThisAgentOnly()
    {
        await SeedAsync();

        Assert.Equal(1, await _repository.RecordHoldAsync(1, 2457, Ct));

        var expected = AgentMemoryWait.Format("vps", 2457);
        Assert.Equal(expected, (await _db.PipelineRuns.FindAsync([10], Ct))!.WaitingReason);
        Assert.Equal(Now.UtcDateTime, (await _db.PipelineRuns.FindAsync([10], Ct))!.WaitingSince);
        Assert.StartsWith("Stage 'Deploy' waits", (await _db.PipelineRuns.FindAsync([11], Ct))!.WaitingReason, StringComparison.Ordinal);
        Assert.Null((await _db.PipelineRuns.FindAsync([12], Ct))!.WaitingReason);
        Assert.Null((await _db.PipelineRuns.FindAsync([13], Ct))!.WaitingReason);
        Assert.True(AgentMemoryWait.TryParse(expected, out var server, out var threshold));
        Assert.Equal(("vps", 2457L), (server, threshold));
    }

    [Fact]
    public async Task RepeatedHold_KeepsTheWaitingSinceClock()
    {
        await SeedAsync();
        await _repository.RecordHoldAsync(1, 2457, Ct);
        _time.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(0, await _repository.RecordHoldAsync(1, 2457, Ct));
        Assert.Equal(Now.UtcDateTime, (await _db.PipelineRuns.FindAsync([10], Ct))!.WaitingSince);
    }

    // Review finding 8: a run whose step the agent has since claimed (or that was cancelled) stops showing the wait
    // while the hold goes on for the others.
    [Fact]
    public async Task LastingHold_ClearsTheRunsThatNoLongerWaitForThisAgent()
    {
        await SeedAsync();
        await _repository.RecordHoldAsync(1, 2457, Ct);
        (await _db.Tasks.FindAsync([100], Ct))!.Status = TaskExecutionStatus.Running;
        await _db.SaveChangesAsync(Ct);

        Assert.Equal(1, await _repository.RecordHoldAsync(1, 2457, Ct));

        var run = (await _db.PipelineRuns.FindAsync([10], Ct))!;
        Assert.Null(run.WaitingReason);
        Assert.Null(run.WaitingSince);
        Assert.StartsWith("Stage 'Deploy' waits", (await _db.PipelineRuns.FindAsync([11], Ct))!.WaitingReason, StringComparison.Ordinal);
    }

    // Review finding 10: the scheduler's "nothing to wait for" pass leaves the agent's memory wait and its clock
    // alone; a real reason of its own still replaces it.
    [Fact]
    public async Task SchedulerClear_LeavesTheAgentsMemoryWaitAndItsClock()
    {
        await SeedAsync();
        await _repository.RecordHoldAsync(1, 2457, Ct);
        var narrative = new PipelineRunNarrativeRepository(_db, _time);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.False(await narrative.SetWaitingReasonAsync(10, null, Ct));
        Assert.Equal(0, await _repository.RecordHoldAsync(1, 2457, Ct));

        var run = (await _db.PipelineRuns.FindAsync([10], Ct))!;
        Assert.Equal(AgentMemoryWait.Format("vps", 2457), run.WaitingReason);
        Assert.Equal(Now.UtcDateTime, run.WaitingSince);

        Assert.True(await narrative.SetWaitingReasonAsync(10, "Stage 'Deploy' waits for environment 'prod'.", Ct));
        Assert.Equal("Stage 'Deploy' waits for environment 'prod'.", run.WaitingReason);
    }

    [Fact]
    public async Task EndOfHold_ClearsTheWait_EvenOnceTheStepWasClaimed()
    {
        await SeedAsync();
        await _repository.RecordHoldAsync(1, 2457, Ct);
        (await _db.Tasks.FindAsync([100], Ct))!.Status = TaskExecutionStatus.Running;
        await _db.SaveChangesAsync(Ct);

        Assert.Equal(1, await _repository.EndHoldAsync(1, Ct));

        var run = (await _db.PipelineRuns.FindAsync([10], Ct))!;
        Assert.Null(run.WaitingReason);
        Assert.Null(run.WaitingSince);
        Assert.NotNull((await _db.PipelineRuns.FindAsync([11], Ct))!.WaitingReason);
    }
}
