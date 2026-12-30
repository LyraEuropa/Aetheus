// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// INST-27: a machine whose server was retired can be installed again anywhere, in the same organization (the same
/// server comes back) or in another one (a new server, with nothing of the retired one), and every refusal says its
/// exact reason. Real HTTP, real PostgreSQL: the unique indexes are part of what is proved.
/// </summary>
public sealed class RetiredServerReinstallIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string OsDescription = "Ubuntu 24.04";
    private const string CheckPath = "/api/auth/registration-token-check";
    private static readonly string MachineHash = new('d', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RetiredInTheSameOrganization_TheSameServerComesBackWithItsLinks()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "sam");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var hostname = $"{tenant.Marker}.test";
        await RetireAsync(admin, tenant.ServerId);
        var token = await MintAsync(admin, tenant.OrganizationId);

        await AssertCheckAcceptsAsync(factory, token.Token, hostname);
        var registered = await RegisterAsync(factory, token.Token, hostname);

        Assert.Equal(tenant.ServerId, registered.ServerId);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Null((await db.Servers.SingleAsync(server => server.Id == tenant.ServerId, Ct)).DeletedAt);
        Assert.True(await db.ProjectServers.AnyAsync(link => link.Id == tenant.ProjectServerId && link.ServerId == tenant.ServerId, Ct));
    }

    [Fact]
    public async Task RetiredInAnotherOrganization_ANewServerIsMade_AndTheRetiredOneIsUntouched()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var former = await RbacAuditSeed.SeedTenantAsync(factory.Services, "old");
        var next = await RbacAuditSeed.SeedTenantAsync(factory.Services, "new");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var hostname = $"{former.Marker}.test";
        await SetMachineAsync(factory, former.ServerId, MachineHash, name: hostname);
        await RetireAsync(admin, former.ServerId);
        var before = await SnapshotAsync(factory, former.ServerId);
        var token = await MintAsync(admin, next.OrganizationId);

        await AssertCheckAcceptsAsync(factory, token.Token, hostname);
        var registered = await RegisterAsync(factory, token.Token, hostname);

        Assert.NotEqual(former.ServerId, registered.ServerId);
        Assert.Equal(before, await SnapshotAsync(factory, former.ServerId));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var server = await db.Servers.AsNoTracking().SingleAsync(row => row.Id == registered.ServerId, Ct);
            Assert.Equal(next.OrganizationId, server.OrganizationId);
            Assert.Equal(hostname, server.Hostname);
            Assert.Equal(hostname, server.Name);
            Assert.False(await db.ProjectServers.AnyAsync(link => link.ServerId == registered.ServerId, Ct));
            Assert.False(await db.EnvironmentServers.AnyAsync(link => link.ServerId == registered.ServerId, Ct));
            Assert.False(await db.ServerPortRanges.AnyAsync(range => range.ServerId == registered.ServerId, Ct));
            Assert.Equal(1, await db.ServerTokens.CountAsync(row => row.ServerId == registered.ServerId, Ct));
        }

        // The machine now runs in the other organization: its former server cannot come back over it, nothing is consumed.
        var back = await MintAsync(admin, former.OrganizationId);
        await AssertRefusedAsync(factory, back.Token, hostname, "ServerActiveInAnotherOrganization");
        Assert.Equal(before, await SnapshotAsync(factory, former.ServerId));

        // Retired there too, it goes back to the first organization as the very server it was.
        await RetireAsync(admin, registered.ServerId);
        Assert.Equal(former.ServerId, (await RegisterAsync(factory, back.Token, hostname)).ServerId);
    }

    [Fact]
    public async Task ActiveInAnotherOrganization_IsRefused_WithoutNamingIt_AndTheTokenStaysUsable()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var owner = await RbacAuditSeed.SeedTenantAsync(factory.Services, "act");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "oth");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var token = await MintAsync(admin, other.OrganizationId);
        var before = await SnapshotAsync(factory, owner.ServerId);

        var error = await AssertRefusedAsync(factory, token.Token, $"{owner.Marker}.test", "ServerActiveInAnotherOrganization");

        Assert.DoesNotContain(owner.Marker, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(factory, owner.ServerId));
        await RegisterAsync(factory, token.Token, $"zz-{Guid.NewGuid():N}.test");
    }

    [Fact]
    public async Task AUsedAnExpiredAndAnUnknownToken_EachGiveTheirOwnReason()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "tok");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var hostname = $"zz-{Guid.NewGuid():N}.test";
        var used = await MintAsync(admin, tenant.OrganizationId);
        await RegisterAsync(factory, used.Token, hostname);
        var expired = await MintAsync(admin, tenant.OrganizationId);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().RegistrationTokens
                .Where(row => row.Id == expired.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)), Ct);

        await AssertRefusedAsync(factory, used.Token, hostname, "RegistrationTokenUsed");
        await AssertRefusedAsync(factory, expired.Token, hostname, "RegistrationTokenExpired");
        var random = await AssertRefusedAsync(factory, Convert.ToBase64String(Guid.NewGuid().ToByteArray()), hostname, "RegistrationTokenUnknown");
        var nonsense = await AssertRefusedAsync(factory, "x", hostname, "RegistrationTokenUnknown");
        Assert.Equal(random.Message, nonsense.Message);
        // The wizard reads the same facts, told by the server's clock, before it shows a token again.
        Assert.True((await admin.GetFromJsonAsync<RegistrationTokenDto>($"api/auth/registration-tokens/{used.Id}", Ct))!.IsUsed);
        Assert.True((await admin.GetFromJsonAsync<RegistrationTokenDto>($"api/auth/registration-tokens/{expired.Id}", Ct))!.IsExpired);
        Assert.False(used.IsExpired);
    }

    [Fact]
    public async Task TheCheck_ChangesNothing_AndIsLimitedLikeTheEnrollment()
    {
        await using var baseFactory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Disabled", "false"));
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "lim");
        using var admin = await IntegrationUsers.AdminClientAsync(baseFactory);
        var token = await MintAsync(admin, tenant.OrganizationId);
        await RetireAsync(admin, tenant.ServerId);
        var before = await StateAsync(factory);
        using var agent = factory.CreateClient();
        var body = new { registrationToken = token.Token, hostname = $"{tenant.Marker}.test", machineIdHash = MachineHash };

        for (var i = 0; i < 5; i++)
        {
            using var accepted = await agent.PostAsJsonAsync(CheckPath, body, Ct);
            Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        }
        using var sixth = await agent.PostAsJsonAsync(CheckPath, body, Ct);
        using var enrollment = await agent.PostAsJsonAsync("/api/auth/register", Request(token.Token, body.hostname), IntegrationJsonOptions.Default, Ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, sixth.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, enrollment.StatusCode);
        Assert.Equal(before, await StateAsync(factory));
    }

    private static async Task<string> StateAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokens = await db.RegistrationTokens.OrderBy(row => row.Id).Select(row => $"{row.Id}:{row.IsUsed}:{row.UsedByServerId}:{row.ExpiresAt:O}").ToListAsync(Ct);
        var servers = await db.Servers.IgnoreQueryFilters().OrderBy(row => row.Id).Select(row => $"{row.Id}:{row.DeletedAt}:{row.UpdatedAt}:{row.Status}").ToListAsync(Ct);
        return string.Join('|', [.. tokens, .. servers, $"audit {await db.AuditLogs.CountAsync(Ct)}", $"credentials {await db.ServerTokens.CountAsync(Ct)}"]);
    }

    [Fact]
    public async Task ANameAnActiveServerAlreadyCarries_DoesNotBlockTheInstallation()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var owner = await RbacAuditSeed.SeedTenantAsync(factory.Services, "nam");
        var next = await RbacAuditSeed.SeedTenantAsync(factory.Services, "nex");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var hostname = $"zz-{Guid.NewGuid():N}.test";
        await SetMachineAsync(factory, owner.ServerId, machineIdHash: null, name: hostname);
        var token = await MintAsync(admin, next.OrganizationId);

        var registered = await RegisterAsync(factory, token.Token, hostname);

        using var scope = factory.Services.CreateScope();
        var server = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.SingleAsync(row => row.Id == registered.ServerId, Ct);
        Assert.Equal(hostname, server.Hostname);
        Assert.Equal($"{hostname}-2", server.Name);
    }

    [Fact]
    public async Task TwoActiveServersWithOneHostname_AreStillRefusedByTheDatabase()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var owner = await RbacAuditSeed.SeedTenantAsync(factory.Services, "uni");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "unj");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Servers.Add(new Server { Name = $"zz-{Guid.NewGuid():N}", Hostname = $"{owner.Marker}.test", OrganizationId = other.OrganizationId });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    /// <summary>The same refusal from the installer's check and from the enrollment itself.</summary>
    private static async Task<ApiError> AssertRefusedAsync(AetheusWebApplicationFactory factory, string token, string hostname, string code)
    {
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        using var agent = factory.CreateClient();
        using var check = await agent.PostAsJsonAsync(CheckPath, new { registrationToken = token, hostname, machineIdHash = MachineHash }, Ct);
        using var register = await agent.PostAsJsonAsync("/api/auth/register", Request(token, hostname), IntegrationJsonOptions.Default, Ct);
        ApiError? last = null;
        foreach (var response in new[] { register, check })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct);
            Assert.Equal(code, error!.Code);
            Assert.DoesNotContain(token.Length > 5 ? token : "\0", error.Message, StringComparison.Ordinal);
            Assert.True(last is null || last.Message == error.Message);
            last = error;
        }
        return last!;
    }

    /// <summary>Asked twice: checking a token never consumes it.</summary>
    private static async Task AssertCheckAcceptsAsync(AetheusWebApplicationFactory factory, string token, string hostname)
    {
        using var agent = factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            using var response = await agent.PostAsJsonAsync(CheckPath, new { registrationToken = token, hostname, machineIdHash = MachineHash }, Ct);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
    }

    private static async Task<ServerRegistrationResponse> RegisterAsync(AetheusWebApplicationFactory factory, string token, string hostname)
    {
        using var agent = factory.CreateClient();
        using var response = await agent.PostAsJsonAsync("/api/auth/register", Request(token, hostname), IntegrationJsonOptions.Default, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<ServerRegistrationResponse>(IntegrationJsonOptions.Default, Ct))!;
    }

    private static ServerRegistrationRequest Request(string token, string hostname) => new()
    {
        RegistrationToken = token,
        Hostname = hostname,
        OsDescription = OsDescription,
        AgentVersion = "1.1.2400",
        IpAddress = "203.0.113.9",
        MachineIdHash = MachineHash
    };

    private static async Task<RegistrationTokenDto> MintAsync(HttpClient admin, int organizationId)
    {
        using var response = await admin.PostAsJsonAsync("/api/auth/registration-tokens",
            new CreateRegistrationTokenRequest { ExpirationHours = 1, OrganizationId = organizationId }, IntegrationJsonOptions.Default, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RegistrationTokenDto>(IntegrationJsonOptions.Default, Ct))!;
    }

    private static async Task RetireAsync(HttpClient admin, int serverId)
    {
        using var response = await admin.DeleteAsync($"/api/servers/{serverId}", Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
    }

    private static async Task SetMachineAsync(AetheusWebApplicationFactory factory, int serverId, string? machineIdHash, string name)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.Where(row => row.Id == serverId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.MachineIdHash, machineIdHash).SetProperty(row => row.Name, name), Ct);
    }

    /// <summary>Everything of the server another organization could have changed: its row, its tokens, its links.</summary>
    private static async Task<string> SnapshotAsync(AetheusWebApplicationFactory factory, int serverId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var server = await db.Servers.IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired]).AsNoTracking().SingleAsync(row => row.Id == serverId, Ct);
        var tokens = await db.ServerTokens.Where(row => row.ServerId == serverId).OrderBy(row => row.Id)
            .Select(row => $"{row.Id}:{row.TokenHash}:{row.IsRevoked}").ToListAsync(Ct);
        var links = await db.ProjectServers.IgnoreQueryFilters().Where(row => row.ServerId == serverId).OrderBy(row => row.Id).Select(row => row.Id).ToListAsync(Ct);
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            server.Name,
            server.Hostname,
            server.OrganizationId,
            server.MachineIdHash,
            server.DeletedAt,
            server.UpdatedAt,
            server.OsDescription,
            server.IpAddress,
            server.AgentVersion,
            server.Status,
            server.Tags,
            tokens,
            links
        });
    }
}
