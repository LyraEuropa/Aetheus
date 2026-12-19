// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>O-21 review: <see cref="IRoleGrantAuthority"/> over its own read of the roles' permission keys, so the
/// Organizations, Users and Auth modules all ask it without one depending on another.</summary>
public sealed class RoleGrantAuthority(IOrganizationRoleAssignmentRepository assignments) : IRoleGrantAuthority
{
    public async Task<bool> HoldsAsync(ClaimsPrincipal caller, int organizationId, IEnumerable<string> keys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(keys);
        var wanted = keys.ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0 || caller.IsInRole(RoleNames.Admin)) return true;
        if (!int.TryParse(caller.FindFirstValue(ClaimTypes.NameIdentifier), out var callerId)) return false;
        var callerRoles = await assignments.GetForUserInOrganizationAsync(callerId, organizationId, ct).ConfigureAwait(false);
        var held = await assignments.GetPermissionKeysOfRolesAsync(
            [.. callerRoles.Select(assignment => assignment.RoleId).Distinct()], ct).ConfigureAwait(false);
        return wanted.IsSubsetOf(held);
    }

    public async Task<bool> HoldsRoleAsync(ClaimsPrincipal caller, int organizationId, int roleId, CancellationToken ct) =>
        await HoldsAsync(caller, organizationId, await assignments.GetPermissionKeysOfRolesAsync([roleId], ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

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
            var roleIds = group
                .Select(item => resolved.TryGetValue(item, out var role) && !IsMembershipLevel(role.OrganizationId, role.Name) ? role.Id : (int?)null)
                .OfType<int>()
                .Distinct()
                .ToList();
            var keys = await assignments.GetPermissionKeysOfRolesAsync(roleIds, ct).ConfigureAwait(false);
            if (!await HoldsAsync(caller, group.Key, keys, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }

    public async Task<bool> HoldsRolesOfAsync(ClaimsPrincipal caller, int organizationId, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.IsInRole(RoleNames.Admin)) return true;
        var held = await assignments.GetForUserInOrganizationAsync(userId, organizationId, ct).ConfigureAwait(false);
        var keys = await assignments.GetPermissionKeysOfRolesAsync([.. held
            .Where(assignment => !IsMembershipLevel(assignment.Role.OrganizationId, assignment.Role.Name))
            .Select(assignment => assignment.RoleId)
            .Distinct()], ct).ConfigureAwait(false);
        return await HoldsAsync(caller, organizationId, keys, ct).ConfigureAwait(false);
    }

    /// <summary>A built-in role a membership level gives (Reader, Contributor, Organization Admin): governed by the
    /// membership rules, not by this one.</summary>
    private static bool IsMembershipLevel(int? roleOrganizationId, string name) =>
        roleOrganizationId is null && RoleNames.BuiltInForOneOrganization.Contains(name, StringComparer.Ordinal);
}
