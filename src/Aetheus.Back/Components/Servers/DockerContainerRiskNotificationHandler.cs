// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

/// <summary>Records a container with host-escape settings as an administrator notification and publishes
/// <c>alert.triggered</c> to the configured mail and webhook channels, like a sudoers drift. On a development
/// workstation (ALR-27) the alert is stored and the in-app notification is written and pushed, but no mail is sent and
/// <c>alert.triggered</c> is not published, so no channel and no AI trigger receives it.</summary>
public sealed class DockerContainerRiskNotificationHandler(
    IUserNotificationService userNotifications,
    INotificationService notifications,
    IAlertOccurrenceService occurrences) : IDomainEventHandler<DockerContainerRiskDetectedEvent>
{
    public async Task HandleAsync(DockerContainerRiskDetectedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        // One alert per container: a risk on another container is not the same alert, even under the same name.
        var recorded = await occurrences.RecordHostAlertAsync(
            DockerContainerRiskMonitor.RuleName, domainEvent.ServerId, domainEvent.ServerName, DockerContainerRiskMonitor.Metric,
            domainEvent.Severity, domainEvent.Message, domainEvent.DetectedAt, subject: SubjectOf(domainEvent),
            withoutNotification: domainEvent.DevelopmentWorkstation, ct: ct)
            .ConfigureAwait(false);
        if (recorded.Throttled) return;
        var payload = new
        {
            AlertId = recorded.Id,
            RuleName = DockerContainerRiskMonitor.RuleName,
            domainEvent.ServerId,
            domainEvent.ServerName,
            Metric = DockerContainerRiskMonitor.Metric,
            domainEvent.Severity,
            domainEvent.ContainerName,
            domainEvent.Image,
            domainEvent.Risks,
            domainEvent.Message,
            domainEvent.IsChange,
            domainEvent.ChangedParts,
            TriggeredAt = domainEvent.DetectedAt
        };
        var subject = domainEvent.IsChange
            ? $"Sec-Audit: container {domainEvent.ContainerName} changed its host access on server {domainEvent.ServerName}"
            : $"Sec-Audit: container {domainEvent.ContainerName} has host access on server {domainEvent.ServerName}";
        await userNotifications.RecordAdministratorEventAsync(
            SudoersDriftNotificationHandler.EventType, subject, JsonSerializer.Serialize(payload), ct,
            domainEvent.DevelopmentWorkstation ? WorkstationMailReason : null).ConfigureAwait(false);
        if (domainEvent.DevelopmentWorkstation) return;
        await notifications.SendEventAsync(SudoersDriftNotificationHandler.EventType, payload, ct).ConfigureAwait(false);
    }

    /// <summary>What the six-hour throttle compares: the name alone would hold back the alert of another container
    /// started under a name alerted shortly before, or of the same one started again with another host access. The name is cut so that the identity always fits.</summary>
    private static string SubjectOf(DockerContainerRiskDetectedEvent domainEvent)
    {
        if (domainEvent.Identity is not { } identity) return domainEvent.ContainerName;
        var name = domainEvent.ContainerName;
        return $"{(name.Length <= SubjectNameLength ? name : name[..SubjectNameLength])}#{identity}";
    }

    private const int SubjectNameLength = 160;

    private const string WorkstationMailReason =
        "E-mail not sent: the server is declared a development workstation.";
}
