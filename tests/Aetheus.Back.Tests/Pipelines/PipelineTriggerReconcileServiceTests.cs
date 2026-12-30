// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Verifies reconciliation of terminal children into waiting trigger steps and failure of
/// stalled runs without in-flight work.</summary>
public class PipelineTriggerReconcileServiceTests
{
    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly IPipelineApprovalService _approvalService = Substitute.For<IPipelineApprovalService>();
    private readonly RecordingLogger<PipelineTriggerReconcileService> _logger = new();
    private readonly PipelineTriggerReconcileService _sut;

    public PipelineTriggerReconcileServiceTests()
    {
        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(IPipelineRepository)).Returns(_repo);
        sp.GetService(typeof(IPipelineRunService)).Returns(_runService);
        sp.GetService(typeof(IPipelineApprovalService)).Returns(_approvalService);
        sp.GetService(typeof(IPipelineRunDefinitionParser)).Returns(
            new PipelineRunDefinitionParser(Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunDefinitionParser>.Instance));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        // Default both sweeps to "nothing to do"; each test overrides the pass it exercises.
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetStalledCancellationRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetStuckRunningRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetUnstartedTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetUnstartedTriggerStepsInEndedRunsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetExpiredPendingApprovalIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([]);

        _sut = new PipelineTriggerReconcileService(
            scopeFactory,
            _logger,
            Options.Create(new BackgroundServicesOptions()),
            TimeProvider.System,
            leaderLease: LeaderLeaseDouble.Leader());
    }

    private static PipelineStepRun TriggerStep(int childRunId) => new()
    {
        Id = 5,
        PipelineRunId = 1,
        StageName = "orchestrate",
        StepName = "trigger-child",
        Status = TaskExecutionStatus.Running,
        TriggeredRunId = childRunId,
        StartedAt = DateTime.UtcNow.AddMinutes(-10)
    };

    [Fact]
    public async Task Pass1_ChildSucceeded_ResolvesStepToSuccessAndAdvances()
    {
        var step = TriggerStep(99);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = PipelineStatus.Success });
        _repo.GetSuccessfulStepOutputsAsync(99, Arg.Any<CancellationToken>()).Returns(
            new List<StepOutputProjection>
            {
                new("CI", "Build", "{\"CANDIDATE_VERSION\":\"c-source-123\"}")
            });
        _runService.ResolveCompletedTriggerStepAsync(
                step,
                PipelineStatus.Success,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            step,
            PipelineStatus.Success,
            Arg.Is<IReadOnlyDictionary<string, string>>(outputs =>
                outputs["CANDIDATE_VERSION"] == "c-source-123"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task R1_80_Pass1_ChildRejected_ResolvesAsTheLivePathDoes_WithWhatItFound()
    {
        var step = TriggerStep(99);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = PipelineStatus.Rejected });
        _repo.GetSuccessfulStepOutputsAsync(99, Arg.Any<CancellationToken>()).Returns(
            new List<StepOutputProjection>
            {
                new("Test V", "Test V integration", "{\"QA_CURRENT_INTEGRATION_GATE_STATUS\":\"1\"}")
            });

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            step,
            PipelineStatus.Rejected,
            Arg.Is<IReadOnlyDictionary<string, string>>(outputs =>
                outputs["QA_CURRENT_INTEGRATION_GATE_STATUS"] == "1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass1_ChildFailed_ResolvesStepToFailed()
    {
        var step = TriggerStep(99);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = PipelineStatus.Failed });

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            step,
            PipelineStatus.Failed,
            Arg.Is<IReadOnlyDictionary<string, string>>(outputs => outputs.Count == 0),
            Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().GetSuccessfulStepOutputsAsync(99, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass1_ChildRunMissing_FailsStepRatherThanHang()
    {
        var step = TriggerStep(99);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        // Child row gone (deleted/retention): no entry in the status map.
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus>());

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            step,
            PipelineStatus.Failed,
            Arg.Is<IReadOnlyDictionary<string, string>>(outputs => outputs.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass1b_StepRecordedAsStartingInARunThatEnded_IsCancelledWithoutAdvancingAnything()
    {
        // R-4: the worker that was to start the child was lost, then the run ended: no child will ever come, and the step
        // must stop showing as running. The run is over, so no stage advances and no run is re-driven.
        var step = TriggerStep(99);
        step.TriggeredRunId = null;
        _repo.GetUnstartedTriggerStepsInEndedRunsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        _repo.TryCancelUnstartedTriggerStepInEndedRunAsync(
                step.Id, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(1).TryCancelUnstartedTriggerStepInEndedRunAsync(
            step.Id, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceiveWithAnyArgs().ReconcileRunAsync(default, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().AdvanceStageAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Pass1b_StepRecordedAsStartingInARunStillRunning_IsReleasedAndTheRunRedriven()
    {
        var step = TriggerStep(99);
        step.TriggeredRunId = null;
        _repo.GetUnstartedTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([step]);
        _repo.TryReleaseUnstartedTriggerStepAsync(step.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ReconcileRunAsync(step.PipelineRunId, Arg.Any<CancellationToken>());
        await _repo.DidNotReceiveWithAnyArgs().TryCancelUnstartedTriggerStepInEndedRunAsync(default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Pass1_ChildStillRunningWithinGrace_LeavesStepUntouched()
    {
        var step = TriggerStep(99);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = PipelineStatus.Running });

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        // Child not terminal and within the hard ceiling → nothing resolved, no advance.
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        await _runService.DidNotReceive().ResolveCompletedTriggerStepAsync(
            Arg.Any<PipelineStepRun>(),
            Arg.Any<PipelineStatus>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<CancellationToken>());
    }

    // Nightly 3935: the trigger step « Build and test » (timeout_seconds 9000) waited 15 713 s on its child and the run
    // ended Success. Past its own timeout the step ends Timeout, the child is cancelled and the stage advances.
    [Fact]
    public async Task Pass1_ChildStillRunningPastTheStepTimeout_TimesOutTheStepAndCancelsTheChild()
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);
        _repo.TryResolveTriggeredStepAsync(
                step.Id, TaskExecutionStatus.Timeout, Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(1).TryResolveTriggeredStepAsync(
            step.Id, TaskExecutionStatus.Timeout, -1, Arg.Is<string?>(outputs => outputs == null),
            Arg.Is<string?>(code => code == null),
            Arg.Is<string?>(reason => reason!.Contains("timeout_seconds (9000 s)", StringComparison.Ordinal)),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).CancelRunAsync(
            99,
            Arg.Is<PipelineRunCancellation>(c => c.By == PipelineRunCancellation.SystemAuthor && c.Reason.Contains("9000 s", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(step.PipelineRunId, step.StageName, Arg.Any<CancellationToken>());
        await _runService.DidNotReceiveWithAnyArgs().ResolveCompletedTriggerStepAsync(default!, default, default!, TestContext.Current.CancellationToken);
    }

    // A written timeout_seconds: 300 is the step's own choice (template application-promotion-v1): it is applied like any
    // other value. Only an absent timeout_seconds leaves the step on the hard backstop.
    [Fact]
    public async Task Pass1_ChildStillRunningPastAWritten300sTimeout_TimesOutTheStep()
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 300", waitedSeconds: 15_713);
        _repo.TryResolveTriggeredStepAsync(
                step.Id, TaskExecutionStatus.Timeout, Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(1).TryResolveTriggeredStepAsync(
            step.Id, TaskExecutionStatus.Timeout, -1, Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<string?>(reason => reason!.Contains("timeout_seconds (300 s)", StringComparison.Ordinal)),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).CancelRunAsync(99, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(step.PipelineRunId, step.StageName, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass1_ChildCompletedFirst_TheTimeoutCancelsNothing()
    {
        // The child's completion resolved the step between the read and the transition: the transition is refused and
        // nothing is cancelled or advanced a second time.
        ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().AdvanceStageAsync(default, default!, TestContext.Current.CancellationToken);
    }

    // A matrix leg carries its leg in its name ("trigger-child [linux]"): its timeout is the one its definition declares
    // under the name without the suffix, and it is applied like any other.
    [Fact]
    public async Task Pass1_MatrixLegPastItsDeclaredTimeout_IsTimedOut()
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);
        step.StepName = "trigger-child [linux]";
        step.MatrixLeg = "linux";
        _repo.TryResolveTriggeredStepAsync(
                step.Id, TaskExecutionStatus.Timeout, Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(1).TryResolveTriggeredStepAsync(
            step.Id, TaskExecutionStatus.Timeout, -1, Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<string?>(reason => reason!.Contains("timeout_seconds (9000 s)", StringComparison.Ordinal)),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).CancelRunAsync(99, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(step.PipelineRunId, step.StageName, Arg.Any<CancellationToken>());
    }

    // The child's cancellation failed once (a transient database error): the sweep goes on with the other steps, the
    // step is not left ended on a child still running, and the next sweep times it out and cancels the child.
    [Fact]
    public async Task Pass1_ChildCancellationFailsOnce_TheSweepGoesOn_AndTheNextSweepTimesTheStepOut()
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);
        var other = TriggerStep(98);
        other.Id = 6;
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([step, other]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = PipelineStatus.Running, [98] = PipelineStatus.Success });
        _repo.TryResolveTriggeredStepAsync(
                step.Id, TaskExecutionStatus.Timeout, Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.TryReopenTimedOutTriggerStepAsync(step.Id, Arg.Any<CancellationToken>()).Returns(true);
        var cancelCalls = 0;
        _runService.CancelRunAsync(99, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++cancelCalls == 1
                ? Task.FromException<bool>(new InvalidOperationException("transient database error"))
                : Task.FromResult(true));

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        // The failed attempt gave the step back to the sweep, advanced nothing, and the other step was still mirrored.
        await _repo.Received(1).TryReopenTimedOutTriggerStepAsync(step.Id, Arg.Any<CancellationToken>());
        await _runService.DidNotReceiveWithAnyArgs().AdvanceStageAsync(default, default!, TestContext.Current.CancellationToken);
        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            other, PipelineStatus.Success, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(2).TryResolveTriggeredStepAsync(
            step.Id, TaskExecutionStatus.Timeout, -1, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runService.Received(2).CancelRunAsync(99, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(step.PipelineRunId, step.StageName, Arg.Any<CancellationToken>());
        await _repo.Received(1).TryReopenTimedOutTriggerStepAsync(step.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("timeout_seconds: 9000", 8_000)] // within its timeout
    [InlineData("", 15_713)] // writes no timeout: only the hard backstop applies, as before
    public async Task Pass1_ChildStillRunningWithoutAnExceededWrittenTimeout_LeavesTheStepWaiting(string timeoutLine, int waitedSeconds)
    {
        ParentWaiting(timeoutLine, waitedSeconds);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.DidNotReceiveWithAnyArgs().TryResolveTriggeredStepAsync(
            default, default, default, default, default, default, default, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().ResolveCompletedTriggerStepAsync(default!, default, default!, TestContext.Current.CancellationToken);
    }

    // D21-27: a server runs one pipeline run at a time. A candidate queued behind a nightly must not expire without having
    // run: the timeout counts from the first step handed to the child, and leaves out 6 h of wait for a place at most.
    [Theory]
    [InlineData(15_713, null)] // still waiting for a place
    [InlineData(30_000, null)] // past the 6 h backstop too, but 9000 s have not passed since the longest wait
    [InlineData(15_713, 8_000)] // handed its first step 8 000 s ago
    [InlineData(22_000, 8_000)] // same, past the 6 h backstop
    public async Task Pass1_ChildThatWaitsOrWaitedForAPlace_IsNotTimedOutOnThatWait(int waitedSeconds, int? handedSecondsAgo)
    {
        ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds);
        ChildStarted(handedSecondsAgo, polledSecondsAgo: 0);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.DidNotReceiveWithAnyArgs().TryResolveTriggeredStepAsync(
            default, default, default, default, default, default, default, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().ResolveCompletedTriggerStepAsync(default!, default, default!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(15_713, 9_100, 0)] // its own 9000 s have passed since its first step
    [InlineData(30_700, null, 0)] // the wait for a place is left out for 6 h, not for ever
    [InlineData(15_713, null, 9_100)] // the agent stopped polling 9 100 s ago: since then it waits for a machine
    [InlineData(15_713, null, null)] // no agent ever polled for it
    public async Task Pass1_ChildPastTheTimeoutOnceTheWaitForAPlaceIsLeftOut_TimesOutTheStep(
        int waitedSeconds, int? handedSecondsAgo, int? polledSecondsAgo)
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds);
        ChildStarted(handedSecondsAgo, polledSecondsAgo);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.Received(1).TryResolveTriggeredStepAsync(
            step.Id, TaskExecutionStatus.Timeout, -1, Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<string?>(reason => reason!.Contains("timeout_seconds (9000 s)", StringComparison.Ordinal)
                && reason.Contains("of wait for a place", StringComparison.Ordinal) == polledSecondsAgo.HasValue),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    // A child that had begun is held again between two of its steps (a deployment that keeps the server): that wait is not
    // its doing either.
    [Theory]
    [InlineData(6_800, false)] // 15 000 s since its first step, of which 8 200 s of work
    [InlineData(5_900, true)] // 9 100 s of work
    public async Task Pass1_ChildHeldAgainAfterItsFirstStep_IsTimedOutOnItsOwnWorkOnly(int waitedSinceFirstStep, bool timedOut)
    {
        ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);
        ChildStarted(handedSecondsAgo: 15_000, polledSecondsAgo: null, waitedSinceFirstStep);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.ReceivedWithAnyArgs(timedOut ? 1 : 0).TryResolveTriggeredStepAsync(
            default, default, default, default, default, default, default, TestContext.Current.CancellationToken);
    }

    // Without a timeout_seconds only the 6 h backstop applies: it leaves out the same wait.
    [Theory]
    [InlineData(30_000, false)]
    [InlineData(43_300, true)]
    public async Task Pass1_ChildQueuedWithoutAWrittenTimeout_ReachesTheBackstopOnlyPastTheLongestWait(int waitedSeconds, bool failed)
    {
        ParentWaiting(timeoutLine: "", waitedSeconds);
        ChildStarted(handedSecondsAgo: null, polledSecondsAgo: 0);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.ReceivedWithAnyArgs(failed ? 1 : 0).ResolveCompletedTriggerStepAsync(
            default!, default, default!, TestContext.Current.CancellationToken);
    }

    // The agent of the nightly's server restarts while the candidate is queued: the hours behind the nightly still do not count.
    [Fact]
    public async Task Pass1_AgentRestartingWhileTheChildWaitsForAPlace_DoesNotTimeOutTheStep()
    {
        ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713);
        ChildStarted(handedSecondsAgo: null, polledSecondsAgo: 300);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.DidNotReceiveWithAnyArgs().TryResolveTriggeredStepAsync(
            default, default, default, default, default, default, default, TestContext.Current.CancellationToken);
    }

    private void ChildStarted(int? handedSecondsAgo, int? polledSecondsAgo, int waitedSinceFirstStep = 0) =>
        _repo.GetTriggeredChildStartAsync(99, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new TriggeredChildStart(
                Ago(handedSecondsAgo), Ago(polledSecondsAgo), TimeSpan.FromSeconds(waitedSinceFirstStep)));

    private static DateTime? Ago(int? seconds) => seconds is { } value ? DateTime.UtcNow.AddSeconds(-value) : null;

    [Fact]
    public async Task Pass1_ChildSucceededAfterTheStepTimeout_IsMirroredAsBefore()
    {
        var step = ParentWaiting(timeoutLine: "timeout_seconds: 9000", waitedSeconds: 15_713, childStatus: PipelineStatus.Success);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResolveCompletedTriggerStepAsync(
            step, PipelineStatus.Success, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, TestContext.Current.CancellationToken);
    }

    // A parent run #1 whose trigger step (stage "orchestrate", step "trigger-child") has waited the given time on child
    // run #99, with the given timeout line in its captured definition.
    private PipelineStepRun ParentWaiting(string timeoutLine, int waitedSeconds, PipelineStatus childStatus = PipelineStatus.Running)
    {
        var step = TriggerStep(99);
        step.StartedAt = DateTime.UtcNow.AddSeconds(-waitedSeconds);
        _repo.GetStuckRunningTriggerStepsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([step]);
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [99] = childStatus });
        _repo.GetRunNumbersAsync(Arg.Any<IEnumerable<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [1] = 3935, [99] = 3936 });
        _repo.GetPipelineRunWithPipelineAsync(1, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = 1,
            Pipeline = new Pipeline { Name = "nightly" },
            YamlSnapshot = $"""
                name: nightly
                stages:
                  - name: orchestrate
                    steps:
                      - name: trigger-child
                        type: trigger
                        pipeline: aetheus-ci
                        {timeoutLine}
                """
        });
        return step;
    }

    [Fact]
    public async Task Pass2_StuckRun_ForceFailed()
    {
        _repo.GetStuckRunningRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([7]);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).FailStuckRunAsync(7, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass2_PendingStepsWithoutInflightWork_RedrivesScheduler()
    {
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([220]);

        await _sut.ReconcileAsync(CancellationToken.None);

        await _runService.Received(1).ReconcileRunAsync(220, Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().FailStuckRunAsync(220, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass2_RunWithRecordedWait_IsRedrivenAndLoggedAsAWaitNotAWarning()
    {
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([220]);
        _repo.GetPipelineRunWithPipelineAsync(220, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = 220, WaitingReason = "Stage 'deploy' waits for a free runner." });

        await _sut.ReconcileAsync(CancellationToken.None);

        await _runService.Received(1).ReconcileRunAsync(220, Arg.Any<CancellationToken>());
        var entry = Assert.Single(_logger.Entries, e => e.Message.Contains("220"));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information, entry.Level);
        Assert.Contains("Stage 'deploy' waits for a free runner.", entry.Message);
    }

    [Fact]
    public async Task Pass2_RunWithoutRecordedWait_IsRedrivenAndWarned()
    {
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([221]);
        _repo.GetPipelineRunWithPipelineAsync(221, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = 221, WaitingReason = null });

        await _sut.ReconcileAsync(CancellationToken.None);

        await _runService.Received(1).ReconcileRunAsync(221, Arg.Any<CancellationToken>());
        var entry = Assert.Single(_logger.Entries, e => e.Message.Contains("221"));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("no recorded wait", entry.Message);
    }

    [Fact]
    public async Task CancellationRecovery_NoInflightWork_ReappliesCancellation()
    {
        _repo.GetStalledCancellationRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([1524]);
        _runService.CancelRunAsync(1524, Arg.Is<PipelineRunCancellation>(c => c.By == PipelineRunCancellation.SystemAuthor), Arg.Any<CancellationToken>()).Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).CancelRunAsync(1524, Arg.Is<PipelineRunCancellation>(c => c.By == PipelineRunCancellation.SystemAuthor), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().FailStuckRunAsync(1524, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SchedulerRecovery_OneRunThrows_ContinuesWithOtherRuns()
    {
        _repo.GetStalledSchedulableRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([220, 221]);
        _runService.ReconcileRunAsync(220, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new BadRequestException("invalid recovery state"));

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ReconcileRunAsync(220, Arg.Any<CancellationToken>());
        await _runService.Received(1).ReconcileRunAsync(221, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StuckRunFinalization_OneRunThrows_ContinuesWithOtherRuns()
    {
        _repo.GetStuckRunningRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([7, 8]);
        _runService.FailStuckRunAsync(7, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("invalid terminal state"));

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).FailStuckRunAsync(7, Arg.Any<CancellationToken>());
        await _runService.Received(1).FailStuckRunAsync(8, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass4_ExpiredPendingApproval_AutoDecidedTimedOut()
    {
        _repo.GetExpiredPendingApprovalIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([42]);
        _approvalService.DecideApprovalAsync(42, Arg.Any<ApprovalDecisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineApprovalDto { Id = 42, PipelineRunId = 10, Status = ApprovalStatus.TimedOut });

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _approvalService.Received(1).DecideApprovalAsync(
            42,
            Arg.Is<ApprovalDecisionRequest>(r =>
                r.Decision == ApprovalStatus.TimedOut && !string.IsNullOrWhiteSpace(r.Comments)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass4_OneApprovalThrows_ContinuesWithOtherApprovals()
    {
        _repo.GetExpiredPendingApprovalIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([42, 43]);
        _approvalService.DecideApprovalAsync(42, Arg.Any<ApprovalDecisionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PipelineApprovalDto>>(_ => throw new InvalidOperationException("transient failure"));

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _approvalService.Received(1).DecideApprovalAsync(
            42, Arg.Any<ApprovalDecisionRequest>(), Arg.Any<CancellationToken>());
        await _approvalService.Received(1).DecideApprovalAsync(
            43, Arg.Any<ApprovalDecisionRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>R-39: a run waiting for a resume past its window is closed by the sweep, one run failing
    /// to close not stopping the next.</summary>
    [Fact]
    public async Task R39_ExpiredResumeWaits_AreClosed_OneFailureDoesNotStopTheNext()
    {
        _repo.GetExpiredResumeWaitRunIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([51, 52]);
        _runService.CloseExpiredResumeWaitAsync(51, Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("transient failure"));
        _runService.CloseExpiredResumeWaitAsync(52, Arg.Any<CancellationToken>()).Returns(true);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).CloseExpiredResumeWaitAsync(51, Arg.Any<CancellationToken>());
        await _runService.Received(1).CloseExpiredResumeWaitAsync(52, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconcile_NothingStuck_TouchesNothing()
    {
        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().ResolveCompletedTriggerStepAsync(
            Arg.Any<PipelineStepRun>(),
            Arg.Any<PipelineStatus>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().ReconcileRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().CancelRunAsync(Arg.Any<int>(), Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().FailStuckRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _approvalService.DidNotReceive().DecideApprovalAsync(
            Arg.Any<int>(), Arg.Any<ApprovalDecisionRequest>(), Arg.Any<CancellationToken>());
    }

    // --- Pass 6: approval decisions recorded but never applied to their run ---

    [Fact]
    public async Task ReconcileAsync_ApprovedRunNeverResumed_ReAppliesTheResume()
    {
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(2152, ApprovalStatus.Approved)]);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResumeAfterApprovalAsync(2152, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().TryTransitionPipelineRunStatusAsync(
            2152, PipelineStatus.WaitingForApproval, PipelineStatus.Failed, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ApprovalStatus.Rejected)]
    [InlineData(ApprovalStatus.TimedOut)]
    public async Task ReconcileAsync_RefusedRunNeverFailed_ReAppliesTheFailure(ApprovalStatus decision)
    {
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(2152, decision)]);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        // Re-applied through the run service, which also runs a refused confirmation's Rollback.
        await _runService.Received(1).ApplyRefusalAsync(2152, Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().ResumeAfterApprovalAsync(2152, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_RunWaitingWithNoApprovalAtAll_DecidesNothing()
    {
        // No recorded decision to re-apply, and inventing one would approve or fail a production
        // deployment on the sweep's own authority. It is logged and left to a human.
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(2152, null)]);

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.DidNotReceive().ResumeAfterApprovalAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().TryTransitionPipelineRunStatusAsync(
            Arg.Any<int>(), PipelineStatus.WaitingForApproval, PipelineStatus.Failed, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_OneStrandedRunThrowing_DoesNotStopTheNext()
    {
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(1, ApprovalStatus.Approved), new StrandedApprovalRun(2, ApprovalStatus.Approved)]);
        _runService.ResumeAfterApprovalAsync(1, Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("boom"));

        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(1).ResumeAfterApprovalAsync(2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_RunThatNeverLeavesTheStrandedState_StopsBeingRetried()
    {
        // Without a budget, a run whose resume keeps failing is retried on every tick forever, writing one
        // LogCritical per tick per run and changing nothing. Six sweeps, five attempts, then silence.
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(2152, ApprovalStatus.Approved)]);
        _runService.ResumeAfterApprovalAsync(2152, Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("still stranded"));

        for (var sweep = 0; sweep < 8; sweep++)
            await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(5).ResumeAfterApprovalAsync(2152, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_RunThatRecovers_KeepsAFullBudgetForALaterStranding()
    {
        // The budget is spent on consecutive failures, not on the run's lifetime: a run that gets acted on
        // without throwing forgets its count, so an unrelated stranding weeks later is not born exhausted.
        _repo.GetStrandedApprovalRunsAsync(Arg.Any<CancellationToken>())
            .Returns([new StrandedApprovalRun(2152, ApprovalStatus.Approved)]);

        for (var sweep = 0; sweep < 8; sweep++)
            await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        await _runService.Received(8).ResumeAfterApprovalAsync(2152, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EveryTick_ClosesApprovalsLeftPendingOnEndedRuns_BeforeExpiringAny()
    {
        // Reconciliation closes approvals for runs that ended outside the finalizer.
        await _sut.ReconcileAsync(TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            _repo.CloseApprovalsOfEndedRunsAsync(null, Arg.Any<DateTime>(), EndedRunApprovals.Reason, Arg.Any<CancellationToken>());
            _repo.GetExpiredPendingApprovalIdsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        });
    }
}
