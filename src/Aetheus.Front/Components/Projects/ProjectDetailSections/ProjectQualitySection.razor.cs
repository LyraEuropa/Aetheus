// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.WebUtilities;

namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

using Aetheus.Front.Components.Analysis;
public partial class ProjectQualitySection : ComponentBase, IAsyncDisposable
{
    [Inject] private ILogger<ProjectQualitySection> Logger { get; set; } = default!;
    private static readonly string[] QualitySectionSlugs = ["overview", "findings", "fixed", "cve"];
    private const int FindingsSectionIndex = 1;
    private const int FixedSectionIndex = 2;
    private const int CveSectionIndex = 3;

    /// <summary>The fact tiles are smaller than the tiles of a run overview (14rem).</summary>
    private const string QualityTileMinColumnWidth = "9.5rem";

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private ProjectDetailLoader Loader { get; set; } = default!;

    [Parameter] public int ProjectId { get; set; }

    /// <summary>The project header's menu outlet.</summary>
    [CascadingParameter] public ProjectSectionMenu? SectionMenu { get; set; }


    private bool _loading = true;
    private ProjectQualityTrendDto _trend = new();
    private List<CoveragePoint> _coverage = [];
    private List<TestPoint> _tests = [];
    private List<ComplexityPoint> _complexity = [];
    private IReadOnlyList<LyraChartPoint> TestPassedPoints => LyraChartData.Indexed(_tests, point => point.Passed, point => point.Label);
    private IReadOnlyList<LyraChartPoint> TestFailedPoints => LyraChartData.Indexed(_tests, point => point.Failed, point => point.Label);
    private IReadOnlyList<LyraChartPoint> ComplexityCrapPoints => LyraChartData.Indexed(_complexity, point => point.Crap, point => point.Label);
    private IReadOnlyList<LyraChartPoint> ComplexityAveragePoints => LyraChartData.Indexed(_complexity, point => point.AvgCc, point => point.Label);
    private AnalysisProjectSummaryDto _summary = new();
    // What the findings grid opens filtered on, shown in its column headers (Status on Open by
    // default, or what a summary shortcut asked for) and removable there.
    private FindingColumnDefaults _findingDefaults = FindingColumnDefaults.OpenOnly;
    private ProjectFindingsGrid? _findingsGrid;
    private HubConnection? _realtime;
    private CancellationTokenSource? _reloadDebounce;
    private bool _disposed;
    private int? _loadedProjectId;
    private int _qualitySectionIndex;

    private bool HasAny => _summary.Grade is not null
        || _coverage.Count > 0 || _tests.Count > 0 || _complexity.Count > 0;

    // A chart alone takes the full width instead of half of it beside an empty column.
    private int ChartLargeSpan => _tests.Count >= 2 && _complexity.Count >= 2 ? 6 : 12;

    /// <summary>A chart alone spans the card (wide and low), two share the row.</summary>
    private double ChartAspectRatio => ChartLargeSpan == 12 ? 4 : 2;

    /// <summary>The Findings and Fixed tabs are one grid over the project's findings; the Fixed one is
    /// held on the Fixed status (R-26), whatever the column headers say.</summary>
    private bool ShowsFindingsGrid => _qualitySectionIndex is FindingsSectionIndex or FixedSectionIndex;

    private bool OnFixedTab => _qualitySectionIndex == FixedSectionIndex;

    private bool HasCountTiles => _summary.OpenCount > 0 || _summary.NewCount > 0 || _summary.CriticalCount > 0 || _summary.HighCount > 0;

    /// <summary>R-25: the short application version ("1.5.24"); the shortened identifier when the release
    /// carries no application version, never the long one.</summary>
    private string LatestReleaseText => _summary.LatestReleaseApplicationVersion is { Length: > 0 } version
        ? version
        : ShortId.Shorten(_summary.LatestReleaseVersion);

    /// <summary>Where the commit and date tiles lead: the commit page, else the analysis run.</summary>
    private string? CommitTileHref => GradeCommitHref ?? (_summary.LastAnalysisRunId is { } runId ? $"/pipelines/runs/{runId}" : null);

    private string LastAnalysisText => _summary.LastAnalysisAt?.ToString("g") ?? L["Never"];

    protected override async Task OnParametersSetAsync()
    {
        _qualitySectionIndex = QualitySectionIndexFromUri();

        // Query-only tab navigation must not replay the overview requests. The findings grid is
        // server-rendered only when its tab is active and performs its own single paged request.
        if (_loadedProjectId == ProjectId && !_loading) return;

        _loading = true;
        ResetProjectState();
        try
        {
            var trendTask = Api.Analysis.GetProjectQualityTrendAsync(ProjectId);
            var summaryTask = Api.Analysis.GetAnalysisSummaryAsync(ProjectId);
            await Task.WhenAll(trendTask, summaryTask);
            _trend = await trendTask;
            _summary = await summaryTask;
        }
        catch (HttpRequestException)
        {
            ResetProjectState();
        }

        _coverage = _trend.Coverage
            .Select(c => new CoveragePoint(PipelineRunPresentation.TrendLabel(c.PipelineName, c.RunNumber), Math.Round(c.LineRate * 100, 1), Math.Round(c.BranchRate * 100, 1)))
            .ToList();
        _tests = _trend.Tests
            .Select(t => new TestPoint(PipelineRunPresentation.TrendLabel(t.PipelineName, t.RunNumber), t.Passed, t.Failed))
            .ToList();
        _complexity = _trend.Complexity
            .Where(c => c.CrapAvg.HasValue)
            .Select(c => new ComplexityPoint(PipelineRunPresentation.TrendLabel(c.PipelineName, c.RunNumber), Math.Round(c.CrapAvg!.Value, 1), Math.Round(c.AvgCyclomatic, 1)))
            .ToList();

        _loadedProjectId = ProjectId;
        _loading = false;
        // The hub only refreshes the page: it is drawn from what was read, never after the hub has started
        // (a start that stalls kept the section on its loader).
        StateHasChanged();
        if (_realtime is null && !_disposed) await StartRealtimeAsync();
    }

    private async Task OnQualitySectionChangedAsync(int index)
    {
        _qualitySectionIndex = Math.Clamp(index, 0, QualitySectionSlugs.Length - 1);
        PublishMenuActions();
    }

    /// <summary>Findings export belongs beneath the table; the section publishes no separate header
    /// action.</summary>
    private void PublishMenuActions() => SectionMenu?.Clear();

    protected override void OnAfterRender(bool firstRender) => PublishMenuActions();

    private int QualitySectionIndexFromUri()
    {
        var query = QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(Navigation.Uri).Query);
        return query.TryGetValue("tab", out var tab)
            ? Math.Max(0, Array.FindIndex(QualitySectionSlugs, slug => string.Equals(slug, tab.ToString(), StringComparison.OrdinalIgnoreCase)))
            : 0;
    }

    /// <summary>Analysis-report completion arrives through the entities hub as a project
    /// change.</summary>
    private async Task StartRealtimeAsync()
    {
        try
        {
            // Held in a local: DisposeAsync during the start disposes it, and the start then joins nothing.
            var hub = HubFactory.Create("entities");
            _realtime = hub;
            hub.On<ResourceType, int, string>("EntityChanged", (type, id, _) =>
                type == ResourceType.Project && id == ProjectId ? QueueRealtimeReloadAsync() : Task.CompletedTask);
            hub.RejoinOnReconnect(async () =>
            {
                await hub.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
                await QueueRealtimeReloadAsync();
            });
            await hub.StartAsync();
            if (_disposed) return;
            await hub.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // Hub unavailable, or the page left while it connected: the page keeps what it loaded.
            Logger.LogRealtimeUnavailable(ex, "ProjectQualitySection.StartRealtimeAsync");
        }
    }

    /// <summary>Debounce report bursts so a run's closely spaced scanner events produce one reload
    /// after they settle.</summary>
    internal static readonly TimeSpan RealtimeReloadQuietPeriod = TimeSpan.FromSeconds(5);

    private Task QueueRealtimeReloadAsync()
    {
        // Ignore late entity events once disposal starts to avoid using a disposed debounce source.
        if (_disposed) return Task.CompletedTask;
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        _reloadDebounce = new CancellationTokenSource();
        var token = _reloadDebounce.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RealtimeReloadQuietPeriod, token);
                await InvokeAsync(async () =>
                {
                    _summary = await Api.Analysis.GetAnalysisSummaryAsync(ProjectId, token);
                    if (ShowsFindingsGrid && _findingsGrid is not null) await _findingsGrid.ReloadAsync();
                    StateHasChanged();
                });
            }
            catch (OperationCanceledException) { Logger.LogCancelled("ProjectQualitySection.QueueRealtimeReloadAsync"); }
        }, token);
        return Task.CompletedTask;
    }

    private async Task OpenFindingsAsync(
        AnalysisFindingStatus? status = null,
        AnalysisSeverity? severity = null,
        bool? isNew = null)
    {
        // A shortcut sets the column filters themselves, visible and removable in the headers. The
        // grid is not on screen from the overview, so its columns open with them.
        _findingDefaults = new FindingColumnDefaults(status, severity, isNew);
        if (_findingsGrid is not null)
        {
            await _findingsGrid.ApplyDefaultsAsync(_findingDefaults);
            return;
        }

        SelectQualitySection(FindingsSectionIndex);
    }

    private void SelectQualitySection(int index)
    {
        _qualitySectionIndex = Math.Clamp(index, 0, QualitySectionSlugs.Length - 1);
        var slug = _qualitySectionIndex == 0 ? null : QualitySectionSlugs[_qualitySectionIndex];
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("tab", slug));
    }

    private static async Task ReloadFromFirstPageAsync<T>(AetheusDataGrid<T>? grid)
        where T : notnull
    {
        if (grid is null) return;
        await grid.GoToPage(0);
        await grid.Reload();
    }

    private void ResetProjectState()
    {
        _trend = new();
        _summary = new();
        _findingDefaults = FindingColumnDefaults.OpenOnly;
    }

    /// <summary>The recorded commit's page; the commit page finds its repository. Null (plain text)
    /// when the project's history does not hold the commit.</summary>
    private string? GradeCommitHref => _summary.GradeCommitId is { } commitId
        ? $"/git-repositories/commits/{commitId}"
        : null;

    private static string? ShortHash(string? hash) =>
        string.IsNullOrWhiteSpace(hash) ? null : hash.Length > 8 ? hash[..8] : hash;

    private sealed record CoveragePoint(string Label, double LinePct, double BranchPct);
    private sealed record TestPoint(string Label, int Passed, int Failed);
    private sealed record ComplexityPoint(string Label, double Crap, double AvgCc);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        SectionMenu?.Clear();
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        _reloadDebounce = null;
        if (_realtime is not null) await _realtime.DisposeAsync();
    }
}
