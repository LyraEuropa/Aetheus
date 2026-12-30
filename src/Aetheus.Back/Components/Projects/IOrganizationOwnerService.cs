// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Components.Projects;

/// <summary>Tells a caller which organization owns an object opened by its address (ORG25-1).</summary>
public interface IOrganizationOwnerService
{
    /// <summary>The owner; null when the object belongs to no organization, does not exist or may not be read by
    /// <paramref name="user"/>, without saying which.</summary>
    Task<OrganizationOwnerDto?> FindOwnerAsync(ClaimsPrincipal user, OrganizationOwnedKind kind, long id, CancellationToken ct);
}
