// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>Owns the atomic Running-to-terminal transition for trigger steps.</summary>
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
}
