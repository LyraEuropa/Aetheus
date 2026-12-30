// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Alerts;

/// <summary>
/// One alert that fired, as the alert page and the notification mail's button show it (recette R-52).
/// <see cref="Metric"/> is a <c>MetricType</c> name for a rule alert and the name of the host-security
/// check otherwise; the front words both.
/// </summary>
public sealed record AlertOccurrenceDto
{
    public long Id { get; init; }
    public int? AlertRuleId { get; init; }
    public string RuleName { get; init; } = string.Empty;

    /// <summary>Null when the occurrence is not a rule alert, or when its rule was deleted since.</summary>
    public bool? RuleIsEnabled { get; init; }

    public int? ServerId { get; init; }
    public string? ServerName { get; init; }
    public string Metric { get; init; } = string.Empty;
    public ComparisonOperator? Operator { get; init; }
    public double? Threshold { get; init; }
    public double? ObservedValue { get; init; }
    public int? SustainedSeconds { get; init; }
    public AlertSeverity Severity { get; init; }
    public string? Message { get; init; }
    public DateTime TriggeredAt { get; init; }
}

/// <summary>What a producer states when an alert fires: the service stamps it with an identifier.</summary>
public sealed record NewAlertOccurrence
{
    public int? AlertRuleId { get; init; }
    public string RuleName { get; init; } = string.Empty;
    public int? ServerId { get; init; }
    public string? ServerName { get; init; }
    public string Metric { get; init; } = string.Empty;
    public ComparisonOperator? Operator { get; init; }
    public double? Threshold { get; init; }
    public double? ObservedValue { get; init; }
    public int? SustainedSeconds { get; init; }
    public AlertSeverity Severity { get; init; }
    public string? Message { get; init; }
    public DateTime TriggeredAt { get; init; }

    /// <summary>What the alert is about within its rule, server and metric when one producer raises several distinct
    /// alerts there (the container of a per-container alert); null when the rule, server and metric name it.</summary>
    public string? Subject { get; init; }

    /// <summary>The producer sends no mail and no channel message for this one, at most an in-app notification: it is
    /// stored without a notification time, so it is neither held back nor holds back the notification of a later one.</summary>
    public bool WithoutNotification { get; init; }
}

/// <summary>The stored alert: its identifier (null when it could not be stored) and whether its user notification
/// and channel dispatch are held back, the same alert having been notified within the notification interval.</summary>
public readonly record struct RecordedAlertOccurrence(long? Id, bool Throttled);
