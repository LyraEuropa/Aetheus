// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;

namespace Aetheus.Agent.Core.Services;

/// <summary>O-36: tells the backend, over the agent's authenticated channel, how the system updates before a reboot
/// ended, so the server page shows it and the reboot of the same occurrence knows whether the host now asks for it.</summary>
public interface ISystemUpdateResultReporter
{
    /// <summary>True when the backend recorded the result. Never throws: a lost report leaves the task's own status and
    /// the next heartbeat's reboot-required reading, and must never break the agent's loop.</summary>
    Task<bool> ReportAsync(int taskId, SystemUpdateResultDto result, CancellationToken ct);
}

internal sealed class SystemUpdateResultReporter(IHttpClientFactory httpClientFactory, ILogger<SystemUpdateResultReporter> logger)
    : ISystemUpdateResultReporter
{
    public async Task<bool> ReportAsync(int taskId, SystemUpdateResultDto result, CancellationToken ct)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("AetheusServer");
            using var response = await client.PostAsJsonAsync($"api/servers/agent/reboot-orders/{taskId}/system-update-result", result, ct)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return true;

            logger.LogWarning("System update {TaskId}: the backend answered {Status} to the result", taskId, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "System update {TaskId}: the result could not be reported", taskId);
            return false;
        }
    }
}
