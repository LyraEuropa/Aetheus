// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>An agent release artifact the independent agent pipeline published: its artifact id, the
/// commit and protected branch of the successful run that produced it, when it was stored, the internal
/// repository the pipeline builds from, and the SHA-256 and size the artifact store recorded for it.</summary>
public sealed record PublishedAgentReleaseArtifact(
    int ArtifactId,
    string Commit,
    DateTime CreatedAt,
    string Branch,
    int SourceProjectId,
    string SourceRepositorySlug,
    string Sha256,
    long SizeBytes);

/// <summary>
/// Where the agent releases come from (ADR-062): the artifact store of this Aetheus instance, filled by
/// the <c>aetheus-agent</c> pipeline. Scoped: the catalog opens one per refresh.
/// </summary>
public interface IPublishedAgentReleaseStore
{
    /// <summary>The newest published release artifacts, newest first, bounded.</summary>
    Task<IReadOnlyList<PublishedAgentReleaseArtifact>> ListAsync(CancellationToken ct);

    /// <summary>The stored artifact archive (a zip), or null when its file is gone.</summary>
    Task<Stream?> OpenAsync(int artifactId, CancellationToken ct);

    /// <summary>Keeps the adopted artifact out of the retention sweep: it is marked deployed to the
    /// fleet of its agent series (<paramref name="series"/>), which renews its expiry and ages out the
    /// release it replaced in that series only. One fleet per series: during a series change the two
    /// blue-green colours adopt releases of two series, and neither must age out the other's.</summary>
    Task RetainAsync(int artifactId, AgentReleaseSeries series, CancellationToken ct);
}

/// <summary>The query half of <see cref="IPublishedAgentReleaseStore"/>.</summary>
public interface IPublishedAgentReleaseRepository
{
    /// <summary>Artifacts named <paramref name="artifactName"/> of successful runs of the pipelines named
    /// <paramref name="pipelineNames"/> (the agent pipeline and the fast release, ADR-062), built from an internal repository on one of
    /// <paramref name="protectedBranches"/>, whose pipeline owner AND run initiator are active site
    /// administrators, newest first. Commit reachability is checked by the store, not here.</summary>
    Task<IReadOnlyList<PublishedAgentReleaseArtifact>> GetPublishedAsync(
        IReadOnlyCollection<string> pipelineNames, string artifactName, IReadOnlyCollection<string> protectedBranches, int take,
        CancellationToken ct);
}
