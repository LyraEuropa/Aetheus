// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

public partial class ProjectLogsSection : ProjectPagedSectionBase<TaskLogDto>, IAsyncDisposable
{
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;

    private PaginatedResult<TaskLogDto>? _result;
    private readonly PushRefresh _pushRefresh = new();

    // O-20: new lines of a pipeline task of the project, and the end of a run of the project, arrive as the project's
    // ProjectLogsChanged (scoped Project feed of the entities hub); a burst of batches is coalesced into one reload.
    private EntityOperationalFeed? _liveFeed;

    protected override string DefaultSortBy => "Timestamp";
    protected override bool DefaultSortDescending => true;

    // The Level header filter is a checkable list of every log level.
    private Func<string, string>? _levelText;
    private Func<string, string> LevelText => _levelText ??= GridFilterText.ForEnum<TaskLogLevel>(L);

    protected override async Task OnParametersSetAsync()
    {
        _liveFeed ??= new EntityOperationalFeed(HubFactory);
        _ = _liveFeed.StartAsync(ResourceType.Project, OperationalRealtimeEvents.ProjectLogsChanged, ProjectId,
            () => InvokeAsync(RefreshFromPushAsync));
        await base.OnParametersSetAsync();
    }

    /// <summary>O-20: the page the reader is on is read again in place, with the sort and filters, without the
    /// loader.</summary>
    private async Task RefreshFromPushAsync()
    {
        await _pushRefresh.RunAsync(LoadAsync);
        StateHasChanged();
    }

    protected override async Task LoadAsync()
    {
        var projectId = ProjectId;
        if (!_pushRefresh.Running) _loading = true;
        PaginatedResult<TaskLogDto> result;
        try
        {
            result = await ReadPageAsync(projectId, _page, _pageSize, _sortBy, _sortDescending, _columnFilters);
        }
        catch (HttpRequestException)
        {
            // A pushed refresh that cannot read keeps the rows already shown.
            if (_pushRefresh.Running) return;
            result = new PaginatedResult<TaskLogDto>();
        }
        if (ProjectId != projectId) return;
        _result = result;
        _loading = false;
    }

    protected override Task<PaginatedResult<TaskLogDto>> ReadPageAsync(
        int projectId, int page, int pageSize, string sortBy, bool sortDescending, IReadOnlyList<GridFilter> filters) =>
        Api.Projects.GetProjectLogsAsync(projectId, page, pageSize, sortBy, sortDescending, filters: filters);

    // Recette R3-35: clicking a line opens that exact entry.
    private Task OpenEntryAsync(TaskLogDto log) => Logs.LogEntryDialog.OpenAsync(Dialog, L, log.Message);

    private static LyraTone GetLevelBadge(TaskLogLevel level) => DisplayFormatting.TaskLogBadge(level);

    public async ValueTask DisposeAsync()
    {
        if (_liveFeed is not null)
            await _liveFeed.DisposeAsync();
    }
}
