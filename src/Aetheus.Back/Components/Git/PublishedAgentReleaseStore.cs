// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Artifacts;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// The artifact store as the source of agent releases (ADR-062). The pipeline names come from
/// <c>AgentReleases:SourcePipeline</c> (the agent pipeline) and <c>AgentReleases:FastReleasePipeline</c> (the agent's fast
/// release, <c>aetheus-agent-release-fast</c>, which shares the agent counter), the artifact name from
/// <c>AgentReleases:ArtifactName</c>. It lives in the Git module
/// because the decision it adds to the query, whether the commit is on the branch the run claims, is a git
/// question; the catalog (AgentUpdate, below) reaches it only through <see cref="IPublishedAgentReleaseStore"/>.
/// </summary>
internal sealed class PublishedAgentReleaseStore(
    IPublishedAgentReleaseRepository repository,
    IBranchReachability reachability,
    IArtifactService artifacts,
    IConfiguration configuration) : IPublishedAgentReleaseStore
{
    /// <summary>The environment name a release of <paramref name="series"/> is marked deployed to when
    /// adopted. Deploy retention ages out the other artifacts of the same environment, so each series has
    /// its own: a colour adopting a release of one series never shortens the release the other colour
    /// adopted in another series (ADR-062).</summary>
    internal static string FleetEnvironment(AgentReleaseSeries series) => $"agent-fleet-{series}";

    // The newest few are enough: the catalog adopts the highest version among them, and an older
    // release than the newest ten is not one anybody wants to roll out.
    private const int CandidateCount = 10;

    /// <summary>The published artifacts whose commit git confirms is on the protected branch the run
    /// claims: a run may pin any commit on a branch, so the recorded branch name is only a claim.</summary>
    public async Task<IReadOnlyList<PublishedAgentReleaseArtifact>> ListAsync(CancellationToken ct)
    {
        var published = await repository.GetPublishedAsync(
            AgentReleaseSourceSettings.SourcePipelines(configuration),
            AgentReleaseSourceSettings.ArtifactName(configuration),
            AgentReleaseSourceSettings.ProtectedBranches,
            CandidateCount,
            ct).ConfigureAwait(false);
        var reachable = new List<PublishedAgentReleaseArtifact>(published.Count);
        foreach (var artifact in published)
        {
            // The query already filters on these branches; checked again here, where the decision is
            // made, so that no query change can widen what is adopted.
            if (AgentReleaseSourceSettings.ProtectedBranches.Contains(artifact.Branch, StringComparer.Ordinal)
                && await reachability.IsReachableFromBranchAsync(
                    artifact.SourceProjectId, artifact.SourceRepositorySlug, artifact.Branch, artifact.Commit, ct)
                .ConfigureAwait(false))
            {
                reachable.Add(artifact);
            }
        }
        return reachable;
    }

    public Task<Stream?> OpenAsync(int artifactId, CancellationToken ct) =>
        artifacts.DownloadArtifactAsync(artifactId, ct);

    public async Task RetainAsync(int artifactId, AgentReleaseSeries series, CancellationToken ct) =>
        _ = await artifacts.PromoteToEnvironmentAsync(artifactId, FleetEnvironment(series), ct).ConfigureAwait(false);
}
