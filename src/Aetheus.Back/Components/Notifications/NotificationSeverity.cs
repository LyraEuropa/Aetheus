// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Notifications.MailTemplates;

namespace Aetheus.Back.Components.Notifications;

/// <summary>
/// The severity shown on a notification of the inbox and the bell. An alert (<c>alert.triggered</c>) carries
/// its own in its payload (<c>Severity</c>: the name <c>Info</c>, <c>Warning</c> or <c>Critical</c>, or the number of
/// <see cref="AlertSeverity"/>); a vulnerability digest is Critical when its mail banner is red (a Critical or exploited
/// vulnerability); every other event type has the fixed severity of its catalogue entry
/// (<see cref="NotificationEventTypes"/>), or none, in which case no badge is shown. Nothing is guessed: an unreadable
/// payload or an unknown value gives no severity.
/// </summary>
internal static class NotificationSeverity
{
    private const string AlertEventType = "alert.triggered";

    public static AlertSeverity? Resolve(string eventType, string? payloadJson)
    {
        if (string.Equals(eventType, AlertEventType, StringComparison.Ordinal))
            return Read(payloadJson, FromPayload);
        var fixedSeverity = NotificationEventTypes.Find(eventType)?.Severity;
        if (string.Equals(eventType, CveDetectedMail.EventType, StringComparison.Ordinal) && fixedSeverity is not null
            && Read(payloadJson, root => CveDetectedMail.WorstSeverity(root) == "Critical" ? AlertSeverity.Critical : null) is { } worst)
            return worst;
        return fixedSeverity;
    }

    private static AlertSeverity? Read(string? payloadJson, Func<JsonElement, AlertSeverity?> pick)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object ? pick(document.RootElement) : null;
        }
        catch (JsonException)
        {
            // A payload that is not JSON has no severity; the notification is still listed.
            return null;
        }
    }

    private static AlertSeverity? FromPayload(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "Severity", StringComparison.OrdinalIgnoreCase)) continue;
            return property.Value.ValueKind switch
            {
                JsonValueKind.String when Enum.TryParse<AlertSeverity>(property.Value.GetString(), ignoreCase: true, out var named)
                    && Enum.IsDefined(named) => named,
                JsonValueKind.Number when property.Value.TryGetInt32(out var number)
                    && Enum.IsDefined(typeof(AlertSeverity), number) => (AlertSeverity)number,
                _ => null
            };
        }
        return null;
    }
}
