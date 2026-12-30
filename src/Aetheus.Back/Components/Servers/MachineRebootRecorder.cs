// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>Recette R-11: keeps the last reading of the reboots a machine decides by itself, as its agent reported it. Only
/// a completed reading is kept (<see cref="MachineRebootDataDto.Collected"/>): an agent that did not collect (an older one,
/// the first beat after a start, a host with nothing to read) leaves the stored reading as it was, and a reading equal to the
/// stored one costs no write.</summary>
internal static class MachineRebootRecorder
{
    /// <summary>The reading is stamped with the moment the backend first received it, on the backend's clock: the agent's own
    /// (<see cref="MachineRebootDataDto.CollectedAtUtc"/>) only tells one reading from another.</summary>
    /// <returns>Whether the stored reading changed and must be saved.</returns>
    public static bool Record(Server server, ServerHeartbeatDto heartbeat, DateTime nowUtc)
    {
        if (heartbeat.MachineReboots is not { Collected: true } reported) return false;

        var stored = Read(server.MachineRebootJson);
        var received = stored?.CollectedAtUtc == reported.CollectedAtUtc ? stored?.ReceivedAtUtc : nowUtc;
        var json = JsonSerializer.Serialize(reported with { ReceivedAtUtc = reported.CollectedAtUtc is null ? null : received });
        if (string.Equals(json, server.MachineRebootJson, StringComparison.Ordinal)) return false;

        server.MachineRebootJson = json;
        // O-36: the dispatch filters on it (no stage while the update unit runs).
        server.SystemUpdateRunning = reported.SystemUpdateRunning;
        return true;
    }

    /// <summary>O-31: whether the host last said it needs a reboot; null when it never said (an older agent, a Windows agent,
    /// which says nothing by decision of 2026-12-13, no reading).</summary>
    public static bool? RebootRequired(string? json) => Read(json)?.RebootRequired;

    /// <summary>The stored reading, or null when none was reported or it is unreadable (the planner then shows nothing).</summary>
    public static MachineRebootDataDto? Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<MachineRebootDataDto>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
