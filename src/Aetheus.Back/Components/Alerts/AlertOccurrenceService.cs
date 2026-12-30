// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Alerts;

public sealed class AlertOccurrenceService(
    IAlertOccurrenceRepository repo,
    ILogger<AlertOccurrenceService> logger) : IAlertOccurrenceService
{
    /// <summary>User decision 2026-12-07: the same alert (rule name, server, metric and subject) is notified at most
    /// once in this interval, unless it rises (<see cref="Rises"/>).</summary>
    internal static readonly TimeSpan NotificationInterval = TimeSpan.FromHours(6);

    private const int RuleNameLength = 200;
    private const int ServerNameLength = 200;
    private const int MetricLength = 100;
    private const int MessageLength = 4000;
    private const int SubjectLength = 200;

    public async Task<RecordedAlertOccurrence> RecordAsync(NewAlertOccurrence occurrence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        var entity = new AlertOccurrence
        {
            AlertRuleId = occurrence.AlertRuleId,
            RuleName = Truncate(occurrence.RuleName, RuleNameLength),
            ServerId = occurrence.ServerId,
            ServerName = occurrence.ServerName is null ? null : Truncate(occurrence.ServerName, ServerNameLength),
            Metric = Truncate(occurrence.Metric, MetricLength),
            Operator = occurrence.Operator,
            Threshold = occurrence.Threshold,
            ObservedValue = occurrence.ObservedValue,
            SustainedSeconds = occurrence.SustainedSeconds,
            Severity = occurrence.Severity,
            Message = occurrence.Message is null ? null : Truncate(occurrence.Message, MessageLength),
            TriggeredAt = occurrence.TriggeredAt,
            Subject = occurrence.Subject is null ? null : Truncate(occurrence.Subject, SubjectLength)
        };
        var throttled = false;
        try
        {
            var lastNotified = occurrence.WithoutNotification
                ? null
                : await repo.GetLastNotifiedAsync(
                    entity.RuleName, entity.ServerId, entity.Metric, entity.Subject,
                    entity.TriggeredAt - NotificationInterval, ct).ConfigureAwait(false);
            throttled = lastNotified is not null && !Rises(lastNotified, entity);
            entity.NotifiedAt = throttled || occurrence.WithoutNotification ? null : entity.TriggeredAt;
            await repo.AddAsync(entity, ct).ConfigureAwait(false);
            if (throttled && lastNotified is not null)
            {
                logger.LogInformation(
                    "Alert '{RuleName}' on server {ServerId} ({Metric}) was notified at {NotifiedAt}; its notification is held back",
                    entity.RuleName, entity.ServerId, entity.Metric, lastNotified.NotifiedAt);
            }
            return new RecordedAlertOccurrence(entity.Id, throttled);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is DbUpdateException or System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            // Mandatory catch: the occurrence only gives the alert its page; the mail, the webhook and the toast
            // must still go out when the database refuses the row (or the read of the last notified one).
            logger.LogWarning(ex,
                "Alert '{RuleName}' on server {ServerId} could not be stored; it is emitted without its page",
                entity.RuleName, entity.ServerId);
            return new RecordedAlertOccurrence(null, Throttled: false);
        }
    }

    /// <summary>Whether <paramref name="current"/> rises above the last notified occurrence of the same alert: a higher
    /// severity, or a value beyond the notified one (lower for a rule that fires below its threshold, higher
    /// otherwise, such as more containers without a limit). A value missing on either side does not rise.</summary>
    internal static bool Rises(AlertOccurrence lastNotified, AlertOccurrence current)
    {
        ArgumentNullException.ThrowIfNull(lastNotified);
        ArgumentNullException.ThrowIfNull(current);
        if (current.Severity > lastNotified.Severity) return true;
        if (current.ObservedValue is not { } value || lastNotified.ObservedValue is not { } notified) return false;
        return current.Operator is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual
            ? value < notified
            : value > notified;
    }

    public async Task<AlertOccurrenceDto?> GetAsync(long id, CancellationToken ct = default)
    {
        var occurrence = await repo.GetByIdAsync(id, ct).ConfigureAwait(false);
        return occurrence is null ? null : new AlertOccurrenceDto
        {
            Id = occurrence.Id,
            AlertRuleId = occurrence.AlertRuleId,
            RuleName = occurrence.RuleName,
            RuleIsEnabled = occurrence.AlertRule?.IsEnabled,
            ServerId = occurrence.ServerId,
            ServerName = occurrence.ServerName,
            Metric = occurrence.Metric,
            Operator = occurrence.Operator,
            Threshold = occurrence.Threshold,
            ObservedValue = occurrence.ObservedValue,
            SustainedSeconds = occurrence.SustainedSeconds,
            Severity = occurrence.Severity,
            Message = occurrence.Message,
            TriggeredAt = occurrence.TriggeredAt
        };
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
