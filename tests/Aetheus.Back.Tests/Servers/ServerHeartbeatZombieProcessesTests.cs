// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// O-37: the zombie report of a heartbeat is stored on the server row and read back on the server detail, with the last
/// report that held any zombie kept once they are gone; a heartbeat without a report (Windows, an older agent) keeps
/// the stored value.
/// </summary>
public sealed class ServerHeartbeatZombieProcessesTests
{
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly Server _server = new() { Id = 7, Name = "vps-7", Hostname = "vps-7" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));

    private static readonly ZombieProcessReportDto WithZombie = new()
    {
        Count = 3,
        Samples =
        [
            new ZombieProcessSampleDto
            {
                Pid = 901,
                ParentPid = 900,
                Command = "sh",
                ParentCommand = "containerd-shim",
                Cgroup = "/system.slice/docker-abc123.scope",
                ParentCgroup = "/system.slice/containerd.service",
                UnreapedForSeconds = 90
            }
        ]
    };

    public ServerHeartbeatZombieProcessesTests()
    {
        _repo.FindServerAsync(_server.Id, Arg.Any<CancellationToken>()).Returns(_server);
        _repo.GetServerDetailAsync(_server.Id, Arg.Any<CancellationToken>()).Returns(_server);
    }

    private ServerService Service()
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        return new ServerService(_repo, Substitute.For<IServerHeartbeatRepository>(), hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), _time, Substitute.For<IDbTransactionScope>());
    }

    private Task HeartbeatAsync(ZombieProcessReportDto? report) =>
        Service().ProcessHeartbeatAsync(_server.Id, new ServerHeartbeatDto
        {
            AgentVersion = "1.7.20",
            ZombieProcesses = report
        }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ReportedZombies_AreStored_AndReturnedByTheServerDetail()
    {
        await HeartbeatAsync(WithZombie);

        var detail = await Service().GetServerDetailAsync(_server.Id, TestContext.Current.CancellationToken);
        var status = detail?.ZombieProcesses;
        Assert.NotNull(status);
        Assert.Equal(3, status.Latest.Count);
        Assert.Equal(WithZombie.Samples, status.Latest.Samples);
        Assert.Equal(WithZombie.Samples, status.LastSeen?.Samples);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, status.LastSeenAtUtc);
    }

    [Fact]
    public async Task ZombiesGone_LatestIsEmpty_ButTheLastSeenReportIsKept()
    {
        await HeartbeatAsync(WithZombie);
        var seenAt = _time.GetUtcNow().UtcDateTime;
        _time.Advance(TimeSpan.FromMinutes(5));

        await HeartbeatAsync(new ZombieProcessReportDto());

        var status = ZombieProcessRecorder.Read(_server.ZombieProcessesJson);
        Assert.NotNull(status);
        Assert.Equal(0, status.Latest.Count);
        Assert.Equal(901, Assert.Single(status.LastSeen!.Samples).Pid);
        Assert.Equal(seenAt, status.LastSeenAtUtc);
    }

    [Fact]
    public async Task HeartbeatWithoutReport_KeepsTheStoredStatus()
    {
        await HeartbeatAsync(WithZombie);
        var stored = _server.ZombieProcessesJson;

        await HeartbeatAsync(null);

        Assert.Equal(stored, _server.ZombieProcessesJson);
    }

    [Fact]
    public async Task HostNeverHadZombies_StoresAnEmptyStatus_AndAnUnchangedOneIsNotRewritten()
    {
        await HeartbeatAsync(new ZombieProcessReportDto());
        var stored = _server.ZombieProcessesJson;
        _time.Advance(TimeSpan.FromMinutes(1));
        await HeartbeatAsync(new ZombieProcessReportDto());

        Assert.Same(stored, _server.ZombieProcessesJson);
        var status = ZombieProcessRecorder.Read(stored);
        Assert.Null(status?.LastSeen);
        Assert.Null(status?.LastSeenAtUtc);
    }

    [Theory]
    [InlineData("""{"count":2,"samples":null}""")]
    [InlineData("""{"count":2,"samples":[null,{"pid":901,"parentPid":900}]}""")]
    public async Task ReportWithNullSamples_IsStoredWithoutTheNulls(string reportJson)
    {
        var report = System.Text.Json.JsonSerializer.Deserialize<ZombieProcessReportDto>(reportJson, System.Text.Json.JsonSerializerOptions.Web);

        await HeartbeatAsync(report);

        var status = ZombieProcessRecorder.Read(_server.ZombieProcessesJson);
        Assert.NotNull(status);
        Assert.Equal(2, status.Latest.Count);
        Assert.All(status.Latest.Samples, sample => Assert.NotNull(sample));
        Assert.All(status.LastSeen!.Samples, sample => Assert.NotNull(sample));
        Assert.DoesNotContain("[null", _server.ZombieProcessesJson, StringComparison.Ordinal);
    }

    [Fact]
    public void StoredValueWithNullParts_ReadsAsAnEmptyReport()
    {
        var status = ZombieProcessRecorder.Read(
            """{"Latest":null,"LastSeen":{"Count":1,"Samples":null},"LastSeenAtUtc":null}""");

        Assert.NotNull(status);
        Assert.Equal(0, status.Latest.Count);
        Assert.Empty(status.Latest.Samples);
        Assert.Empty(status.LastSeen!.Samples);
    }

    [Fact]
    public void ServerNeverReported_OrUnreadableValue_HasNoStatus()
    {
        Assert.Null(ZombieProcessRecorder.Read(null));
        Assert.Null(ZombieProcessRecorder.Read("{not json"));
    }

    [Fact]
    public void Report_RejectsMoreSamplesThanTheBound()
    {
        var report = new ZombieProcessReportDto
        {
            Count = ZombieProcessReportDto.MaxSamples + 1,
            Samples = [.. Enumerable.Range(1, ZombieProcessReportDto.MaxSamples + 1).Select(pid => new ZombieProcessSampleDto { Pid = pid })]
        };

        Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            report, new System.ComponentModel.DataAnnotations.ValidationContext(report), null, validateAllProperties: true));
    }
}
