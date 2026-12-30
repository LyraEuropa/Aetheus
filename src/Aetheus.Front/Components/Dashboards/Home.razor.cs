// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Dashboards;

public partial class Home : IAsyncDisposable
{
    private bool _dashboardLoading = true;
    private bool _appSummaryLoading = true;
    private bool _dashboardLoadFailed;
    private bool _appSummaryLoadFailed;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ILogger<Home> Logger { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private ListCacheService Cache { get; set; } = default!;
    [Inject] private TaskTrackerService TaskTracker { get; set; } = default!;

    private DashboardOverviewDto? _dashboard;

    /// <summary>How many run groups the "Exécutions récentes" tile shows; the dashboard endpoint reads the same number by default
    /// (<c>DashboardRunGroupLimits.Default</c>).</summary>
    internal const int RecentRunGroups = 20;

    /// <summary>Every project the user can read, with its version and latest grade, for the projects table. It is read
    /// from the project list, not from the dashboard overview (which only carries the ten most recent projects and no grade).</summary>
    private List<ProjectDto>? _projects;
    private bool _projectsLoading = true;
    private DashboardServersGrid? _serversGrid;
    private DashboardProjectsGrid? _projectsGrid;

    /// <summary>How many ROOT runs of the tile are running (R-36): a run nobody triggered counts once, the
    /// runs it triggered never count, so a parent and its running child read "1".</summary>
    private int RunningRootRunCount => PipelineRunTableItem.GroupRuns(_dashboard?.RecentRuns ?? []).Count(run => run.Status == PipelineStatus.Running);
    private AppMonitoringSummaryDto? _appSummary;
    private HubConnection? _serversHub;
    private HubConnection? _pipelinesHub;
    private HubConnection? _entitiesHub;
    private bool _reloading;
    private readonly CancellationTokenSource _lifetimeCts = new();
    // Capture the token while its source is alive so late events observe cancellation without
    // accessing a disposed source.
    private readonly CancellationToken _lifetime;
    private bool _disposed;

    public Home() => _lifetime = _lifetimeCts.Token;

    // A single server or pipeline transition can emit several hub events in quick succession.
    // Collapse those bursts into one trailing dashboard request instead of refetching the same
    // payload for every notification.
    private readonly TrailingReloadCoalescer _dashboardCoalescer = new(1000);

    // ADR-021: app-status changes broadcast a Project "Updated" on the entities hub. Coalesce the burst
    // (many apps flipping at once) into one trailing reload of the monitoring tile.
    private readonly TrailingReloadCoalescer _appSummaryCoalescer = new(2000);
    // The grades and versions of the projects change when a run ends or a project changes, not at every server heartbeat:
    // the table has its own, slower reload.
    private readonly TrailingReloadCoalescer _projectsCoalescer = new(2000);
    private const string DashboardCacheKey = "dashboard:overview";
    // Same key and same call as the enlarged projects page (DashboardExpanded), so both draw the same cached list.
    private const string ProjectsCacheKey = "dashboard:projects-all";
    private const string AppSummaryCacheKey = "dashboard:app-summary";

    private bool CanViewDashboard =>
        Permissions.CanReadAny(ResourceType.Server)
        || Permissions.CanReadAny(ResourceType.Project)
        || Permissions.CanReadAny(ResourceType.Pipeline);

    protected override async Task OnInitializedAsync()
    {
        if (!Auth.IsAuthenticated)
        {
            Nav.NavigateTo(LoginRedirect.ToLogin(Nav));
            return;
        }

        Permissions.OnPermissionsChanged += OnPermissionsChanged;
        TaskTracker.OnChanged += OnTrackedTasksChanged;

        // A user without any readable dashboard resource gets the empty state without leaking
        // aggregate counts or opening realtime subscriptions for data they cannot access.
        if (Permissions.IsLoaded && !CanViewDashboard)
            return;

        Cache.Seed<DashboardOverviewDto>(DashboardCacheKey, value => _dashboard = value);
        Cache.Seed<AppMonitoringSummaryDto>(AppSummaryCacheKey, value => _appSummary = value);
        Cache.Seed<List<ProjectDto>>(ProjectsCacheKey, value => _projects = value);

        // The projects table reads its own list: started now, awaited once the overview is drawn.
        var projectsLoad = LoadProjectsAsync();

        try
        {
            // FRONT-020: an answer that lands after a sign-out is neither cached nor shown.
            var ticket = Cache.Begin();
            var dashboard = await Api.Monitoring.GetDashboardAsync();
            if (Cache.TryStore(ticket, DashboardCacheKey, dashboard)) _dashboard = dashboard;
        }
        catch (HttpRequestException ex)
        {
            // Handled by ErrorNotificationHandler/AuthDelegatingHandler
            Logger.LogWarning(ex, "[Home] Dashboard load failed");
            _dashboardLoadFailed = true;
        }
        finally
        {
            _dashboardLoading = false;
            StateHasChanged();
        }

        await projectsLoad;

        try
        {
            var ticket = Cache.Begin();
            var summary = await Api.Monitoring.GetAppMonitoringSummaryAsync();
            if (Cache.TryStore(ticket, AppSummaryCacheKey, summary)) _appSummary = summary;
        }
        catch (HttpRequestException ex)
        {
            Logger.LogWarning(ex, "[Home] App monitoring summary load failed");
            _appSummaryLoadFailed = true;
        }
        finally
        {
            _appSummaryLoading = false;
        }

        // The hubs only refresh the page: it is drawn from what was read, never after they have started.
        StateHasChanged();
        await ConnectHubsAsync();
    }

    private async Task LoadProjectsAsync()
    {
        try
        {
            var ticket = Cache.Begin();
            var projects = await Api.Projects.GetAllProjectsAsync(sortBy: "name");
            if (Cache.TryStore(ticket, ProjectsCacheKey, projects)) _projects = projects;
        }
        catch (HttpRequestException ex)
        {
            // Handled by ErrorNotificationHandler/AuthDelegatingHandler
            Logger.LogWarning(ex, "[Home] Projects load failed");
        }
        finally
        {
            _projectsLoading = false;
        }
    }

    private Task ReloadProjectsAsync() => InvokeAsync(async () =>
    {
        try
        {
            var ticket = Cache.Begin();
            var projects = await Api.Projects.GetAllProjectsAsync(sortBy: "name");
            if (!Cache.IsCurrent(ticket)) return;
            // The grid notes the rows it holds before the new ones land, so a project that appeared reads bold for a few seconds.
            if (_projectsGrid is not null) await _projectsGrid.Refresh();
            if (Cache.TryStore(ticket, ProjectsCacheKey, projects)) _projects = projects;
        }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "Home.ReloadProjectsAsync"); /* hub-triggered reload - silent on auth failure */ }
        StateHasChanged();
    });

    private void OnPermissionsChanged() => InvokeAsync(StateHasChanged);

    private void OnTrackedTasksChanged()
    {
        if (Auth.IsAdmin)
            _ = _dashboardCoalescer.RequestAsync(ReloadAsync, _lifetime);
    }

    // Keep the dashboard cards and grids fresh: server lifecycle/heartbeat changes the
    // online/offline counts, pipeline run events change "recent runs". Best-effort - a hub
    // failure leaves the page static (still loaded once).
    private async Task ConnectHubsAsync()
    {
        // Stop initialization if the page was left during loading so no hub outlives the page.
        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("servers");
            _serversHub = connection;
            connection.On<ServerDto>("ServerRegistered", _ => RequestDashboardReloadAsync());
            // R-101 / O-20: a renamed server, or a runner or isolation setting changed by an admin, is a ServerUpdated.
            connection.On<ServerDto>("ServerUpdated", _ => RequestDashboardReloadAsync());
            connection.On<int>("ServerRemoved", _ => RequestDashboardReloadAsync());
            connection.On<int>("ServerOffline", _ => RequestDashboardReloadAsync());
            connection.On<int, ServerHeartbeatDto>("ServerHeartbeat", (_, _) => RequestDashboardReloadAsync());
            connection.RejoinOnReconnect(async () =>
            {
                await connection.InvokeAsync("JoinAllServers");
                await ReloadAsync();
            });
            await connection.StartAsync(_lifetime);
            await connection.InvokeAsync("JoinAllServers");
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "Home.ConnectHubsAsync"); /* best-effort */ }

        // The page may have been left while the preceding hub started.
        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("pipelines");
            _pipelinesHub = connection;
            connection.On<int, int>("PipelineRunStarted", (_, _) => RequestRunReloadsAsync());
            connection.On<int, PipelineStatus>("PipelineRunCompleted", (_, _) => RequestRunReloadsAsync());
            connection.On<int>("PipelineRunCancelled", _ => RequestRunReloadsAsync());
            connection.RejoinOnReconnect(async () =>
            {
                await connection.InvokeAsync("JoinPipelineUpdatesGroup");
                await ReloadAsync();
                await ReloadProjectsAsync();
            });
            await connection.StartAsync(_lifetime);
            await connection.InvokeAsync("JoinPipelineUpdatesGroup");
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "Home.ConnectHubsAsync"); /* best-effort */ }

        // The page may have been left while the preceding hub started.
        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("entities");
            _entitiesHub = connection;
            connection.On<ResourceType, int, string>("EntityChanged", (type, _, _) =>
                type == ResourceType.Project
                    ? Task.WhenAll(
                        _appSummaryCoalescer.RequestAsync(ReloadAppSummaryAsync, _lifetime),
                        _projectsCoalescer.RequestAsync(ReloadProjectsAsync, _lifetime))
                    : Task.CompletedTask);
            connection.RejoinOnReconnect(async () =>
            {
                await connection.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
                await ReloadAppSummaryAsync();
            });
            await connection.StartAsync(_lifetime);
            await connection.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "Home.ConnectHubsAsync"); /* best-effort */ }
    }

    private Task ReloadAppSummaryAsync() => InvokeAsync(async () =>
    {
        try
        {
            var ticket = Cache.Begin();
            var summary = await Api.Monitoring.GetAppMonitoringSummaryAsync();
            if (Cache.TryStore(ticket, AppSummaryCacheKey, summary)) _appSummary = summary;
        }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "Home.ReloadAppSummaryAsync"); /* hub-triggered reload - silent on auth failure */ }
        StateHasChanged();
    });

    private Task RequestDashboardReloadAsync() =>
        _dashboardCoalescer.RequestAsync(ReloadAsync, _lifetime);

    // A run that starts or ends changes the recent runs and, once finished, a project's grade and version.
    private Task RequestRunReloadsAsync() => Task.WhenAll(
        _dashboardCoalescer.RequestAsync(ReloadAsync, _lifetime),
        _projectsCoalescer.RequestAsync(ReloadProjectsAsync, _lifetime));

    private Task ReloadAsync()
    {
        if (_reloading) return Task.CompletedTask;
        _reloading = true;
        return InvokeAsync(async () =>
        {
            try
            {
                var ticket = Cache.Begin();
                var dashboard = await Api.Monitoring.GetDashboardAsync();
                if (!Cache.IsCurrent(ticket)) return;
                // The grid notes the rows it holds before the new ones land, so a server that
                // appeared reads bold for a few seconds.
                if (_serversGrid is not null) await _serversGrid.Refresh();
                if (Cache.TryStore(ticket, DashboardCacheKey, dashboard)) _dashboard = dashboard;
            }
            catch (HttpRequestException ex) { Logger.LogReadKept(ex, "Home.ReloadAsync"); /* hub-triggered reload - silent on auth failure */ }
            finally { _reloading = false; }
            StateHasChanged();
        });
    }

    private static LyraTone GetRunBadge(PipelineStatus status) => PipelineHelper.GetRunBadge(status);

    public async ValueTask DisposeAsync()
    {
        // Disposed once: a second call would Cancel() the already disposed lifetime source.
        if (_disposed) return;
        _disposed = true;
        _lifetimeCts.Cancel();
        Permissions.OnPermissionsChanged -= OnPermissionsChanged;
        TaskTracker.OnChanged -= OnTrackedTasksChanged;
        if (_serversHub is not null)
        {
            await _serversHub.LeaveBestEffortAsync("LeaveAllServers");
            await _serversHub.DisposeAsync();
        }
        if (_pipelinesHub is not null)
        {
            await _pipelinesHub.LeaveBestEffortAsync("LeavePipelineUpdatesGroup");
            await _pipelinesHub.DisposeAsync();
        }
        if (_entitiesHub is not null)
        {
            await _entitiesHub.LeaveBestEffortAsync("LeaveEntityUpdates", ResourceType.Project);
            await _entitiesHub.DisposeAsync();
        }
        _lifetimeCts.Dispose();
    }
}
