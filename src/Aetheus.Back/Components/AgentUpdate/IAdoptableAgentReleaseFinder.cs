// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// The release a backend of a given agent series would adopt (ADR-062), chosen by the very code the
/// agent release catalog adopts with: the same manifest, protocol and archive checks, the same series
/// filter and the same order (highest version, then newest artifact). The
/// <c>adoptable-agent-release</c> restore selector asks it, so that QA, the candidate and the production
/// deploy test exactly what the fleet is offered.
/// </summary>
public interface IAdoptableAgentReleaseFinder
{
    /// <summary>The artifact, among what <paramref name="store"/> lists, that a backend of
    /// <paramref name="series"/> would adopt, or null when none passes every check.</summary>
    Task<PublishedAgentReleaseArtifact?> FindAdoptableAsync(
        IPublishedAgentReleaseStore store, AgentReleaseSeries series, CancellationToken ct);
}
