// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Aetheus.Back.Components.Auth;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Agents;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Night of 2026-12-23: the backend writes enums as names, and the installed agents (1.7.27, v1.8.9) read two answers with
/// plain <see cref="JsonSerializerDefaults.Web"/> options, which only read them as numbers. The agent could not read the
/// confirmation of its reboot order and refused every one. These tests read the bytes of the real backend (its own JSON
/// options, real HTTP, real agent token, real PostgreSQL) exactly as those agents do.
/// </summary>
public sealed class AgentPlainJsonReadIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>The options of <c>RebootOrderConfirmer</c> and <c>AgentReleaseArchiveResolver</c> in v1.8.9.</summary>
    private static readonly JsonSerializerOptions InstalledAgentOptions = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><c>RebootOrderConfirmationDto</c> as v1.8.9 has it: a converter declared on today's type is not in those agents.</summary>
    private sealed record InstalledAgentConfirmation
    {
        public bool Allowed { get; init; }
        public RebootOrderRefusal Refusal { get; init; }
    }

    [Fact]
    public async Task TheConfirmationOfARebootOrder_IsReadByTheInstalledAgents()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (token, orderId) = await SeedOrderAsync(factory);
        using var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var confirmed = await ConfirmAsync(agent, orderId);
        var refused = await ConfirmAsync(agent, orderId + 100_000);

        Assert.Equal(new InstalledAgentConfirmation { Allowed = true, Refusal = RebootOrderRefusal.None }, confirmed);
        Assert.Equal(new InstalledAgentConfirmation { Allowed = false, Refusal = RebootOrderRefusal.NotARebootOrder }, refused);
    }

    private static async Task<InstalledAgentConfirmation?> ConfirmAsync(HttpClient agent, int taskId)
    {
        using var response = await agent.PostAsync($"/api/servers/agent/reboot-orders/{taskId}/confirm", content: null, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<InstalledAgentConfirmation>(body, InstalledAgentOptions);
    }

    /// <summary>The other answer an agent reads with plain options: the release manifest of its own update.</summary>
    [Fact]
    public async Task TheReleaseManifest_IsReadByTheInstalledAgents()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var agent = factory.CreateClient();
        using var response = await agent.GetAsync("/downloads/agent-release-manifest.json", Ct);
        Assert.True(response.IsSuccessStatusCode);
        Assert.NotNull(JsonSerializer.Deserialize<AgentReleaseManifestDto>(await response.Content.ReadAsStringAsync(Ct), InstalledAgentOptions));

        // The test host publishes no archive: a full manifest, through the backend's real controller options.
        var options = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var manifest = new AgentReleaseManifestDto
        {
            SoftwareVersion = "1.8.10",
            ProtocolVersion = 3,
            MinimumSupportedProtocol = 1,
            MaximumSupportedProtocol = 3,
            SoftwareCapabilities = ["host.reboot"],
            Commit = new string('a', 40),
            Archives =
            [
                new AgentReleaseArchiveDto
                {
                    Platform = "linux", Architecture = "x64", FileName = "agent.tar.gz", SizeBytes = 42, Sha256 = new string('b', 64),
                    Signature = new AgentReleaseSignatureDto()
                }
            ]
        };
        var json = JsonSerializer.Serialize(manifest, options);
        var read = JsonSerializer.Deserialize<AgentReleaseManifestDto>(json, InstalledAgentOptions);
        Assert.Equal(json, JsonSerializer.Serialize(read, options));
    }

    private static async Task<(string Token, int OrderId)> SeedOrderAsync(AetheusWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var organization = new Organization { Name = $"plain-{Guid.NewGuid():N}", Slug = $"p{Guid.NewGuid():N}"[..20] };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var server = new Server
        {
            Name = $"zz-plain-{Guid.NewGuid():N}"[..30],
            Hostname = "zz-plain.local",
            OrganizationId = organization.Id,
            OsType = OsType.Linux,
            Status = ServerStatus.Online
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        var occurrence = DateTime.UtcNow.AddMinutes(-1);
        var order = new ServerTask
        {
            ServerId = server.Id,
            Name = ServerTaskNames.ScheduledReboot,
            Operation = OperationKind.ServerReboot,
            Status = TaskExecutionStatus.Running,
            AssignedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow,
            EnvironmentVariables = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [ServerRebootOrder.ScheduleVersionEnvVar] = "1",
                [ServerRebootOrder.OccurrenceEnvVar] = occurrence.ToString("o", CultureInfo.InvariantCulture),
                [ServerRebootOrder.NotAfterEnvVar] = occurrence.AddHours(4).ToString("o", CultureInfo.InvariantCulture)
            })
        };
        db.Tasks.Add(order);
        await db.SaveChangesAsync(Ct);
        db.ServerRebootSchedules.Add(new ServerRebootSchedule
        {
            ServerId = server.Id,
            Enabled = true,
            Hour = 2,
            Minute = 0,
            TimeZoneId = "Europe/Paris",
            Version = 1,
            UpdatedAtUtc = occurrence.AddDays(-1),
            UpdatedBy = "admin",
            LastTaskId = order.Id,
            LastOccurrenceUtc = occurrence,
            LastHandledOccurrenceUtc = occurrence,
            LastOutcome = RebootScheduleOutcome.Ordered,
            LastOutcomeAtUtc = occurrence
        });
        await db.SaveChangesAsync(Ct);
        var token = (await scope.ServiceProvider.GetRequiredService<IAuthService>().RotateAgentTokenAsync(server.Id, ct: Ct))!.BearerToken;
        return (token, order.Id);
    }
}
