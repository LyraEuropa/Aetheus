// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Docker;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>A heartbeat that stores a newer Docker inventory drops the server's cached inventory, so the
/// containers page shows what the agent just reported instead of the list cached before it.</summary>
public sealed class ServerHeartbeatDockerCacheTests
{
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly IServerHeartbeatRepository _heartbeatRepo = Substitute.For<IServerHeartbeatRepository>();
    private readonly IDockerRepository _dockerRepo = Substitute.For<IDockerRepository>();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly Server _server = new() { Id = 7, Name = "web-7", Hostname = "web-7" };
    private readonly CachedDockerService _docker;

    public ServerHeartbeatDockerCacheTests()
    {
        _repo.FindServerAsync(_server.Id, Arg.Any<CancellationToken>()).Returns(_server);
        _docker = new CachedDockerService(
            new DockerService(_dockerRepo, Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>()),
            _cache);
    }

    private Task BeatAsync(ServerHeartbeatDto heartbeat)
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        var service = new ServerService(_repo, _heartbeatRepo, hub, alertHub, Substitute.For<IAuditService>(),
            Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), _time, Substitute.For<IDbTransactionScope>(),
            dockerInventoryCache: new DockerInventoryCache(_cache));
        return service.ProcessHeartbeatAsync(_server.Id, heartbeat, TestContext.Current.CancellationToken);
    }

    private static ServerHeartbeatDto WithContainer(string id, string name) => new()
    {
        AgentVersion = "1.2.0",
        Docker = new DockerDataDto
        {
            Containers = [new DockerContainerDto { ContainerId = id, Name = name, Image = $"{name}:1", State = "running" }]
        }
    };

    private void StoredContainer(string id, string name) =>
        _dockerRepo.GetContainersAsync(_server.Id, Arg.Any<CancellationToken>()).Returns(
        [
            new DockerContainer { ServerId = _server.Id, ContainerId = id, Name = name, Image = $"{name}:1", State = "running", Status = "Up" }
        ]);

    [Fact]
    public async Task HeartbeatWithANewContainerList_TheNextReadReturnsTheStoredList()
    {
        var ct = TestContext.Current.CancellationToken;
        await BeatAsync(WithContainer("old1", "app-blue"));
        StoredContainer("old1", "app-blue");
        Assert.Equal("app-blue", Assert.Single(await _docker.GetContainersAsync(_server.Id, ct)).Name);

        // A deployment's docker compose replaced the container; the next heartbeat stores the new list.
        _time.Advance(TimeSpan.FromSeconds(5));
        await BeatAsync(WithContainer("new2", "app-green"));
        StoredContainer("new2", "app-green");

        Assert.Equal("app-green", Assert.Single(await _docker.GetContainersAsync(_server.Id, ct)).Name);
    }

    [Fact]
    public async Task HeartbeatWithAnUnchangedDockerInventory_KeepsTheCache()
    {
        var ct = TestContext.Current.CancellationToken;
        await BeatAsync(WithContainer("c1", "app"));
        StoredContainer("c1", "app");
        await _docker.GetContainersAsync(_server.Id, ct);

        _time.Advance(TimeSpan.FromSeconds(5));
        await BeatAsync(WithContainer("c1", "app"));
        await _docker.GetContainersAsync(_server.Id, ct);

        await _dockerRepo.Received(1).GetContainersAsync(_server.Id, Arg.Any<CancellationToken>());
    }
}
