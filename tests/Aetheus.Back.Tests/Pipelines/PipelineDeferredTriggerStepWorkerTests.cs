// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// R-4: what the background worker does with a trigger step whose start did not finish. A refusal of the business fails the
/// step with its reason; anything else (a database error, a timeout) fails nothing at once: the child an earlier attempt
/// created is linked, else the step stays recorded as starting so the recovery sweep replays it, up to a bound.
/// </summary>
public sealed class PipelineDeferredTriggerStepWorkerTests
{
    private const int RunId = 4410;
    private const int StepRunId = 8801;

    private readonly IPipelineTriggerStepCoordinator _coordinator = Substitute.For<IPipelineTriggerStepCoordinator>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly RecordingLogger<PipelineDeferredFirstDispatch> _logs = new();

    private static PipelineDeferredTriggerStep Step(int stepRunId = StepRunId) => new(
        RunId, stepRunId, "Orchestrate", new PipelineStepDefinition { Name = "child", Type = "trigger", Pipeline = "p" },
        new Dictionary<string, string>(), [], "alice", false);

    private IServiceScopeFactory Scopes() => new ServiceCollection()
        .AddSingleton(_coordinator)
        .AddSingleton(Substitute.For<IPipelineRunLauncher>())
        .AddSingleton(_runService)
        .AddSingleton<IPostgresLeaderLease>(LeaderLeaseDouble.Leader())
        .AddScoped<IAuditActor, AuditActor>()
        .BuildServiceProvider()
        .GetRequiredService<IServiceScopeFactory>();

    private PipelineDeferredFirstDispatch Worker(IServiceScopeFactory? scopes = null, ILogger<PipelineDeferredFirstDispatch>? logger = null) =>
        new(scopes ?? Scopes(), Substitute.For<IHostApplicationLifetime>(), logger ?? _logs);

    [Fact]
    public async Task AStartThatSettlesTheStep_AdvancesItsStage()
    {
        _coordinator.StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(true);
        var worker = Worker();

        worker.StartTriggerStep(Step());
        await worker.WhenIdleAsync();

        await _runService.Received(1).AdvanceStageAsync(RunId, "Orchestrate", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ABusinessRefusal_FailsTheStepWithItsReasonAndAdvances()
    {
        _coordinator.StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new BadRequestException("child refused"));
        _coordinator.FailDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(true);
        var worker = Worker();

        worker.StartTriggerStep(Step());
        await worker.WhenIdleAsync();

        await _coordinator.Received(1).FailDeferredTriggerStepAsync(
            Arg.Any<PipelineDeferredTriggerStep>(), Arg.Is<string>(reason => reason.Contains("child refused")), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(RunId, "Orchestrate", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATransientError_WhenAnEarlierAttemptCreatedTheChild_LinksItAndFailsNothing()
    {
        _coordinator.StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new IOException("connection reset"));
        _coordinator.TryLinkStartedChildAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(true);
        var worker = Worker();

        worker.StartTriggerStep(Step());
        await worker.WhenIdleAsync();

        await _coordinator.Received(1).TryLinkStartedChildAsync(Arg.Any<PipelineDeferredTriggerStep>(), Arg.Any<CancellationToken>());
        await _coordinator.DidNotReceiveWithAnyArgs().FailDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken);
        await _runService.DidNotReceiveWithAnyArgs().AdvanceStageAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ATransientError_WithNoChildCreated_LeavesTheStepRecordedForTheSweepUntilTheBound()
    {
        _coordinator.StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new IOException("connection reset"));
        _coordinator.TryLinkStartedChildAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(false);
        _coordinator.FailDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(true);
        var worker = Worker();

        // The sweep releases the step and the scheduler hands it to the worker again: each replay is one more attempt.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            worker.StartTriggerStep(Step());
            await worker.WhenIdleAsync();
            await _coordinator.DidNotReceiveWithAnyArgs().FailDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken);
        }

        worker.StartTriggerStep(Step());
        await worker.WhenIdleAsync();

        // The third failed attempt ends the step as failed, with the reason, and its stage advances.
        await _coordinator.Received(1).FailDeferredTriggerStepAsync(
            Arg.Any<PipelineDeferredTriggerStep>(), Arg.Is<string>(reason => reason.Contains("connection reset")), Arg.Any<CancellationToken>());
        await _runService.Received(1).AdvanceStageAsync(RunId, "Orchestrate", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailureThatEscapesTheStart_DoesNotLeaveADeadQueueThatSwallowsTheNextStepsOfTheRun()
    {
        var scopes = Scopes();
        var logger = new ThrowsOnFirstEntryLogger();
        _coordinator.StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(false);
        var worker = Worker(new FailsOnFirstScopeFactory(scopes), logger);

        // The scope cannot be created and the logger that reports it fails too: nothing the start handles remains to catch it.
        worker.StartTriggerStep(Step());
        await worker.WhenIdleAsync();
        await _coordinator.DidNotReceiveWithAnyArgs().StartDeferredTriggerStepAsync(default!, default!, TestContext.Current.CancellationToken);

        // A later step of the same run must get a drain of its own, not sit in the queue the failed drain left.
        worker.StartTriggerStep(Step(StepRunId + 1));
        await worker.WhenIdleAsync();

        await _coordinator.Received(1).StartDeferredTriggerStepAsync(
            Arg.Is<PipelineDeferredTriggerStep>(step => step.StepRunId == StepRunId + 1),
            Arg.Any<IPipelineChildRunLauncher>(), Arg.Any<CancellationToken>());
    }

    private sealed class FailsOnFirstScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _calls;

        public IServiceScope CreateScope() =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("no scope") : inner.CreateScope();
    }

    private sealed class ThrowsOnFirstEntryLogger : ILogger<PipelineDeferredFirstDispatch>
    {
        private int _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Interlocked.Increment(ref _entries) == 1) throw new InvalidOperationException("the logger failed");
        }
    }
}
