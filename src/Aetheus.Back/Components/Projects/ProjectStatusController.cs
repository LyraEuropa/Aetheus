// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>
/// Read-only project status for external callers (an MCP server with a read-only personal access token): deployment,
/// recent runs, analysis findings and grade, open CVE. GET only, so a read-only PAT passes the scope middleware and
/// nothing here writes. Each project is filtered by the Project Read permission the project pages check.
/// </summary>
[ApiController]
[Route("api/projects")]
[Authorize]
[ProducesResponseType(StatusCodes.Status200OK)]
public class ProjectStatusController(
    IProjectStatusService service,
    IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>The status of every project the caller may read, by name. <paramref name="runs"/>: recent runs per
    /// project, 10 by default, clamped to 1..50.</summary>
    [HttpGet("status")]
    public async Task<ActionResult<IReadOnlyList<ProjectStatusSnapshotDto>>> GetStatuses(
        [FromQuery] int? runs, CancellationToken ct)
    {
        var readable = await authz.GetAccessibleResourceIdsAsync(User, ResourceType.Project, Permission.Read, ct);
        if (readable is { Count: 0 }) return Ok(Array.Empty<ProjectStatusSnapshotDto>());
        return Ok(await service.GetStatusesAsync(readable, runs, ct));
    }

    /// <summary>The status of one project. 404 both when it does not exist and when the caller may not read it, so
    /// the answer does not tell which.</summary>
    [HttpGet("{id:int}/status")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProjectStatusSnapshotDto>> GetStatus(int id, [FromQuery] int? runs, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, id, Permission.Read, ct))
            return NotFound();

        var status = await service.GetStatusAsync(id, runs, ct);
        return status is null ? NotFound() : Ok(status);
    }
}
