// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>Reads and removes everything a project owns (see <see
/// cref="ProjectDeletionScope"/>).</summary>
public interface IProjectDeletionRepository
{
    /// <summary>Null when the project does not exist.</summary>
    Task<ProjectDeletionScope?> ResolveScopeAsync(int projectId, CancellationToken ct = default);

    Task<int> CountActiveRunsAsync(ProjectDeletionScope scope, CancellationToken ct = default);

    /// <summary>Every kind of owned data with its count, zero counts included.</summary>
    Task<Dictionary<ProjectDeletionItemKind, int>> CountAsync(ProjectDeletionScope scope, CancellationToken ct = default);

    /// <summary>Stored files of the project's artifacts, relative to the artifact storage.</summary>
    Task<List<string>> GetArtifactFilePathsAsync(ProjectDeletionScope scope, CancellationToken ct = default);

    /// <summary>Slugs of the project's internal Git repositories, whose bare repositories live on disk.</summary>
    Task<List<string>> GetGitRepositorySlugsAsync(ProjectDeletionScope scope, CancellationToken ct = default);

    /// <summary>
    /// Removes the project and everything in its scope, leaf to root, large tables in bounded
    /// batches. The caller holds the transaction: nothing here commits on its own.
    /// </summary>
    Task DeleteAsync(ProjectDeletionScope scope, CancellationToken ct = default);

    /// <summary>Recette R-51 (ADR-058): marks the project deleted, waiting for its server cleanup, at
    /// <paramref name="at"/> unless it already is. False when the project does not exist.</summary>
    Task<bool> MarkDeletionPendingAsync(int projectId, DateTime at, CancellationToken ct = default);

    /// <summary>Recette R-74: marks the project « being deleted » since <paramref name="at"/> and forgets its last
    /// failure, in one conditional update. False when the project does not exist or is already being deleted, so of two
    /// concurrent requests only one starts the work.</summary>
    Task<bool> TryStartDeletionAsync(int projectId, DateTime at, CancellationToken ct = default);

    /// <summary>Recette R-74: whether the project is being deleted in the background.</summary>
    Task<bool> IsDeletionRunningAsync(int projectId, CancellationToken ct = default);

    /// <summary>Recette R-74: ends the background deletion started at <paramref name="startedAt"/> without deleting the
    /// project (it failed, or it waits for its server cleanup), with <paramref name="failure"/> as the reason to show.
    /// False when the project is gone or another deletion holds it (a newer start, or a stale one already reset).</summary>
    Task<bool> EndDeletionAsync(int projectId, DateTime startedAt, string? failure, CancellationToken ct = default);

    /// <summary>Recette R-74: the projects whose background deletion started before <paramref name="cutoff"/>, so
    /// longer ago than any deletion can last: the backend that ran it stopped without ending it.</summary>
    Task<List<StaleProjectDeletion>> GetStaleDeletionsAsync(DateTime cutoff, CancellationToken ct = default);
}

/// <summary>A background deletion that outlived any real one (recette R-74).</summary>
public sealed record StaleProjectDeletion(int ProjectId, string ProjectName, int OrganizationId, DateTime StartedAt);
