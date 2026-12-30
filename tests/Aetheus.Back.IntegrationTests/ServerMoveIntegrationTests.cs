// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-3: a site administrator moves a server from one organization to another. Real HTTP, real PostgreSQL, real hub
/// connections, with one user of each organization: the agent keeps its token, the former organization loses the server at
/// once and keeps its history, and anything that would link both organizations refuses the move.
/// </summary>
public sealed class ServerMoveIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMovedServer_LeavesTheFormerOrganizationAtOnce_AndItsAgentKeepsRunning()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, bearer) = await InstallAsync(factory, former.OrganizationId, "moving");
        await SetSettingsAsync(factory, serverId, "My favourite server", [TaskExecutionStatus.Success, TaskExecutionStatus.Failed]);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var formerUser = await RbacAuditSeed.CreateUserAsync(factory.Services, "former", (RoleNames.OrganizationAdmin, former.OrganizationId));
        var nextUser = await RbacAuditSeed.CreateUserAsync(factory.Services, "next", (RoleNames.OrganizationAdmin, next.OrganizationId));
        using var formerClient = await IntegrationUsers.LoginClientAsync(factory, formerUser.Username);
        using var nextClient = await IntegrationUsers.LoginClientAsync(factory, nextUser.Username);
        await using var formerHub = await ListenAsync(factory, formerUser.Username, serverId);
        await using var nextHub = await ListenAsync(factory, nextUser.Username);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(formerClient, serverId));
        Assert.NotEqual(HttpStatusCode.OK, await StatusAsync(nextClient, serverId));

        var preview = await PreviewAsync(admin, serverId, next.OrganizationId);
        Assert.Empty(preview.Blockers);
        Assert.Equal(2, preview.FinishedTasks);
        using (var moved = await MoveAsync(admin, serverId, next.OrganizationId))
            Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);

        // Both lists hear of it, then the former organization's connection, which held the server's group, is closed.
        Assert.Equal(serverId, await formerHub.Removed.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(serverId, await nextHub.Registered.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        await formerHub.Closed.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.NotEqual(HttpStatusCode.OK, await StatusAsync(formerClient, serverId));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(nextClient, serverId));
        Assert.DoesNotContain(serverId, await ListAsync(formerClient));
        Assert.Contains(serverId, await ListAsync(nextClient));
        await using (var refused = await ConnectAsync(factory, formerUser.Username))
        {
            using var quiet = factory.QuietConsoleForProvokedRefusals();
            await Assert.ThrowsAsync<HubException>(() => refused.InvokeAsync("JoinServerGroup", serverId, Ct));
        }

        // The agent goes on with the token it had, and stays where it was moved.
        Assert.True((await HeartbeatAsync(factory, serverId, bearer)).IsSuccessStatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var server = await db.Servers.AsNoTracking().SingleAsync(row => row.Id == serverId, Ct);
        Assert.Equal(next.OrganizationId, server.OrganizationId);
        Assert.Equal("My favourite server", server.Name);
        Assert.True(server.RequireContainerIsolation);
        Assert.True(await db.ServerPortRanges.AnyAsync(range => range.ServerId == serverId && range.From == 43000, Ct));

        // The history stays: nothing of the former organization's work is readable in the new one.
        Assert.False(await db.Tasks.AnyAsync(task => task.ServerId == serverId, Ct));
        Assert.False(await db.RegistrationTokens.AnyAsync(token => token.UsedByServerId == serverId, Ct));
        var trace = await db.Servers.IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired]).AsNoTracking()
            .SingleAsync(row => row.MovedAway && row.OrganizationId == former.OrganizationId, Ct);
        Assert.Equal(2, await db.Tasks.CountAsync(task => task.ServerId == trace.Id, Ct));
        Assert.Null(trace.MachineIdHash);
        // The server's own alert rule follows it; the alert it raised stays, without a link between the organizations.
        Assert.True(await db.AlertRules.AnyAsync(rule => rule.ServerId == serverId, Ct));
        Assert.Equal((null, "zz cpu"), await db.AlertOccurrences.Where(alert => alert.ServerId == trace.Id)
            .Select(alert => new ValueTuple<int?, string>(alert.AlertRuleId, alert.RuleName)).SingleAsync(Ct));

        // One audit line for each organization.
        foreach (var (organizationId, action) in new[] { (former.OrganizationId, "Organization.ServerMovedOut"), (next.OrganizationId, "Organization.ServerMovedIn") })
            Assert.Equal(1, await db.AuditLogs.CountAsync(line => line.Action == action && line.EntityType == "Organization" && line.EntityId == organizationId, Ct));
    }

    [Fact]
    public async Task TheTraceOfAMove_NeverComesBack_AndTheMachineCanReturn()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "round-trip");
        await SetSettingsAsync(factory, serverId, "round-trip", [TaskExecutionStatus.Success]);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using (var there = await MoveAsync(admin, serverId, next.OrganizationId))
            Assert.Equal(HttpStatusCode.NoContent, there.StatusCode);
        int traceId;
        using (var scope = factory.Services.CreateScope())
            traceId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired])
                .Where(row => row.MovedAway && row.OrganizationId == former.OrganizationId).Select(row => row.Id).SingleAsync(Ct);

        // The trace is listed with the retired servers, marked, and cannot be moved.
        var retired = await admin.GetFromJsonAsync<PaginatedResult<RetiredServerDto>>("/api/servers/retired?page=1&pageSize=200", IntegrationJsonOptions.Default, Ct);
        Assert.True(retired!.Items.Single(row => row.Id == traceId).MovedAway);
        using (var trace = await MoveAsync(admin, traceId, next.OrganizationId))
            Assert.Equal(HttpStatusCode.NotFound, trace.StatusCode);

        // Back again, then retired and installed again: the server itself comes back, never its trace.
        using (var back = await MoveAsync(admin, serverId, former.OrganizationId))
            Assert.Equal(HttpStatusCode.NoContent, back.StatusCode);
        using (var retire = await admin.DeleteAsync($"/api/servers/{serverId}", Ct))
            Assert.True(retire.IsSuccessStatusCode);
        var (again, _) = await InstallAsync(factory, former.OrganizationId, "round-trip");
        Assert.Equal(serverId, again);
    }

    [Fact]
    public async Task ARetiredServer_Moves_AndIsReinstalledInItsNewOrganization()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "retired-move");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using (var retire = await admin.DeleteAsync($"/api/servers/{serverId}", Ct))
            Assert.True(retire.IsSuccessStatusCode);

        using (var moved = await MoveAsync(admin, serverId, next.OrganizationId))
            Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        var (again, bearer) = await InstallAsync(factory, next.OrganizationId, "retired-move");

        Assert.Equal(serverId, again);
        Assert.True((await HeartbeatAsync(factory, serverId, bearer)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task EverythingThatUsesTheServer_IsListed_AndNothingIsDetached()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        await LinkEverythingAsync(factory, former);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var preview = await PreviewAsync(admin, former.ServerId, next.OrganizationId);
        using var response = await MoveAsync(admin, former.ServerId, next.OrganizationId);

        // The twin is retired: an active one is another kind of its own (AServerOfTheSameMachine_...).
        Assert.Equal(Enum.GetValues<ServerMoveBlockerKind>().Except([ServerMoveBlockerKind.SameMachine]).ToHashSet(), preview.Blockers.Select(blocker => blocker.Kind).ToHashSet());
        Assert.All(preview.Blockers, blocker => Assert.NotEmpty(blocker.Name));
        await AssertConflictAsync(response, ServerMoveRefusalCodes.InUse);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(former.OrganizationId, (await db.Servers.AsNoTracking().SingleAsync(row => row.Id == former.ServerId, Ct)).OrganizationId);
        Assert.True(await db.ProjectServers.AnyAsync(link => link.ServerId == former.ServerId, Ct));
        Assert.True(await db.EnvironmentServers.AnyAsync(link => link.ServerId == former.ServerId, Ct));
    }

    [Fact]
    public async Task ARetiredServer_IsHeldByEveryKindOfLink_LikeAnActiveOne()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        await LinkEverythingAsync(factory, former);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var active = await PreviewAsync(admin, former.ServerId, next.OrganizationId);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.Where(row => row.Id == former.ServerId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.DeletedAt, DateTime.UtcNow), Ct);

        var retired = await PreviewAsync(admin, former.ServerId, next.OrganizationId);
        using var response = await MoveAsync(admin, former.ServerId, next.OrganizationId);

        Assert.Equal(active.Blockers, retired.Blockers);
        await AssertConflictAsync(response, ServerMoveRefusalCodes.InUse);
    }

    /// <summary>What the dialog says of a machine both organizations know: a retired server there holds a history, which the
    /// advised way (retire here, install there) brings back.</summary>
    [Fact]
    public async Task AServerOfTheSameMachineRetiredThere_IsToldApart_AndComesBackWithItsHistory()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (there, _) = await InstallAsync(factory, next.OrganizationId, "same-machine");
        await SetSettingsAsync(factory, there, "known there", [TaskExecutionStatus.Success]);
        await RetireAsync(there);
        var (here, _) = await InstallAsync(factory, former.OrganizationId, "same-machine");

        var blocker = Assert.Single((await PreviewAsync(admin, here, next.OrganizationId)).Blockers);
        Assert.Equal((ServerMoveBlockerKind.SameMachineRetired, "known there"), (blocker.Kind, blocker.Name));

        await RetireAsync(here);
        Assert.Equal(there, (await InstallAsync(factory, next.OrganizationId, "same-machine")).ServerId);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tasks.CountAsync(task => task.ServerId == there, Ct));
        // Now active there: the retired one here meets the other kind.
        Assert.Equal(ServerMoveBlockerKind.SameMachine, Assert.Single((await PreviewAsync(admin, here, next.OrganizationId)).Blockers).Kind);

        async Task RetireAsync(int serverId)
        {
            using var retire = await admin.DeleteAsync($"/api/servers/{serverId}", Ct);
            Assert.True(retire.IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task APipelineOrALibraryNamingTheServerInAnotherLetterCase_KeepsIt_AndItsTagsAreTold()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "named");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var server = await db.Servers.SingleAsync(row => row.Id == serverId, Ct);
            (server.Name, server.Tags, server.PipelineRunnerEnabled) = ("Web-01", "[\"linux\",\"gpu\"]", true);
            var library = new VariableLibrary { Name = "zz prod", ProjectId = former.ProjectId };
            library.Entries.Add(new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = "WEB-01" });
            db.AddRange(library, new Pipeline
            {
                Name = "zz deploy",
                ProjectId = former.ProjectId,
                CreatedByUsername = "admin",
                YamlDefinition = "name: deploy\nvariables:\n  DEPLOY_SERVER: web-01\nstages:\n  - name: Deploy\n    steps:\n      - name: Say\n        shell: echo one"
            });
            await db.SaveChangesAsync(Ct);
        }
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var preview = await PreviewAsync(admin, serverId, next.OrganizationId);

        Assert.Equal([(ServerMoveBlockerKind.VariableLibrary, "zz prod"), (ServerMoveBlockerKind.Pipeline, "zz deploy")],
            preview.Blockers.Select(blocker => (blocker.Kind, blocker.Name)));
        Assert.Equal(["linux", "gpu"], preview.RunnerTags);
    }

    /// <summary>The leak of the review: retired, moved and installed again while an environment and a pool of the former
    /// organization still held it, the server's name and live status were readable there.</summary>
    [Fact]
    public async Task ARetiredServer_StillInAnEnvironmentAndAPool_DoesNotMove()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "retired-links");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var pool = new AgentPool { Name = $"{former.Marker}-pool", OrganizationId = former.OrganizationId };
            pool.Servers.Add(new AgentPoolServer { ServerId = serverId });
            db.AddRange(pool, new EnvironmentServer { EnvironmentId = former.EnvironmentId, ServerId = serverId });
            await db.SaveChangesAsync(Ct);
        }
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using (var retire = await admin.DeleteAsync($"/api/servers/{serverId}", Ct))
            Assert.True(retire.IsSuccessStatusCode);

        var preview = await PreviewAsync(admin, serverId, next.OrganizationId);
        using var response = await MoveAsync(admin, serverId, next.OrganizationId);

        Assert.Equal([ServerMoveBlockerKind.Environment, ServerMoveBlockerKind.AgentPool], preview.Blockers.Select(blocker => blocker.Kind));
        await AssertConflictAsync(response, ServerMoveRefusalCodes.InUse);
    }

    [Theory]
    [InlineData(TaskExecutionStatus.Pending)]
    [InlineData(TaskExecutionStatus.Assigned)]
    [InlineData(TaskExecutionStatus.Running)]
    public async Task ATaskThatHasNotEnded_KeepsTheServer(TaskExecutionStatus status)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, $"busy-{status}".ToLowerInvariant());
        await SetSettingsAsync(factory, serverId, $"busy-{status}", [status]);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        using var response = await MoveAsync(admin, serverId, next.OrganizationId);

        await AssertConflictAsync(response, ServerMoveRefusalCodes.InUse);
        var blocker = Assert.Single((await PreviewAsync(admin, serverId, next.OrganizationId)).Blockers);
        Assert.Equal((ServerMoveBlockerKind.RunningTask, "zz task 0"), (blocker.Kind, blocker.Name));
    }

    [Fact]
    public async Task TwoMovesAtTheSameTime_OnlyOneIsDone()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var third = await RbacAuditSeed.SeedTenantAsync(factory.Services, "third");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        for (var round = 0; round < 5; round++)
        {
            var (serverId, _) = await InstallAsync(factory, former.OrganizationId, $"race-{round}");
            var responses = await Task.WhenAll(
                MoveAsync(admin, serverId, next.OrganizationId), MoveAsync(admin, serverId, third.OrganizationId));

            var done = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.NoContent);
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            using var scope = factory.Services.CreateScope();
            var organizationId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers
                .Where(row => row.Id == serverId).Select(row => row.OrganizationId).SingleAsync(Ct);
            Assert.Equal(done == responses[0] ? next.OrganizationId : third.OrganizationId, organizationId);
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task OnlyASiteAdministrator_MovesAServer()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, "forbidden");
        // Administrator of both organizations, and still not of the site.
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "both",
            (RoleNames.OrganizationAdmin, former.OrganizationId), (RoleNames.OrganizationAdmin, next.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);
        using var quiet = factory.QuietConsoleForProvokedRefusals();

        using var preview = await client.GetAsync($"/api/servers/{serverId}/organization/move-preview?organizationId={next.OrganizationId}", Ct);
        using var move = await MoveAsync(client, serverId, next.OrganizationId);

        Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, move.StatusCode);
    }

    [Fact]
    public async Task AnUnknownServerOrOrganization_IsNotFound_AndTheSameOrganizationIsRefused()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var (former, next) = await TwoOrganizationsAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();

        using var noServer = await MoveAsync(admin, 987654321, next.OrganizationId);
        using var noOrganization = await MoveAsync(admin, former.ServerId, 987654321);
        using var same = await MoveAsync(admin, former.ServerId, former.OrganizationId);

        Assert.Equal(HttpStatusCode.NotFound, noServer.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, noOrganization.StatusCode);
        await AssertConflictAsync(same, ServerMoveRefusalCodes.SameOrganization);
    }

    internal static async Task<(RbacAuditSeed.Tenant Former, RbacAuditSeed.Tenant Next)> TwoOrganizationsAsync(AetheusWebApplicationFactory factory) =>
        (await RbacAuditSeed.SeedTenantAsync(factory.Services, "former"), await RbacAuditSeed.SeedTenantAsync(factory.Services, "next"));

    /// <summary>Installs an agent the way a machine does: a registration token, then its own bearer token.</summary>
    internal static async Task<(int ServerId, string Bearer)> InstallAsync(AetheusWebApplicationFactory factory, int organizationId, string label)
    {
        using var response = await RegisterAsync(factory, await MintAsync(factory, organizationId), label);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        var registered = (await response.Content.ReadFromJsonAsync<ServerRegistrationResponse>(IntegrationJsonOptions.Default, Ct))!;
        return (registered.ServerId, registered.BearerToken);
    }

    internal static async Task<string> MintAsync(AetheusWebApplicationFactory factory, int organizationId)
    {
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var minted = await admin.PostAsJsonAsync("/api/auth/registration-tokens",
            new CreateRegistrationTokenRequest { ExpirationHours = 1, OrganizationId = organizationId }, IntegrationJsonOptions.Default, Ct);
        minted.EnsureSuccessStatusCode();
        return (await minted.Content.ReadFromJsonAsync<RegistrationTokenDto>(IntegrationJsonOptions.Default, Ct))!.Token;
    }

    internal static async Task<HttpResponseMessage> RegisterAsync(AetheusWebApplicationFactory factory, string token, string label)
    {
        using var agent = factory.CreateClient();
        return await agent.PostAsJsonAsync("/api/auth/register", new ServerRegistrationRequest
        {
            RegistrationToken = token,
            Hostname = $"zz-{label}.move.test",
            OsDescription = "Ubuntu 24.04",
            AgentVersion = "1.1.2400",
            IpAddress = "203.0.113.10"
        }, IntegrationJsonOptions.Default, Ct);
    }

    internal static async Task SetSettingsAsync(AetheusWebApplicationFactory factory, int serverId, string name, TaskExecutionStatus[] tasks)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var server = await db.Servers.SingleAsync(row => row.Id == serverId, Ct);
        server.Name = name;
        server.RequireContainerIsolation = true;
        db.ServerPortRanges.Add(new ServerPortRange { ServerId = serverId, From = 43000, To = 43050, UpdatedAt = DateTime.UtcNow });
        var rule = new AlertRule { Name = "zz cpu", ServerId = serverId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.AlertOccurrences.Add(new AlertOccurrence { AlertRule = rule, RuleName = rule.Name, ServerId = serverId, TriggeredAt = DateTime.UtcNow });
        for (var i = 0; i < tasks.Length; i++)
            db.Tasks.Add(new ServerTask { ServerId = serverId, Name = $"zz task {i}", Command = "true", Status = tasks[i], CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>One of everything that can use a server, on top of the tenant's project, environment and project server.</summary>
    internal static async Task LinkEverythingAsync(AetheusWebApplicationFactory factory, RbacAuditSeed.Tenant tenant)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var server = await db.Servers.SingleAsync(row => row.Id == tenant.ServerId, Ct);
        var now = DateTime.UtcNow;
        var pool = new AgentPool { Name = $"{tenant.Marker}-pool", OrganizationId = tenant.OrganizationId };
        var library = new VariableLibrary { Name = $"{tenant.Marker}-prod", ProjectId = tenant.ProjectId };
        library.Entries.Add(new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = server.Name });
        var role = new Role { Name = $"{tenant.Marker}-role", OrganizationId = tenant.OrganizationId, CreatedAt = now, UpdatedAt = now };
        role.ResourcePermissions.Add(new ResourcePermission { ResourceType = ResourceType.Server, ResourceId = server.Id, Permission = Permission.Read });
        db.AddRange(pool, library, role,
            new Vault { Name = $"{tenant.Marker}-host", ProjectServerId = tenant.ProjectServerId },
            new Pipeline
            {
                Name = $"{tenant.Marker}-deploy",
                ProjectId = tenant.ProjectId,
                CreatedByUsername = "admin",
                YamlDefinition = $"name: deploy\nstages:\n  - name: Deploy\n    agent: {server.Name}\n    steps:\n      - name: Say\n        shell: echo one"
            },
            new BackupPolicy { Name = $"{tenant.Marker}-backup", ProjectId = tenant.ProjectId, ServerId = server.Id },
            new MonitoredApp { Name = $"{tenant.Marker}-app", ProjectId = tenant.ProjectId, ServerId = server.Id },
            new AiTaskDefinition
            {
                Name = $"{tenant.Marker}-ai",
                ServerId = server.Id,
                Profile = new AiRunnerProfile { Name = $"{tenant.Marker}-profile", OrganizationId = tenant.OrganizationId, Provider = "zz", Model = "zz" }
            },
            new ServerPortReservation { ServerId = server.Id, ProjectId = tenant.ProjectId, Port = 42001 },
            new ServerTask { ServerId = server.Id, Name = "zz running", Command = "true", Status = TaskExecutionStatus.Running, CreatedAt = now },
            new AgentUpdateRequest { ServerId = server.Id, TargetVersion = "1.1.2500", RequestedBy = "admin", RequestedAt = now, IsActive = true });
        await db.SaveChangesAsync(Ct);
        db.AgentPoolServers.Add(new AgentPoolServer { AgentPoolId = pool.Id, ServerId = server.Id });
        // The other organization once had the same machine.
        var next = await db.Organizations.OrderByDescending(row => row.Id).Select(row => row.Id).FirstAsync(Ct);
        db.Servers.Add(new Server
        {
            Name = $"{tenant.Marker}-twin",
            Hostname = server.Hostname,
            OrganizationId = next,
            DeletedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync(Ct);
    }

    internal static Task<HttpResponseMessage> MoveAsync(HttpClient client, int serverId, int organizationId) =>
        client.PutAsJsonAsync($"/api/servers/{serverId}/organization", new MoveServerRequest { OrganizationId = organizationId }, IntegrationJsonOptions.Default, Ct);

    internal static async Task<ServerMovePreviewDto> PreviewAsync(HttpClient admin, int serverId, int organizationId) =>
        (await admin.GetFromJsonAsync<ServerMovePreviewDto>(
            $"/api/servers/{serverId}/organization/move-preview?organizationId={organizationId}", IntegrationJsonOptions.Default, Ct))!;

    internal static async Task AssertConflictAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct))!.Code);
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, int serverId)
    {
        using var response = await client.GetAsync($"/api/servers/{serverId}", Ct);
        return response.StatusCode;
    }

    private static async Task<List<int>> ListAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/servers?page=1&pageSize=200", Ct);
        return await IntegrationUsers.ReadListIdsAsync(response);
    }

    private static async Task<HttpResponseMessage> HeartbeatAsync(AetheusWebApplicationFactory factory, int serverId, string bearer)
    {
        using var agent = factory.CreateClient();
        IntegrationAuth.SetBearer(agent, bearer);
        return await agent.PostAsJsonAsync($"/api/servers/{serverId}/heartbeat", new ServerHeartbeatDto(), IntegrationJsonOptions.Default, Ct);
    }

    private static async Task<HubConnection> ConnectAsync(AetheusWebApplicationFactory factory, string username)
    {
        using var client = factory.CreateClient();
        var token = await IntegrationUsers.LoginTokenAsync(factory, client, username);
        var hub = new HubConnectionBuilder()
            .WithUrl($"{factory.Server.BaseAddress}hubs/servers", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        await hub.StartAsync(Ct);
        return hub;
    }

    private static async Task<Listener> ListenAsync(AetheusWebApplicationFactory factory, string username, int? serverId = null)
    {
        var listener = new Listener(await ConnectAsync(factory, username));
        await listener.Hub.InvokeAsync("JoinAllServers", Ct);
        if (serverId is { } id) await listener.Hub.InvokeAsync("JoinServerGroup", id, Ct);
        return listener;
    }

    private sealed class Listener : IAsyncDisposable
    {
        public Listener(HubConnection hub)
        {
            Hub = hub;
            hub.On<int>("ServerRemoved", id => Removed.TrySetResult(id));
            hub.On<ServerDto>("ServerRegistered", server => Registered.TrySetResult(server.Id));
            hub.Closed += _ =>
            {
                Closed.TrySetResult();
                return Task.CompletedTask;
            };
        }

        public HubConnection Hub { get; }
        public TaskCompletionSource<int> Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => Hub.DisposeAsync();
    }
}
