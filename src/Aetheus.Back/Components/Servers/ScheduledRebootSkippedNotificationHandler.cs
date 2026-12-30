// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

/// <summary>User decision of 2026-12-21: records a scheduled reboot that was not done as an alert with its own page and an
/// administrator notification, and publishes <c>alert.triggered</c> to the configured mail and webhook channels. The same
/// server alerted again within the notification interval is stored, not notified.</summary>
public sealed class ScheduledRebootSkippedNotificationHandler(
    IUserNotificationService userNotifications,
    INotificationService notifications,
    IAlertOccurrenceService occurrences) : IDomainEventHandler<ScheduledRebootSkippedEvent>
{
    internal const string RuleName = "Reboot";
    internal const string Metric = "ScheduledRebootSkipped";
    internal const string Severity = "Warning";

    public async Task HandleAsync(ScheduledRebootSkippedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var recorded = await occurrences.RecordHostAlertAsync(
            RuleName, domainEvent.ServerId, domainEvent.ServerName, Metric, Severity, domainEvent.Message, domainEvent.DetectedAt,
            ct: ct).ConfigureAwait(false);
        if (recorded.Throttled) return;
        var payload = new
        {
            AlertId = recorded.Id,
            RuleName,
            domainEvent.ServerId,
            domainEvent.ServerName,
            Metric,
            Severity,
            domainEvent.Occurrence,
            Reason = domainEvent.Reason.ToString(),
            domainEvent.Message,
            TriggeredAt = domainEvent.DetectedAt
        };
        await userNotifications.RecordAdministratorEventAsync(
            OomKillNotificationHandler.EventType, $"Scheduled reboot not done on server {domainEvent.ServerName}",
            JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
        await notifications.SendEventAsync(OomKillNotificationHandler.EventType, payload, ct).ConfigureAwait(false);
    }
}
