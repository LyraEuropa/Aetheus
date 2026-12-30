// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components.Web;

namespace Aetheus.Front.Components.Dashboards;

public partial class DashboardServersGrid
{
    /// <summary>Rows per page of the enlarged table.</summary>
    internal const int LargePageSize = 50;

    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>Null while the dashboard is loading.</summary>
    [Parameter] public IReadOnlyList<ServerDto>? Servers { get; set; }
    [Parameter] public bool IsLoading { get; set; }

    /// <summary>The enlarged page: the table fills the page height and shows more rows per page.</summary>
    [Parameter] public bool Large { get; set; }

    private AetheusDataGrid<ServerDto>? _grid;
    private IReadOnlyList<ServerDto>? _sourceServers;
    private IReadOnlyList<ServerDto>? _rows;

    /// <summary>The servers alphabetical by host name (culture-aware, case-insensitive), whatever order the list came in and whatever
    /// their heartbeat; two of the same host name keep a stable order (by id).</summary>
    internal static IReadOnlyList<ServerDto> InHostnameOrder(IEnumerable<ServerDto> servers) =>
        [.. servers.OrderBy(server => server.Hostname, StringComparer.CurrentCultureIgnoreCase).ThenBy(server => server.Id)];

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(Servers, _sourceServers))
            return;
        _sourceServers = Servers;
        _rows = Servers is null ? null : InHostnameOrder(Servers);
    }
    // Header filter text, built once so the column sees the same delegate on every render.
    private Func<string, string>? _serverStatusText;
    private Func<string, string> ServerStatusText => _serverStatusText ??= GridFilterText.ForEnum<ServerStatus>(L);

    /// <summary>Notes the rows held before new ones land, so a server that appeared reads bold for a few seconds.</summary>
    public Task Refresh() => _grid?.Refresh() ?? Task.CompletedTask;

    // S-UX-CAPI: a capability icon deep-links to that server's matching detail section
    // (build → pipelines, deploy → apps, manage → modules).
    private void NavToSection(int serverId, string section) => Nav.NavigateTo($"/servers/{serverId}/{section}");

    private void OnCapKey(KeyboardEventArgs e, int serverId, string section)
    {
        if (e.Key is "Enter" or " ") NavToSection(serverId, section);
    }
}
