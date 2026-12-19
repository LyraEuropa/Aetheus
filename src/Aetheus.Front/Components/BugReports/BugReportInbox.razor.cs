// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;

namespace Aetheus.Front.Components.BugReports;

public partial class BugReportInbox
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ILogger<BugReportInbox> Logger { get; set; } = default!;

    [Parameter, EditorRequired] public int ProjectId { get; set; }

    private List<BugReportSummaryDto> _reports = [];
    private AetheusDataGrid<BugReportSummaryDto>? _grid;
    private int _totalCount;
    private int _pageSize = 25;
    private bool _loading = true;
    private int? _loadedProjectId;

    private readonly string[] _statusValues = [nameof(BugReportStatus.Open), nameof(BugReportStatus.Closed)];

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedProjectId == ProjectId) return;
        var firstLoad = _loadedProjectId is null;
        _loadedProjectId = ProjectId;
        // The first page is read by the grid's own LoadData; a project change reloads it.
        if (!firstLoad && _grid is not null)
            await _grid.GoToPage(0, forceReload: true);
    }

    private async Task OnLoadData(GridLoadArgs args)
    {
        _pageSize = args.ToPageRequest(25).PageSize;
        _loading = true;
        try
        {
            var result = await ReadPageAsync(args);
            _reports = result.Items;
            _totalCount = result.TotalCount;
        }
        catch (HttpRequestException ex)
        {
            Logger.LogReadKept(ex, "BugReportInbox.OnLoadData");
            _reports = [];
            _totalCount = 0;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>One page of the export, with the grid's sort and column filters.</summary>
    internal Task<PaginatedResult<BugReportSummaryDto>> ReadExportAsync(GridLoadArgs args) => ReadPageAsync(args);

    private Task<PaginatedResult<BugReportSummaryDto>> ReadPageAsync(GridLoadArgs args)
    {
        var (page, pageSize) = args.ToPageRequest(25);
        var (sortBy, sortDescending) = args.ToSortRequest("ReceivedAt", fallbackDescending: true);
        return Api.BugReports.GetPageAsync(
            ProjectId, page, pageSize, args.ToApiFilters(), sortBy, sortDescending);
    }

    private void Open(BugReportSummaryDto report) => Nav.NavigateTo($"/projects/{ProjectId}/bug-reports/{report.Id}");

    private static OmniTone StatusTone(BugReportStatus status) =>
        status == BugReportStatus.Open ? OmniTone.Warning : OmniTone.Success;

    private string StatusText(BugReportStatus status) =>
        status == BugReportStatus.Open ? L["BugReportStatusOpen"] : L["BugReportStatusClosed"];

    private string StatusFilterText(string value) =>
        Enum.TryParse<BugReportStatus>(value, ignoreCase: true, out var status) ? StatusText(status) : value;
}
