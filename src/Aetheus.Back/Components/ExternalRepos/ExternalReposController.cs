// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>Attaches, inspects, synchronizes and detaches a project's mirror-backed Git source.
/// Every action is scoped to the project's organization.</summary>
[ApiController]
[Route("api/external-repos")]
[Authorize]
public class ExternalReposController(IExternalRepoService service, IResourceAuthorizationService authz) : ControllerBase
{
    // A project without an external repository is the normal case, not a missing resource: 204
    // keeps it out of the request error log, where every 404 is a warning.
    [HttpGet("project/{projectId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<ExternalRepoDto>> GetForProject(int projectId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Read, ct))
            return Forbid();

        var result = await service.GetForProjectAsync(projectId, ct);
        return result is null ? NoContent() : Ok(result);
    }

    [HttpPost("attach")]
    public async Task<ActionResult<ExternalRepoDto>> Attach([FromBody] AttachExternalRepoRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, request.ProjectId, Permission.Write, ct))
            return Forbid();

        var result = await service.AttachAsync(request, ct);
        return Ok(result);
    }

    /// <summary>Recette R-4: creates the project mirror of the repository address the project names.</summary>
    [HttpPost("project/{projectId:int}/mirror-address")]
    public async Task<ActionResult<ExternalRepoDto>> MirrorRepositoryAddress(int projectId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Write, ct))
            return Forbid();

        return Ok(await service.MirrorRepositoryAddressAsync(projectId, ct));
    }

    /// <summary>Points the project's external repository at another public address, in place: the pipelines, runs, grades and
    /// findings of the project stay.</summary>
    [HttpPut("project/{projectId:int}/address")]
    public async Task<ActionResult<ExternalRepoDto>> Repoint(
        int projectId, [FromBody] RepointExternalRepoRequest request, [FromServices] IExternalRepoRepointService repoint, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Write, ct))
            return Forbid();

        return Ok(await repoint.RepointAsync(projectId, request.RepositoryUrl, ct));
    }

    [HttpPost("project/{projectId:int}/sync")]
    public async Task<ActionResult<ExternalRepoDto>> SyncNow(int projectId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Write, ct))
            return Forbid();

        var result = await service.SyncNowAsync(projectId, ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>204 when nothing is left of the external repository; 200 with a warning when the mirror's folder could not be deleted
    /// from the disk. <paramref name="sourceRepositoryId"/> is the hosted repository of the project that becomes its source; 400 when
    /// it is not one.</summary>
    [HttpDelete("project/{projectId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<RepositoryRemovalDto>> Detach(int projectId, [FromQuery] int? sourceRepositoryId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Write, ct))
            return Forbid();

        return await service.DetachAsync(projectId, sourceRepositoryId, ct) switch
        {
            null => NotFound(),
            { Warning: null } => NoContent(),
            var removal => Ok(removal)
        };
    }
}
