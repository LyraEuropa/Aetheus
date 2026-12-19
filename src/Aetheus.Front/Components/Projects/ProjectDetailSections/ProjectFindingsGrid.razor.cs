// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

using Aetheus.Front.Components.Analysis;

/// <summary>The findings of a project as a server-read grid: the first page read as the component is set (the grid's own
/// first request shares it, whichever comes first), the column header filters as the only filters, the sort, and the paged Markdown
/// export. Shared by the Quality page (Findings and Fixed tabs) and the project overview (Constats tab).</summary>
public partial class ProjectFindingsGrid : ComponentBase
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [Parameter, EditorRequired] public int ProjectId { get; set; }

    /// <summary>The Fixed list: held on the Fixed status whatever the column headers say, without a Status column
    /// (R-26).</summary>
    [Parameter] public bool Fixed { get; set; }

    /// <summary>The filters the columns open with; <see cref="FindingColumnDefaults.OpenOnly"/> unless a summary
    /// shortcut of the caller asked for others. Later changes go through <see cref="ApplyDefaultsAsync"/>.</summary>
    [Parameter] public FindingColumnDefaults Defaults { get; set; } = FindingColumnDefaults.OpenOnly;

    private List<AnalysisFindingDto> _findings = [];
    private int _findingCount;
    private FindingColumnDefaults _defaults = FindingColumnDefaults.OpenOnly;
    private string? _findingSearch;
    private IReadOnlyList<AnalysisCategory> _findingCategories = [];
    private IReadOnlyList<AnalysisSeverity> _findingSeverities = [];
    private IReadOnlyList<AnalysisFindingStatus> _findingStatuses = [];
    private bool? _findingIsNew;
    private string? _findingResponsible;
    private (int? From, int? To, int? Not) _findingIdRange;
    private AetheusDataGrid<AnalysisFindingDto>? _grid;
    private FindingQuery? _lastFindingQueryKey;
    private FindingQuery? _runningFindingQuery;
    private Task _runningFindingRead = Task.CompletedTask;
    private int? _loadedProjectId;

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedProjectId == ProjectId) return;
        _defaults = Defaults;
        _loadedProjectId = ProjectId;
        ResetRows();
        try
        {
            await LoadFindingsAsync(new GridLoadArgs { Skip = 0, Top = 25, Filters = _defaults.AsFilters() });
        }
        catch (HttpRequestException)
        {
            ResetRows();
        }
    }

    /// <summary>Opens the columns on other filters (a summary shortcut), visible and removable in the headers.</summary>
    public async Task ApplyDefaultsAsync(FindingColumnDefaults defaults)
    {
        _defaults = defaults;
        _lastFindingQueryKey = null;
        if (_grid?.Grid is { } grid) await grid.SetFiltersAsync(defaults.AsColumnValues(), replace: true);
    }

    /// <summary>Reads the rows again (the project's findings changed).</summary>
    public async Task ReloadAsync()
    {
        _lastFindingQueryKey = null;
        if (_grid is not null) await _grid.Reload();
    }

    private async Task LoadFindingsAsync(GridLoadArgs args)
    {
        // The column header filters, and only they, are the filters of the findings.
        ApplyHeaderFilters(args);
        var queryKey = FindingQueryKey(args);
        if (queryKey == _lastFindingQueryKey) return;

        // The first read and the grid's own load ask the same page within the same moment: they share one
        // request (the grid's answer waits for the read already on its way).
        if (queryKey == _runningFindingQuery)
        {
            await _runningFindingRead;
            return;
        }

        _runningFindingQuery = queryKey;
        var read = ReadFindingPageAsync(args, queryKey);
        if (queryKey == _runningFindingQuery) _runningFindingRead = read;
        await read;
    }

    private async Task ReadFindingPageAsync(GridLoadArgs args, FindingQuery queryKey)
    {
        try
        {
            var (page, size) = Page(args);
            var result = await FetchFindingsAsync(page, size, Sort(args), Descending(args));
            // A read overtaken by a newer query leaves the rows to it, whatever the order of the answers.
            if (queryKey != _runningFindingQuery) return;
            _findings = result.Items;
            _findingCount = result.TotalCount;
            _lastFindingQueryKey = queryKey;
        }
        finally
        {
            if (queryKey == _runningFindingQuery)
            {
                _runningFindingQuery = null;
                _runningFindingRead = Task.CompletedTask;
            }
        }
    }

    /// <summary> One page of the findings export, every page read from the API with the sort and
    /// the column filters of the grid. Those are the filters the grid's last load applied, so
    /// applying them again leaves the page's filters as they were; the rows on screen are not
    /// touched. </summary>
    private Task<PaginatedResult<AnalysisFindingDto>> ReadFindingsAsync(GridLoadArgs args)
    {
        ApplyHeaderFilters(args);
        var (page, size) = Page(args);
        return FetchFindingsAsync(page, size, Sort(args), Descending(args));
    }

    private void ApplyHeaderFilters(GridLoadArgs args)
    {
        _findingSearch = args.ColumnFilter(nameof(AnalysisFindingDto.Title)) ?? args.ColumnFilter(nameof(AnalysisFindingDto.RuleId));
        _findingCategories = args.ColumnFilterValues<AnalysisCategory>(nameof(AnalysisFindingDto.Category));
        _findingSeverities = args.ColumnFilterValues<AnalysisSeverity>(nameof(AnalysisFindingDto.Severity));
        _findingStatuses = Fixed
            ? [AnalysisFindingStatus.Fixed]
            : args.ColumnFilterValues<AnalysisFindingStatus>(nameof(AnalysisFindingDto.Status));
        _findingResponsible = args.ColumnFilter(nameof(AnalysisFindingDto.Responsible));
        _findingIsNew = bool.TryParse(args.ColumnFilter(FindingColumnDefaults.IsNewColumn), out var isNew) ? isNew : null;
        _findingIdRange = args.ColumnWholeNumberRange(nameof(AnalysisFindingDto.Id));
    }

    /// <summary>One value of a column travels in the historical single parameter, several in the list
    /// one, so a link or a client written for the single parameter keeps working.</summary>
    private Task<PaginatedResult<AnalysisFindingDto>> FetchFindingsAsync(int page, int size, string? sortBy, bool sortDescending) =>
        Api.Analysis.GetAnalysisFindingsAsync(ProjectId, page, size, _findingSearch,
            Single(_findingCategories), Single(_findingSeverities), Single(_findingStatuses), _findingIsNew,
            scanner: null, branch: null, responsible: _findingResponsible, sortBy: sortBy, sortDescending: sortDescending,
            categories: Several(_findingCategories), severities: Several(_findingSeverities), statuses: Several(_findingStatuses),
            idFrom: _findingIdRange.From, idTo: _findingIdRange.To, idNot: _findingIdRange.Not);

    private static T? Single<T>(IReadOnlyList<T> values) where T : struct => values.Count == 1 ? values[0] : null;
    private static IReadOnlyList<T>? Several<T>(IReadOnlyList<T> values) => values.Count > 1 ? values : null;

    private void OpenFinding(AnalysisFindingDto item) => Navigation.NavigateTo($"/analysis/findings/{item.Id}");

    private void ResetRows()
    {
        _findings = [];
        _findingCount = 0;
        _lastFindingQueryKey = null;
        _runningFindingQuery = null;
    }

    private static (int Page, int Size) Page(GridLoadArgs args)
    {
        var size = Math.Clamp(args.Top ?? 25, 1, 200);
        return (((args.Skip ?? 0) / size) + 1, size);
    }

    private static string? Sort(GridLoadArgs args) => args.Sorts?.FirstOrDefault()?.Property;
    private static bool Descending(GridLoadArgs args) =>
        args.Sorts?.FirstOrDefault()?.SortOrder == GridSortOrder.Descending;

    private FindingQuery FindingQueryKey(GridLoadArgs args)
    {
        var (page, size) = Page(args);
        return new FindingQuery(
            page,
            size,
            _findingSearch,
            string.Join(',', _findingCategories),
            string.Join(',', _findingSeverities),
            string.Join(',', _findingStatuses),
            _findingIsNew,
            null,
            null,
            _findingResponsible,
            Sort(args),
            Descending(args),
            _findingIdRange.From,
            _findingIdRange.To,
            _findingIdRange.Not);
    }
}
