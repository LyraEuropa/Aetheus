// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

public partial class ServerLogsSection : IAsyncDisposable
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;

    [Parameter, EditorRequired] public int ServerId { get; set; }

    private AetheusDataGrid<TaskLogDto>? _grid;
    private List<TaskLogDto> _logs = [];
    private int _totalCount;
    private int? _loadedServerId;
    private bool _loading;
    private bool _loadFailed;
    private readonly PushRefresh _pushRefresh = new();

    // O-20: new lines of any task of the server, a task still running included, arrive on the server's
    // ServerLogsChanged (scoped Server feed of the entities hub); a burst of batches is coalesced into one reload.
    private EntityOperationalFeed? _liveFeed;

    // The level filter lists the translated levels, built once for a stable delegate.
    private Func<string, string>? _levelText;
    private Func<string, string> LevelText => _levelText ??= GridFilterText.ForEnum<TaskLogLevel>(L);

    protected override async Task OnParametersSetAsync()
    {
        _liveFeed ??= new EntityOperationalFeed(HubFactory);
        _ = _liveFeed.StartAsync(ResourceType.Server, OperationalRealtimeEvents.ServerLogsChanged, ServerId,
            () => InvokeAsync(RefreshFromPushAsync));
        if (_loadedServerId == ServerId) return;
        var switched = _loadedServerId is not null;
        _loadedServerId = ServerId;
        // The first load comes from the grid itself; another server on the same instance starts over
        // from its first block, with the filters the reader set.
        if (switched && _grid is not null)
        {
            _logs = [];
            _totalCount = 0;
            await _grid.Reload();
        }
    }

    /// <summary>
    /// O-20: a task of this server ended, its log lines are stored: the grid reads its current block again, with the
    /// reader's sort and filters. The lines of a task still running come through <see cref="RefreshFromPushAsync"/>.
    /// </summary>
    internal Task HandleTaskCompletedAsync(TaskCompletedNotification _) => _grid?.Reload() ?? Task.CompletedTask;

    /// <summary>O-20: new lines were stored for this server: the grid reads its current block again in place, with
    /// the reader's sort and filters, and without the loader.</summary>
    private async Task RefreshFromPushAsync()
    {
        if (_grid is null) return;
        await _pushRefresh.RunAsync(_grid.Refresh);
        StateHasChanged();
    }

    /// <summary>Reads an export page with the same sorting and column filters as the
    /// grid.</summary>
    private Task<PaginatedResult<TaskLogDto>> ReadExportAsync(GridLoadArgs args)
    {
        var (page, pageSize) = args.ToPageRequest(defaultPageSize: 50);
        var sort = args.Sorts?.FirstOrDefault();
        return Api.Servers.GetServerLogsAsync(ServerId, page, pageSize, args.ToApiFilters(),
            sortBy: sort?.Property, sortDescending: sort?.SortOrder == GridSortOrder.Descending);
    }

    private async Task LoadLogsAsync(GridLoadArgs args)
    {
        var serverId = ServerId;
        var (page, pageSize) = args.ToPageRequest(defaultPageSize: 50);
        var filters = args.ToApiFilters();
        var sort = args.Sorts?.FirstOrDefault();
        if (!_pushRefresh.Running) _loading = true;
        _loadFailed = false;
        try
        {
            var result = await Api.Servers.GetServerLogsAsync(
                serverId, page, pageSize, filters,
                sortBy: sort?.Property,
                sortDescending: sort?.SortOrder == GridSortOrder.Descending);
            if (ServerId != serverId) return;
            _logs = result.Items;
            _totalCount = result.TotalCount;
        }
        catch (HttpRequestException)
        {
            if (ServerId != serverId) return;
            _logs = [];
            _totalCount = 0;
            _loadFailed = true;
        } // 401 on expired JWT - redirect handled by AuthProvider
        finally
        {
            if (ServerId == serverId) _loading = false;
        }
    }

    // Recette R3-35: clicking a line opens that exact entry.
    private Task OpenEntryAsync(TaskLogDto log) => Logs.LogEntryDialog.OpenAsync(Dialog, L, log.Message);

    private static OmniTone GetLevelBadge(TaskLogLevel level) => DisplayFormatting.TaskLogBadge(level);

    public async ValueTask DisposeAsync()
    {
        if (_liveFeed is not null)
            await _liveFeed.DisposeAsync();
    }
}
