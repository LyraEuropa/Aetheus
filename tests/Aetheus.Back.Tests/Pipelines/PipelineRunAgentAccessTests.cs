// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// R-22: an agent may act on a run only while it is active, or within the grace after its end. Both
/// copies of the question (the Pipelines repository behind every agent publish endpoint, and the Artifacts
/// own-read behind uploads and deploy downloads) are exercised on the same rows, so they cannot disagree.
/// </summary>
public sealed class PipelineRunAgentAccessTests : IDisposable
{
    private const int AssignedServer = 7;
    private const int SiblingServer = 8;
    private const int OtherServer = 9;
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _time = new(Now);

    public PipelineRunAgentAccessTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        _db.Pipelines.Add(new Pipeline { Id = 1, Name = "CI" });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<string> Repositories => ["pipelines", "artifacts"];

    private Func<int, int, Task<bool>> Check(string repository)
    {
        var ct = TestContext.Current.CancellationToken;
        if (repository == "artifacts")
        {
            var artifacts = new ArtifactRepository(_db, _time);
            return (runId, serverId) => artifacts.IsServerAssignedToRunAsync(runId, serverId, ct);
        }

        var pipelines = new PipelineRepository(
            _db, _time, NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, _time), new PipelineRunLineageRepository(_db));
        return (runId, serverId) => pipelines.IsServerAssignedToRunAsync(runId, serverId, ct);
    }

    private async Task<int> SeedRunAsync(PipelineStatus status, DateTime? completedAt)
    {
        var run = new PipelineRun
        {
            PipelineId = 1,
            Status = status,
            StartedAt = Now.UtcDateTime.AddHours(-1),
            CompletedAt = completedAt,
            StepRuns =
            [
                new PipelineStepRun { StageName = "build", StepName = "compile", ServerId = AssignedServer },
                new PipelineStepRun { StageName = "test", StepName = "unit", ServerId = SiblingServer }
            ]
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return run.Id;
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task ActiveRun_AcceptsEveryServerThatRanAStep(string repository)
    {
        var runId = await SeedRunAsync(PipelineStatus.Running, null);
        var check = Check(repository);

        Assert.True(await check(runId, AssignedServer));
        Assert.True(await check(runId, SiblingServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task ActiveRun_RefusesAServerThatRanNoStep(string repository)
    {
        var runId = await SeedRunAsync(PipelineStatus.Running, null);

        Assert.False(await Check(repository)(runId, OtherServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task EndedRun_WithinTheGrace_StillAcceptsItsServers(string repository)
    {
        var runId = await SeedRunAsync(
            PipelineStatus.Cancelled, Now.UtcDateTime - PipelineRunAgentAccess.EndedRunGrace + TimeSpan.FromSeconds(1));
        var check = Check(repository);

        Assert.True(await check(runId, AssignedServer));
        Assert.False(await check(runId, OtherServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task EndedRun_AtTheEdgeOfTheGrace_StillAccepts(string repository)
    {
        var runId = await SeedRunAsync(PipelineStatus.Success, Now.UtcDateTime - PipelineRunAgentAccess.EndedRunGrace);

        Assert.True(await Check(repository)(runId, AssignedServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task EndedRun_PastTheGrace_RefusesEvenTheServersThatRanIt(string repository)
    {
        var runId = await SeedRunAsync(
            PipelineStatus.Success, Now.UtcDateTime - PipelineRunAgentAccess.EndedRunGrace - TimeSpan.FromSeconds(1));
        var check = Check(repository);

        Assert.False(await check(runId, AssignedServer));
        Assert.False(await check(runId, SiblingServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task EndedRun_GraceIsMeasuredOnTheInjectedClock(string repository)
    {
        var runId = await SeedRunAsync(PipelineStatus.Failed, Now.UtcDateTime);
        var check = Check(repository);
        Assert.True(await check(runId, AssignedServer));

        _time.Advance(PipelineRunAgentAccess.EndedRunGrace + TimeSpan.FromSeconds(1));

        Assert.False(await check(runId, AssignedServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task TerminalRun_WithoutACompletionTime_IsRefused(string repository)
    {
        // Its end cannot be dated, so the grace cannot be measured: fail closed.
        var runId = await SeedRunAsync(PipelineStatus.Failed, null);

        Assert.False(await Check(repository)(runId, AssignedServer));
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task UnknownRun_IsRefused(string repository) =>
        Assert.False(await Check(repository)(4242, AssignedServer));

    [Fact]
    public void Grace_CoversTheLongestRequestAnAgentKeepsInFlight() =>
        // A transfer (artifact part, analysis report) started before the end may reach the server up to
        // the agent's transfer timeout later; a shorter grace would drop it.
        Assert.True(PipelineRunAgentAccess.EndedRunGrace >= AgentRuntimeDefaults.BackendRequestTimeout);
}
