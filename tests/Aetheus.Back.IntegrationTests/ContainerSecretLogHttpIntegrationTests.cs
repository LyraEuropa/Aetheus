// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Grant = Aetheus.Back.IntegrationTests.IntegrationUsers.Grant;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A1206-2 on the real host and PostgreSQL: whatever prints a container's environment (inspect, resolved
/// Compose file, the environment itself) takes the permission of R-11, to ask for it and to read the log it
/// leaves, rows stored before the fix included.
/// </summary>
public sealed class ContainerSecretLogHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Secret = "zz-dummy-container-secret";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(RoleNames.Reader, false)]
    [InlineData(RoleNames.Contributor, false)]
    [InlineData(RoleNames.OrganizationAdmin, true)]
    public async Task InspectAndComposeFile_AreAskedForAndReadOnlyWithTheEnvironmentPermission(string role, bool allowed)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "sec");
        using var client = await SecretTaskLogScenario.LoginAsync(factory, role, tenant.OrganizationId);
        var expected = allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden;

        var inspect = await client.PostAsync($"/api/servers/{tenant.ServerId}/docker/containers/abcdef123456/inspect", null, Ct);
        Assert.True(expected == inspect.StatusCode, $"{role} inspects: {inspect.StatusCode}");
        var compose = await client.GetAsync($"/api/servers/{tenant.ServerId}/docker/compose/zz-stack/file", Ct);
        Assert.True(expected == compose.StatusCode, $"{role} reads a compose file: {compose.StatusCode}");

        (string Name, string Command)[] stored =
        [
            ("Docker inspect - abcdef123456", "docker inspect abcdef123456"),
            ("Docker compose file - zz-stack", "docker compose -p zz-stack config"),
            ("Docker env - abcdef123456", "docker inspect --format='{{json .Config.Env}}' abcdef123456")
        ];
        foreach (var (name, command) in stored)
        {
            var secret = $"{Secret}-{Guid.NewGuid():N}";
            var taskId = await SecretTaskLogScenario.SeedAsync(
                factory.Services, tenant.ServerId, OperationKind.None, name, command, $"DB_PASSWORD={secret}");
            await SecretTaskLogScenario.AssertReadableAsync(
                factory, client, tenant.ServerId, taskId, secret, allowed, $"{role} on '{name}'");
        }

        // An ordinary log of the same server stays readable by every reader of the server.
        var ordinary = $"zz-ordinary-{Guid.NewGuid():N}";
        var ordinaryId = await SecretTaskLogScenario.SeedAsync(
            factory.Services, tenant.ServerId, OperationKind.None, "Docker logs - abcdef123456", "docker logs --tail 50 abcdef123456", ordinary);
        await SecretTaskLogScenario.AssertReadableAsync(factory, client, tenant.ServerId, ordinaryId, ordinary, readable: true, role);
    }

    [Fact]
    public async Task ServerAdminAlone_IsRefused_AndTheKeyWithServerReadIsEnough()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "key");
        var taskId = await SecretTaskLogScenario.SeedAsync(
            factory.Services, tenant.ServerId, OperationKind.None, "Docker inspect - abcdef123456", "docker inspect abcdef123456", Secret);

        foreach (var (level, keys, allowed) in new (Permission, string[], bool)[]
                 {
                     (Permission.Admin, [], false),
                     (Permission.Read, [PermissionKeys.ServerDockerContainerEnvView], true)
                 })
        {
            var user = await IntegrationUsers.CreateAsync(
                factory.Services, "key", [new Grant(ResourceType.Server, null, level)], tenant.OrganizationId, keys);
            using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);
            await SecretTaskLogScenario.AssertReadableAsync(
                factory, client, tenant.ServerId, taskId, Secret, allowed, $"Server {level} with [{string.Join(", ", keys)}]");
        }
    }

    [Fact]
    public async Task TheLogOfAContainerCommand_TakesServerAdmin()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "exec");
        var taskId = await SecretTaskLogScenario.SeedAsync(
            factory.Services, tenant.ServerId, OperationKind.DockerExecScript, "Docker exec - abcdef123456", "abcdef123456", Secret);

        foreach (var (role, allowed) in new[] { (RoleNames.Reader, false), (RoleNames.Contributor, false), (RoleNames.OrganizationAdmin, true) })
        {
            using var client = await SecretTaskLogScenario.LoginAsync(factory, role, tenant.OrganizationId);
            await SecretTaskLogScenario.AssertReadableAsync(factory, client, tenant.ServerId, taskId, Secret, allowed, role);
        }
    }

    /// <summary>The server's task list masks the command as every other task answer does: a configuration deployment
    /// writes the container's environment, or a whole Compose file, in it.</summary>
    [Fact]
    public async Task TheServerTaskLists_NeverShowTheCommand()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cmd");
        await SecretTaskLogScenario.SeedAsync(factory.Services, tenant.ServerId, OperationKind.None,
            "Create container - zz-web", $"docker run -d --name zz-web -e DB_PASSWORD='{Secret}' nginx", "created");
        using var client = await SecretTaskLogScenario.LoginAsync(factory, RoleNames.Reader, tenant.OrganizationId);

        foreach (var route in new[] { $"/api/servers/{tenant.ServerId}/tasks?page=1&pageSize=50", $"/api/servers/{tenant.ServerId}" })
        {
            var response = await client.GetAsync(route, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Create container - zz-web", body, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, body, StringComparison.Ordinal);
        }

        using var scope = factory.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tasks
            .AnyAsync(task => task.ServerId == tenant.ServerId && task.Command.Contains(Secret), Ct));
    }
}
