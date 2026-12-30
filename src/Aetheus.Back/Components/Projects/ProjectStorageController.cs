// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>Reports project database usage and reclaims space from purged tables.</summary>
[ApiController]
[Route("api/data-storage")]
[Authorize]
[ProducesResponseType(StatusCodes.Status200OK)]
public class ProjectStorageController(
    IProjectStorageBudgetService budgets,
    IReclaimSpaceService reclaim,
    IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>The usage of each project the caller can read, against its budget.</summary>
    [HttpGet("projects")]
    public async Task<ActionResult<ProjectStorageReportDto>> GetProjects(CancellationToken ct)
    {
        var accessibleIds = await authz.GetAccessibleResourceIdsAsync(User, ResourceType.Project, Permission.Read, ct);
        return Ok(await budgets.GetReportAsync(accessibleIds, ct));
    }

    /// <summary>The purged tables, their size now and the « Récupérer la place » results.</summary>
    [HttpGet("reclaim")]
    [NotOrganizationScoped("The size of the platform database tables.")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ReclaimSpaceStatusDto>> GetReclaimStatus(CancellationToken ct) =>
        Ok(await reclaim.GetStatusAsync(ct));

    /// <summary>Queues the VACUUM FULL of one purged table: it runs after the ones asked before it, once no
    /// pipeline runs.</summary>
    [HttpPost("reclaim")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<ReclaimSpaceRequestResultDto>> Reclaim([FromBody] ReclaimSpaceRequest request, CancellationToken ct) =>
        Accepted(await reclaim.RequestAsync(request.Table, User.Identity?.Name ?? "unknown", ct));

    /// <summary>Takes a request that is still waiting out of the queue.</summary>
    [HttpDelete("reclaim/{id:guid}")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveReclaim(Guid id, CancellationToken ct)
    {
        await reclaim.RemoveAsync(id, ct);
        return NoContent();
    }
}
