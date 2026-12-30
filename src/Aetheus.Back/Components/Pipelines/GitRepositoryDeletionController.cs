// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>The deletion of a repository, the one operation on it that has to know the pipelines; the others are in
/// <see cref="GitLightController"/>.</summary>
[ApiController]
[Route("api/git/repos")]
[Authorize]
public class GitRepositoryDeletionController(
    IGitRepositoryDeletionService deletion, IGitLightService repositories, IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>204 when nothing is left of the repository; 200 with a warning when its folder could not be deleted from the disk;
    /// 409, with the names, while a pipeline reads it, while a run of its project is not finished, or when it is the external source or the
    /// configuration repository of its project.</summary>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<RepositoryRemovalDto>> DeleteRepository(int id, CancellationToken ct)
    {
        if (await repositories.GetProjectIdForRepoAsync(id, ct) is not { } projectId) return NotFound();
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct)) return Forbid();

        return await deletion.DeleteAsync(id, ct) switch
        {
            null => NotFound(),
            { Warning: null } => NoContent(),
            var removal => Ok(removal)
        };
    }
}
