// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>ORG25-6: a grant the installer gives after the server page was loaded (first beat of a new agent, or a
/// reinstall with the option) reaches the open page with the next heartbeat, as it reaches the back.</summary>
public sealed class ServerDetailLoaderHeartbeatGrantTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly InMemoryHubConnectionFactory _hubs;

    public ServerDetailLoaderHeartbeatGrantTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse("api/monitoring/servers/7/metrics", new List<ServerMetricDto>());
        _handler.SetJsonResponse("api/servers/7", new ServerDetailDto
        {
            Id = 7,
            Name = "web-prod",
            Status = ServerStatus.Online,
            AgentCapabilities = [],
            PatchManagementAvailable = false,
            FirewallManagementAvailable = false,
            TeamspeakSetupAvailable = false
        });
        _hubs = new InMemoryHubConnectionFactory(Services.GetRequiredService<AuthStateProvider>());
    }

    /// <summary>The back stores an absent list as no capability: the open page says the same, or it would offer an action
    /// the server refuses.</summary>
    [Fact]
    public async Task AHeartbeatWithoutAList_AnnouncesNoCapability_AsTheBackStoresIt()
    {
        var loader = new ServerDetailLoader(
            Services.GetRequiredService<ApiClient>(),
            _hubs,
            Services.GetRequiredService<NavigationManager>(),
            NullLogger<ServerDetailLoader>.Instance);
        await loader.EnsureLoadedAsync(7, Xunit.TestContext.Current.CancellationToken);
        var server = _hubs.Server("servers");
        await server.WhenInvokedAsync("JoinServerGroup");
        await server.PushAsync("Heartbeat", new ServerHeartbeatDto { AgentCapabilities = [AgentCapabilities.HostSystemUpdate] });
        Assert.Equal([AgentCapabilities.HostSystemUpdate], loader.Server!.AgentCapabilities);

        await server.PushAsync("Heartbeat", new ServerHeartbeatDto { AgentCapabilities = null });

        Assert.Empty(loader.Server.AgentCapabilities);
    }

    [Fact]
    public async Task AHeartbeat_BringsTheGrantsGivenSinceThePageWasLoaded()
    {
        var loader = new ServerDetailLoader(
            Services.GetRequiredService<ApiClient>(),
            _hubs,
            Services.GetRequiredService<NavigationManager>(),
            NullLogger<ServerDetailLoader>.Instance);
        await loader.EnsureLoadedAsync(7, Xunit.TestContext.Current.CancellationToken);
        var server = _hubs.Server("servers");
        await server.WhenInvokedAsync("JoinServerGroup");

        await server.PushAsync("Heartbeat", new ServerHeartbeatDto
        {
            AgentCapabilities = [AgentCapabilities.HostSystemUpdate, AgentCapabilities.PatchManagement],
            SudoersInventoryAvailable = true,
            SudoersHashes = new Dictionary<string, string>
            {
                ["aetheus-patch"] = new('A', 64),
                ["aetheus-firewall"] = new('B', 64),
                ["aetheus-teamspeak"] = new('C', 64)
            }
        });

        Assert.Contains(AgentCapabilities.HostSystemUpdate, loader.Server!.AgentCapabilities);
        Assert.True(loader.Server.PatchManagementAvailable);
        Assert.True(loader.Server.FirewallManagementAvailable);
        Assert.True(loader.Server.TeamspeakSetupAvailable);
    }
}
