// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-1: the organization chosen for the site narrows what is read, for a member of several and for a site Admin
/// alike; it never gives a right. Real HTTP and SignalR, real PostgreSQL. The full list of routes is checked by
/// <see cref="OrganizationSelectionCoverageTests"/>; these tests hold what a list alone does not show.
/// </summary>
public sealed class OrganizationSelectionReadIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoUsersAndASiteAdmin_SeeTheOrganizationChosenOnly()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rda");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdb");
        var both = await RbacAuditSeed.CreateUserAsync(factory.Services, "both", (RoleNames.Reader, a.OrganizationId), (RoleNames.Reader, b.OrganizationId));
        var onlyA = await RbacAuditSeed.CreateUserAsync(factory.Services, "only-a", (RoleNames.Reader, a.OrganizationId));
        using var member = await IntegrationUsers.LoginClientAsync(factory, both.Username);
        using var single = await IntegrationUsers.LoginClientAsync(factory, onlyA.Username);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        // All organizations: the rights alone decide.
        Assert.Equal((true, true), await SeesAsync(member, a, b));
        Assert.Equal((true, false), await SeesAsync(single, a, b));
        Assert.Equal((true, true), await SeesAsync(admin, a, b));

        // One chosen: the rights within it.
        Assert.Equal((false, true), await SeesAsync(member.Choosing(b.OrganizationId), a, b));
        Assert.Equal((true, false), await SeesAsync(member.Choosing(a.OrganizationId), a, b));
        Assert.Equal((false, true), await SeesAsync(admin.Choosing(b.OrganizationId), a, b));

        // The one a user does not belong to is refused, whatever is asked: a choice is not a right.
        using var refused = await single.Choosing(b.OrganizationId).GetAsync("/api/projects", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(OrganizationErrorCodes.SelectionRefused,
            (await refused.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct))!.Code);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("2147483647")]
    [InlineData("1,2")]
    public async Task AChoiceThatIsNoOrganization_IsRefused_EvenForASiteAdmin(string value)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        admin.DefaultRequestHeaders.TryAddWithoutValidation(OrganizationSelectionContract.HeaderName, value);

        using var response = await admin.GetAsync("/api/projects", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>A direct link still opens what the rights allow, and the owner is told so that the page can say so.</summary>
    [Fact]
    public async Task AnObjectOfAnotherOrganization_StillOpensByRights_AndItsOwnerIsTold()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "ola");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "olb");
        var both = await RbacAuditSeed.CreateUserAsync(factory.Services, "link", (RoleNames.Reader, a.OrganizationId), (RoleNames.Reader, b.OrganizationId));
        var onlyB = await RbacAuditSeed.CreateUserAsync(factory.Services, "link-b", (RoleNames.Reader, b.OrganizationId));
        using var member = (await IntegrationUsers.LoginClientAsync(factory, both.Username)).Choosing(b.OrganizationId);
        using var stranger = await IntegrationUsers.LoginClientAsync(factory, onlyB.Username);

        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"/api/projects/{a.ProjectId}", Ct)).StatusCode);
        foreach (var (kind, id) in new (OrganizationOwnedKind, int)[]
                 {
                     (OrganizationOwnedKind.Project, a.ProjectId), (OrganizationOwnedKind.Server, a.ServerId),
                     (OrganizationOwnedKind.Pipeline, a.PipelineId), (OrganizationOwnedKind.Environment, a.EnvironmentId),
                     (OrganizationOwnedKind.Vault, a.VaultId), (OrganizationOwnedKind.VariableLibrary, a.LibraryId)
                 })
        {
            var url = $"/api/organizations/owner?kind={kind}&id={id}";
            Assert.Equal(a.OrganizationId, (await member.GetFromJsonAsync<OrganizationOwnerDto>(url, IntegrationJsonOptions.Default, Ct))!.OrganizationId);
            // Someone without the right learns nothing, not even that the object exists.
            Assert.Equal(HttpStatusCode.NoContent, (await stranger.GetAsync(url, Ct)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NoContent,
            (await member.GetAsync($"/api/organizations/owner?kind={OrganizationOwnedKind.Project}&id={int.MaxValue}", Ct)).StatusCode);
    }

    /// <summary>The menu and the buttons follow the role held in the organization chosen, not the best one held anywhere.</summary>
    [Fact]
    public async Task ThePermissionsShown_AreThoseHeldInTheOrganizationChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var read = await RbacAuditSeed.SeedTenantAsync(factory.Services, "pra");
        var own = await RbacAuditSeed.SeedTenantAsync(factory.Services, "prb");
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "mixed", (RoleNames.Reader, read.OrganizationId), (RoleNames.OrganizationAdmin, own.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);

        using var whereReader = await client.Choosing(read.OrganizationId).PostAsJsonAsync("/api/projects", new CreateProjectRequest { Name = "zz-no" }, IntegrationJsonOptions.Default, Ct);
        using var whereOwner = await client.Choosing(own.OrganizationId).PostAsJsonAsync("/api/projects", new CreateProjectRequest { Name = $"zz-{Guid.NewGuid():N}" }, IntegrationJsonOptions.Default, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, whereReader.StatusCode);
        Assert.Equal(HttpStatusCode.Created, whereOwner.StatusCode);
        var shown = await client.Choosing(read.OrganizationId).GetStringAsync("/api/users/me/permissions", Ct);
        var elsewhere = await client.Choosing(own.OrganizationId).GetStringAsync("/api/users/me/permissions", Ct);
        Assert.DoesNotContain($"\"organizationId\":{own.OrganizationId}", shown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"organizationId\":{own.OrganizationId}", elsewhere, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Notifications_CountAndMarkAsRead_FollowTheOrganizationChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "nta");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "ntb");
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "bell", (RoleNames.Reader, a.OrganizationId), (RoleNames.Reader, b.OrganizationId));
        await OrganizationSelectionSeed.AddListedRowsAsync(factory.Services, a, user.Id);
        await OrganizationSelectionSeed.AddListedRowsAsync(factory.Services, b, user.Id);
        using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);

        Assert.Equal("2", await client.GetStringAsync("/api/notifications/me/unread-count", Ct));
        Assert.Equal("1", await client.Choosing(b.OrganizationId).GetStringAsync("/api/notifications/me/unread-count", Ct));
        using var read = await client.PostAsync("/api/notifications/me/read-all", null, Ct);
        Assert.True(read.IsSuccessStatusCode, $"{(int)read.StatusCode}");

        // The other organization's notification is still unread: marking all applies to what is shown.
        Assert.Equal("0", await client.GetStringAsync("/api/notifications/me/unread-count", Ct));
        Assert.Equal("1", await client.Choosing(null).GetStringAsync("/api/notifications/me/unread-count", Ct));
    }

    /// <summary>A live list receives the changes of the organization chosen, and none of the other's.</summary>
    [Fact]
    public async Task LiveUpdates_FollowTheOrganizationChosen_ForASiteAdminToo()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "hba");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "hbb");
        using var client = factory.CreateClient();
        var token = await IntegrationAuth.LoginAsAdminAsync(client, Ct);
        IntegrationAuth.SetBearer(client, token);
        var received = System.Threading.Channels.Channel.CreateUnbounded<int>();
        await using var hub = Hub(factory, token, b.OrganizationId);
        hub.On<ResourceType, int, string>("EntityChanged", (_, id, _) => received.Writer.TryWrite(id));
        await hub.StartAsync(Ct);
        await hub.InvokeAsync("JoinEntityUpdates", ResourceType.Project, Ct);

        var inA = await CreateProjectAsync(client, a.OrganizationId);
        var inB = await CreateProjectAsync(client, b.OrganizationId);

        // The change of A was sent first: had it reached this connection, it would be read first.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var first = await received.Reader.ReadAsync(limit.Token);
        Assert.NotEqual(inA, first);
        Assert.Equal(inB, first);
    }

    [Fact]
    public async Task ALiveConnection_OfAnOrganizationTheUserDoesNotHave_IsRefused()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "hra");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "hrb");
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "hub", (RoleNames.Reader, a.OrganizationId));
        using var client = factory.CreateClient();
        var token = await IntegrationUsers.LoginTokenAsync(factory, client, user.Username);
        await using var hub = Hub(factory, token, b.OrganizationId);
        await hub.StartAsync(Ct);

        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinEntityUpdates", ResourceType.Project, Ct));
    }

    private static HubConnection Hub(AetheusWebApplicationFactory factory, string token, int organizationId) =>
        new HubConnectionBuilder()
            .WithUrl($"{factory.Server.BaseAddress}hubs/entities?{OrganizationSelectionContract.HubQueryName}={organizationId}", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();

    private static async Task<int> CreateProjectAsync(HttpClient client, int organizationId)
    {
        using var response = await client.PostAsJsonAsync("/api/projects",
            new CreateProjectRequest { Name = $"zz-live-{Guid.NewGuid():N}", OrganizationId = organizationId }, IntegrationJsonOptions.Default, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ProjectDto>(IntegrationJsonOptions.Default, Ct))!.Id;
    }

    /// <summary>Whether the projects, the servers and the pipelines listed hold those of each tenant; the three must agree.</summary>
    private static async Task<(bool A, bool B)> SeesAsync(HttpClient client, RbacAuditSeed.Tenant a, RbacAuditSeed.Tenant b)
    {
        var seen = new List<(bool, bool)>();
        foreach (var url in new[] { "/api/projects?pageSize=200", "/api/servers?pageSize=200", "/api/pipelines?pageSize=200", "/api/monitoring/dashboard" })
        {
            var text = await client.GetStringAsync(url, Ct);
            seen.Add((text.Contains(a.Marker, StringComparison.Ordinal), text.Contains(b.Marker, StringComparison.Ordinal)));
        }
        return Assert.Single(seen.Distinct());
    }
}
