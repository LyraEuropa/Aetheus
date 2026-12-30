// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>User decision 2026-12-01: every deployed container runs under a memory limit (1 GB, 2 GB for those that
/// need more), and Aetheus alerts when a container needs more than its limit: its usage reaches 90 % of it, or the
/// kernel killed it there. A long-running container without any limit is alerted too: the rule targets it.</summary>
public sealed class ServerHeartbeatDockerMemoryTests
{
    private const long OneGiB = 1024L * 1024 * 1024;
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly IHubClients _alertClients = Substitute.For<IHubClients>();
    private readonly IClientProxy _alertProxy = Substitute.For<IClientProxy>();
    private readonly Server _server = new() { Id = 7, Name = "web-1", Hostname = "web-1" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly IDomainEventDispatcher _events = Substitute.For<IDomainEventDispatcher>();

    public ServerHeartbeatDockerMemoryTests()
    {
        _repo.FindServerAsync(_server.Id, Arg.Any<CancellationToken>()).Returns(_server);
        _alertClients.Group(HubGroups.Alerts).Returns(_alertProxy);
    }

    // A fresh service per heartbeat: only the server row carries state, exactly as across restarts.
    private ServerService CreateService()
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(_alertClients);
        var confirmation = Substitute.For<IAgentUpdateConfirmationService>();
        confirmation.ProcessHeartbeatAsync(_server.Id, Arg.Any<ServerHeartbeatDto>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        return new ServerService(_repo, Substitute.For<IServerHeartbeatRepository>(), hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), _time,
            Substitute.For<IDbTransactionScope>(), updateConfirmation: confirmation, domainEvents: _events);
    }

    private DockerContainerDto Container(
        string name, double usageMb, long limitBytes, bool oomKilled = false, string state = "running",
        TimeSpan? age = null, AetheusContainerRole role = AetheusContainerRole.None, bool inspected = true) => new()
        {
            ContainerId = name.PadRight(12, '0')[..12],
            Name = name,
            Image = "img:1",
            State = state,
            Created = _time.GetUtcNow().UtcDateTime - (age ?? TimeSpan.FromDays(2)),
            MemoryUsageMb = usageMb,
            // docker stats shows the host's memory for a container without a limit.
            MemoryLimitMb = limitBytes > 0 ? limitBytes / (1024d * 1024d) : 15_872,
            ConfiguredMemoryLimitBytes = limitBytes,
            OomKilled = oomKilled,
            SecurityInspected = inspected,
            AetheusRole = role
        };

    private Task HeartbeatAsync(params DockerContainerDto[] containers) =>
        CreateService().ProcessHeartbeatAsync(_server.Id, new ServerHeartbeatDto
        {
            AgentVersion = "1.0.0",
            Docker = new DockerDataDto { Containers = [.. containers] }
        }, TestContext.Current.CancellationToken);

    private List<AlertTriggeredDto> MemoryAlerts() => _alertProxy.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IClientProxy.SendCoreAsync))
        .Select(call => call.GetArguments())
        .Where(arguments => Equals(arguments[0], "AlertTriggered"))
        .Select(arguments => ((object?[])arguments[1]!)[0])
        .OfType<AlertTriggeredDto>()
        .Where(alert => alert.Metric == "DockerContainerMemory")
        .ToList();

    [Fact]
    public async Task UsageAtNinetyPercentOfTheLimit_AlertsOnce_NamingServerContainerUsageLimitAndTheRaiseTo2GB()
    {
        // 921.6 MB of 1024 MB is exactly 90 %; 921 MB is just under it.
        await HeartbeatAsync(Container("atlas-back-1", 921.6, OneGiB), Container("atlas-front-1", 921, OneGiB));
        await HeartbeatAsync(Container("atlas-back-1", 950, OneGiB), Container("atlas-front-1", 921, OneGiB));

        var alert = Assert.Single(MemoryAlerts());
        Assert.Equal("Warning", alert.Severity);
        Assert.Equal(_server.Id, alert.ServerId);
        Assert.Equal("web-1", alert.ServerName);
        Assert.Contains("atlas-back-1", alert.Message, StringComparison.Ordinal);
        Assert.Contains("web-1", alert.Message, StringComparison.Ordinal);
        Assert.Contains("922 MB of its 1024 MB", alert.Message, StringComparison.Ordinal);
        Assert.Contains("2 GB", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("atlas-front-1", alert.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsageThatFallsBelowEightyPercent_ClearsTheAlert_SoAReturnAlertsAgain()
    {
        await HeartbeatAsync(Container("atlas-back-1", 950, OneGiB));
        await HeartbeatAsync(Container("atlas-back-1", 850, OneGiB)); // 83 %: still near, stays quiet
        await HeartbeatAsync(Container("atlas-back-1", 950, OneGiB));
        Assert.Single(MemoryAlerts());

        await HeartbeatAsync(Container("atlas-back-1", 500, OneGiB));
        Assert.Null(_server.DockerMemoryAlertedJson);
        await HeartbeatAsync(Container("atlas-back-1", 950, OneGiB));

        Assert.Equal(2, MemoryAlerts().Count);
    }

    [Fact]
    public async Task OomKilledContainer_IsACriticalAlert_ThatSaysItHitItsLimit()
    {
        await HeartbeatAsync(Container("atlas-back-1", 0, OneGiB, oomKilled: true, state: "exited"));

        var alert = Assert.Single(MemoryAlerts());
        Assert.Equal("Critical", alert.Severity);
        Assert.Contains("atlas-back-1", alert.Message, StringComparison.Ordinal);
        Assert.Contains("killed", alert.Message, StringComparison.Ordinal);
        Assert.Contains("1024 MB", alert.Message, StringComparison.Ordinal);
        Assert.Contains("2 GB", alert.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LongRunningContainerWithoutALimit_IsAlertedOnce_AQaStackOfAFewMinutesIsNot()
    {
        await HeartbeatAsync(
            Container("atlas-db-1", 300, 0),
            Container("qa-atlas-42-back-1", 300, 0, age: TimeSpan.FromMinutes(10)));
        await HeartbeatAsync(
            Container("atlas-db-1", 310, 0),
            Container("qa-atlas-42-back-1", 300, 0, age: TimeSpan.FromMinutes(11)));

        var alert = Assert.Single(MemoryAlerts());
        Assert.Equal("Warning", alert.Severity);
        Assert.Contains("atlas-db-1", alert.Message, StringComparison.Ordinal);
        Assert.Contains("without a memory limit", alert.Message, StringComparison.Ordinal);
        Assert.Contains("300 MB", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("qa-atlas-42", alert.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FortyEightContainersWithoutALimit_RaiseExactlyOneAlert_ListingThemSortedAndTruncated()
    {
        var containers = Enumerable.Range(1, 48).Select(i => Container($"app{i:00}-1", 100 + i, 0)).Reverse().ToArray();

        await HeartbeatAsync(containers);
        await HeartbeatAsync(containers);

        var alert = Assert.Single(MemoryAlerts());
        Assert.Equal("Warning", alert.Severity);
        Assert.Contains("48 containers on server web-1 run without a memory limit", alert.Message, StringComparison.Ordinal);
        Assert.Contains("app01-1 (101 MB), app02-1 (102 MB)", alert.Message, StringComparison.Ordinal);
        Assert.Contains("and 28 more", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("app48-1", alert.Message, StringComparison.Ordinal);
        Assert.Contains("2 GB", alert.Message, StringComparison.Ordinal);
        var raised = _events.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDomainEventDispatcher.DispatchAsync))
            .Select(call => call.GetArguments()[0])
            .OfType<Aetheus.Back.Components.Servers.Events.DockerContainerMemoryAlertEvent>()
            .ToList();
        Assert.Equal(48, Assert.Single(raised).ContainerCount);
    }

    [Fact]
    public async Task DevelopmentWorkstation_RaisesNoWithoutALimitAlert_ButStillAlertsANearLimitContainer()
    {
        _server.DevelopmentWorkstation = true;

        await HeartbeatAsync(Container("atlas-db-1", 300, 0), Container("atlas-back-1", 950, OneGiB));
        await HeartbeatAsync(Container("atlas-db-1", 300, 0), Container("atlas-back-1", 950, OneGiB));

        var alert = Assert.Single(MemoryAlerts());
        Assert.Contains("atlas-back-1", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("without a memory limit", alert.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeclaredDevelopmentWorkstation_ClearsTheStoredWithoutALimitState()
    {
        await HeartbeatAsync(Container("atlas-db-1", 300, 0));
        Assert.Single(MemoryAlerts());
        Assert.NotNull(_server.DockerMemoryAlertedJson);

        // The memory figure moved, so the heartbeat is evaluated again (an unchanged inventory is skipped).
        _server.DevelopmentWorkstation = true;
        await HeartbeatAsync(Container("atlas-db-1", 310, 0));

        Assert.Single(MemoryAlerts());
        Assert.Null(_server.DockerMemoryAlertedJson);
    }

    [Fact]
    public async Task ANewContainerWithoutALimit_RaisesTheGroupedAlertAgainOnce()
    {
        await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-db-1", 200, 0));
        await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-db-1", 200, 0), Container("atlas-worker-1", 50, 0));
        await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-db-1", 200, 0), Container("atlas-worker-1", 50, 0));

        var alerts = MemoryAlerts();
        Assert.Equal(2, alerts.Count);
        Assert.Contains("3 containers", alerts[1].Message, StringComparison.Ordinal);
        Assert.Contains("atlas-worker-1 (50 MB)", alerts[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AContainerLeavingTheSetWithoutALimit_RaisesNothing()
    {
        await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-db-1", 200, 0), Container("atlas-worker-1", 50, 0));
        // One gets a limit, one is removed for good: the set only shrinks.
        await HeartbeatAsync(Container("atlas-back-1", 300, OneGiB), Container("atlas-db-1", 200, 0));
        _time.Advance(DockerContainerMemoryMonitor.Retention + TimeSpan.FromDays(1));
        await HeartbeatAsync(Container("atlas-back-1", 300, OneGiB), Container("atlas-db-1", 200, 0));

        Assert.Single(MemoryAlerts());
    }

    [Fact]
    public async Task ContainerWithoutALimit_RecreatedByADeployment_IsNotAlertedAgain()
    {
        await HeartbeatAsync(Container("atlas-db-1", 300, 0));
        // The deployment recreates it: the next listing misses it, then shows it young.
        await HeartbeatAsync();
        await HeartbeatAsync(Container("atlas-db-1", 50, 0, age: TimeSpan.FromMinutes(1)));
        _time.Advance(TimeSpan.FromHours(2));
        await HeartbeatAsync(Container("atlas-db-1", 300, 0));

        Assert.Single(MemoryAlerts());
    }

    /// <summary>build-host-01.example, 2026-12-07: a container in a restart loop left the set while "restarting" and re-entered it
    /// when "running" again, which raised the grouped alert every few minutes (361 notifications).</summary>
    [Fact]
    public async Task AContainerInARestartLoop_KeepsItsState_AndDoesNotRaiseTheGroupedAlertAgain()
    {
        await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-worker-1", 50, 0));
        var stored = _server.DockerMemoryAlertedJson;
        for (var loop = 0; loop < 3; loop++)
        {
            await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-worker-1", 0, 0, state: "restarting"));
            Assert.Equal(stored, _server.DockerMemoryAlertedJson);
            await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-worker-1", 50, 0, state: "paused"));
            await HeartbeatAsync(Container("atlas-back-1", 300, 0), Container("atlas-worker-1", 50, 0));
        }

        Assert.Single(MemoryAlerts());
        Assert.Contains("atlas-worker-1", _server.DockerMemoryAlertedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoppedContainer_StillLeavesTheSet()
    {
        await HeartbeatAsync(Container("atlas-back-1", 300, 0));
        await HeartbeatAsync(Container("atlas-back-1", 0, 0, state: "exited"));

        Assert.Null(_server.DockerMemoryAlertedJson);
    }

    [Fact]
    public async Task AetheusOwnContainers_AndUninspectedOnes_AreNeverAlerted()
    {
        await HeartbeatAsync(
            Container("buildx_buildkit_aetheus-a0", 3000, 0, role: AetheusContainerRole.BuildKitBuilder),
            Container("atlas-back-1", 1000, OneGiB, inspected: false));

        Assert.Empty(MemoryAlerts());
        Assert.Null(_server.DockerMemoryAlertedJson);
    }

    /// <summary>2026-12-09 05:49 UTC on build-host-01.example: "Container aetheus-scan-578c7355d64f4ec480eae4795537a33f needs a
    /// larger memory limit". A scanner sandbox is Aetheus's own disposable container bounded by the scanner manifest,
    /// near or even at its bound; the deployment advice does not apply and a real exhaustion fails the scan itself.</summary>
    [Fact]
    public async Task AnalysisScannerSandbox_NearOrKilledAtItsBound_IsNeverAlerted()
    {
        const long twoGiB = 2L * OneGiB;
        await HeartbeatAsync(
            Container("aetheus-scan-578c7355d64f4ec480eae4795537a33f", 1990, twoGiB),
            Container("aetheus-scan-0123456789abcdef0123456789abcdef", 0, twoGiB, oomKilled: true, state: "exited"));

        Assert.Empty(MemoryAlerts());
        Assert.Null(_server.DockerMemoryAlertedJson);
    }

    [Fact]
    public async Task ALookAlikeOfTheScannerName_IsStillAlerted()
    {
        await HeartbeatAsync(
            Container("aetheus-scan-net-578c7355d64f4ec480eae4795537a33f", 1000, OneGiB),
            Container("aetheus-scan-578C7355D64F4EC480EAE4795537A33F", 1000, OneGiB),
            Container("aetheus-scan-db", 1000, OneGiB));

        Assert.Equal(3, MemoryAlerts().Count);
    }
}
