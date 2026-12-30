// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// D21-28: whether a stage may be dispatched to a server now, or its scheduled reboot keeps new work away
/// (<see cref="ServerRebootProgress"/> holds the rule). The dispatch asks it for the runner it chose.
/// </summary>
public interface IServerRebootProgressReader
{
    /// <summary>Why a stage must not be dispatched to this server now, or null.</summary>
    /// <param name="runId">The run of the stage: a production deployment already under way on the server keeps its own
    /// stages while the reboot only waits, since the reboot waits for its end.</param>
    Task<string?> FindRebootWaitAsync(int serverId, CancellationToken ct, int? runId = null);

    /// <summary>Whether one of these servers, whose agent is not there, is away for a planned reboot now: the one Aetheus
    /// ordered (until its host is back, bounded), or one the machine planned by itself, as its agent last read it.</summary>
    Task<bool> IsAnyAwayForPlannedRebootAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct);
}

internal sealed class ServerRebootProgressReader(
    IServerRebootRepository repository, TimeProvider clock) : IServerRebootProgressReader
{
    public async Task<string?> FindRebootWaitAsync(int serverId, CancellationToken ct, int? runId = null)
    {
        if (await repository.GetHoldSourceAsync(serverId, ct).ConfigureAwait(false) is not { } source
            || ServerRebootProgress.Evaluate(source, clock.GetUtcNow().UtcDateTime) is not { } hold)
            return null;
        return hold.Phase == ServerRebootPhase.Due && runId is { } run
            && await repository.IsProductionDeploymentAsync(serverId, run, ct).ConfigureAwait(false)
                ? null
                : hold.Reason;
    }

    public async Task<bool> IsAnyAwayForPlannedRebootAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct)
    {
        if (serverIds.Count == 0) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        var (schedules, machines) = await repository.GetRebootSourcesAsync(serverIds, ct).ConfigureAwait(false);
        if (new RebootWindowSources([], machines, now).Between(now, now.AddTicks(1)).Count > 0) return true;
        foreach (var schedule in schedules)
        {
            if (await repository.GetHoldSourceAsync(schedule.Schedule.ServerId, ct).ConfigureAwait(false) is { } source
                && ServerRebootProgress.Evaluate(source, now) is { Phase: ServerRebootPhase.Rebooting })
                return true;
        }

        return false;
    }
}
