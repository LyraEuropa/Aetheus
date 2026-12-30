// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

/// <summary>Records a container that needs more memory than its limit (or a first limit) as an alert with its own
/// page and an administrator notification, and publishes <c>alert.triggered</c> to the configured mail and webhook
/// channels, like a container risk.</summary>
public sealed class DockerContainerMemoryNotificationHandler(
    IUserNotificationService userNotifications,
    INotificationService notifications,
    IAlertOccurrenceService occurrences) : IDomainEventHandler<DockerContainerMemoryAlertEvent>
{
    public async Task HandleAsync(DockerContainerMemoryAlertEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        // The grouped "without a limit" alert is one per server, measured by its container count (a new container
        // without a limit notifies again at once); a near-limit or killed container is an alert of its own.
        var withoutLimit = domainEvent.State == nameof(DockerContainerMemoryMonitor.MemoryState.NoLimit);
        var recorded = await occurrences.RecordHostAlertAsync(
            DockerContainerMemoryMonitor.RuleName, domainEvent.ServerId, domainEvent.ServerName, DockerContainerMemoryMonitor.Metric,
            domainEvent.Severity, domainEvent.Message, domainEvent.DetectedAt,
            subject: withoutLimit ? null : domainEvent.ContainerName,
            observedValue: withoutLimit ? domainEvent.ContainerCount : null,
            ct: ct).ConfigureAwait(false);
        if (recorded.Throttled) return;
        var payload = new
        {
            AlertId = recorded.Id,
            RuleName = DockerContainerMemoryMonitor.RuleName,
            domainEvent.ServerId,
            domainEvent.ServerName,
            Metric = DockerContainerMemoryMonitor.Metric,
            domainEvent.Severity,
            domainEvent.ContainerName,
            domainEvent.ContainerCount,
            domainEvent.Image,
            domainEvent.State,
            domainEvent.UsageMb,
            domainEvent.LimitMb,
            domainEvent.Message,
            TriggeredAt = domainEvent.DetectedAt
        };
        var subject = withoutLimit
            ? DescribeWithoutLimit(domainEvent)
            : $"Container {domainEvent.ContainerName} needs a larger memory limit on server {domainEvent.ServerName}";
        await userNotifications.RecordAdministratorEventAsync(
            OomKillNotificationHandler.EventType, subject, JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
        await notifications.SendEventAsync(OomKillNotificationHandler.EventType, payload, ct).ConfigureAwait(false);
    }

    /// <summary>The most containers the subject of the grouped "without a limit" notification names; the others are counted.</summary>
    internal const int NamedInSubject = 5;

    /// <summary>The subject of the grouped notification: the count, then the first <see cref="NamedInSubject"/> container
    /// names (the event carries them sorted and comma separated), then "and N more" for the rest.</summary>
    internal static string DescribeWithoutLimit(DockerContainerMemoryAlertEvent domainEvent)
    {
        var names = domainEvent.ContainerName
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(NamedInSubject)
            .ToList();
        var subject = $"{domainEvent.ContainerCount} container(s) run without a memory limit on server {domainEvent.ServerName}";
        if (names.Count == 0) return subject;
        var more = domainEvent.ContainerCount - names.Count;
        return more > 0
            ? $"{subject}: {string.Join(", ", names)} and {more} more"
            : $"{subject}: {string.Join(", ", names)}";
    }
}
