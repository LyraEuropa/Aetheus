// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The runs' side of an agent's memory hold (incident of 2026-11-27): while the agent keeps its queue waiting
/// because its host lacks memory, each run with a step queued for it says so. A reason the scheduler recorded
/// for another stage of the same run is left in place; the "waiting since" clock starts when the reason first
/// appears and is not reset by the agent's repeated reports.
/// </summary>
internal sealed class PipelineRunAgentMemoryWaitRepository(AppDbContext db, TimeProvider timeProvider)
    : IAgentMemoryWaitRecorder
{
    public async Task<int> RecordHoldAsync(int serverId, long thresholdMiB, CancellationToken ct = default)
    {
        var serverName = await db.Servers.AsNoTracking()
            .Where(server => server.Id == serverId)
            .Select(server => server.Name)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (serverName is null)
            return 0;

        var reason = AgentMemoryWait.Format(serverName, thresholdMiB);
        var runs = await db.PipelineRuns
            .Where(run => (run.Status == PipelineStatus.Running || run.Status == PipelineStatus.Pending)
                && run.Tasks.Any(task => task.ServerId == serverId && task.Status == TaskExecutionStatus.Pending))
            .ToListAsync(ct).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var changed = 0;
        foreach (var run in runs)
        {
            if (string.Equals(run.WaitingReason, reason, StringComparison.Ordinal))
                continue;
            if (run.WaitingReason is not null && !IsThisAgentsWait(run.WaitingReason, serverName))
                continue;
            run.WaitingReason = reason;
            run.WaitingSince = now;
            changed++;
        }

        // A run whose step this agent no longer has queued (claimed, cancelled, the run ended) does not wait for its
        // memory any more, though the hold goes on for the others.
        var prefix = AgentMemoryWait.PrefixFor(serverName);
        var stale = await db.PipelineRuns
            .Where(run => run.WaitingReason != null && run.WaitingReason.Contains(prefix)
                && !run.Tasks.Any(task => task.ServerId == serverId && task.Status == TaskExecutionStatus.Pending))
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var run in stale.Where(run => IsThisAgentsWait(run.WaitingReason, serverName)))
        {
            run.WaitingReason = null;
            run.WaitingSince = null;
            changed++;
        }

        if (changed > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return changed;
    }

    public async Task<int> EndHoldAsync(int serverId, CancellationToken ct = default)
    {
        var serverName = await db.Servers.AsNoTracking()
            .Where(server => server.Id == serverId)
            .Select(server => server.Name)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (serverName is null)
            return 0;

        var prefix = AgentMemoryWait.PrefixFor(serverName);
        var runs = await db.PipelineRuns
            .Where(run => run.WaitingReason != null && run.WaitingReason.Contains(prefix)
                && run.Tasks.Any(task => task.ServerId == serverId))
            .ToListAsync(ct).ConfigureAwait(false);

        var cleared = 0;
        foreach (var run in runs.Where(run => IsThisAgentsWait(run.WaitingReason, serverName)))
        {
            run.WaitingReason = null;
            run.WaitingSince = null;
            cleared++;
        }

        if (cleared > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return cleared;
    }

    private static bool IsThisAgentsWait(string? reason, string serverName) =>
        AgentMemoryWait.TryParse(reason, out var server, out _)
        && string.Equals(server, serverName, StringComparison.Ordinal);
}
