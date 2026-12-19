// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Tasks;

/// <summary>
/// O-31 (option C of 2026-12-13): a step killed by the replacement of its agent's session (run 5051: AgentSessionReplaced
/// at the VPS reboot) is replayed once, when its author marked it <c>replay_on_agent_restart</c>; never a deployment step,
/// never twice, never an unmarked step. The sweep is exercised over a substituted repository: the decision and what it
/// writes (task, step, run warning, audit) are what is checked.
/// </summary>
public sealed class TaskTimeoutServiceAgentRestartReplayTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 1, 9, 0, TimeSpan.Zero);

    private readonly ITaskRepository _tasks = Substitute.For<ITaskRepository>();
    private readonly IPipelineRepository _runs = Substitute.For<IPipelineRepository>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly TaskTimeoutService _sut;

    public TaskTimeoutServiceAgentRestartReplayTests()
    {
        _tasks.GetStaleRunningTasksAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns([]);
        _tasks.GetStaleAssignedTasksAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns([]);
        _tasks.GetStalePendingTasksAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns([]);

        var provider = new ServiceCollection()
            .AddScoped(_ => _tasks)
            .AddScoped(_ => _runs)
            .AddScoped(_ => _audit)
            .AddScoped(_ => _runService)
            .BuildServiceProvider();
        var clients = Substitute.For<IHubClients>();
        clients.Group(Arg.Any<string>()).Returns(Substitute.For<IClientProxy>());
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(clients);

        _sut = new TaskTimeoutService(
            provider.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ILogger<TaskTimeoutService>>(),
            Options.Create(new BackgroundServicesOptions()), hub, new FakeTimeProvider(Now), leaderLease: LeaderLeaseDouble.Leader());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (ServerTask Task, PipelineStepRun Step) Seed(
        bool marked, OperationKind operation = OperationKind.None, DateTime? replayedAt = null)
    {
        var step = new PipelineStepRun
        {
            Id = 9,
            PipelineRunId = 42,
            StageName = "Test",
            StepName = "Unit tests",
            Status = TaskExecutionStatus.Running,
            ReplayOnAgentRestart = marked,
            AgentRestartReplayedAt = replayedAt
        };
        var task = new ServerTask
        {
            Id = 1,
            ServerId = 5,
            Name = "Unit tests",
            Status = TaskExecutionStatus.Running,
            Operation = operation,
            AssignedAt = Now.UtcDateTime.AddMinutes(-20),
            StartedAt = Now.UtcDateTime.AddMinutes(-20),
            AssignedAgentSessionId = "session-before-reboot",
            PipelineRunId = 42,
            PipelineStepRunId = 9,
            CreatedAt = Now.UtcDateTime.AddMinutes(-21)
        };
        _tasks.GetTasksFromSupersededAgentSessionsAsync(Arg.Any<CancellationToken>()).Returns([task]);
        _tasks.FindPipelineStepRunsByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStepRun> { [step.Id] = step });
        return (task, step);
    }

    [Fact]
    public async Task A_marked_step_killed_by_a_replaced_session_is_requeued_once_and_the_run_and_audit_say_so()
    {
        var (task, step) = Seed(marked: true);

        await _sut.CheckStaleTasksAsync(Ct);

        Assert.Equal(TaskExecutionStatus.Pending, task.Status);
        Assert.Null(task.StartedAt);
        Assert.Null(task.AssignedAgentSessionId);
        Assert.Null(task.FailureCode);
        Assert.Equal(Now.UtcDateTime, step.AgentRestartReplayedAt);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        await _tasks.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _runs.Received(1).AppendRunWarningsAsync(42,
            Arg.Is<IReadOnlyCollection<string>>(warnings => warnings.Single().Contains("replayed once", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync(PipelineAgentRestartReplay.AuditAction, "PipelineRun", 42, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().AdvanceStageAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_step_already_replayed_once_fails_on_the_second_loss()
    {
        var (task, _) = Seed(marked: true, replayedAt: Now.UtcDateTime.AddHours(-1));

        await _sut.CheckStaleTasksAsync(Ct);

        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal(TaskFailureCodes.AgentSessionReplaced, task.FailureCode);
        await _audit.DidNotReceive().LogAsync(PipelineAgentRestartReplay.AuditAction, Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unmarked_step_is_never_replayed()
    {
        var (task, step) = Seed(marked: false);

        await _sut.CheckStaleTasksAsync(Ct);

        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal(TaskFailureCodes.AgentSessionReplaced, task.FailureCode);
        Assert.Null(step.AgentRestartReplayedAt);
    }

    [Theory]
    [InlineData(OperationKind.PipelineDeploy)]
    [InlineData(OperationKind.BlueGreenSwitch)]
    [InlineData(OperationKind.PipelineCreateRelease)]
    [InlineData(OperationKind.PipelineDeploymentFunction)]
    [InlineData(OperationKind.ApacheApplyConfigSet)]
    public async Task A_deployment_operation_is_never_replayed_even_when_marked(OperationKind operation)
    {
        var (task, step) = Seed(marked: true, operation);

        await _sut.CheckStaleTasksAsync(Ct);

        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Null(step.AgentRestartReplayedAt);
    }
}
