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
/// Recette R-77: after a VPS reboot on 2026-12-05, two containers of a production stack stayed <c>Exited</c> for two
/// days and a third looped on restart, and nobody was told. A container of a production compose stack (its project
/// ends in <see cref="ProductionProjectSuffix"/>) that stays stopped (<c>exited</c>, <c>dead</c>) or restarting for
/// <see cref="MinimumDownTime"/> is alerted once per episode. The heartbeat carries no restart policy, so a one-shot
/// job of a production stack that exits on purpose cannot be told apart and is alerted too; its exit code is in the
/// message. A restart loop shows the container running for a few seconds between two restarts: a container that runs
/// for less than a minute (Docker's "Up N seconds") does not end a loop. The first time each container was seen down,
/// and whether it was alerted, is kept on the server (<see cref="Server.DockerStoppedTrackedJson"/>), so the five
/// minutes and the single alert hold across heartbeats and restarts of Aetheus. A container that runs again, or that
/// is no longer listed (removed), is forgotten; a heartbeat without any container (Docker unreadable) keeps everything.
/// The containers Aetheus starts itself are not alerted, nor the idle colour of a blue-green stack that a deployment
/// stopped on purpose (<see cref="IsIdleBlueGreenColour"/>).
/// </summary>
internal sealed class DockerContainerStoppedMonitor(
    IHubContext<AlertHub> alertHub,
    TimeProvider timeProvider,
    IDomainEventDispatcher? domainEvents,
    ILogger logger)
{
    internal const string RuleName = "Production container down";
    internal const string Metric = "DockerContainerStopped";
    internal const string ProductionProjectSuffix = "-prod";
    private const string Severity = "Warning";

    /// <summary>How long a production container must stay stopped or restarting before it is alerted.</summary>
    internal static readonly TimeSpan MinimumDownTime = TimeSpan.FromMinutes(5);

    internal enum DownState
    {
        Stopped,
        Restarting
    }

    /// <summary>Whether <paramref name="project"/> is a production compose stack.</summary>
    internal static bool IsProduction(string? project) =>
        !string.IsNullOrEmpty(project) && project.EndsWith(ProductionProjectSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The down state of <paramref name="container"/>, or null when it runs (and is no longer down).</summary>
    internal static DownState? Evaluate(DockerContainerDto container, DownState? previous)
    {
        if (string.Equals(container.State, "exited", StringComparison.OrdinalIgnoreCase)
            || string.Equals(container.State, "dead", StringComparison.OrdinalIgnoreCase))
            return DownState.Stopped;
        if (string.Equals(container.State, "restarting", StringComparison.OrdinalIgnoreCase))
            return DownState.Restarting;
        // Between two restarts of a loop the container runs a few seconds: that does not end the loop.
        if (previous == DownState.Restarting
            && string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase)
            && JustStarted(container.Status))
            return DownState.Restarting;
        return null;
    }

    /// <summary>Whether Docker's status text says the container has run for less than a minute
    /// ("Up Less than a second", "Up 42 seconds").</summary>
    internal static bool JustStarted(string? status)
    {
        const string up = "Up ";
        if (string.IsNullOrEmpty(status) || !status.StartsWith(up, StringComparison.Ordinal)) return false;
        var uptime = status.AsSpan(up.Length);
        if (uptime.StartsWith("Less than a second", StringComparison.Ordinal)) return true;
        var digits = 0;
        while (digits < uptime.Length && char.IsAsciiDigit(uptime[digits])) digits++;
        return digits > 0 && uptime[digits..].StartsWith(" second", StringComparison.Ordinal);
    }

    /// <summary>The exit code in Docker's status text ("Exited (137) 2 days ago"), or null when it shows none.</summary>
    internal static int? ExitCode(string? status)
    {
        const string exited = "Exited (";
        if (string.IsNullOrEmpty(status) || !status.StartsWith(exited, StringComparison.Ordinal)) return null;
        var end = status.IndexOf(')', exited.Length);
        return end > exited.Length
               && int.TryParse(status.AsSpan(exited.Length, end - exited.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)
            ? code
            : null;
    }

    /// <summary>Exit codes of a container stopped on request: 0 (clean shutdown) and 143 (128 + SIGTERM, the signal
    /// <c>docker stop</c> sends).</summary>
    private static readonly int[] CleanStopExitCodes = [0, 143];

    /// <summary>
    /// Whether <paramref name="container"/> is the idle colour of a blue-green production stack (Compose names
    /// <c>APPNAME-ENV-blue-back</c>, <c>APPNAME-ENV-green-front</c>): every blue-green deployment stops the colour it
    /// moved traffic away from, and that colour stays listed as exited until the next deployment recreates it
    /// (release-fast run 4738 on 2026-12-09 raised "Production container down" for aetheus-prod-blue-back and
    /// aetheus-prod-blue-front five minutes after the switch to green). Which colour serves traffic is recorded only on
    /// the host (the stack's <c>live-color</c> file, at a path the heartbeat does not carry), so it is read from the
    /// listing: traffic can only go to a colour that runs, so a colour that was stopped cleanly while the same service
    /// of the other colour, in the same stack, runs is the idle one. A colour that crashed (any other exit code, the
    /// kernel's OOM kill), is dead or loops on restart is still alerted, and so is a stopped colour whose counterpart
    /// does not run (the live colour down, both colours down after a reboot). Not seen: the live colour stopped
    /// cleanly by hand while the previous colour is kept running as a reserve.
    /// </summary>
    internal static bool IsIdleBlueGreenColour(DockerContainerDto container, IReadOnlyList<DockerContainerDto> listed)
    {
        if (!string.Equals(container.State, "exited", StringComparison.OrdinalIgnoreCase)
            || container.OomKilled
            || ExitCode(container.Status) is not { } code
            || !CleanStopExitCodes.Contains(code)
            || CounterpartColourName(container.Name) is not { } counterpart)
            return false;
        return listed.Any(other =>
            string.Equals(other.Name, counterpart, StringComparison.Ordinal)
            && string.Equals(other.Project, container.Project, StringComparison.Ordinal)
            && string.Equals(other.State, "running", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The name of the same service in the other colour ("app-prod-blue-back" gives "app-prod-green-back"),
    /// or null when the name carries no <c>blue</c> or <c>green</c> segment. The last such segment is the colour.</summary>
    internal static string? CounterpartColourName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var segments = name.Split('-');
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var swapped = segments[i] switch
            {
                "blue" => "green",
                "green" => "blue",
                _ => null
            };
            if (swapped is null) continue;
            segments[i] = swapped;
            return string.Join('-', segments);
        }
        return null;
    }

    /// <returns>Whether <see cref="Server.DockerStoppedTrackedJson"/> changed and must be saved.</returns>
    public async Task<bool> CheckAsync(Server server, IReadOnlyList<DockerContainerDto> containers, CancellationToken ct)
    {
        if (containers.Count == 0) return false;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = Read(server.DockerStoppedTrackedJson);
        var current = new SortedDictionary<string, Tracked>(StringComparer.Ordinal);
        var raised = new List<(DockerContainerDto Container, DownState State, DateTime Since)>();
        foreach (var container in containers)
        {
            if (container.AetheusRole != AetheusContainerRole.None || !IsProduction(container.Project)) continue;
            if (IsIdleBlueGreenColour(container, containers)) continue;
            var key = string.IsNullOrEmpty(container.Name) ? container.ContainerId : container.Name;
            previous.TryGetValue(key, out var before);
            if (Evaluate(container, before?.State) is not { } state) continue;
            var since = before?.SinceUtc ?? now;
            var alerted = before?.Alerted ?? false;
            if (!alerted && now - since >= MinimumDownTime)
            {
                alerted = true;
                raised.Add((container, state, since));
            }
            current[key] = new Tracked(state, since, alerted);
        }

        var json = current.Count == 0 ? null : JsonSerializer.Serialize(current, JsonOptions);
        var changed = !string.Equals(server.DockerStoppedTrackedJson, json, StringComparison.Ordinal);
        server.DockerStoppedTrackedJson = json;
        foreach (var (container, state, since) in raised)
            await RaiseAsync(server, container, state, since, now, ct).ConfigureAwait(false);
        return changed;
    }

    internal static string Describe(string serverName, DockerContainerDto container, DownState state, DateTime since)
    {
        var at = since.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        if (state == DownState.Restarting)
        {
            return $"Container {container.Name} of production stack {container.Project} on server {serverName} has been in a "
                   + $"restart loop since {at}: read its logs to find why it does not start.";
        }
        var code = ExitCode(container.Status) is { } exitCode
            ? $", exit code {exitCode.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        return $"Container {container.Name} of production stack {container.Project} on server {serverName} has been stopped "
               + $"since {at} (state {container.State}{code}): start it again and check why it did not restart on its own, "
               + "for example after a reboot.";
    }

    private async Task RaiseAsync(
        Server server, DockerContainerDto container, DownState state, DateTime since, DateTime now, CancellationToken ct)
    {
        var message = Describe(server.Name, container, state, since);
        logger.LogWarning(
            "Production container down on server {ServerId} ({ServerName}): {Container} of {Project} {State} since {Since}",
            server.Id, server.Name, container.Name, container.Project, state, since);
        await alertHub.Clients.Group(HubGroups.Alerts).SendAsync("AlertTriggered", new AlertTriggeredDto
        {
            RuleName = RuleName,
            ServerId = server.Id,
            ServerName = server.Name,
            Metric = Metric,
            Severity = Severity,
            Message = message,
            TriggeredAt = now
        }, ct).ConfigureAwait(false);
        // Awaited, observer semantics: a handler failure is logged by the dispatcher and the heartbeat goes on.
        if (domainEvents is not null)
        {
            await domainEvents.DispatchAsync(new DockerContainerStoppedEvent(
                server.Id, server.Name, container.Name, container.Project, container.Image, state.ToString(),
                ExitCode(container.Status), since, Severity, message, now), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the stored tracking; an unreadable value is an empty tracking (the next five minutes start over).</summary>
    private static Dictionary<string, Tracked> Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new(StringComparer.Ordinal);
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, Tracked>>(json, JsonOptions);
            return new Dictionary<string, Tracked>(
                (stored ?? []).Where(entry => entry.Value is not null), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

    private sealed record Tracked(
        [property: JsonPropertyName("state")] DownState State,
        [property: JsonPropertyName("sinceUtc")] DateTime SinceUtc,
        [property: JsonPropertyName("alerted")] bool Alerted);
}
