// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

internal static class ResourceAuthorizationServiceExtensions
{
    /// <summary>
    /// The organization a new resource goes to (ORG25-2): the one the request names, else the one chosen for the site,
    /// else the only one the caller may create it in. With several and none named, the creation is refused with
    /// <see cref="OrganizationRequired"/>: the server never picks one silently. The caller still checks the right to
    /// create there (<see cref="IResourceAuthorizationService.CanCreateInOrganizationAsync"/>).
    /// </summary>
    public static async Task<int> RequireCreationOrganizationAsync(
        this IResourceAuthorizationService authorization,
        ClaimsPrincipal user,
        ResourceType resourceType,
        int? requestedOrganizationId,
        CancellationToken ct)
    {
        if (requestedOrganizationId is not { } named)
            return await authorization.ResolveCreationOrganizationAsync(user, resourceType, ct).ConfigureAwait(false)
                ?? throw OrganizationRequired();
        // A site-wide Admin may create anywhere, so only the organization's existence is left to check. Anyone else is
        // refused by its rights, which do not say whether the organization exists.
        if (user.IsInRole(RoleNames.Admin) && !await authorization.CanSelectOrganizationAsync(user, named, ct).ConfigureAwait(false))
            throw new NotFoundException($"Organization {named} was not found.");
        return named;
    }

    /// <summary>
    /// Refuses (400) a new resource without an owner while an organization is chosen for the site (ORG25-2): it would
    /// belong to no organization, so to none of the lists the caller is looking at. Owned means by a project, by a project
    /// server, or by an environment of a project. With every organization chosen, a site-wide Admin may still create a
    /// resource for the whole platform; the caller's right to do so is checked apart.
    /// </summary>
    public static async Task RequireOwnerInChosenOrganizationAsync(
        this IResourceAuthorizationService authorization,
        int? projectId,
        int? environmentId,
        int? projectServerId,
        CancellationToken ct)
    {
        if (authorization.SelectedOrganizationId is null || projectId is not null || projectServerId is not null)
            return;
        if (environmentId is { } environment
            && await authorization.GetResourceOrganizationIdAsync(ResourceType.Environment, environment, ct).ConfigureAwait(false) is not null)
            return;
        throw OwnerRequired();
    }

    /// <summary>
    /// The same rule for a change of owner: a resource an organization owns does not leave it for the whole platform while
    /// an organization is chosen. One that has no owner already may be edited as it is.
    /// </summary>
    public static async Task RequireOwnerKeptAsync(
        this IResourceAuthorizationService authorization,
        ResourceType resourceType,
        int resourceId,
        int? projectId,
        int? environmentId,
        int? projectServerId,
        CancellationToken ct)
    {
        if (authorization.SelectedOrganizationId is null
            || await authorization.GetResourceOrganizationIdAsync(resourceType, resourceId, ct).ConfigureAwait(false) is null)
            return;
        await authorization.RequireOwnerInChosenOrganizationAsync(projectId, environmentId, projectServerId, ct).ConfigureAwait(false);
    }

    /// <summary>The refusal (400) of a resource without an owner while an organization is chosen.</summary>
    public static BadRequestException OwnerRequired() => new(
        "Choose the project (or the organization) the resource belongs to: with an organization chosen for the site, nothing is created for the whole platform.",
        code: Aetheus.Shared.Components.Organizations.OrganizationErrorCodes.OwnerRequired);

    /// <summary>The refusal (400) of a creation that names no organization while several are possible.</summary>
    public static BadRequestException OrganizationRequired() => new(
        "Choose the organization the new resource belongs to.",
        code: Aetheus.Shared.Components.Organizations.OrganizationErrorCodes.OrganizationRequired);

    public static async Task<bool> CanAccessAllAsync(
        this IResourceAuthorizationService authorization,
        ClaimsPrincipal user,
        ResourceType resourceType,
        Permission permission,
        IEnumerable<int> resourceIds,
        CancellationToken ct)
    {
        var requestedIds = resourceIds.Distinct().ToList();
        if (requestedIds.Count == 0) return true;

        var accessibleIds = await authorization
            .GetAccessibleResourceIdsAsync(user, resourceType, permission, ct)
            .ConfigureAwait(false);
        return accessibleIds is null || requestedIds.All(accessibleIds.Contains);
    }
}
