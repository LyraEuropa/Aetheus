// SPDX-License-Identifier: EUPL-1.2
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

public partial class MonitoredAppsStatusGrid
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    /// <summary>Null while the summary is loading.</summary>
    [Parameter] public IReadOnlyList<MonitoredAppStatusDto>? Applications { get; set; }
    [Parameter] public bool IsLoading { get; set; }

    /// <summary>The enlarged page: the table fills the page height instead of stopping at the tile height.</summary>
    [Parameter] public bool Large { get; set; }

    /// <summary>The dashboard's order: applications alphabetical by name (culture-aware, case-insensitive), instead of the order the server sent.</summary>
    [Parameter] public bool Alphabetical { get; set; }

    private OmniDataGrid<MonitoredAppStatusDto>? _grid;
    private IReadOnlyList<MonitoredAppStatusDto>? _shownApplications;
    private IReadOnlyList<MonitoredAppStatusDto> _rows = [];
    private static readonly TimeSpan NewRowHighlight = TimeSpan.FromSeconds(5);

    // The status filter names the states as the badges do; built once so the column sees the same
    // delegate on every render.
    private Func<string, string>? _statusText;
    private Func<string, string> StatusText => _statusText ??= value =>
        Enum.TryParse<AppHealthStatus>(value, ignoreCase: true, out var status) ? L[$"AppHealth{status}"].Value : value;

    /// <summary>Compare live lists before rendering so newly appearing applications can be
    /// highlighted briefly; do not mark rows on the initial load.</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!ReferenceEquals(Applications, _shownApplications))
        {
            if (_shownApplications is not null && Applications is not null && _grid is not null)
                await _grid.RefreshAsync();
            _shownApplications = Applications;
            _rows = Alphabetical ? InNameOrder(Applications) : Applications ?? [];
        }
    }

    /// <summary>The applications by name, culture-aware and case-insensitive; two of the same name keep a stable order (by id).</summary>
    internal static IReadOnlyList<MonitoredAppStatusDto> InNameOrder(IEnumerable<MonitoredAppStatusDto>? applications) =>
        applications is null
            ? []
            : [.. applications.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(app => app.Id)];

    /// <summary>The project's supervision page, opened on this application.</summary>
    private static string AppHref(MonitoredAppStatusDto app) => $"/projects/{app.ProjectId}/monitoring?app={app.Id}";

    internal static OmniTone HealthBadge(AppHealthStatus status) => status switch
    {
        AppHealthStatus.Up => OmniTone.Success,
        AppHealthStatus.Down => OmniTone.Danger,
        AppHealthStatus.Degraded => OmniTone.Warning,
        _ => OmniTone.Neutral
    };
}
