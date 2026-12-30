// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Layout;
using Aetheus.Front.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Components.Tasks;

public partial class TaskDetail : IAsyncDisposable
{
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private TaskTrackerService LiveTasks { get; set; } = default!;
    [Inject] private ILogger<TaskDetail> Logger { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;

    /// <summary>The address: a number or a UUID. One route takes both, Blazor's router calls two routes that differ
    /// only by their constraint ambiguous and refuses to start.</summary>
    [Parameter] public string? TaskKey { get; set; }

    [Parameter] public int TaskId { get; set; }

    /// <summary>ADR-060: the canonical address. <see cref="TaskId"/> is then 0 until the task is read.</summary>
    [Parameter] public Guid? TaskUid { get; set; }

    private ServerTaskDto? _task;
    private List<TaskLogDto> _logs = [];
    // A1206-2: the log of a task that prints secrets takes more than reading the task; the page then shows the rest.
    private bool _logRestricted;
    private bool _loading;
    private object? _loadedKey;

    // Subscribe to the task log group while the agent runs and obtain status from the shared live
    // task list.
    private HubConnection? _logHub;
    private bool _disposed;
    private int? _liveTaskId;
    private bool _followingLiveTasks;

    /// <summary>The task's internal key, whichever address opened the page: logs and hubs work on it.</summary>
    private int CurrentTaskId => _task?.Id ?? TaskId;

    private string TaskLabel => _task is not null || TaskId > 0
        ? $"{L["Task"]} #{_task?.DisplayNumber ?? TaskId}"
        : L["Task"].Value;

    /// <summary>True until the agent has reported the task's end: more lines may come.</summary>
    internal bool InFlight => _task?.Status
        is TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned or TaskExecutionStatus.Running;

    private bool CanCancel => _task is not null
        && _task.Status is TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned or TaskExecutionStatus.Running
        && Permissions.CanWrite(ResourceType.Server, _task.ServerId);

    protected override void OnInitialized()
    {
        Permissions.OnPermissionsChanged += OnPermissionsChanged;
    }

    /// <summary>A key that is neither reads as task 0, which the server does not know: the page says not found.</summary>
    private void ReadTaskKey()
    {
        if (TaskKey is null) return;
        TaskUid = Guid.TryParse(TaskKey, out var uid) ? uid : null;
        TaskId = int.TryParse(TaskKey, out var id) ? id : 0;
    }

    protected override async Task OnParametersSetAsync()
    {
        ReadTaskKey();
        object key = TaskUid is { } uid ? uid : TaskId;
        if (Equals(_loadedKey, key))
        {
            SetBreadcrumb();
            return;
        }

        _loadedKey = key;
        _loading = true;
        _task = null;
        _logs = [];
        SetBreadcrumb();
        try
        {
            _task = TaskUid is { } taskUid
                ? await Api.Pipelines.GetTaskAsync(taskUid)
                : await Api.Pipelines.GetTaskAsync(TaskId);
            if (_task is not null)
                (_logs, _logRestricted) = await ReadLogAsync(_task.Id);
        }
        catch (HttpRequestException)
        {
            _task = null;
            _logs = [];
        }
        finally
        {
            _loading = false;
        }

        SetBreadcrumb();
        await FollowAsync();
    }

    private async Task<(List<TaskLogDto> Logs, bool Restricted)> ReadLogAsync(int taskId)
    {
        try { return (await Api.Monitoring.GetTaskLogsAsync(taskId), false); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden) { return ([], true); }
    }

    private void SetBreadcrumb() => Breadcrumb.Set(new BreadcrumbItem(L["Tasks"], "/tasks"), new BreadcrumbItem(TaskLabel));

    /// <summary>Joins the log stream of a task that is not finished; leaves the one of the task left.</summary>
    private async Task FollowAsync()
    {
        // Left while the task loaded: nothing to follow, no connection opened after DisposeAsync.
        if (_disposed) return;
        if (!_followingLiveTasks)
        {
            LiveTasks.OnChanged += OnLiveTasksChanged;
            LiveTasks.OnTaskCompleted += OnLiveTaskCompleted;
            _followingLiveTasks = true;
        }

        if (_liveTaskId is { } previous && previous != CurrentTaskId)
            await LeaveAsync(previous);
        if (_disposed || _logRestricted || !InFlight || _liveTaskId == CurrentTaskId) return;

        // The connection is held in a local: DisposeAsync (the page left while the start awaits) disposes
        // it, and a start that resumes then joins nothing through it.
        var hub = _logHub;
        if (hub is null)
        {
            hub = HubFactory.Create("logs");
            _logHub = hub;
            hub.On<TaskLogDto>("LogReceived", log => OnLogsReceived([log]));
            hub.On<List<TaskLogDto>>("LogsReceived", OnLogsReceived);
            // Group membership is per connection: a reconnect has to join the task's group again.
            hub.RejoinOnReconnect(async () =>
            {
                if (!_disposed && _liveTaskId is { } taskId)
                    await hub.InvokeAsync("JoinTaskGroup", taskId);
            });
            try
            {
                await hub.StartAsync();
            }
            catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
            {
                // The page still shows what it read; without the stream the lines come on the next visit.
                LogHubFailure(ex, "[TaskDetail] Log hub connection failed", "TaskDetail.FollowAsync");
                if (ReferenceEquals(_logHub, hub)) _logHub = null;
                await hub.DisposeAsync();
                return;
            }
            if (_disposed) return;
        }

        _liveTaskId = CurrentTaskId;
        try
        {
            await hub.InvokeAsync("JoinTaskGroup", CurrentTaskId);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            LogHubFailure(ex, "[TaskDetail] JoinTaskGroup failed", "TaskDetail.FollowAsync");
        }
    }

    private async Task LeaveAsync(int taskId)
    {
        _liveTaskId = null;
        if (_logHub is not { } hub) return;
        try
        {
            await hub.InvokeAsync("LeaveTaskGroup", taskId);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            LogHubFailure(ex, "[TaskDetail] LeaveTaskGroup failed", "TaskDetail.LeaveAsync");
        }
    }

    // A failure on the open page is a warning; one caused by leaving the page is ordinary teardown (Debug).
    private void LogHubFailure(Exception exception, string warning, string operation)
    {
        if (_disposed) Logger.LogRealtimeUnavailable(exception, operation);
        else Logger.LogWarning(exception, "{Failure}", warning);
    }

    /// <summary>Lines pushed for this task are added once, in the order of their ids.</summary>
    internal void OnLogsReceived(IReadOnlyList<TaskLogDto> logs)
    {
        var known = _logs.Select(log => log.Id).ToHashSet();
        var added = logs.Where(log => log.TaskId == CurrentTaskId && known.Add(log.Id)).ToList();
        if (added.Count == 0) return;
        _logs = [.. _logs, .. added];
        _ = InvokeAsync(StateHasChanged);
    }

    /// <summary>The agent started the task: the live list turns it to Running.</summary>
    private void OnLiveTasksChanged()
    {
        var live = LiveTasks.Tasks.FirstOrDefault(task => task.Id == CurrentTaskId);
        if (live is null || _task is null || live.Status == _task.Status) return;
        _task = _task with { Status = live.Status, StartedAt = live.StartedAt ?? _task.StartedAt };
        _ = InvokeAsync(StateHasChanged);
    }

    private void OnLiveTaskCompleted(TaskCompletedNotification notification)
    {
        if (notification.TaskId == CurrentTaskId)
            _ = InvokeAsync(ReloadFinishedAsync);
    }

    /// <summary>The task ended: its final state and its complete log replace what was streamed.</summary>
    internal async Task ReloadFinishedAsync()
    {
        var taskId = CurrentTaskId;
        try
        {
            var task = await Api.Pipelines.GetTaskAsync(taskId);
            if (task is null || CurrentTaskId != taskId) return;
            var (logs, restricted) = await ReadLogAsync(taskId);
            if (CurrentTaskId != taskId) return;
            (_task, _logs, _logRestricted) = (task, logs, restricted);
        }
        catch (HttpRequestException)
        {
            // The streamed lines stay on screen; the header keeps the last status it knew.
            return;
        }

        if (!InFlight) await LeaveAsync(taskId);
        StateHasChanged();
    }

    private async Task CancelTaskAsync()
    {
        if (!CanCancel || _task is null) return;

        var confirmed = await Dialog.Confirm(
            string.Format(L["CancelTaskConfirm"], _task.Id, _task.Name),
            L["CancelTask"],
            new LyraConfirmOptions { Destructive = true, ConfirmIcon = LyraIconName.Stop, OkButtonText = L["Stop"], CancelButtonText = L["GoBack"] });
        if (confirmed != true) return;

        var task = _task;
        await Veil.RunAsync(async () =>
        {
            var status = await Api.Pipelines.CancelTaskAsync(task.Id);
            if (!status.Success)
            {
                Toast.Error("Error", "CancelTaskFailed");
                return;
            }

            Toast.Success("TaskCancelled", "TaskCancelledDetail", task.Id);
            _task = await Api.Pipelines.GetTaskAsync(task.Id);
        });
    }

    private void OnPermissionsChanged() => InvokeAsync(StateHasChanged);

    private static string FormatDate(DateTime? value) => value?.ToString("g") ?? "-";

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Permissions.OnPermissionsChanged -= OnPermissionsChanged;
        if (_followingLiveTasks)
        {
            LiveTasks.OnChanged -= OnLiveTasksChanged;
            LiveTasks.OnTaskCompleted -= OnLiveTaskCompleted;
        }
        if (_logHub is not null)
            await _logHub.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
