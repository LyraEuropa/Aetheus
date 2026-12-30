// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Organizations;

/// <summary>The organization that owns an object the caller may read (<c>GET api/organizations/owner</c>).</summary>
public sealed record OrganizationOwnerDto(int OrganizationId, string OrganizationName);
