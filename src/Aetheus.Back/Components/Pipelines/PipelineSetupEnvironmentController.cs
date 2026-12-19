// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// User decision 2026-12-11: the setup wizard gives the project whose production deployment it creates a production
/// environment with its production server (<see cref="IPipelineSetupEnvironmentService"/>). It sits beside
/// <see cref="PipelineSetupController"/>, which is already at its size budget.
/// </summary>
[ApiController]
[Route("api/pipelines/setup")]
[Authorize]
[ProducesResponseType(StatusCodes.Status200OK)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public class PipelineSetupEnvironmentController(
    IPipelineSetupEnvironmentService environments,
    IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>Creates the project's <c>prod</c> environment with the production server, or reuses the production
    /// environment it already has. Gated as the creation of an environment is (<c>EnvironmentsController</c>): write on the
    /// project, creation of an environment in it, and write on the server, which belongs to the project's organization.
    /// 404 when the project holds no server of that name.</summary>
    [HttpPost("production-environment")]
    public async Task<ActionResult<PipelineSetupEnvironmentResultDto>> EnsureProductionEnvironment(
        [FromBody] PipelineSetupEnvironmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, request.ProjectId, Permission.Write, ct)
            || !await authz.CanCreateInProjectAsync(User, ResourceType.Environment, request.ProjectId, ct))
            return Forbid();

        if (await environments.FindProjectServerIdAsync(request.ProjectId, request.Server.Trim(), ct) is not { } serverId)
            return NotFound();
        List<int> serverIds = [serverId];
        if (!await authz.BelongsToProjectOrganizationAsync(request.ProjectId, ResourceType.Server, serverIds, ct)
            || !await authz.CanAccessAllAsync(User, ResourceType.Server, Permission.Write, serverIds, ct))
            return Forbid();

        return Ok(await environments.EnsureAsync(request.ProjectId, serverId, ct));
    }
}
