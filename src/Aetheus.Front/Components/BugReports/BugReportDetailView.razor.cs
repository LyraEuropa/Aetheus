// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using System.Text.Json;

namespace Aetheus.Front.Components.BugReports;

public partial class BugReportDetailView
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private ILogger<BugReportDetailView> Logger { get; set; } = default!;

    [Parameter, EditorRequired] public int ProjectId { get; set; }
    [Parameter, EditorRequired] public int ReportId { get; set; }

    private BugReportDetailDto? _report;
    private string? _screenshotUrl;
    private string _jsState = "{}";
    private string _dotnetState = "{}";
    private bool _loading = true;
    private bool _changing;
    private (int Project, int Report)? _loaded;

    private LyraTone StatusTone => _report?.Status == BugReportStatus.Open ? LyraTone.Warning : LyraTone.Success;

    private string StatusText => _report?.Status == BugReportStatus.Open ? L["BugReportStatusOpen"] : L["BugReportStatusClosed"];

    private string ToggleText => _report?.Status == BugReportStatus.Open ? L["BugReportClose"] : L["BugReportReopen"];

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded == (ProjectId, ReportId)) return;
        _loaded = (ProjectId, ReportId);
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var (projectId, reportId) = (ProjectId, ReportId);
        _loading = true;
        try
        {
            var report = await Api.BugReports.GetAsync(projectId, reportId);
            if ((ProjectId, ReportId) != (projectId, reportId)) return;
            _report = report;
            if (report is null) return;
            _jsState = Pretty(report.JsStateJson);
            _dotnetState = Pretty(report.DotnetStateJson);
            _screenshotUrl = null;
            if (report.HasScreenshot)
            {
                // The image needs the session's token, so it is fetched with it and shown from its bytes.
                var png = await Api.BugReports.GetScreenshotAsync(projectId, reportId);
                if (png is not null)
                    _screenshotUrl = "data:image/png;base64," + Convert.ToBase64String(png);
            }
        }
        catch (HttpRequestException ex)
        {
            Logger.LogReadKept(ex, "BugReportDetailView.LoadAsync");
            _report = null;
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task ToggleStatusAsync()
    {
        if (_report is null) return;
        _changing = true;
        try
        {
            var next = _report.Status == BugReportStatus.Open ? BugReportStatus.Closed : BugReportStatus.Open;
            var updated = await Api.BugReports.SetStatusAsync(ProjectId, ReportId, next);
            if (updated is null)
            {
                Toast.Error("BugReportStatusChangeFailed", "BugReportStatusChangeFailed");
                return;
            }
            _report = updated;
            Toast.Success("BugReportStatusChanged", "BugReportStatusChanged");
        }
        finally
        {
            _changing = false;
        }
    }


    /// <summary>The stored JSON text, indented so it reads; text that is not JSON (it always is) is shown as it is.</summary>
    private static string Pretty(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, Indented);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0);
}
