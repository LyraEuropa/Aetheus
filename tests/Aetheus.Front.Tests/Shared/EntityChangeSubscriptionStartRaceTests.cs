// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// A library, vault or server page left while its entity-change connection was still starting: DisposeAsync took
/// and disposed the connection, then the start resumed and joined the entity updates group through it. The start
/// now joins nothing once the subscription is disposed, and a subscription disposed before it starts opens nothing.
/// </summary>
public sealed class EntityChangeSubscriptionStartRaceTests : BunitContext
{
    public EntityChangeSubscriptionStartRaceTests()
    {
        BunitTestHelper.RegisterServices(this);
        Services.AddSingleton(sp => new GatedHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>()));
    }

    private GatedHubConnectionFactory Hubs => Services.GetRequiredService<GatedHubConnectionFactory>();

    private EntityChangeSubscription NewSubscription() => new(Hubs, ResourceType.Pipeline, () => Task.CompletedTask);

    [Fact]
    public async Task DisposedWhileStarting_JoinsNothing_AndDisposesTheConnection()
    {
        var subscription = NewSubscription();
        var start = subscription.StartAsync();
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await subscription.DisposeAsync();
        connection.ReleaseStart();
        await start;

        Assert.True(connection.Disposed);
        Assert.DoesNotContain(connection.Invoked, invocation => invocation.Method == "JoinEntityUpdates");
        Assert.Single(Hubs.Created);
    }

    [Fact]
    public async Task StartedAfterDisposal_OpensNoConnection()
    {
        var subscription = NewSubscription();
        await subscription.DisposeAsync();

        var start = subscription.StartAsync();
        var created = Hubs.Created;
        // A connection opened by mistake is released, so a failure ends instead of waiting on its start.
        foreach (var connection in created) connection.ReleaseStart();
        await start;

        Assert.Empty(created);
    }
}
