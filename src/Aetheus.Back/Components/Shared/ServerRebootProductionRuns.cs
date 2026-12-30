// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Shared;

/// <summary>A run of a production deployment under way on a server.</summary>
internal sealed record ProductionDeploymentRun(int RunId, string PipelineName);

/// <summary>
/// The production deployments under way on a server. A deployment is the run that holds a production environment (the lock a
/// run takes once its approval is given, ADR-049) with every run it triggered, at any depth: they share that lock, and the
/// deployment ends only once they do. It is under way on the server from the first step of one of its own stages started
/// there by any of them, between two stages too, and while it waits for its confirmation: that approval expires after a few
/// minutes and rolls the deployment back. All its active runs then count, one whose step is only queued included: the
/// reboot waits for the deployment, so nothing of the deployment may wait for the reboot.
/// </summary>
internal static class ServerRebootProductionRuns
{
    private static readonly string[] ProductionNames = ["prod", "production"];

    /// <summary>The active runs of those deployments, the oldest first.</summary>
    /// <param name="serverId">The server they must have started on; null for those under way anywhere.</param>
    public static async Task<List<ProductionDeploymentRun>> ReadAsync(AppDbContext db, int? serverId, CancellationToken ct)
    {
        var production = db.Environments
            .Where(environment => environment.Type == EnvironmentType.Production || ProductionNames.Contains(environment.Name.ToLower()))
            .Select(environment => PipelineResourceLock.EnvironmentKeyPrefix + environment.Id);
        var holders = await db.PipelineResourceLocks.AsNoTracking()
            .Where(held => production.Contains(held.Key))
            .Select(held => held.PipelineRunId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        if (holders.Count == 0) return [];

        var children = await ReadTriggeredRunsAsync(db, holders, ct).ConfigureAwait(false);
        var deployments = holders.ConvertAll(holder => WithDescendants(holder, children));
        var all = deployments.SelectMany(runs => runs).Distinct().ToList();
        var active = await db.PipelineRuns.AsNoTracking()
            .Where(run => all.Contains(run.Id) && (run.Status == PipelineStatus.Running || run.Status == PipelineStatus.WaitingForApproval))
            .OrderBy(run => run.Id)
            .Select(run => new
            {
                run.Id,
                run.Pipeline.Name,
                StartedHere = run.Tasks.Any(task => (serverId == null || task.ServerId == serverId) && task.StartedAt != null
                    && task.PipelineStepRun != null
                    && task.PipelineStepRun.StageName != PipelineSystemStages.Prepare
                    && task.PipelineStepRun.StageName != PipelineSystemStages.Cleanup)
            })
            .ToListAsync(ct).ConfigureAwait(false);

        var started = active.Where(run => run.StartedHere).Select(run => run.Id).ToHashSet();
        var underWay = deployments.Where(started.Overlaps).SelectMany(runs => runs).ToHashSet();
        return [.. active.Where(run => underWay.Contains(run.Id)).Select(run => new ProductionDeploymentRun(run.Id, run.Name))];
    }

    /// <summary>Each of these runs with every run it triggered, at any depth: what a cancellation of it cancels.</summary>
    public static async Task<Dictionary<int, HashSet<int>>> ReadFamiliesAsync(AppDbContext db, List<int> runs, CancellationToken ct)
    {
        var children = await ReadTriggeredRunsAsync(db, runs, ct).ConfigureAwait(false);
        return runs.ToDictionary(run => run, run => WithDescendants(run, children));
    }

    /// <summary>The runs triggered from <paramref name="roots"/>, level by level: which run triggered which. Each run is read
    /// once, so a chain that would come back on itself ends.</summary>
    private static async Task<ILookup<int, int>> ReadTriggeredRunsAsync(AppDbContext db, List<int> roots, CancellationToken ct)
    {
        List<(int Parent, int Child)> links = [];
        var read = roots.ToHashSet();
        var level = roots;
        while (level.Count > 0)
        {
            var parents = level;
            var found = await db.PipelineStepRuns.AsNoTracking()
                .Where(step => parents.Contains(step.PipelineRunId) && step.TriggeredRunId != null)
                .Select(step => new { step.PipelineRunId, Child = step.TriggeredRunId!.Value })
                .ToListAsync(ct).ConfigureAwait(false);
            links.AddRange(found.Select(link => (link.PipelineRunId, link.Child)));
            level = [.. found.Select(link => link.Child).Where(read.Add)];
        }

        return links.ToLookup(link => link.Parent, link => link.Child);
    }

    private static HashSet<int> WithDescendants(int runId, ILookup<int, int> children)
    {
        HashSet<int> family = [runId];
        var next = new Queue<int>(family);
        while (next.TryDequeue(out var run))
        {
            foreach (var child in children[run].Where(family.Add)) next.Enqueue(child);
        }

        return family;
    }
}
