// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Shared;

/// <summary>The reads the scheduled reboot shares between the Servers module (scheduler, confirmation, dispatch hold) and
/// the task claim of an agent, so every side judges a server the same way.</summary>
internal static class ServerRebootHoldQueries
{
    /// <summary>The enabled reboot schedule of a server with the state of its last order; null without one.</summary>
    public static async Task<ServerRebootHoldSource?> ReadHoldSourceAsync(AppDbContext db, int serverId, CancellationToken ct)
    {
        var source = await db.ServerRebootSchedules.AsNoTracking()
            .Where(schedule => schedule.Enabled && schedule.ServerId == serverId)
            .Select(schedule => new ServerRebootHoldSource(
                schedule, schedule.Server.Name, schedule.Server.OsType, schedule.Server.OsDescription, schedule.Server.AgentCapabilitiesJson,
                null))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (source?.Schedule is not { LastOutcome: RebootScheduleOutcome.Ordered, LastOccurrenceUtc: { } occurrence } schedule)
            return source;
        var order = await ReadOrderEndAsync(db, serverId, occurrence, schedule.LastTaskId, ct).ConfigureAwait(false);
        return source with
        {
            Order = order,
            UntakenSinceUtc = order is { AssignedAtUtc: null }
                ? await ReadUntakenSinceAsync(db, serverId, occurrence, ct).ConfigureAwait(false)
                : null
        };
    }

    /// <summary>When the first order of the occurrence that no agent took was given, counting from the last one an agent did take
    /// (and refused). An order nobody takes is closed after a few minutes and given again: each one alone looks recent.</summary>
    private static Task<DateTime?> ReadUntakenSinceAsync(AppDbContext db, int serverId, DateTime occurrenceUtc, CancellationToken ct)
    {
        var orders = db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot && task.CreatedAt >= occurrenceUtc);
        return orders
            .Where(task => task.AssignedAt == null && !orders.Any(later => later.AssignedAt != null && later.Id > task.Id))
            .MinAsync(task => (DateTime?)task.CreatedAt, ct);
    }

    /// <summary>The order that decides an occurrence: one an agent took and did not refuse, whichever the schedule points at
    /// (two backends may each have given one), since its host may have rebooted; else the last order of the schedule. Null when
    /// there is none.</summary>
    public static Task<RebootOrderEnd?> ReadOrderEndAsync(
        AppDbContext db, int serverId, DateTime occurrenceUtc, int? lastTaskId, CancellationToken ct) =>
        db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot
                && (task.Id == lastTaskId
                    || (task.AssignedAt >= occurrenceUtc
                        && !(task.Status == TaskExecutionStatus.Failed && task.FailureCode == TaskFailureCodes.RebootRefused))))
            .OrderBy(task => task.AssignedAt >= occurrenceUtc
                && !(task.Status == TaskExecutionStatus.Failed && task.FailureCode == TaskFailureCodes.RebootRefused) ? 0 : 1)
            .ThenBy(task => task.Id)
            .Select(task => new RebootOrderEnd(task.Id, task.Status, task.FailureCode, task.FailureReason, task.AssignedAt,
                task.StartedAt, task.CompletedAt, task.AssignedAgentSessionId,
                task.AssignedAgentSessionId != null && task.AssignedAgentSessionId == task.Server.AgentSessionId
                    ? (DateTime?)task.Server.LastHeartbeat : null))
            .FirstOrDefaultAsync(ct);

    /// <summary>What must end before the server may reboot: a task handed to its agent, the artifact collection of a step
    /// that just ended, or a production deployment under way. A stage or an action only queued does not count.</summary>
    public static async Task<string?> FindRunningWorkAsync(AppDbContext db, int serverId, int? exceptTaskId, CancellationToken ct)
    {
        var running = await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId
                && (task.Status == TaskExecutionStatus.Assigned || task.Status == TaskExecutionStatus.Running
                    || (task.Status == TaskExecutionStatus.Pending && task.Operation == OperationKind.PipelineCollectArtifacts))
                && task.Operation != OperationKind.ServerReboot
                && (exceptTaskId == null || task.Id != exceptTaskId))
            .OrderBy(task => task.Id)
            .Select(task => task.Name)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (running is not null) return running;

        var deployments = await ServerRebootProductionRuns.ReadAsync(db, serverId, ct).ConfigureAwait(false);
        return deployments is [var deployment, ..]
            ? ServerRebootOutcomeDetails.ProductionDeployment(deployment.PipelineName, deployment.RunId)
            : null;
    }

    /// <summary>What <see cref="FindRunningWorkAsync"/> finds, sorted by what the scheduled reboot may do with it. The run of a
    /// step is cancelled with every run it triggered, so the whole family decides: one with a production deployment under
    /// way, on any server, is never cut; one with a deployment step at work is cut later.</summary>
    public static async Task<ServerRebootActiveWork> ReadActiveWorkAsync(AppDbContext db, int serverId, CancellationToken ct)
    {
        var tasks = await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId
                && (task.Status == TaskExecutionStatus.Assigned || task.Status == TaskExecutionStatus.Running
                    || (task.Status == TaskExecutionStatus.Pending && task.Operation == OperationKind.PipelineCollectArtifacts))
                && task.Operation != OperationKind.ServerReboot)
            .OrderBy(task => task.Id)
            .Select(task => new ServerRebootActiveTask(
                task.Id, task.Name, task.Operation, task.PipelineRunId,
                task.PipelineRun == null ? null : task.PipelineRun.Pipeline.Name,
                task.PipelineRun != null && PipelineStatusFacts.Terminal.Contains(task.PipelineRun.Status),
                ServerRebootCut.Never))
            .ToListAsync(ct).ConfigureAwait(false);
        var deploymentHere = (await ServerRebootProductionRuns.ReadAsync(db, serverId, ct).ConfigureAwait(false)).Count > 0;
        var runs = tasks.Select(task => task.RunId).OfType<int>().Distinct().ToList();
        if (runs.Count == 0) return new ServerRebootActiveWork(tasks, deploymentHere);

        var families = await ServerRebootProductionRuns.ReadFamiliesAsync(db, runs, ct).ConfigureAwait(false);
        var members = families.Values.SelectMany(family => family).Distinct().ToList();
        var production = (await ServerRebootProductionRuns.ReadAsync(db, null, ct).ConfigureAwait(false)).ConvertAll(run => run.RunId);
        // Null: a step dispatched by a version that did not record its role; it may be a deployment.
        var deploying = await db.Tasks.AsNoTracking()
            .Where(task => task.PipelineRunId != null && members.Contains(task.PipelineRunId.Value)
                && (task.Status == TaskExecutionStatus.Assigned || task.Status == TaskExecutionStatus.Running)
                && task.PipelineStepRun != null && task.PipelineStepRun.IsDeployment != false)
            .Select(task => task.PipelineRunId!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return new ServerRebootActiveWork(tasks.ConvertAll(task => task with { Cut = CutOf(task) }), deploymentHere);

        ServerRebootCut CutOf(ServerRebootActiveTask task)
        {
            if (task.RunId is not { } run
                || task.Operation is OperationKind.AgentSelfUpdate or OperationKind.SystemUpdateBeforeReboot
                || families[run].Overlaps(production))
                return ServerRebootCut.Never;
            return families[run].Overlaps(deploying) ? ServerRebootCut.AfterTheGrace : ServerRebootCut.AtTheHour;
        }
    }

    /// <summary>The refusals of the occurrence's last orders, as long as the agent gave the same reason; null when the last
    /// order it answered was not refused.</summary>
    public static async Task<ServerRebootRefusals?> ReadRefusalsAsync(
        AppDbContext db, int serverId, DateTime occurrenceUtc, CancellationToken ct)
    {
        var refused = await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot
                && task.Status == TaskExecutionStatus.Failed && task.FailureCode == TaskFailureCodes.RebootRefused
                && task.AssignedAt >= occurrenceUtc && task.CompletedAt != null)
            .OrderByDescending(task => task.Id)
            .Select(task => new { task.FailureReason, CompletedAt = task.CompletedAt!.Value })
            .ToListAsync(ct).ConfigureAwait(false);
        return refused is [var last, ..]
            ? new ServerRebootRefusals(
                refused.TakeWhile(order => order.FailureReason == last.FailureReason).Count(), last.FailureReason ?? "no reason given", last.CompletedAt)
            : null;
    }

    /// <summary>What the claim of a server's agent may be handed while its scheduled reboot is due or under way; null when
    /// nothing holds it back.</summary>
    public static async Task<ServerRebootClaimLimit?> ReadClaimLimitAsync(
        AppDbContext db, int serverId, DateTime nowUtc, CancellationToken ct)
    {
        var source = await ReadHoldSourceAsync(db, serverId, ct).ConfigureAwait(false);
        if (source is null || ServerRebootProgress.Evaluate(source, nowUtc) is not { } hold)
            return null;
        List<int> deployments = hold.Phase == ServerRebootPhase.Rebooting
            ? []
            : (await ServerRebootProductionRuns.ReadAsync(db, serverId, ct).ConfigureAwait(false)).ConvertAll(run => run.RunId);
        return new ServerRebootClaimLimit(hold.Phase, deployments);
    }
}

/// <summary>
/// What a server's agent may still be handed (user decisions of 2026-12-21). While the reboot is due: everything but the
/// queued steps of pipeline runs, so the server becomes idle; the artifact collection of a step that ended and the steps of
/// a production deployment under way go on. Once the reboot is ordered: the order alone, then nothing until the host is
/// back. The agent's claims follow one another: work claimed before the order is seen by its confirmation, which then
/// refuses the reboot, and nothing is handed out after it, so no task starts between the confirmation and the shutdown.
/// </summary>
internal sealed record ServerRebootClaimLimit(ServerRebootPhase Phase, IReadOnlyCollection<int> ProductionDeploymentRunIds)
{
    public bool Allows(OperationKind operation, int? pipelineRunId) => Phase == ServerRebootPhase.Rebooting
        ? operation == OperationKind.ServerReboot
        : pipelineRunId is not { } run || operation == OperationKind.PipelineCollectArtifacts || ProductionDeploymentRunIds.Contains(run);
}

/// <summary>What the scheduled reboot of a server may do with a task at work there (user decision of 2026-12-23: the hour of
/// the reboot is kept, what runs is cut).</summary>
internal enum ServerRebootCut
{
    /// <summary>The reboot waits for its end: a production deployment under way, an update of the agent or of the system, or
    /// a task of no pipeline run.</summary>
    Never,

    /// <summary>A pipeline step: cut as soon as the reboot is due.</summary>
    AtTheHour,

    /// <summary>A step of a run that deploys elsewhere than in production (QA, demo): it gets a few more minutes.</summary>
    AfterTheGrace
}

/// <summary>A task at work on a server.</summary>
/// <param name="RunOver">Its run already ended: nothing is left to cancel but the task.</param>
internal sealed record ServerRebootActiveTask(
    int TaskId, string Name, OperationKind Operation, int? RunId, string? PipelineName, bool RunOver, ServerRebootCut Cut);

/// <param name="ProductionDeployment">A production deployment is under way there, between two of its steps included.</param>
internal sealed record ServerRebootActiveWork(List<ServerRebootActiveTask> Tasks, bool ProductionDeployment);

/// <summary>How many times in a row the agent refused the orders of an occurrence for the same reason.</summary>
internal sealed record ServerRebootRefusals(int Count, string Reason, DateTime LastAtUtc)
{
    /// <summary>From this many identical refusals on, the next order would most likely be refused too.</summary>
    public const int RepeatedFrom = 3;

    public bool Repeated => Count >= RepeatedFrom;
}
