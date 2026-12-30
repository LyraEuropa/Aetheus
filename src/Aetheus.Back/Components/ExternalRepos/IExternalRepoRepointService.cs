// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>Points the external repository of a project at another public address, in place.</summary>
public interface IExternalRepoRepointService
{
    /// <summary>
    /// Clones the new address, then switches the project to it: the mirror keeps its id, so its pipelines, pull requests and
    /// branch rules stay, and the project keeps its runs, grades and findings. The mirror takes the slug and the default branch
    /// of the new repository; the former mirror is then removed from disk. Nothing changes when the clone fails, and the
    /// address already in use is answered as it is.
    /// </summary>
    /// <exception cref="ConflictException">The project has no external repository, reads it with a credential or writes to it.</exception>
    /// <exception cref="BadRequestException">The address is not a public HTTPS one, or could not be read.</exception>
    Task<ExternalRepoDto> RepointAsync(int projectId, string repositoryUrl, CancellationToken ct = default);
}
