// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>ORG25-3: a global administrator moves a server, active or retired, to another organization.</summary>
[ApiController]
[Route("api/servers/{id:int}/organization")]
[Authorize(Roles = RoleNames.Admin)]
public sealed class ServerOrganizationController(IServerMoveService moves) : ControllerBase
{
    /// <summary>What a move to the organization would meet, without moving anything.</summary>
    [HttpGet("move-preview")]
    public async Task<ActionResult<ServerMovePreviewDto>> Preview(int id, [FromQuery] int organizationId, CancellationToken ct) =>
        await moves.PreviewAsync(id, organizationId, ct) is { } preview ? Ok(preview) : NotFound();

    [HttpPut]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Move(int id, [FromBody] MoveServerRequest request, CancellationToken ct) =>
        await moves.MoveAsync(id, request.OrganizationId, User.Identity?.Name ?? "unknown", ct) ? NoContent() : NotFound();
}
