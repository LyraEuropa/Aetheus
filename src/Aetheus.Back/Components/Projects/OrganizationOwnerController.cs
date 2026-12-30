// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Components.Projects;

/// <summary>Kept with the projects, not with the organizations: nearly every object it is asked about hangs from a project,
/// and telling a shared delivery template needs the pipelines, which the organizations may not depend on.</summary>
[ApiController]
[Route("api/organizations/owner")]
[Authorize]
public class OrganizationOwnerController(IOrganizationOwnerService owners) : ControllerBase
{
    /// <summary>
    /// The organization owning an object the caller opens by its address (ORG25-1): the page compares it with the one
    /// chosen, and offers to switch. 204 when the object belongs to none, does not exist or may not be read, without
    /// saying which.
    /// </summary>
    [HttpGet]
    [NotOrganizationScoped("Says which organization an object belongs to, whatever is chosen.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<OrganizationOwnerDto>> GetOwner(
        [FromQuery] OrganizationOwnedKind kind, [FromQuery, Range(1, long.MaxValue)] long id, CancellationToken ct) =>
        await owners.FindOwnerAsync(User, kind, id, ct) is { } owner ? Ok(owner) : NoContent();
}
