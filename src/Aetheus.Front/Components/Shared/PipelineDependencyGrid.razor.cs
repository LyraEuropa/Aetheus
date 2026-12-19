// SPDX-License-Identifier: EUPL-1.2
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

public partial class PipelineDependencyGrid
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;

    [Parameter, EditorRequired] public IReadOnlyList<PipelineDependencyDto> Items { get; set; } = [];
    [Parameter, EditorRequired] public Func<int, string> PipelineHref { get; set; } = default!;
    [Parameter, EditorRequired] public Func<int, string?, Task> RunPipeline { get; set; } = default!;
    [Parameter, EditorRequired] public Func<int, bool, Task> SetFavorite { get; set; } = default!;
    [Parameter] public IReadOnlySet<int> FavoritePipelineIds { get; set; } = new HashSet<int>();
    [Parameter] public IReadOnlySet<int> PendingFavoritePipelineIds { get; set; } = new HashSet<int>();
    [Parameter]
    public IReadOnlyDictionary<int, PipelineFleetItemDto> FleetItems { get; set; }
        = new Dictionary<int, PipelineFleetItemDto>();
    [Parameter] public bool FleetAvailable { get; set; }
    [Parameter] public bool GroupByProject { get; set; }
    /// <summary>The grid ends the page: it takes the height left under it (OE FillAvailableHeight) and
    /// is the one scroll area, instead of paging.</summary>
    [Parameter] public bool FillHeight { get; set; }
    [Parameter] public bool Virtualize { get; set; }
    [Parameter] public bool CanWrite { get; set; }
    [Parameter] public int? ServerId { get; set; }

    /// <summary>R-11: raised after an imported pipeline was synchronized with its external repository, so the host
    /// reads the list again and shows the new commit.</summary>
    [Parameter] public EventCallback ExternalSynchronized { get; set; }

    /// <summary>A checkbox column picks rows for the actions of the host (the cell never opens the pipeline, a click
    /// on the rest of the row still does). The key keeps a picked row picked when the host reads the rows again.</summary>
    [Parameter] public bool Selectable { get; set; }

    /// <summary>The rows picked with the checkbox column.</summary>
    [Parameter] public IReadOnlyList<PipelineDependencyDto> Selected { get; set; } = [];

    [Parameter] public EventCallback<IReadOnlyList<PipelineDependencyDto>> SelectedChanged { get; set; }

    private IReadOnlyList<PipelineDependencyDto> DisplayItems => Items;

    // The grid reads its open rows back from the host on every render, so a host that does not keep them
    // sees every re-render (a live refresh, any state change above) close the row the reader just opened;
    // keyed by pipeline id because a refresh brings freshly read items (E2E 2026-11-02).
    private IReadOnlyList<object> _expandedKeys = [];

    // R-17: the row's Run button is busy for as long as its launch lasts, in the look of the pipeline page's button.
    private readonly HashSet<int> _launchingPipelineIds = [];

    private bool IsLaunching(int pipelineId) => _launchingPipelineIds.Contains(pipelineId);

    private async Task RunAsync(int pipelineId, string? mode)
    {
        if (!_launchingPipelineIds.Add(pipelineId)) return;
        try { await RunPipeline(pipelineId, mode); }
        finally { _launchingPipelineIds.Remove(pipelineId); }
    }

    // Header filters of the catalogue. The model and status columns have no property of their own,
    // so they carry a key and read the fleet data; every delegate is built once so the columns see
    // the same one on every render.
    internal const string TemplateColumn = "Template";
    internal const string StatusColumn = "CatalogStatus";
    internal const string LastRunColumn = "LastRun";
    private static readonly string[] AllStatusCandidates =
        [.. PipelineCatalogView.Statuses(fleetAvailable: true).Select(status => status.ToString())];
    private static readonly string[] RunStatusCandidates =
        [.. PipelineCatalogView.Statuses(fleetAvailable: false).Select(status => status.ToString())];
    private Func<string, string>? _triggerText;
    private Func<string, string>? _statusText;
    private Func<PipelineDependencyDto, object?>? _templateValue;
    private Func<PipelineDependencyDto, object?>? _lastRunValue;
    private Func<PipelineDependencyDto, string, bool>? _statusPredicate;
    private Func<string, string> TriggerText => _triggerText ??= GridFilterText.ForEnum<PipelineTriggerType>(L);
    private IReadOnlyList<string> StatusCandidates => FleetAvailable ? AllStatusCandidates : RunStatusCandidates;
    private Func<string, string> StatusText => _statusText ??= value =>
        Enum.TryParse<PipelineCatalogStatus>(value, ignoreCase: true, out var status)
            ? L[PipelineCatalogView.LabelKey(status)].Value
            : value;
    // R-19: the latest run date (null when the pipeline never ran, which sorts lowest, so last in the newest-first order).
    private Func<PipelineDependencyDto, object?> LastRunValue => _lastRunValue ??= pipeline =>
        pipeline.RecentRuns.FirstOrDefault()?.StartedAt;
    // O-24: the catalogue is grouped by project wherever the project column shows (hub and server scopes), with OE's
    // grouping (on only there, AllowGrouping). The grid owns the groups after the first render: a reader who removes
    // the grouping from the column header keeps that choice across re-renders.
    internal const string ProjectColumn = "ProjectName";
    internal const string RecentRunsColumn = "RecentRuns";
    internal const string DurationColumn = "Duration";
    private IReadOnlyList<OmniDataGridGroup> _groups = [];
    private bool? _groupedByProject;

    protected override void OnParametersSet()
    {
        if (_groupedByProject == GroupByProject) return;
        _groupedByProject = GroupByProject;
        _groups = GroupByProject ? [new OmniDataGridGroup(ProjectColumn)] : [];
    }
    private Func<object?, int, string>? _projectGroupLabel;
    private Func<object?, int, string> ProjectGroupLabel => _projectGroupLabel ??= (value, count) =>
        $"{(value is string { Length: > 0 } name ? name : L["Unassigned"].Value)} ({count})";
    private Func<PipelineDependencyDto, IComparable?>? _recentRunsSortValue;
    private Func<PipelineDependencyDto, IComparable?> RecentRunsSortValue => _recentRunsSortValue ??= RecentRunsSortKey;
    private Func<PipelineDependencyDto, IComparable?>? _durationSortValue;
    private Func<PipelineDependencyDto, IComparable?> DurationSortValue => _durationSortValue ??= DurationSortKey;
    private Func<PipelineDependencyDto, object?>? _durationExportValue;
    private Func<PipelineDependencyDto, object?> DurationExportValue => _durationExportValue ??= DurationText;

    /// <summary>O-24: the latest run's duration without the time it waited for approvals; null while it runs or when
    /// the pipeline never ran.</summary>
    internal static TimeSpan? LastRunDuration(PipelineDependencyDto pipeline)
    {
        if (pipeline.RecentRuns.FirstOrDefault() is not { CompletedAt: { } completedAt } lastRun) return null;
        var duration = completedAt - lastRun.StartedAt - TimeSpan.FromSeconds(lastRun.ApprovalWaitSeconds);
        return duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
    }

    /// <summary>The cell text: the site's duration format (<see cref="DisplayFormatting.Duration"/>, "42min",
    /// "1h57min"), "in progress" for a run not finished, null for a pipeline that never ran.</summary>
    private string? DurationText(PipelineDependencyDto pipeline) => pipeline.RecentRuns.FirstOrDefault() switch
    {
        null => null,
        { CompletedAt: null } => L["RunInProgress"].Value,
        _ => DisplayFormatting.Duration(LastRunDuration(pipeline)!.Value)
    };

    /// <summary>A finished run sorts on its duration, a running one after every finished one (it lasts at least
    /// as long as it has run, its end is unknown), a pipeline that never ran lowest.</summary>
    internal static IComparable? DurationSortKey(PipelineDependencyDto pipeline) => pipeline.RecentRuns.FirstOrDefault() switch
    {
        null => null,
        { CompletedAt: null } => double.MaxValue,
        _ => LastRunDuration(pipeline)!.Value.TotalSeconds
    };

    /// <summary>O-24: the "recent runs" column sorts on the latest run's status, failures first and successes
    /// last (<see cref="StatusSortRank"/>), then on its start; a pipeline that never ran sorts lowest.</summary>
    internal static IComparable? RecentRunsSortKey(PipelineDependencyDto pipeline) =>
        pipeline.RecentRuns.FirstOrDefault() is { } lastRun ? (StatusSortRank(lastRun.Status), lastRun.StartedAt) : null;

    internal static int StatusSortRank(PipelineStatus status) => status switch
    {
        PipelineStatus.Failed => 0,
        PipelineStatus.RolledBack => 1,
        PipelineStatus.Rejected => 2,
        PipelineStatus.Cancelled => 3,
        PipelineStatus.Partial => 4,
        PipelineStatus.AwaitingResume => 5,
        PipelineStatus.WaitingForApproval => 6,
        PipelineStatus.Running => 7,
        PipelineStatus.Pending => 8,
        _ => 9
    };

    private Func<PipelineDependencyDto, object?> TemplateValue => _templateValue ??= pipeline =>
        FleetItem(pipeline.Id) is { } fleetItem
            ? string.IsNullOrWhiteSpace(fleetItem.TemplateName) ? L["AutonomousPipeline"].Value : fleetItem.TemplateName
            : null;
    private Func<PipelineDependencyDto, string, bool> StatusPredicate => _statusPredicate ??= (pipeline, encoded) =>
        PipelineCatalogView.MatchesAny(pipeline, ParseStatuses(encoded), FleetItems);

    /// <summary>The chosen statuses of the multi-select filter; an unknown value is ignored.</summary>
    internal static IReadOnlyCollection<PipelineCatalogStatus> ParseStatuses(string? encoded) =>
        [.. OmniDataGridFilterValues.Split(encoded)
            .Select(value => Enum.TryParse<PipelineCatalogStatus>(value, ignoreCase: true, out var status) ? status : (PipelineCatalogStatus?)null)
            .OfType<PipelineCatalogStatus>()
            .Distinct()];
    private string GridCssClass => $"pipeline-dependency-grid aetheus-clickable-rows{(FillHeight ? " pipeline-grid-fill" : string.Empty)}{(Virtualize ? " pipeline-grid-virtualized pipeline-grid-five-rows" : string.Empty)}";

    /// <summary>Decided per row, not per grid. A row expands only when it launches other pipelines;
    /// a leaf shows no chevron.</summary>
    internal static bool HasChildren(PipelineDependencyDto pipeline) => pipeline.References.Count > 0;

    private bool IsFavorite(int pipelineId) => FavoritePipelineIds.Contains(pipelineId);

    private PipelineFleetItemDto? FleetItem(int pipelineId) => FleetItems.GetValueOrDefault(pipelineId);

    private string FreshnessText(PipelineFleetFreshness freshness) => freshness switch
    {
        PipelineFleetFreshness.Current => L["Current"],
        PipelineFleetFreshness.Outdated => L["Outdated"],
        _ => L["AutonomousPipeline"]
    };

    internal static OmniTone FreshnessStyle(PipelineFleetFreshness freshness) => freshness switch
    {
        PipelineFleetFreshness.Current => OmniTone.Success,
        // A pinned version is a choice (aetheus-candidate pins application-candidate@1 on purpose),
        // not a delay: a newer version in the catalogue is information, not a warning.
        PipelineFleetFreshness.Outdated => OmniTone.Info,
        _ => OmniTone.Neutral
    };

    private string TemplateStatusTitle(PipelineFleetItemDto item) => item.LatestVersion is { } latestVersion
        ? $"{FreshnessText(item.Freshness)} · v{item.PinnedVersion?.ToString() ?? "-"} → v{latestVersion}"
        : FreshnessText(item.Freshness);

    private void UpdatePipelineTemplate(int pipelineId, int latestVersion) =>
        Nav.NavigateTo($"/pipelines/{pipelineId}/template/update/{latestVersion}");

    private void OnRowRender(OmniDataGridRowRenderArgs<PipelineDependencyDto> args) =>
        args.Expandable = HasChildren(args.Item);

    private void OnRowClick(PipelineDependencyDto pipeline) =>
        Nav.NavigateTo(PipelineHref(pipeline.Id));

    private async Task SynchronizeAsync(PipelineDependencyDto pipeline, int projectId)
    {
        var sync = new ExternalPipelineSync(Api.ExternalPipelines, Toast);
        if (await sync.SyncAsync(projectId, pipeline.Id, pipeline.Name))
            await ExternalSynchronized.InvokeAsync();
    }

    private void EditPipeline(int id)
    {
        var href = PipelineHref(id);
        Nav.NavigateTo($"{href}{(href.Contains('?') ? '&' : '?')}tab=edit");
    }
}
