// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The system steps never reach a runner they cannot run on: an offline cleanup runner that
/// no longer exists dispatches nothing, and a runner refused by the deployment target or the run-level
/// isolation contract fails the run with its reason instead of writing tasks.</summary>
public sealed class PipelineSystemTaskFactoryTests
{
    private const int RunId = 12;

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineDispatchServerResolver _servers = Substitute.For<IPipelineDispatchServerResolver>();
    private readonly IPipelineRunFinalizer _finalizer = Substitute.For<IPipelineRunFinalizer>();
    private readonly PipelineSystemTaskFactory _sut;

    public PipelineSystemTaskFactoryTests()
    {
        _repo.GetPipelineRunWithPipelineAsync(RunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = RunId, Pipeline = new Pipeline { Name = "CI" } });
        _sut = new PipelineSystemTaskFactory(
            _repo, _servers, _finalizer,
            Substitute.For<IPipelineRunDefinitionParser>(),
            Substitute.For<IPipelineVariableResolver>(),
            Substitute.For<ISecretMaskingService>(),
            Substitute.For<IAuditService>(),
            Substitute.For<IEncryptionService>(),
            new ConfigurationBuilder().Build(),
            TimeProvider.System,
            NullLogger<PipelineSystemTaskFactory>.Instance);
    }

    [Fact]
    public async Task CleanupForAnAffinityRunnerThatNoLongerExists_DispatchesNothing()
    {
        _repo.GetRunAffinityServerIdAsync(RunId, Arg.Any<CancellationToken>()).Returns(5);

        var dispatched = await CreateAsync(Step(PipelineRunHelpers.SystemCleanupStage), []);

        Assert.False(dispatched);
        await _repo.Received(1).FindServerByIdAsync(5, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunnerRefusedByTheLocalDeploymentTarget_FailsTheRunWithTheReason()
    {
        GivenAnyOnlineRunner(new Server { Id = 3, Name = "build-1", Hostname = "build-1" });
        var steps = Step(PipelineRunHelpers.SystemPrepareStage);

        var dispatched = await CreateAsync(steps, new()
        {
            [PipelineDeploymentTargetGuard.TargetVariable] = PipelineDeploymentTargetGuard.Local,
            [PipelineDeploymentTargetGuard.LocalAgentVariable] = "deploy-host",
        });

        Assert.False(dispatched);
        await _finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Single().Contains("does not match selector 'deploy-host'", StringComparison.Ordinal)),
            steps,
            Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    // Review L46: the same refusal for the continue_on_error cleanup the planner places: reported to the caller, which
    // skips the cleanup with a warning, instead of failing a run whose own steps decided its status.
    [Fact]
    public async Task ContainersOnlyRunnerForTheCleanup_ReportsTheRefusal_WithoutFailingTheRun()
    {
        GivenAnyOnlineRunner(new Server { Id = 4, Name = "locked", Hostname = "locked", RequireContainerIsolation = true });
        List<PipelineStepRun> steps =
            [new PipelineStepRun { Id = 1, StageName = PipelineRunHelpers.SystemCleanupStage, StepName = "Cleanup", IsSystem = true, ContinueOnError = true }];
        var wait = new SystemTaskDispatchWait();

        var dispatched = await _sut.CreateSystemTasksAsync(
            RunId, steps, [], [], new PipelineYamlDefinition(), organizationId: null, projectId: null, completedStages: [],
            TestContext.Current.CancellationToken, wait: wait);

        Assert.False(dispatched);
        Assert.Contains("enforces a containers-only policy", wait.CleanupRefusal, StringComparison.Ordinal);
        Assert.Null(wait.Reason);
        await _finalizer.DidNotReceive().FailRunWithUnmatchedStagesAsync(
            Arg.Any<int>(), Arg.Any<List<string>>(), Arg.Any<List<PipelineStepRun>>(), Arg.Any<CancellationToken>(), Arg.Any<string>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ContainersOnlyRunnerForAProcessRun_FailsTheRunWithTheReason()
    {
        GivenAnyOnlineRunner(new Server { Id = 4, Name = "locked", Hostname = "locked", RequireContainerIsolation = true });
        var steps = Step(PipelineRunHelpers.SystemPrepareStage);

        var dispatched = await CreateAsync(steps, []);

        Assert.False(dispatched);
        await _finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Single().Contains("enforces a containers-only policy", StringComparison.Ordinal)),
            steps,
            Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    // D21-27: preparing the workspace of a run that starts by deploying is not held behind the runs in progress.
    [Theory]
    [InlineData("deploy", PipelineRunHelpers.SystemPrepareStage, true)]
    [InlineData("deploy", PipelineRunHelpers.SystemCleanupStage, false)]
    [InlineData("build", PipelineRunHelpers.SystemPrepareStage, false)]
    public async Task ThePreparationOfARunThatOpensWithADeployment_IsRecordedAsOne(string role, string systemStage, bool deploys)
    {
        _servers.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<int?>(),
                Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new Server { Id = 3, Name = "vps", Hostname = "vps" });
        var steps = Step(systemStage);
        var definition = new PipelineYamlDefinition
        {
            Stages =
            [
                new PipelineStageDefinition { Name = "Verify", ExecutionRole = role },
                new PipelineStageDefinition { Name = "Mail", Condition = "failed()" }
            ]
        };

        await _sut.CreateSystemTasksAsync(
            RunId, steps, [], [], definition, organizationId: null, projectId: null, completedStages: [],
            TestContext.Current.CancellationToken);

        Assert.Equal(deploys, Assert.Single(steps).IsDeployment);
        // Preparing the workspace is not the change of the host that keeps the server for the deployment.
        Assert.NotEqual(true, steps[0].ChangesHost);
    }

    [Fact]
    public async Task ImportedExternalPipeline_CheckoutOnARunnerNotLinkedToTheProject_DispatchesNothing()
    {
        // R-11 (decision of 2026-11-10): the system steps of an imported pipeline run on a server linked to its
        // project only. The organization's any-runner fallback returns an unlinked one; the project has none online.
        _repo.GetPipelineRunWithPipelineAsync(RunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = RunId, Pipeline = new Pipeline { Name = "oe1-ci", ExternalImportCommit = new string('a', 40) } });
        GivenAnyOnlineRunner(new Server { Id = 3, Name = "org-runner", Hostname = "org-runner" });
        _repo.GetProjectLinkedServerIdsAsync(7, Arg.Any<CancellationToken>()).Returns([8]);

        var dispatched = await _sut.CreateSystemTasksAsync(
            RunId, Step(PipelineRunHelpers.SystemPrepareStage), [], [], new PipelineYamlDefinition(), organizationId: null,
            projectId: 7, completedStages: [], TestContext.Current.CancellationToken);

        Assert.False(dispatched);
        await _servers.Received(1).ResolveProjectServerForTargetAsync(
            Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(), null, false, 7, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAndAffinityTheCallerAlreadyRead_AreNotReadAgain()
    {
        GivenAnyOnlineRunner(new Server { Id = 4, Name = "locked", Hostname = "locked", RequireContainerIsolation = true });
        var run = new PipelineRun { Id = RunId, Pipeline = new Pipeline { Name = "CI" } };

        await _sut.CreateSystemTasksAsync(
            RunId, Step(PipelineRunHelpers.SystemPrepareStage), [], [], new PipelineYamlDefinition(), organizationId: null,
            projectId: null, completedStages: [], TestContext.Current.CancellationToken, run, new KnownRunAffinity(null));

        await _repo.DidNotReceive().GetPipelineRunWithPipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().GetRunAffinityServerIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        // The runner was still chosen and checked: the known "no affinity" sent it to the any-runner lookup.
        await _repo.Received(1).FindAnyOnlineRunnerAsync(Arg.Any<int?>(), Arg.Any<OsType>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AKnownAffinity_IsUsedWithoutReadingItAgain()
    {
        var run = new PipelineRun { Id = RunId, Pipeline = new Pipeline { Name = "CI" } };

        var dispatched = await _sut.CreateSystemTasksAsync(
            RunId, Step(PipelineRunHelpers.SystemCleanupStage), [], [], new PipelineYamlDefinition(), organizationId: null,
            projectId: null, completedStages: [], TestContext.Current.CancellationToken, run, new KnownRunAffinity(5));

        Assert.False(dispatched);
        await _repo.DidNotReceive().GetRunAffinityServerIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.Received(1).FindServerByIdAsync(5, Arg.Any<CancellationToken>());
    }

    // R-61: run-level container isolation on a runner whose agent just restarted and has not reported Docker yet.
    private static readonly DateTime RestartReported = new(2026, 11, 24, 1, 7, 2, DateTimeKind.Utc);

    private static PipelineYamlDefinition ContainerRun() => new()
    {
        Isolation = new PipelineIsolationDefinition
        {
            Mode = PipelineIsolationDefinition.ModeContainer,
            Image = "alpine:3.22@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        },
    };

    private PipelineSystemTaskFactory FactoryAt(DateTime nowUtc, bool restartRecorded)
    {
        var registry = new AgentRestartRegistry(new FakeTimeProvider(RestartReported));
        if (restartRecorded)
            registry.Record(6, new AgentRestartInfo(
                "Stopped", "The host asked the agent process to stop", RestartReported.AddMinutes(-2), HostRebootVerdict.Yes,
                RestartReported));
        GivenAnyOnlineRunner(new Server { Id = 6, Name = "build-host-01.example", Hostname = "build-host-01.example", DockerAvailable = false });
        return new PipelineSystemTaskFactory(
            _repo, _servers, _finalizer,
            Substitute.For<IPipelineRunDefinitionParser>(),
            Substitute.For<IPipelineVariableResolver>(),
            Substitute.For<ISecretMaskingService>(),
            Substitute.For<IAuditService>(),
            Substitute.For<IEncryptionService>(),
            new ConfigurationBuilder().Build(),
            new FakeTimeProvider(new DateTimeOffset(nowUtc)),
            NullLogger<PipelineSystemTaskFactory>.Instance,
            registry);
    }

    private static Task<bool> CreateContainerRunAsync(
        PipelineSystemTaskFactory factory, List<PipelineStepRun> steps, SystemTaskDispatchWait? wait) =>
        factory.CreateSystemTasksAsync(
            RunId, steps, [], [], ContainerRun(), organizationId: null, projectId: null, completedStages: [],
            TestContext.Current.CancellationToken, wait: wait);

    [Fact]
    public async Task ContainerRunOnARunnerJustBackFromReboot_WaitsInsteadOfFailingTheRun()
    {
        var wait = new SystemTaskDispatchWait();

        var dispatched = await CreateContainerRunAsync(
            FactoryAt(RestartReported.AddSeconds(40), restartRecorded: true), Step(PipelineRunHelpers.SystemPrepareStage), wait);

        Assert.False(dispatched);
        Assert.Contains("System stage 'System:Prepare' waits for Docker on runner 'build-host-01.example'", wait.Reason, StringComparison.Ordinal);
        await _finalizer.DidNotReceive().FailRunWithUnmatchedStagesAsync(
            Arg.Any<int>(), Arg.Any<List<string>>(), Arg.Any<List<PipelineStepRun>>(), Arg.Any<CancellationToken>(), Arg.Any<string>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ContainerRunPastTheStartupWindow_FailsTheRunAsBefore()
    {
        var wait = new SystemTaskDispatchWait();
        var steps = Step(PipelineRunHelpers.SystemPrepareStage);

        var dispatched = await CreateContainerRunAsync(
            FactoryAt(RestartReported + RunnerDockerStartupWait.Window + TimeSpan.FromSeconds(1), restartRecorded: true), steps, wait);

        Assert.False(dispatched);
        Assert.Null(wait.Reason);
        await _finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Single().Contains("has no Docker available", StringComparison.Ordinal)),
            steps,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ContainerRunWithoutARestartOnRecord_FailsTheRunAsBefore()
    {
        var wait = new SystemTaskDispatchWait();
        var steps = Step(PipelineRunHelpers.SystemPrepareStage);

        var dispatched = await CreateContainerRunAsync(FactoryAt(RestartReported, restartRecorded: false), steps, wait);

        Assert.False(dispatched);
        Assert.Null(wait.Reason);
        await _finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Single().Contains("has no Docker available", StringComparison.Ordinal)),
            steps,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ContainerRunInsideTheWindow_ForACallerThatCannotWait_FailsTheRunAsBefore()
    {
        var steps = Step(PipelineRunHelpers.SystemCleanupStage);

        var dispatched = await CreateContainerRunAsync(
            FactoryAt(RestartReported.AddSeconds(40), restartRecorded: true), steps, wait: null);

        Assert.False(dispatched);
        await _finalizer.Received(1).FailRunWithUnmatchedStagesAsync(
            RunId,
            Arg.Is<List<string>>(reasons => reasons.Single().Contains("has no Docker available", StringComparison.Ordinal)),
            steps,
            Arg.Any<CancellationToken>());
    }

    private void GivenAnyOnlineRunner(Server server) =>
        _repo.FindAnyOnlineRunnerAsync(Arg.Any<int?>(), Arg.Any<OsType>(), Arg.Any<CancellationToken>()).Returns(server);

    private static List<PipelineStepRun> Step(string stage) =>
        [new PipelineStepRun { Id = 1, StageName = stage, StepName = "system", IsSystem = true }];

    private Task<bool> CreateAsync(List<PipelineStepRun> steps, Dictionary<string, string> variables) =>
        _sut.CreateSystemTasksAsync(
            RunId, steps, variables, [], new PipelineYamlDefinition(), organizationId: null, projectId: null,
            completedStages: [], TestContext.Current.CancellationToken);
}
