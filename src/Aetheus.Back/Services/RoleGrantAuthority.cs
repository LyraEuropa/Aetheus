// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>O-21 review: <see cref="IRoleGrantAuthority"/> over its own read of the roles' rights, so the
/// Organizations, Users and Auth modules all ask it without one depending on another.</summary>
public sealed class RoleGrantAuthority(IOrganizationRoleAssignmentRepository assignments) : IRoleGrantAuthority
{
    private static readonly IReadOnlyList<OrganizationRole> AllLevels = Enum.GetValues<OrganizationRole>();

    public async Task<bool> HoldsAsync(ClaimsPrincipal caller, int organizationId, RoleRights wanted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(wanted);
        if (caller.IsInRole(RoleNames.Admin) || (wanted.Levels.Count == 0 && wanted.Actions.Count == 0)) return true;
        return (await RightsOfCallerAsync(caller, organizationId, ct).ConfigureAwait(false)).Covers(wanted);
    }

    public async Task<bool> HoldsRoleAsync(ClaimsPrincipal caller, int organizationId, int roleId, CancellationToken ct) =>
        await HoldsAsync(caller, organizationId, await assignments.GetRightsOfRolesAsync([roleId], ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    public async Task<bool> HoldsMembershipLevelAsync(
        ClaimsPrincipal caller, int organizationId, OrganizationRole level, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.IsInRole(RoleNames.Admin)) return true;
        var rights = await RightsOfLevelsAsync(organizationId, ct).ConfigureAwait(false);
        return rights.TryGetValue(level, out var wanted)
            && await HoldsAsync(caller, organizationId, wanted, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OrganizationRole>> GetChangeableLevelsAsync(
        ClaimsPrincipal caller, int organizationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.IsInRole(RoleNames.Admin)) return AllLevels;
        var rights = await RightsOfLevelsAsync(organizationId, ct).ConfigureAwait(false);
        var held = await RightsOfCallerAsync(caller, organizationId, ct).ConfigureAwait(false);
        return [.. AllLevels.Where(level => rights.TryGetValue(level, out var wanted)
            && (RoleRights.Belonging.Covers(wanted) || held.Covers(wanted)))];
    }

    public async Task<IReadOnlyList<int>> GetGivableRoleIdsAsync(ClaimsPrincipal caller, int organizationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var roles = await assignments.GetRolesOfOrganizationAsync(organizationId, RoleNames.BuiltInForOneOrganization, ct).ConfigureAwait(false);
        if (caller.IsInRole(RoleNames.Admin)) return [.. roles.Select(role => role.Id)];
        var needed = await NeededByRoleAsync(roles, ct).ConfigureAwait(false);
        var held = await RightsOfCallerAsync(caller, organizationId, ct).ConfigureAwait(false);
        return [.. needed.Where(entry => held.Covers(entry.Value)).Select(entry => entry.Key)];
    }

    public async Task<bool> HoldsRequestedAsync(
        ClaimsPrincipal caller, IReadOnlyCollection<OrganizationRoleAssignmentDto> requested, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(requested);
        if (caller.IsInRole(RoleNames.Admin)) return true;
        var wanted = requested
            .Select(item => (item.OrganizationId, Name: item.Role.Trim()))
            .Distinct()
            .ToList();
        if (wanted.Count == 0) return true;
        var resolved = await assignments.ResolveRolesAsync(wanted, ct).ConfigureAwait(false);
        foreach (var group in wanted.GroupBy(item => item.OrganizationId))
        {
            // An unknown role is refused by the validation that follows; it gives nothing here.
            var roles = group.Select(item => resolved.GetValueOrDefault(item)).OfType<RoleInOrganization>();
            if (!await HoldsEveryAsync(caller, group.Key, roles, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }

    public async Task<bool> HoldsRolesOfAsync(ClaimsPrincipal caller, int organizationId, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.IsInRole(RoleNames.Admin)) return true;
        var held = await assignments.GetForUserInOrganizationAsync(userId, organizationId, ct).ConfigureAwait(false);
        return await HoldsEveryAsync(caller, organizationId, held.Select(assignment =>
            new RoleInOrganization(assignment.RoleId, assignment.Role.Name, assignment.Role.OrganizationId)), ct).ConfigureAwait(false);
    }

    private async Task<bool> HoldsEveryAsync(
        ClaimsPrincipal caller, int organizationId, IEnumerable<RoleInOrganization> roles, CancellationToken ct)
    {
        var needed = await NeededByRoleAsync([.. roles.DistinctBy(role => role.Id)], ct).ConfigureAwait(false);
        return await HoldsAsync(caller, organizationId, RoleRights.Union(needed.Values), ct).ConfigureAwait(false);
    }

    private async Task<RoleRights> RightsOfCallerAsync(ClaimsPrincipal caller, int organizationId, CancellationToken ct)
    {
        if (!int.TryParse(caller.FindFirstValue(ClaimTypes.NameIdentifier), out var callerId)) return RoleRights.None;
        var roles = await assignments.GetForUserInOrganizationAsync(callerId, organizationId, ct).ConfigureAwait(false);
        return await assignments.GetRightsOfRolesAsync(
            [.. roles.Select(assignment => assignment.RoleId).Distinct()], ct).ConfigureAwait(false);
    }

    /// <summary>What each membership level gives now; a level whose role does not exist is absent.</summary>
    private async Task<Dictionary<OrganizationRole, RoleRights>> RightsOfLevelsAsync(int organizationId, CancellationToken ct)
    {
        var resolved = await assignments.ResolveRolesAsync(
            AllLevels.Select(level => (organizationId, RoleNames.ForMembership(level))), ct).ConfigureAwait(false);
        var rights = await assignments.GetRightsByRoleAsync([.. resolved.Values.Select(role => role.Id).Distinct()], ct).ConfigureAwait(false);
        var levels = new Dictionary<OrganizationRole, RoleRights>();
        foreach (var level in AllLevels)
        {
            if (resolved.TryGetValue((organizationId, RoleNames.ForMembership(level)), out var role))
                levels[level] = GivenBy(role, rights);
        }
        return levels;
    }

    /// <summary>The rights a caller needs to give or take each role: all it gives, nothing for a level that gives no right
    /// beyond belonging.</summary>
    private async Task<Dictionary<int, RoleRights>> NeededByRoleAsync(IReadOnlyCollection<RoleInOrganization> roles, CancellationToken ct)
    {
        var rights = await assignments.GetRightsByRoleAsync([.. roles.Select(role => role.Id)], ct).ConfigureAwait(false);
        return roles.ToDictionary(role => role.Id, role =>
        {
            var given = GivenBy(role, rights);
            return IsMembershipLevel(role) && RoleRights.Belonging.Covers(given) ? RoleRights.None : given;
        });
    }

    /// <summary>What the role gives now. The Owner level counts every organization administration key even when a site Admin
    /// took one from its role: only a full administrator decides who administers the organization.</summary>
    private static RoleRights GivenBy(RoleInOrganization role, IReadOnlyDictionary<int, RoleRights> rights)
    {
        var given = rights.GetValueOrDefault(role.Id, RoleRights.None);
        return IsMembershipLevel(role) && string.Equals(role.Name, RoleNames.OrganizationAdmin, StringComparison.Ordinal)
            ? RoleRights.Union([given, RoleRights.OfKeys(PermissionCatalog.OrganizationAdministrationKeys)])
            : given;
    }

    /// <summary>A built-in role a membership level gives (Reader, Contributor, Organization Admin).</summary>
    private static bool IsMembershipLevel(RoleInOrganization role) =>
        role.OrganizationId is null && RoleNames.BuiltInForOneOrganization.Contains(role.Name, StringComparer.Ordinal);
}
