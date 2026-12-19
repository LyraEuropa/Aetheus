// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.SignalR.Client;

namespace Aetheus.Front.Components.Dashboards;

public partial class DashboardExpanded : IAsyncDisposable
{
    private enum DashboardTable { Servers, Runs, Projects, Applications }

    // Shared with the home so a table opened from a tile paints at once from what the home already read.
    private const string DashboardCacheKey = "dashboard:overview";
    private const string RunsCacheKey = "dashboard:recent-runs";

    /// <summary>R-46: run groups the enlarged runs page asks for (the server clamps to 200); the home tile shows 10.</summary>
    internal const int RunGroups = 120;
    private const string AppSummaryCacheKey = "dashboard:app-summary";
    private const string ProjectsCacheKey = "dashboard:projects-all";

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ILogger<DashboardExpanded> Logger { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private ListCacheService Cache { get; set; } = default!;
    [Inject] private TaskTrackerService TaskTracker { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;

    /// <summary>Route segment: <c>servers</c>, <c>runs</c>, <c>projects</c> or <c>applications</c>.</summary>
    [Parameter] public string? Table { get; set; }

    private DashboardTable? _kind;
    private DashboardTable? _loadedKind;
    private bool _loading = true;
    private bool _loadFailed;
    private bool _disposed;
    private bool _reloading;
    private bool _subscribed;
    private DashboardOverviewDto? _dashboard;
    private List<PipelineRunDto>? _runs;
    private List<ProjectDto>? _projects;
    private AppMonitoringSummaryDto? _appSummary;
    private DashboardServersGrid? _serversGrid;
    private DashboardProjectsGrid? _projectsGrid;
    private readonly List<(HubConnection Hub, string LeaveMethod, object?[] Args)> _hubs = [];
    private readonly CancellationTokenSource _lifetimeCts = new();
    // Captured while the source is alive so late events observe cancellation without touching a disposed source.
    private readonly CancellationToken _lifetime;

    // A burst of hub events collapses into one trailing reload, as on the home.
    private readonly TrailingReloadCoalescer _coalescer = new(1000);

    public DashboardExpanded() => _lifetime = _lifetimeCts.Token;

    private bool CanView =>
        Permissions.CanReadAny(ResourceType.Server)
        || Permissions.CanReadAny(ResourceType.Project)
        || Permissions.CanReadAny(ResourceType.Pipeline);

    private string TitleText => _kind switch
    {
        DashboardTable.Servers => L["Servers"],
        DashboardTable.Runs => L["RecentRuns"],
        DashboardTable.Projects => L["Projects"],
        DashboardTable.Applications => L["MonitoredApps"],
        _ => L["Dashboard"]
    };

    private OmniIconName HeaderIcon => _kind switch
    {
        DashboardTable.Servers => OmniIconName.Database,
        DashboardTable.Runs => OmniIconName.Reset,
        DashboardTable.Projects => OmniIconName.Folder,
        _ => OmniIconName.Heartbeat
    };

    private static DashboardTable? Parse(string? table) => table?.ToLowerInvariant() switch
    {
        "servers" => DashboardTable.Servers,
        "runs" => DashboardTable.Runs,
        "projects" => DashboardTable.Projects,
        "applications" => DashboardTable.Applications,
        _ => null
    };

    protected override async Task OnParametersSetAsync()
    {
        if (!Auth.IsAuthenticated)
        {
            Nav.NavigateTo(LoginRedirect.ToLogin(Nav));
            return;
        }

        var kind = Parse(Table);
        if (kind == _loadedKind && _subscribed) return;

        // The same component serves the four routes: moving from one to another starts over.
        await StopHubsAsync();
        _loadedKind = kind;
        _kind = kind;
        _dashboard = null;
        _runs = null;
        _projects = null;
        _appSummary = null;
        _loadFailed = false;
        _loading = true;
        if (kind is null) return;

        if (!_subscribed)
        {
            _subscribed = true;
            Permissions.OnPermissionsChanged += OnPermissionsChanged;
            TaskTracker.OnChanged += OnTrackedTasksChanged;
        }

        Breadcrumb.Set(new BreadcrumbItem(L["Dashboard"], "/"), new BreadcrumbItem(TitleText));

        // A user without any readable dashboard resource gets the empty state, with no data read and no hub opened.
        if (Permissions.IsLoaded && !CanView)
        {
            _loading = false;
            return;
        }

        Cache.Seed<DashboardOverviewDto>(DashboardCacheKey, value => { if (_kind == DashboardTable.Servers) _dashboard = value; });
        Cache.Seed<List<PipelineRunDto>>(RunsCacheKey, value => { if (_kind == DashboardTable.Runs) _runs = value; });
        // R-46: the first opening paints at once from the home tile's newest groups; the 120 groups land behind them.
        if (_kind == DashboardTable.Runs && _runs is null)
            Cache.Seed<DashboardOverviewDto>(DashboardCacheKey, value => _runs = value.RecentRuns);
        Cache.Seed<AppMonitoringSummaryDto>(AppSummaryCacheKey, value => { if (_kind == DashboardTable.Applications) _appSummary = value; });
        Cache.Seed<List<ProjectDto>>(ProjectsCacheKey, value => { if (_kind == DashboardTable.Projects) _projects = value; });

        try
        {
            await FetchAsync();
        }
        catch (HttpRequestException ex)
        {
            // Reported by ErrorNotificationHandler/AuthDelegatingHandler.
            Logger.LogWarning(ex, "[DashboardExpanded] Load of {Table} failed", Table);
            _loadFailed = true;
        }
        finally
        {
            _loading = false;
        }

        // The hubs only refresh the page: it is drawn from what was read, never after they have started.
        StateHasChanged();
        await ConnectHubsAsync();
    }

    private bool UsesDashboard => _kind is DashboardTable.Servers or DashboardTable.Runs;

    // The home's own data sources: the dashboard overview for the servers, the newest run groups alone for the runs
    // (R-46), the application summary, and for the projects the full readable list (the overview only carries the
    // ten most recent).
    private async Task FetchAsync()
    {
        var ticket = Cache.Begin();
        switch (_kind)
        {
            case DashboardTable.Servers:
                var dashboard = await Api.Monitoring.GetDashboardAsync();
                if (Cache.TryStore(ticket, DashboardCacheKey, dashboard)) _dashboard = dashboard;
                break;
            case DashboardTable.Runs:
                // R-46: the run groups alone, more than the home tile asks for, under a cache key of its own: the
                // home keeps its light call, and this page no longer reads the servers and projects of the overview.
                var runs = await Api.Monitoring.GetRecentRunsAsync(RunGroups);
                if (Cache.TryStore(ticket, RunsCacheKey, runs)) _runs = runs;
                break;
            case DashboardTable.Projects:
                var projects = await Api.Projects.GetAllProjectsAsync(sortBy: "name");
                if (Cache.TryStore(ticket, ProjectsCacheKey, projects)) _projects = projects;
                break;
            case DashboardTable.Applications:
                var summary = await Api.Monitoring.GetAppMonitoringSummaryAsync();
                if (Cache.TryStore(ticket, AppSummaryCacheKey, summary)) _appSummary = summary;
                break;
        }
    }

    private async Task ConnectHubsAsync()
    {
        switch (_kind)
        {
            case DashboardTable.Servers:
                await StartHubAsync("servers", hub =>
                {
                    hub.On<ServerDto>("ServerRegistered", _ => RequestReloadAsync());
                    // R-101 / O-20: a renamed server, or a runner or isolation setting changed by an admin, is a ServerUpdated.
                    hub.On<ServerDto>("ServerUpdated", _ => RequestReloadAsync());
                    hub.On<int>("ServerRemoved", _ => RequestReloadAsync());
                    hub.On<int>("ServerOffline", _ => RequestReloadAsync());
                    hub.On<int, ServerHeartbeatDto>("ServerHeartbeat", (_, _) => RequestReloadAsync());
                }, "JoinAllServers", "LeaveAllServers", []);
                break;
            case DashboardTable.Runs:
                await StartHubAsync("pipelines", hub =>
                {
                    hub.On<int, int>("PipelineRunStarted", (_, _) => RequestReloadAsync());
                    hub.On<int, PipelineStatus>("PipelineRunCompleted", (_, _) => RequestReloadAsync());
                    hub.On<int>("PipelineRunCancelled", _ => RequestReloadAsync());
                }, "JoinPipelineUpdatesGroup", "LeavePipelineUpdatesGroup", []);
                break;
            case DashboardTable.Projects:
            case DashboardTable.Applications:
                // App-status changes broadcast a Project "Updated" on the entities hub (ADR-021).
                await StartHubAsync("entities", hub =>
                    hub.On<ResourceType, int, string>("EntityChanged", (type, _, _) =>
                        type == ResourceType.Project ? RequestReloadAsync() : Task.CompletedTask),
                    "JoinEntityUpdates", "LeaveEntityUpdates", [ResourceType.Project]);
                break;
        }
    }

    // Best-effort: a hub failure leaves the page static (still loaded once).
    private async Task StartHubAsync(string name, Action<HubConnection> subscribe, string join, string leave, object?[] args)
    {
        if (_disposed) return;
        try
        {
            var hub = HubFactory.Create(name);
            subscribe(hub);
            hub.RejoinOnReconnect(async () =>
            {
                await hub.InvokeCoreAsync(join, args);
                await ReloadAsync();
            });
            _hubs.Add((hub, leave, args));
            await hub.StartAsync(_lifetime);
            await hub.InvokeCoreAsync(join, args);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "DashboardExpanded.StartHubAsync"); /* best-effort */ }
    }

    private void OnPermissionsChanged() => InvokeAsync(StateHasChanged);

    private void OnTrackedTasksChanged()
    {
        if (Auth.IsAdmin && UsesDashboard)
            _ = RequestReloadAsync();
    }

    private Task RequestReloadAsync() => _coalescer.RequestAsync(ReloadAsync, _lifetime);

    private Task ReloadAsync()
    {
        if (_reloading || _kind is null) return Task.CompletedTask;
        _reloading = true;
        return InvokeAsync(async () =>
        {
            try
            {
                // The grids note the rows they hold before the new ones land, so a row that appeared reads bold.
                if (_serversGrid is not null) await _serversGrid.Refresh();
                if (_projectsGrid is not null) await _projectsGrid.Refresh();
                await FetchAsync();
            }
            catch (HttpRequestException ex) { Logger.LogReadKept(ex, "DashboardExpanded.ReloadAsync"); /* hub-triggered reload - silent on auth failure */ }
            finally { _reloading = false; }
            StateHasChanged();
        });
    }

    private async Task StopHubsAsync()
    {
        var hubs = _hubs.ToArray();
        _hubs.Clear();
        foreach (var (hub, leave, args) in hubs)
        {
            await hub.LeaveBestEffortAsync(leave, args);
            await hub.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Disposed once: a second call would Cancel() the already disposed lifetime source.
        if (_disposed) return;
        _disposed = true;
        _lifetimeCts.Cancel();
        Permissions.OnPermissionsChanged -= OnPermissionsChanged;
        TaskTracker.OnChanged -= OnTrackedTasksChanged;
        await StopHubsAsync();
        _lifetimeCts.Dispose();
    }
}
