// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Security.Claims;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Pipelines;

public class PipelineApprovalService(
    IPipelineApprovalRepository repo,
    IPipelineRunLookupReader runs,
    IPipelineRunService runService,
    IHttpContextAccessor httpContextAccessor,
    IHubContext<PipelineHub> pipelineHub,
    IAuditService audit,
    ILogger<PipelineApprovalService> logger,
    TimeProvider timeProvider) : IPipelineApprovalService
{
    public async Task<List<PipelineApprovalDto>> GetApprovalsAsync(int runId, CancellationToken ct = default)
    {
        var approvals = await repo.GetApprovalsAsync(runId, ct).ConfigureAwait(false);
        var number = approvals.Count == 0 ? 0 : await repo.GetRunNumberAsync(runId, ct).ConfigureAwait(false);
        // R-34: what the run restores is shown with the approval that lets it deploy, with what is wrong with it.
        var deployed = approvals.Any(a => a.Status == ApprovalStatus.Pending)
            ? await runs.GetDeployedReleaseAsync(runId, includeAlreadyDeployed: true, ct).ConfigureAwait(false)
            : null;
        return approvals
            .Select(a => MapApprovalToDto(a, number) with { DeployedRelease = a.Status == ApprovalStatus.Pending ? deployed : null })
            .ToList();
    }

    public Task<List<PendingApprovalDto>> GetPendingApprovalsAsync(
        List<int>? accessiblePipelineIds, CancellationToken ct = default)
        => repo.GetPendingApprovalsAsync(accessiblePipelineIds, ct);

    public Task<PipelineApprovalScope?> GetApprovalScopeAsync(int approvalId, CancellationToken ct = default)
        => repo.GetApprovalScopeAsync(approvalId, ct);

    /// <summary>Approval decisions and expirations are audited with actor, target and outcome.
    /// Refused transitions return a specific status and reason.</summary>
    public async Task<PipelineApprovalDto> DecideApprovalAsync(
        int approvalId, ApprovalDecisionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await DecideAuditedAsync(approvalId, request.Decision,
            (approval, runNumber) => ApplyDecisionAsync(approvalId, approval, runNumber, request, ct), ct).ConfigureAwait(false);
    }

    public async Task<ExpiredApprovalRelaunch?> PlanExpiredRelaunchAsync(int approvalId, CancellationToken ct = default)
    {
        var approval = await repo.FindApprovalAsync(approvalId, ct).ConfigureAwait(false);
        if (approval?.Status != ApprovalStatus.TimedOut) return null;
        var runId = approval.PipelineRunId;
        if (!(await runs.GetRunStatusesByIdsAsync([runId], ct).ConfigureAwait(false)).TryGetValue(runId, out var status))
            return null;
        // R-39: a missed confirmation whose deployment was rolled back waits for a resume: resuming it is the relaunch.
        if (status == PipelineStatus.AwaitingResume)
            return await runService.GetRetryTargetServerIdsAsync(runId, ct).ConfigureAwait(false) is { } resumeTargets
                ? new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ResumeRun, runId, resumeTargets)
                : null;
        // Still settling the expiry (a confirmation's failure handlers running): nothing to relaunch yet.
        if (!status.IsTerminal()) return null;
        if (approval.Scope == ApprovalScope.Environment && status == PipelineStatus.Failed
            && await runService.CanReopenAfterExpiredApprovalAsync(runId, ct).ConfigureAwait(false))
            return new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, runId, null);
        var plan = await runService.PrepareRerunAsync(runId, RerunMode.SnapshotSameCommit, ct).ConfigureAwait(false);
        return plan is null
            ? null
            : new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.NewRun, runId, plan.Preparation.TargetServerIds, plan);
    }

    public async Task<PipelineApprovalDto> RelaunchExpiredAsync(
        int approvalId, ApprovalDecisionRequest request, ExpiredApprovalRelaunch relaunch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(relaunch);
        return await DecideAuditedAsync(approvalId, request.Decision,
            (approval, runNumber) => ApplyRelaunchAsync(approval, runNumber, request, relaunch, ct), ct).ConfigureAwait(false);
    }

    private async Task<PipelineApprovalDto> DecideAuditedAsync(
        int approvalId, ApprovalStatus decision, Func<PipelineApproval?, int, Task<DecisionOutcome>> apply, CancellationToken ct)
    {
        var approval = await repo.FindApprovalAsync(approvalId, ct).ConfigureAwait(false);
        DecisionOutcome outcome;
        try
        {
            var runNumber = approval is null ? 0 : await repo.GetRunNumberAsync(approval.PipelineRunId, ct).ConfigureAwait(false);
            outcome = await apply(approval, runNumber).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mandatory: an unexpected failure is a result of the click too, and the audit is where the
            // user looks for it. Recorded by type only (a message may carry run data the audit must not
            // keep), then rethrown untouched to ErrorHandlingMiddleware.
            await AuditAsync(approvalId, approval, decision, $"failed: {ex.GetType().Name}", ct).ConfigureAwait(false);
            throw;
        }

        await AuditAsync(approvalId, approval, decision, outcome.AuditResult, ct).ConfigureAwait(false);
        return outcome.Decided ?? throw outcome.Refusal!;
    }

    /// <summary>R-65: the approval of an expired approval relaunches what it held back, never answers "expired".
    /// An environment approval reopens its run, which goes on from the stage that waited; a rolled-back
    /// confirmation resumes its run (R-39), which asks the confirmation again once the new version is back; any
    /// other ended run is started again from its snapshot, once per approval (the key makes a second click land on
    /// the same new run).</summary>
    private async Task<DecisionOutcome> ApplyRelaunchAsync(
        PipelineApproval? approval, int runNumber, ApprovalDecisionRequest request, ExpiredApprovalRelaunch relaunch, CancellationToken ct)
    {
        if (request.Decision != ApprovalStatus.Approved)
            return DecisionOutcome.Refused(new BadRequestException("Only an approval relaunches an expired approval."));
        if (approval is null)
            return DecisionOutcome.Refused(new NotFoundException("The approval does not exist."));
        if (approval.Status != ApprovalStatus.TimedOut || approval.PipelineRunId != relaunch.RunId)
            return DecisionOutcome.Refused(new ConflictException(AlreadyDecided(approval, runNumber), ApprovalErrorCodes.AlreadyDecided));

        switch (relaunch.Kind)
        {
            case ExpiredApprovalRelaunchKind.ReopenRun:
                if (!await runService.ReopenAfterExpiredApprovalAsync(
                        approval.Id, relaunch.RunId, CurrentUserId(), request.Comments, ct).ConfigureAwait(false))
                    return DecisionOutcome.Refused(new ConflictException(
                        $"Run #{runNumber} changed while it was being reopened; open it to see where it stands."));
                var reopened = await repo.FindApprovalAsync(approval.Id, ct).ConfigureAwait(false) ?? approval;
                await NotifyResolvedAsync(reopened, "Approved", ct).ConfigureAwait(false);
                return DecisionOutcome.Applied(
                    MapApprovalToDto(reopened, runNumber) with { RelaunchedRunId = relaunch.RunId },
                    "approved after its expiry, run reopened at the stage that waited");
            case ExpiredApprovalRelaunchKind.ResumeRun:
                await runService.ResumeAwaitingRunAsync(relaunch.RunId, CurrentUserName(), ct).ConfigureAwait(false);
                return DecisionOutcome.Applied(
                    MapApprovalToDto(approval, runNumber) with { RelaunchedRunId = relaunch.RunId },
                    "approved after its expiry, run resumed");
            default:
                var plan = relaunch.Plan
                    ?? throw new InvalidOperationException("A new run is relaunched from a launch plan.");
                var run = await runService.TriggerPreparedRunAsync(plan.Preparation, plan.AdditionalVariables, plan.Parameters,
                    ct, idempotencyKey: $"approval-{approval.Id}-relaunch").ConfigureAwait(false);
                if (run is null)
                    return DecisionOutcome.Refused(new ConflictException(
                        $"Run #{runNumber} could not be started again; its pipeline no longer exists."));
                return DecisionOutcome.Applied(
                    MapApprovalToDto(approval, runNumber) with { RelaunchedRunId = run.Id },
                    $"approved after its expiry, relaunched as run {run.Id} (#{run.BuildNumber})");
        }
    }

    private int? CurrentUserId() =>
        int.TryParse(httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private string? CurrentUserName() => httpContextAccessor.HttpContext?.User?.Identity?.Name;

    private async Task NotifyResolvedAsync(PipelineApproval approval, string outcome, CancellationToken ct)
    {
        var pipelineId = await runs.GetPipelineIdForRunAsync(approval.PipelineRunId, ct).ConfigureAwait(false);
        await pipelineHub.Clients.Groups(HubGroups.PipelineRunUpdates(approval.PipelineRunId, pipelineId))
            .SendAsync("ApprovalResolved", approval.PipelineRunId, approval.StageName, outcome, ct).ConfigureAwait(false);
    }

    private async Task<DecisionOutcome> ApplyDecisionAsync(
        int approvalId, PipelineApproval? approval, int runNumber, ApprovalDecisionRequest request, CancellationToken ct)
    {
        // F2: TimedOut is a system-issued decision (see PipelineTriggerReconcileService.ExpireStaleApprovalsAsync), never a
        // human choice offered by the UI, but it resolves the run exactly like a Rejected decision -
        // it fails the run and unblocks whoever is waiting on it.
        if (request.Decision is not (ApprovalStatus.Approved or ApprovalStatus.Rejected or ApprovalStatus.TimedOut))
            return DecisionOutcome.Refused(new BadRequestException(
                $"'{request.Decision}' is not a decision; an approval is approved or rejected."));
        if (approval is null)
            return DecisionOutcome.Refused(new NotFoundException($"Approval {approvalId} does not exist."));
        // R-65: an expired approval that reaches this point could not be relaunched (see PlanExpiredRelaunchAsync).
        if (approval.Status == ApprovalStatus.TimedOut && request.Decision == ApprovalStatus.Approved)
            return DecisionOutcome.Refused(new ConflictException(
                $"Run #{runNumber} is still settling its expired approval (its failure handlers are running); "
                + "approve again once it has ended and it is relaunched."));
        if (approval.Status != ApprovalStatus.Pending)
            return DecisionOutcome.Refused(new ConflictException(AlreadyDecided(approval, runNumber), ApprovalErrorCodes.AlreadyDecided));

        // Ended runs cannot accept approval decisions because they must not resume or acquire a new
        // failure. Their pending approvals are closed by the ended-run sweep.
        if ((await runs.GetRunStatusesByIdsAsync([approval.PipelineRunId], ct).ConfigureAwait(false))
                .TryGetValue(approval.PipelineRunId, out var runStatus)
            && runStatus.IsTerminal())
            return DecisionOutcome.Refused(new ConflictException(
                $"Run #{runNumber} has already ended ({runStatus}); its approvals can no longer be decided."));

        // F-43: persist who resolved the approval so it surfaces in the audit trail/DTOs.
        var resolved = await repo.TryResolveApprovalAsync(
            approvalId, request.Decision, timeProvider.GetUtcNow().UtcDateTime,
            CurrentUserId(), request.Comments, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            // Pending a moment ago, decided by another click or the expiry sweep in between.
            var current = await repo.FindApprovalAsync(approvalId, ct).ConfigureAwait(false);
            return DecisionOutcome.Refused(current is null
                ? new ConflictException($"Approval {approvalId} no longer exists.")
                : new ConflictException(AlreadyDecided(current, runNumber), ApprovalErrorCodes.AlreadyDecided));
        }

        return request.Decision == ApprovalStatus.Approved
            ? await ResumeAsync(approvalId, resolved, runNumber, ct).ConfigureAwait(false)
            : await RefuseAsync(approvalId, resolved, runNumber, request.Decision, ct).ConfigureAwait(false);
    }

    private async Task<DecisionOutcome> ResumeAsync(int approvalId, PipelineApproval approval, int runNumber, CancellationToken ct)
    {
        if (!await runService.ResumeAfterApprovalAsync(approval.PipelineRunId, ct).ConfigureAwait(false))
        {
            // The approval is already resolved at this point, so the run is left in WaitingForApproval
            // with nothing pending on it: no decision offered, and invisible to the timeout sweep. Said
            // out loud so it is not silent, and picked up by
            // PipelineTriggerReconcileService.ResolveStrandedApprovalsAsync on its next pass.
            logger.LogError(
                "Approval {ApprovalId} was approved but run {RunId} did not resume; the run is stranded until the reconciler re-applies it",
                approvalId, approval.PipelineRunId);
            return DecisionOutcome.Refused(new ConflictException(
                $"The approval was recorded, but run #{runNumber} did not resume: it was no longer waiting "
                + "for an approval. The reconciler re-applies the recorded decision on its next pass."));
        }
        await NotifyResolvedAsync(approval, "Approved", ct).ConfigureAwait(false);
        return DecisionOutcome.Applied(MapApprovalToDto(approval, runNumber), "approved, run resumed");
    }

    private async Task<DecisionOutcome> RefuseAsync(
        int approvalId, PipelineApproval approval, int runNumber, ApprovalStatus decision, CancellationToken ct)
    {
        // Stage confirmation failure leaves rollback handlers eligible before terminal run status
        // is computed.
        var outcome = await runService.ApplyRefusalAsync(approval.PipelineRunId, ct).ConfigureAwait(false);
        if (outcome is null)
        {
            // Same stranding as the approved branch above, same reconciler picks it up.
            logger.LogError(
                "Approval {ApprovalId} was {Decision} but run {RunId} did not fail; the run is stranded until the reconciler re-applies it",
                approvalId, decision, approval.PipelineRunId);
            return DecisionOutcome.Refused(new ConflictException(
                $"The decision was recorded, but run #{runNumber} did not stop: it was no longer waiting "
                + "for an approval. The reconciler re-applies the recorded decision on its next pass."));
        }
        var rejectedPipelineId = await runs.GetPipelineIdForRunAsync(approval.PipelineRunId, ct).ConfigureAwait(false);
        var rejectedGroups = HubGroups.PipelineRunUpdates(approval.PipelineRunId, rejectedPipelineId);
        var reason = decision == ApprovalStatus.TimedOut ? "TimedOut" : "Rejected";
        await pipelineHub.Clients.Groups(rejectedGroups).SendAsync("ApprovalResolved", approval.PipelineRunId, approval.StageName, reason, ct).ConfigureAwait(false);
        if (outcome == PipelineStatus.Failed)
            await pipelineHub.Clients.Groups(rejectedGroups).SendAsync("PipelineRunCompleted", approval.PipelineRunId, PipelineStatus.Failed, ct).ConfigureAwait(false);
        return DecisionOutcome.Applied(MapApprovalToDto(approval, runNumber), $"{reason.ToLowerInvariant()}, run {outcome}");
    }

    private static string AlreadyDecided(PipelineApproval approval, int runNumber)
    {
        var by = approval.ResolvedByUser?.Username is { Length: > 0 } username ? $" by {username}" : string.Empty;
        var at = approval.ResolvedAt is { } resolvedAt
            ? $" at {resolvedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC"
            : string.Empty;
        return $"Approval {approval.Id} (run #{runNumber}, stage '{approval.StageName}') was already "
            + $"{approval.Status}{by}{at}; there is nothing left to decide.";
    }

    /// <summary>One audit entry per decision: who (the audit service reads the caller), which run,
    /// stage and approval, the decision asked for, and its result.</summary>
    private Task AuditAsync(
        int approvalId, PipelineApproval? approval, ApprovalStatus decision, string result, CancellationToken ct)
    {
        var target = approval is null
            ? $"approval {approvalId}"
            : $"run {approval.PipelineRunId}, stage '{approval.StageName}', {approval.Scope} approval {approvalId}"
              + (approval.Environment?.Name is { } environment ? $" (environment '{environment}')" : string.Empty);
        return audit.LogAsync(
            "ApprovalDecision", "PipelineApproval", approvalId, $"{decision} on {target}: {result}", ct);
    }

    private sealed record DecisionOutcome(PipelineApprovalDto? Decided, Exception? Refusal, string AuditResult)
    {
        public static DecisionOutcome Applied(PipelineApprovalDto decided, string result) => new(decided, null, result);
        public static DecisionOutcome Refused(Exception refusal) => new(null, refusal, $"refused: {refusal.Message}");
    }

    private static PipelineApprovalDto MapApprovalToDto(PipelineApproval a, int runNumber) => new()
    {
        Id = a.Id,
        PipelineRunId = a.PipelineRunId,
        PipelineRunNumber = runNumber,
        StageName = a.StageName,
        Scope = a.Scope,
        EnvironmentId = a.EnvironmentId,
        EnvironmentName = a.Environment?.Name,
        EnvironmentInstructions = a.Scope == ApprovalScope.Environment ? a.Environment?.ApprovalInstructions : null,
        Status = a.Status,
        RequestedAt = a.RequestedAt,
        ResolvedAt = a.ResolvedAt,
        ResolvedByUserId = a.ResolvedByUserId,
        ResolvedByUsername = a.ResolvedByUser?.Username,
        Comments = a.Comments
    };
}
