// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

/// <summary>O-36: records a server whose dpkg was left half-done, or whose package state its agent could not read (so its
/// scheduled reboot was not done), as an alert with its own page and an administrator notification, and publishes
/// <c>alert.triggered</c> to the configured mail and webhook channels. The same server alerted again within the notification interval is stored, not notified.</summary>
public sealed class HostPackagesInterruptedNotificationHandler(
    IUserNotificationService userNotifications,
    INotificationService notifications,
    IAlertOccurrenceService occurrences) : IDomainEventHandler<HostPackagesInterruptedEvent>
{
    internal const string RuleName = "Packages";
    internal const string Metric = "DpkgInterrupted";
    internal const string UnknownMetric = "PackageStateUnknown";
    internal const string Severity = "Warning";

    public async Task HandleAsync(HostPackagesInterruptedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var metric = domainEvent.StateUnknown ? UnknownMetric : Metric;
        var recorded = await occurrences.RecordHostAlertAsync(
            RuleName, domainEvent.ServerId, domainEvent.ServerName, metric, Severity, domainEvent.Message, domainEvent.DetectedAt,
            ct: ct).ConfigureAwait(false);
        if (recorded.Throttled) return;
        var payload = new
        {
            AlertId = recorded.Id,
            RuleName,
            domainEvent.ServerId,
            domainEvent.ServerName,
            Metric = metric,
            Severity,
            domainEvent.Occurrence,
            domainEvent.Message,
            TriggeredAt = domainEvent.DetectedAt
        };
        await userNotifications.RecordAdministratorEventAsync(
            OomKillNotificationHandler.EventType,
            domainEvent.StateUnknown
                ? $"Package state unreadable on server {domainEvent.ServerName}: no scheduled reboot"
                : $"Packages left half-installed on server {domainEvent.ServerName}: no scheduled reboot",
            JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
        await notifications.SendEventAsync(OomKillNotificationHandler.EventType, payload, ct).ConfigureAwait(false);
    }
}
