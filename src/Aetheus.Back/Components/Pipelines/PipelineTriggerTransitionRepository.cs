// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>Owns the atomic Running-to-terminal transition for trigger steps, and reads how far their child has got.</summary>
internal sealed class PipelineTriggerTransitionRepository(AppDbContext db)
{
    internal async Task<bool> TryResolveAsync(
        int stepId,
        TaskExecutionStatus status,
        int exitCode,
        string? outputVariablesJson,
        string? failureCode,
        string? failureReason,
        DateTime completedAt,
        CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var updated = await db.PipelineStepRuns
                .Where(step => step.Id == stepId && step.Status == TaskExecutionStatus.Running)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(step => step.Status, status)
                        .SetProperty(step => step.ExitCode, exitCode)
                        .SetProperty(step => step.OutputVariablesJson, outputVariablesJson)
                        .SetProperty(step => step.FailureCode, failureCode)
                        .SetProperty(step => step.FailureReason, failureReason)
                        .SetProperty(step => step.CompletedAt, completedAt),
                    ct)
                .ConfigureAwait(false);
            return updated == 1;
        }

        var tracked = await db.PipelineStepRuns
            .FirstOrDefaultAsync(
                step => step.Id == stepId && step.Status == TaskExecutionStatus.Running,
                ct)
            .ConfigureAwait(false);
        if (tracked is null)
            return false;
        tracked.Status = status;
        tracked.ExitCode = exitCode;
        tracked.OutputVariablesJson = outputVariablesJson;
        tracked.FailureCode = failureCode;
        tracked.FailureReason = failureReason;
        tracked.CompletedAt = completedAt;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The reverse of a Timeout written by <see cref="TryResolveAsync"/>: the step waits on its child again, with
    /// none of the timeout's fields. Only a trigger step still Timeout moves.</summary>
    internal async Task<bool> TryReopenTimedOutAsync(int stepId, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var updated = await db.PipelineStepRuns
                .Where(step => step.Id == stepId && step.TriggeredRunId != null && step.Status == TaskExecutionStatus.Timeout)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(step => step.Status, TaskExecutionStatus.Running)
                        .SetProperty(step => step.ExitCode, (int?)null)
                        .SetProperty(step => step.FailureCode, (string?)null)
                        .SetProperty(step => step.FailureReason, (string?)null)
                        .SetProperty(step => step.CompletedAt, (DateTime?)null),
                    ct)
                .ConfigureAwait(false);
            return updated == 1;
        }

        var tracked = await db.PipelineStepRuns
            .FirstOrDefaultAsync(
                step => step.Id == stepId && step.TriggeredRunId != null && step.Status == TaskExecutionStatus.Timeout,
                ct)
            .ConfigureAwait(false);
        if (tracked is null)
            return false;
        tracked.Status = TaskExecutionStatus.Running;
        tracked.ExitCode = null;
        tracked.FailureCode = null;
        tracked.FailureReason = null;
        tracked.CompletedAt = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal async Task<TriggeredChildStart> GetChildStartAsync(int childRunId, DateTime now, CancellationToken ct)
    {
        var runIds = new HashSet<int> { childRunId };
        List<int> frontier = [childRunId];
        while (frontier.Count > 0)
        {
            var parents = frontier;
            var children = await db.PipelineStepRuns.AsNoTracking()
                .Where(step => parents.Contains(step.PipelineRunId) && step.TriggeredRunId != null)
                .Select(step => step.TriggeredRunId!.Value)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);
            frontier = children.FindAll(runIds.Add);
        }

        var tasks = db.Tasks.AsNoTracking()
            .Where(task => task.PipelineRunId != null && runIds.Contains(task.PipelineRunId.Value) && !task.IsDeferredCleanup);
        var firstHanded = await tasks
            .Where(task => task.PipelineStepRun != null && !task.PipelineStepRun.IsSystem)
            .MinAsync(task => task.AssignedAt, ct).ConfigureAwait(false);
        if (firstHanded is { } first)
            return new TriggeredChildStart(
                first,
                AwaitedAPlaceUntil: null,
                TriggeredChildWait.Since(
                    first,
                    await tasks.Select(task => new TriggeredChildTask(
                            task.ServerId, task.CreatedAt, task.AssignedAt, task.CompletedAt, task.Server.AgentSessionLeaseExpiresAt))
                        .ToListAsync(ct).ConfigureAwait(false),
                    now));

        // The polling lease tells when the agent last asked for work: an agent that restarts during the wait does not turn
        // the hours already spent behind another run into a timeout.
        var leases = await tasks.Where(task => task.Status == TaskExecutionStatus.Pending)
            .Select(task => task.Server.AgentSessionLeaseExpiresAt)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        if (leases.Count > 0)
            return new TriggeredChildStart(null, leases.Max());
        // Nothing queued: prepared, and its first stage not dispatched yet.
        return new TriggeredChildStart(null, await tasks.AnyAsync(task => task.AssignedAt != null, ct).ConfigureAwait(false) ? now : null);
    }

    /// <summary>skip_without_agent: the step ends Skipped with its reason and its declared outputs, only while it is still
    /// Running with that child run (or none) and no task of the child has left Pending: a child's completion, a child linked
    /// meanwhile and an agent picking a task all win over the skip, in the one statement that would write it.</summary>
    internal async Task<bool> TrySkipAsync(
        int stepId, int? childRunId, string? outputVariablesJson, string reason, DateTime completedAt, CancellationToken ct)
    {
        var skippable = db.PipelineStepRuns
            .Where(step => step.Id == stepId
                && step.Status == TaskExecutionStatus.Running
                && step.TriggeredRunId == childRunId
                && (childRunId == null
                    || !db.Tasks.Any(task => task.PipelineRunId == childRunId && task.Status != TaskExecutionStatus.Pending)));
        if (db.Database.IsRelational())
        {
            var updated = await skippable
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(step => step.Status, TaskExecutionStatus.Skipped)
                        .SetProperty(step => step.ExitCode, 0)
                        .SetProperty(step => step.OutputVariablesJson, outputVariablesJson)
                        .SetProperty(step => step.SkippedReason, reason)
                        .SetProperty(step => step.CompletedAt, completedAt),
                    ct)
                .ConfigureAwait(false);
            return updated == 1;
        }

        var tracked = await skippable.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (tracked is null)
            return false;
        tracked.Status = TaskExecutionStatus.Skipped;
        tracked.ExitCode = 0;
        tracked.OutputVariablesJson = outputVariablesJson;
        tracked.SkippedReason = reason;
        tracked.CompletedAt = completedAt;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The runs still active whose trigger step is Skipped, without a cancellation request: the engine stopped, or
    /// the cancellation failed, between the skip and the request. One that was requested is the stalled-cancellation
    /// sweep's.</summary>
    internal async Task<List<AbandonedSkippedChild>> GetAbandonedSkippedChildrenAsync(CancellationToken ct) =>
        await (from run in db.PipelineRuns.AsNoTracking()
               where (run.Status == PipelineStatus.Running || run.Status == PipelineStatus.Pending
                      || run.Status == PipelineStatus.WaitingForApproval || run.Status == PipelineStatus.AwaitingResume)
                   && (run.AdditionalVariablesJson == null
                       || !run.AdditionalVariablesJson.Contains(PipelineRunHelpers.CancellationRequestedVariable))
               join step in db.PipelineStepRuns.AsNoTracking() on run.Id equals step.TriggeredRunId
               where step.Status == TaskExecutionStatus.Skipped
               orderby run.Id
               select new AbandonedSkippedChild(run.Id, step.PipelineRunId, step.StageName, step.StepName))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The Running runs that nothing takes on after a skip for lack of agent: no step is left Pending for the
    /// scheduler recovery to find (GetStalledSchedulableRunIdsAsync), none is under way, and no task will report. A pending
    /// deferred cleanup is no work in flight: it waits for the run to end.</summary>
    internal async Task<List<int>> GetRunsLeftAfterAgentSkipAsync(CancellationToken ct) =>
        await db.PipelineRuns.AsNoTracking()
            .Where(run => run.Status == PipelineStatus.Running
                && run.StepRuns.Any(step => step.Status == TaskExecutionStatus.Skipped && step.SkippedReason != null
                    && (step.SkippedReason.Contains(PipelineProblemCodes.TriggerSkippedWithoutAgent)
                        || step.SkippedReason.Contains(PipelineProblemCodes.TriggerSkippedChildCancelled)))
                && !run.StepRuns.Any(step => step.Status == TaskExecutionStatus.Pending
                    || step.Status == TaskExecutionStatus.Assigned || step.Status == TaskExecutionStatus.Running)
                && !run.Tasks.Any(task => (task.Status == TaskExecutionStatus.Pending && !task.IsDeferredCleanup)
                    || task.Status == TaskExecutionStatus.Assigned || task.Status == TaskExecutionStatus.Running))
            .OrderBy(run => run.Id)
            .Select(run => run.Id)
            .ToListAsync(ct).ConfigureAwait(false);
}
