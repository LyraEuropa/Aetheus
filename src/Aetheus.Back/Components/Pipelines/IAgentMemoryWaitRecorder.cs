// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Writes, on the pipeline runs whose steps are queued for one agent, that they wait for memory on that agent
/// (<see cref="AgentMemoryWait"/>), and removes it when the agent says the wait is over.
/// The agent reports the hold to the pipelines module because the runs carry the wait.
/// </summary>
public interface IAgentMemoryWaitRecorder
{
    /// <summary>Records the wait on every run with a Pending task on <paramref name="serverId"/> whose waiting
    /// reason is empty or already this wait. Returns the number of runs whose reason changed.</summary>
    Task<int> RecordHoldAsync(int serverId, long thresholdMiB, CancellationToken ct = default);

    /// <summary>Clears this agent's memory wait from the runs that still show it. Returns the number cleared.</summary>
    Task<int> EndHoldAsync(int serverId, CancellationToken ct = default);
}
