// SPDX-License-Identifier: EUPL-1.2

using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

public partial class AppWebAnalyticsView : AppWebAnalyticsSummaryViewBase, IAsyncDisposable
{
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private ILogger<AppWebAnalyticsView> Logger { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    /// <summary>The app whose last live refresh failed: its figures stay on screen, marked as not
    /// refreshed, until a later read succeeds. Null while every refresh has succeeded.</summary>
    private int? _staleAppId;

    /// <summary>True when the figures shown are those of an earlier read because the last live
    /// refresh of this app failed.</summary>
    internal bool IsStale => _staleAppId == AppId;

    /// <summary>The app's project: the scope of the <c>AppTelemetryChanged</c> push that reloads this view.</summary>
    [Parameter] public int ProjectId { get; set; }

    // Refresh audience figures and the last-event date on project telemetry events so the overview
    // follows ingested batches.
    private EntityOperationalFeed? _liveFeed;
    internal EntityOperationalFeed? LiveFeed => _liveFeed;

    protected sealed record SummaryTile(string Label, string Value);
    protected sealed record DailyPoint(string Label, int UniqueVisitors, long PageViews);

    protected IReadOnlyList<SummaryTile> SummaryTiles =>
        _summary is null
            ? []
            :
            [
                new(L["LastEventReceived"], LastEventText),
                new(L["UniqueVisitorsToday"], _summary.UniqueVisitorsToday.ToString("N0")),
                new(L["UniqueVisitorsThisWeek"], _summary.UniqueVisitorsThisWeek.ToString("N0")),
                new(L["UniqueVisitorsThisMonth"], _summary.UniqueVisitorsThisMonth.ToString("N0")),
                new(L["SessionsThisMonth"], _summary.SessionsThisMonth.ToString("N0")),
                new(L["ReturningVisitorsThisMonth"], _summary.ReturningVisitorsThisMonth.ToString("N0")),
                new(L["PageViewsThisMonth"], _summary.PageViewsThisMonth.ToString("N0")),
                new(L["AuthenticatedUniqueThisMonth"], _summary.AuthenticatedUniqueThisMonth.ToString("N0")),
                new(
                    L["BrowserPerformanceSamplesLast30Days"],
                    _summary.BrowserPerformanceSamplesLast30Days.ToString("N0")),
                new(
                    L["AverageBrowserNavigationDuration"],
                    FormatDuration(_summary.AverageBrowserNavigationDurationMs)),
                new(
                    L["P95BrowserNavigationDuration"],
                    FormatDuration(_summary.P95BrowserNavigationDurationMs)),
                new(L["BrowserErrorsLast30Days"], _summary.BrowserErrorsLast30Days.ToString("N0"))
            ];

    /// <summary>R-30: days shown at first; the user drags the chart range handles to choose another range.</summary>
    internal const int DailyWindowDays = 7;

    // Bumped by each push so the visitors list below re-reads its rows with the summary.
    private int _visitorsRefresh;

    // Bound to the OE range navigator under the chart; null until the series is known.
    private int? _rangeStart;
    private int? _rangeEnd;

    /// <summary>Index of the first day shown at first: the last <see cref="DailyWindowDays"/> days.</summary>
    internal static int DefaultRangeStart(int count) => Math.Max(0, count - DailyWindowDays);

    private void EnsureDefaultRange()
    {
        if (_rangeStart is null && _summary is { Daily.Count: > 0 } summary)
            _rangeStart = DefaultRangeStart(summary.Daily.Count);
    }

    protected IReadOnlyList<DailyPoint> DailyPoints =>
        (_summary?.Daily ?? []).Select(point =>
            new DailyPoint(
                DateDisplay.DayMonth(point.DayUtc),
                point.UniqueVisitors,
                point.PageViews)).ToList();
    // No point Label: it would replace the count in the data label written on each column and in its
    // hover text. The days are named by DailyCategoryLabels.
    protected IReadOnlyList<OmniChartPoint> DailyVisitorPoints => OmniChartData.IndexedValues(DailyPoints, point => point.UniqueVisitors);
    protected IReadOnlyList<OmniChartPoint> DailyPageViewPoints => OmniChartData.IndexedValues(DailyPoints, point => point.PageViews);
    protected IReadOnlyList<string> DailyCategoryLabels => DailyPoints.Select(point => point.Label).ToArray();

    /// <summary>Width over height of the daily chart on a wide screen (the former 5 drew a strip).</summary>
    internal const double DailyChartAspectRatio = 2;

    /// <summary>Width over height of the daily chart under 40rem: the drawing's text scales with the
    /// drawing, so a phone needs a tall one (330 px wide gives a 12 px axis text at this ratio, 7 px at 2).</summary>
    internal const double DailyChartPhoneAspectRatio = 1.2;

    // True under 40rem, read once when the view first renders (same breakpoint as the pipeline planner cards).
    private bool _phoneViewport;

    private double ChartAspectRatio => _phoneViewport ? DailyChartPhoneAspectRatio : DailyChartAspectRatio;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        if (await Js.InvokeAsync<bool>("Aetheus.isNarrowViewport"))
        {
            _phoneViewport = true;
            StateHasChanged();
        }
    }

    /// <summary>Tallest the daily chart is drawn, so a wide card does not stretch it.</summary>
    internal const string DailyChartMaxHeight = "24rem";

    /// <summary>The date of the last stored event, local and readable, in its own tile.</summary>
    protected string LastEventText => _summary?.LastIngestAtUtc is { } receivedAt
        ? receivedAt.ToLocalTime().ToString("g")
        : L["Never"];

    protected override async Task OnParametersSetAsync()
    {
        if (ProjectId > 0)
        {
            _liveFeed ??= new EntityOperationalFeed(HubFactory);
            _ = _liveFeed.StartAsync(ResourceType.Project, OperationalRealtimeEvents.AppTelemetryChanged, ProjectId,
                () => InvokeAsync(RefreshFromPushAsync));
        }
        await base.OnParametersSetAsync();
        EnsureDefaultRange();
    }

    /// <summary>A push re-reads the summary in place: no loader. A failed read keeps the figures on
    /// screen, says they are not refreshed, and the next stored batch reads again.</summary>
    private async Task RefreshFromPushAsync()
    {
        var appId = AppId;
        try
        {
            var summary = await Api.Monitoring.GetAppWebAnalyticsAsync(appId);
            if (AppId != appId || summary is null) return;
            _summary = summary;
            _loadFailed = false;
            _staleAppId = null;
            _visitorsRefresh++;
            EnsureDefaultRange();
            StateHasChanged();
        }
        catch (HttpRequestException ex)
        {
            // Expected while the backend is briefly unreachable: the view shows the figures as not
            // refreshed, so this is not a warning.
            Logger.LogInformation(ex, "Web analytics live refresh failed for app {AppId}; the previous figures stay on screen", appId);
            if (AppId != appId) return;
            _staleAppId = appId;
            StateHasChanged();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_liveFeed is not null)
            await _liveFeed.DisposeAsync();
    }

    private string FormatDuration(double? durationMs) =>
        durationMs is null ? L["NotAvailable"] : $"{durationMs.Value:N0} ms";
}
