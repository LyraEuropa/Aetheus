// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

/// <summary>Records a production container that stays stopped or restarting (recette R-77) as an alert with its own
/// page and an administrator notification, and publishes <c>alert.triggered</c> to the configured mail and webhook
/// channels. The same container alerted again within the notification interval is stored, not notified.</summary>
public sealed class DockerContainerStoppedNotificationHandler(
    IUserNotificationService userNotifications,
    INotificationService notifications,
    IAlertOccurrenceService occurrences) : IDomainEventHandler<DockerContainerStoppedEvent>
{
    public async Task HandleAsync(DockerContainerStoppedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var recorded = await occurrences.RecordHostAlertAsync(
            DockerContainerStoppedMonitor.RuleName, domainEvent.ServerId, domainEvent.ServerName, DockerContainerStoppedMonitor.Metric,
            domainEvent.Severity, domainEvent.Message, domainEvent.DetectedAt,
            subject: domainEvent.ContainerName, ct: ct).ConfigureAwait(false);
        if (recorded.Throttled) return;
        var payload = new
        {
            AlertId = recorded.Id,
            RuleName = DockerContainerStoppedMonitor.RuleName,
            domainEvent.ServerId,
            domainEvent.ServerName,
            Metric = DockerContainerStoppedMonitor.Metric,
            domainEvent.Severity,
            domainEvent.ContainerName,
            domainEvent.Project,
            domainEvent.Image,
            domainEvent.State,
            domainEvent.ExitCode,
            domainEvent.DownSince,
            domainEvent.Message,
            TriggeredAt = domainEvent.DetectedAt
        };
        var subject = domainEvent.State == nameof(DockerContainerStoppedMonitor.DownState.Restarting)
            ? $"Production container {domainEvent.ContainerName} is in a restart loop on server {domainEvent.ServerName}"
            : $"Production container {domainEvent.ContainerName} is stopped on server {domainEvent.ServerName}";
        await userNotifications.RecordAdministratorEventAsync(
            OomKillNotificationHandler.EventType, subject, JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
        await notifications.SendEventAsync(OomKillNotificationHandler.EventType, payload, ct).ConfigureAwait(false);
    }
}
