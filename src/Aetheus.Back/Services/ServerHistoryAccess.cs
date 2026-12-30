// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>
/// Who reads what a server did (ORG25-3): its tasks, their logs and its line in the retired list. The right on the server
/// itself, or, for the row a move leaves in the former organization, the same right held there. Only for reads: an action
/// asks <see cref="IResourceAuthorizationService"/> directly, which refuses that row.
/// </summary>
internal static class ServerHistoryAccess
{
    public static Task<bool> CanReadServerHistoryAsync(
        this IResourceAuthorizationService authorization, ClaimsPrincipal user, int serverId, CancellationToken ct = default) =>
        authorization.HoldsOnServerHistoryAsync(user, serverId, Permission.Read, ct);

    public static async Task<bool> HoldsOnServerHistoryAsync(
        this IResourceAuthorizationService authorization, ClaimsPrincipal user, int serverId, Permission required, CancellationToken ct = default) =>
        await authorization.HasPermissionAsync(user, ResourceType.Server, serverId, required, ct).ConfigureAwait(false)
        || await authorization.HasMovedAwayServerPermissionAsync(user, serverId, required, ct).ConfigureAwait(false);

    public static async Task<bool> HoldsOnServerHistoryAsync(
        this IResourceAuthorizationService authorization, ClaimsPrincipal user, int serverId, string permissionKey, CancellationToken ct = default) =>
        await authorization.HasPermissionAsync(user, permissionKey, serverId, ct).ConfigureAwait(false)
        || await authorization.HasMovedAwayServerPermissionAsync(user, serverId, permissionKey, ct).ConfigureAwait(false);

    /// <summary>The servers whose history a list may show the user; null for every one.</summary>
    public static async Task<List<int>?> GetReadableServerHistoryIdsAsync(
        this IResourceAuthorizationService authorization, ClaimsPrincipal user, CancellationToken ct = default)
    {
        var servers = await authorization.GetAccessibleResourceIdsAsync(user, ResourceType.Server, Permission.Read, ct).ConfigureAwait(false);
        if (servers is null) return null;
        var movedAway = await authorization.GetMovedAwayServerIdsAsync(user, ct).ConfigureAwait(false);
        return movedAway.Length == 0 ? servers : [.. servers, .. movedAway];
    }
}
