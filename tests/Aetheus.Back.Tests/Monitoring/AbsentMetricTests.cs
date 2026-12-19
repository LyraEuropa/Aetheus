// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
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

namespace Aetheus.Back.Tests.Monitoring;

/// <summary>
/// Recette R-21: a figure the agent could not read travels, is stored and is shown as absent (null), never
/// as the 0 it used to be reported as; an older agent that still sends plain numbers keeps working.
/// </summary>
public sealed class AbsentMetricTests
{
    private static readonly JsonSerializerOptions AgentJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void AnOldAgentHeartbeatWithPlainNumbers_IsStillAccepted()
    {
        const string body = """{"cpuPercent":12.5,"memoryUsedMb":2048,"memoryTotalMb":8192,"disks":[]}""";

        var heartbeat = JsonSerializer.Deserialize<ServerHeartbeatDto>(body, AgentJson)!;

        Assert.Equal(12.5, heartbeat.CpuPercent);
        Assert.Equal(2048, heartbeat.MemoryUsedMb);
        Assert.Equal(8192, heartbeat.MemoryTotalMb);
    }

    [Fact]
    public void AnAbsentFigure_IsNotWrittenByTheAgent_SoAnOlderBackendReadsItsDefaultInsteadOfFailingOnANull()
    {
        var json = JsonSerializer.Serialize(new ServerHeartbeatDto { MemoryTotalMb = 8192 }, AgentJson);

        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("cpuPercent", out _));
        Assert.False(document.RootElement.TryGetProperty("memoryUsedMb", out _));
        Assert.Equal(8192, document.RootElement.GetProperty("memoryTotalMb").GetDouble());
    }

    [Fact]
    public void ARealZeroIsWritten_AndReadBackAsZero()
    {
        var json = JsonSerializer.Serialize(new ServerHeartbeatDto { CpuPercent = 0 }, AgentJson);

        Assert.Equal(0d, JsonSerializer.Deserialize<ServerHeartbeatDto>(json, AgentJson)!.CpuPercent);
    }

    [Fact]
    public void TheMetricPointOfAHeartbeatWithAbsentFigures_HasNoValueForThem()
    {
        var metric = ServerMetricDto.FromHeartbeat(
            new ServerHeartbeatDto { MemoryTotalMb = 8192 }, 3, new DateTime(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc));

        Assert.Null(metric.CpuPercent);
        Assert.Null(metric.MemoryUsedMb);
        Assert.Equal(8192d, metric.MemoryTotalMb);
        Assert.Null(metric.DiskUsedGb); // no disk listed: no disk size, not a 0 Go disk
        Assert.Null(metric.DiskTotalGb);
    }

    [Fact]
    public void MeasuredTotals_AreNullWithoutDisk_AndTheSumOtherwise()
    {
        Assert.Null(DiskInfoDto.MeasuredTotals([]));
        Assert.Equal(
            (50d, 100d),
            DiskInfoDto.MeasuredTotals([new DiskInfoDto { MountPoint = "/", UsedGb = 50, TotalGb = 100, DeviceId = "a" }]));
    }

    [Fact]
    public async Task AHeartbeatWithAbsentFigures_IsStoredAsNullColumns()
    {
        var heartbeats = Substitute.For<IServerHeartbeatRepository>();
        ServerMetric? stored = null;
        await heartbeats.AddMetricAsync(Arg.Do<ServerMetric>(metric => stored = metric), Arg.Any<CancellationToken>());
        var server = new Server { Id = 7, Name = "web-1", Hostname = "web-1" };
        var repo = Substitute.For<IServerRepository>();
        repo.FindServerAsync(7, Arg.Any<CancellationToken>()).Returns(server);
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        var confirmation = Substitute.For<IAgentUpdateConfirmationService>();
        confirmation.ProcessHeartbeatAsync(7, Arg.Any<ServerHeartbeatDto>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var service = new ServerService(repo, heartbeats, hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()),
            new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero)),
            Substitute.For<IDbTransactionScope>(),
            updateConfirmation: confirmation, domainEvents: Substitute.For<IDomainEventDispatcher>());

        await service.ProcessHeartbeatAsync(
            7, new ServerHeartbeatDto { AgentVersion = "1.8.0", MemoryTotalMb = 8192 }, TestContext.Current.CancellationToken);

        Assert.NotNull(stored);
        Assert.Null(stored.CpuPercent);
        Assert.Null(stored.MemoryUsedMb);
        Assert.Equal(8192d, stored.MemoryTotalMb);
        Assert.Null(stored.DiskUsedGb);
        Assert.Null(stored.DiskTotalGb);
    }

    [Fact]
    public void TheStoredRowAndItsApiContract_KeepAbsentFiguresAbsentBothWays()
    {
        var row = new ServerMetric { ServerId = 3, CpuPercent = null, MemoryUsedMb = null, MemoryTotalMb = 4096 };

        var dto = Aetheus.Back.Components.Shared.ServerMetricMapper.ToDto(row);
        var back = Aetheus.Back.Components.Shared.ServerMetricMapper.ToEntity(dto);

        Assert.Null(dto.CpuPercent);
        Assert.Null(dto.MemoryUsedMb);
        Assert.Equal(4096d, dto.MemoryTotalMb);
        Assert.Null(back.CpuPercent);
        Assert.Null(back.DiskTotalGb);
    }
}
