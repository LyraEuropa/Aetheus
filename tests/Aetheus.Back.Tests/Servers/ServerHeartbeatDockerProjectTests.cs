// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Docker;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// The compose project a heartbeat reports is stored with the container and read back by the server page and
/// the containers endpoint. Without it the first read of /servers/{id}/docker listed every container under
/// "no project" until the next heartbeat regrouped the grid under the reader's eyes (prod v1.7.28).
/// </summary>
public sealed class ServerHeartbeatDockerProjectTests : IDisposable
{
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly ServerService _service;
    private int _serverId;

    public ServerHeartbeatDockerProjectTests()
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        _service = new ServerService(new ServerRepository(_db, _time), new ServerHeartbeatRepository(_db), hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), _time, Substitute.For<IDbTransactionScope>());
    }

    public void Dispose() => _db.Dispose();

    private async Task<int> HeartbeatAsync(CancellationToken ct)
    {
        var server = new Server { Name = "docker-5", Hostname = "docker-5", Type = ServerType.Docker };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(ct);
        _serverId = server.Id;
        await _service.ProcessHeartbeatAsync(server.Id, new ServerHeartbeatDto
        {
            AgentVersion = "1.7.28",
            Docker = new DockerDataDto
            {
                Containers =
                [
                    new DockerContainerDto { ContainerId = "aaa111", Name = "demo-web", Image = "web:1", State = "running", Project = "aetheus-demo" },
                    new DockerContainerDto { ContainerId = "bbb222", Name = "prod-web", Image = "web:1", State = "running", Project = "aetheus-prod" },
                    new DockerContainerDto { ContainerId = "ccc333", Name = "loose", Image = "busybox:1", State = "exited" }
                ]
            }
        }, ct);
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    private static Dictionary<string, string> ProjectsByName(IEnumerable<DockerContainerDto> containers) =>
        containers.ToDictionary(c => c.Name, c => c.Project, StringComparer.Ordinal);

    [Fact]
    public async Task ServerDetail_ReadAfterAHeartbeat_CarriesEachContainersProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = await HeartbeatAsync(ct);

        var detail = await _service.GetServerDetailAsync(id, ct);

        Assert.NotNull(detail);
        Assert.Equal(
            new Dictionary<string, string> { ["demo-web"] = "aetheus-demo", ["prod-web"] = "aetheus-prod", ["loose"] = string.Empty },
            ProjectsByName(detail.Docker.Containers));
    }

    [Fact]
    public async Task ContainersEndpoint_ReadAfterAHeartbeat_CarriesEachContainersProject()
    {
        var ct = TestContext.Current.CancellationToken;
        await HeartbeatAsync(ct);
        var docker = new DockerService(new DockerRepository(_db), Substitute.For<IAuditService>(),
            Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>());

        var containers = await docker.GetContainersAsync(_serverId, ct);

        Assert.Equal(
            new Dictionary<string, string> { ["demo-web"] = "aetheus-demo", ["prod-web"] = "aetheus-prod", ["loose"] = string.Empty },
            ProjectsByName(containers));
    }
}
