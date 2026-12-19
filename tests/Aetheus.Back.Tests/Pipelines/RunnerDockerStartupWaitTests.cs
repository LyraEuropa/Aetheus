// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>R-61: themis-quality 3820 was refused at 01:07:42 "runner has no Docker available" because the runner's
/// agent, back from the 01:05 host reboot, had not reported Docker yet. A container stage now waits for a freshly
/// restarted runner, within a bounded window, and is refused as before outside it.</summary>
public class RunnerDockerStartupWaitTests
{
    private const int RunId = 3820;
    private const string Image = "alpine:3.22@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly DateTime RestartReported = new(2026, 11, 24, 1, 7, 2, DateTimeKind.Utc);

    private static PipelineStageDefinition ContainerStage(string image = Image) => new()
    {
        Name = "Check duplication",
        Isolation = new PipelineIsolationDefinition { Mode = PipelineIsolationDefinition.ModeContainer, Image = image }
    };

    private static Server Runner(bool dockerAvailable = false) =>
        new() { Id = 5, Name = "build-host-01.example", DockerAvailable = dockerAvailable };

    private static AgentRestartInfo Restart() =>
        new("Stopped", "The host asked the agent process to stop", RestartReported.AddMinutes(-2), HostRebootVerdict.Yes, RestartReported);

    [Fact]
    public void Describe_DockerMissingRightAfterARestart_Waits()
    {
        var wait = RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage(), Runner(), Restart(), RestartReported.AddSeconds(40));

        Assert.NotNull(wait);
        Assert.Contains("waits for Docker on runner 'build-host-01.example'", wait, StringComparison.Ordinal);
        Assert.Contains("host rebooted: yes", wait, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_AtTheEndOfTheWindow_StillWaits_AndPastIt_Refuses()
    {
        Assert.NotNull(RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage(), Runner(), Restart(), RestartReported + RunnerDockerStartupWait.Window));
        Assert.Null(RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage(), Runner(), Restart(),
            RestartReported + RunnerDockerStartupWait.Window + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Describe_WithoutARestartOnRecord_Refuses()
    {
        Assert.Null(RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage(), Runner(), null, RestartReported));
    }

    [Fact]
    public void Describe_DockerReportedOrNoContainerWanted_IsNotAWait()
    {
        Assert.Null(RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage(), Runner(dockerAvailable: true), Restart(), RestartReported));
        Assert.Null(RunnerDockerStartupWait.Describe(
            "Check duplication", new PipelineStageDefinition { Name = "Check duplication" }, Runner(), Restart(), RestartReported));
    }

    [Fact]
    public void Describe_AnInvalidIsolationContract_IsNeverAWait()
    {
        // A mutable tag is refused by the contract check; waiting would only delay that refusal.
        Assert.Null(RunnerDockerStartupWait.Describe(
            "Check duplication", ContainerStage("alpine:3.22"), Runner(), Restart(), RestartReported));
    }

    [Fact]
    public async Task Planner_ContainerStageOnARunnerJustBackFromReboot_WaitsInsteadOfFailingTheRun()
    {
        var registry = new AgentRestartRegistry(new FakeTimeProvider(RestartReported));
        registry.Record(5, Restart());
        var harness = Build(registry, RestartReported.AddSeconds(40));

        await Dispatch(harness);

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(
            RunId,
            Arg.Is<string>(reason => reason.Contains("waits for Docker on runner 'build-host-01.example'")),
            Arg.Any<CancellationToken>());
        await harness.Finalizer.DidNotReceive().FailRunWithUnmatchedStagesAsync(
            Arg.Any<int>(), Arg.Any<List<string>>(), Arg.Any<List<PipelineStepRun>>(), Arg.Any<CancellationToken>(), Arg.Any<string>());
    }

    [Fact]
    public async Task Planner_ContainerStageOnARunnerWithoutDockerAndNoRecentRestart_FailsTheRunAsBefore()
    {
        var harness = Build(new AgentRestartRegistry(new FakeTimeProvider(RestartReported)), RestartReported);

        await Dispatch(harness);

        await harness.Finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Any(reason => reason.Contains("has no Docker available"))),
            Arg.Any<List<PipelineStepRun>>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string>());
    }

    [Fact]
    public async Task Planner_SystemStageHeldForDocker_RecordsTheWaitInsteadOfFailingTheRun()
    {
        var systemTasks = Substitute.For<IPipelineSystemTaskFactory>();
        const string dockerWait = "System stage 'System:Prepare' waits for Docker on runner 'build-host-01.example'.";
        systemTasks.CreateSystemTasksAsync(
                Arg.Any<int>(), Arg.Any<List<PipelineStepRun>>(), Arg.Any<Dictionary<string, string>>(), Arg.Any<HashSet<string>>(),
                Arg.Any<PipelineYamlDefinition>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<List<string>>(), Arg.Any<CancellationToken>(),
                Arg.Any<PipelineRun?>(), Arg.Any<KnownRunAffinity?>(), Arg.Any<SystemTaskDispatchWait?>())
            .Returns(callInfo =>
            {
                callInfo.Arg<SystemTaskDispatchWait?>()!.Reason = dockerWait;
                return false;
            });
        var harness = Build(new AgentRestartRegistry(new FakeTimeProvider(RestartReported)), RestartReported, systemTasks);

        await harness.Planner.CreateTasksForNextStageAsync(
            RunId, new PipelineYamlDefinition { Name = "themis-quality", Stages = [ContainerStage()] }, [],
            [new PipelineStepRun { StageName = PipelineRunHelpers.SystemPrepareStage, IsSystem = true, Status = TaskExecutionStatus.Pending }],
            null, [], Substitute.For<IPipelineChildRunLauncher>(), CancellationToken.None);

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(RunId, dockerWait, Arg.Any<CancellationToken>());
        await harness.Finalizer.DidNotReceive().FailRunWithUnmatchedStagesAsync(
            Arg.Any<int>(), Arg.Any<List<string>>(), Arg.Any<List<PipelineStepRun>>(), Arg.Any<CancellationToken>(), Arg.Any<string>());
    }

    private sealed record Harness(PipelineStageDispatchPlanner Planner, IPipelineRepository Repo, IPipelineRunFinalizer Finalizer);

    private static Harness Build(
        AgentRestartRegistry registry, DateTime nowUtc, IPipelineSystemTaskFactory? systemTasks = null)
    {
        var repo = Substitute.For<IPipelineRepository>();
        var servers = Substitute.For<IPipelineDispatchServerResolver>();
        var finalizer = Substitute.For<IPipelineRunFinalizer>();
        var environmentChecks = Substitute.For<IPipelineEnvironmentCheckGuard>();

        repo.GetStageProgressAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new PipelineStageProgress([], []));
        repo.GetActiveStageNamesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        repo.GetRunAffinityServerIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((int?)null);
        repo.GetSuccessfulStepOutputsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        environmentChecks.CheckEnvironmentChecksAsync(Arg.Any<PipelineStageDefinition>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        finalizer.IsRunActiveAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        servers.CheckDeploymentPolicy(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Server>()).Returns((string?)null);
        servers.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(callInfo => callInfo.Arg<PipelineStageDefinition>());
        servers.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(Runner());

        var planner = new PipelineStageDispatchPlanner(
            repo, servers, environmentChecks, finalizer,
            systemTasks ?? Substitute.For<IPipelineSystemTaskFactory>(), Substitute.For<IPipelineStepTaskDispatcher>(),
            Substitute.For<IHubContext<PipelineHub>>(),
            Substitute.For<IDomainEventDispatcher>(),
            new FakeTimeProvider(new DateTimeOffset(nowUtc)),
            Substitute.For<ILogger<PipelineStageDispatchPlanner>>(),
            restartRegistry: registry);
        return new Harness(planner, repo, finalizer);
    }

    private static Task Dispatch(Harness harness) =>
        harness.Planner.CreateTasksForNextStageAsync(
            RunId, new PipelineYamlDefinition { Name = "themis-quality", Stages = [ContainerStage()] }, [],
            [new PipelineStepRun { StageName = "Check duplication", Status = TaskExecutionStatus.Pending }], null, [],
            Substitute.For<IPipelineChildRunLauncher>(), CancellationToken.None);
}
