// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace Aetheus.Front.Components.Logs;

public partial class Logs : IAsyncDisposable
{
    [Inject] private ILogger<Logs> Logger { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;

    private HubConnection? _hubConnection;
    // The start of _hubConnection, shared by every StartWatching call that arrives while it is pending.
    private Task? _hubStart;
    private bool _disposed;
    private readonly List<TaskLogDto> _logs = [];
    internal int? _taskIdFilter;
    private int? _currentWatchId;
    private ElementReference _logContainer;
    private bool _showUnmasked;

    protected override void OnInitialized()
    {
        Breadcrumb.Set(new BreadcrumbItem(L["LiveLogs"]));
    }

    internal async Task StartWatching()
    {
        if (_taskIdFilter is null) return;
        var nextWatchId = _taskIdFilter.Value;

        // A second click while the connection starts waits for that same start: one connection, and no group
        // is joined through a connection that is not started yet.
        if (await ConnectAsync() is not { } hub) return;

        if (_currentWatchId == nextWatchId) return;
        if (_currentWatchId is { } previousWatchId)
        {
            await hub.InvokeAsync("LeaveTaskGroup", previousWatchId);
            // Left while the previous group was left: nothing is joined through the disposed connection.
            if (!Owns(hub)) return;
        }

        ResetWatchState(nextWatchId);
        try
        {
            await hub.InvokeAsync("JoinTaskGroup", nextWatchId);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException ex)
        {
            // Unknown task, or a log the user may not read (A1206-2): nothing is watched, and the page says so.
            Logger.LogRealtimeUnavailable(ex, "Logs.StartWatching");
            if (_currentWatchId == nextWatchId) _currentWatchId = null;
            Toast.Error("Error", "TaskLogUnavailable");
            return;
        }
        var snapshot = await Api.Monitoring.GetTaskLogsAsync(nextWatchId);
        if (_currentWatchId != nextWatchId) return;

        // Join first so no live line can fall into the gap between the snapshot and subscription,
        // then merge the snapshot with any line received while the HTTP request was in flight.
        var merged = snapshot
            .Concat(_logs)
            .GroupBy(log => log.Id)
            .Select(group => group.Last())
            .OrderBy(log => log.Timestamp)
            .TakeLast(5000)
            .ToList();
        _logs.Clear();
        _logs.AddRange(merged);
    }

    /// <summary>The started logs connection, created and started once; null when the page was left
    /// before or while it started (the connection, held in a local, was then disposed by
    /// <see cref="DisposeAsync"/>).</summary>
    private async Task<HubConnection?> ConnectAsync()
    {
        if (_disposed) return null;
        if (_hubConnection is null)
        {
            var created = HubFactory.Create("logs");
            _hubConnection = created;

            created.On<TaskLogDto>("LogReceived", log =>
                InvokeAsync(() =>
                {
                    AppendLog(log);
                    StateHasChanged();
                }));

            // F20: server now emits "LogsReceived" with a batch per TaskId.
            created.On<List<TaskLogDto>>("LogsReceived", logs =>
                InvokeAsync(() =>
                {
                    foreach (var log in logs) AppendLog(log);
                    StateHasChanged();
                }));

            created.RejoinOnReconnect(() => InvokeAsync(async () =>
            {
                if (Owns(created) && _currentWatchId is { } watchId)
                    await created.InvokeAsync("JoinTaskGroup", watchId);
            }));

            _hubStart = StartHubAsync(created);
        }

        var hub = _hubConnection;
        await _hubStart!;
        if (Owns(hub)) return hub;
        // Left while starting: DisposeAsync took the connection; disposing it again is a no-op.
        await hub.DisposeAsync();
        return null;
    }

    // Left while starting: the start DisposeAsync cancelled belongs to no page any more. A failure on the
    // open page still fails the click that asked for the live lines.
    private async Task StartHubAsync(HubConnection hub)
    {
        try { await hub.StartAsync(); }
        catch (Exception ex) when (!Owns(hub) && ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "Logs.StartHubAsync"); }
    }

    private bool Owns(HubConnection hub) => !_disposed && ReferenceEquals(_hubConnection, hub);

    private void ResetWatchState(int nextWatchId)
    {
        _logs.Clear();
        _showUnmasked = false;
        _currentWatchId = nextWatchId;
    }

    private void AppendLog(TaskLogDto log)
    {
        if (_currentWatchId is null || log.TaskId != _currentWatchId.Value) return;
        _logs.Add(log);
        if (_logs.Count > 5000) _logs.RemoveAt(0);
    }

    private async Task ToggleUnmasked()
    {
        if (_currentWatchId is null) return;
        var watchId = _currentWatchId.Value;
        var showUnmasked = !_showUnmasked;

        var logs = showUnmasked
            ? await Api.Monitoring.GetTaskLogsUnmaskedAsync(watchId)
            : await Api.Monitoring.GetTaskLogsAsync(watchId);
        if (_currentWatchId != watchId) return;

        _showUnmasked = showUnmasked;
        _logs.Clear();
        _logs.AddRange(logs);
    }

    private static string HighlightMasked(string message)
    {
        var encoded = WebUtility.HtmlEncode(message);
        return encoded.Replace("***", "<span class=\"masked-value\">***</span>", StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        // Taken and cleared before any await: a start still pending sees the page no longer owns it.
        var hub = _hubConnection;
        _hubConnection = null;
        if (hub is null) return;
        if (_currentWatchId is { } watchId)
            await hub.LeaveBestEffortAsync("LeaveTaskGroup", watchId);
        await hub.DisposeAsync();
    }
}
