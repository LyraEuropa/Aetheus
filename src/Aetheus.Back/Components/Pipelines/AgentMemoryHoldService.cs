// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// An agent's memory hold (incident of 2026-11-27): the agent itself keeps its queue waiting by claiming
/// nothing while its host lacks memory; this only makes the wait visible on the runs whose steps are queued
/// for it, and removes it when the agent reports the wait over.
/// </summary>
public sealed class AgentMemoryHoldService(IAgentMemoryWaitRecorder recorder, ILogger<AgentMemoryHoldService> logger)
{
    public async Task ApplyAsync(int serverId, AgentMemoryHoldRequest hold, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        if (hold.Holding)
        {
            var recorded = await recorder.RecordHoldAsync(serverId, hold.ThresholdMiB, ct).ConfigureAwait(false);
            if (recorded > 0)
                logger.LogInformation(
                    "Agent of server {ServerId} holds its queue for memory ({Available} MiB available, {Threshold} MiB required); {Runs} run(s) now show the wait",
                    serverId, hold.AvailableMiB, hold.ThresholdMiB, recorded);
            return;
        }

        var cleared = await recorder.EndHoldAsync(serverId, ct).ConfigureAwait(false);
        if (cleared > 0)
            logger.LogInformation(
                "Agent of server {ServerId} has memory again ({Available} MiB available); the wait was cleared from {Runs} run(s)",
                serverId, hold.AvailableMiB, cleared);
    }
}
