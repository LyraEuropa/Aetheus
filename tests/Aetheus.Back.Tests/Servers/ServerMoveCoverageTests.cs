// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Servers;

/// <summary>ORG25-3: every table that references a server has its fate decided when the server changes organization. A new
/// one fails here until it is said to follow the server, to stay behind, or to refuse the move.</summary>
public sealed class ServerMoveCoverageTests
{
    /// <summary>Belongs to the organization: the move is refused (<see cref="ServerMoveRepository.GetBlockersAsync"/>).</summary>
    private static readonly string[] Refuses =
    [
        nameof(AgentPoolServer), nameof(AiTaskDefinition), nameof(BackupPolicy), nameof(EnvironmentServer),
        nameof(MonitoredApp), nameof(ProjectServer), nameof(ServerPortReservation)
    ];

    /// <summary>What was done for the organization: stays there, on the row marked <see cref="Server.MovedAway"/>.</summary>
    private static readonly string[] Stays =
    [
        nameof(AgentUpdateRequest), nameof(AlertOccurrence), nameof(PipelineStepRun), nameof(RegistrationToken), nameof(ServerTask)
    ];

    /// <summary>A setting of the server or a fact of its machine.</summary>
    private static readonly string[] Follows =
    [
        nameof(AlertRule), nameof(ApacheModule), nameof(ApacheState), nameof(ApacheVirtualHost), nameof(CertbotCertificate),
        nameof(CertbotState), nameof(CertificateExpiryAlertMark), nameof(DockerComposeStack), nameof(DockerContainer),
        nameof(DockerContainerNote), nameof(DockerImage), nameof(DockerNetwork), nameof(DockerVolume), nameof(FirewallState),
        nameof(MailDomain), nameof(MailState), nameof(ModuleLink), nameof(PortsentryBlockedIp), nameof(PortsentryState),
        nameof(PortsentryWhitelistIp), nameof(RkhunterScanResult), nameof(RkhunterState), nameof(RkhunterWarning),
        nameof(SecurityUpdatesState), nameof(ServerApp), nameof(ServerHostInventory), nameof(ServerMetric), nameof(ServerModule),
        nameof(ServerPortRange), nameof(ServerRebootSchedule), nameof(ServerToken), nameof(ServerVulnerabilityFinding),
        nameof(ServiceInfo), nameof(TeamspeakBan), nameof(TeamspeakChannel), nameof(TeamspeakClient), nameof(TeamspeakState)
    ];

    [Fact]
    public void EveryTableThatReferencesAServer_HasItsFateDecided()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(nameof(ServerMoveCoverageTests)).Options);

        var referencing = db.Model.GetEntityTypes()
            .Where(entity => entity.GetForeignKeys().Any(key => key.PrincipalEntityType.ClrType == typeof(Server)))
            .Select(entity => entity.ClrType.Name).Order(StringComparer.Ordinal);

        Assert.Equal(Refuses.Concat(Stays).Concat(Follows).Order(StringComparer.Ordinal), referencing);
    }

    [Theory]
    [InlineData("stages:\n  - name: Deploy\n    agent: web-01\n", true)]
    [InlineData("stages:\r\n  - agent: \"web-01\" # production\r\n", true)]
    [InlineData("parameters:\n  - name: deployServer\n    default: 'web-01'\n", true)]
    [InlineData("variables:\n  DEPLOY_SERVER: web-01\n", true)]
    [InlineData("variables:\n  deploy_server: 'WEB-01'\n", true)]
    [InlineData("variables:\n  \"DEPLOY_SERVER\": web-01.example.test # host\n", true)]
    [InlineData("variables: { REGION: eu, DEPLOY_SERVER: Web-01 }\n", true)]
    [InlineData("stages:\n  - name: Deploy\n    Agent: WEB-01\n", true)]
    [InlineData("stages:\n  - agent: web-01.example.test\n", false)]
    [InlineData("variables:\n  # DEPLOY_SERVER: web-01\n  OTHER_SERVER: web-01\n", false)]
    [InlineData("variables:\n  DEPLOY_SERVER: web-011\n", false)]
    [InlineData("stages:\n  - name: web-01\n    agent: web-011\n", false)]
    [InlineData("stages:\n  - name: Say\n    shell: echo agent web-01\n", false)]
    public void APipelineThatNamesTheServer_IsRecognised(string yaml, bool expected) =>
        Assert.Equal(expected, ServerMoveRepository.NamesServer(yaml, "web-01", "web-01.example.test"));
}
