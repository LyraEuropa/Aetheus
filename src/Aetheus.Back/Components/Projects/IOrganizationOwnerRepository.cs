// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Components.Projects;

/// <summary>Which organization owns an object opened by its address (ORG25-1).</summary>
public interface IOrganizationOwnerRepository
{
    /// <summary>The resource the object follows; null when the object does not exist or hangs from none.</summary>
    Task<OwnedResource?> FindResourceAsync(OrganizationOwnedKind kind, long id, CancellationToken ct);

    /// <summary>The organization of <paramref name="resource"/>; null when it belongs to none.</summary>
    Task<OrganizationOwnerDto?> FindOwnerAsync(OwnedResource resource, CancellationToken ct);
}
