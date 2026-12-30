// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// D21-27 (orchestrator decision 2026-12-21): a deployment under way on a server, which keeps that server to itself until it
/// ends. <c>RunIds</c> holds the deploying run and the child runs its trigger steps wait for, so they never hold each other.
/// </summary>
public sealed record StartedDeployment(int RunId, string PipelineName, int BuildNumber, IReadOnlySet<int> RunIds);

/// <summary>
/// Reads the deployments under way on a server. A run is one from the moment the agent of that server is handed a deployment
/// step that may change the host (<see cref="PipelineStepRun.ChangesHost"/>) until the run ends, the wait for its confirmation
/// included: the next stage must find the machine free, or the host watchdog undoes the switch. It stops counting when:
/// <list type="bullet">
/// <item>the run is over (success, failure, cancelled, rolled back) or parked for a resume after its rollback;</item>
/// <item>the approval it waits for expired more than <see cref="ApprovalSettlement"/> ago without being settled;</item>
/// <item>it neither runs nor waits for an approval, and nothing of it moved for <see cref="IdleLimit"/> (a stage waiting for
/// an offline machine or for an environment another run holds): it counts again as soon as one of its steps moves.</item>
/// </list>
/// A run whose deployment has not begun holds nothing: its workspace may be prepared, its candidate restored and verified by
/// stages that leave the host as it was, and its launch approval wait for a day. What tells them apart is recorded on the
/// step at its dispatch; a script that its stage does not declare harmless (<c>changes_host: false</c>) counts as a change.
/// </summary>
internal static class StartedDeploymentReader
{
    /// <summary>How long a deployment with nothing in flight and no approval pending keeps the server.</summary>
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

    /// <summary>The time the reconciliation sweep has to settle an expired approval and start the rollback.</summary>
    internal static readonly TimeSpan ApprovalSettlement = TimeSpan.FromMinutes(5);

    internal static async Task<List<StartedDeployment>> ReadAsync(AppDbContext db, int serverId, DateTime now, CancellationToken ct)
    {
        var started = await StartedRuns(db, db.Tasks.Where(task => task.ServerId == serverId))
            .OrderBy(run => run.Id)
            .Select(run => new { run.Id, run.Pipeline.Name, run.BuildNumber })
            .ToListAsync(ct).ConfigureAwait(false);

        var deployments = new List<StartedDeployment>();
        foreach (var run in started)
        {
            var runIds = await WithAwaitedChildrenAsync(db, [run.Id], ct).ConfigureAwait(false);
            if (await IsAliveAsync(db, serverId, runIds, now, ct).ConfigureAwait(false))
                deployments.Add(new StartedDeployment(run.Id, run.Name, run.BuildNumber, runIds));
        }
        return deployments;
    }

    /// <summary>The runs of every deployment that has begun, on whatever server, with the child runs they wait for: a step of
    /// one of them queued on a second server is not held there either, whatever its role.</summary>
    internal static async Task<HashSet<int>> ReadRunIdsOnAnyServerAsync(AppDbContext db, CancellationToken ct) =>
        await WithAwaitedChildrenAsync(
            db, await StartedRuns(db, db.Tasks).Select(run => run.Id).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    private static IQueryable<PipelineRun> StartedRuns(AppDbContext db, IQueryable<ServerTask> tasks) =>
        db.PipelineRuns.AsNoTracking()
            .Where(run => (run.Status == PipelineStatus.Running || run.Status == PipelineStatus.WaitingForApproval)
                && tasks.Any(task => task.PipelineRunId == run.Id
                    && task.AssignedAt != null
                    && task.PipelineStepRun != null
                    && !task.PipelineStepRun.IsSystem
                    && task.PipelineStepRun.IsDeployment == true
                    && task.PipelineStepRun.ChangesHost != false));

    /// <summary>These runs and every run a trigger step still running waits for, at any depth.</summary>
    private static async Task<HashSet<int>> WithAwaitedChildrenAsync(AppDbContext db, List<int> runIds, CancellationToken ct)
    {
        var known = runIds.ToHashSet();
        var frontier = runIds;
        while (frontier.Count > 0)
        {
            var parents = frontier;
            var children = await db.PipelineStepRuns.AsNoTracking()
                .Where(step => parents.Contains(step.PipelineRunId)
                    && step.Status == TaskExecutionStatus.Running
                    && step.TriggeredRunId != null)
                .Select(step => step.TriggeredRunId!.Value)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);
            frontier = children.FindAll(known.Add);
        }
        return known;
    }

    private static async Task<bool> IsAliveAsync(
        AppDbContext db, int serverId, IReadOnlyCollection<int> runIds, DateTime now, CancellationToken ct)
    {
        var movedSince = now - IdleLimit;
        if (await db.Tasks.AsNoTracking()
                .AnyAsync(task => task.PipelineRunId != null && runIds.Contains(task.PipelineRunId.Value)
                    && (task.Status == TaskExecutionStatus.Assigned
                        || task.Status == TaskExecutionStatus.Running
                        || (task.Status == TaskExecutionStatus.Pending && task.ServerId == serverId && !task.IsDeferredCleanup)
                        || task.CompletedAt >= movedSince), ct)
                .ConfigureAwait(false))
            return true;

        var expiredSince = now - ApprovalSettlement;
        return await db.PipelineApprovals.AsNoTracking()
            .Where(approval => runIds.Contains(approval.PipelineRunId))
            .Select(approval => new
            {
                approval.Status,
                approval.ResolvedAt,
                approval.RequestedAt,
                Timeout = approval.TimeoutMinutes
                    ?? (approval.Environment != null ? approval.Environment.ApprovalTimeoutMinutes : PipelineApproval.DefaultTimeoutMinutes)
            })
            .AnyAsync(approval => approval.Status == ApprovalStatus.Pending
                ? approval.RequestedAt.AddMinutes(approval.Timeout) >= expiredSince
                : approval.ResolvedAt >= movedSince, ct)
            .ConfigureAwait(false);
    }
}
