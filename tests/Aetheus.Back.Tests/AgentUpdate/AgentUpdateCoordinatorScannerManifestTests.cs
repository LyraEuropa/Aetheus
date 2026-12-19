// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.AgentUpdate;

/// <summary>
/// ADR-062, amendment of 2026-12-16: an update request reserved while its server was busy is judged again when the
/// coordinator creates its task. The gate of the update actions ran when the request was reserved; the backend may have
/// been redeployed with another scanner manifest since, and the agent would then install a release that can run no
/// scanner step for it.
/// </summary>
public sealed class AgentUpdateCoordinatorScannerManifestTests : IDisposable
{
    private const string TargetVersion = "1.7.25";
    private static readonly string OtherScannerManifest = new('e', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly AppDbContext _db;
    private readonly IAgentReleaseCatalog _catalog = Substitute.For<IAgentReleaseCatalog>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly AgentUpdateCoordinatorService _coordinator;

    public AgentUpdateCoordinatorScannerManifestTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        _db = new AppDbContext(options, _clock);
        var hub = Substitute.For<IHubContext<ServerHub>>();
        var hubClients = Substitute.For<IHubClients>();
        hubClients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(Substitute.For<IClientProxy>());
        hub.Clients.Returns(hubClients);
        var services = new ServiceCollection()
            .AddSingleton<IAgentReleaseCatalog>(_catalog)
            .AddSingleton(_audit)
            .AddSingleton(Substitute.For<ITaskService>())
            .AddSingleton(Substitute.For<IUnexecutableTaskRefuser>())
            .AddSingleton(new AgentUpdateNotificationPublisher(
                Substitute.For<IUserNotificationService>(),
                NullLogger<AgentUpdateNotificationPublisher>.Instance))
            .AddScoped<IAgentUpdateRepository>(_ => new AgentUpdateRepository(_db, _clock))
            .BuildServiceProvider();
        _coordinator = new AgentUpdateCoordinatorService(
            services.GetRequiredService<IServiceScopeFactory>(),
            hub,
            _clock,
            NullLogger<AgentUpdateCoordinatorService>.Instance,
            Substitute.For<IPostgresLeaderLease>());
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentReleaseManifestDto Release(string? scannerManifest, bool signed) => new()
    {
        SoftwareVersion = TargetVersion,
        ProtocolVersion = AgentProtocol.CurrentVersion,
        MinimumSupportedProtocol = AgentProtocol.CurrentVersion,
        MaximumSupportedProtocol = AgentProtocol.CurrentVersion,
        ScannerManifestSha256 = scannerManifest,
        ScannerManifestSignature = signed && scannerManifest is not null
            ? new AgentReleaseSignatureDto { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" }
            : null
    };

    private async Task<AgentUpdateRequest> SeedWaitingRequestAsync(string targetVersion = TargetVersion)
    {
        var server = new Server
        {
            Id = 1,
            Name = "runner",
            Hostname = "runner",
            AgentVersion = "1.7.22",
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentUpdateReserved = true,
            AgentUpdateReservedAt = Now.UtcDateTime
        };
        var request = new AgentUpdateRequest
        {
            Id = 10,
            ServerId = 1,
            Server = server,
            TargetVersion = targetVersion,
            ObservedVersion = "1.7.22",
            RequestedBy = "test",
            RequestedAt = Now.UtcDateTime,
            Status = AgentUpdateRequestStatus.WaitingForIdle,
            IsActive = true,
            ExpectedCapabilitiesJson = "[]"
        };
        _db.Servers.Add(server);
        _db.AgentUpdateRequests.Add(request);
        await _db.SaveChangesAsync(Ct);
        return request;
    }

    [Fact]
    public async Task AWaitingRequest_WhoseReleaseNowDiffersFromTheBackendsScannerManifest_IsFailedInsteadOfQueued()
    {
        _catalog.Current.Returns(Release(OtherScannerManifest, signed: true));
        var request = await SeedWaitingRequestAsync();

        await _coordinator.CoordinateAsync(Ct);

        var stored = await _db.AgentUpdateRequests.Include(item => item.Server).SingleAsync(Ct);
        Assert.False(stored.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Failed, stored.Status);
        Assert.Equal("scanner-manifest-incompatible", stored.FailureCode);
        Assert.Contains(OtherScannerManifest, stored.FailureDiagnostic, StringComparison.Ordinal);
        Assert.Contains(ScannerManifestCatalog.Sha256, stored.FailureDiagnostic, StringComparison.Ordinal);
        Assert.Null(stored.TaskId);
        Assert.Empty(_db.Tasks);
        Assert.False(stored.Server.AgentUpdateReserved);
        Assert.Equal(request.Id, stored.Id);
        await _audit.Received(1).LogAsync(
            "AgentUpdateRefusedScannerManifest", "Server", 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AWaitingRequest_WhoseReleaseMatchesTheBackendsScannerManifest_IsStillQueued()
    {
        _catalog.Current.Returns(Release(ScannerManifestCatalog.Sha256, signed: true));
        await SeedWaitingRequestAsync();

        await _coordinator.CoordinateAsync(Ct);

        var stored = await _db.AgentUpdateRequests.SingleAsync(Ct);
        Assert.True(stored.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Queued, stored.Status);
        Assert.Single(_db.Tasks);
    }

    [Fact]
    public async Task AWaitingRequest_ForAnotherVersionThanTheRefusedRelease_IsLeftToTheNormalQueueing()
    {
        _catalog.Current.Returns(Release(OtherScannerManifest, signed: true));
        await SeedWaitingRequestAsync(targetVersion: "1.7.20");

        await _coordinator.CoordinateAsync(Ct);

        var stored = await _db.AgentUpdateRequests.SingleAsync(Ct);
        Assert.Null(stored.FailureCode);
        Assert.Equal(AgentUpdateRequestStatus.Queued, stored.Status);
    }
}
