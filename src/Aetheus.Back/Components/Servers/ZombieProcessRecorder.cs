// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// O-37: keeps on the server row the zombie report of the last heartbeat that carried one, and the last report that held
/// any zombie with its time, since a zombie that lasts a few minutes is gone before anyone opens the page. A heartbeat
/// without a report (Windows, an agent predating the field) leaves the stored value; the row is written only when the
/// value changed, so a host without zombies costs no write.
/// </summary>
internal static class ZombieProcessRecorder
{
    public static void Apply(Server server, ZombieProcessReportDto? report, DateTime receivedAtUtc)
    {
        if (report is null)
            return;
        report = Normalize(report);
        var previous = Read(server.ZombieProcessesJson);
        var status = report.Count > 0
            ? new ZombieProcessStatusDto { Latest = report, LastSeen = report, LastSeenAtUtc = receivedAtUtc }
            : new ZombieProcessStatusDto { Latest = report, LastSeen = previous?.LastSeen, LastSeenAtUtc = previous?.LastSeenAtUtc };
        var json = JsonSerializer.Serialize(status);
        if (!string.Equals(server.ZombieProcessesJson, json, StringComparison.Ordinal))
            server.ZombieProcessesJson = json;
    }

    /// <summary>The stored status; null when none was reported or the stored value no longer reads (it must never
    /// break the server page).</summary>
    public static ZombieProcessStatusDto? Read(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return Normalize(JsonSerializer.Deserialize<ZombieProcessStatusDto>(json));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A report whose JSON carried <c>"samples": null</c> or a null sample is kept without them, so neither the
    /// stored value nor the server page meets a null.</summary>
    private static ZombieProcessReportDto Normalize(ZombieProcessReportDto report) =>
        report with { Samples = [.. (report.Samples ?? []).Where(sample => sample is not null)] };

    private static ZombieProcessStatusDto? Normalize(ZombieProcessStatusDto? status) => status is null
        ? null
        : status with
        {
            Latest = Normalize(status.Latest ?? new ZombieProcessReportDto()),
            LastSeen = status.LastSeen is { } lastSeen ? Normalize(lastSeen) : null
        };
}
