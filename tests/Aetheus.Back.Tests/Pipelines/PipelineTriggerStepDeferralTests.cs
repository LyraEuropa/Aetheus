// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// R-4: with the deferral available, the dispatching pass (the completion request of an agent) only records a trigger step
/// as starting a child (Running, no child, no task) and hands the work to the background; the background half then does
/// what the inline path did, for a step that still waits for its start and no other.
/// </summary>
public sealed class PipelineTriggerStepDeferralTests
{
    private const int ParentRunId = 1118;
    private const int StepRunId = 9510;
    private const string Stage = "Orchestrate";

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineDeferredFirstDispatch _deferred = Substitute.For<IPipelineDeferredFirstDispatch>();
    private readonly IPipelineChildRunLauncher _launcher = Substitute.For<IPipelineChildRunLauncher>();
    private readonly IAuditActor _actor = Substitute.For<IAuditActor>();
    private readonly IDbTransactionScope _transaction = Substitute.For<IDbTransactionScope>();
    private readonly IHttpContextAccessor _http = Substitute.For<IHttpContextAccessor>();
    private readonly RecordingLogger<PipelineTriggerStepCoordinator> _logs = new();
    private readonly PipelineTriggerStepCoordinator _sut;

    public PipelineTriggerStepDeferralTests()
    {
        _sut = new PipelineTriggerStepCoordinator(
            _repo, Substitute.For<IPipelineGitService>(), Substitute.For<IPipelineRunPreparationService>(),
            Substitute.For<IPipelineRunParameterResolver>(), Substitute.For<IPipelineCheckpointReuseService>(),
            Substitute.For<IResourceAuthorizationService>(), Substitute.For<IAuditService>(),
            Substitute.For<IPipelineSetupServerRepository>(), new FakeTimeProvider(),
            _logs, _deferred, _actor, _transaction, _http);
    }

    /// <summary>The slot every pass that may hand a step to the background holds (a task completion, a manual launch's
    /// deferred dispatch), taken here as that pass takes it.</summary>
    private static async Task<IDisposable> HoldTheRunLockAsync() =>
        await RunAdvanceLock.Shared.AcquireAsync(ParentRunId, TestContext.Current.CancellationToken);

    private static PipelineStepRun Step(TaskExecutionStatus status = TaskExecutionStatus.Pending, int? triggeredRunId = null) => new()
    {
        Id = StepRunId,
        PipelineRunId = ParentRunId,
        StageName = Stage,
        StepName = "child1",
        Status = status,
        TriggeredRunId = triggeredRunId,
    };

    private static PipelineStepDefinition Definition() => new() { Name = "child1", Type = "trigger", Pipeline = "some-child" };

    private static PipelineDeferredTriggerStep Deferred(bool cancellationRequestedWhenRecorded = false) => new(
        ParentRunId, StepRunId, Stage, Definition(), new Dictionary<string, string>(), [], null, cancellationRequestedWhenRecorded);

    [Fact]
    public async Task TheDispatchingPass_RecordsTheStepRunningAndPreparesNothing()
    {
        using var held = await HoldTheRunLockAsync();
        var step = Step();
        var legVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["WORKSPACE"] = "/w" };

        await _sut.CreateTriggerStepAsync(
            ParentRunId, step, Definition(), legVars, new HashSet<string> { "SECRET" }, _launcher, CancellationToken.None);

        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        Assert.NotNull(step.StartedAt);
        Assert.Null(step.TriggeredRunId);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        _deferred.Received(1).StartTriggerStep(Arg.Is<PipelineDeferredTriggerStep>(recorded =>
            recorded.RunId == ParentRunId && recorded.StepRunId == StepRunId && recorded.StageName == Stage
            && recorded.LegVariables["workspace"] == "/w" && recorded.SecretKeys.Contains("SECRET")));
        // Not one read of the target or of the parent run: that is what moved to the background.
        await _repo.DidNotReceive().GetPipelineRunWithPipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _launcher.DidNotReceiveWithAnyArgs().TriggerPreparedRunAsync(default!, default, default, TestContext.Current.CancellationToken, default);
    }

    [Fact]
    public async Task ADeferredStartOfAStepNoLongerWaiting_DoesNothing()
    {
        foreach (var step in new[]
                 {
                     Step(TaskExecutionStatus.Cancelled),
                     Step(TaskExecutionStatus.Pending),
                     Step(TaskExecutionStatus.Running, triggeredRunId: 77),
                 })
        {
            _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);

            Assert.False(await _sut.StartDeferredTriggerStepAsync(Deferred(), _launcher, CancellationToken.None));
        }

        await _repo.DidNotReceive().GetPipelineRunWithPipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADeferredStartInARunThatEnded_CancelsTheStepInsteadOfStartingAChild()
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [ParentRunId] = PipelineStatus.Failed });

        var settled = await _sut.StartDeferredTriggerStepAsync(Deferred(), _launcher, CancellationToken.None);

        Assert.False(settled);
        Assert.Equal(TaskExecutionStatus.Cancelled, step.Status);
        Assert.NotNull(step.CompletedAt);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, TaskExecutionStatus.Cancelled)]
    // A stage that runs after a cancellation (always(), rollback) was recorded with the cancellation already requested:
    // its step is started, not cancelled (here it reaches the target lookup, which fails the step as in the test below).
    [InlineData(true, TaskExecutionStatus.Failed)]
    public async Task ADeferredStartAfterACancellationRequest_CancelsTheStepOnlyWhenTheCancellationCameAfterTheRecord(
        bool requestedWhenRecorded, TaskExecutionStatus expected)
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [ParentRunId] = PipelineStatus.Running });
        _repo.IsRunCancellationRequestedAsync(ParentRunId, Arg.Any<CancellationToken>()).Returns(true);
        _repo.GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>()).Returns((PipelineRun?)null);

        var settled = await _sut.StartDeferredTriggerStepAsync(
            Deferred(requestedWhenRecorded), _launcher, TestContext.Current.CancellationToken);

        // Both end the step, so the stage must advance either way.
        Assert.True(settled);
        Assert.Equal(expected, step.Status);
    }

    [Fact]
    public async Task ADeferredStartThatCannotResolveItsTarget_FailsTheStepAndTellsTheStageToAdvance()
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [ParentRunId] = PipelineStatus.Running });
        // The parent run is not found: the inline path fails the step with the reason, and so does this one.
        _repo.GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>()).Returns((PipelineRun?)null);

        var settled = await _sut.StartDeferredTriggerStepAsync(Deferred(), _launcher, CancellationToken.None);

        Assert.True(settled);
        Assert.Equal(TaskExecutionStatus.Failed, step.Status);
        Assert.Contains("project-owned", step.FailureReason);
        await _repo.Received().AppendRunWarningsAsync(ParentRunId, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailingAStartThatThrew_RecordsTheReasonOnTheStepAndTheRun()
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);

        var settled = await _sut.FailDeferredTriggerStepAsync(Deferred(), "connection reset", CancellationToken.None);

        Assert.True(settled);
        Assert.Equal(TaskExecutionStatus.Failed, step.Status);
        Assert.Contains("connection reset", step.FailureReason);
        await _repo.Received().AppendRunWarningsAsync(ParentRunId, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InsideATransaction_TheChildIsPreparedInlineBecauseTheWorkerCouldNotReadTheUncommittedRecord()
    {
        // An automated launch (webhook) runs its whole first dispatch inside one transaction: a worker reading the step
        // from its own connection would find nothing, and the step would wait for the sweep.
        using var held = await HoldTheRunLockAsync();
        _transaction.InTransaction.Returns(true);
        var step = Step();

        await _sut.CreateTriggerStepAsync(
            ParentRunId, step, Definition(), new Dictionary<string, string>(), new HashSet<string>(), _launcher, TestContext.Current.CancellationToken);

        _deferred.DidNotReceiveWithAnyArgs().StartTriggerStep(default!);
        // The inline path read the parent run (here it does not exist, so it failed the step with the reason).
        await _repo.Received().GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>());
        Assert.Equal(TaskExecutionStatus.Failed, step.Status);
    }

    [Fact]
    public async Task WithoutTheParentsAdvanceLock_TheChildIsPreparedInlineBecauseAWorkerCouldSettleTheStepBesideThisPass()
    {
        var step = Step();

        await _sut.CreateTriggerStepAsync(
            ParentRunId, step, Definition(), new Dictionary<string, string>(), new HashSet<string>(), _launcher, TestContext.Current.CancellationToken);

        _deferred.DidNotReceiveWithAnyArgs().StartTriggerStep(default!);
        await _repo.Received().GetPipelineRunWithPipelineAsync(ParentRunId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, "alice", "alice")]
    [InlineData("bob", "alice", "bob")]
    [InlineData(null, null, null)]
    public async Task TheStartIsRecordedForWhoCausedIt_TheScopesActorElseTheRequestsUser(
        string? actor, string? requestUser, string? expected)
    {
        using var held = await HoldTheRunLockAsync();
        _actor.Username.Returns(actor);
        _http.HttpContext.Returns(requestUser is null
            ? null
            : new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, requestUser)], "test"))
            });

        await _sut.CreateTriggerStepAsync(
            ParentRunId, Step(), Definition(), new Dictionary<string, string>(), new HashSet<string>(), _launcher, TestContext.Current.CancellationToken);

        _deferred.Received(1).StartTriggerStep(Arg.Is<PipelineDeferredTriggerStep>(recorded => recorded.InitiatedBy == expected));
    }

    [Fact]
    public async Task ADeferredStartLeftAlone_SaysWhy()
    {
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns((PipelineStepRun?)null);
        Assert.False(await _sut.StartDeferredTriggerStepAsync(Deferred(), _launcher, TestContext.Current.CancellationToken));

        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(Step(TaskExecutionStatus.Running, triggeredRunId: 77));
        Assert.False(await _sut.StartDeferredTriggerStepAsync(Deferred(), _launcher, TestContext.Current.CancellationToken));

        var said = _logs.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Message).ToList();
        Assert.Contains(said, message => message.Contains("not in the database", StringComparison.Ordinal));
        Assert.Contains(said, message => message.Contains("child run 77", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChildAnEarlierAttemptCreated_IsLinkedToTheStepAndNeverStartedAgain()
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);
        _repo.FindChildRunIdByIdempotencyKeyAsync(ParentRunId, $"trigger-step:{ParentRunId}:{StepRunId}", Arg.Any<CancellationToken>())
            .Returns(2001);

        Assert.True(await _sut.TryLinkStartedChildAsync(Deferred(), TestContext.Current.CancellationToken));

        Assert.Equal(2001, step.TriggeredRunId);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenNoChildWasCreated_NothingIsLinkedAndTheStepKeepsWaitingForItsStart()
    {
        var step = Step(TaskExecutionStatus.Running);
        _repo.FindStepRunAsync(StepRunId, Arg.Any<CancellationToken>()).Returns(step);
        _repo.FindChildRunIdByIdempotencyKeyAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((int?)null);

        Assert.False(await _sut.TryLinkStartedChildAsync(Deferred(), TestContext.Current.CancellationToken));

        Assert.Null(step.TriggeredRunId);
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
