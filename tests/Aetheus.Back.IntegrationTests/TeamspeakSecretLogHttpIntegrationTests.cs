// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.Logs;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A1206-3 on the real host and PostgreSQL: a TeamSpeak privilege key grants the TeamSpeak server's
/// administration, so its value is masked when the back receives the line (an old agent sends it in clear)
/// and the log of the command that lists it takes Server Admin, old rows included.
/// </summary>
public sealed class TeamspeakSecretLogHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Token = "zz-dummy-dummy-dummy";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(RoleNames.Reader, false)]
    [InlineData(RoleNames.Contributor, false)]
    [InlineData(RoleNames.OrganizationAdmin, true)]
    public async Task TheLogOfATokenCommand_TakesServerAdmin_OldRowsIncluded(string role, bool allowed)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tst");
        using var client = await SecretTaskLogScenario.LoginAsync(factory, role, tenant.OrganizationId);
        // The value itself is masked even for an administrator; the marker beside it tells whether the line was given.
        var marker = $"zzmarker{Guid.NewGuid():N}";
        var taskId = await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.TeamspeakServerQuery,
            "TeamSpeak - tokenlist", "tokenlist", $"token_type=0 token_description={marker}");

        await SecretTaskLogScenario.AssertReadableAsync(factory, client, tenant.ServerId, taskId, marker, allowed, role);
    }

    [Fact]
    public async Task AnOldServerLogRow_IsReadWithoutItsPrivilegeKey()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tsl");
        var taskId = await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.TeamspeakGetLogs,
            "TeamSpeak - logs", "/opt/teamspeak3-server_linux_amd64", $"ServerAdmin privilege key created, token={Token}");
        using var reader = await SecretTaskLogScenario.LoginAsync(factory, RoleNames.Reader, tenant.OrganizationId);

        foreach (var route in new[] { $"/api/logs/task/{taskId}", $"/api/logs/task/{taskId}/page" })
        {
            var body = await reader.GetStringAsync(route, Ct);
            Assert.Contains("ServerAdmin privilege key created", body, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
        }
        Assert.False(await SecretTaskLogScenario.ServerLogHoldsAsync(reader, tenant.ServerId, Token));
    }

    [Fact]
    public async Task ALineReceivedFromAnyAgent_IsStoredMasked_WithItsOriginalEncrypted()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tsm");
        var taskId = await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.TeamspeakServerQuery,
            "TeamSpeak - tokenlist", "tokenlist", "TS3");

        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ILogService>().AppendLogsAsync(
                [new AppendLogRequest { TaskId = taskId, Level = TaskLogLevel.Info, Message = $"token={Token} token_type=0" }], Ct);

        using var read = factory.Services.CreateScope();
        var line = await read.ServiceProvider.GetRequiredService<AppDbContext>().TaskLogs.AsNoTracking()
            .SingleAsync(log => log.TaskId == taskId && log.Message.StartsWith("token="), Ct);
        Assert.Equal("token=*** token_type=0", line.Message);
        Assert.NotNull(line.OriginalMessage);
        Assert.DoesNotContain(Token, line.OriginalMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTokenResult_IsGivenToAServerAdminOnly_ForATokenTaskOfThatServer()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tsr");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tso");
        var taskId = await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.TeamspeakServerQuery,
            "TeamSpeak - tokenlist", "tokenlist", $"token={Token} token_type=0");
        var foreignId = await SecretTaskLogScenario.SeedAsync(factory.Services, other.ServerId, OperationKind.TeamspeakServerQuery,
            "TeamSpeak - tokenlist", "tokenlist", $"token={Token} token_type=0");
        var notATokenTaskId = await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.DockerExecScript,
            "Docker exec - abcdef123456", "abcdef123456", Token);
        string Route(int id) => $"/api/servers/{tenant.ServerId}/teamspeak/tokens/result/{id}";

        foreach (var role in new[] { RoleNames.Reader, RoleNames.Contributor })
        {
            using var refused = await SecretTaskLogScenario.LoginAsync(factory, role, tenant.OrganizationId);
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.GetAsync(Route(taskId), Ct)).StatusCode);
        }

        using var admin = await SecretTaskLogScenario.LoginAsync(factory, RoleNames.OrganizationAdmin, tenant.OrganizationId);
        var lines = await admin.GetFromJsonAsync<List<TaskLogDto>>(Route(taskId), IntegrationJsonOptions.Default, Ct);
        Assert.Equal($"token={Token} token_type=0", Assert.Single(lines!).Message);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Route(foreignId), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Route(notATokenTaskId), Ct)).StatusCode);

        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs
            .CountAsync(entry => entry.Action == "TeamspeakTokenRead" && entry.EntityId == tenant.ServerId, Ct));
    }

    /// <summary>The generic operation endpoint takes a raw ServerQuery line: a secret in it goes neither to the
    /// audit entry nor to the command column, and the log of its task, whatever its name, takes Server Admin.</summary>
    [Fact]
    public async Task AGenericServerQueryWithASecret_LeavesItInNeitherTheAuditNorTheCommand()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tsg");
        using var admin = await SecretTaskLogScenario.LoginAsync(factory, RoleNames.OrganizationAdmin, tenant.OrganizationId);

        var response = await admin.PostAsJsonAsync("/api/tasks/operation", new CreateOperationRequest
        {
            ServerId = tenant.ServerId,
            Name = "zz-token",
            Operation = OperationKind.TeamspeakServerQuery,
            Target = $"tokendelete token={Token}"
        }, IntegrationJsonOptions.Default, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await db.Tasks.AsNoTracking().SingleAsync(row => row.ServerId == tenant.ServerId && row.Name == "zz-token", Ct);
        Assert.DoesNotContain(Token, task.Command, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, task.EnvironmentVariables, StringComparison.Ordinal);
        Assert.DoesNotContain(await db.AuditLogs.AsNoTracking().Select(entry => entry.Details).ToListAsync(Ct),
            details => details is not null && details.Contains(Token, StringComparison.Ordinal));

        var marker = $"zzmarker{Guid.NewGuid():N}";
        db.TaskLogs.Add(new TaskLog { TaskId = task.Id, Message = marker });
        await db.SaveChangesAsync(Ct);
        await SecretTaskLogScenario.AssertReadableAsync(factory, admin, tenant.ServerId, task.Id, marker, true, "admin");
        using var reader = await SecretTaskLogScenario.LoginAsync(factory, RoleNames.Reader, tenant.OrganizationId);
        await SecretTaskLogScenario.AssertReadableAsync(factory, reader, tenant.ServerId, task.Id, marker, false, "reader");
    }
}
