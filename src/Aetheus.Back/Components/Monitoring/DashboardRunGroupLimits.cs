// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Monitoring;

/// <summary>How many run groups the dashboard endpoint returns. Kept apart from
/// <see cref="MonitoringService"/> so <see cref="IMonitoringService"/> can name the default
/// without depending on its implementation (no type cycle).</summary>
public static class DashboardRunGroupLimits
{
    /// <summary>The run groups the dashboard tile shows (<c>MaxGroups</c> on the Home
    /// page).</summary>
    public const int Default = 20;

    /// <summary>The most run groups a caller may ask for (the pagination ceiling of every list, R-46: the
    /// enlarged runs page asks for 120).</summary>
    public const int Max = 200;
}
