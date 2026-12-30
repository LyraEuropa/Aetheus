// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Front.Components.Shared;

/// <summary>Share one approvals list and hub connection between home and the top bar so pending
/// decisions remain visible across the session.</summary>
public sealed class PendingApprovalsService : IAsyncDisposable
{
    private readonly ApiClient _api;
    private readonly AuthStateProvider _auth;
    private readonly HubConnectionFactory _hubFactory;
    private readonly ILogger<PendingApprovalsService> _logger;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly TrailingReloadCoalescer _coalescer = new(500);
    private readonly CancellationTokenSource _lifetime = new();
    private const string JoinRefusedMessage = "Access denied";
    private readonly OrganizationChoice? _organizationChoice;
    private HubConnection? _hub;

    public PendingApprovalsService(
        ApiClient api, AuthStateProvider auth, HubConnectionFactory hubFactory, ILogger<PendingApprovalsService> logger,
        OrganizationChoice? organizationChoice = null)
    {
        _api = api;
        _auth = auth;
        _hubFactory = hubFactory;
        _logger = logger;
        // A list loaded for one user must not survive into the next session in the same browser.
        _auth.OnAuthStateChanged += OnAuthStateChanged;
        _hubFactory.BackendReplaced += OnBackendReplaced;
        _organizationChoice = organizationChoice;
        if (_organizationChoice is not null) _organizationChoice.Changed += OnOrganizationChanged;
    }

    public IReadOnlyList<PendingApprovalDto> Items { get; private set; } = [];

    public event Action? OnChanged;

    /// <summary>Loads the list, and on the first call opens the realtime subscription that keeps it
    /// current. Safe to call from every view that shows it.</summary>
    public async Task EnsureStartedAsync()
    {
        if (!_auth.IsAuthenticated) return;
        await ReloadAsync().ConfigureAwait(false);
        if (_lifetime.IsCancellationRequested) return;
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_hub is not null || _lifetime.IsCancellationRequested) return;
            _hub = _hubFactory.Create("pipelines");
            _hub.On<int, string, string>("ApprovalRequired", (_, _, _) => RequestReloadAsync());
            _hub.On<int, string, string>("ApprovalResolved", (_, _, _) => RequestReloadAsync());
            _hub.On<int, PipelineStatus>("PipelineRunCompleted", (_, _) => RequestReloadAsync());
            _hub.On<int>("PipelineRunCancelled", _ => RequestReloadAsync());
            _hub.RejoinOnReconnect(async () =>
            {
                await JoinUpdatesGroupAsync(_hub).ConfigureAwait(false);
                await ReloadAsync();
            });
            await _hub.StartAsync(_lifetime.Token).ConfigureAwait(false);
            await JoinUpdatesGroupAsync(_hub).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // Best-effort like every other realtime surface: the list stays as loaded. HubException
            // included: the hub refuses JoinPipelineUpdatesGroup to a user with no readable pipeline,
            // and this service starts from the top bar, so letting it escape crashed the layout on
            // every page for such a user (QA run 2351, two E2E role tests).
            LogHubFailure(ex, "[PendingApprovals] realtime subscription failed");
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Joins the pipeline updates group. The hub refuses the join ("Access denied.") to a user with no
    /// readable pipeline, a normal state (an organization administrator whose organization owns none yet) and
    /// not a fault: it is noted at debug, not warned on every page of every session. Any other failure still
    /// reaches the callers' warnings.</summary>
    private async Task JoinUpdatesGroupAsync(HubConnection hub)
    {
        try
        {
            await hub.InvokeAsync("JoinPipelineUpdatesGroup").ConfigureAwait(false);
        }
        catch (HubException ex) when (ex.Message.Contains(JoinRefusedMessage, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[PendingApprovals] the hub offers this user no pipeline updates: {Reason}", ex.Message);
        }
    }

    public async Task ReloadAsync()
    {
        try
        {
            Items = _auth.IsAuthenticated ? await _api.Pipelines.GetPendingApprovalsAsync().ConfigureAwait(false) : [];
            OnChanged?.Invoke();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[PendingApprovals] reload failed");
        }
    }

    private Task RequestReloadAsync() => _coalescer.RequestAsync(ReloadAsync, _lifetime.Token);

    // Run 2458: after a blue-green switch the approval is pushed by the new colour while this socket is
    // still on the previous one. Restart it (same connection object, behind the start gate so a second
    // signal or a first start never overlaps it), re-join, and fetch the list once.
    private void OnBackendReplaced() => _ = MoveToCurrentBackendAsync();

    private async Task MoveToCurrentBackendAsync()
    {
        if (!_auth.IsAuthenticated || _lifetime.IsCancellationRequested) return;
        try
        {
            await _startGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_hub is null) return;
            var hub = _hub;
            await hub.RestartOnCurrentBackendAsync(async () =>
            {
                await JoinUpdatesGroupAsync(hub).ConfigureAwait(false);
                await ReloadAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            LogHubFailure(ex, "[PendingApprovals] moving to the new backend failed");
        }
        finally
        {
            _startGate.Release();
        }
    }

    // A start cancelled by DisposeAsync is ordinary teardown (Debug); any other failure stays a warning.
    private void LogHubFailure(Exception exception, string failure)
    {
        if (_lifetime.IsCancellationRequested) _logger.LogRealtimeUnavailable(exception, failure);
        else _logger.LogWarning(exception, "{Failure}", failure);
    }

    private void OnAuthStateChanged()
    {
        if (_auth.IsAuthenticated) return;
        Items = [];
        OnChanged?.Invoke();
    }

    // ORG25-1: the list and the connection were those of the previous organization. Both are dropped; the shell mounts its
    // views again after a switch, and the first one starts them for the organization now chosen.
    private void OnOrganizationChanged()
    {
        Items = [];
        OnChanged?.Invoke();
        _ = DropConnectionAsync();
    }

    private async Task DropConnectionAsync()
    {
        try
        {
            await _startGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            var hub = _hub;
            _hub = null;
            if (hub is not null) await hub.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_organizationChoice is not null) _organizationChoice.Changed -= OnOrganizationChanged;
        _auth.OnAuthStateChanged -= OnAuthStateChanged;
        _hubFactory.BackendReplaced -= OnBackendReplaced;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        // Disposing the connection ends a start or restart under way; the gate is then taken, so its holder has
        // released it before it is disposed.
        if (_hub is not null)
            await _hub.DisposeAsync().ConfigureAwait(false);
        await _startGate.WaitAsync().ConfigureAwait(false);
        _startGate.Dispose();
        _lifetime.Dispose();
    }
}
