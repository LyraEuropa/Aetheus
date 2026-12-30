// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>AL27: another container under a name already alerted alerts, the same one stays silent, and the first
/// heartbeats after the update do not mail the open alerts again.</summary>
public sealed class DockerContainerIdentityAlertTests
{
    private const string ImageA = "sha256:aaaa";
    private const string ImageB = "sha256:bbbb";

    private readonly Server _server = new() { Id = 7, Name = "web-1", Hostname = "web-1" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero));
    private readonly List<DockerContainerRiskDetectedEvent> _raised = [];

    private static DockerContainerDto Container(
        string name = "kernel-tests", DockerContainerRisks risks = DockerContainerRisks.Privileged,
        string image = ImageA, string command = "c1") => new()
        {
            ContainerId = name,
            Name = name,
            Image = "node:22",
            SecurityInspected = true,
            Risks = risks,
            ImageId = image,
            CommandHash = command
        };

    /// <summary>As an agent that does not report the image and command.</summary>
    private static DockerContainerDto FromOldAgent(
        string name = "kernel-tests", DockerContainerRisks risks = DockerContainerRisks.Privileged) =>
        Container(name, risks, string.Empty, string.Empty);

    // A fresh monitor per beat: only the server row carries state, as across restarts.
    private Task<bool> BeatAsync(params DockerContainerDto[] containers)
    {
        var clients = Substitute.For<IHubClients>();
        clients.Group(HubGroups.Alerts).Returns(Substitute.For<IClientProxy>());
        var hub = Substitute.For<IHubContext<AlertHub>>();
        hub.Clients.Returns(clients);
        var events = Substitute.For<IDomainEventDispatcher>();
        events.WhenForAnyArgs(e => e.DispatchAsync(default(DockerContainerRiskDetectedEvent)!, default))
            .Do(call => _raised.Add(call.ArgAt<DockerContainerRiskDetectedEvent>(0)));
        return new DockerContainerRiskMonitor(hub, _time, events, NullLogger.Instance)
            .CheckAsync(_server, containers, TestContext.Current.CancellationToken);
    }

    private void StoredByTheFormerVersion(params (string Name, DockerContainerRisks Risks, TimeSpan Age)[] entries) =>
        _server.DockerRiskAlertedJson = "{" + string.Join(",", entries.Select(e =>
            $"\"{e.Name}\":{{\"fingerprint\":\"{(int)e.Risks}|\",\"lastSeenUtc\":\"{_time.GetUtcNow().UtcDateTime - e.Age:O}\"}}")) + "}";

    [Fact]
    public async Task TheSameContainerSeenAgain_StaysSilent_EvenRecreated()
    {
        await BeatAsync(Container());
        await BeatAsync(Container("web", DockerContainerRisks.None));
        _time.Advance(TimeSpan.FromDays(3));
        await BeatAsync(Container());

        Assert.Null(Assert.Single(_raised).ChangedParts);
    }

    [Theory]
    [InlineData(ImageB, "c1", "image")]
    [InlineData(ImageA, "c2", "command")]
    [InlineData(ImageB, "c2", "image, command")]
    public async Task AnotherContainerUnderAnAlertedName_AlertsOnce_AndSaysWhatChanged(string image, string command, string changed)
    {
        await BeatAsync(Container());
        await BeatAsync(Container(image: image, command: command));
        await BeatAsync(Container(image: image, command: command));

        Assert.Equal(2, _raised.Count);
        Assert.True(_raised[1].IsChange);
        Assert.Equal(changed, _raised[1].ChangedParts);
        Assert.Contains($"Changed since the last alert: {changed}.", _raised[1].Message, StringComparison.Ordinal);
        Assert.NotEqual(_raised[0].Identity, _raised[1].Identity);
    }

    /// <summary>The mails that leave for the alerts raised so far, through the real six-hour throttle.</summary>
    private async Task<List<string>> MailedAsync()
    {
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, _time);
        var mailed = new List<string>();
        var notifications = Substitute.For<INotificationService>();
        var handler = new DockerContainerRiskNotificationHandler(Substitute.For<IUserNotificationService>(), notifications,
            new AlertOccurrenceService(new AlertOccurrenceRepository(db), NullLogger<AlertOccurrenceService>.Instance));
        foreach (var raised in _raised)
        {
            notifications.ClearReceivedCalls();
            await handler.HandleAsync(raised, TestContext.Current.CancellationToken);
            if (notifications.ReceivedCalls().Any()) mailed.Add(raised.Risks);
        }
        return mailed;
    }

    [Fact]
    public async Task AnotherHostAccessOfTheSameSeverity_WithinSixHours_IsMailed_AndAnUnchangedContainerNeverAgain()
    {
        const DockerContainerRisks socket = DockerContainerRisks.DockerSocket;
        await BeatAsync(Container());
        for (var beat = 0; beat < 5; beat++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await BeatAsync(Container());
        }
        Assert.Equal(["privileged"], await MailedAsync());

        // The same image and command, started again with another access.
        for (var beat = 0; beat < 5; beat++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await BeatAsync(Container(risks: socket));
        }
        Assert.Equal(["privileged", "Docker socket mounted"], await MailedAsync());

        // Two containers that take turns under one name: both are known, neither is mailed again within the six hours.
        for (var beat = 0; beat < 5; beat++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await BeatAsync(Container(risks: beat % 2 == 0 ? DockerContainerRisks.Privileged : socket));
        }
        Assert.Equal(7, _raised.Count);
        Assert.Equal(["privileged", "Docker socket mounted"], await MailedAsync());
    }

    [Fact]
    public async Task AnotherCapabilityOfTheSameSeverity_IsAnotherIdentity()
    {
        await BeatAsync(Container(risks: DockerContainerRisks.DangerousCapabilities) with { DangerousCapabilities = "NET_ADMIN" });
        await BeatAsync(Container(risks: DockerContainerRisks.DangerousCapabilities) with { DangerousCapabilities = "SYS_PTRACE" });

        Assert.Equal(["Warning", "Warning"], _raised.Select(e => e.Severity));
        Assert.NotEqual(_raised[0].Identity, _raised[1].Identity);
    }

    [Fact]
    public async Task AnImageUpdate_CostsOneAlertPerContainerWithHostAccess_AndNoneForTheOthers()
    {
        await BeatAsync(Container("turn", DockerContainerRisks.HostNetwork), Container("web", DockerContainerRisks.None));
        _raised.Clear();
        await BeatAsync(Container("turn", DockerContainerRisks.HostNetwork, ImageB), Container("web", DockerContainerRisks.None, ImageB));
        await BeatAsync(Container("turn", DockerContainerRisks.HostNetwork, ImageB), Container("web", DockerContainerRisks.None, ImageB));

        Assert.Equal("turn", Assert.Single(_raised).ContainerName);
    }

    [Fact]
    public async Task IdenticalContainersUnderRandomNames_StillAlertEach()
    {
        await BeatAsync(Container("silly_chatelet"));
        await BeatAsync(Container("happy_lumiere"));

        Assert.Equal(["silly_chatelet", "happy_lumiere"], _raised.Select(e => e.ContainerName));
    }

    [Fact]
    public async Task FirstStart_TheOpenAlertsAreNotRaisedAgain_AndAnotherContainerThenIs()
    {
        StoredByTheFormerVersion(
            ("a", DockerContainerRisks.Privileged, TimeSpan.FromHours(3)),
            ("b", DockerContainerRisks.HostNetwork, TimeSpan.FromHours(3)),
            ("c", DockerContainerRisks.DockerSocket, TimeSpan.FromHours(3)));

        // The server restarts first: the agents still report as before.
        await BeatAsync(FromOldAgent("a"), FromOldAgent("b", DockerContainerRisks.HostNetwork), FromOldAgent("c", DockerContainerRisks.DockerSocket));
        Assert.Empty(_raised);
        // Then the agent: image, command and later flags appear, none makes an alert more severe.
        DockerContainerDto[] updated =
        [
            Container("a", DockerContainerRisks.Privileged | DockerContainerRisks.HostRootMount),
            Container("b", DockerContainerRisks.HostNetwork | DockerContainerRisks.SeccompUnconfined),
            Container("c", DockerContainerRisks.DockerSocket)
        ];
        await BeatAsync(updated);
        await BeatAsync(updated);
        Assert.Empty(_raised);

        await BeatAsync(updated[0] with { ImageId = ImageB }, updated[1], updated[2]);
        Assert.Equal("a", Assert.Single(_raised).ContainerName);
    }

    [Fact]
    public async Task FirstStart_ALaterFlagThatMakesAWarningCritical_IsAlerted()
    {
        StoredByTheFormerVersion(("b", DockerContainerRisks.HostNetwork, TimeSpan.FromHours(3)));

        await BeatAsync(Container("b", DockerContainerRisks.HostNetwork | DockerContainerRisks.HostRootMount));

        var raised = Assert.Single(_raised);
        Assert.Equal("Critical", raised.Severity);
        Assert.Contains("host root mounted", raised.Risks, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstStart_AContainerOnlyTheLaterFlagsReveal_IsAlerted()
    {
        await BeatAsync(FromOldAgent("exporter", DockerContainerRisks.None));
        await BeatAsync(Container("exporter", DockerContainerRisks.HostSystemMountReadOnly));

        var raised = Assert.Single(_raised);
        Assert.False(raised.IsChange);
        Assert.Equal("Warning", raised.Severity);
    }

    [Fact]
    public async Task FirstStart_ANameNotListedForLongerThanTheWindow_IsNotTakenForTheSameContainer()
    {
        StoredByTheFormerVersion(("kernel-tests", DockerContainerRisks.Privileged,
            DockerContainerRiskMonitor.AdoptionWindow + TimeSpan.FromHours(1)));

        await BeatAsync(Container());

        Assert.Equal("image, command", Assert.Single(_raised).ChangedParts);
    }

    [Fact]
    public async Task AnAgentThatStopsReportingTheIdentity_NeitherAlertsNorForgetsIt()
    {
        await BeatAsync(Container());
        await BeatAsync(FromOldAgent());
        _time.Advance(TimeSpan.FromDays(2));
        await BeatAsync(FromOldAgent());
        await BeatAsync(Container());
        Assert.Single(_raised);

        await BeatAsync(Container(image: ImageB));
        Assert.Equal(2, _raised.Count);
    }

    [Fact]
    public async Task OldAgent_AlertsAsBefore_WithoutAnIdentity()
    {
        await BeatAsync(FromOldAgent());
        await BeatAsync(FromOldAgent());
        await BeatAsync(FromOldAgent(risks: DockerContainerRisks.Privileged | DockerContainerRisks.HostPid));

        Assert.Equal([null, "host access"], _raised.Select(e => e.ChangedParts));
        Assert.All(_raised, e => Assert.Null(e.Identity));
    }

    [Theory]
    [InlineData(DockerContainerRisks.HostRootMount, "Critical")]
    [InlineData(DockerContainerRisks.HostSystemMount, "Critical")]
    [InlineData(DockerContainerRisks.HostDevice, "Critical")]
    [InlineData(DockerContainerRisks.UnmaskedSystemPaths, "Critical")]
    [InlineData(DockerContainerRisks.HostSystemMountReadOnly, "Warning")]
    [InlineData(DockerContainerRisks.SeccompUnconfined, "Warning")]
    [InlineData(DockerContainerRisks.AppArmorUnconfined, "Warning")]
    [InlineData(DockerContainerRisks.HostGpu, "Warning")]
    [InlineData(DockerContainerRisks.SelinuxDisabled, "Warning")]
    public async Task EachLaterFlag_AlertsWithItsSeverity_AndIsNamed(DockerContainerRisks risk, string severity)
    {
        await BeatAsync(Container(risks: risk));

        var raised = Assert.Single(_raised);
        Assert.Equal(severity, raised.Severity);
        Assert.NotEmpty(raised.Risks);
    }

    [Fact]
    public void FlagsSentApart_JoinTheOthers_AndTheIdentityDoesNotGoOnToTheBrowsers()
    {
        var heartbeat = new ServerHeartbeatDto
        {
            Docker = new DockerDataDto { Containers = [Container() with { ExtendedRisks = DockerContainerRisks.HostDevice }] }
        };

        var merged = ReportedContainerSecurity.Merge(heartbeat);
        var container = Assert.Single(merged.Docker.Containers);
        Assert.Equal(DockerContainerRisks.Privileged | DockerContainerRisks.HostDevice, container.Risks);
        Assert.Equal(DockerContainerRisks.None, container.ExtendedRisks);
        Assert.Equal(ImageA, container.ImageId);

        var sent = Assert.Single(ReportedContainerSecurity.WithoutIdentity(merged).Docker.Containers);
        Assert.Empty(sent.ImageId);
        Assert.Empty(sent.CommandHash);
        Assert.Equal(container.Risks, sent.Risks);
    }
}
