// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// PLAN-010 lot 1: raises a Sec-Audit alert per container whose host-escape settings (privileged, Docker
/// socket, host PID or network, dangerous capabilities) its Aetheus role does not explain. The alerted
/// state of each container is kept on the server (<see cref="Server.DockerRiskAlertedJson"/>), as the
/// sudoers drift keeps its fingerprint: a container is alerted when first seen so and when its settings
/// change, and stays quiet while they do not. The remembered fingerprint of a container (with the time it
/// was last listed) survives its disappearance for <see cref="Retention"/>: a container recreated under the
/// same name with the same settings within that time (a QA stack torn down and raised again) is not a
/// change and raises nothing, with other settings it raises the "changed" alert, and after the retention it
/// is alerted again as first seen; older entries are dropped. A container whose risks became none is
/// forgotten at once, so a later return of the risk alerts again. A container the agent could not inspect
/// keeps its previous state (unknown is never read as clean), and a heartbeat with no inspected container
/// changes nothing. The last-listed time of a container still present is refreshed at most once per
/// <see cref="LastSeenRefreshInterval"/>, so the state is not rewritten on every heartbeat.
/// </summary>
internal sealed class DockerContainerRiskMonitor(
    IHubContext<AlertHub> alertHub,
    TimeProvider timeProvider,
    IDomainEventDispatcher? domainEvents,
    ILogger logger)
{
    internal const string RuleName = "Sec-Audit";
    internal const string Metric = "DockerContainerRisk";

    /// <summary>How long the alerted state of a container that is no longer listed is remembered.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Minimum age of the stored last-listed time before a heartbeat refreshes it.</summary>
    internal static readonly TimeSpan LastSeenRefreshInterval = TimeSpan.FromDays(1);

    /// <returns>Whether <see cref="Server.DockerRiskAlertedJson"/> changed and must be saved.</returns>
    public async Task<bool> CheckAsync(Server server, IReadOnlyList<DockerContainerDto> containers, CancellationToken ct)
    {
        if (!containers.Any(c => c.SecurityInspected)) return false;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = Read(server.DockerRiskAlertedJson, now);
        var current = new SortedDictionary<string, AlertedState>(previous, StringComparer.Ordinal);
        var raised = new List<(DockerContainerDto Container, DockerContainerRisks Unexpected, bool IsChange)>();
        foreach (var container in containers)
        {
            var key = string.IsNullOrEmpty(container.Name) ? container.ContainerId : container.Name;
            if (!container.SecurityInspected)
            {
                if (previous.TryGetValue(key, out var kept)) current[key] = Refreshed(kept, kept.Fingerprint, now);
                continue;
            }
            var unexpected = DockerContainerSecurity.UnexpectedRisks(container);
            if (unexpected == DockerContainerRisks.None)
            {
                current.Remove(key);
                continue;
            }
            var fingerprint = Fingerprint(unexpected, container.DangerousCapabilities);
            previous.TryGetValue(key, out var before);
            current[key] = Refreshed(before, fingerprint, now);
            if (before is null)
                raised.Add((container, unexpected, false));
            else if (!string.Equals(before.Fingerprint, fingerprint, StringComparison.Ordinal))
                raised.Add((container, unexpected, true));
        }

        var json = current.Count == 0 ? null : JsonSerializer.Serialize(current);
        var changed = !string.Equals(server.DockerRiskAlertedJson, json, StringComparison.Ordinal);
        server.DockerRiskAlertedJson = json;
        foreach (var (container, unexpected, isChange) in raised)
            await RaiseAsync(server, container, unexpected, isChange, now, ct).ConfigureAwait(false);
        return changed;
    }

    internal static string Fingerprint(DockerContainerRisks unexpected, string dangerousCapabilities) =>
        $"{(int)unexpected}|{dangerousCapabilities}";

    internal static string Describe(DockerContainerRisks unexpected, string dangerousCapabilities)
    {
        var parts = new List<string>();
        if (unexpected.HasFlag(DockerContainerRisks.Privileged)) parts.Add("privileged");
        if (unexpected.HasFlag(DockerContainerRisks.DockerSocket)) parts.Add("Docker socket mounted");
        if (unexpected.HasFlag(DockerContainerRisks.HostPid)) parts.Add("host PID namespace");
        if (unexpected.HasFlag(DockerContainerRisks.HostNetwork)) parts.Add("host network");
        if (unexpected.HasFlag(DockerContainerRisks.DangerousCapabilities)) parts.Add($"capabilities {dangerousCapabilities}");
        return string.Join(", ", parts);
    }

    private async Task RaiseAsync(
        Server server, DockerContainerDto container, DockerContainerRisks unexpected, bool isChange, DateTime now,
        CancellationToken ct)
    {
        var risks = Describe(unexpected, container.DangerousCapabilities);
        var severity = DockerContainerSecurity.IsCritical(unexpected, container.DangerousCapabilities) ? "Critical" : "Warning";
        var message = $"Container {container.Name} ({container.Image}) {(isChange ? "now runs" : "runs")} with host access: "
                      + $"{risks}. Verify it is intended.";
        logger.LogWarning(
            "Docker container risk on server {ServerId} ({ServerName}): {Container} {Risks}{Change}",
            server.Id, server.Name, container.Name, risks, isChange ? " (changed)" : string.Empty);
        await alertHub.Clients.Group(HubGroups.Alerts).SendAsync("AlertTriggered", new AlertTriggeredDto
        {
            RuleName = RuleName,
            ServerId = server.Id,
            ServerName = server.Name,
            Metric = Metric,
            Severity = severity,
            Message = message,
            TriggeredAt = now
        }, ct).ConfigureAwait(false);
        // Awaited, observer semantics: a handler failure is logged by the dispatcher and the heartbeat goes on.
        if (domainEvents is not null)
        {
            await domainEvents.DispatchAsync(new DockerContainerRiskDetectedEvent(
                server.Id, server.Name, container.Name, container.Image, risks, severity, message, isChange, now), ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the stored state while the container was listed recently; stamps the current time when
    /// the fingerprint changed or the stored time is older than <see cref="LastSeenRefreshInterval"/>.</summary>
    private static AlertedState Refreshed(AlertedState? stored, string fingerprint, DateTime now) =>
        stored is not null
        && string.Equals(stored.Fingerprint, fingerprint, StringComparison.Ordinal)
        && now - stored.LastSeenUtc < LastSeenRefreshInterval
            ? stored
            : new AlertedState(fingerprint, now);

    /// <summary>Reads the stored state, dropping entries last listed more than <see cref="Retention"/> ago.
    /// Accepts the current format (name to fingerprint and last-listed time) and the former one (name to
    /// fingerprint string, read as last listed now); an unreadable value is an empty state.</summary>
    private static Dictionary<string, AlertedState> Read(string? json, DateTime now)
    {
        var state = new Dictionary<string, AlertedState>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return state;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return state;
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var parsed = ReadEntry(entry.Value, now);
                if (parsed is not null && now - parsed.LastSeenUtc <= Retention) state[entry.Name] = parsed;
            }
            return state;
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static AlertedState? ReadEntry(JsonElement value, DateTime now)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() is { Length: > 0 } legacy ? new AlertedState(legacy, now) : null;
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty(FingerprintProperty, out var fingerprint)
            || fingerprint.ValueKind != JsonValueKind.String
            || fingerprint.GetString() is not { Length: > 0 } text
            || !value.TryGetProperty(LastSeenProperty, out var lastSeen)
            || !lastSeen.TryGetDateTimeOffset(out var seen))
            return null;
        return new AlertedState(text, seen.UtcDateTime);
    }

    private const string FingerprintProperty = "fingerprint";
    private const string LastSeenProperty = "lastSeenUtc";

    private sealed record AlertedState(
        [property: JsonPropertyName(FingerprintProperty)] string Fingerprint,
        [property: JsonPropertyName(LastSeenProperty)] DateTime LastSeenUtc);
}
