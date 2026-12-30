// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>
/// D21-27 (user decision 2026-12-21): a server executes the steps of at most <c>MaxConcurrentPipelineRuns</c> pipeline runs
/// at a time. With one agent and a limit of 1, two ready steps of two runs (the Quality and QA children of a nightly)
/// run one after the other, oldest run first; with two agents the fair placement puts them on both and they run side by
/// side. Steps of a run already executing, and server operations, are never held.
/// </summary>
public sealed class TaskRepositoryPipelineRunLimitTests : IDisposable
{
    private const string SessionA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SessionB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const int QualityRun = 100;
    private const int QaRun = 200;

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly EncryptionService _encryption = NewEncryption();

    public TaskRepositoryPipelineRunLimitTests()
    {
        _db.Organizations.Add(new Organization { Id = 1, Name = "org" });
        _db.Projects.Add(new Project { Id = 1, Name = "project", OrganizationId = 1 });
        _db.Pipelines.Add(new Pipeline { Id = 1, Name = "nightly-child", ProjectId = 1 });
        // The Quality child started a minute before the QA child.
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = QualityRun, PipelineId = 1, StartedAt = At(0) },
            new PipelineRun { Id = QaRun, PipelineId = 1, StartedAt = At(1) });
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task OneAgentLimitOne_TwoReadyStepsOfTwoRuns_RunOneAfterTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 1);
        // The QA step was queued first: the run order, not the step order, decides which run goes first.
        AddStep(11, serverId: 1, QaRun, minute: 2);
        AddStep(12, serverId: 1, QualityRun, minute: 3);
        await _db.SaveChangesAsync(ct);

        // The agent has two free slots (MaxConcurrentTasks 2), but the server takes one run at a time.
        var first = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct);

        Assert.Equal(12, Assert.Single(first).Id);
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(11, ct));

        // While the Quality step runs, the QA step keeps waiting.
        await SetStatusAsync(12, TaskExecutionStatus.Running, ct);
        Assert.Empty(await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct));
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(11, ct));

        // Once it is done, the QA run gets the machine.
        await SetStatusAsync(12, TaskExecutionStatus.Success, ct);
        var second = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct);
        Assert.Equal(11, Assert.Single(second).Id);
    }

    [Fact]
    public async Task TwoAgents_TwoReadyStepsOfTwoRuns_RunSideBySide()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 1);
        AddRunner(2, maxRuns: 1);
        await _db.SaveChangesAsync(ct);

        // The fair placement (O-34): the first child goes to the least loaded runner, the second one to the other
        // runner, because the first child's step already waits on the first one.
        var firstServer = await PlaceAsync(ct);
        AddStep(21, firstServer, QualityRun, minute: 2);
        await _db.SaveChangesAsync(ct);
        var secondServer = await PlaceAsync(ct);
        AddStep(22, secondServer, QaRun, minute: 2);
        await _db.SaveChangesAsync(ct);
        Assert.NotEqual(firstServer, secondServer);

        // Each agent claims its own run in the same instant: both steps are handed out together.
        var onFirst = await NewRepository().ClaimPendingTasksAsync(
            firstServer, take: 2, agentSessionId: SessionFor(firstServer), ct: ct);
        var onSecond = await NewRepository().ClaimPendingTasksAsync(
            secondServer, take: 2, agentSessionId: SessionFor(secondServer), ct: ct);

        Assert.Equal(21, Assert.Single(onFirst).Id);
        Assert.Equal(22, Assert.Single(onSecond).Id);
        Assert.Equal(TaskExecutionStatus.Assigned, await StatusAsync(21, ct));
        Assert.Equal(TaskExecutionStatus.Assigned, await StatusAsync(22, ct));
    }

    [Fact]
    public async Task LimitOne_StepsOfTheRunAlreadyExecuting_StayClaimable()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 1);
        AddStep(30, serverId: 1, QualityRun, minute: 2, TaskExecutionStatus.Running, assignedSession: SessionA);
        AddStep(31, serverId: 1, QualityRun, minute: 3);
        AddStep(32, serverId: 1, QaRun, minute: 4);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct);

        Assert.Equal(31, Assert.Single(claimed).Id);
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(32, ct));
    }

    [Fact]
    public async Task LimitTwo_TwoRunsShareTheMachine()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 2);
        AddStep(40, serverId: 1, QualityRun, minute: 2);
        AddStep(41, serverId: 1, QaRun, minute: 3);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct);

        Assert.Equal([40, 41], claimed.Select(task => task.Id));
    }

    [Fact]
    public async Task LimitReached_AServerOperationIsStillHandedOut()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 1);
        AddStep(50, serverId: 1, QualityRun, minute: 2, TaskExecutionStatus.Running, assignedSession: SessionA);
        AddStep(51, serverId: 1, QaRun, minute: 3);
        _db.Tasks.Add(new ServerTask
        {
            Id = 52,
            ServerId = 1,
            Name = "Restart nginx",
            Command = "nginx",
            Executor = ExecutorType.Operation,
            Operation = OperationKind.ServiceRestart,
            Status = TaskExecutionStatus.Pending,
            EnvironmentVariables = TaskEnvProtection.Protect(_encryption, "{}"),
            CreatedAt = At(4)
        });
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionA, ct: ct);

        Assert.Equal(52, Assert.Single(claimed).Id);
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(51, ct));
    }

    // A step left Running by a previous agent process uses nothing of the current one (the same rule as the build
    // lease): it does not take the run slot, or a restarted agent would wait for the timeout sweep.
    [Fact]
    public async Task ARunningStepOfAnotherSession_DoesNotTakeTheRunSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner(1, maxRuns: 1);
        AddStep(60, serverId: 1, QualityRun, minute: 2, TaskExecutionStatus.Running, assignedSession: SessionB);
        AddStep(61, serverId: 1, QaRun, minute: 3);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 1, agentSessionId: SessionA, ct: ct);

        Assert.Equal(61, Assert.Single(claimed).Id);
    }

    private static DateTime At(int minute) => new DateTime(2026, 12, 21, 1, 30, 0, DateTimeKind.Utc).AddMinutes(minute);

    private static string SessionFor(int serverId) => serverId == 1 ? SessionA : SessionB;

    private Task<int> PlaceAsync(CancellationToken ct) =>
        _db.Servers.WhereAvailableRunner(deploymentStage: false).OrderByRunnerLoad(_db).Select(server => server.Id).FirstAsync(ct);

    private TaskRepository NewRepository() => new(_db, TimeProvider.System, _encryption);

    private async Task<TaskExecutionStatus> StatusAsync(int id, CancellationToken ct)
    {
        var task = await _db.Tasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);
        return task.Status;
    }

    private async Task SetStatusAsync(int id, TaskExecutionStatus status, CancellationToken ct)
    {
        var task = await _db.Tasks.SingleAsync(t => t.Id == id, ct);
        task.Status = status;
        await _db.SaveChangesAsync(ct);
    }

    private void AddRunner(int id, int maxRuns) => _db.Servers.Add(new Server
    {
        Id = id,
        Name = $"runner-{id}",
        Hostname = $"runner-{id}",
        Status = ServerStatus.Online,
        PipelineRunnerEnabled = true,
        MaxConcurrentPipelineRuns = maxRuns,
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilitiesJson = $"[\"{AgentCapabilities.ShellExecution}\",\"{AgentCapabilities.PipelineBuild}\",\"{AgentCapabilities.ServiceManagement}\"]"
    });

    private void AddStep(
        int id, int serverId, int runId, int minute,
        TaskExecutionStatus status = TaskExecutionStatus.Pending, string? assignedSession = null) =>
        _db.Tasks.Add(new ServerTask
        {
            Id = id,
            ServerId = serverId,
            PipelineRunId = runId,
            Name = $"step {id} of run {runId}",
            Command = "echo step",
            Status = status,
            AssignedAgentSessionId = assignedSession,
            EnvironmentVariables = TaskEnvProtection.Protect(_encryption, "{\"WORKSPACE\":\"/w\"}"),
            CreatedAt = At(minute)
        });

    private static EncryptionService NewEncryption()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:EncryptionKey"] = "test-encryption-key-for-run-limit-claims!"
            })
            .Build();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName = Environments.Development;
        return new EncryptionService(config, environment);
    }
}
