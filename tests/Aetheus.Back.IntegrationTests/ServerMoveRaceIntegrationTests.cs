// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Aetheus.Back.IntegrationTests.ServerMoveIntegrationTests;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-3: what happens to a server at the very moment it changes organization. Real PostgreSQL row locks: each test holds
/// one side in an open transaction, waits until the other side is really blocked by it, then lets it go.
/// </summary>
public sealed class ServerMoveRaceIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnInstallationInFlight_IsRefused_WhenTheServerMovesMeanwhile()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, bearer) = await InstallAsync(factory, former.OrganizationId, "in-flight");
        var token = await MintAsync(factory, former.OrganizationId);
        using var quiet = factory.QuietConsoleForProvokedRefusals();

        using var response = await WhileTheRowIsHeldAsync(factory, serverId, () => RegisterAsync(factory, token, "in-flight"),
            row => row.OrganizationId = next.OrganizationId);

        await AssertRefusedAsync(response, "ServerActiveInAnotherOrganization");
        await AssertTokenUnusedAsync(factory, former.OrganizationId);
        // The agent of the moved server was not disconnected by the refused installation.
        using var agent = factory.CreateClient();
        IntegrationAuth.SetBearer(agent, bearer);
        using var heartbeat = await agent.PostAsJsonAsync($"/api/servers/{serverId}/heartbeat", new ServerHeartbeatDto(), IntegrationJsonOptions.Default, Ct);
        Assert.True(heartbeat.IsSuccessStatusCode);
    }

    [Fact]
    public async Task AnInstallationInFlight_IsRefused_WhenTheServerIsRetiredMeanwhile_AndItsTokenStillServes()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, _) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "retired-meanwhile");
        var token = await MintAsync(factory, former.OrganizationId);
        using var quiet = factory.QuietConsoleForProvokedRefusals();

        using var response = await WhileTheRowIsHeldAsync(factory, serverId, () => RegisterAsync(factory, token, "retired-meanwhile"),
            row => row.DeletedAt = DateTime.UtcNow);

        await AssertRefusedAsync(response, "ServerChangedMeanwhile");
        await AssertTokenUnusedAsync(factory, former.OrganizationId);
        using var again = await RegisterAsync(factory, token, "retired-meanwhile");
        Assert.True(again.IsSuccessStatusCode);
        Assert.Equal(serverId, (await again.Content.ReadFromJsonAsync<ServerRegistrationResponse>(IntegrationJsonOptions.Default, Ct))!.ServerId);
    }

    [Theory]
    [MemberData(nameof(LinkKinds))]
    public async Task ALinkSavedWhileTheServerMoves_IsRefused(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, $"link-{kind}".ToLowerInvariant());
        var link = await NewLinkAsync(factory, kind, former, serverId);

        var refused = await WhileTheRowIsHeldAsync(factory, serverId,
            async () => await Record.ExceptionAsync(() => SaveAsync(factory, link)),
            row => row.OrganizationId = next.OrganizationId);

        Assert.Equal(ServerMoveRefusalCodes.AlreadyMoved, Assert.IsType<ConflictException>(refused).Code);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        Assert.Empty((await PreviewAsync(admin, serverId, former.OrganizationId)).Blockers);
    }

    [Theory]
    [MemberData(nameof(LinkKinds))]
    public async Task ALinkBeingSavedWhenTheMoveStarts_IsSeen_AndRefusesTheMove(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, $"seen-{kind}".ToLowerInvariant());
        var link = await NewLinkAsync(factory, kind, former, serverId);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        db.Add(link);
        await db.SaveChangesAsync(Ct);

        var move = MoveAsync(admin, serverId, next.OrganizationId);
        await BlockedOrDoneAsync(move);
        await transaction.CommitAsync(Ct);

        using var response = await move;
        await AssertConflictAsync(response, ServerMoveRefusalCodes.InUse);
    }

    /// <summary>Every table of <c>ServerMoveCoverageTests.Refuses</c>.</summary>
    public static TheoryData<string> LinkKinds =>
    [
        nameof(ProjectServer), nameof(EnvironmentServer), nameof(AgentPoolServer), nameof(BackupPolicy), nameof(MonitoredApp),
        nameof(AiTaskDefinition), nameof(ServerPortReservation)
    ];

    private static async Task<object> NewLinkAsync(AetheusWebApplicationFactory factory, string kind, RbacAuditSeed.Tenant tenant, int serverId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pool = new AgentPool { Name = $"{tenant.Marker}-race", OrganizationId = tenant.OrganizationId };
        var profile = new AiRunnerProfile { Name = $"{tenant.Marker}-race", OrganizationId = tenant.OrganizationId, Provider = "zz", Model = "zz" };
        db.AddRange(pool, profile);
        await db.SaveChangesAsync(Ct);
        return kind switch
        {
            nameof(ProjectServer) => new ProjectServer { ProjectId = tenant.ProjectId, ServerId = serverId, DisplayName = "zz", Host = "zz" },
            nameof(EnvironmentServer) => new EnvironmentServer { EnvironmentId = tenant.EnvironmentId, ServerId = serverId },
            nameof(AgentPoolServer) => new AgentPoolServer { AgentPoolId = pool.Id, ServerId = serverId },
            nameof(BackupPolicy) => new BackupPolicy { Name = "zz", ProjectId = tenant.ProjectId, ServerId = serverId },
            nameof(MonitoredApp) => new MonitoredApp { Name = "zz", ProjectId = tenant.ProjectId, ServerId = serverId },
            nameof(AiTaskDefinition) => new AiTaskDefinition { Name = "zz", ProfileId = profile.Id, ServerId = serverId },
            nameof(ServerPortReservation) => new ServerPortReservation { ServerId = serverId, ProjectId = tenant.ProjectId, Port = 42002 },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    private static async Task SaveAsync(AetheusWebApplicationFactory factory, object entity)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Add(entity);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Runs <paramref name="other"/> while the server's row is held as a move holds it, then changes the row and
    /// commits.</summary>
    private async Task<T> WhileTheRowIsHeldAsync<T>(
        AetheusWebApplicationFactory factory, int serverId, Func<Task<T>> other, Action<Server> change)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Servers.Where(row => row.Id == serverId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.UpdatedAt, DateTime.UtcNow), Ct);
        var running = Task.Run(other, Ct);
        await BlockedOrDoneAsync(running);
        change(await db.Servers.SingleAsync(row => row.Id == serverId, Ct));
        await db.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
        return await running;
    }

    /// <summary>Returns once a connection of this database waits for a row lock, or once <paramref name="running"/> ended
    /// without waiting for anything.</summary>
    private async Task BlockedOrDoneAsync(Task running)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        for (var attempt = 0; attempt < 200 && !running.IsCompleted; attempt++)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' "
                + "AND wait_event IN ('transactionid', 'tuple')", connection);
            if ((long)(await command.ExecuteScalarAsync(Ct))! > 0) return;
            await Task.Delay(100, Ct);
        }
        Assert.True(running.IsCompleted, "Nothing waited for the row, and nothing ended.");
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct))!.Code);
    }

    private static async Task AssertTokenUnusedAsync(AetheusWebApplicationFactory factory, int organizationId)
    {
        using var scope = factory.Services.CreateScope();
        var newest = await scope.ServiceProvider.GetRequiredService<AppDbContext>().RegistrationTokens.AsNoTracking()
            .Where(row => row.OrganizationId == organizationId).OrderByDescending(row => row.Id).FirstAsync(Ct);
        Assert.False(newest.IsUsed);
    }
}
