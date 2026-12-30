// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// PLAN-010 lot 1: raises a Sec-Audit alert per container whose host-escape settings
/// (<see cref="DockerContainerRisks"/>) its Aetheus role does not explain. The alerted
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
/// <para>A name proves nothing: the state also holds the image's content identifier and the hash of the command, and a
/// container that differs in either raises the "changed" alert, a routine image update included (one alert per
/// container and server). An agent that does not report them is compared on the settings alone, and the ones already
/// known are kept.</para>
/// <para>A state stored before its agent reported them takes them from the container listed under that name without a new
/// alert, so an update of Aetheus does not mail every open alert again: only when the settings that agent could read are
/// the same, the severity does not rise, and the name was last listed within <see cref="AdoptionWindow"/>.</para>
/// <para>ALR-27: on a declared development workstation (<see cref="Server.DevelopmentWorkstation"/>) a risk is raised as
/// anywhere (stored alert, live list, server page, in-app notification) but sends no mail and no channel message. The
/// state keeps that they were withheld, so the container is raised again, and then mailed, once the server is no longer
/// declared so.</para>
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

    /// <summary>How recently a name must have been listed for its stored state to take the image and command now reported
    /// under it. Bounds the time in which another container could pass for the one alerted before the update.</summary>
    internal static readonly TimeSpan AdoptionWindow = TimeSpan.FromDays(7);

    /// <returns>Whether <see cref="Server.DockerRiskAlertedJson"/> changed and must be saved.</returns>
    public async Task<bool> CheckAsync(Server server, IReadOnlyList<DockerContainerDto> containers, CancellationToken ct)
    {
        if (!containers.Any(c => c.SecurityInspected)) return false;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = Read(server.DockerRiskAlertedJson, now);
        var current = new SortedDictionary<string, AlertedState>(previous, StringComparer.Ordinal);
        var raised = new List<(DockerContainerDto Container, DockerContainerRisks Unexpected, string? ChangedParts)>();
        foreach (var container in containers)
        {
            var key = string.IsNullOrEmpty(container.Name) ? container.ContainerId : container.Name;
            if (!container.SecurityInspected)
            {
                if (previous.TryGetValue(key, out var kept)) current[key] = Refreshed(kept, kept, now);
                continue;
            }
            var unexpected = DockerContainerSecurity.UnexpectedRisks(container);
            if (unexpected == DockerContainerRisks.None)
            {
                current.Remove(key);
                continue;
            }
            previous.TryGetValue(key, out var before);
            var seen = StateOf(container, unexpected, before, now);
            var (alerts, changedParts) = DecideAlert(server, container, unexpected, before, seen, now);
            var withheld = alerts ? server.DevelopmentWorkstation : before?.Withheld ?? false;
            current[key] = Refreshed(before, seen with { Withheld = withheld }, now);
            if (alerts) raised.Add((container, unexpected, changedParts));
        }

        var json = current.Count == 0 ? null : JsonSerializer.Serialize(current);
        var changed = !string.Equals(server.DockerRiskAlertedJson, json, StringComparison.Ordinal);
        server.DockerRiskAlertedJson = json;
        foreach (var (container, unexpected, changedParts) in raised)
            await RaiseAsync(server, container, unexpected, changedParts, now, ct).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Whether the container is alerted now, and what changed since its last alert (null when it is alerted as
    /// first seen, or not at all).</summary>
    private (bool Alerts, string? ChangedParts) DecideAlert(
        Server server, DockerContainerDto container, DockerContainerRisks unexpected, AlertedState? before, AlertedState seen, DateTime now)
    {
        // The mail and channel messages a development workstation withheld are due once the server is no longer declared so.
        if (before is null || (before.Withheld && !server.DevelopmentWorkstation)) return (true, null);
        if (Adopts(before, seen, unexpected, container.DangerousCapabilities, now))
        {
            logger.LogInformation(
                "Docker container risk on server {ServerId}: the alert of {Container} now also covers its image {Image} and its command",
                server.Id, container.Name, container.Image);
            return (false, null);
        }
        return ChangedParts(before, seen) is { Length: > 0 } parts ? (true, parts) : (false, null);
    }

    internal static string Fingerprint(DockerContainerRisks unexpected, string dangerousCapabilities) =>
        $"{(int)unexpected}|{dangerousCapabilities}";

    private static AlertedState StateOf(
        DockerContainerDto container, DockerContainerRisks unexpected, AlertedState? before, DateTime now)
    {
        var fingerprint = Fingerprint(unexpected, container.DangerousCapabilities);
        return HasIdentity(container)
            ? new AlertedState(fingerprint, now, container.ImageId, container.CommandHash)
            : new AlertedState(fingerprint, now, before?.ImageId, before?.CommandHash);
    }

    private static bool HasIdentity(DockerContainerDto container) =>
        container.ImageId.Length > 0 && container.CommandHash.Length > 0;

    /// <summary>Whether <paramref name="before"/>, stored without image and command, is taken to be the container now
    /// reported with them. The flags its agent could not read then are left out of the comparison, unless they make the
    /// alert more severe than the one already sent.</summary>
    private static bool Adopts(
        AlertedState before, AlertedState seen, DockerContainerRisks unexpected, string dangerousCapabilities, DateTime now)
    {
        if (before.ImageId is not null || seen.ImageId is null || now - before.LastSeenUtc > AdoptionWindow) return false;
        var known = unexpected & DockerContainerSecurity.FirstContractRisks;
        return string.Equals(before.Fingerprint, Fingerprint(known, dangerousCapabilities), StringComparison.Ordinal)
            && DockerContainerSecurity.IsCritical(known, dangerousCapabilities)
                == DockerContainerSecurity.IsCritical(unexpected, dangerousCapabilities);
    }

    /// <summary>What differs from the alerted state, empty when nothing does. A state older than
    /// <see cref="AdoptionWindow"/> that knows no image counts as another image and command: nothing says it is the same.</summary>
    private static string ChangedParts(AlertedState before, AlertedState seen)
    {
        var parts = new List<string>();
        if (!string.Equals(before.ImageId, seen.ImageId, StringComparison.Ordinal)) parts.Add("image");
        if (!string.Equals(before.CommandHash, seen.CommandHash, StringComparison.Ordinal)) parts.Add("command");
        if (!string.Equals(before.Fingerprint, seen.Fingerprint, StringComparison.Ordinal)) parts.Add("host access");
        return string.Join(", ", parts);
    }

    /// <summary>A short value for the image, the command and the unexplained host access, for the alert's subject; null when
    /// the agent does not report the first two. It never raises an alert, it only tells the six-hour throttle that two
    /// alerts already raised differ: an unchanged container raises none.</summary>
    private static string? IdentityOf(DockerContainerDto container, DockerContainerRisks unexpected) =>
        HasIdentity(container)
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{container.ImageId}|{container.CommandHash}|{Fingerprint(unexpected, container.DangerousCapabilities)}")).AsSpan(0, 8))
            : null;

    /// <summary>The English words of each flag; the mails look them up to translate them.</summary>
    private static readonly (DockerContainerRisks Risk, string Words)[] RiskWords =
    [
        (DockerContainerRisks.Privileged, "privileged"),
        (DockerContainerRisks.DockerSocket, "Docker socket mounted"),
        (DockerContainerRisks.HostPid, "host PID namespace"),
        (DockerContainerRisks.HostNetwork, "host network"),
        (DockerContainerRisks.DangerousCapabilities, "capabilities"),
        (DockerContainerRisks.HostRootMount, "host root mounted"),
        (DockerContainerRisks.HostSystemMount, "host /proc or /sys writable"),
        (DockerContainerRisks.HostSystemMountReadOnly, "host /proc or /sys readable"),
        (DockerContainerRisks.HostDevice, "host device"),
        (DockerContainerRisks.UnmaskedSystemPaths, "system paths unmasked"),
        (DockerContainerRisks.SeccompUnconfined, "seccomp disabled"),
        (DockerContainerRisks.AppArmorUnconfined, "AppArmor disabled"),
        (DockerContainerRisks.HostGpu, "host graphics card"),
        (DockerContainerRisks.SelinuxDisabled, "SELinux disabled")
    ];

    internal static string Describe(DockerContainerRisks unexpected, string dangerousCapabilities) =>
        string.Join(", ", RiskWords
            .Where(entry => unexpected.HasFlag(entry.Risk))
            .Select(entry => entry.Risk == DockerContainerRisks.DangerousCapabilities
                ? $"{entry.Words} {dangerousCapabilities}"
                : entry.Words));

    private async Task RaiseAsync(
        Server server, DockerContainerDto container, DockerContainerRisks unexpected, string? changedParts, DateTime now,
        CancellationToken ct)
    {
        var risks = Describe(unexpected, container.DangerousCapabilities);
        var severity = DockerContainerSecurity.IsCritical(unexpected, container.DangerousCapabilities) ? "Critical" : "Warning";
        var isChange = changedParts is not null;
        var message = $"Container {container.Name} ({container.Image}) {(isChange ? "now runs" : "runs")} with host access: "
                      + $"{risks}.{(isChange ? $" Changed since the last alert: {changedParts}." : string.Empty)} Verify it is intended.";
        logger.LogWarning(
            "Docker container risk on server {ServerId} ({ServerName}): {Container} {Risks}{Change}",
            server.Id, server.Name, container.Name, risks, isChange ? $" (changed: {changedParts})" : string.Empty);
        await alertHub.SendServerAlertAsync(server, RuleName, Metric, severity, message, now, ct).ConfigureAwait(false);
        // Awaited, observer semantics: a handler failure is logged by the dispatcher and the heartbeat goes on.
        if (domainEvents is not null)
        {
            await domainEvents.DispatchAsync(new DockerContainerRiskDetectedEvent(
                server.Id, server.Name, container.Name, container.Image, risks, severity, message, isChange, now,
                changedParts, IdentityOf(container, unexpected), server.DevelopmentWorkstation), ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the stored state while the container was listed recently; stamps the current time when
    /// the state changed or the stored time is older than <see cref="LastSeenRefreshInterval"/>.</summary>
    private static AlertedState Refreshed(AlertedState? stored, AlertedState seen, DateTime now) =>
        stored is not null
        && stored == seen with { LastSeenUtc = stored.LastSeenUtc }
        && now - stored.LastSeenUtc < LastSeenRefreshInterval
            ? stored
            : seen with { LastSeenUtc = now };

    /// <summary>Reads the stored state, dropping entries last listed more than <see cref="Retention"/> ago.
    /// Accepts the current format (name to fingerprint, last-listed time, image and command, the last two absent
    /// from an older state, and whether the mail and channel messages were withheld)
    /// and the first one (name to fingerprint string, read as last listed now); an unreadable value is an empty state.</summary>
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
        var withheld = value.TryGetProperty(WithheldProperty, out var kept) && kept.ValueKind == JsonValueKind.True;
        return Text(value, ImageProperty) is { } image && Text(value, CommandProperty) is { } command
            ? new AlertedState(text, seen.UtcDateTime, image, command, withheld)
            : new AlertedState(text, seen.UtcDateTime, Withheld: withheld);
    }

    private static string? Text(JsonElement value, string property) =>
        value.TryGetProperty(property, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

    private const string FingerprintProperty = "fingerprint";
    private const string LastSeenProperty = "lastSeenUtc";
    private const string ImageProperty = "image";
    private const string CommandProperty = "command";
    private const string WithheldProperty = "withheld";

    private sealed record AlertedState(
        [property: JsonPropertyName(FingerprintProperty)] string Fingerprint,
        [property: JsonPropertyName(LastSeenProperty)] DateTime LastSeenUtc,
        [property: JsonPropertyName(ImageProperty), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ImageId = null,
        [property: JsonPropertyName(CommandProperty), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CommandHash = null,
        [property: JsonPropertyName(WithheldProperty), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Withheld = false);
}
