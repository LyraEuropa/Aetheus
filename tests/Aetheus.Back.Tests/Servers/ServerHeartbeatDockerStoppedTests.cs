// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>Recette R-77: after a VPS reboot on 2026-12-05, atlastest-prod-database and atlastest-prod-turn stayed
/// Exited for two days and atlastest-prod-back looped on restart, and nobody was told. A container of a production
/// compose stack (project ending in "-prod") that stays stopped or restarting for five minutes is alerted.</summary>
public sealed class ServerHeartbeatDockerStoppedTests
{
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly IHubClients _alertClients = Substitute.For<IHubClients>();
    private readonly IClientProxy _alertProxy = Substitute.For<IClientProxy>();
    private readonly Server _server = new() { Id = 7, Name = "build-host-01.example", Hostname = "build-host-01.example" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
    private readonly IDomainEventDispatcher _events = Substitute.For<IDomainEventDispatcher>();

    public ServerHeartbeatDockerStoppedTests()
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

    private static DockerContainerDto Container(string name, string project, string state, string status) => new()
    {
        ContainerId = name.PadRight(12, '0')[..12],
        Name = name,
        Image = "img:1",
        Project = project,
        State = state,
        Status = status,
        Created = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static DockerContainerDto Exited(string name, string project = "atlastest-prod", int code = 0) =>
        Container(name, project, "exited", $"Exited ({code}) 2 minutes ago");

    private static DockerContainerDto Running(string name, string project = "atlastest-prod", string uptime = "2 hours") =>
        Container(name, project, "running", $"Up {uptime}");

    private static DockerContainerDto Restarting(string name, string project = "atlastest-prod") =>
        Container(name, project, "restarting", "Restarting (1) 10 seconds ago");

    private async Task HeartbeatAsync(TimeSpan after, params DockerContainerDto[] containers)
    {
        _time.Advance(after);
        await CreateService().ProcessHeartbeatAsync(_server.Id, new ServerHeartbeatDto
        {
            AgentVersion = "1.0.0",
            Docker = new DockerDataDto { Containers = [.. containers] }
        }, TestContext.Current.CancellationToken);
    }

    private List<AlertTriggeredDto> StoppedAlerts() => _alertProxy.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IClientProxy.SendCoreAsync))
        .Select(call => call.GetArguments())
        .Where(arguments => Equals(arguments[0], "AlertTriggered"))
        .Select(arguments => ((object?[])arguments[1]!)[0])
        .OfType<AlertTriggeredDto>()
        .Where(alert => alert.Metric == DockerContainerStoppedMonitor.Metric)
        .ToList();

    private List<DockerContainerStoppedEvent> DispatchedEvents() => _events.ReceivedCalls()
        .Select(call => call.GetArguments()[0])
        .OfType<DockerContainerStoppedEvent>()
        .ToList();

    [Fact]
    public async Task StoppedProdContainer_IsAlertedAfterFiveMinutes_NotBefore_AndOnlyOnce()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("atlastest-prod-database"), Running("atlastest-prod-front"));
        await HeartbeatAsync(TimeSpan.FromMinutes(4), Exited("atlastest-prod-database"), Running("atlastest-prod-front"));
        Assert.Empty(StoppedAlerts());

        await HeartbeatAsync(TimeSpan.FromMinutes(1), Exited("atlastest-prod-database"), Running("atlastest-prod-front"));
        await HeartbeatAsync(TimeSpan.FromMinutes(1), Exited("atlastest-prod-database"), Running("atlastest-prod-front"));

        var alert = Assert.Single(StoppedAlerts());
        Assert.Equal("Warning", alert.Severity);
        Assert.Equal(_server.Id, alert.ServerId);
        Assert.Contains("atlastest-prod-database", alert.Message, StringComparison.Ordinal);
        Assert.Contains("atlastest-prod", alert.Message, StringComparison.Ordinal);
        Assert.Contains("build-host-01.example", alert.Message, StringComparison.Ordinal);
        Assert.Contains("stopped", alert.Message, StringComparison.Ordinal);
        Assert.Contains("exit code 0", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("atlastest-prod-front", alert.Message, StringComparison.Ordinal);
        var raised = Assert.Single(DispatchedEvents());
        Assert.Equal("atlastest-prod-database", raised.ContainerName);
        Assert.Equal("atlastest-prod", raised.Project);
    }

    [Fact]
    public async Task DeadProdContainer_IsAlertedLikeAnExitedOne_ProjectSuffixIsCaseInsensitive()
    {
        var dead = Container("Atlas-PROD-turn", "Atlas-PROD", "dead", "Dead");
        await HeartbeatAsync(TimeSpan.Zero, dead);
        await HeartbeatAsync(TimeSpan.FromMinutes(5), dead);

        Assert.Single(StoppedAlerts());
    }

    [Fact]
    public async Task StoppedContainerOutsideAProdStack_IsNeverAlerted()
    {
        foreach (var project in new[] { "atlastest-staging", "qa-atlas-42", "atlastest-production", string.Empty })
        {
            await HeartbeatAsync(TimeSpan.Zero, Exited("c-" + project, project), Restarting("r-" + project, project));
            await HeartbeatAsync(TimeSpan.FromHours(2), Exited("c-" + project, project), Restarting("r-" + project, project));
        }

        Assert.Empty(StoppedAlerts());
        Assert.Empty(DispatchedEvents());
        Assert.Null(_server.DockerStoppedTrackedJson);
    }

    [Fact]
    public async Task ContainerBackToRunning_ClearsTheTracking_SoTheNextStopWaitsFiveMinutesAgain()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(4), Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(1), Running("atlastest-prod-turn"));
        Assert.Null(_server.DockerStoppedTrackedJson);

        await HeartbeatAsync(TimeSpan.FromMinutes(1), Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(4), Exited("atlastest-prod-turn"));
        Assert.Empty(StoppedAlerts());

        await HeartbeatAsync(TimeSpan.FromMinutes(1), Exited("atlastest-prod-turn"));
        Assert.Single(StoppedAlerts());
    }

    [Fact]
    public async Task AlertedContainerThatRunsAgain_AndStopsAgain_IsAlertedAgain()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(5), Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(1), Running("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(1), Exited("atlastest-prod-turn"));
        await HeartbeatAsync(TimeSpan.FromMinutes(5), Exited("atlastest-prod-turn"));

        Assert.Equal(2, StoppedAlerts().Count);
    }

    [Fact]
    public async Task RestartLoopOnAProdContainer_IsAlertedAfterFiveMinutes_ABriefRunBetweenTwoRestartsDoesNotClearIt()
    {
        await HeartbeatAsync(TimeSpan.Zero, Restarting("atlastest-prod-back"));
        await HeartbeatAsync(TimeSpan.FromMinutes(2), Running("atlastest-prod-back", uptime: "3 seconds"));
        await HeartbeatAsync(TimeSpan.FromMinutes(2), Restarting("atlastest-prod-back"));
        Assert.Empty(StoppedAlerts());

        await HeartbeatAsync(TimeSpan.FromMinutes(1), Restarting("atlastest-prod-back"));

        var alert = Assert.Single(StoppedAlerts());
        Assert.Equal("Warning", alert.Severity);
        Assert.Contains("atlastest-prod-back", alert.Message, StringComparison.Ordinal);
        Assert.Contains("restart loop", alert.Message, StringComparison.Ordinal);
        Assert.Equal(nameof(DockerContainerStoppedMonitor.DownState.Restarting), Assert.Single(DispatchedEvents()).State);
    }

    [Fact]
    public async Task RestartingContainerThatStaysUpAMinute_ClearsTheLoop()
    {
        await HeartbeatAsync(TimeSpan.Zero, Restarting("atlastest-prod-back"));
        await HeartbeatAsync(TimeSpan.FromMinutes(2), Running("atlastest-prod-back", uptime: "About a minute"));
        Assert.Null(_server.DockerStoppedTrackedJson);

        await HeartbeatAsync(TimeSpan.FromMinutes(4), Restarting("atlastest-prod-back"));
        Assert.Empty(StoppedAlerts());
    }

    [Fact]
    public async Task AHeartbeatWithoutAnyContainer_KeepsTheTracking()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("atlastest-prod-database"));
        await HeartbeatAsync(TimeSpan.FromMinutes(3));
        await HeartbeatAsync(TimeSpan.FromMinutes(2), Exited("atlastest-prod-database"));

        Assert.Single(StoppedAlerts());
    }

    /// <summary>Release-fast run 4738, 2026-12-09: traffic moved to green, blue was stopped on purpose and
    /// "Production container down" was raised for aetheus-prod-blue-back and aetheus-prod-blue-front at 18:59 UTC.</summary>
    [Fact]
    public async Task IdleBlueGreenColour_StoppedCleanlyAfterTheSwitch_IsNotAlerted()
    {
        DockerContainerDto[] afterSwitch =
        [
            Exited("aetheus-prod-blue-back", "aetheus-prod"), Exited("aetheus-prod-blue-front", "aetheus-prod"),
            Running("aetheus-prod-green-back", "aetheus-prod"), Running("aetheus-prod-green-front", "aetheus-prod"),
            Running("aetheus-prod-database", "aetheus-prod")
        ];
        await HeartbeatAsync(TimeSpan.Zero, afterSwitch);
        await HeartbeatAsync(TimeSpan.FromMinutes(5), afterSwitch);
        await HeartbeatAsync(TimeSpan.FromHours(6), afterSwitch);

        Assert.Empty(StoppedAlerts());
        Assert.Empty(DispatchedEvents());
        Assert.Null(_server.DockerStoppedTrackedJson);
    }

    [Fact]
    public async Task IdleColourStoppedBySigterm_IsNotAlerted()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("app-prod-green-back", "app-prod", code: 143), Running("app-prod-blue-back", "app-prod"));
        await HeartbeatAsync(TimeSpan.FromMinutes(10), Exited("app-prod-green-back", "app-prod", code: 143), Running("app-prod-blue-back", "app-prod"));

        Assert.Empty(StoppedAlerts());
    }

    [Fact]
    public async Task LiveColourDown_WhileTheOtherColourIsStoppedToo_IsAlerted()
    {
        // The live colour (green) stopped and blue is the idle one: nothing serves traffic, both are alerted.
        DockerContainerDto[] bothDown =
        [
            Exited("aetheus-prod-blue-back", "aetheus-prod"), Exited("aetheus-prod-green-back", "aetheus-prod")
        ];
        await HeartbeatAsync(TimeSpan.Zero, bothDown);
        await HeartbeatAsync(TimeSpan.FromMinutes(5), bothDown);

        Assert.Equal(2, StoppedAlerts().Count);
        Assert.Contains(StoppedAlerts(), alert => alert.Message is { } message && message.Contains("aetheus-prod-green-back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveColourThatCrashed_IsAlerted_EvenWhileTheReserveColourRuns()
    {
        // A crash (non-zero exit), an OOM kill, a dead container or a restart loop is never a deployment's stop.
        var oomKilled = Exited("aetheus-prod-blue-front", "aetheus-prod", code: 0) with { OomKilled = true };
        DockerContainerDto[] crashed =
        [
            Exited("aetheus-prod-green-back", "aetheus-prod", code: 139), Running("aetheus-prod-blue-back", "aetheus-prod"),
            oomKilled, Running("aetheus-prod-green-front", "aetheus-prod")
        ];
        await HeartbeatAsync(TimeSpan.Zero, crashed);
        await HeartbeatAsync(TimeSpan.FromMinutes(5), crashed);

        var alerts = StoppedAlerts();
        Assert.Equal(2, alerts.Count);
        Assert.Contains(alerts, alert => alert.Message is { } message && message.Contains("aetheus-prod-green-back", StringComparison.Ordinal));
        Assert.Contains(alerts, alert => alert.Message is { } message && message.Contains("aetheus-prod-blue-front", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ColourCounterpartInAnotherStack_DoesNotExcuseTheStoppedColour()
    {
        await HeartbeatAsync(TimeSpan.Zero, Exited("app-prod-blue-back", "app-prod"), Running("app-prod-green-back", "other-prod"));
        await HeartbeatAsync(TimeSpan.FromMinutes(5), Exited("app-prod-blue-back", "app-prod"), Running("app-prod-green-back", "other-prod"));

        Assert.Single(StoppedAlerts());
    }

    [Theory]
    [InlineData("aetheus-prod-blue-back", "aetheus-prod-green-back")]
    [InlineData("aetheus-prod-green-front", "aetheus-prod-blue-front")]
    [InlineData("app-blue", "app-green")]
    [InlineData("bluesky-prod-back", null)]
    [InlineData("aetheus-prod-database", null)]
    [InlineData("", null)]
    public void CounterpartColourName_SwapsTheColourSegment(string name, string? expected) =>
        Assert.Equal(expected, DockerContainerStoppedMonitor.CounterpartColourName(name));

    [Theory]
    [InlineData("Up Less than a second", true)]
    [InlineData("Up 1 second", true)]
    [InlineData("Up 42 seconds (health: starting)", true)]
    [InlineData("Up About a minute", false)]
    [InlineData("Up 3 minutes", false)]
    [InlineData("Up 2 hours (healthy)", false)]
    [InlineData("", false)]
    public void JustStarted_ReadsDockersUptime(string status, bool expected) =>
        Assert.Equal(expected, DockerContainerStoppedMonitor.JustStarted(status));

    [Theory]
    [InlineData("Exited (0) 2 days ago", 0)]
    [InlineData("Exited (137) About a minute ago", 137)]
    [InlineData("Dead", null)]
    [InlineData("", null)]
    public void ExitCode_ReadsDockersStatus(string status, int? expected) =>
        Assert.Equal(expected, DockerContainerStoppedMonitor.ExitCode(status));
}
