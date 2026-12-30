// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.Extensions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// User decision 2026-12-21: without a Windows agent the Windows part of a candidate is skipped and its grade degraded, not
/// blocked. A <c>type: trigger</c> step that declares <c>skip_without_agent</c> ends Skipped, with its reason and its declared
/// outputs, once no agent of the system has been online for the wait: no child is launched meanwhile, and one no agent picked
/// is cancelled. With an agent online, busy or not, or a child an agent picked, nothing
/// changes. The coordinator and the reconciliation sweep are the real ones; the repository and the run service are doubles,
/// so what is proved is the decision and the calls it makes; the same transitions on a real PostgreSQL are
/// <c>TriggerSkipWithoutAgentIntegrationTests</c>.
/// </summary>
public sealed class TriggerSkipWithoutAgentTests
{
    private const int ParentRunId = 501;
    private const int ChildRunId = 502;
    private const int ProjectId = 13;
    private const int OrganizationId = 3;

    private const string WindowsCiStep = """
          - name: Windows CI
            steps:
              - name: Build the Windows head
                type: trigger
                pipeline: app-ci-windows
                timeout_seconds: 7200
                skip_without_agent:
                  os: windows
                  wait_seconds: "$(APPLICATION_WINDOWS_CI_WAIT_SECONDS)"
                  outputs:
                    APPLICATION_WINDOWS_CI_SKIPPED: "true"
                    APPLICATION_WINDOWS_CI_PAYLOAD: ""
                    CANDIDATE_GRADE_CAP: "B"
                    CANDIDATE_GRADE_CAP_REASON: windows-ci-skipped-without-agent
        """;

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly IPipelineCheckpointReuseService _checkpoints = Substitute.For<IPipelineCheckpointReuseService>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    // ── Start of the step (PipelineTriggerStepCoordinator) ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task NoWindowsAgentOnline_TheStepWaitsWithoutAChild_ForTheSweepToDecide()
    {
        var (coordinator, launcher) = Coordinator();
        var step = new PipelineStepRun { Id = 9, PipelineRunId = ParentRunId, StageName = "Windows CI", StepName = "Build the Windows head" };

        await coordinator.CreateTriggerStepAsync(
            ParentRunId, step, TriggerDefinition(), [], new HashSet<string>(), launcher, TestContext.Current.CancellationToken);

        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        Assert.NotNull(step.StartedAt);
        Assert.Null(step.TriggeredRunId);
        Assert.Null(step.SkippedReason);
        await _repo.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
        await launcher.DidNotReceiveWithAnyArgs().TriggerPreparedRunAsync(default!, default!, default, TestContext.Current.CancellationToken, default);
    }

    /// <summary>A Windows CI extends application-ci, a resumable role: its verified result of the source run is taken again,
    /// whether or not a Windows agent is online now.</summary>
    [Fact]
    public async Task AValidCheckpoint_IsReused_EvenWithoutAWindowsAgent()
    {
        var (coordinator, launcher) = Coordinator();
        _checkpoints.ReturnsForAll(Task.FromResult(true));
        var step = new PipelineStepRun { Id = 9, PipelineRunId = ParentRunId, StageName = "Windows CI", StepName = "Build the Windows head" };

        await coordinator.CreateTriggerStepAsync(
            ParentRunId, step, TriggerDefinition(), [], new HashSet<string>(), launcher, TestContext.Current.CancellationToken);

        Assert.Single(_checkpoints.ReceivedCalls());
        Assert.NotEqual(TaskExecutionStatus.Skipped, step.Status);
        Assert.Null(step.SkippedReason);
    }

    [Fact]
    public async Task AWindowsAgentOnline_TheChildIsLaunched_AsWithoutTheBlock()
    {
        var (coordinator, launcher) = Coordinator();
        _repo.HasOnlinePipelineRunnerAsync(OsType.Windows, OrganizationId, null, Arg.Any<CancellationToken>()).Returns(true);
        launcher.TriggerPreparedRunAsync(
                Arg.Any<PipelineRunPreparation>(), Arg.Any<Dictionary<string, string>>(),
                Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>(), Arg.Any<string>())
            .Returns(new PipelineRunDto { Id = ChildRunId });
        var step = new PipelineStepRun { Id = 9, PipelineRunId = ParentRunId, StageName = "Windows CI", StepName = "Build the Windows head" };

        await coordinator.CreateTriggerStepAsync(
            ParentRunId, step, TriggerDefinition(), [], new HashSet<string>(), launcher, TestContext.Current.CancellationToken);

        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        Assert.Equal(ChildRunId, step.TriggeredRunId);
        Assert.Null(step.OutputVariablesJson);
    }

    // ── Reconciliation sweep (PipelineTriggerReconcileService) ───────────────────────────────────────────────────────────

    [Fact]
    public async Task NoAgentOnlineForTheWait_TheStepIsSkippedFirst_SaysWhyOnTheRun_ThenTheChildIsCancelled()
    {
        var step = Waiting(agentOnline: false, claimed: false);
        _repo.TrySkipTriggerStepAsync(step.Id, ChildRunId, Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await SweepAsync(0, 60, 125);

        Received.InOrder(() =>
        {
            _repo.TrySkipTriggerStepAsync(
                step.Id, ChildRunId,
                Arg.Is<string?>(json => json!.Contains("\"CANDIDATE_GRADE_CAP\":\"B\"", StringComparison.Ordinal)),
                Arg.Is<string>(reason => Says(reason, "no Windows agent able to run pipelines was online for 125 s", "run #42")),
                Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
            _repo.AppendRunWarningsAsync(
                ParentRunId,
                Arg.Is<IReadOnlyCollection<string>>(warnings => Says(warnings.Single(), "no Windows agent able to run pipelines was online for 125 s", "run #42")),
                Arg.Any<CancellationToken>());
            _runService.CancelRunAsync(
                ChildRunId,
                Arg.Is<PipelineRunCancellation>(cancellation => cancellation.ToString().Contains("no agent of the required system was online", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
            _runService.AdvanceStageAsync(ParentRunId, "Windows CI", Arg.Any<CancellationToken>());
        });
        await _repo.DidNotReceiveWithAnyArgs().TryResolveTriggeredStepAsync(default, default, default, default, default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnAgentSeenAgainWithinTheWait_StartsTheAbsenceAgain()
    {
        var step = Waiting(agentOnline: false, claimed: false);

        await SweepAsync(0, 100);
        AgentOnline(true);
        await SweepAsync(110);
        AgentOnline(false);
        await SweepAsync(130, 240);

        await AssertNothingSkippedAsync(step);
    }

    /// <summary>W5: a sweep that fails before it has read the steps watched nothing, so the time around it is no absence of
    /// an agent: the watch starts again at the next reading.</summary>
    [Fact]
    public async Task ASweepThatFails_IsNotAnAbsenceOfAnAgent()
    {
        var step = Waiting(agentOnline: false, claimed: false);
        await SweepAsync(0);

        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns<Dictionary<int, PipelineStatus>>(_ => throw new InvalidOperationException("database gone"));
        foreach (var second in new[] { 60, 120 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => SweepAsync(second));
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [ChildRunId] = PipelineStatus.Running });
        await SweepAsync(180, 240);

        await AssertNothingSkippedAsync(step);

        await SweepAsync(305);

        await _repo.Received(1).TrySkipTriggerStepAsync(
            step.Id, ChildRunId, Arg.Any<string?>(),
            Arg.Is<string>(reason => Says(reason, "was online for 125 s")), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    /// <summary>W5: the steps with no child are read after the others; a failure between the two readings forgets them too.</summary>
    [Fact]
    public async Task ASweepThatFailsBeforeTheUnstartedSteps_IsNotAnAbsenceOfAnAgent()
    {
        var step = Waiting(agentOnline: false, claimed: false);
        step.TriggeredRunId = null;
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _unstarted = [step];
        await SweepAsync(0);

        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns<List<PipelineStepRun>>(_ => throw new InvalidOperationException("database gone"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SweepAsync(60));
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        await SweepAsync(125);

        await AssertNothingSkippedAsync(step);
    }

    [Theory]
    [InlineData(true, false)] // online, busy with other work: waited for as in v9, until the step's own timeout
    [InlineData(false, true)] // an agent picked the child, then went away: the child's own course decides, not this block
    public async Task AnAgentOnline_OrAChildAlreadyPicked_IsLeftAlone_HoweverLong(bool agentOnline, bool claimed)
    {
        var step = Waiting(agentOnline, claimed);

        await SweepAsync(0, 600, 3600);

        await AssertNothingSkippedAsync(step);
    }

    /// <summary>An agent that picks a task between the reading and the skip wins: the update refuses, and nothing is cancelled
    /// nor said.</summary>
    [Fact]
    public async Task ASkipThatComesTooLate_CancelsNothing_AndSaysNothing()
    {
        Waiting(agentOnline: false, claimed: false);

        await SweepAsync(0, 125);

        await _repo.ReceivedWithAnyArgs(1).TrySkipTriggerStepAsync(default, default, default, default!, default, TestContext.Current.CancellationToken);
        await _repo.DidNotReceiveWithAnyArgs().AppendRunWarningsAsync(default, default!, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AStepSkippedWithoutAChild_SaysThatNoneWasLaunched()
    {
        var step = Waiting(agentOnline: false, claimed: false);
        step.TriggeredRunId = null;
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _unstarted = [step];
        _repo.TrySkipTriggerStepAsync(step.Id, null, Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await SweepAsync(0, 60, 120);

        await _repo.Received(1).TrySkipTriggerStepAsync(
            step.Id, null, Arg.Any<string?>(),
            Arg.Is<string>(reason => Says(reason, "was online for 120 s", "pipeline 'app-ci-windows' was not launched")),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceiveWithAnyArgs().TryReleaseUnstartedTriggerStepAsync(default, default, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AChildLeftBehindByASkip_IsCancelled_AndOneThatCannotBeDoesNotStopTheOthers()
    {
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetAbandonedSkippedChildrenAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new AbandonedSkippedChild(601, ParentRunId, "Windows CI", "Build the Windows head"),
            new AbandonedSkippedChild(ChildRunId, ParentRunId, "Windows CI", "Build the Windows head")
        ]);
        _repo.GetRunNumbersAsync(Arg.Any<IEnumerable<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [ParentRunId] = 41 });
        _runService.CancelRunAsync(601, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new InvalidOperationException("database gone"));

        await SweepAsync(0);

        await _runService.Received(1).CancelRunAsync(ChildRunId, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(ParentRunId, "Windows CI", Arg.Any<CancellationToken>());
    }

    private async Task AssertNothingSkippedAsync(PipelineStepRun step)
    {
        await _repo.DidNotReceiveWithAnyArgs().TrySkipTriggerStepAsync(default, default, default, default!, default, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
    }

    private static bool Says(string stored, params string[] facts) =>
        stored.Length <= 1000 && StoredProblem.TryRead(stored, out var problem)
        && facts.All(fact => problem.English.Contains(fact, StringComparison.Ordinal));

    // ── The real transition, on an in-memory context ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheTransition_EndsOnlyARunningStep_Skipped_AndItsOutputsReachTheStagesAfterIt()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.PipelineStepRuns.Add(new PipelineStepRun
        {
            Id = 1,
            PipelineRunId = ParentRunId,
            StageName = "Windows CI",
            StepName = "Build the Windows head",
            Status = TaskExecutionStatus.Running,
            TriggeredRunId = ChildRunId,
            Order = 3
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());
        const string outputs = "{\"APPLICATION_WINDOWS_CI_PAYLOAD\":\"\",\"APPLICATION_WINDOWS_CI_SKIPPED\":\"true\"}";
        var reason = PipelineProblem.Of(
            PipelineProblemCodes.TriggerSkippedChildCancelled, "skipped for lack of agent", ("step", "Build the Windows head")).ToStored();

        Assert.True(await repository.TrySkipTriggerStepAsync(1, ChildRunId, outputs, reason, clock.GetUtcNow().UtcDateTime, TestContext.Current.CancellationToken));
        Assert.False(await repository.TrySkipTriggerStepAsync(1, ChildRunId, outputs, "again", clock.GetUtcNow().UtcDateTime, TestContext.Current.CancellationToken));

        var stored = await db.PipelineStepRuns.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TaskExecutionStatus.Skipped, stored.Status);
        Assert.Equal(reason, stored.SkippedReason);
        var published = Assert.Single(await repository.GetSuccessfulStepOutputsAsync(ParentRunId, TestContext.Current.CancellationToken));
        Assert.Equal(outputs, published.OutputVariablesJson);
        Assert.False(await repository.HasAnyFailedStepInRunAsync(ParentRunId, TestContext.Current.CancellationToken));
    }

    /// <summary>W1: a step that succeeded, then was skipped by its condition when the run was replayed, keeps the outputs of
    /// its first execution in the database; the stages after it must not read them.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Condition not met: eq(variables['X'], 'true')")]
    public async Task AStepSkippedByItsCondition_PublishesNothing_EvenWithTheOutputsOfAnEarlierExecution(string? reason)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.PipelineStepRuns.AddRange(
            new PipelineStepRun
            {
                Id = 1,
                PipelineRunId = ParentRunId,
                StageName = "Verdict",
                StepName = "Conditional",
                Order = 1,
                Status = TaskExecutionStatus.Skipped,
                SkippedReason = reason,
                OutputVariablesJson = "{\"STALE\":\"1\"}"
            },
            new PipelineStepRun
            {
                Id = 2,
                PipelineRunId = ParentRunId,
                StageName = "Verdict",
                StepName = "Done",
                Order = 2,
                Status = TaskExecutionStatus.Success,
                OutputVariablesJson = "{\"FRESH\":\"1\"}"
            });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());

        var published = await repository.GetSuccessfulStepOutputsAsync(ParentRunId, TestContext.Current.CancellationToken);

        Assert.Equal("Done", Assert.Single(published).StepName);
    }

    [Fact]
    public async Task AChildIsClaimed_OnceOneOfItsTasksLeftPending()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.Tasks.Add(new ServerTask { Id = 1, ServerId = 6, PipelineRunId = ChildRunId, Status = TaskExecutionStatus.Pending, Name = "clone" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());

        Assert.False(await repository.HasRunClaimedAgentWorkAsync(ChildRunId, TestContext.Current.CancellationToken));

        (await db.Tasks.SingleAsync(TestContext.Current.CancellationToken)).Status = TaskExecutionStatus.Assigned;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.True(await repository.HasRunClaimedAgentWorkAsync(ChildRunId, TestContext.Current.CancellationToken));
    }

    // ── Validation ───────────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("os: macos", "skip_without_agent.os must be linux or windows")]
    [InlineData("os: windows\n  wait_seconds: \"0\"", "skip_without_agent.wait_seconds must be a whole number")]
    [InlineData("os: windows\n  wait_seconds: \"ten\"", "skip_without_agent.wait_seconds must be a whole number")]
    public void AnInvalidBlock_IsRefusedWithItsReason(string block, string reason)
    {
        var errors = new List<string>();
        var step = YamlParsingHelper.Deserializer.Deserialize<PipelineStepDefinition>(
            $"name: t\ntype: trigger\npipeline: c\nskip_without_agent:\n  {block}\n")!;

        PipelineTriggerAgentWait.Validate(errors, step, "stage 's'");

        Assert.Contains(errors, error => error.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"600\"", 600)]
    [InlineData("\"$(WAIT)\"", 45)]
    [InlineData("\"$(MISSING)\"", PipelineTriggerAgentWaitDefinition.DefaultWaitSeconds)]
    [InlineData("\"\"", PipelineTriggerAgentWaitDefinition.DefaultWaitSeconds)]
    public void TheWait_IsReadFromTheRunVariables_ElseTheDefault(string written, int expected)
    {
        var step = YamlParsingHelper.Deserializer.Deserialize<PipelineStepDefinition>(
            $"name: t\ntype: trigger\npipeline: c\nskip_without_agent:\n  os: windows\n  wait_seconds: {written}\n")!;

        var errors = new List<string>();
        PipelineTriggerAgentWait.Validate(errors, step, "stage 's'");
        Assert.Empty(errors);
        Assert.Equal(expected, PipelineTriggerAgentWait.ResolveWaitSeconds(step.SkipWithoutAgent!, new Dictionary<string, string> { ["WAIT"] = "45" }));
    }

    // ── Doubles ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    private static PipelineStepDefinition TriggerDefinition() =>
        YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>("stages:\n" + WindowsCiStep)!.Stages[0].Steps[0];

    private (PipelineTriggerStepCoordinator Coordinator, IPipelineChildRunLauncher Launcher) Coordinator()
    {
        var preparations = Substitute.For<IPipelineRunPreparationService>();
        var parameters = Substitute.For<IPipelineRunParameterResolver>();
        var authz = Substitute.For<IResourceAuthorizationService>();
        var parentPipeline = new Pipeline { Id = 77, Name = "app-candidate", ProjectId = ProjectId };
        var childPipeline = new Pipeline { Id = 78, Name = "app-ci-windows", ProjectId = ProjectId, CreatedByUsername = "admin" };
        _repo.GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = ParentRunId, PipelineId = parentPipeline.Id, Pipeline = parentPipeline });
        _repo.GetPipelineProjectIdAsync(parentPipeline, Arg.Any<CancellationToken>()).Returns(ProjectId);
        _repo.GetPipelineOrganizationIdAsync(parentPipeline.Id, Arg.Any<CancellationToken>()).Returns(OrganizationId);
        _repo.FindPipelineByNameAndProjectAsync("app-ci-windows", ProjectId, Arg.Any<CancellationToken>()).Returns(childPipeline);
        preparations.PrepareRunAsync(
                childPipeline.Id, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineRunPreparation { PipelineId = childPipeline.Id, YamlSnapshot = "name: app-ci-windows", TargetServerIds = [] });
        parameters.ResolveRunParametersAsync(
                Arg.Any<PipelineRunPreparation>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<PipelineRunPreparation>(0));
        authz.HasPermissionAsync(
                Arg.Any<string>(), Arg.Any<ResourceType>(), Arg.Any<int>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var coordinator = new PipelineTriggerStepCoordinator(
            _repo, Substitute.For<IPipelineGitService>(), preparations, parameters, _checkpoints, authz,
            Substitute.For<IAuditService>(), Substitute.For<IPipelineSetupServerRepository>(),
            new FakeTimeProvider(), NullLogger<PipelineTriggerStepCoordinator>.Instance);
        return (coordinator, Substitute.For<IPipelineChildRunLauncher>());
    }

    private PipelineStepRun Waiting(bool agentOnline, bool claimed)
    {
        var step = new PipelineStepRun
        {
            Id = 9,
            PipelineRunId = ParentRunId,
            StageName = "Windows CI",
            StepName = "Build the Windows head",
            Status = TaskExecutionStatus.Running,
            TriggeredRunId = ChildRunId,
            StartedAt = _clock.GetUtcNow().UtcDateTime.AddMinutes(-3)
        };
        var parentPipeline = new Pipeline { Id = 77, Name = "app-candidate", ProjectId = ProjectId };
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [ChildRunId] = PipelineStatus.Running });
        _repo.GetRunNumbersAsync(Arg.Any<IEnumerable<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [ParentRunId] = 41, [ChildRunId] = 42 });
        _repo.GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = ParentRunId,
            PipelineId = parentPipeline.Id,
            Pipeline = parentPipeline,
            ResolvedVariablesJson = "{\"APPLICATION_WINDOWS_CI_WAIT_SECONDS\":\"120\"}",
            YamlSnapshot = "name: app-candidate\nstages:\n" + WindowsCiStep
        });
        _repo.GetPipelineOrganizationIdAsync(parentPipeline.Id, Arg.Any<CancellationToken>()).Returns(OrganizationId);
        AgentOnline(agentOnline);
        _repo.HasRunClaimedAgentWorkAsync(ChildRunId, Arg.Any<CancellationToken>()).Returns(claimed);
        return step;
    }

    // ---------------------------------------------------------------- an agent away for a planned reboot of its machine

    private readonly IServerRebootProgressReader _reboots = Substitute.For<IServerRebootProgressReader>();

    [Fact]
    public async Task The_time_an_agent_is_away_for_a_planned_reboot_does_not_count_in_its_absence()
    {
        var step = Waiting(agentOnline: false, claimed: false);
        _repo.FindAbsentPipelineRunnerIdsAsync(OsType.Windows, OrganizationId, null, Arg.Any<CancellationToken>()).Returns([31]);
        var rebooting = true;
        _reboots.IsAnyAwayForPlannedRebootAsync(Arg.Is<IReadOnlyCollection<int>>(ids => ids.SequenceEqual(new[] { 31 })), Arg.Any<CancellationToken>())
            .Returns(_ => rebooting);

        await SweepAsync(0, 60, 125, 300);
        await AssertNothingSkippedAsync(step);

        // The reboot is over and the agent is still not there: the two minutes start now.
        rebooting = false;
        await SweepAsync(310, 400);
        await AssertNothingSkippedAsync(step);
        await SweepAsync(431);
        await _repo.Received(1).TrySkipTriggerStepAsync(
            9, ChildRunId, Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    private void AgentOnline(bool online) =>
        _repo.HasOnlinePipelineRunnerAsync(OsType.Windows, OrganizationId, null, Arg.Any<CancellationToken>()).Returns(online);

    private List<PipelineStepRun> _unstarted = [];
    private PipelineTriggerReconcileService? _sweep;
    private readonly DateTimeOffset _start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    /// <summary>One pass of the sweep at each of <paramref name="seconds"/> after the test began, by one service as in
    /// production.</summary>
    private async Task SweepAsync(params int[] seconds)
    {
        _sweep ??= Sweep();
        foreach (var second in seconds)
        {
            _clock.SetUtcNow(_start.AddSeconds(second));
            await _sweep.ReconcileAsync(TestContext.Current.CancellationToken);
        }
    }

    private PipelineTriggerReconcileService Sweep()
    {
        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(IPipelineRepository)).Returns(_repo);
        sp.GetService(typeof(IServerRebootProgressReader)).Returns(_reboots);
        sp.GetService(typeof(IPipelineRunService)).Returns(_runService);
        sp.GetService(typeof(IPipelineApprovalService)).Returns(Substitute.For<IPipelineApprovalService>());
        sp.GetService(typeof(IPipelineRunDefinitionParser)).Returns(
            new PipelineRunDefinitionParser(NullLogger<PipelineRunDefinitionParser>.Instance));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetStalledCancellationRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetStuckRunningRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetUnstartedTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(_ => _unstarted);
        _repo.GetUnstartedTriggerStepsInEndedRunsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetExpiredPendingApprovalIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>()).Returns([]);
        return new PipelineTriggerReconcileService(
            scopeFactory, new RecordingLogger<PipelineTriggerReconcileService>(),
            Options.Create(new BackgroundServicesOptions()), _clock, leaderLease: LeaderLeaseDouble.Leader());
    }
}
