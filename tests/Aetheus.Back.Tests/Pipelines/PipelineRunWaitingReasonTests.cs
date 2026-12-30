// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>Reports why a run cannot dispatch work and clears the reason as soon as progress
/// resumes.</summary>
public class PipelineRunWaitingReasonTests
{
    private const int RunId = 4242;

    private static PipelineYamlDefinition Definition(PipelineStageDefinition stage) =>
        new() { Name = "candidate", Stages = [stage] };

    private sealed record Harness(
        PipelineStageDispatchPlanner Planner,
        IPipelineRepository Repo,
        IPipelineDispatchServerResolver Servers,
        IPipelineStepTaskDispatcher Dispatcher);

    private static Harness Build(
        bool anythingRunning = false, bool artifactCollection = false, IServerRebootProgressReader? rebootProgress = null)
    {
        var repo = Substitute.For<IPipelineRepository>();
        var servers = Substitute.For<IPipelineDispatchServerResolver>();
        var dispatcher = Substitute.For<IPipelineStepTaskDispatcher>();
        var finalizer = Substitute.For<IPipelineRunFinalizer>();
        var environmentChecks = Substitute.For<IPipelineEnvironmentCheckGuard>();

        repo.HasActiveArtifactCollectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(artifactCollection);
        repo.GetStageProgressAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineStageProgress([], []));
        repo.HasAnyFailedStepInRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);
        repo.HasAnyRunningStepInRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(anythingRunning);
        repo.GetActiveStageNamesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        repo.GetRunAffinityServerIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((int?)null);
        repo.GetSuccessfulStepOutputsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        environmentChecks.CheckEnvironmentChecksAsync(Arg.Any<PipelineStageDefinition>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        finalizer.IsRunActiveAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        // NSubstitute hands back "" for an unstubbed string, and the planner reads any non-null as a
        // policy violation. Say "no violation" explicitly, or every dispatch here fails the run.
        servers.CheckDeploymentPolicy(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Server>()).Returns((string?)null);

        var planner = new PipelineStageDispatchPlanner(
            repo, servers, environmentChecks, finalizer,
            Substitute.For<IPipelineSystemTaskFactory>(), dispatcher,
            Substitute.For<IHubContext<PipelineHub>>(),
            Substitute.For<IDomainEventDispatcher>(),
            TimeProvider.System,
            Substitute.For<ILogger<PipelineStageDispatchPlanner>>(),
            rebootProgress: rebootProgress);
        return new Harness(planner, repo, servers, dispatcher);
    }

    private static Task Dispatch(Harness harness, PipelineStageDefinition stage, List<PipelineStepRun> pending) =>
        harness.Planner.CreateTasksForNextStageAsync(
            RunId, Definition(stage), [], pending, null, [],
            Substitute.For<IPipelineChildRunLauncher>(), CancellationToken.None);

    private static List<PipelineStepRun> Pending(string stageName, TaskExecutionStatus status = TaskExecutionStatus.Pending) =>
        [new() { StageName = stageName, Status = status }];

    [Fact]
    public async Task AStageWaitingForAnOfflineRunner_RecordsThatOnTheRun()
    {
        var harness = Build();
        var stage = new PipelineStageDefinition { Name = "Build images" };
        // No online server, but a target IS configured: the run waits rather than failing.
        harness.Servers.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(callInfo => callInfo.Arg<PipelineStageDefinition>());
        harness.Servers.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns((Server?)null);
        harness.Repo.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([7]);

        await Dispatch(harness, stage, Pending("Build images"));

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(
            RunId,
            Arg.Is<string>(reason =>
                reason.Contains("Build images") && reason.Contains("come back online")),
            Arg.Any<CancellationToken>());
    }

    /// <summary>R-11 and R-10: a run handed over with its imported pipeline stays on the servers linked to its project, and
    /// the database is not asked again whether that pipeline is an import.</summary>
    [Fact]
    public async Task AnImportedRunInHand_WaitsForALinkedRunner_WithoutAskingWhetherItIsImported()
    {
        const int projectId = 5;
        const int linked = 7;
        var harness = Build();
        var stage = new PipelineStageDefinition { Name = "Build images" };
        harness.Servers.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(callInfo => callInfo.Arg<PipelineStageDefinition>());
        harness.Servers.ResolveProjectServerForTargetAsync(default!, default!, default, default, default, TestContext.Current.CancellationToken)
            .ReturnsForAnyArgs((Server?)null);
        harness.Repo.GetProjectLinkedServerIdsAsync(projectId, Arg.Any<CancellationToken>()).Returns([linked]);
        harness.Repo.FindCandidateTargetServerIdsAsync(default, default, default, default, default, default, default, TestContext.Current.CancellationToken)
            .ReturnsForAnyArgs([linked]);
        var run = new PipelineRun
        {
            Id = RunId,
            Pipeline = new Pipeline { Name = "imported-ci", ProjectId = projectId, YamlDefinition = "", ExternalImportCommit = new string('a', 40) }
        };

        await harness.Planner.CreateTasksForNextStageAsync(
            RunId, Definition(stage), [], Pending(stage.Name), null, [],
            Substitute.For<IPipelineChildRunLauncher>(), TestContext.Current.CancellationToken, projectId, run);

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(
            RunId, Arg.Is<string>(reason => reason.Contains("come back online")), Arg.Any<CancellationToken>());
        await harness.Servers.DidNotReceiveWithAnyArgs().ResolveServerForTargetAsync(default!, default!, default, default, default, TestContext.Current.CancellationToken);
        await harness.Repo.DidNotReceiveWithAnyArgs().IsExternalImportRunAsync(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AStageHeldByItsGroupLimit_NamesTheGroup()
    {
        var harness = Build();
        var stage = new PipelineStageDefinition
        {
            Name = "Test backend",
            Group = "Quality",
            Strategy = new PipelineDeploymentStrategy { MaxParallel = 1 }
        };
        // One stage of the group is already active, and the limit is one.
        harness.Repo.GetActiveStageNamesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(["Test backend"]);

        await Dispatch(harness, stage, Pending("Test backend"));

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(
            RunId,
            Arg.Is<string>(reason => reason.Contains("group 'Quality'")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ArtifactCollectionInFlight_IsReportedAsTheWait()
    {
        var harness = Build(artifactCollection: true);

        await Dispatch(harness, new PipelineStageDefinition { Name = "Publish evidence" }, Pending("Publish evidence"));

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(
            RunId,
            Arg.Is<string>(reason => reason.Contains("Artifact collection")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AStageThatDispatches_ClearsTheReason()
    {
        var harness = Build();
        var server = new Server { Id = 7, Name = "runner-1" };
        harness.Servers.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(callInfo => callInfo.Arg<PipelineStageDefinition>());
        harness.Servers.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(server);
        harness.Dispatcher.CreateTasksForStageAsync(
                Arg.Any<int>(), Arg.Any<Server>(), Arg.Any<List<PipelineStepRun>>(),
                Arg.Any<PipelineStageDefinition>(), Arg.Any<Dictionary<string, string>>(),
                Arg.Any<List<string>>(), Arg.Any<bool>(), Arg.Any<HashSet<string>>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<IPipelineChildRunLauncher>(), Arg.Any<CancellationToken>())
            .Returns((StageDispatchRefusal?)null);

        // The step is Assigned after dispatch, which is what tells the planner a task was created.
        await Dispatch(harness, new PipelineStageDefinition { Name = "Build images" },
            Pending("Build images", TaskExecutionStatus.Assigned));

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(RunId, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NothingReadyBecauseAStageIsRunning_ClearsTheReason()
    {
        // Progress, not a wait: a throttle recorded a moment ago must not survive it.
        var harness = Build(anythingRunning: true);
        var stage = new PipelineStageDefinition { Name = "Gate unit tests", DependsOn = ["Test backend"] };

        await Dispatch(harness, stage, Pending("Gate unit tests"));

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(RunId, null, Arg.Any<CancellationToken>());
    }

    /// <summary>D21-28 (B1): the pass starts one stage and holds its sibling for a reboot. The hold stays on the run, or
    /// nothing would wake the held stage before the started one ends.</summary>
    [Fact]
    public async Task AStageHeldForAReboot_KeepsItsReason_WhenASiblingIsDispatchedInTheSamePass()
    {
        const string wait = "waits: the reboot of 'vps-01' is due (nightly reboot under way)";
        var reboots = Substitute.For<IServerRebootProgressReader>();
        reboots.FindRebootWaitAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(call => call.ArgAt<int>(0) == 8 ? wait : null);
        var harness = Build(rebootProgress: reboots);
        harness.Servers.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(callInfo => callInfo.Arg<PipelineStageDefinition>());
        harness.Servers.StageHasDeployStep(Arg.Any<PipelineStageDefinition>()).Returns(true);
        harness.Servers.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<PipelineStageDefinition>().Name == "Held"
                ? new Server { Id = 8, Name = "vps-01" }
                : new Server { Id = 7, Name = "runner-1" });
        harness.Dispatcher.CreateTasksForStageAsync(
                Arg.Any<int>(), Arg.Any<Server>(), Arg.Any<List<PipelineStepRun>>(),
                Arg.Any<PipelineStageDefinition>(), Arg.Any<Dictionary<string, string>>(),
                Arg.Any<List<string>>(), Arg.Any<bool>(), Arg.Any<HashSet<string>>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<IPipelineChildRunLauncher>(), Arg.Any<CancellationToken>())
            .Returns((StageDispatchRefusal?)null);
        var definition = new PipelineYamlDefinition
        {
            Name = "nightly",
            Stages = [new PipelineStageDefinition { Name = "Started" }, new PipelineStageDefinition { Name = "Held" }]
        };

        await harness.Planner.CreateTasksForNextStageAsync(
            RunId, definition, [],
            [
                new PipelineStepRun { StageName = "Started", Status = TaskExecutionStatus.Assigned },
                new PipelineStepRun { StageName = "Held", Status = TaskExecutionStatus.Pending }
            ],
            null, [], Substitute.For<IPipelineChildRunLauncher>(), CancellationToken.None);

        await harness.Repo.Received(1).SetRunWaitingReasonAsync(RunId, "Stage 'Held' " + wait, Arg.Any<CancellationToken>());
        await harness.Repo.DidNotReceive().SetRunWaitingReasonAsync(RunId, null, Arg.Any<CancellationToken>());
    }
}
