// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

public class ServerServicePolicyTests
{
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly IServerHeartbeatRepository _heartbeatRepoMock = Substitute.For<IServerHeartbeatRepository>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly ServerService _sut;
    private readonly IHubClients _clients;
    private readonly IClientProxy _proxy;

    public ServerServicePolicyTests()
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        var clients = _clients = Substitute.For<IHubClients>();
        var proxy = _proxy = Substitute.For<IClientProxy>();
        clients.All.Returns(proxy);
        clients.Group(Arg.Any<string>()).Returns(proxy);
        clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(proxy);
        hub.Clients.Returns(clients);
        alertHub.Clients.Returns(clients);

        _sut = new ServerService(_repo, _heartbeatRepoMock, hub, alertHub, _audit,
            Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), TimeProvider.System,
            Substitute.For<IDbTransactionScope>());
    }

    private static Server NewServer(bool runner = false, bool isolation = false) =>
        new()
        {
            Id = 1,
            Name = "web-01",
            Hostname = "web-01.local",
            Status = ServerStatus.Online,
            PipelineRunnerEnabled = runner,
            RequireContainerIsolation = isolation
        };

    [Fact]
    public async Task SetPipelineRunnerEnabled_ServerNotFound_ReturnsNull()
    {
        _repo.FindServerAsync(9, Arg.Any<CancellationToken>()).Returns((Server?)null);

        Assert.Null(await _sut.SetPipelineRunnerEnabledAsync(9, true, "admin", ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetPipelineRunnerEnabled_Unchanged_ReturnsDtoWithoutAudit()
    {
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(NewServer(runner: true));

        var result = await _sut.SetPipelineRunnerEnabledAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPipelineRunnerEnabled_Changed_SavesAndAudits()
    {
        var server = NewServer(runner: false);
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.SetPipelineRunnerEnabledAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(server.PipelineRunnerEnabled);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("PipelineRunnerEnabled", "Server", 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPipelineRunnerEnabled_AdminEnable_ClearsTheAutomaticMarker()
    {
        var server = NewServer(runner: false);
        server.PipelineRunnerAutoDisabled = true;
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        await _sut.SetPipelineRunnerEnabledAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.True(server.PipelineRunnerEnabled);
        Assert.False(server.PipelineRunnerAutoDisabled);
    }

    [Fact]
    public async Task SetPipelineRunnerEnabled_AdminDisableOverAutomatic_TakesOwnershipWithoutAudit()
    {
        // The gate is already off because a heartbeat said so; the admin's "disable" must make it stick, so no
        // later eligible heartbeat turns it back on.
        var server = NewServer(runner: false);
        server.PipelineRunnerAutoDisabled = true;
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        await _sut.SetPipelineRunnerEnabledAsync(1, false, "admin", ct: TestContext.Current.CancellationToken);
        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto
        {
            PipelineRunnerAvailable = true,
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilities = [AgentCapabilities.PipelineBuild],
        });

        Assert.False(server.PipelineRunnerEnabled);
        Assert.False(server.PipelineRunnerAutoDisabled);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetContainerIsolationRequired_NotFound_ReturnsNull()
    {
        _repo.FindServerAsync(9, Arg.Any<CancellationToken>()).Returns((Server?)null);

        Assert.Null(await _sut.SetContainerIsolationRequiredAsync(9, true, "admin", ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetContainerIsolationRequired_Unchanged_NoAudit()
    {
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(NewServer(isolation: true));

        var result = await _sut.SetContainerIsolationRequiredAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetContainerIsolationRequired_Changed_SavesAndAudits()
    {
        var server = NewServer(isolation: false);
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.SetContainerIsolationRequiredAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(server.RequireContainerIsolation);
        await _audit.Received(1).LogAsync("ContainerIsolationRequired", "Server", 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // R-101: the server overview page joins the server's own group ("server-{id}", ServerHub.JoinServerGroup) and
    // follows ServerUpdated there: a declaration must reach that group with the saved value.
    [Fact]
    public async Task SetDevelopmentWorkstation_Changed_BroadcastsTheSavedValueToTheServerGroup()
    {
        var server = NewServer();
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);
        IReadOnlyList<string>? groups = null;
        _clients.Groups(Arg.Do<IReadOnlyList<string>>(g => groups = g)).Returns(_proxy);

        var result = await _sut.SetDevelopmentWorkstationAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.True(result?.DevelopmentWorkstation);
        Assert.Contains("server-1", groups!);
        await _proxy.Received(1).SendCoreAsync("ServerUpdated",
            Arg.Is<object?[]>(args => args.Length == 1 && args[0] is ServerDto && ((ServerDto)args[0]!).Id == 1
                && ((ServerDto)args[0]!).DevelopmentWorkstation),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("DevelopmentWorkstationDeclared", "Server", 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetDevelopmentWorkstation_Unchanged_BroadcastsNothing()
    {
        var server = NewServer();
        server.DevelopmentWorkstation = true;
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.SetDevelopmentWorkstationAsync(1, true, "admin", ct: TestContext.Current.CancellationToken);

        Assert.True(result?.DevelopmentWorkstation);
        await _proxy.DidNotReceive().SendCoreAsync("ServerUpdated", Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
    }

    // S-TECH-HBS4: GetRecentHeartbeatsAsync was removed with the orphaned heartbeats endpoint
    // (the HeartbeatSparkline consumer is gone). The repo method GetRecentMetricTimestampsAsync keeps its
    // own dedicated coverage in ServerRepositoryMetricsTests.

    // --- DiagnoseAsync ---

    [Fact]
    public async Task Diagnose_ServerMissing_ReturnsNull()
    {
        _repo.FindServerWithTokensAsync(9, Arg.Any<CancellationToken>()).Returns((Server?)null);

        Assert.Null(await _sut.DiagnoseAsync(9, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Diagnose_ActiveToken_ReportsValidTokenAndHeartbeat()
    {
        var server = NewServer();
        server.LastHeartbeat = DateTime.UtcNow.AddMinutes(-2);
        server.AgentVersion = "1.2.3";
        server.Tokens = [new ServerToken { Id = 1, ServerId = 1, IsRevoked = false, CreatedAt = DateTime.UtcNow.AddDays(-1), ExpiresAt = DateTime.UtcNow.AddDays(30) }];
        _repo.FindServerWithTokensAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.DiagnoseAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.TokenValid);
        Assert.NotNull(result.LastHeartbeatUtc);
        Assert.Equal("1.2.3", result.AgentVersion);
    }

    [Fact]
    public async Task Diagnose_NeverReportedWithRevokedToken_ReportsInvalidToken()
    {
        var server = NewServer();
        server.LastHeartbeat = DateTime.MinValue;
        server.Tokens = [new ServerToken { Id = 1, ServerId = 1, IsRevoked = true, CreatedAt = DateTime.UtcNow.AddDays(-10), ExpiresAt = DateTime.UtcNow.AddDays(-1) }];
        _repo.FindServerWithTokensAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.DiagnoseAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.False(result.TokenValid);
        Assert.Null(result.LastHeartbeatUtc);
    }

    [Fact]
    public async Task SetMaxConcurrentPipelineRuns_Changed_SavesAuditsAndBroadcasts()
    {
        var server = NewServer(runner: true);
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(server);

        var result = await _sut.SetMaxConcurrentPipelineRunsAsync(1, 2, "admin", ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result?.MaxConcurrentPipelineRuns);
        Assert.Equal(2, server.MaxConcurrentPipelineRuns);
        await _repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("PipelineConcurrencyChanged", "Server", 1, "web-01 concurrent pipeline runs 1 -> 2 by admin", Arg.Any<CancellationToken>());
        await _proxy.Received(1).SendCoreAsync("ServerUpdated", Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetMaxConcurrentPipelineRuns_Unchanged_ReturnsDtoWithoutAudit()
    {
        _repo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(NewServer());

        var result = await _sut.SetMaxConcurrentPipelineRunsAsync(1, ServerPipelineConcurrency.Default, "admin", ct: TestContext.Current.CancellationToken);

        Assert.Equal(ServerPipelineConcurrency.Default, result?.MaxConcurrentPipelineRuns);
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task SetMaxConcurrentPipelineRuns_OutOfRange_Throws(int value)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.SetMaxConcurrentPipelineRunsAsync(1, value, "admin", ct: TestContext.Current.CancellationToken));
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
