// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>
/// The organizations an Administration page reads for its caller (owner decision 2026-10-28): every
/// organization for a site Admin (<see cref="OrganizationIds"/> null), else the organizations where the
/// caller holds the page's <c>org.*</c> key, narrowed to the one the organization switcher chose.
/// </summary>
public sealed record AdministrationScope(IReadOnlyList<int>? OrganizationIds)
{
    /// <summary>True for a site Admin with no organization chosen: nothing is filtered.</summary>
    public bool IsEverything => OrganizationIds is null;

    public bool Includes(int organizationId) => OrganizationIds is null || OrganizationIds.Contains(organizationId);

    /// <summary>
    /// The scope of <paramref name="user"/> for <paramref name="organizationKey"/>, narrowed to
    /// <paramref name="requestedOrganizationId"/> when the switcher chose one. Null (the caller answers 403)
    /// when the user administers no organization with that key, or not the one requested.
    /// </summary>
    public static async Task<AdministrationScope?> ResolveAsync(
        IResourceAuthorizationService authorization, ClaimsPrincipal user, string organizationKey,
        int? requestedOrganizationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        var administered = await authorization.GetOrganizationsWithPermissionKeyAsync(user, organizationKey, ct).ConfigureAwait(false);
        if (requestedOrganizationId is { } requested)
            return administered is null || administered.Contains(requested) ? new AdministrationScope([requested]) : null;
        if (administered is null)
            return new AdministrationScope((IReadOnlyList<int>?)null);
        return administered.Count == 0 ? null : new AdministrationScope(administered);
    }

    /// <summary>
    /// O-21: true when <paramref name="user"/> holds every organization administration key on
    /// <paramref name="organizationId"/> (a site Admin does). Only such a caller gives or takes the Owner level, which
    /// gives the Organization Admin role and its keys: a holder of org.members.manage alone would otherwise promote
    /// itself, or demote the organization's administrator, and so gain more than it holds.
    /// </summary>
    public static async Task<bool> HoldsFullAdministrationAsync(
        IResourceAuthorizationService authorization, ClaimsPrincipal user, int organizationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(user);
        if (user.IsInRole(RoleNames.Admin)) return true;
        foreach (var key in PermissionCatalog.OrganizationAdministrationKeys)
        {
            if (!await authorization.HasPermissionAsync(user, key, organizationId, ct).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    /// <summary>The 403 answer to a caller that gives or takes the Owner level without
    /// <see cref="HoldsFullAdministrationAsync"/>; its code lets the front say it in the user's language.</summary>
    public static ObjectResult OwnerLevelRefused() => Refused(OwnerLevelMessage,
        Aetheus.Shared.Components.Organizations.OrganizationErrorCodes.OwnerLevelNeedsFullAdministration);

    /// <summary>The 403 answer to a caller that gives, takes, writes or deletes a role carrying permissions it does not hold
    /// itself on the organization (O-21 review).</summary>
    public static ObjectResult RoleRightsRefused() => Refused(RoleRightsMessage,
        Aetheus.Shared.Components.Organizations.OrganizationErrorCodes.RoleRightsNotHeld);

    public const string OwnerLevelMessage =
        "Only an organization's full administrator gives or takes the Owner level (Organization Admin).";

    public const string RoleRightsMessage =
        "You can only give, take, change or delete a role whose permissions you hold yourself in this organization.";

    public const string MemberRightsMessage =
        "This member holds a role with permissions you do not hold yourself in this organization: only an administrator holding them removes it.";

    private static ObjectResult Refused(string message, string code) => new(new ApiError { Message = message, Code = code })
    {
        StatusCode = StatusCodes.Status403Forbidden
    };
}
