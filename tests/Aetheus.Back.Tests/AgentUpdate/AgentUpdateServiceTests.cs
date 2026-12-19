// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Hubs;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests;

public class AgentUpdateServiceTests
{
    // The two Server reads are own-reads on the agent-update repository now.
    private readonly IHubContext<ServerHub> _hubMock = Substitute.For<IHubContext<ServerHub>>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly IAgentUpdateRepository _updateRepo = Substitute.For<IAgentUpdateRepository>();
    private readonly IAgentReleaseCatalog _releases = Substitute.For<IAgentReleaseCatalog>();
    private readonly IAgentCompatibilityPolicy _compatibility = Substitute.For<IAgentCompatibilityPolicy>();
    private readonly Aetheus.Back.Components.Tasks.ITaskService _taskService = Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>();
    private readonly AgentUpdateService _sut;

    public AgentUpdateServiceTests()
    {
        var clientProxy = Substitute.For<IClientProxy>();
        var hubClients = Substitute.For<IHubClients>();
        hubClients.Group(Arg.Any<string>()).Returns(clientProxy);
        hubClients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(clientProxy);
        _hubMock.Clients.Returns(hubClients);
        _releases.Current.Returns(new AgentReleaseManifestDto
        {
            SoftwareVersion = "1.0.0",
            ProtocolVersion = 2
        });
        _releases.IsAvailable.Returns(true);
        _updateRepo.ReserveAsync(
                Arg.Any<Server>(),
                Arg.Any<AgentReleaseManifestDto>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var server = call.ArgAt<Server>(0);
                return (new AgentUpdateRequest
                {
                    Id = server.Id + 100,
                    ServerId = server.Id,
                    Server = server,
                    TargetVersion = "1.0.0",
                    Status = AgentUpdateRequestStatus.WaitingForIdle,
                    IsActive = true
                }, true);
            });
        _updateRepo.TryQueueAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requestId = call.ArgAt<int>(0);
                var serverId = requestId - 100;
                var server = new Server { Id = serverId, Name = $"srv-{serverId}" };
                var request = new AgentUpdateRequest
                {
                    Id = requestId,
                    ServerId = serverId,
                    Server = server,
                    TargetVersion = "1.0.0",
                    Status = AgentUpdateRequestStatus.Queued,
                    IsActive = true
                };
                var task = new ServerTask
                {
                    Id = requestId + 100,
                    ServerId = serverId,
                    Operation = OperationKind.AgentSelfUpdate
                };
                return (request, task, 0);
            });
        _compatibility.Evaluate(Arg.Any<ServerDto>())
            .Returns(new AgentCompatibilityDto
            {
                Status = AgentCompatibilityStatus.UpdateRecommended
            });

        _sut = new AgentUpdateService(
            _hubMock, _taskService, _audit, _updateRepo, _releases, _compatibility,
            NullLogger<AgentUpdateService>.Instance,
            new AgentUpdateNotificationPublisher(
                Substitute.For<Aetheus.Back.Components.Notifications.IUserNotificationService>(),
                NullLogger<AgentUpdateNotificationPublisher>.Instance));
    }

    [Fact]
    public async Task QueueUpdateAsync_ServerExists_QueuesTaskAndAudits()
    {
        // Item #7: QueueUpdateAsync now resolves the server via FindServerAsync (it needs the
        // name for the TaskQueued broadcast). Setup must return a Server entity, not just a bool.
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>())
            .Returns(new Server { Id = 1, Name = "srv-1", Hostname = "h" });
        var result = await _sut.QueueUpdateAsync(
            1, "admin", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(101, result.RequestId);
        Assert.Equal(201, result.TaskId);
        await _updateRepo.Received(1).ReserveAsync(
            Arg.Is<Server>(server => server.Id == 1),
            Arg.Any<AgentReleaseManifestDto>(),
            "admin",
            Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync(Arg.Any<string>(), "Server", 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueueUpdateAsync_ServerNotFound_ThrowsNotFound()
    {
        _updateRepo.FindServerAsync(99, Arg.Any<CancellationToken>()).Returns((Server?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.QueueUpdateAsync(
            99, "admin", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task QueueUpdateAsync_AlreadyUpToDate_StillQueuesTheUpdate()
    {
        // Explicit per-server updates permit reinstalling a current agent for repair, while fleet
        // updates skip current versions.
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>())
            .Returns(new Server { Id = 1, Name = "srv-1", AgentVersion = "1.0.0" });
        _compatibility.Evaluate(Arg.Any<ServerDto>())
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.UpToDate });

        var result = await _sut.QueueUpdateAsync(
            1, "admin", TestContext.Current.CancellationToken);

        Assert.NotEqual(AgentUpdateQueueOutcome.AlreadyUpToDate, result.Outcome);
        await _updateRepo.Received(1).ReserveAsync(
            Arg.Is<Server>(server => server.Id == 1),
            Arg.Any<AgentReleaseManifestDto>(),
            "admin",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueueUpdateAsync_BeforeAnyPublishedAgentRelease_IsRefusedWithoutReserving()
    {
        // ADR-062: outside Development the release comes from the aetheus-agent pipeline only; until
        // one is adopted there is nothing to install, so the update is refused, not queued.
        _releases.IsAvailable.Returns(false);
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>())
            .Returns(new Server { Id = 1, Name = "srv-1" });

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.QueueUpdateAsync(
            1, "admin", TestContext.Current.CancellationToken));

        Assert.Contains("aetheus-agent", refusal.Message, StringComparison.Ordinal);
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task QueueUpdateAllAsync_BeforeAnyPublishedAgentRelease_IsRefusedWithoutReserving()
    {
        _releases.IsAvailable.Returns(false);
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new Server { Id = 1, Name = "srv-1", Status = ServerStatus.Online, AgentVersion = "0.9.0" }]);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.QueueUpdateAllAsync(
            null, "admin", TestContext.Current.CancellationToken));

        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task QueueUpdateAllAsync_EmptyList_ReturnsEmptyResponse()
    {
        var result = await _sut.QueueUpdateAllAsync(
            [], "admin", TestContext.Current.CancellationToken);

        Assert.Equal(0, result.QueuedCount);
    }

    [Fact]
    public async Task QueueUpdateAllAsync_WithServers_QueuesAll()
    {
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new Server { Id = 1, Name = "srv-1", Status = ServerStatus.Online, AgentVersion = "0.9.0" },
                new Server { Id = 2, Name = "srv-2", Status = ServerStatus.Online, AgentVersion = "0.9.0" }
            ]);

        var result = await _sut.QueueUpdateAllAsync(
            [1, 2], "admin", TestContext.Current.CancellationToken);

        Assert.Equal(2, result.QueuedCount);
        Assert.Equal(2, result.Results.Count);
        await _updateRepo.DidNotReceive().FindServerAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueueUpdateAllAsync_NullList_PassesNull()
    {
        _updateRepo.GetServersForAgentUpdateAsync(null, Arg.Any<CancellationToken>())
            .Returns([new Server { Id = 1, Name = "srv-1", Status = ServerStatus.Online, AgentVersion = "0.9.0" }]);

        var result = await _sut.QueueUpdateAllAsync(
            null, "admin", TestContext.Current.CancellationToken);

        Assert.Equal(1, result.QueuedCount);
    }

    [Fact]
    public async Task QueueUpdateAllAsync_UsesCentralCompatibilityToSkipUpToDateServer()
    {
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new Server
            {
                Id = 1,
                Name = "srv-1",
                Status = ServerStatus.Online,
                AgentVersion = "1.0.0",
                AgentProtocolVersion = 2,
                LastHeartbeat = DateTime.UtcNow
            }]);
        _compatibility.Evaluate(Arg.Any<ServerDto>())
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.UpToDate });

        var result = await _sut.QueueUpdateAllAsync(
            [1], "admin", TestContext.Current.CancellationToken);

        Assert.Equal(0, result.QueuedCount);
        Assert.Equal(1, result.AlreadyUpToDateCount);
        await _updateRepo.DidNotReceive().ReserveAsync(
            Arg.Any<Server>(),
            Arg.Any<AgentReleaseManifestDto>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    // Review point 3: without an adopted release the preview would show 0.0.0 and count every online
    // server as concerned; it is refused like the update itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewUpdateAllAsync_BeforeAnyPublishedAgentRelease_IsRefused(bool noAccessibleServer)
    {
        _releases.IsAvailable.Returns(false);
        _updateRepo.GetServersForCompatibilityAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new ServerDto { Id = 1, Status = ServerStatus.Online }]);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.PreviewUpdateAllAsync(
            noAccessibleServer ? [] : null, TestContext.Current.CancellationToken));

        Assert.Contains("aetheus-agent", refusal.Message, StringComparison.Ordinal);
        await _updateRepo.DidNotReceiveWithAnyArgs().GetServersForCompatibilityAsync(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PreviewUpdateAllAsync_ClassifiesFleetBeforeMutation()
    {
        _updateRepo.GetServersForCompatibilityAsync(
                Arg.Any<List<int>?>(),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ServerDto { Id = 1, Status = ServerStatus.Online },
                new ServerDto { Id = 2, Status = ServerStatus.Online },
                new ServerDto { Id = 3, Status = ServerStatus.Offline },
                new ServerDto { Id = 4, Status = ServerStatus.Online }
            ]);
        _compatibility.Evaluate(Arg.Is<ServerDto>(server => server.Id == 1))
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.UpToDate });
        _compatibility.Evaluate(Arg.Is<ServerDto>(server => server.Id == 2))
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.UpdateRequired });
        _compatibility.Evaluate(Arg.Is<ServerDto>(server => server.Id == 4))
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.UpdateRecommended });
        // A360-17: the preview asks for the whole fleet's active-task counts in ONE round trip now.
        // Servers with no active task are simply absent from the dictionary, which is what "not busy"
        // means here; the previous per-server COUNT made this cost grow with the fleet.
        _updateRepo.CountActiveNonUpdateTasksAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [2] = 2 });

        var result = await _sut.PreviewUpdateAllAsync(
            [1, 2, 3, 4],
            TestContext.Current.CancellationToken);

        Assert.Equal("1.0.0", result.TargetVersion);
        Assert.Equal(2, result.AffectedCount);
        Assert.Equal(1, result.AlreadyUpToDateCount);
        Assert.Equal(1, result.OfflineCount);
        Assert.Equal(1, result.IncompatibleCount);
        Assert.Equal(1, result.BusyCount);
        await _updateRepo.DidNotReceive().ReserveAsync(
            Arg.Any<Server>(),
            Arg.Any<AgentReleaseManifestDto>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    // ADR-062, amendment of 2026-12-16 (incident: agent 1.7.23 built with another scanner manifest than backend 1.7.39).
    private static readonly string OtherScannerManifest = new('e', 64);

    private void AdoptReleaseWithAnotherScannerManifest() =>
        _releases.Current.Returns(new AgentReleaseManifestDto
        {
            SoftwareVersion = "1.7.23",
            ProtocolVersion = 2,
            ScannerManifestSha256 = OtherScannerManifest,
            // On the adopted manifest a scanner manifest signature is a verified one (the catalog refuses any other).
            ScannerManifestSignature = new AgentReleaseSignatureDto { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" }
        });

    private static Server OnlineServer(int id) => new()
    {
        Id = id,
        Name = $"srv-{id}",
        Status = ServerStatus.Online,
        AgentVersion = "1.7.22",
        AgentProtocolVersion = 2,
        LastHeartbeat = DateTime.UtcNow
    };

    [Fact]
    public async Task QueueUpdateAsync_ToAReleaseBuiltWithAnotherScannerManifest_IsRefusedNamingBothManifests()
    {
        AdoptReleaseWithAnotherScannerManifest();
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(OnlineServer(1));

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.QueueUpdateAsync(
            1, "admin", TestContext.Current.CancellationToken));

        Assert.Contains("1.7.23", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(OtherScannerManifest, refusal.Message, StringComparison.Ordinal);
        Assert.Contains(ScannerManifestCatalog.Sha256, refusal.Message, StringComparison.Ordinal);
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task QueueUpdateAllAsync_ToAReleaseBuiltWithAnotherScannerManifest_SkipsEveryServer()
    {
        AdoptReleaseWithAnotherScannerManifest();
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([OnlineServer(1), OnlineServer(2)]);

        var result = await _sut.QueueUpdateAllAsync([1, 2], "admin", TestContext.Current.CancellationToken);

        Assert.Equal(0, result.QueuedCount);
        Assert.Equal(2, result.ScannerManifestIncompatibleCount);
        Assert.All(result.Results, item => Assert.Equal(AgentUpdateQueueOutcome.ScannerManifestIncompatible, item.Outcome));
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    /// <summary>A runner the policy reports as scanner manifest incompatible (release with an unknown scanner manifest)
    /// is skipped by the sweep, the other servers are still updated.</summary>
    [Fact]
    public async Task QueueUpdateAllAsync_SkipsAServerThePolicyReportsScannerManifestIncompatible()
    {
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([OnlineServer(1), OnlineServer(2)]);
        _compatibility.Evaluate(Arg.Is<ServerDto>(server => server.Id == 1))
            .Returns(new AgentCompatibilityDto
            {
                Status = AgentCompatibilityStatus.ScannerManifestIncompatible,
                Reason = AgentCompatibilityReason.ScannerManifestUnknown
            });

        var result = await _sut.QueueUpdateAllAsync([1, 2], "admin", TestContext.Current.CancellationToken);

        Assert.Equal([2], result.ServerIds);
        Assert.Equal(1, result.ScannerManifestIncompatibleCount);
        Assert.Equal(AgentUpdateQueueOutcome.ScannerManifestIncompatible, result.Results.Single(item => item.ServerId == 1).Outcome);
        await _updateRepo.DidNotReceive().ReserveAsync(
            Arg.Is<Server>(server => server.Id == 1), Arg.Any<AgentReleaseManifestDto>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreviewUpdateAllAsync_CountsTheScannerManifestIncompatibleServers_OutsideTheAffectedOnes()
    {
        _updateRepo.GetServersForCompatibilityAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new ServerDto { Id = 1, Status = ServerStatus.Online }, new ServerDto { Id = 2, Status = ServerStatus.Online }]);
        _compatibility.Evaluate(Arg.Is<ServerDto>(server => server.Id == 1))
            .Returns(new AgentCompatibilityDto { Status = AgentCompatibilityStatus.ScannerManifestIncompatible });
        _updateRepo.CountActiveNonUpdateTasksAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int>());

        var result = await _sut.PreviewUpdateAllAsync([1, 2], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.AffectedCount);
        Assert.Equal(1, result.ScannerManifestIncompatibleCount);
    }

    // Fix of the 2026-12-16 verification: refusing needs no trust. A release whose archives are signed but whose digest is
    // not (the first release after the amendment, signed by runners on 1.7.24) is refused when that declared digest is
    // not this backend's, on every path; only an absent digest, or this backend's declared unsigned, is the transition
    // exception, allowed one server at a time with a warning the API response and the audit line carry.
    private void AdoptSignedReleaseDeclaringUnsigned(string? declared) =>
        _releases.Current.Returns(new AgentReleaseManifestDto
        {
            SoftwareVersion = "1.7.25",
            ProtocolVersion = 2,
            Archives =
            [
                new AgentReleaseArchiveDto
                {
                    Platform = "linux", Architecture = "x64", FileName = "a.tar.gz", SizeBytes = 1, Sha256 = new string('a', 64),
                    Signature = new AgentReleaseSignatureDto { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" }
                }
            ],
            ScannerManifestSha256 = declared
        });

    private static Server LinuxServerAcceptingCapabilities(int id)
    {
        var server = OnlineServer(id);
        server.OsType = OsType.Linux;
        server.AgentCapabilitiesJson = $"[\"{AgentCapabilities.SelfUpdate}\",\"{AgentCapabilities.EnableCapabilitiesOnUpdate}\"]";
        return server;
    }

    [Fact]
    public async Task QueueUpdateAsync_ADeclaredButUnsignedDigestThatDiffers_IsRefusedNamingIt()
    {
        AdoptSignedReleaseDeclaringUnsigned(OtherScannerManifest);
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(OnlineServer(1));

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.QueueUpdateAsync(
            1, "admin", TestContext.Current.CancellationToken));

        Assert.Contains(OtherScannerManifest, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("declared, not signed", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(ScannerManifestCatalog.Sha256, refusal.Message, StringComparison.Ordinal);
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task QueueUpdateWithCapabilitiesAsync_ADeclaredButUnsignedDigestThatDiffers_IsRefused()
    {
        AdoptSignedReleaseDeclaringUnsigned(OtherScannerManifest);
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(LinuxServerAcceptingCapabilities(1));

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.QueueUpdateWithCapabilitiesAsync(
            1, "admin", [AgentEnableableCapabilities.PatchManage], TestContext.Current.CancellationToken));

        Assert.Contains(OtherScannerManifest, refusal.Message, StringComparison.Ordinal);
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(
            default!, default!, default!, TestContext.Current.CancellationToken, default);
    }

    [Fact]
    public async Task QueueUpdateAllAndPreview_ADeclaredButUnsignedDigestThatDiffers_SkipEveryServer()
    {
        AdoptSignedReleaseDeclaringUnsigned(OtherScannerManifest);
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([OnlineServer(1), OnlineServer(2)]);
        _updateRepo.GetServersForCompatibilityAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new ServerDto { Id = 1, Status = ServerStatus.Online }, new ServerDto { Id = 2, Status = ServerStatus.Online }]);
        _updateRepo.CountActiveNonUpdateTasksAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int>());

        var result = await _sut.QueueUpdateAllAsync([1, 2], "admin", TestContext.Current.CancellationToken);
        var preview = await _sut.PreviewUpdateAllAsync([1, 2], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.QueuedCount);
        Assert.Equal(2, result.ScannerManifestIncompatibleCount);
        Assert.Equal(0, preview.AffectedCount);
        Assert.Equal(2, preview.ScannerManifestIncompatibleCount);
        await _updateRepo.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default!, default!, TestContext.Current.CancellationToken);
        await _audit.Received(1).LogAsync(
            "AgentSelfUpdateAll", "Server", null, Arg.Is<string>(text => text.Contains(OtherScannerManifest)), Arg.Any<CancellationToken>());
    }

    /// <summary>ADR-062 point 5: a release whose scanner manifest is unknown is never installed by the sweep on a pipeline
    /// runner, whatever the reason the runner is outdated (here UpdateRequired, which the policy reports before it looks at
    /// the manifest); a server that runs no scanner step is still updated.</summary>
    [Fact]
    public async Task QueueUpdateAllAndPreview_AnUnknownScannerManifest_HoldsBackAnUpdateRequiredRunnerButNotOtherServers()
    {
        AdoptSignedReleaseDeclaringUnsigned(null);
        var runner = OnlineServer(1);
        runner.PipelineRunnerEnabled = true;
        var plain = OnlineServer(2);
        _compatibility.Evaluate(Arg.Any<ServerDto>())
            .Returns(new AgentCompatibilityDto
            {
                Status = AgentCompatibilityStatus.UpdateRequired,
                Reason = AgentCompatibilityReason.UnsupportedProtocol
            });
        _updateRepo.GetServersForAgentUpdateAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([runner, plain]);
        _updateRepo.GetServersForCompatibilityAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([
                new ServerDto { Id = 1, Status = ServerStatus.Online, PipelineRunnerEnabled = true },
                new ServerDto { Id = 2, Status = ServerStatus.Online }]);
        _updateRepo.CountActiveNonUpdateTasksAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int>());

        var result = await _sut.QueueUpdateAllAsync([1, 2], "admin", TestContext.Current.CancellationToken);
        var preview = await _sut.PreviewUpdateAllAsync([1, 2], TestContext.Current.CancellationToken);

        Assert.Equal([2], result.ServerIds);
        Assert.Equal(1, result.ScannerManifestIncompatibleCount);
        Assert.Equal(AgentUpdateQueueOutcome.ScannerManifestIncompatible, result.Results.Single(item => item.ServerId == 1).Outcome);
        Assert.Equal(1, preview.AffectedCount);
        Assert.Equal(1, preview.IncompatibleCount);
        Assert.Equal(1, preview.ScannerManifestIncompatibleCount);
    }

    /// <summary>The transition exception: this backend's digest declared without signature, or no digest at all, is
    /// allowed for one server, and the API response and the audit line say why it may still break the scanners.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueUpdateAsync_TheTransitionException_IsAllowed_WithAServerSideWarning(bool declaresBackends)
    {
        AdoptSignedReleaseDeclaringUnsigned(declaresBackends ? ScannerManifestCatalog.Sha256 : null);
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(OnlineServer(1));

        var response = await _sut.QueueUpdateAsync(1, "admin", TestContext.Current.CancellationToken);

        Assert.Equal(AgentUpdateQueueOutcome.Queued, response.Outcome);
        Assert.NotNull(response.ScannerManifestWarning);
        Assert.Contains(declaresBackends ? $"declared {ScannerManifestCatalog.Sha256}, not signed" : "none declared",
            response.ScannerManifestWarning, StringComparison.Ordinal);
        Assert.Contains($"this backend runs {ScannerManifestCatalog.Sha256}", response.ScannerManifestWarning, StringComparison.Ordinal);
        await _audit.Received(1).LogAsync(
            "AgentUpdateReserved", "Server", 1, Arg.Is<string>(text => text.Contains(response.ScannerManifestWarning)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueueUpdateAsync_AReleaseAttestingThisBackendsManifest_CarriesNoWarning()
    {
        _releases.Current.Returns(new AgentReleaseManifestDto
        {
            SoftwareVersion = "1.7.25",
            ProtocolVersion = 2,
            ScannerManifestSha256 = ScannerManifestCatalog.Sha256,
            ScannerManifestSignature = new AgentReleaseSignatureDto { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" }
        });
        _updateRepo.FindServerAsync(1, Arg.Any<CancellationToken>()).Returns(OnlineServer(1));

        var response = await _sut.QueueUpdateAsync(1, "admin", TestContext.Current.CancellationToken);

        Assert.Null(response.ScannerManifestWarning);
    }
}
