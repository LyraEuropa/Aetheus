// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Git;

internal sealed class GitRepositoryRealtimeSubscription(HubConnectionFactory hubFactory)
    : IAsyncDisposable
{
    private HubConnection? _hub;
    private int _repositoryId;
    private IReadOnlyList<Func<Task>> _reloads = [];

    public async Task StartAsync(
        int repositoryId,
        Func<Task> branchesChanged,
        Func<Task> tagsChanged,
        Func<Task> commitsChanged,
        Func<Task> pullRequestsChanged,
        Func<Task> repositoryChanged)
    {
        await DisposeAsync();
        _repositoryId = repositoryId;
        _reloads =
        [
            branchesChanged,
            tagsChanged,
            commitsChanged,
            pullRequestsChanged,
            repositoryChanged
        ];
        var hub = hubFactory.Create("git");
        _hub = hub;
        hub.On<int>("BranchesChanged", id => InvokeForRepositoryAsync(id, branchesChanged));
        hub.On<int>("TagsChanged", id => InvokeForRepositoryAsync(id, tagsChanged));
        hub.On<int>("CommitsChanged", id => InvokeForRepositoryAsync(id, commitsChanged));
        hub.On<int>("PullRequestsChanged", id => InvokeForRepositoryAsync(id, pullRequestsChanged));
        hub.On<int>("RepositoryChanged", id => InvokeForRepositoryAsync(id, repositoryChanged));
        hub.RejoinOnReconnect(RejoinAndReloadAsync);
        try
        {
            await hub.StartAsync();
            await hub.InvokeAsync("JoinRepositoryGroup", repositoryId);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // Hub unavailable, or the page left while it connected: the page keeps what it loaded.
            hubFactory.RealtimeLogger.LogRealtimeUnavailable(ex, "git repository subscription");
            await hub.DisposeAsync();
            if (ReferenceEquals(_hub, hub)) _hub = null;
        }
    }

    private Task InvokeForRepositoryAsync(int repositoryId, Func<Task> callback) =>
        repositoryId == _repositoryId ? callback() : Task.CompletedTask;

    private async Task RejoinAndReloadAsync()
    {
        var hub = _hub;
        if (hub is null) return;
        await hub.InvokeAsync("JoinRepositoryGroup", _repositoryId);
        await Task.WhenAll(_reloads.Select(reload => reload()));
    }

    public async ValueTask DisposeAsync()
    {
        var hub = _hub;
        _hub = null;
        if (hub is null) return;
        // Leaving the group is best effort; the connection is disposed next either way.
        if (hub.State == HubConnectionState.Connected)
            await hub.LeaveBestEffortAsync("LeaveRepositoryGroup", _repositoryId);
        await hub.DisposeAsync();
        _reloads = [];
    }
}
