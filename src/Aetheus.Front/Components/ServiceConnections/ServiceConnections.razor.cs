// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.ServiceConnections;

public partial class ServiceConnections : IAsyncDisposable
{
    [Inject] private ILogger<ServiceConnections> Logger { get; set; } = default!;
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private UiActions Ui { get; set; } = default!;
    [Inject] private NotifyHelper Notify { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;

    private List<ServiceConnectionDto> _items = [];
    private int _count;
    private bool _loading;
    private string? _search;
    private bool _canWrite;
    private readonly HashSet<int> _testing = [];
    private readonly Dictionary<int, ServiceConnectionTestResultDto> _testResults = [];
    private HubConnection? _hubConnection;
    private bool _disposed;
    private AetheusDataGrid<ServiceConnectionDto>? _grid;

    // The grid's header filters, sent with every page request, and the values they offer.
    private List<GridFilter> _columnFilters = [];
    private ServiceConnectionFilterValuesDto _filterValues = new();
    private Func<string, string>? _typeText;
    private Func<string, string> TypeText => _typeText ??= GridFilterText.ForEnum<ServiceConnectionType>(L);

    protected override async Task OnInitializedAsync()
    {
        Breadcrumb.Set(new BreadcrumbItem(L["ServiceConnections"]));
        // Permissions may land after the page mounts (MainLayout loads them in parallel);
        // subscribe so the create/edit/delete affordances reactivate the moment they arrive.
        Permissions.OnPermissionsChanged += OnPermissionsChanged;
        RefreshCanWrite();
        try { await LoadData(new GridLoadArgs()); }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "ServiceConnections.OnInitializedAsync"); } // 401 on expired JWT - redirect handled by AuthProvider
        StateHasChanged(); // the rows show at once, not after the filter values and the live connection
        await LoadFilterValuesAsync();
        await StartRealtimeAsync();
    }

    private void OnPermissionsChanged()
    {
        RefreshCanWrite();
        InvokeAsync(StateHasChanged);
    }

    private void RefreshCanWrite() => _canWrite = Permissions.CanWrite(ResourceType.ServiceConnection);

    private async Task LoadFilterValuesAsync()
    {
        try { _filterValues = await Api.Settings.GetServiceConnectionFilterValuesAsync(); }
        catch (HttpRequestException) { _filterValues = new ServiceConnectionFilterValuesDto(); }
    }

    /// <summary>One page of the export, with the search, sort and column filters of the
    /// grid.</summary>
    internal Task<PaginatedResult<ServiceConnectionDto>> ReadExportAsync(GridLoadArgs args)
    {
        var (page, pageSize) = args.ToPageRequest(20);
        var (sortBy, sortDescending) = args.ToSortRequest(nameof(ServiceConnectionDto.Name));
        return Api.Settings.GetServiceConnectionsAsync(page, pageSize, _search,
            sortBy: sortBy, sortDescending: sortDescending, filters: args.ToApiFilters());
    }

    internal async Task LoadData(GridLoadArgs args)
    {
        _loading = true;
        var (page, pageSize) = args.ToPageRequest(20);
        var (sortBy, sortDescending) = args.ToSortRequest(nameof(ServiceConnectionDto.Name));
        _columnFilters = args.ToApiFilters();
        var result = await Api.Settings.GetServiceConnectionsAsync(page, pageSize, _search,
            sortBy: sortBy, sortDescending: sortDescending, filters: _columnFilters);
        _items = result.Items;
        _count = result.TotalCount;
        _loading = false;
    }

    // Live changes refresh the current grid page while preserving its sort and filters.
    private async Task RefreshGridAsync()
    {
        try
        {
            if (_grid is not null) await _grid.Refresh();
            else
            {
                // A push, not a handler: no render follows, so the page draws the loaded rows itself.
                await LoadData(new GridLoadArgs());
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "ServiceConnections.RefreshGridAsync"); } // background refresh: a failed reload keeps the current grid
    }

    // A user action (search, create, edit, delete) reloads through the grid, which keeps its sort and filters.
    private async Task ReloadGridAsync()
    {
        try
        {
            if (_grid is not null) await _grid.Reload();
            else await LoadData(new GridLoadArgs());
        }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "ServiceConnections.ReloadGridAsync"); } // post-action reload: a failed reload keeps the current grid
    }

    private async Task StartRealtimeAsync()
    {
        // Left during the initial load: no connection is opened after DisposeAsync (it would never be disposed).
        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("entities");
            _hubConnection = connection;
            connection.On<ResourceType, int, string>("EntityChanged", (type, _, _) =>
                type == ResourceType.ServiceConnection
                    ? InvokeAsync(RefreshGridAsync)
                    : Task.CompletedTask);
            connection.RejoinOnReconnect(() => InvokeAsync(async () =>
            {
                await connection.InvokeAsync("JoinEntityUpdates", ResourceType.ServiceConnection);
                await RefreshGridAsync();
            }));
            await connection.StartAsync();
            await connection.InvokeAsync("JoinEntityUpdates", ResourceType.ServiceConnection);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "ServiceConnections.StartRealtimeAsync"); /* SignalR is best-effort; local mutations still reload explicitly. */ }
    }

    private async Task TestAsync(int id)
    {
        _testing.Add(id);
        _testResults.Remove(id);
        StateHasChanged();
        try
        {
            var result = await Api.Settings.TestServiceConnectionAsync(id);
            // A missing connection (deleted meanwhile) is an honest "error", never a green.
            _testResults[id] = result ?? new ServiceConnectionTestResultDto
            {
                Status = ServiceConnectionTestStatus.Error,
                Message = L["ServiceConnectionNotFound"]
            };
            var testResult = _testResults[id];
            Notify.Notify(
                testResult.Status == ServiceConnectionTestStatus.Valid
                    ? LyraSeverity.Success
                    : LyraSeverity.Danger,
                "TestConnection",
                testResult.Message ?? L["ServiceConnectionTestFailed"]);
        }
        catch (HttpRequestException)
        {
            _testResults[id] = new ServiceConnectionTestResultDto
            {
                Status = ServiceConnectionTestStatus.Error,
                Message = L["ServiceConnectionTestFailed"]
            };
            Notify.Error("Error", "ServiceConnectionTestFailed");
        }
        finally
        {
            _testing.Remove(id);
            StateHasChanged();
        }
    }

    private Task OpenCreateDialogAsync() => OpenEditDialogAsync(null);

    private async Task OpenEditDialogAsync(ServiceConnectionDto? connection)
    {
        var result = await Dialog.OpenAsync<ServiceConnectionEditDialog>(
            connection is null ? L["Create"] : L["Edit"],
            new Dictionary<string, object?> { ["ConnectionId"] = connection?.Id },
            new LyraDialogOptions { Width = "640px", CloseDialogOnOverlayClick = true, AutoFocusFirstElement = false });

        // R-10: the dialog hands back what the save answered; the row shows it at once, the read behind it confirms.
        if (result is ServiceConnectionDto saved)
        {
            _testResults.Clear(); // creds may have changed; drop stale badges
            if (_grid is not null) await _grid.ShowRowAsync(saved);
            await LoadFilterValuesAsync();
        }
    }

    private async Task DeleteAsync(ServiceConnectionDto connection)
    {
        var confirmed = await Dialog.Confirm(
            string.Format(L["DeleteServiceConnectionConfirm"], connection.Name), L["Delete"].Value,
            new LyraConfirmOptions { Destructive = true, OkButtonText = L["Delete"].Value, CancelButtonText = L["GoBack"].Value });
        if (confirmed != true) return;

        await Veil.RunAsync(() => Ui.RunAsync(
            () => Api.Settings.DeleteServiceConnectionAsync(connection.Id),
            "Deleted",
            async () =>
            {
                _testResults.Remove(connection.Id);
                if (_grid is not null) await _grid.HideRowAsync(connection);
            },
            errorKey: "DeleteFailed",
            successTitleKey: "Deleted"));
    }

    private static LyraTone StatusBadge(ServiceConnectionTestStatus status) => status switch
    {
        ServiceConnectionTestStatus.Valid => LyraTone.Success,
        ServiceConnectionTestStatus.Invalid => LyraTone.Danger,
        ServiceConnectionTestStatus.Unsupported => LyraTone.Neutral,
        _ => LyraTone.Warning
    };

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Permissions.OnPermissionsChanged -= OnPermissionsChanged;
        if (_hubConnection is null) return;
        await _hubConnection.LeaveBestEffortAsync("LeaveEntityUpdates", ResourceType.ServiceConnection);
        await _hubConnection.DisposeAsync();
        _hubConnection = null;
    }
}
