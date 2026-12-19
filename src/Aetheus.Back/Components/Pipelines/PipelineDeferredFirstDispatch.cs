// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// R-7: runs the first stage dispatch of a manually launched run after the launch answered. The dispatch
/// launches the child runs of a trigger step inside the request (each one prepares, checks and dispatches
/// its own first stage), which took 77 percent of the answer's time for a pipeline orchestrating three
/// children, and the person who clicked "Exécuter" saw nothing until it ended.
///
/// What it moves is the work, never a check: the dispatch applies the same approvals, environment checks and
/// server selection as before, and a failure ends the run Failed with the reason as a run warning (the run is
/// already on screen, so it cannot be an HTTP error any more). A dispatch the backend never finished (stopped
/// in the middle) leaves a Running run with pending steps and no work in flight, which the scheduler recovery
/// sweep re-drives after its grace.
///
/// R-4: the same deferral starts the child run of a trigger step after the agent's task completion answered
/// (<see cref="StartTriggerStep"/>): the completion records the step Running with no child, and the child is
/// prepared here, in the order the steps were dispatched, under the parent's advance lock.
/// </summary>
public interface IPipelineDeferredFirstDispatch
{
    /// <summary>Starts the first dispatch of <paramref name="runId"/> in the background and returns at once. Its audit
    /// entries name <paramref name="initiatedBy"/>, the person whose request launched the run (null: "system", as the
    /// audit names a request without a user).</summary>
    void Start(
        int runId, int pipelineId, PipelineYamlDefinition definition,
        Dictionary<string, string> resolvedVariables, HashSet<string> secretKeys, string? initiatedBy);

    /// <summary>R-4: starts, in the background and in call order per parent run, the child run of a trigger step the
    /// caller already persisted Running with no child. Returns at once.</summary>
    void StartTriggerStep(PipelineDeferredTriggerStep step);

    /// <summary>Completes once every dispatch started so far, and every one they started in turn, has ended (shutdown,
    /// and the tests that read its effect).</summary>
    Task WhenIdleAsync();
}

public sealed class PipelineDeferredFirstDispatch(
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime lifetime,
    ILogger<PipelineDeferredFirstDispatch> logger) : IPipelineDeferredFirstDispatch
{
    // A start that keeps throwing for a reason the sweep's replay does not cure ends as a failed step after this many tries.
    private const int MaxStartAttempts = 3;

    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly ConcurrentDictionary<int, int> _failedStarts = new();
    private readonly Lock _triggerGate = new();
    private readonly Dictionary<int, Queue<PipelineDeferredTriggerStep>> _triggerQueues = [];

    public void Start(
        int runId, int pipelineId, PipelineYamlDefinition definition,
        Dictionary<string, string> resolvedVariables, HashSet<string> secretKeys, string? initiatedBy) =>
        RunInBackground(() => DispatchAsync(runId, pipelineId, definition, resolvedVariables, secretKeys, initiatedBy));

    public void StartTriggerStep(PipelineDeferredTriggerStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        bool startDrain;
        lock (_triggerGate)
        {
            startDrain = !_triggerQueues.TryGetValue(step.RunId, out var queue);
            if (startDrain)
            {
                queue = new Queue<PipelineDeferredTriggerStep>();
                _triggerQueues[step.RunId] = queue;
            }

            queue!.Enqueue(step);
        }

        // One drain per parent run: its trigger steps start one after the other, in the order they were dispatched.
        if (startDrain)
            RunInBackground(() => DrainTriggerStepsAsync(step.RunId));
    }

    public async Task WhenIdleAsync()
    {
        while (true)
        {
            var pending = _running.Keys.Where(task => !task.IsCompleted).ToArray();
            if (pending.Length == 0) return;
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private void RunInBackground(Func<Task> work)
    {
        // Task.Run, not the request's flow: the request scope ends with the answer, the work brings its own.
        // The request's execution context does not flow either: it carries the HttpContext, which the work would
        // otherwise read (or not, once the request ended) depending on timing. Who the work acts for travels
        // explicitly, as initiatedBy.
        Task background;
        using (ExecutionContext.SuppressFlow())
            background = Task.Run(work);
        _running[background] = 0;
        _ = background.ContinueWith(
            finished => _running.TryRemove(finished, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task DispatchAsync(
        int runId, int pipelineId, PipelineYamlDefinition definition,
        Dictionary<string, string> resolvedVariables, HashSet<string> secretKeys, string? initiatedBy)
    {
        var ct = lifetime.ApplicationStopping;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            // The audit of this scope (the child runs the dispatch starts) names who clicked, as inside the click.
            // An audit actor only: the child launches are authorized against their pipeline's owner either way.
            if (!string.IsNullOrWhiteSpace(initiatedBy))
                scope.ServiceProvider.GetRequiredService<IAuditActor>().ActAs(initiatedBy);
            var launcher = scope.ServiceProvider.GetRequiredService<IPipelineRunLauncher>();
            // The same lock as an advancement and a cancellation of the run: until the first stage is dispatched,
            // a cancel must not interleave with the tasks it creates.
            using var runLock = await RunAdvanceLock.Shared.AcquireAsync(runId, ct).ConfigureAwait(false);
            await launcher.DispatchFirstStageAsync(runId, pipelineId, definition, resolvedVariables, secretKeys, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogWarning("First dispatch of run {RunId} interrupted by the shutdown; the recovery sweep re-drives it.", runId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mandatory catch: nobody awaits this task, and the failure to record it on the run is itself a failure.
            logger.LogCritical(ex, "First dispatch of run {RunId} failed and could not be recorded on the run", runId);
        }
    }

    private async Task DrainTriggerStepsAsync(int parentRunId)
    {
        var drained = false;
        try
        {
            while (true)
            {
                PipelineDeferredTriggerStep? next;
                lock (_triggerGate)
                {
                    // The queue leaves the map under the same lock that finds it empty: a step enqueued right after starts
                    // a new drain, one enqueued right before is seen here.
                    if (!_triggerQueues[parentRunId].TryDequeue(out next))
                    {
                        _triggerQueues.Remove(parentRunId);
                        drained = true;
                        return;
                    }
                }

                await StartTriggerStepAsync(next).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mandatory catch: nobody awaits this task. What escaped StartTriggerStepAsync (it handles its own failures, so a
            // failing logger or a broken scope factory) must not keep the queue: the steps left in it are Running with no
            // child, which the recovery sweep releases, and a later step of the run needs a drain of its own.
            logger.LogCritical(ex, "The background starts of the trigger steps of run {RunId} stopped", parentRunId);
        }
        finally
        {
            if (!drained)
                lock (_triggerGate)
                    _triggerQueues.Remove(parentRunId);
        }
    }

    private async Task StartTriggerStepAsync(PipelineDeferredTriggerStep step)
    {
        var ct = lifetime.ApplicationStopping;
        try
        {
            var settled = await RunLockedAsync(
                step, (coordinator, launcher, lockToken) => coordinator.StartDeferredTriggerStepAsync(step, launcher, lockToken), ct)
                .ConfigureAwait(false);
            _failedStarts.TryRemove(step.StepRunId, out _);
            if (settled) await AdvanceStageAsync(step, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Start of trigger step {StepRunId} of run {RunId} interrupted by the shutdown; the recovery sweep releases it.",
                step.StepRunId, step.RunId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mandatory catch: nobody awaits this task.
            logger.LogError(ex, "Start of trigger step {StepRunId} of run {RunId} failed", step.StepRunId, step.RunId);
            await SettleFailedStartAsync(step, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>What an exception that left a start unfinished does to the step. Before R-4 it unwound the completion request,
    /// the agent retried the completion, and the idempotency key found the child an earlier attempt had created; the same
    /// holds here. A refusal of the business (the child's own validation) fails the step with its reason. Anything else (a
    /// database error, a timeout) fails nothing: the child an earlier attempt created is linked when there is one, else the
    /// step stays Running with no child and the recovery sweep releases it and replays the start. A start that fails
    /// this way <see cref="MaxStartAttempts"/> times in a row ends as a failed step: a cause that does not pass would
    /// otherwise replay for ever.</summary>
    private async Task SettleFailedStartAsync(PipelineDeferredTriggerStep step, Exception error, CancellationToken ct)
    {
        try
        {
            if (error is BadRequestException or ConflictException or NotFoundException)
            {
                await FailAfterErrorAsync(step, error, ct).ConfigureAwait(false);
                return;
            }

            // A fresh scope: the one that failed may hold half-saved state.
            if (await RunLockedAsync(step, (coordinator, _, lockToken) => coordinator.TryLinkStartedChildAsync(step, lockToken), ct)
                    .ConfigureAwait(false))
            {
                _failedStarts.TryRemove(step.StepRunId, out _);
                return;
            }

            var attempts = _failedStarts.AddOrUpdate(step.StepRunId, 1, (_, tried) => tried + 1);
            if (attempts >= MaxStartAttempts)
            {
                _failedStarts.TryRemove(step.StepRunId, out _);
                await FailAfterErrorAsync(step, error, ct).ConfigureAwait(false);
                return;
            }

            logger.LogWarning(
                "Trigger step {StepRunId} of run {RunId} stays recorded as starting (attempt {Attempts} of {MaxAttempts}); the recovery sweep releases it and starts it again.",
                step.StepRunId, step.RunId, attempts, MaxStartAttempts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Settling the failed start of trigger step {StepRunId} of run {RunId} interrupted by the shutdown; the recovery sweep releases it.",
                step.StepRunId, step.RunId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogCritical(
                ex, "The failed start of trigger step {StepRunId} of run {RunId} could not be settled; the recovery sweep releases it",
                step.StepRunId, step.RunId);
        }
    }

    private async Task FailAfterErrorAsync(PipelineDeferredTriggerStep step, Exception error, CancellationToken ct)
    {
        try
        {
            var settled = await RunLockedAsync(
                step, (coordinator, _, lockToken) => coordinator.FailDeferredTriggerStepAsync(step, error.Message, lockToken), ct)
                .ConfigureAwait(false);
            if (settled) await AdvanceStageAsync(step, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            logger.LogCritical(
                ex, "Trigger step {StepRunId} of run {RunId} could not be failed after its start failed; the recovery sweep releases it",
                step.StepRunId, step.RunId);
        }
    }

    /// <summary>Runs <paramref name="work"/> in its own scope under the parent's advance lock: the same two locks as an
    /// advancement and a cancellation of that run, so a cancel never interleaves with the child being prepared.</summary>
    private async Task<bool> RunLockedAsync(
        PipelineDeferredTriggerStep step,
        Func<IPipelineTriggerStepCoordinator, IPipelineChildRunLauncher, CancellationToken, Task<bool>> work,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (!string.IsNullOrWhiteSpace(step.InitiatedBy))
            scope.ServiceProvider.GetRequiredService<IAuditActor>().ActAs(step.InitiatedBy);
        var coordinator = scope.ServiceProvider.GetRequiredService<IPipelineTriggerStepCoordinator>();
        var launcher = scope.ServiceProvider.GetRequiredService<IPipelineRunLauncher>();
        var settled = false;
        await scope.ServiceProvider.GetRequiredService<IPostgresLeaderLease>().RunSerializedAsync(
            $"pipeline-run-advance:{step.RunId}",
            async lockToken =>
            {
                using var runLock = await RunAdvanceLock.Shared.AcquireAsync(step.RunId, lockToken).ConfigureAwait(false);
                settled = await work(coordinator, launcher, lockToken).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return settled;
    }

    /// <summary>The step ended without waiting on a child (failed, or completed from a checkpoint): the parent's stage
    /// moves on exactly as when a child ends, through the one advancement every completion uses.</summary>
    private async Task AdvanceStageAsync(PipelineDeferredTriggerStep step, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (!string.IsNullOrWhiteSpace(step.InitiatedBy))
            scope.ServiceProvider.GetRequiredService<IAuditActor>().ActAs(step.InitiatedBy);
        await scope.ServiceProvider.GetRequiredService<IPipelineRunService>()
            .AdvanceStageAsync(step.RunId, step.StageName, ct).ConfigureAwait(false);
    }
}
