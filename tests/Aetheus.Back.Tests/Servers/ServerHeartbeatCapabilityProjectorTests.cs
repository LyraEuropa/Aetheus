// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Tests.Servers;

/// <summary>Capability flags self-heal from every heartbeat: sudoers grants only from an authoritative
/// inventory, the rest (port observation, Docker, TLS, pipeline runner gate) from the beat itself.</summary>
public sealed class ServerHeartbeatCapabilityProjectorTests
{
    [Fact]
    public void Capabilities_AreStoredDistinctAndSorted()
    {
        var server = new Server();

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto
        {
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilities = ["b", " ", "a", "b"],
        });

        Assert.Equal(AgentProtocol.CurrentVersion, server.AgentProtocolVersion);
        Assert.Equal("[\"a\",\"b\"]", server.AgentCapabilitiesJson);
    }

    [Fact]
    public void NonAuthoritativeInventory_KeepsTheGrantFlags()
    {
        var server = new Server { PackageManagementAvailable = true, MailSetupAvailable = true };

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto { SudoersInventoryAvailable = null });

        Assert.True(server.PackageManagementAvailable);
        Assert.True(server.MailSetupAvailable);
    }

    [Fact]
    public void AuthoritativeInventory_DerivesEachGrantFlag()
    {
        var server = new Server { MailSetupAvailable = true };

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto
        {
            SudoersInventoryAvailable = true,
            AgentCapabilities = [AgentCapabilities.Deployment],
            SudoersHashes = new() { ["aetheus-package"] = "h1", ["aetheus-firewall"] = "h2" },
        });

        Assert.True(server.PackageManagementAvailable);
        Assert.True(server.DeploymentTargetAvailable);
        Assert.True(server.FirewallManagementAvailable);
        Assert.False(server.MailSetupAvailable);
        Assert.False(server.TeamspeakSetupAvailable);
        Assert.False(server.PatchManagementAvailable);
    }

    [Fact]
    public void PortObservationDockerAndTls_FollowTheBeatBothWays()
    {
        var server = new Server();
        var on = new ServerHeartbeatDto
        {
            AgentCapabilities = [AgentCapabilities.PortObservation],
            DockerAvailable = true,
            InsecureTls = true,
        };

        ServerHeartbeatCapabilityProjector.Apply(server, on);
        Assert.True(server.PortObservationAvailable);
        Assert.True(server.DockerAvailable);
        Assert.True(server.InsecureTls);

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto());
        Assert.False(server.PortObservationAvailable);
        Assert.False(server.DockerAvailable);
        Assert.False(server.InsecureTls);
    }

    [Fact]
    public void EligibleRunner_StaysEnabled()
    {
        var server = new Server { PipelineRunnerEnabled = true };

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto
        {
            PipelineRunnerAvailable = true,
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilities = [AgentCapabilities.PipelineBuild],
        });

        Assert.True(server.PipelineRunnerEnabled);
    }

    [Theory]
    [InlineData(false, AgentProtocol.CurrentVersion, true)]
    [InlineData(true, null, true)]
    [InlineData(true, AgentProtocol.CurrentVersion + 1, true)]
    [InlineData(true, AgentProtocol.CurrentVersion, false)]
    public void IneligibleRunner_IsDisabled(bool runnerAvailable, int? protocol, bool buildCapability)
    {
        var server = new Server { PipelineRunnerEnabled = true };

        ServerHeartbeatCapabilityProjector.Apply(server, new ServerHeartbeatDto
        {
            PipelineRunnerAvailable = runnerAvailable,
            AgentProtocolVersion = protocol,
            AgentCapabilities = buildCapability ? [AgentCapabilities.PipelineBuild] : [],
        });

        Assert.False(server.PipelineRunnerEnabled);
        Assert.True(server.PipelineRunnerAutoDisabled);
    }

    private static ServerHeartbeatDto RunnerBeat(bool? runnerAvailable) => new()
    {
        PipelineRunnerAvailable = runnerAvailable,
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        // What the agent sends: pipeline.build is withheld while the runner probe is not known true.
        AgentCapabilities = runnerAvailable == true ? [AgentCapabilities.PipelineBuild] : [],
    };

    [Fact]
    public void ProbeInFlight_NullBeat_KeepsAnEnabledRunnerEnabled()
    {
        var server = new Server { PipelineRunnerEnabled = true };

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(null));

        Assert.True(server.PipelineRunnerEnabled);
        Assert.False(server.PipelineRunnerAutoDisabled);
    }

    [Fact]
    public void ProbeInFlight_NullBeat_WithUnsupportedProtocol_StillDisables()
    {
        var server = new Server { PipelineRunnerEnabled = true };

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(null) with { AgentProtocolVersion = null });

        Assert.False(server.PipelineRunnerEnabled);
        Assert.True(server.PipelineRunnerAutoDisabled);
    }

    [Fact]
    public void AutoDisabledRunner_IsReEnabledByTheNextEligibleBeat()
    {
        var server = new Server { PipelineRunnerEnabled = true };

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(false));
        Assert.False(server.PipelineRunnerEnabled);
        Assert.True(server.PipelineRunnerAutoDisabled);

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(null));
        Assert.False(server.PipelineRunnerEnabled);
        Assert.True(server.PipelineRunnerAutoDisabled);

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(true));
        Assert.True(server.PipelineRunnerEnabled);
        Assert.False(server.PipelineRunnerAutoDisabled);
    }

    [Fact]
    public void AdminDisabledRunner_StaysDisabledThroughEligibleBeats()
    {
        // An admin disable (or a row disabled before the automatic marker existed) carries no automatic marker.
        var server = new Server { PipelineRunnerEnabled = false, PipelineRunnerAutoDisabled = false };

        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(true));
        ServerHeartbeatCapabilityProjector.Apply(server, RunnerBeat(true));

        Assert.False(server.PipelineRunnerEnabled);
        Assert.False(server.PipelineRunnerAutoDisabled);
    }

    [Theory]
    [InlineData(null, AgentProtocol.CurrentVersion, false, "Unknown")]
    [InlineData(false, AgentProtocol.CurrentVersion, true, "Ineligible")]
    [InlineData(true, AgentProtocol.CurrentVersion, false, "Ineligible")]
    [InlineData(true, AgentProtocol.CurrentVersion, true, "Eligible")]
    [InlineData(null, AgentProtocol.CurrentVersion + 1, true, "Ineligible")]
    public void Eligibility_DistinguishesUnknownFromIneligible(
        bool? runnerAvailable, int? protocol, bool buildCapability, string expected)
    {
        var beat = new ServerHeartbeatDto
        {
            PipelineRunnerAvailable = runnerAvailable,
            AgentProtocolVersion = protocol,
            AgentCapabilities = buildCapability ? [AgentCapabilities.PipelineBuild] : [],
        };

        Assert.Equal(Enum.Parse<PipelineRunnerEligibility>(expected), ServerHeartbeatCapabilityProjector.PipelineRunnerEligibilityOf(beat));
    }
}
