// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// User decision 2026-12-01: every deployed container runs under a memory limit, 1 GB by default and 2 GB for the
/// containers that need more (the deployment templates' CONTAINER_MEMORY_LIMIT and CONTAINER_MEMORY_LIMITS), and a
/// container that needs more than its limit is alerted. A container is alerted when it enters one of three states:
/// its usage reaches <see cref="NearLimitPercent"/> of its limit, the kernel killed it at its limit (Docker's
/// OOMKilled), or it has run for <see cref="NoLimitMinimumAge"/> without any limit (a disposable QA stack lives less).
/// The near-limit state clears below <see cref="ClearPercent"/> only, so a usage that hovers around the threshold
/// does not alert on every heartbeat. The near-limit and killed states alert per container; the containers without a
/// limit alert grouped per server, one alert naming them all, raised again only when a new one joins the set (never
/// when it shrinks), so a fleet that has none yet does not send one mail per container. The alerted state of each container is kept on the server
/// (<see cref="Server.DockerMemoryAlertedJson"/>), as the container risks are: the same state stays quiet, a new one
/// alerts, a container missing from a listing (a deployment recreating it) is remembered for <see cref="Retention"/>.
/// A container the agent could not inspect, one between two runs (restarting, paused), or one without a limit still
/// younger than the minimum age, keeps its previous state; the containers Aetheus starts itself (BuildKit, browser smoke, test reapers,
/// analysis scanner sandboxes) are not alerted, and a server declared a development workstation
/// (<see cref="Server.DevelopmentWorkstation"/>) raises no "without a limit" alert at all.
/// </summary>
internal sealed class DockerContainerMemoryMonitor(
    IHubContext<AlertHub> alertHub,
    TimeProvider timeProvider,
    IDomainEventDispatcher? domainEvents,
    ILogger logger)
{
    internal const string RuleName = "Memory limit";
    internal const string Metric = "DockerContainerMemory";
    internal const double NearLimitPercent = 90;
    internal const double ClearPercent = 80;

    /// <summary>How long a container must have run without a limit before it is alerted.</summary>
    internal static readonly TimeSpan NoLimitMinimumAge = TimeSpan.FromHours(1);

    /// <summary>How long the alerted state of a container that is no longer listed is remembered.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>Minimum age of the stored last-listed time before a heartbeat refreshes it.</summary>
    internal static readonly TimeSpan LastSeenRefreshInterval = TimeSpan.FromDays(1);

    private const double BytesPerMb = 1024d * 1024d;

    /// <summary>Docker states a running container passes through and comes back from on its own (a restart policy,
    /// a pause, a removal under way): its previous memory state stands. A stopped container (<c>exited</c>,
    /// <c>dead</c>, <c>created</c>) uses no memory and clears its state.</summary>
    private static readonly HashSet<string> TransientStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "restarting", "paused", "removing"
    };

    internal enum MemoryState
    {
        None,
        NearLimit,
        OomKilled,
        NoLimit
    }

    /// <summary>The memory state of <paramref name="container"/>, or null when it is unknown and the previous state
    /// stands (not inspected, or without a limit but younger than <see cref="NoLimitMinimumAge"/>).</summary>
    internal static MemoryState? Evaluate(DockerContainerDto container, MemoryState? previous, DateTime now)
    {
        // An analysis scanner's sandbox (2026-12-09, aetheus-scan-578c... alerted on the production VPS): a disposable container
        // Aetheus starts with a deliberate bound from the scanner manifest, removed when the scan ends. Its usage can sit
        // near the bound with page cache of the files it reads, which the kernel reclaims at the limit, and the advice
        // (CONTAINER_MEMORY_LIMITS of a deployment pipeline) does not apply to it. A scan that really runs out of
        // memory is killed (exit 137, no manifest counts it as findings) and fails its own analysis step, whose log
        // carries the measured peak.
        if (AnalysisScannerContainerName.Matches(container.Name)) return MemoryState.None;
        if (!container.SecurityInspected) return null;
        if (container.AetheusRole != AetheusContainerRole.None) return MemoryState.None;
        if (container.OomKilled) return MemoryState.OomKilled;
        // A container between two runs keeps its state: one in a restart loop left the set and re-entered it on
        // every heartbeat, which raised the grouped alert again each time (production VPS, 2026-12-07).
        if (TransientStates.Contains(container.State)) return null;
        if (!string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase)) return MemoryState.None;
        if (container.ConfiguredMemoryLimitBytes <= 0)
            return now - container.Created >= NoLimitMinimumAge ? MemoryState.NoLimit : null;
        var percent = UsagePercent(container);
        if (percent >= NearLimitPercent) return MemoryState.NearLimit;
        return previous == MemoryState.NearLimit && percent >= ClearPercent ? MemoryState.NearLimit : MemoryState.None;
    }

    /// <returns>Whether <see cref="Server.DockerMemoryAlertedJson"/> changed and must be saved.</returns>
    public async Task<bool> CheckAsync(Server server, IReadOnlyList<DockerContainerDto> containers, CancellationToken ct)
    {
        if (!containers.Any(c => c.SecurityInspected)) return false;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = Read(server.DockerMemoryAlertedJson);
        var current = new SortedDictionary<string, AlertedState>(previous, StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        var raised = new List<(DockerContainerDto Container, MemoryState State)>();
        var withoutLimit = new List<DockerContainerDto>();
        var newWithoutLimit = false;
        foreach (var container in containers)
        {
            var key = string.IsNullOrEmpty(container.Name) ? container.ContainerId : container.Name;
            listed.Add(key);
            previous.TryGetValue(key, out var before);
            var state = Evaluate(container, before?.State, now);
            // Orchestrator decision 2026-12-19 (D18-MEM3 noise): a server declared a development workstation runs its
            // databases without a limit on purpose, so it never raises the grouped "without a limit" alert (a near-limit
            // or killed container still alerts, and a state stored before the declaration is cleared).
            if (state == MemoryState.NoLimit && server.DevelopmentWorkstation) state = MemoryState.None;
            if (state is null)
            {
                if (before is not null) current[key] = Refreshed(before, before.State, now);
                continue;
            }
            if (state == MemoryState.None)
            {
                current.Remove(key);
                continue;
            }
            current[key] = Refreshed(before, state.Value, now);
            var entered = before is null || before.State != state.Value;
            if (state == MemoryState.NoLimit)
            {
                // Grouped per server: one alert names them all, raised again only when a new one joins the set.
                withoutLimit.Add(container);
                newWithoutLimit |= entered;
            }
            else if (entered)
            {
                raised.Add((container, state.Value));
            }
        }
        // A container no longer listed is remembered for the retention, so a recreation does not alert again.
        foreach (var key in current.Keys.Where(key => !listed.Contains(key) && now - current[key].LastSeenUtc > Retention).ToList())
            current.Remove(key);

        var json = current.Count == 0 ? null : JsonSerializer.Serialize(current, JsonOptions);
        var changed = !string.Equals(server.DockerMemoryAlertedJson, json, StringComparison.Ordinal);
        server.DockerMemoryAlertedJson = json;
        foreach (var (container, state) in raised)
            await RaiseAsync(server, container, state, now, ct).ConfigureAwait(false);
        if (newWithoutLimit)
            await RaiseWithoutLimitAsync(server, withoutLimit, now, ct).ConfigureAwait(false);
        return changed;
    }

    /// <summary>The most containers a grouped "without a limit" alert names; the others are counted.</summary>
    internal const int ListedWithoutLimit = 20;

    internal static string DescribeWithoutLimit(string serverName, IReadOnlyList<DockerContainerDto> containers)
    {
        var sorted = containers.OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        var names = string.Join(", ", sorted.Take(ListedWithoutLimit).Select(c => $"{c.Name} ({Megabytes(c.MemoryUsageMb)} MB)"));
        var more = sorted.Count > ListedWithoutLimit
            ? $", and {(sorted.Count - ListedWithoutLimit).ToString(CultureInfo.InvariantCulture)} more"
            : string.Empty;
        var subject = sorted.Count == 1
            ? $"1 container on server {serverName} runs"
            : $"{sorted.Count.ToString(CultureInfo.InvariantCulture)} containers on server {serverName} run";
        return $"{subject} without a memory limit: {names}{more}. Give each 1 GB (CONTAINER_MEMORY_LIMIT), "
               + "or 2 GB when it needs more (CONTAINER_MEMORY_LIMITS in its deployment pipeline).";
    }

    private async Task RaiseWithoutLimitAsync(
        Server server, IReadOnlyList<DockerContainerDto> containers, DateTime now, CancellationToken ct)
    {
        var message = DescribeWithoutLimit(server.Name, containers);
        logger.LogWarning(
            "Docker containers without a memory limit on server {ServerId} ({ServerName}): {Count}",
            server.Id, server.Name, containers.Count);
        await alertHub.SendServerAlertAsync(server, RuleName, Metric, "Warning", message, now, ct).ConfigureAwait(false);
        if (domainEvents is not null)
        {
            var names = string.Join(", ", containers.Select(c => c.Name).Order(StringComparer.Ordinal).Take(ListedWithoutLimit));
            await domainEvents.DispatchAsync(new DockerContainerMemoryAlertEvent(
                server.Id, server.Name, names, string.Empty, nameof(MemoryState.NoLimit), containers.Sum(c => c.MemoryUsageMb), null,
                "Warning", message, now, containers.Count), ct).ConfigureAwait(false);
        }
    }

    internal static string Describe(string serverName, DockerContainerDto container, MemoryState state)
    {
        var usage = Megabytes(container.MemoryUsageMb);
        var limit = container.ConfiguredMemoryLimitBytes > 0 ? Megabytes(container.ConfiguredMemoryLimitBytes / BytesPerMb) : null;
        return state switch
        {
            MemoryState.NearLimit =>
                $"Container {container.Name} on server {serverName} uses {usage} MB of its {limit} MB memory limit "
                + $"({Math.Round(UsagePercent(container)).ToString(CultureInfo.InvariantCulture)} %): it needs more, "
                + "raise its limit to 2 GB (CONTAINER_MEMORY_LIMITS in its deployment pipeline).",
            MemoryState.OomKilled when limit is not null =>
                $"Container {container.Name} on server {serverName} was killed for exceeding its {limit} MB memory limit: "
                + "raise its limit to 2 GB (CONTAINER_MEMORY_LIMITS in its deployment pipeline).",
            MemoryState.OomKilled =>
                $"Container {container.Name} on server {serverName} was killed for lack of memory and runs without a memory "
                + "limit: give it one, 2 GB when it needs more than 1 GB (CONTAINER_MEMORY_LIMITS in its deployment pipeline).",
            // A container without a limit is alerted grouped per server (DescribeWithoutLimit).
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Only a container near or killed at its limit is described alone.")
        };
    }

    private static double UsagePercent(DockerContainerDto container) =>
        container.ConfiguredMemoryLimitBytes > 0
            ? container.MemoryUsageMb / (container.ConfiguredMemoryLimitBytes / BytesPerMb) * 100
            : 0;

    private static string Megabytes(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

    private async Task RaiseAsync(Server server, DockerContainerDto container, MemoryState state, DateTime now, CancellationToken ct)
    {
        var severity = state == MemoryState.OomKilled ? "Critical" : "Warning";
        var message = Describe(server.Name, container, state);
        double? limitMb = container.ConfiguredMemoryLimitBytes > 0 ? container.ConfiguredMemoryLimitBytes / BytesPerMb : null;
        logger.LogWarning(
            "Docker container memory on server {ServerId} ({ServerName}): {Container} {State}, {UsageMb} MB used, limit {LimitMb} MB",
            server.Id, server.Name, container.Name, state, Math.Round(container.MemoryUsageMb), limitMb);
        await alertHub.SendServerAlertAsync(server, RuleName, Metric, severity, message, now, ct).ConfigureAwait(false);
        // Awaited, observer semantics: a handler failure is logged by the dispatcher and the heartbeat goes on.
        if (domainEvents is not null)
        {
            await domainEvents.DispatchAsync(new DockerContainerMemoryAlertEvent(
                server.Id, server.Name, container.Name, container.Image, state.ToString(), container.MemoryUsageMb, limitMb,
                severity, message, now), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the stored state while the container was listed recently; stamps the current time when the
    /// state changed or the stored time is older than <see cref="LastSeenRefreshInterval"/>.</summary>
    private static AlertedState Refreshed(AlertedState? stored, MemoryState state, DateTime now) =>
        stored is not null && stored.State == state && now - stored.LastSeenUtc < LastSeenRefreshInterval
            ? stored
            : new AlertedState(state, now);

    /// <summary>Reads the stored state (the retention of the containers no longer listed is applied by the caller); an
    /// unreadable value is an empty state.</summary>
    private static Dictionary<string, AlertedState> Read(string? json)
    {
        var state = new Dictionary<string, AlertedState>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return state;
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, AlertedState>>(json, JsonOptions);
            foreach (var (name, entry) in stored ?? [])
                if (entry is not null && entry.State != MemoryState.None)
                    state[name] = entry;
            return state;
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

    private sealed record AlertedState(
        [property: JsonPropertyName("state")] MemoryState State,
        [property: JsonPropertyName("lastSeenUtc")] DateTime LastSeenUtc);
}
