// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Aetheus.Front.Components.Monitoring;

/// <summary> The purged tables with their size and a confirmed « Libérer la place » per table. The requests are
/// queued by the server: this view shows each one waiting (and for what), running, then its result, and reads the
/// status again every few seconds while one of them is not over. </summary>
public partial class ReclaimSpaceView : IAsyncDisposable
{
    internal static readonly TimeSpan ActivePollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Polls between two reads when nothing is queued (someone else may queue, pipelines start and end).</summary>
    private const int IdlePolls = 10;

    private static readonly (string Title, string Text)[] Explanation =
    [
        ("ReclaimSpaceWhatTitle", "ReclaimSpaceWhat"),
        ("ReclaimSpaceWhenTitle", "ReclaimSpaceWhen"),
        ("ReclaimSpaceDurationTitle", "ReclaimSpaceDuration"),
        ("ReclaimSpaceUsableTitle", "ReclaimSpaceUsable"),
        ("ReclaimSpaceQueueTitle", "ReclaimSpaceQueueHelp")
    ];

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ILogger<ReclaimSpaceView> Logger { get; set; } = default!;

    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>The requests this view saw waiting or running: their end is announced here.</summary>
    private readonly HashSet<Guid> _followed = [];
    private readonly List<ReclaimSpaceTaskDto> _finished = [];
    private ReclaimSpaceStatusDto? _status;
    private bool _loading = true;
    private bool _requesting;
    private bool _removing;
    private bool _disposed;

    private IEnumerable<ReclaimSpaceTaskDto> ActiveTasks => _status?.Tasks.Where(task => task.IsActive) ?? [];

    private List<ReclaimSpaceTaskDto> History => _status?.Tasks.Where(task => !task.IsActive).ToList() ?? [];

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        _loading = false;
        _ = PollAsync(_lifetime.Token);
    }

    /// <summary>Reads the status; a failed read keeps what is on screen.</summary>
    internal async Task LoadAsync()
    {
        try
        {
            var status = await Api.Monitoring.GetReclaimSpaceStatusAsync();
            if (status is null) return;
            _status = status;
            Announce(status);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            Logger.LogInformation(ex, "Reading the space reclaim status failed");
        }
    }

    /// <summary>Says the end of each followed request, once: a message on the tab and a toast.</summary>
    private void Announce(ReclaimSpaceStatusDto status)
    {
        foreach (var task in status.Tasks)
        {
            if (task.IsActive)
            {
                _followed.Add(task.Id);
                continue;
            }
            if (!_followed.Remove(task.Id)) continue;
            _finished.RemoveAll(previous => previous.Table == task.Table);
            _finished.Insert(0, task);
            if (task.State == ReclaimSpaceState.Succeeded)
                Toast.Success("ReclaimSpaceGoTo", "ReclaimSpaceNotice", FinishedText(task));
            else
                Toast.Error("ReclaimSpaceGoTo", "ReclaimSpaceNotice", FinishedText(task));
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(ActivePollInterval);
        var idle = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!ActiveTasks.Any() && ++idle < IdlePolls) continue;
                idle = 0;
                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    await LoadAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // The tab was left.
            Logger.LogCancelled("ReclaimSpaceView.PollAsync");
        }
    }

    private bool CanRequest(string table) => !_requesting && !ActiveTasks.Any(task => task.Table == table);

    private string ActionTitle(string table) =>
        ActiveTasks.Any(task => task.Table == table) ? L["ReclaimSpaceAlreadyInQueue"] : L["ReclaimSpaceAction"];

    private async Task ReclaimAsync(string table)
    {
        if (_requesting) return;
        _requesting = true;
        try
        {
            var confirmed = await Dialog.Confirm(
                Format("ReclaimSpaceConfirm", TableName(table)),
                L["ReclaimSpaceGoTo"],
                new LyraConfirmOptions { OkButtonText = L["ReclaimSpaceAction"], ConfirmIcon = LyraIconName.Broom });
            if (confirmed != true) return;
            var startsNow = !ActiveTasks.Any() && _status is { ActivePipelineRuns: 0 };
            var outcome = await Api.Monitoring.RequestReclaimSpaceAsync(table);
            if (outcome.Value is not { } answer)
            {
                Toast.Error("ReclaimSpaceGoTo", "ReclaimSpaceRefused");
            }
            else
            {
                // Followed from now: a small table may be done before the next read.
                _followed.Add(answer.Task.Id);
                Toast.Success("ReclaimSpaceGoTo",
                    answer.AlreadyRequested ? "ReclaimSpaceAlreadyQueued" : startsNow ? "ReclaimSpaceStarted" : "ReclaimSpaceQueued",
                    TableName(table));
            }
            await LoadAsync();
        }
        finally
        {
            _requesting = false;
        }
    }

    /// <summary>Takes a waiting request out of the queue; the server refuses once it has started.</summary>
    private async Task RemoveAsync(ReclaimSpaceTaskDto task)
    {
        if (_removing) return;
        _removing = true;
        try
        {
            var outcome = await Api.Monitoring.RemoveReclaimSpaceAsync(task.Id);
            if (outcome.Value is null)
                Toast.Error("ReclaimSpaceGoTo", "ReclaimSpaceRemoveRefused", TableName(task.Table));
            else
                Toast.Success("ReclaimSpaceGoTo", "ReclaimSpaceRemoved", TableName(task.Table));
            await LoadAsync();
        }
        finally
        {
            _removing = false;
        }
    }

    /// <summary>"Running since 14:02" or "Waiting: after the application logs", for one request not over.</summary>
    private string ActiveText(ReclaimSpaceTaskDto task)
    {
        var name = TableName(task.Table);
        if (task.State == ReclaimSpaceState.Running)
            return task.StartedAt is { } startedAt
                ? Format("ReclaimSpaceRunningSince", name, startedAt.ToString("t", CultureInfo.CurrentCulture))
                : Format("ReclaimSpaceAboutToStart", name);
        var previous = ActiveTasks.TakeWhile(other => other.Id != task.Id).LastOrDefault();
        if (previous is not null) return Format("ReclaimSpaceWaitsForTask", name, TableName(previous.Table));
        return _status is { ActivePipelineRuns: > 0 }
            ? Format("ReclaimSpaceWaitsForPipelines", name, _status.ActivePipelineRuns)
            : Format("ReclaimSpaceAboutToStart", name);
    }

    private string FinishedText(ReclaimSpaceTaskDto task)
    {
        var name = TableName(task.Table);
        if (task.State == ReclaimSpaceState.Failed) return Format("ReclaimSpaceFailedDetail", name, FailureText(task));
        return Freed(task) is { } freed
            ? Format("ReclaimSpaceDoneDetail", name, Megabytes(freed), Megabytes(task.BytesBefore), Megabytes(task.BytesAfter))
            : Format("ReclaimSpaceDoneNoSize", name);
    }

    private string FailureText(ReclaimSpaceTaskDto task) => task.Failure switch
    {
        ReclaimSpaceFailure.DiskFull => L["ReclaimSpaceFailureDiskFull"],
        ReclaimSpaceFailure.TimedOut => L["ReclaimSpaceFailureTimedOut"],
        ReclaimSpaceFailure.Interrupted => L["ReclaimSpaceFailureInterrupted"],
        ReclaimSpaceFailure.UnknownTable => L["ReclaimSpaceFailureUnknownTable"],
        _ => Format("ReclaimSpaceFailureDatabase", task.Error ?? string.Empty)
    };

    /// <summary>A queued table this version does not know keeps its own name.</summary>
    private string TableName(string table) => L[$"ReclaimTable_{table}"] is { ResourceNotFound: false } name ? name.Value : table;

    private string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, L[key], args);

    private static long? Freed(ReclaimSpaceTaskDto task) =>
        task is { State: ReclaimSpaceState.Succeeded, BytesBefore: { } before, BytesAfter: { } after }
            ? Math.Max(0, before - after)
            : null;

    internal static string Megabytes(long? bytes) => bytes is { } value ? DisplayFormatting.Size(value) : "-";

    private string ResultText(ReclaimSpaceTaskDto result) =>
        result.State == ReclaimSpaceState.Succeeded ? L["ReclaimSpaceDone"] : L["ReclaimSpaceFailedShort"];

    private static LyraTone ResultTone(ReclaimSpaceTaskDto result) =>
        result.State == ReclaimSpaceState.Succeeded ? LyraTone.Success : LyraTone.Danger;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _lifetime.CancelAsync();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
