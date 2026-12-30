// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Monitoring;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

// Pipeline lifecycle queries: active-run checks, stuck-run reconcile (the run retention lives in
// PipelineRunRetentionRepository, the webhook/schedule trigger queries in PipelineAutoTriggerRepository,
// the approval queries in PipelineApprovalRepository).
internal sealed class PipelineLifecycleRepository(AppDbContext db, TimeProvider timeProvider)
{
    public async Task<bool> IsStepRetryEligibleAsync(
        int pipelineRunId,
        int stepRunId,
        CancellationToken ct = default)
    {
        var scannerKey = await db.Set<ServerTask>().AsNoTracking()
            .Where(task => task.PipelineRunId == pipelineRunId
                && task.PipelineStepRunId == stepRunId
                && task.Operation == OperationKind.PipelineRunScanner)
            .OrderByDescending(task => task.Id)
            .Select(task => task.Command)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (scannerKey is null) return true;

        var report = await db.AnalysisReports.AsNoTracking()
            .Where(item => item.PipelineRunId == pipelineRunId && item.ScannerKey == scannerKey)
            .OrderByDescending(item => item.Id)
            .Select(item => new { item.Status, item.ErrorMessage })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (report is null) return true;
        if (report.Status == AnalysisReportStatus.Unavailable)
            return ContainsTransientMarker(report.ErrorMessage);
        return report.Status == AnalysisReportStatus.Error && ContainsTransientMarker(report.ErrorMessage);
    }

    private static bool ContainsTransientMarker(string? message) =>
        message is not null && new[] { "network", "download", "registry", "temporar", "429", "502", "503", "504" }
            .Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    public async Task<bool> TryTransitionPipelineRunStatusAsync(
        int runId, PipelineStatus expectedStatus, PipelineStatus newStatus, CancellationToken ct = default)
    {
        var completedAt = newStatus.IsTerminal()
            ? timeProvider.GetUtcNow().UtcDateTime
            : (DateTime?)null;

        if (db.Database.IsRelational())
        {
            var rows = await db.PipelineRuns
                .Where(r => r.Id == runId && r.Status == expectedStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.Status, newStatus)
                    .SetProperty(r => r.CompletedAt, completedAt), ct)
                .ConfigureAwait(false);
            var tracked = db.ChangeTracker.Entries<PipelineRun>().FirstOrDefault(e => e.Entity.Id == runId);
            if (tracked is not null) tracked.State = EntityState.Detached;
            return rows == 1;
        }

        var run = await db.PipelineRuns
            .FirstOrDefaultAsync(r => r.Id == runId && r.Status == expectedStatus, ct)
            .ConfigureAwait(false);
        if (run is null) return false;
        run.Status = newStatus;
        run.CompletedAt = completedAt;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<int> ResetFailedStepRunsAsync(int runId, CancellationToken ct = default)
    {
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;

        // Failure finalization cancels the downstream tail. Reopen it with the failed step so a
        // partial retry cannot finalize green while required stages remain Cancelled. A skipped step is
        // reopened too: its condition is evaluated again against what the retry produces.
        var failedSteps = await db.PipelineStepRuns
            .Where(s => s.PipelineRunId == runId
                && (s.Status == TaskExecutionStatus.Failed
                    || s.Status == TaskExecutionStatus.Timeout
                    || s.Status == TaskExecutionStatus.Cancelled
                    || s.Status == TaskExecutionStatus.Skipped))
            .ToListAsync(ct).ConfigureAwait(false);

        // A stage whose artifacts could not be collected succeeded, so nothing above reopens it, and its
        // failed collection kept every retry from ending Success. It is replayed with the retry: the
        // artifact exists only once the stage has produced it again, the run's cleanup having taken the
        // workspace it was to be collected from.
        var uncollectedStages = await PipelineRunStatusRepository
            .GetStagesWithFailedCollectionAsync(db, runId, ct).ConfigureAwait(false);
        if (uncollectedStages.Count > 0)
            failedSteps.AddRange(await db.PipelineStepRuns
                .Where(s => s.PipelineRunId == runId
                    && uncollectedStages.Contains(s.StageName)
                    && s.Status == TaskExecutionStatus.Success)
                .ToListAsync(ct).ConfigureAwait(false));
        if (failedSteps.Count == 0) return 0;

        var run = await db.PipelineRuns.FindAsync([runId], ct).ConfigureAwait(false);
        failedSteps.AddRange(await ForgetAgentSkipsAsync(runId, run?.YamlSnapshot, failedSteps, ct).ConfigureAwait(false));
        ResetToPending(failedSteps.Concat(await GetPreparationToReplayAsync(runId, run?.YamlSnapshot, ct).ConfigureAwait(false)));

        if (run is not null)
        {
            run.Status = PipelineStatus.Running;
            run.CompletedAt = null;
            var variables = PipelineRunHelpers.DeserializeResolvedVariables(run.AdditionalVariablesJson);
            variables.Remove(PipelineRunHelpers.CancellationRequestedVariable);
            variables.Remove(PipelineRunHelpers.CancelledByVariable);
            variables.Remove(PipelineRunHelpers.CancellationReasonVariable);
            run.AdditionalVariablesJson = JsonSerializer.Serialize(variables);
            // R-22: a stage replayed with a fresh confirmation no longer carries its missed-confirmation warning.
            // A step skipped for lack of agent is decided again, so its warning goes too.
            run.WarningsJson = PipelineRunRetryWarnings.WithoutConfirmationOf(
                PipelineRunRetryWarnings.WithoutAgentSkips(run.WarningsJson), [.. failedSteps.Select(s => s.StageName).Distinct(StringComparer.OrdinalIgnoreCase)]);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
            await transaction.CommitUncancellableAsync(ct).ConfigureAwait(false);
        return failedSteps.Count;
    }

    /// <summary>R-65: a run an expired environment approval failed before anything it guards ran. It ended
    /// Failed with its remaining steps still pending and no step failed, cancelled or in flight (a skipped one is neither), so it can go on
    /// from the stage that waited.</summary>
    public async Task<bool> CanReopenAfterExpiredApprovalAsync(int runId, CancellationToken ct = default) =>
        await db.PipelineRuns.AnyAsync(r => r.Id == runId && r.Status == PipelineStatus.Failed, ct).ConfigureAwait(false)
        && await db.PipelineStepRuns.AnyAsync(s => s.PipelineRunId == runId && s.Status == TaskExecutionStatus.Pending, ct)
            .ConfigureAwait(false)
        && !await db.PipelineStepRuns.AnyAsync(s => s.PipelineRunId == runId
                && s.Status != TaskExecutionStatus.Pending && s.Status != TaskExecutionStatus.Success
                && s.Status != TaskExecutionStatus.Skipped, ct)
            .ConfigureAwait(false);

    /// <summary>R-65: approves the expired approval and reopens the run it failed, in one transaction: the approval
    /// goes from TimedOut to Approved with its approver, the run from Failed to Running, and its preparation is
    /// replayed like a retry's (the workspace of an ended run may have been reaped). The run's status moves first,
    /// conditionally, so two approvers at the same moment reopen it once. False when the run or the approval is no
    /// longer in that state; nothing is changed then.</summary>
    public async Task<bool> ReopenAfterExpiredApprovalAsync(
        int approvalId, int runId, DateTime resolvedAt, int? resolvedByUserId, string? comments, CancellationToken ct = default)
    {
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;
        if (!await CanReopenAfterExpiredApprovalAsync(runId, ct).ConfigureAwait(false)) return false;
        var approval = await db.PipelineApprovals
            .FirstOrDefaultAsync(a => a.Id == approvalId && a.PipelineRunId == runId && a.Status == ApprovalStatus.TimedOut, ct)
            .ConfigureAwait(false);
        if (approval is null) return false;
        if (!await TryTransitionPipelineRunStatusAsync(runId, PipelineStatus.Failed, PipelineStatus.Running, ct).ConfigureAwait(false))
            return false;

        approval.Status = ApprovalStatus.Approved;
        approval.ResolvedAt = resolvedAt;
        approval.ResolvedByUserId = resolvedByUserId;
        approval.Comments = comments;
        var yamlSnapshot = await db.PipelineRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.YamlSnapshot)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        ResetToPending(await GetPreparationToReplayAsync(runId, yamlSnapshot, ct).ConfigureAwait(false));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
            await transaction.CommitUncancellableAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Retries replay System:Prepare because an agent may have lost its workspace, and with it what the
    /// fresh workspace needs (see <see cref="GetWorkspaceStepsToReplayAsync"/>). User stages remain gated on
    /// preparation so the replayed steps have their sources. Empty when the run was never prepared.</summary>
    private async Task<List<PipelineStepRun>> GetPreparationToReplayAsync(int runId, string? yamlSnapshot, CancellationToken ct)
    {
        var prepareSteps = await db.PipelineStepRuns
            .Where(s => s.PipelineRunId == runId
                && s.IsSystem
                && s.StageName == PipelineRunHelpers.SystemPrepareStage
                && s.Status == TaskExecutionStatus.Success)
            .ToListAsync(ct).ConfigureAwait(false);
        if (prepareSteps.Count == 0) return prepareSteps;
        prepareSteps.AddRange(await GetWorkspaceStepsToReplayAsync(runId, yamlSnapshot, ct).ConfigureAwait(false));
        return prepareSteps;
    }

    private static void ResetToPending(IEnumerable<PipelineStepRun> steps)
    {
        foreach (var step in steps)
        {
            step.Status = TaskExecutionStatus.Pending;
            step.ExitCode = null;
            step.FailureCode = null;
            step.FailureReason = null;
            step.StartedAt = null;
            step.CompletedAt = null;
            // The evidence of a previous skip goes with it: the condition is evaluated again.
            step.SkippedCondition = null;
            step.SkippedConditionVariablesJson = null;
            step.SkippedReason = null;
        }
    }

    /// <summary>skip_without_agent: the retry decides again whether the steps skipped for lack of agent run, so nothing of
    /// their skip may stay: their outputs, and the link to their cancelled child, whose idempotency key is released so a new
    /// child is launched instead of finding that one. The steps that already succeeded after reading those outputs (a security
    /// told that the Windows CI did not run, a verdict capped for it, the step that names the cap for the release:
    /// <see cref="PipelineAgentSkipConsumers"/>) are forgotten the same way and returned, to be replayed.</summary>
    private async Task<List<PipelineStepRun>> ForgetAgentSkipsAsync(
        int runId, string? yamlSnapshot, IEnumerable<PipelineStepRun> resetSteps, CancellationToken ct)
    {
        var skipped = resetSteps.Where(step => step.Status == TaskExecutionStatus.Skipped
            && PipelineAgentSkipConsumers.IsAgentSkip(step.SkippedReason)).ToList();
        if (skipped.Count == 0) return [];
        var succeeded = await db.PipelineStepRuns
            .Where(step => step.PipelineRunId == runId && step.Status == TaskExecutionStatus.Success && !step.IsSystem)
            .ToListAsync(ct).ConfigureAwait(false);
        var replayed = PipelineAgentSkipConsumers.Of(yamlSnapshot, skipped, succeeded.Except(resetSteps));

        var forgotten = skipped.Concat(replayed).ToList();
        var childIds = forgotten.Where(step => step.TriggeredRunId != null).Select(step => step.TriggeredRunId!.Value).ToList();
        foreach (var child in await db.PipelineRuns.Where(run => childIds.Contains(run.Id)).ToListAsync(ct).ConfigureAwait(false))
            child.IdempotencyKey = null;
        foreach (var step in forgotten)
        {
            step.OutputVariablesJson = null;
            step.TriggeredRunId = null;
        }
        return replayed;
    }

    /// <summary>Recette R-60: what a retry that replays System:Prepare must replay with it, since the preparation gives
    /// the run a fresh workspace. The succeeded steps of the stages that restore artifacts into the workspace (the
    /// candidate payload of a production deployment, read by its Deploy stage from the workspace alone), and the
    /// succeeded System:Cleanup, which removed the old workspace and must remove the new one when the retry ends.</summary>
    private async Task<List<PipelineStepRun>> GetWorkspaceStepsToReplayAsync(
        int runId, string? yamlSnapshot, CancellationToken ct)
    {
        var restoreStages = PipelineWorkspaceRestoreStages.Of(yamlSnapshot);
        return await db.PipelineStepRuns
            .Where(s => s.PipelineRunId == runId
                && s.Status == TaskExecutionStatus.Success
                && ((!s.IsSystem && restoreStages.Contains(s.StageName))
                    || (s.IsSystem && s.StageName == PipelineRunHelpers.SystemCleanupStage)))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>F3: the version of the release this run published, or null if it published none.
    /// An own-read over the shared <c>Releases</c> table (same pattern as
    /// <see cref="PipelineRunGradeAggregation"/>'s candidate-grade lookup) rather than a dependency on
    /// the Releases module, so <c>PipelineRunCompletedDownstreamHandler</c> can resolve an
    /// <c>on_success.release: latest</c> selector without Pipelines depending on Releases -
    /// <c>DependencyCycleAuditTests</c> refuses that edge (Releases already depends on Pipelines).</summary>
    public async Task<string?> FindPublishedReleaseVersionByRunIdAsync(int pipelineRunId, CancellationToken ct = default)
    {
        return await db.Releases
            .AsNoTracking()
            .Where(r => r.PipelineRunId == pipelineRunId)
            .Select(r => r.Version)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    // A trigger step waits on a child run and has NO
    // ServerTask, so TaskTimeoutService never sees it; if the child's completion event was lost (backend
    // restart, missed hook) the step hangs Running forever. The sweeper re-checks these; the age filter
    // keeps it from racing the normal event handler on freshly-dispatched triggers.
    public async Task<List<PipelineStepRun>> GetStuckRunningTriggerStepsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await db.PipelineStepRuns
            .AsNoTracking()
            .Where(s => s.Status == TaskExecutionStatus.Running
                        && s.TriggeredRunId != null
                        && s.StartedAt != null
                        && s.StartedAt < startedBefore)
            .ToListAsync(ct).ConfigureAwait(false);

    // R-4: a trigger step the dispatching pass recorded as starting a child (Running, no child, no task) waits for a
    // background worker. One that is old enough in a run still Running lost its worker (a restart between the answer and
    // the start): the sweep releases it back to Pending so the scheduler dispatches it again.
    private IQueryable<PipelineStepRun> UnstartedTriggerStepsInAnyRun(DateTime startedBefore) => db.PipelineStepRuns
        .Where(step => step.Status == TaskExecutionStatus.Running
                       && step.TriggeredRunId == null
                       && step.TaskId == null
                       && step.StartedAt != null
                       && step.StartedAt < startedBefore
                       && !db.Tasks.Any(task => task.PipelineStepRunId == step.Id));

    private IQueryable<PipelineStepRun> UnstartedTriggerSteps(DateTime startedBefore) =>
        UnstartedTriggerStepsInAnyRun(startedBefore).Where(step => step.PipelineRun.Status == PipelineStatus.Running);

    // In a run that has ended meanwhile nothing will ever start the child: the sweep cancels the step.
    private IQueryable<PipelineStepRun> UnstartedTriggerStepsInEndedRuns(DateTime startedBefore) =>
        UnstartedTriggerStepsInAnyRun(startedBefore).Where(step => PipelineStatusFacts.Terminal.Contains(step.PipelineRun.Status));

    public async Task<List<PipelineStepRun>> GetUnstartedTriggerStepsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await UnstartedTriggerSteps(startedBefore).AsNoTracking().OrderBy(step => step.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    public async Task<List<PipelineStepRun>> GetUnstartedTriggerStepsInEndedRunsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await UnstartedTriggerStepsInEndedRuns(startedBefore).AsNoTracking().OrderBy(step => step.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    public async Task<bool> TryCancelUnstartedTriggerStepInEndedRunAsync(
        int stepRunId, DateTime startedBefore, DateTime cancelledAt, CancellationToken ct = default)
    {
        var candidate = UnstartedTriggerStepsInEndedRuns(startedBefore).Where(step => step.Id == stepRunId);
        if (db.Database.IsRelational())
        {
            return await candidate.ExecuteUpdateAsync(set => set
                .SetProperty(step => step.Status, TaskExecutionStatus.Cancelled)
                .SetProperty(step => step.CompletedAt, (DateTime?)cancelledAt), ct).ConfigureAwait(false) > 0;
        }

        var step = await candidate.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (step is null) return false;
        step.Status = TaskExecutionStatus.Cancelled;
        step.CompletedAt = cancelledAt;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryReleaseUnstartedTriggerStepAsync(int stepRunId, DateTime startedBefore, CancellationToken ct = default)
    {
        var candidate = UnstartedTriggerSteps(startedBefore).Where(step => step.Id == stepRunId);
        if (db.Database.IsRelational())
        {
            // One statement that re-checks the whole condition: a worker that links the child meanwhile wins.
            return await candidate.ExecuteUpdateAsync(set => set
                .SetProperty(step => step.Status, TaskExecutionStatus.Pending)
                .SetProperty(step => step.StartedAt, (DateTime?)null), ct).ConfigureAwait(false) > 0;
        }

        var step = await candidate.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (step is null) return false;
        step.Status = TaskExecutionStatus.Pending;
        step.StartedAt = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DidStagesAllSucceedAsync(int runId, IReadOnlyCollection<string> stageNames, CancellationToken ct = default)
    {
        var statuses = await db.PipelineStepRuns
            .AsNoTracking()
            .Where(s => s.PipelineRunId == runId && stageNames.Contains(s.StageName))
            .Select(s => s.Status)
            .ToListAsync(ct).ConfigureAwait(false);
        return statuses.Count > 0 && statuses.All(status => status == TaskExecutionStatus.Success);
    }

    public async Task<List<int>> GetStalledSchedulableRunIdsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await db.PipelineRuns
            .AsNoTracking()
            .Where(r => r.Status == PipelineStatus.Running
                        && r.StartedAt < startedBefore
                        // At least one step still needs scheduling.
                        && r.StepRuns.Any(s => s.Status == TaskExecutionStatus.Pending)
                        // D21-28: a stage held for the reboot of its runner is woken by nothing else than this pass, even
                        // while a sibling stage of the run works elsewhere: that sibling's end may be hours away.
                        && ((r.WaitingReason != null && r.WaitingReason.Contains(ServerRebootProgress.WaitMarker))
                        // Nothing can produce the next normal completion callback.
                        || (!r.StepRuns.Any(s => s.Status == TaskExecutionStatus.Assigned
                                                || s.Status == TaskExecutionStatus.Running)
                        // Every workspace run owns a deferred cleanup task from the start. While it is
                        // merely Pending it cannot drive normal scheduling, so it must not hide a stalled
                        // run from recovery. Once assigned/running, however, its callback is in flight.
                        && !r.Tasks.Any(t => (t.Status == TaskExecutionStatus.Pending && !t.IsDeferredCleanup)
                                             || t.Status == TaskExecutionStatus.Assigned
                                             || t.Status == TaskExecutionStatus.Running))))
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    public async Task<List<int>> GetStalledCancellationRunIdsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await db.PipelineRuns
            .AsNoTracking()
            .Where(r => r.Status == PipelineStatus.Running
                        && r.StartedAt < startedBefore
                        && r.AdditionalVariablesJson.Contains(PipelineRunHelpers.CancellationRequestedVariable)
                        // A pending deferred cleanup is deliberately ignored: reapplying cancellation
                        // releases orphan Running steps, then the scheduler dispatches that cleanup.
                        && !r.Tasks.Any(t => (t.Status == TaskExecutionStatus.Pending && !t.IsDeferredCleanup)
                                             || t.Status == TaskExecutionStatus.Assigned
                                             || t.Status == TaskExecutionStatus.Running))
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    public async Task<List<int>> GetStuckRunningRunIdsAsync(DateTime startedBefore, CancellationToken ct = default)
        => await db.PipelineRuns
            .AsNoTracking()
            .Where(r => r.Status == PipelineStatus.Running
                        && r.StartedAt < startedBefore
                        // No task still in flight: every task is terminal, so nothing will drive the run.
                        && !r.Tasks.Any(t => t.Status == TaskExecutionStatus.Pending
                                             || t.Status == TaskExecutionStatus.Assigned
                                             || t.Status == TaskExecutionStatus.Running)
                        // Not legitimately waiting on a child pipeline (that case is the trigger-step sweep).
                        && !r.StepRuns.Any(s => s.Status == TaskExecutionStatus.Running && s.TriggeredRunId != null)
                        // Nor on the background start of a child (R-4): the sweep that releases such a step owns it.
                        && !r.StepRuns.Any(s => s.Status == TaskExecutionStatus.Running && s.TriggeredRunId == null
                                                && s.TaskId == null && !db.Tasks.Any(t => t.PipelineStepRunId == s.Id))
                        // Nor on an environment another run holds: that wait ends with the holder, whose
                        // own tasks time out if it dies (decision of 2026-10-02).
                        && !(r.WaitingReason != null && r.WaitingReason.Contains(PipelineEnvironmentLockGate.WaitMarker))
                        // D21-28: nor held for the reboot of its runner, bounded by ServerRebootProgress.
                        && !(r.WaitingReason != null && r.WaitingReason.Contains(ServerRebootProgress.WaitMarker))
                        // O-31 (option B): nor held for a reboot window. Its stuck delay counts from the end of the hold.
                        && !(r.HeldUntilUtc != null && r.HeldUntilUtc > startedBefore))
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Every run still in flight, whatever its pipeline. Feeds the agents' workspace reaper, so the
    /// set has to be complete: a run missing from it has its sources deleted underneath it.
    /// WaitingForApproval and AwaitingResume (R-39) count as in flight - such a run writes nothing for
    /// hours or days and still resumes, in the same workspace.
    /// </summary>
    public async Task<List<int>> GetAllActiveRunIdsAsync(CancellationToken ct = default)
    {
        return await db.PipelineRuns.AsNoTracking()
            .Where(run => run.Status == PipelineStatus.Running
                          || run.Status == PipelineStatus.Pending
                          || run.Status == PipelineStatus.WaitingForApproval
                          || run.Status == PipelineStatus.AwaitingResume)
            .Select(run => run.Id)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<PipelineRunDto>> GetActiveRunsAsync(
        List<int>? accessiblePipelineIds = null, int? projectId = null, int? serverId = null, CancellationToken ct = default)
    {
        var query = db.PipelineRuns.AsNoTracking()
            .Where(run => run.Status == PipelineStatus.Running
                || run.Status == PipelineStatus.Pending
                || run.Status == PipelineStatus.WaitingForApproval
                || run.Status == PipelineStatus.AwaitingResume);
        if (accessiblePipelineIds is not null)
            query = query.Where(run => accessiblePipelineIds.Contains(run.PipelineId));
        if (projectId.HasValue)
            query = query.Where(run => run.Pipeline.ProjectId == projectId.Value);
        if (serverId.HasValue)
            query = query.Where(run => run.StepRuns.Any(step => step.ServerId == serverId.Value));

        var runs = await query
            .OrderByDescending(run => run.StartedAt)
            .Take(100)
            .Select(PipelineRunDtoMapper.RunListProjection)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var hydrated = await PipelineAdvisorySteps.ApplyToListAsync(
            db, runs.Select(PipelineRunDtoMapper.HydrateListWarnings).ToList(), ct).ConfigureAwait(false);
        var graded = await PipelineRunGradeAggregation.ApplyAsync(db, hydrated, ct).ConfigureAwait(false);
        var linked = await PipelineRunRepositoryLinks.ApplyAsync(db, graded, ct).ConfigureAwait(false);
        return await PipelineRunDeployedReleases.ApplyAsync(db, linked, ct).ConfigureAwait(false);
    }

    public async Task<List<PipelineRunDto>> GetRecentRunsAsync(
        List<int>? accessiblePipelineIds = null, int? projectId = null, int? serverId = null,
        CancellationToken ct = default, int take = RecentRunsPage.Default)
    {
        var query = db.PipelineRuns.AsNoTracking().AsQueryable();
        if (accessiblePipelineIds is not null)
            query = query.Where(run => accessiblePipelineIds.Contains(run.PipelineId));
        if (projectId.HasValue)
            query = query.Where(run => run.Pipeline.ProjectId == projectId.Value);
        if (serverId.HasValue)
            query = query.Where(run => run.StepRuns.Any(step => step.ServerId == serverId.Value));

        var runIds = await GetRecentRunIdsAsync(query, Math.Clamp(take, 1, RecentRunsPage.Max), ct).ConfigureAwait(false);
        if (runIds.Count == 0) return [];

        var runs = await db.PipelineRuns.AsNoTracking()
            .Where(run => runIds.Contains(run.Id))
            .OrderByDescending(run => !PipelineStatusFacts.Terminal.Contains(run.Status))
            .ThenByDescending(run => PipelineStatusFacts.Terminal.Contains(run.Status) ? run.CompletedAt ?? run.StartedAt : run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(PipelineRunDtoMapper.RunSummaryProjection)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var hydrated = await PipelineAdvisorySteps.ApplyToListAsync(
            db, runs.Select(PipelineRunDtoMapper.HydrateListWarnings).ToList(), ct).ConfigureAwait(false);
        var graded = await PipelineRunGradeAggregation.ApplyAsync(db, hydrated, ct).ConfigureAwait(false);
        var linked = await PipelineRunRepositoryLinks.ApplyAsync(db, graded, ct).ConfigureAwait(false);
        return await PipelineRunDeployedReleases.ApplyAsync(db, linked, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The runs a recent-runs list shows (D23-1): every run not finished, however long ago it started (up to
    /// <see cref="RecentRunsPage.Max"/>), then the most recently finished ones up to <paramref name="take"/> in all.
    /// Ids only: the rows are projected once, afterwards.
    /// </summary>
    private static async Task<List<int>> GetRecentRunIdsAsync(IQueryable<PipelineRun> query, int take, CancellationToken ct)
    {
        var activeIds = await query
            .Where(run => !PipelineStatusFacts.Terminal.Contains(run.Status))
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(RecentRunsPage.Max)
            .Select(run => run.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (activeIds.Count >= take) return activeIds;

        var finishedIds = await query
            .Where(run => PipelineStatusFacts.Terminal.Contains(run.Status))
            .OrderByDescending(run => run.CompletedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(take - activeIds.Count)
            .Select(run => run.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. activeIds, .. finishedIds];
    }
}
