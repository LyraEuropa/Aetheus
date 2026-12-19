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
/// Lot L1c: GET api/servers/{id} returned <c>"agentConfiguration": null</c> for every agent, because nothing carried it
/// from the heartbeat to the server row. The configuration a heartbeat reports is now stored and read back on the
/// server detail; a heartbeat without it (an older agent) keeps the stored value.
/// </summary>
public sealed class ServerHeartbeatAgentConfigurationTests
{
    private readonly IServerRepository _repo = Substitute.For<IServerRepository>();
    private readonly Server _server = new() { Id = 5, Name = "vps-5", Hostname = "vps-5" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero));

    private static readonly AgentConfigurationDto Reported = new()
    {
        ServerUrl = "https://aetheus.example.org",
        WorkDirectory = "/var/lib/aetheus-agent",
        RunAsUser = "aetheus-agent",
        PostureVersion = "7",
        HeartbeatIntervalSeconds = 30,
        MemoryLimits = new AgentMemoryLimitsDto
        {
            CgroupPath = "/system.slice/aetheus-agent.service",
            MemoryMax = "8589934592",
            MemoryHigh = "6871947673",
            MemorySwapMax = "max",
            RecordedMemoryMax = "8G"
        }
    };

    public ServerHeartbeatAgentConfigurationTests()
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

    private Task HeartbeatAsync(AgentConfigurationDto? configuration) =>
        Service().ProcessHeartbeatAsync(_server.Id, new ServerHeartbeatDto
        {
            AgentVersion = "1.7.15",
            AgentConfiguration = configuration
        }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ReportedConfiguration_IsStored_AndReturnedByTheServerDetail()
    {
        await HeartbeatAsync(Reported);

        Assert.NotNull(_server.AgentConfigurationJson);
        var detail = await Service().GetServerDetailAsync(_server.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(detail);
        Assert.Equal(Reported.MemoryLimits, detail.AgentConfiguration?.MemoryLimits);
        Assert.Equal(Reported with { MemoryLimits = null }, detail.AgentConfiguration! with { MemoryLimits = null });
    }

    [Fact]
    public async Task HeartbeatWithoutConfiguration_KeepsTheStoredOne()
    {
        await HeartbeatAsync(Reported);
        var stored = _server.AgentConfigurationJson;

        await HeartbeatAsync(null);

        Assert.Equal(stored, _server.AgentConfigurationJson);
    }

    [Fact]
    public async Task ChangedLimits_ReplaceTheStoredConfiguration()
    {
        await HeartbeatAsync(Reported);
        await HeartbeatAsync(Reported with { MemoryLimits = Reported.MemoryLimits! with { MemoryMax = "max" } });

        Assert.Equal("max", AgentConfigurationRecorder.Read(_server.AgentConfigurationJson)?.MemoryLimits?.MemoryMax);
    }

    [Theory]
    [InlineData("8589934592", "8G", true)]
    [InlineData("max", "infinity", true)]
    [InlineData("max", "40%", true)]
    [InlineData("lots", null, false)]
    [InlineData("max", "8G; reboot", false)]
    public void MemoryLimits_AcceptOnlyKernelAndSystemdValues(string cgroupValue, string? recordedValue, bool valid)
    {
        var limits = new AgentMemoryLimitsDto { MemoryMax = cgroupValue, RecordedMemoryMax = recordedValue };

        Assert.Equal(valid, System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            limits, new System.ComponentModel.DataAnnotations.ValidationContext(limits), null, validateAllProperties: true));
    }

    [Fact]
    public void ServerNeverReported_OrUnreadableValue_HasNoConfiguration()
    {
        Assert.Null(AgentConfigurationRecorder.Read(null));
        Assert.Null(AgentConfigurationRecorder.Read("{not json"));
    }
}
