// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Monitoring;

public interface IMonitoringService
{
    Task<DashboardOverviewDto> GetDashboardAsync(
        List<int>? accessibleServerIds = null,
        List<int>? accessibleProjectIds = null,
        CancellationToken ct = default);
    Task<DashboardOverviewDto> GetDashboardAsync(
        List<int>? accessibleServerIds,
        List<int>? accessibleProjectIds,
        List<int>? accessiblePipelineIds,
        CancellationToken ct,
        int recentRunGroups = DashboardRunGroupLimits.Default);

    /// <summary>R-46: the newest <paramref name="groups"/> run groups alone, for the enlarged runs page, which has
    /// no use for the servers, counts and projects of the dashboard overview.</summary>
    Task<List<PipelineRunDto>> GetRecentRunsAsync(
        List<int>? accessibleProjectIds,
        List<int>? accessiblePipelineIds,
        int groups,
        CancellationToken ct);
    Task<List<ServerMetricDto>> GetServerMetricsAsync(
        int serverId,
        int hours,
        CancellationToken ct = default,
        DateTime? afterUtc = null,
        int take = 1_000);
}
