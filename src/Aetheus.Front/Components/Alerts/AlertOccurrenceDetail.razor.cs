// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;

namespace Aetheus.Front.Components.Alerts;

/// <summary>The page of one alert that fired (recette R-52): the address the notification mail's button
/// opens, and the one a stored alert is reached by.</summary>
public partial class AlertOccurrenceDetail : IAsyncDisposable
{
    [Inject] private ILogger<AlertOccurrenceDetail> Logger { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;

    [Parameter] public long AlertId { get; set; }

    private AlertOccurrenceDto? _alert;
    private long? _loadedAlertId;
    private bool _loading = true;
    // Driven by the server's answer, not by a front-side role check: the API decides who may read the alert.
    private bool _forbidden;
    private HubConnection? _alertsHub;

    private string Title => _alert is null ? string.Empty : _alert.Operator is not null ? _alert.RuleName : MetricText;

    private OmniTone SeverityTone => _alert?.Severity switch
    {
        AlertSeverity.Critical => OmniTone.Danger,
        AlertSeverity.Warning => OmniTone.Warning,
        _ => OmniTone.Accent
    };

    /// <summary>A rule alert words its metric from the enum; a host check (OOM kill, sudoers drift...) from its own key.</summary>
    private string MetricText
    {
        get
        {
            var metric = _alert?.Metric ?? string.Empty;
            if (Enum.TryParse<MetricType>(metric, out var type) && Enum.IsDefined(type)) return L.Localize(type);
            var text = L["AlertMetric_" + metric];
            return text.ResourceNotFound ? metric : text.Value;
        }
    }

    /// <summary>The instant on the reader's own clock, like the other pages.</summary>
    private string TriggeredAtText =>
        _alert?.TriggeredAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;

    // A metric this front does not know (a newer back) still shows its number rather than an empty tile.
    private string MeasuredValue => _alert is { ObservedValue: { } value }
        ? FormatValue(Math.Round(value, 1))
        : string.Empty;

    private string ThresholdText => _alert is { Threshold: { } threshold }
        ? $"{OperatorSymbol(_alert.Operator)} {FormatValue(threshold)}".TrimStart()
        : string.Empty;

    private string FormatValue(double value) => MetricKind is { } kind
        ? AlertThresholdUnit.Format(kind, value)
        : value.ToString("0.#", CultureInfo.CurrentCulture);

    private MetricType? MetricKind => _alert is not null && Enum.TryParse<MetricType>(_alert.Metric, out var type) && Enum.IsDefined(type)
        ? type
        : null;

    private static string OperatorSymbol(ComparisonOperator? comparison) =>
        comparison is { } known ? AlertThresholdUnit.Symbol(known) : string.Empty;

    private OmniTone RuleStateTone => _alert?.RuleIsEnabled switch
    {
        true => OmniTone.Success,
        false => OmniTone.Neutral,
        _ => OmniTone.Warning
    };

    private string RuleStateText => _alert?.RuleIsEnabled switch
    {
        true => L["Active"],
        false => L["Disabled"],
        _ => L["AlertRuleDeleted"]
    };

    protected override async Task OnParametersSetAsync()
    {
        Breadcrumb.Set(
            new BreadcrumbItem(L["Alerts"], "/alerts"),
            new BreadcrumbItem($"{L["Alert"]} #{AlertId}"));
        if (_loadedAlertId == AlertId) return;

        _loadedAlertId = AlertId;
        var alertId = AlertId;
        _loading = true;
        _alert = null;
        _forbidden = false;
        try
        {
            var outcome = await Api.Monitoring.GetAlertOccurrenceAsync(alertId);
            if (alertId != AlertId) return;
            _alert = outcome.Value;
            _forbidden = outcome.StatusCode == HttpStatusCode.Forbidden;
        }
        catch (HttpRequestException)
        {
            _alert = null;
        }
        finally
        {
            if (alertId == AlertId) _loading = false;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        // O-20: the rule state tile (active, disabled, deleted) follows the rule while the page is open. The back
        // pushes AlertRuleChanged to the alerts group (admins) on every rule creation, change and deletion. A reader
        // the hub refuses keeps the page as it loaded.
        try
        {
            var hub = HubFactory.Create("alerts");
            _alertsHub = hub;
            hub.On<int>("AlertRuleChanged", ruleId => InvokeAsync(() => OnAlertRuleChangedAsync(ruleId)));
            hub.RejoinOnReconnect(() => InvokeAsync(async () =>
            {
                await hub.InvokeAsync("JoinAlertGroup");
                await ReadAgainAsync();
            }));
            await hub.StartAsync();
            await hub.InvokeAsync("JoinAlertGroup");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
            or Microsoft.AspNetCore.SignalR.HubException)
        {
            // Hub unavailable or refused: the page keeps what it loaded.
            Logger.LogRealtimeUnavailable(ex, "AlertOccurrenceDetail.OnAfterRenderAsync");
        }
    }

    /// <summary>A rule changed: only the rule of this alert reads the alert again.</summary>
    internal Task OnAlertRuleChangedAsync(int ruleId) =>
        _alert is { AlertRuleId: { } own } && own == ruleId ? ReadAgainAsync() : Task.CompletedTask;

    private async Task ReadAgainAsync()
    {
        var alertId = AlertId;
        try
        {
            var outcome = await Api.Monitoring.GetAlertOccurrenceAsync(alertId);
            if (alertId != AlertId || outcome.Value is not { } fresh) return;
            _alert = fresh;
            StateHasChanged();
        }
        catch (HttpRequestException ex)
        {
            // Keep the alert shown; the next push or visit reads it again.
            Logger.LogReadKept(ex, "AlertOccurrenceDetail.ReadAgainAsync");
        }
    }

    public async ValueTask DisposeAsync()
    {
        var hub = _alertsHub;
        _alertsHub = null;
        if (hub is not null)
        {
            try { await hub.InvokeAsync("LeaveAlertGroup"); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                or Microsoft.AspNetCore.SignalR.HubException)
            {
                // Leaving the group is best effort: the connection is disposed just below anyway.
                Logger.LogRealtimeUnavailable(ex, "AlertOccurrenceDetail.DisposeAsync");
            }
            await hub.DisposeAsync();
        }
        GC.SuppressFinalize(this);
    }
}
