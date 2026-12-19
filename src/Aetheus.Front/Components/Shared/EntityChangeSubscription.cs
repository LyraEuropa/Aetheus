// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Tells a page that an entity of one <see cref="ResourceType"/> was created, updated or deleted, through the
/// scoped <c>entities</c> hub. A library or vault page asks "used by" once when it opens (R-64), so a pipeline
/// created afterwards (the setup wizard does) left it saying "Unused" until a full reload; the projects of a
/// server (O-20) followed no change at all. <paramref name="onChanged"/> runs on every push of that type and
/// again after a reconnect (group membership is per connection and lost then). An unavailable hub leaves the
/// page on what it loaded. Disposed while the connection starts (the page was left): the start joins nothing
/// and no connection is opened after <see cref="DisposeAsync"/>.
/// </summary>
internal sealed class EntityChangeSubscription(HubConnectionFactory hubFactory, ResourceType type, Func<Task> onChanged)
    : IAsyncDisposable
{
    private HubConnection? _hub;
    private bool _disposed;

    public async Task StartAsync()
    {
        if (_disposed) return;
        try
        {
            // The connection is held in a local: DisposeAsync while the start awaits takes and disposes it,
            // and the start then joins nothing through it.
            var hub = hubFactory.Create("entities");
            _hub = hub;
            hub.On<ResourceType, int, string>("EntityChanged", (changed, _, _) =>
                changed == type ? onChanged() : Task.CompletedTask);
            hub.RejoinOnReconnect(async () =>
            {
                if (_disposed) return;
                await hub.InvokeAsync("JoinEntityUpdates", type);
                await onChanged();
            });
            await hub.StartAsync();
            if (_disposed || !ReferenceEquals(_hub, hub))
            {
                // Disposed (or restarted) while starting: this connection is no longer the subscription's.
                await hub.DisposeAsync();
                return;
            }
            await hub.InvokeAsync("JoinEntityUpdates", type);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
            or Microsoft.AspNetCore.SignalR.HubException)
        {
            // Hub unavailable: the page keeps what it loaded.
            hubFactory.RealtimeLogger.LogRealtimeUnavailable(ex, $"{type} change subscription");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_hub is not { } hub) return;
        _hub = null;
        await hub.LeaveEntityUpdatesAndDisposeAsync(type);
    }
}
