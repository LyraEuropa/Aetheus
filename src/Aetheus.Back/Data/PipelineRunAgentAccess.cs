// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Data;

/// <summary>
/// The one answer to "may this agent act on this run?" (R-22), shared by the Pipelines repository and the
/// Artifacts own-read so the two copies of the question cannot drift. A server is accepted when it ran ANY
/// step of the run (a run fanned out over several servers authorizes each of them) AND the run is still
/// active, or ended less than <see cref="EndedRunGrace"/> ago.
/// </summary>
public static class PipelineRunAgentAccess
{
    /// <summary>
    /// How long after its end a run still accepts the agents that ran it. An agent sends its results,
    /// artifacts and reports while its step runs and only then reports the step done, so a run that ends
    /// on its own never needs this window. It serves the requests still in flight when the run is ended
    /// under them (cancellation, a failed sibling step, a timeout): the longest one the agent lets run is a
    /// transfer (artifact part, analysis report) on its transfer client, bounded by
    /// <c>AgentRuntimeDefaults.BackendRequestTimeout</c> (10 minutes), and the server checks access once the
    /// body is read. Past that bound the agent has abandoned the request, so nothing legitimate arrives later.
    /// </summary>
    public static readonly TimeSpan EndedRunGrace = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether <paramref name="serverId"/> may still act on <paramref name="runId"/> at <paramref name="now"/>.
    /// A run in a terminal status without a completion time is refused: its end cannot be dated, so the
    /// grace cannot be measured, and failing closed only loses a late report of a row that already lacks
    /// its own end.
    /// </summary>
    public static Task<bool> IsServerAssignedToRunAsync(
        this IQueryable<PipelineStepRun> steps, int runId, int serverId, DateTime now, CancellationToken ct)
    {
        var endedSince = now - EndedRunGrace;
        return steps
            .Where(step => step.PipelineRunId == runId && step.ServerId == serverId)
            .AnyAsync(step => !PipelineStatusFacts.Terminal.Contains(step.PipelineRun.Status)
                || (step.PipelineRun.CompletedAt != null && step.PipelineRun.CompletedAt >= endedSince), ct);
    }
}
