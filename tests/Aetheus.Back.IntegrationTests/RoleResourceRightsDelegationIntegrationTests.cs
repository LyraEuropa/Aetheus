// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Organizations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Grant = Aetheus.Back.IntegrationTests.IntegrationUsers.Grant;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// AET-1: nobody writes, copies, gives or takes a role whose rights exceed their own, a right limited to one resource
/// included, on every path that writes a role, one of its permissions or an assignment. Real HTTP, real roles, real
/// PostgreSQL. The controls prove what stays: an organization's administrator does everything it did, and a role manager
/// who administers one resource hands on what it holds on that resource, and only that.
/// </summary>
public sealed class RoleResourceRightsDelegationIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..28];

    private static ResourcePermissionEntry Entry(ResourceType type, int? resourceId, Permission permission) =>
        new() { ResourceType = type, ResourceId = resourceId, Permission = permission };

    private static SetResourcePermissionsRequest Entries(params ResourcePermissionEntry[] entries) => new() { Permissions = [.. entries] };

    private static async Task AssertRefusedAsync(string label, HttpResponseMessage response, string code = OrganizationErrorCodes.RoleRightsNotHeld)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: expected Forbidden, got {response.StatusCode} {body}");
        var error = JsonSerializer.Deserialize<ApiError>(body, IntegrationJsonOptions.Default);
        Assert.True(error?.Code == code, $"{label}: {body}");
        Assert.False(string.IsNullOrWhiteSpace(error!.Message), $"{label}: the refusal says no reason");
    }

    private static async Task AssertAcceptedAsync(string label, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{label}: {response.StatusCode} {body}");
    }

    /// <summary>A role of the organization carrying exactly these rights, as a full administrator would have made it.</summary>
    private static async Task<Role> SeedRoleAsync(
        AetheusWebApplicationFactory factory, int organizationId, ResourcePermissionEntry[] entries, (string Key, int? ResourceId)[]? actions = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var role = new Role { Name = Unique("rd-role"), Description = "seeded", OrganizationId = organizationId };
        role.ResourcePermissions.AddRange(entries.Select(entry => new ResourcePermission
        {
            ResourceType = entry.ResourceType,
            ResourceId = entry.ResourceId,
            Permission = entry.Permission
        }));
        db.Roles.Add(role);
        await db.SaveChangesAsync(Ct);
        db.RolePermissionGrants.AddRange((actions ?? []).Select(action =>
            new RolePermissionGrant { RoleId = role.Id, PermissionKey = action.Key, ResourceId = action.ResourceId }));
        await db.SaveChangesAsync(Ct);
        return role;
    }

    private static async Task<List<(ResourceType Type, int? ResourceId, Permission Permission)>> EntriesOfAsync(AetheusWebApplicationFactory factory, int roleId)
    {
        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ResourcePermissions.AsNoTracking()
            .Where(row => row.RoleId == roleId).OrderBy(row => row.Id).ToListAsync(Ct);
        return [.. rows.Select(row => (row.ResourceType, row.ResourceId, row.Permission))];
    }

    private static async Task<bool> HoldsAsync(AetheusWebApplicationFactory factory, int userId, int roleId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserOrganizationRoles
            .AnyAsync(row => row.UserId == userId && row.RoleId == roleId, Ct);
    }

    private static async Task<int> MemberIdAsync(AetheusWebApplicationFactory factory, int userId, int organizationId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OrganizationMembers
            .Where(member => member.UserId == userId && member.OrganizationId == organizationId).Select(member => member.Id).SingleAsync(Ct);
    }

    private static async Task GiveAsync(AetheusWebApplicationFactory factory, int userId, int organizationId, int roleId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.UserOrganizationRoles.Add(new UserOrganizationRole { UserId = userId, OrganizationId = organizationId, RoleId = roleId });
        await db.SaveChangesAsync(Ct);
    }

    private static Task<(int Id, string Username)> RoleManagerAsync(
        AetheusWebApplicationFactory factory, int organizationId, params Grant[] grants) =>
        IntegrationUsers.CreateAsync(factory.Services, "rd-mgr", grants, organizationId, [PermissionKeys.OrganizationRolesManage]);

    /// <summary>Writing an entry on one server, project or pipeline the caller has no right on is refused and writes nothing.</summary>
    [Theory]
    [InlineData(ResourceType.Server)]
    [InlineData(ResourceType.Project)]
    [InlineData(ResourceType.Pipeline)]
    public async Task SetPermissions_AnEntryOnAResourceTheCallerDoesNotHold_IsRefused(ResourceType type)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdset");
        var manager = await RoleManagerAsync(factory, a.OrganizationId);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var role = await SeedRoleAsync(factory, a.OrganizationId, []);
        var resourceId = type switch { ResourceType.Server => a.ServerId, ResourceType.Project => a.ProjectId, _ => a.PipelineId };

        foreach (var level in Enum.GetValues<Permission>())
            await AssertRefusedAsync($"{type} {level}", await client.PutAsJsonAsync($"/api/roles/{role.Id}/permissions",
                Entries(Entry(type, resourceId, level)), IntegrationJsonOptions.Default, Ct));

        Assert.Empty(await EntriesOfAsync(factory, role.Id));
    }

    /// <summary>A level on every agent pool has no named permission of its own: it is compared all the same.</summary>
    [Fact]
    public async Task SetPermissions_ATypeWithoutANamedPermission_IsRefusedToo()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdpool");
        var manager = await RoleManagerAsync(factory, a.OrganizationId);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var role = await SeedRoleAsync(factory, a.OrganizationId, []);

        await AssertRefusedAsync("every agent pool", await client.PutAsJsonAsync($"/api/roles/{role.Id}/permissions",
            Entries(Entry(ResourceType.AgentPool, null, Permission.Admin)), IntegrationJsonOptions.Default, Ct));

        Assert.Empty(await EntriesOfAsync(factory, role.Id));
    }

    /// <summary>The caller's own role, which it already holds, is no way up either.</summary>
    [Fact]
    public async Task SetPermissions_OnARoleTheCallerAlreadyHolds_DoesNotRaiseItsRights()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdown");
        var manager = await RoleManagerAsync(factory, a.OrganizationId);
        var own = await SeedRoleAsync(factory, a.OrganizationId, []);
        await GiveAsync(factory, manager.Id, a.OrganizationId, own.Id);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);

        await AssertRefusedAsync("raise a role it holds", await client.PutAsJsonAsync($"/api/roles/{own.Id}/permissions",
            Entries(Entry(ResourceType.Server, a.ServerId, Permission.Admin)), IntegrationJsonOptions.Default, Ct));

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/servers/{a.ServerId}", Ct)).StatusCode);
    }

    public static TheoryData<string> RolePaths() =>
        ["give it to itself", "give it to a member", "take it from a member", "copy it", "rename it", "replace its named permissions", "replace its entries", "delete it"];

    /// <summary>A role that already carries a right on one resource, a level or an action, is out of the hands of a role
    /// manager without that right, whatever the path.</summary>
    [Theory]
    [MemberData(nameof(RolePaths))]
    public async Task ARoleCarryingARightOnOneResource_IsOutOfReachWithoutThatRight(string path)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdpath");
        var manager = await RoleManagerAsync(factory, a.OrganizationId);
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-mem", (RoleNames.Reader, a.OrganizationId));
        var holder = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-hold", (RoleNames.Reader, a.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);

        var carrying = new[]
        {
            ("a level", await SeedRoleAsync(factory, a.OrganizationId, [Entry(ResourceType.Server, a.ServerId, Permission.Admin)])),
            ("an action", await SeedRoleAsync(factory, a.OrganizationId, [], [(PermissionKeys.ServerFirewallManage, a.ServerId)])),
        };
        foreach (var (kind, role) in carrying)
        {
            await GiveAsync(factory, holder.Id, a.OrganizationId, role.Id);
            var before = await EntriesOfAsync(factory, role.Id);
            var url = $"/api/roles/{role.Id}";
            var response = path switch
            {
                "give it to itself" => await client.PostAsJsonAsync($"{url}/users", new AddUserToRoleRequest { UserId = manager.Id, OrganizationId = a.OrganizationId }, Ct),
                "give it to a member" => await client.PostAsJsonAsync($"{url}/users", new AddUserToRoleRequest { UserId = member.Id, OrganizationId = a.OrganizationId }, Ct),
                "take it from a member" => await client.DeleteAsync($"{url}/users/{holder.Id}?organizationId={a.OrganizationId}", Ct),
                "copy it" => await client.PostAsync($"{url}/clone", null, Ct),
                "rename it" => await client.PutAsJsonAsync(url, new UpdateRoleRequest { Name = Unique("rd-new") }, Ct),
                "replace its named permissions" => await client.PutAsJsonAsync($"{url}/permission-keys", new SetRolePermissionKeysRequest { Keys = [] }, Ct),
                "replace its entries" => await client.PutAsJsonAsync($"{url}/permissions", Entries(), IntegrationJsonOptions.Default, Ct),
                _ => await client.DeleteAsync(url, Ct)
            };

            await AssertRefusedAsync($"{path}, {kind}", response);
            Assert.Equal(before, await EntriesOfAsync(factory, role.Id));
            Assert.False(await HoldsAsync(factory, manager.Id, role.Id));
            Assert.False(await HoldsAsync(factory, member.Id, role.Id));
            Assert.True(await HoldsAsync(factory, holder.Id, role.Id));
            using var scope = factory.Services.CreateScope();
            var names = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Roles
                .Where(row => row.OrganizationId == a.OrganizationId).Select(row => row.Name).ToListAsync(Ct);
            Assert.Contains(role.Name, names);
            Assert.DoesNotContain($"{role.Name} (Copy)", names);
        }
    }

    /// <summary>A members manager neither creates an account with such a role nor removes the member holding it.</summary>
    [Fact]
    public async Task MembersManager_NeitherCreatesNorRemovesAHolderOfARightOnOneResource()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdmem");
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "rd-mm", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        var holder = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-hold2", (RoleNames.Reader, a.OrganizationId));
        var role = await SeedRoleAsync(factory, a.OrganizationId, [Entry(ResourceType.Project, a.ProjectId, Permission.Admin)]);
        await GiveAsync(factory, holder.Id, a.OrganizationId, role.Id);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var name = Unique("rd-acc");

        await AssertRefusedAsync("create an account", await client.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = name,
            Email = $"{name}@delegation.test",
            OrganizationRoles = [new OrganizationRoleAssignmentDto { OrganizationId = a.OrganizationId, Role = role.Name }]
        }, IntegrationJsonOptions.Default, Ct));
        await AssertRefusedAsync("remove the holder", await client.DeleteAsync(
            $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, holder.Id, a.OrganizationId)}", Ct),
            OrganizationErrorCodes.MemberHoldsRightsNotHeld);

        Assert.True(await HoldsAsync(factory, holder.Id, role.Id));
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AnyAsync(user => user.Username == name, Ct));
    }

    /// <summary>The membership levels: nobody raises its own level above what it holds, and the Owner level, which gives
    /// every right of the organization, needs those rights and not only the three administration permissions.</summary>
    [Fact]
    public async Task MembershipLevels_GiveNoMoreThanTheCallerHolds()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdlvl");
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "rd-self", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        using (var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username))
            await AssertRefusedAsync("raise its own level", await client.PutAsJsonAsync(
                $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, manager.Id, a.OrganizationId)}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Maintainer }, Ct));

        var threeKeys = await IntegrationUsers.CreateAsync(
            factory.Services, "rd-keys", [], a.OrganizationId, [.. PermissionCatalog.OrganizationAdministrationKeys]);
        var other = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-other", (RoleNames.Reader, a.OrganizationId));
        var outsider = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-out");
        using var keysClient = await IntegrationUsers.LoginClientAsync(factory, threeKeys.Username);
        const string code = OrganizationErrorCodes.OwnerLevelNeedsFullAdministration;
        foreach (var userId in new[] { threeKeys.Id, other.Id })
            await AssertRefusedAsync("give the Owner level", await keysClient.PutAsJsonAsync(
                $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, userId, a.OrganizationId)}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct), code);
        await AssertRefusedAsync("add an Owner", await keysClient.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = outsider.Username, Role = OrganizationRole.Owner }, Ct), code);
        var name = Unique("rd-own");
        await AssertRefusedAsync("create an Organization Admin", await keysClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = name,
            Email = $"{name}@delegation.test",
            OrganizationRoles = [new OrganizationRoleAssignmentDto { OrganizationId = a.OrganizationId, Role = RoleNames.OrganizationAdmin }]
        }, IntegrationJsonOptions.Default, Ct), code);

        using var scope = factory.Services.CreateScope();
        var levels = await scope.ServiceProvider.GetRequiredService<AppDbContext>().OrganizationMembers
            .Where(member => member.OrganizationId == a.OrganizationId).Select(member => member.Role).ToListAsync(Ct);
        Assert.Equal(3, levels.Count);
        Assert.All(levels, level => Assert.Equal(OrganizationRole.Member, level));
    }

    private static Task<HttpResponseMessage> SetLevelAsync(HttpClient client, int organizationId, int memberId, OrganizationRole level) =>
        client.PutAsJsonAsync($"/api/organizations/{organizationId}/members/{memberId}", new UpdateOrganizationMemberRequest { Role = level }, Ct);

    private static Task<HttpResponseMessage> CreateAccountAsync(HttpClient client, string name, int organizationId, string role) =>
        client.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = name,
            Email = $"{name}@delegation.test",
            OrganizationRoles = [new OrganizationRoleAssignmentDto { OrganizationId = organizationId, Role = role }]
        }, IntegrationJsonOptions.Default, Ct);

    private static async Task<OrganizationRole?> LevelAsync(AetheusWebApplicationFactory factory, int userId, int organizationId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OrganizationMembers
            .Where(member => member.UserId == userId && member.OrganizationId == organizationId)
            .Select(member => (OrganizationRole?)member.Role).SingleOrDefaultAsync(Ct);
    }

    /// <summary>The levels the members page offers and the roles the account page offers, as the server answers them.</summary>
    private static async Task<(List<OrganizationRole> Levels, List<string> Roles)> OfferedAsync(HttpClient client, int organizationId)
    {
        using var detail = JsonDocument.Parse(await client.GetStringAsync($"/api/organizations/{organizationId}", Ct));
        var levels = detail.RootElement.TryGetProperty("changeableLevels", out var offered)
            ? offered.Deserialize<List<OrganizationRole>>(IntegrationJsonOptions.Default)!
            : [];
        var roles = await client.GetFromJsonAsync<PaginatedResult<RoleDto>>(
            $"/api/roles/assignable?organizationId={organizationId}&page=1&pageSize=200", IntegrationJsonOptions.Default, Ct);
        Assert.Equal(roles!.Items.Count, roles.TotalCount);
        return (levels, [.. roles.Items.Select(role => role.Name)]);
    }

    /// <summary>
    /// The second-account way up: an account whose only right is org.members.manage gave Maintainer to another member and
    /// created a Contributor account at an address it chose, so it obtained the write rights it lacks. Every path that sets
    /// a level is now compared with what the caller holds; the Member level, which gives nothing beyond belonging, stays
    /// open. What the pages offer is what the server accepts.
    /// </summary>
    [Fact]
    public async Task MembersManagerAlone_GivesAndTakesNoLevelCarryingRightsItLacks()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdsec");
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "rd-only", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-smem", (RoleNames.Reader, a.OrganizationId));
        var maintainer = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-smnt", (RoleNames.Contributor, a.OrganizationId));
        var outsider = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-sout");
        var carrying = await SeedRoleAsync(factory, a.OrganizationId, [Entry(ResourceType.Server, a.ServerId, Permission.Write)]);
        var within = await SeedRoleAsync(factory, a.OrganizationId, [], [(PermissionKeys.OrganizationMembersManage, null)]);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var memberId = await MemberIdAsync(factory, member.Id, a.OrganizationId);
        var maintainerId = await MemberIdAsync(factory, maintainer.Id, a.OrganizationId);
        var name = Unique("rd-second");

        await AssertRefusedAsync("give Maintainer to another member", await SetLevelAsync(client, a.OrganizationId, memberId, OrganizationRole.Maintainer));
        await AssertRefusedAsync("add a Maintainer", await client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = outsider.Username, Role = OrganizationRole.Maintainer }, Ct));
        await AssertRefusedAsync("demote a Maintainer", await SetLevelAsync(client, a.OrganizationId, maintainerId, OrganizationRole.Member));
        await AssertRefusedAsync("remove a Maintainer", await client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{maintainerId}", Ct),
            OrganizationErrorCodes.MemberHoldsRightsNotHeld);

        Assert.Equal(OrganizationRole.Member, await LevelAsync(factory, member.Id, a.OrganizationId));
        Assert.Equal(OrganizationRole.Maintainer, await LevelAsync(factory, maintainer.Id, a.OrganizationId));
        Assert.Null(await LevelAsync(factory, outsider.Id, a.OrganizationId));

        // Belonging stays the members manager's to give and to take.
        await AssertAcceptedAsync("add a Member", await client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = outsider.Username, Role = OrganizationRole.Member }, Ct));
        await AssertAcceptedAsync("create a Reader account", await CreateAccountAsync(client, name, a.OrganizationId, RoleNames.Reader));
        await AssertAcceptedAsync("remove a Member", await client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{memberId}", Ct));

        var (levels, roles) = await OfferedAsync(client, a.OrganizationId);
        Assert.Equal([OrganizationRole.Member], levels);
        Assert.Contains(RoleNames.Reader, roles);
        Assert.Contains(within.Name, roles);
        Assert.DoesNotContain(RoleNames.Contributor, roles);
        Assert.DoesNotContain(RoleNames.OrganizationAdmin, roles);
        Assert.DoesNotContain(carrying.Name, roles);
    }

    /// <summary>The other path of the same way up: an account created at an address the caller chooses.</summary>
    [Fact]
    public async Task MembersManagerAlone_CreatesNoAccountHoldingRightsItLacks()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdacc");
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "rd-acc", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var name = Unique("rd-second");

        await AssertRefusedAsync("create a Contributor account", await CreateAccountAsync(client, name, a.OrganizationId, RoleNames.Contributor));

        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AnyAsync(user => user.Username == name, Ct));
    }

    /// <summary>Control: what counts is what the caller holds, not its level's name. A Contributor who also manages the
    /// members gives and takes Maintainer, and still not Owner.</summary>
    [Fact]
    public async Task AContributorWhoManagesTheMembers_GivesAndTakesMaintainer_NotOwner()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdctr");
        var caller = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-ctr", (RoleNames.Contributor, a.OrganizationId));
        var members = await SeedRoleAsync(factory, a.OrganizationId, [], [(PermissionKeys.OrganizationMembersManage, null)]);
        await GiveAsync(factory, caller.Id, a.OrganizationId, members.Id);
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-cmem", (RoleNames.Reader, a.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, caller.Username);
        var memberId = await MemberIdAsync(factory, member.Id, a.OrganizationId);

        await AssertAcceptedAsync("give Maintainer", await SetLevelAsync(client, a.OrganizationId, memberId, OrganizationRole.Maintainer));
        Assert.Equal(OrganizationRole.Maintainer, await LevelAsync(factory, member.Id, a.OrganizationId));
        await AssertRefusedAsync("give Owner", await SetLevelAsync(client, a.OrganizationId, memberId, OrganizationRole.Owner),
            OrganizationErrorCodes.OwnerLevelNeedsFullAdministration);
        await AssertAcceptedAsync("take Maintainer", await SetLevelAsync(client, a.OrganizationId, memberId, OrganizationRole.Member));
        await AssertAcceptedAsync("create a Contributor account", await CreateAccountAsync(client, Unique("rd-cacc"), a.OrganizationId, RoleNames.Contributor));

        var (levels, roles) = await OfferedAsync(client, a.OrganizationId);
        Assert.Equal([OrganizationRole.Member, OrganizationRole.Maintainer], levels);
        Assert.Contains(RoleNames.Contributor, roles);
        Assert.DoesNotContain(RoleNames.OrganizationAdmin, roles);
    }

    /// <summary>Taking the Owner level needs the rights it gives: the three administration permissions alone demoted and
    /// removed an Owner. An organization's administrator does both, down to the last Owner, who stays.</summary>
    [Fact]
    public async Task TheAdministrationPermissionsAlone_TakeTheOwnerLevelFromNobody_AndTheLastOwnerStays()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdtak");
        var owner = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-own1", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var second = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-own2", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var threeKeys = await IntegrationUsers.CreateAsync(
            factory.Services, "rd-take", [], a.OrganizationId, [.. PermissionCatalog.OrganizationAdministrationKeys]);
        var ownerId = await MemberIdAsync(factory, owner.Id, a.OrganizationId);
        var secondId = await MemberIdAsync(factory, second.Id, a.OrganizationId);
        const string code = OrganizationErrorCodes.OwnerLevelNeedsFullAdministration;

        using (var client = await IntegrationUsers.LoginClientAsync(factory, threeKeys.Username))
        {
            await AssertRefusedAsync("demote an Owner", await SetLevelAsync(client, a.OrganizationId, secondId, OrganizationRole.Member), code);
            await AssertRefusedAsync("remove an Owner", await client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{secondId}", Ct), code);
            Assert.Equal(OrganizationRole.Owner, await LevelAsync(factory, second.Id, a.OrganizationId));
        }

        using var ownerClient = await IntegrationUsers.LoginClientAsync(factory, owner.Username);
        Assert.Equal(Enum.GetValues<OrganizationRole>(), (await OfferedAsync(ownerClient, a.OrganizationId)).Levels);
        await AssertAcceptedAsync("an administrator demotes an Owner", await SetLevelAsync(ownerClient, a.OrganizationId, secondId, OrganizationRole.Member));
        var last = await SetLevelAsync(ownerClient, a.OrganizationId, ownerId, OrganizationRole.Member);
        Assert.Equal(HttpStatusCode.Conflict, last.StatusCode);
        Assert.Contains(OrganizationErrorCodes.LastOwner, await last.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>A right on one server gives nothing on another server, on every server, nor above its own level.</summary>
    [Fact]
    public async Task AResourceAdministrator_HandsOnWhatItHoldsOnThatResource_AndNothingWider()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdres");
        int otherServerId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var other = new Server
            {
                Name = $"{a.Marker}-second",
                Hostname = $"{a.Marker}-second.test",
                OrganizationId = a.OrganizationId,
                Status = ServerStatus.Online,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.Servers.Add(other);
            await db.SaveChangesAsync(Ct);
            otherServerId = other.Id;
        }
        var manager = await RoleManagerAsync(factory, a.OrganizationId,
            new Grant(ResourceType.Server, a.ServerId, Permission.Admin), new Grant(ResourceType.Project, a.ProjectId, Permission.Read));
        var member = await IntegrationUsers.CreateAsync(factory.Services, "rd-dlg", [], a.OrganizationId);
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var created = await client.PostAsJsonAsync("/api/roles", new CreateRoleRequest { Name = Unique("rd-dlg"), OrganizationId = a.OrganizationId }, Ct);
        await AssertAcceptedAsync("create an empty role", created);
        var role = (await created.Content.ReadFromJsonAsync<RoleDto>(IntegrationJsonOptions.Default, Ct))!;

        // What it holds, at its level and below.
        foreach (var level in new[] { Permission.Read, Permission.Admin })
            await AssertAcceptedAsync($"its server, {level}", await client.PutAsJsonAsync($"/api/roles/{role.Id}/permissions",
                Entries(Entry(ResourceType.Server, a.ServerId, level), Entry(ResourceType.Project, a.ProjectId, Permission.Read)), IntegrationJsonOptions.Default, Ct));
        await AssertAcceptedAsync("give it", await client.PostAsJsonAsync($"/api/roles/{role.Id}/users",
            new AddUserToRoleRequest { UserId = member.Id, OrganizationId = a.OrganizationId }, Ct));
        using (var memberClient = await IntegrationUsers.LoginClientAsync(factory, member.Username))
        {
            Assert.Equal(HttpStatusCode.OK, (await memberClient.GetAsync($"/api/servers/{a.ServerId}", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.GetAsync($"/api/servers/{otherServerId}", Ct)).StatusCode);
        }

        // Wider: another server, every server, a higher level on its project.
        var before = await EntriesOfAsync(factory, role.Id);
        foreach (var (label, entry) in new[]
                 {
                     ("another server", Entry(ResourceType.Server, otherServerId, Permission.Read)),
                     ("every server", Entry(ResourceType.Server, null, Permission.Read)),
                     ("a higher level", Entry(ResourceType.Project, a.ProjectId, Permission.Write))
                 })
            await AssertRefusedAsync(label, await client.PutAsJsonAsync($"/api/roles/{role.Id}/permissions", Entries(entry), IntegrationJsonOptions.Default, Ct));
        await AssertRefusedAsync("every server, by its named permission", await client.PutAsJsonAsync($"/api/roles/{role.Id}/permission-keys",
            new SetRolePermissionKeysRequest { Keys = [PermissionKeys.ServerView] }, Ct));
        Assert.Equal(before, await EntriesOfAsync(factory, role.Id));

        // And it copies, takes back and deletes what is within its rights.
        await AssertAcceptedAsync("copy it", await client.PostAsync($"/api/roles/{role.Id}/clone", null, Ct));
        await AssertAcceptedAsync("take it back", await client.DeleteAsync($"/api/roles/{role.Id}/users/{member.Id}?organizationId={a.OrganizationId}", Ct));
        await AssertAcceptedAsync("delete it", await client.DeleteAsync($"/api/roles/{role.Id}", Ct));
    }

    /// <summary>Control: an organization's administrator keeps every role action, on rights of one resource, of every
    /// resource of a type, and on named permissions, and keeps its account and member actions.</summary>
    [Fact]
    public async Task AnOrganizationAdministrator_KeepsEveryRoleAction()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdadm");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdadb");
        var owner = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-owner", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "rd-omem", (RoleNames.Reader, a.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, owner.Username);
        var role = await SeedRoleAsync(factory, a.OrganizationId, [Entry(ResourceType.Server, a.ServerId, Permission.Admin)],
            [(PermissionKeys.ServerFirewallManage, a.ServerId)]);
        var url = $"/api/roles/{role.Id}";

        await AssertAcceptedAsync("write entries", await client.PutAsJsonAsync($"{url}/permissions", Entries(
            Entry(ResourceType.Server, a.ServerId, Permission.Admin), Entry(ResourceType.Project, a.ProjectId, Permission.Admin),
            Entry(ResourceType.Pipeline, a.PipelineId, Permission.Write), Entry(ResourceType.AgentPool, null, Permission.Admin),
            Entry(ResourceType.Vault, null, Permission.Read)), IntegrationJsonOptions.Default, Ct));
        Assert.Equal(5, (await EntriesOfAsync(factory, role.Id)).Count);
        await AssertAcceptedAsync("write named permissions", await client.PutAsJsonAsync($"{url}/permission-keys",
            new SetRolePermissionKeysRequest { Keys = [.. PermissionCatalog.All.Select(definition => definition.Key)] }, Ct));
        await AssertAcceptedAsync("rename", await client.PutAsJsonAsync(url, new UpdateRoleRequest { Name = Unique("rd-ren") }, Ct));
        await AssertAcceptedAsync("copy", await client.PostAsync($"{url}/clone", null, Ct));
        await AssertAcceptedAsync("give", await client.PostAsJsonAsync($"{url}/users", new AddUserToRoleRequest { UserId = member.Id, OrganizationId = a.OrganizationId }, Ct));
        await AssertAcceptedAsync("take back", await client.DeleteAsync($"{url}/users/{member.Id}?organizationId={a.OrganizationId}", Ct));

        // A resource of another organization, or one no organization owns, keeps its own refusal (400) and its reason.
        foreach (var entry in new[] { Entry(ResourceType.Server, b.ServerId, Permission.Read), Entry(ResourceType.Docker, null, Permission.Read) })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{url}/permissions", Entries(entry), IntegrationJsonOptions.Default, Ct)).StatusCode);

        await AssertAcceptedAsync("delete", await client.DeleteAsync(url, Ct));
        var name = Unique("rd-newown");
        await AssertAcceptedAsync("create an Organization Admin", await client.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = name,
            Email = $"{name}@delegation.test",
            OrganizationRoles = [new OrganizationRoleAssignmentDto { OrganizationId = a.OrganizationId, Role = RoleNames.OrganizationAdmin }]
        }, IntegrationJsonOptions.Default, Ct));
        await AssertAcceptedAsync("give the Owner level", await client.PutAsJsonAsync(
            $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, member.Id, a.OrganizationId)}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct));
    }
}
