// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>Deletes a repository of a project: hosted by Aetheus, it may be the only copy of its history. It lives here, not in the
/// Git module below, because what forbids a deletion is a pipeline.</summary>
public interface IGitRepositoryDeletionService
{
    /// <summary>Deletes the repository's rows and its audit line in one transaction, then its folder. Null when there is no such
    /// repository.</summary>
    /// <exception cref="ConflictException">A pipeline reads it (<see cref="IRepositoryPipelineReader"/>), a run of its project is not
    /// finished, or it is the external source or the configuration repository of its project; nothing changed.</exception>
    Task<RepositoryRemovalDto?> DeleteAsync(int id, CancellationToken ct = default);
}
