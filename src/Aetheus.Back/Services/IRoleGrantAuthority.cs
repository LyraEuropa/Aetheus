// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>
/// O-21 review: a caller gives, takes, writes or deletes only a role whose permissions it holds itself on the
/// organization, so nobody gives more than it holds. It closes the two-hop escalation where a holder of
/// org.members.manage alone created an account holding the organization's role-manager role, which then wrote a role
/// with every key and gave it to itself. AET-1: a permission limited to one resource counts like any other, so a role manager
/// gives no level on a server, a project or a pipeline it does not hold there. The site Admin holds every permission.
/// The membership levels follow the same rule (owner decision 2026-12-24, it replaces the exception of R-10): what the
/// level's role gives now is read and compared, and the Owner level also needs every organization administration key. Only a
/// level giving no right beyond belonging (<see cref="RoleRights.Belonging"/>) stays open to any members manager, for
/// someone else: a second account would otherwise obtain for it the rights it lacks.
/// </summary>
public interface IRoleGrantAuthority
{
    /// <summary>True when the caller holds, on the organization, every right of <paramref name="wanted"/>, each on the same
    /// scope or a wider one.</summary>
    Task<bool> HoldsAsync(ClaimsPrincipal caller, int organizationId, RoleRights wanted, CancellationToken ct);

    /// <summary>True when the caller holds, on the organization, every permission the role carries now, those limited to one
    /// resource included.</summary>
    Task<bool> HoldsRoleAsync(ClaimsPrincipal caller, int organizationId, int roleId, CancellationToken ct);

    /// <summary>True when the caller holds, on the organization, everything membership level <paramref name="level"/> gives:
    /// what it needs to give itself that level. False when the level's role does not exist.</summary>
    Task<bool> HoldsMembershipLevelAsync(ClaimsPrincipal caller, int organizationId, OrganizationRole level, CancellationToken ct);

    /// <summary>The membership levels the caller may give to someone else, or take from anyone, on the organization: those
    /// whose every right it holds, and those giving no right beyond belonging.</summary>
    Task<IReadOnlyList<OrganizationRole>> GetChangeableLevelsAsync(ClaimsPrincipal caller, int organizationId, CancellationToken ct);

    /// <summary>The roles the caller may give to an account it creates in the organization: the membership level roles and
    /// the organization's own roles, less those carrying a right it lacks.</summary>
    Task<IReadOnlyList<int>> GetGivableRoleIdsAsync(ClaimsPrincipal caller, int organizationId, CancellationToken ct);

    /// <summary>True when the caller may give an account the roles requested, each on its organization: it holds every
    /// permission they carry (a level giving no right beyond belonging excepted).</summary>
    Task<bool> HoldsRequestedAsync(
        ClaimsPrincipal caller, IReadOnlyCollection<OrganizationRoleAssignmentDto> requested, CancellationToken ct);

    /// <summary>True when the caller may take every role <paramref name="userId"/> holds for the organization, as a removal
    /// does: it holds every permission they carry (a level giving no right beyond belonging excepted).</summary>
    Task<bool> HoldsRolesOfAsync(ClaimsPrincipal caller, int organizationId, int userId, CancellationToken ct);
}
