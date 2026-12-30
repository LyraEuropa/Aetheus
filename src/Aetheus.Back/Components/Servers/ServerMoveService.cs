// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Organizations;
using Aetheus.Back.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Servers;

/// <inheritdoc cref="IServerMoveService" />
public sealed class ServerMoveService(
    IServerMoveRepository repo,
    IOrganizationRepository organizations,
    IServerLifecycleService servers,
    IResourceAuthorizationService authz,
    IUserChangeNotifier userNotifier,
    IHubContext<ServerHub> serverHub,
    IAuditService audit,
    TimeProvider timeProvider) : IServerMoveService
{
    public async Task<ServerMovePreviewDto?> PreviewAsync(int serverId, int organizationId, CancellationToken ct = default)
    {
        var server = await repo.FindAsync(serverId, ct).ConfigureAwait(false);
        var target = await repo.FindOrganizationNameAsync(organizationId, ct).ConfigureAwait(false);
        if (server is null || target is null) return null;
        RequireAnotherOrganization(server.OrganizationId, organizationId);
        return new ServerMovePreviewDto
        {
            ServerId = server.Id,
            ServerName = server.Name,
            CurrentOrganizationName = server.Organization.Name,
            OrganizationId = organizationId,
            OrganizationName = target,
            RunnerTags = server.PipelineRunnerEnabled || server.DeploymentTargetAvailable ? TagsHelper.DeserializeTags(server.Tags) : [],
            FinishedTasks = await repo.CountTasksAsync(serverId, ct).ConfigureAwait(false),
            Blockers = await repo.GetBlockersAsync(server, organizationId, ct).ConfigureAwait(false)
        };
    }

    public async Task<bool> MoveAsync(int serverId, int organizationId, string actorUsername, CancellationToken ct = default)
    {
        var server = await repo.FindAsync(serverId, ct).ConfigureAwait(false);
        var target = await repo.FindOrganizationNameAsync(organizationId, ct).ConfigureAwait(false);
        if (server is null || target is null) return false;
        RequireAnotherOrganization(server.OrganizationId, organizationId);

        switch (await repo.MoveAsync(server, organizationId, timeProvider.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false))
        {
            case ServerMoveOutcome.AlreadyMoved:
                throw new ConflictException("The server left its organization meanwhile.", ServerMoveRefusalCodes.AlreadyMoved);
            case ServerMoveOutcome.InUse:
                throw new ConflictException("Something still uses the server in its organization.", ServerMoveRefusalCodes.InUse);
        }

        // One line for each organization.
        await audit.LogAsync("Organization.ServerMovedOut", "Organization", server.OrganizationId,
            $"Server {server.Name} (#{serverId}) moved from {server.Organization.Name} to {target} by {actorUsername}", ct).ConfigureAwait(false);
        await audit.LogAsync("Organization.ServerMovedIn", "Organization", organizationId,
            $"Server {server.Name} (#{serverId}) moved from {server.Organization.Name} to {target} by {actorUsername}", ct).ConfigureAwait(false);
        await AnnounceAsync(server.OrganizationId, organizationId, serverId, actorUsername, ct).ConfigureAwait(false);
        return true;
    }

    private static void RequireAnotherOrganization(int current, int target)
    {
        if (current == target)
            throw new ConflictException("The server is already in this organization.", ServerMoveRefusalCodes.SameOrganization);
    }

    /// <summary>The lists of both organizations change at once, and the connections of their members are closed: the groups
    /// they had joined for this server were allowed by the former organization. The client joins again with today's rights.
    /// The site administrator who moves the server keeps every right: nothing to tell them.</summary>
    private async Task AnnounceAsync(int formerOrganizationId, int organizationId, int serverId, string actorUsername, CancellationToken ct)
    {
        await serverHub.Clients.Groups([HubGroups.ServerOrg(formerOrganizationId), HubGroups.Server(serverId)]).SendAsync("ServerRemoved", serverId, ct).ConfigureAwait(false);
        // A retired server is in no list of active servers.
        if (await servers.GetServerDetailAsync(serverId, ct).ConfigureAwait(false) is { } dto)
            await serverHub.Clients.Groups([HubGroups.AllServers, HubGroups.ServerOrg(organizationId)])
                .SendAsync("ServerRegistered", dto, ct).ConfigureAwait(false);

        var members = await organizations.GetMembersForNotificationAsync(formerOrganizationId, ct).ConfigureAwait(false);
        members.AddRange(await organizations.GetMembersForNotificationAsync(organizationId, ct).ConfigureAwait(false));
        foreach (var member in members.DistinctBy(member => member.UserId)
            .Where(member => !string.Equals(member.Username, actorUsername, StringComparison.OrdinalIgnoreCase)))
        {
            authz.InvalidateRoleCache(member.Username);
            await userNotifier.NotifyPermissionsChangedAsync(member.UserId, PermissionChangeReasons.OrganizationMembership, ct).ConfigureAwait(false);
        }
    }
}
