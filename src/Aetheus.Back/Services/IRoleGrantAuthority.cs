// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>
/// O-21 review: a caller gives, takes, writes or deletes only a role whose permissions it holds itself on the
/// organization, so nobody gives more than it holds. It closes the two-hop escalation where a holder of
/// org.members.manage alone created an account holding the organization's role-manager role, which then wrote a role
/// with every key and gave it to itself. The site Admin holds every permission. The membership levels stay governed by
/// their own rules: Member and Maintainer (Reader, Contributor) are the members manager's to give (R-10), the Owner level
/// (Organization Admin) needs full administration (<see cref="AdministrationScope.HoldsFullAdministrationAsync"/>).
/// </summary>
public interface IRoleGrantAuthority
{
    /// <summary>True when the caller holds, on the organization, every permission <paramref name="keys"/> names.</summary>
    Task<bool> HoldsAsync(ClaimsPrincipal caller, int organizationId, IEnumerable<string> keys, CancellationToken ct);

    /// <summary>True when the caller holds, on the organization, every permission the role carries now.</summary>
    Task<bool> HoldsRoleAsync(ClaimsPrincipal caller, int organizationId, int roleId, CancellationToken ct);

    /// <summary>True when the caller holds every permission of the roles requested for an account, each on its
    /// organization (the membership level roles excepted).</summary>
    Task<bool> HoldsRequestedAsync(
        ClaimsPrincipal caller, IReadOnlyCollection<OrganizationRoleAssignmentDto> requested, CancellationToken ct);

    /// <summary>True when the caller holds every permission of the roles <paramref name="userId"/> holds for the
    /// organization (the membership level roles excepted): a removal takes them all.</summary>
    Task<bool> HoldsRolesOfAsync(ClaimsPrincipal caller, int organizationId, int userId, CancellationToken ct);
}
