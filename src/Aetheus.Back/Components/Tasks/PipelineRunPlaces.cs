// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Tasks;

/// <summary>A queued task as the run limit sees it: its run (null for a server operation), whether its step deploys, whether
/// that step may change the host, and whether it collects artifacts.</summary>
internal readonly record struct PipelineRunPlaceRequest(
    int? RunId, bool IsDeployment, bool ChangesHost = false, bool CollectsArtifacts = false)
{
    /// <summary>Handed out whatever runs on the server.</summary>
    internal bool IsNeverHeld => RunId is null || IsDeployment || CollectsArtifacts;
}

/// <summary>The server whose agent claims, its limit (<see cref="Server.MaxConcurrentPipelineRuns"/>) and the claiming session.</summary>
internal sealed record PipelineRunPlaceServer(int Id, string Name, int MaxConcurrentPipelineRuns, string AgentSessionId);

/// <summary>
/// D21-27 (user decision 2026-12-21): which queued steps a server's agent may be handed now.
/// <list type="number">
/// <item>A step that deploys, a server operation and an artifact collection are never held. The collection ends a step already
/// executed: a scheduled reboot waits for it (<c>ServerRebootHoldQueries.FindRunningWorkAsync</c>) while it holds the
/// deployment back, so holding it here would block the two on each other.</item>
/// <item>While a deployment has begun here (<see cref="StartedDeploymentReader"/>), or begins with this very claim, only its
/// run and the child runs it waits for are handed further steps. Two deployments never hold each other, and the steps of one
/// that has begun on another server are not held here.</item>
/// <item>Otherwise the server executes the steps of at most <see cref="Server.MaxConcurrentPipelineRuns"/> runs at a time. A
/// run takes a place while this agent session holds one of its steps, or while a step of it that was cancelled has not been
/// reported stopped. The free places go to the runs whose queued step is never held, then to those that started first.</item>
/// </list>
/// A run therefore keeps its place from step to step, not from its start to its end: between two of its stages an older run
/// may take the place. Keeping it to the end would block a run on the children its trigger steps wait for. A trigger step
/// has no task here, so a parent takes no place while it waits. A step already running is always left to end.
/// </summary>
internal sealed class PipelineRunPlaces
{
    private readonly HashSet<int> _admittedRuns;
    private readonly string _reason;

    private PipelineRunPlaces(HashSet<int> admittedRuns, string reason)
    {
        _admittedRuns = admittedRuns;
        _reason = reason;
    }

    /// <summary>Null when the task may be handed out, otherwise why its run waits.</summary>
    internal string? HoldReason(PipelineRunPlaceRequest request) =>
        request.IsNeverHeld || _admittedRuns.Contains(request.RunId!.Value) ? null : _reason;

    internal static async Task<PipelineRunPlaces> ReadAsync(
        AppDbContext db,
        PipelineRunPlaceServer server,
        IReadOnlyCollection<PipelineRunPlaceRequest> waiting,
        DateTime now,
        CancellationToken ct)
    {
        var deployments = await StartedDeploymentReader.ReadAsync(db, server.Id, now, ct).ConfigureAwait(false);
        var beginning = RunsOf(waiting, request => request is { IsDeployment: true, ChangesHost: true });
        var deploying = await StartedDeploymentReader.ReadRunIdsOnAnyServerAsync(db, ct).ConfigureAwait(false);
        if (deployments.Count > 0 || beginning.Count > 0)
            return new PipelineRunPlaces(
                [.. beginning, .. deployments.SelectMany(deployment => deployment.RunIds), .. deploying],
                await DescribeDeploymentAsync(db, server.Name, deployments, beginning, ct).ConfigureAwait(false));

        var limit = Math.Max(ServerPipelineConcurrency.Minimum, server.MaxConcurrentPipelineRuns);
        var admitted = await ReadExecutingRunsAsync(db, server.Id, server.AgentSessionId, now, ct).ConfigureAwait(false);
        admitted.UnionWith(RunsOf(waiting, request => deploying.Contains(request.RunId!.Value)));
        // What is handed out in any case takes its place before the others share what is left.
        var handedInAnyCase = RunsOf(waiting, request => request.IsNeverHeld);
        var newRuns = waiting.Where(request => request.RunId is { } runId && !admitted.Contains(runId))
            .Select(request => request.RunId!.Value)
            .Distinct()
            .ToList();
        var freePlaces = Math.Max(0, limit - admitted.Count);
        if (newRuns.Count <= freePlaces)
            admitted.UnionWith(newRuns);
        else if (freePlaces > 0)
            admitted.UnionWith(await db.PipelineRuns.AsNoTracking()
                .Where(run => newRuns.Contains(run.Id))
                .OrderByDescending(run => handedInAnyCase.Contains(run.Id))
                .ThenBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .Select(run => run.Id)
                .Take(freePlaces)
                .ToListAsync(ct).ConfigureAwait(false));
        return new PipelineRunPlaces(admitted, PipelineRunPlaceWait.ForLimit(server.Name, limit));
    }

    private static HashSet<int> RunsOf(
        IReadOnlyCollection<PipelineRunPlaceRequest> waiting, Func<PipelineRunPlaceRequest, bool> selected) =>
        [.. waiting.Where(request => request.RunId is not null && selected(request)).Select(request => request.RunId!.Value)];

    // A step left Running by a previous agent process uses no resource of this one, as for the build lease. A step cancelled
    // while it ran does until the agent reports its process tree gone, at most the wait the run itself observes (R-12).
    private static async Task<HashSet<int>> ReadExecutingRunsAsync(
        AppDbContext db, int serverId, string agentSessionId, DateTime now, CancellationToken ct)
    {
        var stoppingSince = now - CancelledTaskStop.MaxWait;
        return [.. await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId
                && task.PipelineRunId != null
                && task.AssignedAgentSessionId == agentSessionId
                && (task.Status == TaskExecutionStatus.Assigned
                    || task.Status == TaskExecutionStatus.Running
                    || (task.Status == TaskExecutionStatus.Cancelled
                        && task.StartedAt != null
                        && task.StopAcknowledgedAt == null
                        && task.StopWaitExpiredAt == null
                        && task.CompletedAt > stoppingSince)))
            .Select(task => task.PipelineRunId!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false)];
    }

    private static async Task<string> DescribeDeploymentAsync(
        AppDbContext db, string serverName, List<StartedDeployment> deployments, HashSet<int> beginning, CancellationToken ct)
    {
        if (deployments.Count > 0)
            return PipelineRunPlaceWait.ForDeployment(serverName, deployments[0].PipelineName, deployments[0].BuildNumber);
        var first = await db.PipelineRuns.AsNoTracking()
            .Where(run => beginning.Contains(run.Id))
            .OrderBy(run => run.Id)
            .Select(run => new { run.Pipeline.Name, run.BuildNumber })
            .FirstAsync(ct).ConfigureAwait(false);
        return PipelineRunPlaceWait.ForDeployment(serverName, first.Name, first.BuildNumber);
    }
}
