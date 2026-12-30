// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Servers;

/// <summary>The live <c>AlertTriggered</c> push of the heartbeat monitors of a server (memory, risks, stopped
/// containers, OOM kills, SSH configuration, sudoers drift) to the clients of the alerts group.</summary>
internal static class ServerAlertBroadcast
{
    public static Task SendServerAlertAsync(
        this IHubContext<AlertHub> alertHub,
        Server server,
        string ruleName,
        string metric,
        string severity,
        string message,
        DateTime now,
        CancellationToken ct) =>
        alertHub.Clients.Group(HubGroups.Alerts).SendAsync("AlertTriggered", new AlertTriggeredDto
        {
            RuleName = ruleName,
            ServerId = server.Id,
            ServerName = server.Name,
            Metric = metric,
            Severity = severity,
            Message = message,
            TriggeredAt = now
        }, ct);
}
