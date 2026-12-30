// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers;

/// <summary>
/// Probes a server's agent with a bounded timeout, up to <see cref="MaxAttempts"/>
/// times. An indeterminate progress bar acts as the in-flight indicator; on
/// success the result is shown until the user dismisses the dialog with the Close
/// button. On final failure the structured error returned by the backend is shown
/// inline.
/// </summary>
public partial class ContactAgentDialog : IAsyncDisposable
{
    [Inject] private ILogger<ContactAgentDialog> Logger { get; set; } = default!;
    // Once Type=exec is in place on the VPS, the agent sends a steady 30 s
    // heartbeat - attempt 1 succeeds ~always, and 2 is a real margin for a flap.
    private const int MaxAttempts = 2;

    /// <summary>Window each probe attempt waits before falling through to the next.</summary>
    private const int AttemptWindowSeconds = 6;

    [Parameter] public int ServerId { get; set; }
    [Parameter] public string ServerName { get; set; } = string.Empty;

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;

    private enum ContactState { Running, Success, Failed }

    private ContactState _state = ContactState.Running;
    private int _attempt;
    private string _errorMessage = string.Empty;
    private ContactAgentResultDto? _result;
    private CancellationTokenSource? _cts;
    private HubConnection? _hub;
    private bool _disposed;

    // Lazy "Why offline?" diagnostic - only fetched on demand from the Failed
    // state. Kept here (vs. an inline cascading load) because the user often
    // dismisses on the error message alone; no need to spend a roundtrip then.
    private ServerDiagnosticDto? _diagnostic;
    private bool _diagnosticLoading;

    protected override async Task OnInitializedAsync()
    {
        await StartHeartbeatListenerAsync();
        // Closed while the listener started: no probe outlives the dialog.
        if (_disposed) return;
        await StartAsync();
    }

    /// <summary>
    /// S-FEAT-08: subscribe to the server's SignalR group so a heartbeat arriving
    /// mid-probe confirms reachability instantly - a push channel that complements
    /// the bounded polling loop (whichever fires first wins).
    /// </summary>
    private async Task StartHeartbeatListenerAsync()
    {
        // The connection is held in a local: DisposeAsync (the dialog closed while the start awaits) takes
        // and clears the field and disposes the connection itself, so the join goes only through a
        // connection the dialog still owns, never through the cleared field.
        var hub = HubFactory.Create("servers");
        _hub = hub;
        bool Owned() => ReferenceEquals(_hub, hub);
        try
        {
            hub.On<ServerHeartbeatDto>("Heartbeat", _ =>
            {
                if (_state != ContactState.Running) return Task.CompletedTask;
                return InvokeAsync(async () =>
                {
                    await CancelRunningAsync();
                    await EnterSuccessAsync(new ContactAgentResultDto
                    {
                        Reachable = true,
                        LastHeartbeat = Clock.LocalNow(),
                        SecondsSinceLastHeartbeat = 0
                    });
                });
            });
            // Group membership is per-connection and lost on auto-reconnect - re-join (polling backs this up).
            hub.RejoinOnReconnect(() => Owned() ? hub.InvokeAsync("JoinServerGroup", ServerId) : Task.CompletedTask);
            await hub.StartAsync();
            if (!Owned()) return;
            await hub.InvokeAsync("JoinServerGroup", ServerId);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // Push is best-effort - the polling loop still provides the answer.
            Logger.LogRealtimeUnavailable(ex, "ContactAgentDialog.StartHeartbeatListenerAsync");
        }
    }

    private async Task StartAsync()
    {
        await CancelRunningAsync();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _state = ContactState.Running;
        _attempt = 0;
        _errorMessage = string.Empty;
        _result = null;

        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                _attempt = attempt;
                await InvokeAsync(StateHasChanged);

                var result = await ProbeOnceAsync(token).ConfigureAwait(false);
                if (result is { Reachable: true })
                {
                    await EnterSuccessAsync(result);
                    return;
                }

                _result = result;
                _errorMessage = ResolveError(result);

                // Last attempt failed - surface the error and stop.
                if (attempt == MaxAttempts)
                {
                    _state = ContactState.Failed;
                    await InvokeAsync(StateHasChanged);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Dialog closed or a new run started - nothing to surface.
            Logger.LogCancelled("ContactAgentDialog.StartAsync");
        }
    }

    /// <summary>
    /// One attempt: the probe races the countdown. A reachable answer is returned at once, there is
    /// no reason to sit on the countdown after the answer has come in; a not-yet-reachable answer
    /// still drains the countdown to keep the rhythm between attempts.
    /// </summary>
    private async Task<ContactAgentResultDto?> ProbeOnceAsync(CancellationToken token)
    {
        var probe = Api.Servers.ContactAgentAsync(ServerId, token);
        var countdown = RunCountdownAsync(token);
        var first = await Task.WhenAny(probe, countdown).ConfigureAwait(false);
        var result = await probe.ConfigureAwait(false);
        if (first == probe && result is not { Reachable: true })
            await countdown.ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Bounds an attempt to <see cref="AttemptWindowSeconds"/>. The actual probe
    /// runs concurrently; this provides the visible per-attempt timeout window.
    /// </summary>
    private static async Task RunCountdownAsync(CancellationToken token)
    {
        // Cancelled by an early success or dialog close: the window simply ends, nothing to surface.
        await Task.Delay(TimeSpan.FromSeconds(AttemptWindowSeconds), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Transitions to Success - the user dismisses the dialog manually.</summary>
    private async Task EnterSuccessAsync(ContactAgentResultDto result)
    {
        _result = result;
        _state = ContactState.Success;
        await InvokeAsync(StateHasChanged);
    }

    private string ResolveError(ContactAgentResultDto? result)
    {
        if (result is null) return L["ContactAgentRequestFailed"];
        return string.IsNullOrWhiteSpace(result.Error) ? L["ContactAgentUnreachable"] : result.Error;
    }

    private string FormatSeconds(double seconds)
    {
        if (seconds < 60) return string.Format(L["ContactAgentSecondsAgo"], Math.Round(seconds));
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Format(L["ContactAgentHoursAgo"], (int)span.TotalHours, span.Minutes)
            : string.Format(L["ContactAgentMinutesAgo"], span.Minutes, span.Seconds);
    }

    /// <summary>
    /// Loads the diagnostic on demand from the Failed state. Idempotent - a
    /// second click while loading is ignored; a click after a successful load
    /// re-fetches (the operator may want a fresh read after a fix attempt).
    /// </summary>
    private async Task LoadDiagnosticAsync()
    {
        if (_diagnosticLoading) return;
        _diagnosticLoading = true;
        await InvokeAsync(StateHasChanged);
        _diagnostic = await Api.Servers.GetServerDiagnosticAsync(ServerId);
        _diagnosticLoading = false;
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>S-DES-04: semantic colour for the token staleness mini-bar.</summary>
    private static LyraTone TokenBarVariant(double daysRemaining) => daysRemaining switch
    {
        < 7 => LyraTone.Danger,
        < 30 => LyraTone.Warning,
        _ => LyraTone.Success
    };

    /// <summary>S-DES-04: fill width clamped to 0-100 based on a 365-day scale.</summary>
    private static int TokenBarPercent(double daysRemaining)
    {
        if (daysRemaining <= 0) return 0;
        return (int)Math.Clamp(daysRemaining / 365 * 100, 2, 100);
    }

    /// <summary>Aborts the in-flight probe and closes the dialog (unsuccessful).</summary>
    private async Task CancelAndCloseAsync()
    {
        await CancelRunningAsync();
        Dialog.Close(false);
    }

    private async Task CancelRunningAsync()
    {
        // Taken first: the dialog disposes a source only here, right after clearing it, so the one it
        // cancels is never already disposed.
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        await cts.CancelAsync();
        cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await CancelRunningAsync();
        // Taken and cleared before any await, so a start still pending sees it no longer owns it.
        var hub = _hub;
        _hub = null;
        if (hub is not null)
        {
            await hub.LeaveBestEffortAsync("LeaveServerGroup", ServerId);
            try { await hub.DisposeAsync(); } catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "ContactAgentDialog.DisposeAsync"); /* best-effort */ }
        }
    }
}
