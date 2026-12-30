// SPDX-License-Identifier: EUPL-1.2

using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Layout;

public partial class TaskTrackerWidget : IDisposable
{
    [Inject] private TaskTrackerService Tracker { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    private void GoTo(string href)
    {
        _popoverOpen = false;
        Nav.NavigateTo(href);
    }

    private bool _popoverOpen;
    private int _count;

    protected override void OnInitialized()
    {
        Tracker.OnChanged += OnTrackerChanged;
        _count = Tracker.Count;
    }

    private void OnTrackerChanged()
    {
        _count = Tracker.Count;
        _ = InvokeAsync(StateHasChanged);
    }


    // A Pending/Assigned task whose server agent is offline cannot progress on its own - surface that
    // instead of an opaque "Pending". Mirrors Tasks.IsStalledOnOfflineAgent.
    private static bool IsStalledOnOfflineAgent(ServerTaskDto task) =>
        task.ServerStatus == ServerStatus.Offline
        && task.Status is TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned;

    private static LyraIconName StatusIcon(TaskExecutionStatus status) => status switch
    {
        TaskExecutionStatus.Running => LyraIconName.Play,
        TaskExecutionStatus.Assigned => LyraIconName.Timer,
        TaskExecutionStatus.Pending => LyraIconName.Hourglass,
        _ => LyraIconName.CheckCircle
    };

    private static string StatusIconClass(TaskExecutionStatus status) => status switch
    {
        TaskExecutionStatus.Running => "task-tracker-icon-running",
        TaskExecutionStatus.Assigned => "task-tracker-icon-assigned",
        _ => "task-tracker-icon-pending"
    };

    public void Dispose()
    {
        Tracker.OnChanged -= OnTrackerChanged;
    }
}
