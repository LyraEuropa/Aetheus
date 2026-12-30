// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Organizations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// O-21 (owner order of 2026-12-11, "user, role and organization management does not work well"): every action on
/// users, organizations and memberships, through HTTP on the real host and PostgreSQL, as each role that may or may
/// not do it. A site Admin creates, promotes, demotes and deletes accounts and organizations; an organization's
/// administrator (Owner) manages its organization's members only; a holder of org.members.manage alone never gives
/// nor takes the Owner level; a Contributor or a Reader changes nothing. Every refusal of a business rule carries
/// its reason.
/// </summary>
public sealed class IdentityAdministrationMatrixIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..28];

    private static CreateUserRequest NewUser(string prefix, List<string>? roles = null, params (int OrganizationId, string Role)[] held)
    {
        var name = Unique(prefix);
        return new CreateUserRequest
        {
            Username = name,
            Email = $"{name}@matrix.test",
            Roles = roles ?? [],
            OrganizationRoles = [.. held.Select(item => new OrganizationRoleAssignmentDto { OrganizationId = item.OrganizationId, Role = item.Role })]
        };
    }

    private static UpdateUserRequest Update(UserDto user, List<string> roles, bool? isActive = null) => new()
    {
        Username = user.Username,
        Email = user.Email,
        IsActive = isActive ?? user.IsActive,
        MustChangePassword = user.MustChangePassword,
        Roles = roles
    };

    private static async Task<UserDto> CreatedAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<UserDto>(IntegrationJsonOptions.Default, Ct))!;
    }

    private static async Task<ApiError> RefusalAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"expected {expected}, got {response.StatusCode} {body}");
        var error = await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct);
        Assert.False(string.IsNullOrWhiteSpace(error?.Message), $"the refusal says no reason: {body}");
        return error!;
    }

    private static async Task<int> MemberIdAsync(AetheusWebApplicationFactory factory, int userId, int organizationId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OrganizationMembers.Where(member => member.UserId == userId && member.OrganizationId == organizationId)
            .Select(member => member.Id).SingleAsync(Ct);
    }

    private static async Task<OrganizationRole?> LevelAsync(AetheusWebApplicationFactory factory, int userId, int organizationId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OrganizationMembers.Where(member => member.UserId == userId && member.OrganizationId == organizationId)
            .Select(member => (OrganizationRole?)member.Role).SingleOrDefaultAsync(Ct);
    }

    private static async Task<int> NewOrganizationAsync(HttpClient admin, string prefix)
    {
        var response = await admin.PostAsJsonAsync("/api/organizations", new CreateOrganizationRequest { Name = Unique(prefix) }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<OrganizationDto>(IntegrationJsonOptions.Default, Ct))!.Id;
    }

    /// <summary>The site Admin creates a user and an administrator, promotes a user to Admin, demotes an
    /// administrator, deactivates and reactivates an account, and deletes accounts; its own account is never
    /// demoted, deactivated nor deleted, each refusal saying why.</summary>
    [Fact]
    public async Task SiteAdmin_CreatesPromotesDemotesDeactivatesAndDeletesAccounts_ButNeverItsOwn()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var plain = await CreatedAsync(await admin.PostAsJsonAsync("/api/users", NewUser("m-plain"), IntegrationJsonOptions.Default, Ct));
        Assert.Empty(plain.Roles);
        var administrator = await CreatedAsync(await admin.PostAsJsonAsync("/api/users", NewUser("m-adm", [RoleNames.Admin]), IntegrationJsonOptions.Default, Ct));
        Assert.Equal([RoleNames.Admin], administrator.Roles);

        // Promote, then demote: the detail read back says so each time.
        var promoted = await admin.PutAsJsonAsync($"/api/users/{plain.Id}", Update(plain, [RoleNames.Admin]), IntegrationJsonOptions.Default, Ct);
        Assert.True(promoted.IsSuccessStatusCode, await promoted.Content.ReadAsStringAsync(Ct));
        Assert.Equal([RoleNames.Admin], (await admin.GetFromJsonAsync<UserDto>($"/api/users/{plain.Id}", IntegrationJsonOptions.Default, Ct))!.Roles);
        var demoted = await admin.PutAsJsonAsync($"/api/users/{administrator.Id}", Update(administrator, []), IntegrationJsonOptions.Default, Ct);
        Assert.True(demoted.IsSuccessStatusCode, await demoted.Content.ReadAsStringAsync(Ct));
        Assert.Empty((await admin.GetFromJsonAsync<UserDto>($"/api/users/{administrator.Id}", IntegrationJsonOptions.Default, Ct))!.Roles);

        // Deactivate and reactivate.
        var deactivated = await admin.PutAsJsonAsync($"/api/users/{administrator.Id}", Update(administrator, [], isActive: false), IntegrationJsonOptions.Default, Ct);
        Assert.True(deactivated.IsSuccessStatusCode, await deactivated.Content.ReadAsStringAsync(Ct));
        Assert.False((await admin.GetFromJsonAsync<UserDto>($"/api/users/{administrator.Id}", IntegrationJsonOptions.Default, Ct))!.IsActive);
        var reactivated = await admin.PutAsJsonAsync($"/api/users/{administrator.Id}", Update(administrator, [], isActive: true), IntegrationJsonOptions.Default, Ct);
        Assert.True(reactivated.IsSuccessStatusCode, await reactivated.Content.ReadAsStringAsync(Ct));

        // Its own account: never demoted, deactivated nor deleted, and the refusal names the rule.
        var me = (await admin.GetFromJsonAsync<UserDto>("/api/users/me", IntegrationJsonOptions.Default, Ct))!;
        var selfDemotion = await RefusalAsync(
            await admin.PutAsJsonAsync($"/api/users/{me.Id}", Update(me, []), IntegrationJsonOptions.Default, Ct), HttpStatusCode.BadRequest);
        Assert.Equal(UserErrorCodes.OwnAccount, selfDemotion.Code);
        var selfDeactivation = await RefusalAsync(
            await admin.PutAsJsonAsync($"/api/users/{me.Id}", Update(me, me.Roles, isActive: false), IntegrationJsonOptions.Default, Ct), HttpStatusCode.BadRequest);
        Assert.Equal(UserErrorCodes.OwnAccount, selfDeactivation.Code);
        var selfDeletion = await RefusalAsync(await admin.DeleteAsync($"/api/users/{me.Id}", Ct), HttpStatusCode.BadRequest);
        Assert.Equal(UserErrorCodes.OwnAccount, selfDeletion.Code);
        Assert.Equal([RoleNames.Admin], (await admin.GetFromJsonAsync<UserDto>($"/api/users/{me.Id}", IntegrationJsonOptions.Default, Ct))!.Roles);

        // Delete: the plain user (now an administrator) and the demoted one.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{plain.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{administrator.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/users/{plain.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/users/{plain.Id}", Ct)).StatusCode);
    }

    /// <summary>An account that has lived (signed in, kept a preference, made a personal access token, joined an
    /// organization) is deleted like a fresh one: its own rows go with it, nothing answers a server error.</summary>
    [Fact]
    public async Task SiteAdmin_DeletesAnAccountThatHasSignedInAndOwnsRows()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var organizationId = await NewOrganizationAsync(admin, "m-del");
        var created = await CreatedAsync(await admin.PostAsJsonAsync("/api/users",
            NewUser("m-lived", null, (organizationId, RoleNames.Contributor)), IntegrationJsonOptions.Default, Ct));
        await IntegrationUsers.SetPasswordAsync(factory.Services, created.Id, IntegrationUsers.Password);
        using (var lived = await IntegrationUsers.LoginClientAsync(factory, created.Username))
        {
            var preference = await lived.PutAsJsonAsync("/api/users/me/preferences/o21.matrix",
                new SaveUserPreferenceRequest { Value = "\"kept\"", UpdatedAt = DateTimeOffset.UtcNow }, IntegrationJsonOptions.Default, Ct);
            Assert.True(preference.IsSuccessStatusCode, $"{preference.StatusCode} {await preference.Content.ReadAsStringAsync(Ct)}");
            var token = await lived.PostAsJsonAsync("/api/personal-access-tokens",
                new CreatePersonalAccessTokenRequest { Name = "o21" }, IntegrationJsonOptions.Default, Ct);
            Assert.True(token.IsSuccessStatusCode, $"{token.StatusCode} {await token.Content.ReadAsStringAsync(Ct)}");
        }

        var deleted = await admin.DeleteAsync($"/api/users/{created.Id}", Ct);
        Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, $"{deleted.StatusCode} {await deleted.Content.ReadAsStringAsync(Ct)}");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Users.AnyAsync(user => user.Id == created.Id, Ct));
        Assert.False(await db.OrganizationMembers.AnyAsync(member => member.UserId == created.Id, Ct));
        Assert.False(await db.UserOrganizationRoles.AnyAsync(role => role.UserId == created.Id, Ct));
    }

    /// <summary>The site Admin creates, renames and deletes organizations, an empty one and one holding projects
    /// and servers; a name already used is refused with its reason.</summary>
    [Fact]
    public async Task SiteAdmin_CreatesRenamesAndDeletesOrganizations_AndAnOrganizationStillOwningResourcesIsRefusedWithItsReason()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var name = Unique("m-org");
        var created = await admin.PostAsJsonAsync("/api/organizations", new CreateOrganizationRequest { Name = name }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var organization = (await created.Content.ReadFromJsonAsync<OrganizationDto>(IntegrationJsonOptions.Default, Ct))!;
        await RefusalAsync(await admin.PostAsJsonAsync("/api/organizations", new CreateOrganizationRequest { Name = name }, Ct), HttpStatusCode.Conflict);

        var renamed = await admin.PutAsJsonAsync($"/api/organizations/{organization.Id}",
            new UpdateOrganizationRequest { Name = $"{name}-r", Description = "renamed" }, Ct);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal($"{name}-r", (await renamed.Content.ReadFromJsonAsync<OrganizationDto>(IntegrationJsonOptions.Default, Ct))!.Name);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/organizations/{organization.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/organizations/{organization.Id}", Ct)).StatusCode);

        // An organization that holds a project, a server, a pipeline and members: its resources are never deleted with
        // it, so the deletion is refused with its reason (it answered a server error before O-21), and nothing goes.
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mdel");
        await RbacAuditSeed.CreateUserAsync(factory.Services, "m-own", (RoleNames.OrganizationAdmin, tenant.OrganizationId));
        var full = await RefusalAsync(await admin.DeleteAsync($"/api/organizations/{tenant.OrganizationId}", Ct), HttpStatusCode.Conflict);
        Assert.Equal(OrganizationErrorCodes.StillOwnsResources, full.Code);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/organizations/{tenant.OrganizationId}", Ct)).StatusCode);
    }

    /// <summary>The site Admin adds a member, promotes it to Owner, demotes it, removes it; the last Owner is never
    /// demoted nor removed, the refusal carrying its code.</summary>
    [Fact]
    public async Task SiteAdmin_ManagesMembers_AndKeepsTheLastOwner()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var organizationId = await NewOrganizationAsync(admin, "m-mem");
        var first = await CreatedAsync(await admin.PostAsJsonAsync("/api/users", NewUser("m-first"), IntegrationJsonOptions.Default, Ct));
        var second = await CreatedAsync(await admin.PostAsJsonAsync("/api/users", NewUser("m-second"), IntegrationJsonOptions.Default, Ct));

        var added = await admin.PostAsJsonAsync($"/api/organizations/{organizationId}/members",
            new AddOrganizationMemberRequest { UserId = first.Id, Role = OrganizationRole.Owner }, Ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var firstMember = (await added.Content.ReadFromJsonAsync<OrganizationMemberDto>(IntegrationJsonOptions.Default, Ct))!;
        await RefusalAsync(await admin.PostAsJsonAsync($"/api/organizations/{organizationId}/members",
            new AddOrganizationMemberRequest { UserId = first.Id, Role = OrganizationRole.Member }, Ct), HttpStatusCode.Conflict);

        // The only Owner: neither demoted nor removed.
        var demoteLast = await RefusalAsync(await admin.PutAsJsonAsync($"/api/organizations/{organizationId}/members/{firstMember.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Member }, Ct), HttpStatusCode.Conflict);
        Assert.Equal(OrganizationErrorCodes.LastOwner, demoteLast.Code);
        var removeLast = await RefusalAsync(await admin.DeleteAsync($"/api/organizations/{organizationId}/members/{firstMember.Id}", Ct), HttpStatusCode.Conflict);
        Assert.Equal(OrganizationErrorCodes.LastOwner, removeLast.Code);

        // A second member promoted to Owner, then the first one demoted and removed.
        var secondAdded = await admin.PostAsJsonAsync($"/api/organizations/{organizationId}/members",
            new AddOrganizationMemberRequest { UserId = second.Id, Role = OrganizationRole.Member }, Ct);
        var secondMember = (await secondAdded.Content.ReadFromJsonAsync<OrganizationMemberDto>(IntegrationJsonOptions.Default, Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/organizations/{organizationId}/members/{secondMember.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/organizations/{organizationId}/members/{firstMember.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Maintainer }, Ct)).StatusCode);
        Assert.Equal(OrganizationRole.Maintainer, await LevelAsync(factory, first.Id, organizationId));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/organizations/{organizationId}/members/{firstMember.Id}", Ct)).StatusCode);
        Assert.Null(await LevelAsync(factory, first.Id, organizationId));

        // The user page's organization roles give and take the same memberships.
        var viaUser = await admin.PutAsJsonAsync($"/api/users/{first.Id}", Update(first, []) with
        {
            OrganizationRoles = [new OrganizationRoleAssignmentDto { OrganizationId = organizationId, Role = RoleNames.Contributor }]
        }, IntegrationJsonOptions.Default, Ct);
        Assert.True(viaUser.IsSuccessStatusCode, await viaUser.Content.ReadAsStringAsync(Ct));
        Assert.Equal(OrganizationRole.Maintainer, await LevelAsync(factory, first.Id, organizationId));
    }

    /// <summary>An organization's administrator (Owner) adds a member by login, changes its level up to Owner,
    /// demotes another Owner and removes members of its organization; it touches no account, no organization and
    /// no member of another organization.</summary>
    [Fact]
    public async Task OrganizationOwner_ManagesItsMembers_AndNothingElse()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mowa");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mowb");
        var owner = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-owner", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var memberOfB = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-ofb", (RoleNames.Reader, b.OrganizationId));
        var newcomer = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-new");
        using var client = await IntegrationUsers.LoginClientAsync(factory, owner.Username);

        var added = await client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = newcomer.Username, Role = OrganizationRole.Member }, Ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var member = (await added.Content.ReadFromJsonAsync<OrganizationMemberDto>(IntegrationJsonOptions.Default, Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{member.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)).StatusCode);
        Assert.Equal(OrganizationRole.Owner, await LevelAsync(factory, newcomer.Id, a.OrganizationId));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{member.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Maintainer }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{member.Id}", Ct)).StatusCode);

        // Its own last Owner level stays.
        var self = await MemberIdAsync(factory, owner.Id, a.OrganizationId);
        Assert.Equal(OrganizationErrorCodes.LastOwner, (await RefusalAsync(await client.DeleteAsync(
            $"/api/organizations/{a.OrganizationId}/members/{self}", Ct), HttpStatusCode.Conflict)).Code);

        // Accounts are the site Admin's: no read, change, promotion nor deletion of one.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/users/{newcomer.Id}", Ct)).StatusCode);
        var promote = new UpdateUserRequest { Username = newcomer.Username, Email = $"{newcomer.Username}@x.test", IsActive = true, Roles = [RoleNames.Admin] };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/users/{newcomer.Id}", promote, IntegrationJsonOptions.Default, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/users/{newcomer.Id}", Ct)).StatusCode);
        // Organizations are the site Admin's to create, rename and delete.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/organizations", new CreateOrganizationRequest { Name = Unique("m-x") }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}", new UpdateOrganizationRequest { Name = Unique("m-y") }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/organizations/{a.OrganizationId}", Ct)).StatusCode);
        // Organization B is out of reach.
        var memberOfBId = await MemberIdAsync(factory, memberOfB.Id, b.OrganizationId);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/organizations/{b.OrganizationId}/members/{memberOfBId}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/organizations/{b.OrganizationId}/members/{memberOfBId}", Ct)).StatusCode);
        Assert.Equal(OrganizationRole.Member, await LevelAsync(factory, memberOfB.Id, b.OrganizationId));
    }

    /// <summary>A role holding org.members.manage alone (no other organization administration key) adds members at the
    /// Member level, but never gives Maintainer nor the Owner level (to itself included), never takes the latter from an
    /// Owner, and never creates an account holding Organization Admin: each would give it more than it holds.</summary>
    [Fact]
    public async Task MembersManagerAlone_NeverGivesNorTakesTheOwnerLevel()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mmgr");
        var owner = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-own2", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "m-mgr", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        var newcomer = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-new2");
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);

        // What it may do.
        var added = await client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = newcomer.Username, Role = OrganizationRole.Member }, Ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var member = (await added.Content.ReadFromJsonAsync<OrganizationMemberDto>(IntegrationJsonOptions.Default, Ct))!;
        // Owner decision 2026-12-24: Maintainer gives write rights it does not hold.
        await AssertRefusedAsync("give Maintainer", await client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{member.Id}",
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Maintainer }, Ct), OrganizationErrorCodes.RoleRightsNotHeld);

        // What it may not either: the Owner level, given or taken, its own included.
        var self = await MemberIdAsync(factory, manager.Id, a.OrganizationId);
        var ownerMember = await MemberIdAsync(factory, owner.Id, a.OrganizationId);
        var refusals = new (string Label, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("promote itself", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{self}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)),
            ("promote a member", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{member.Id}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)),
            ("demote the Owner", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{ownerMember}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Member }, Ct)),
            ("remove the Owner", () => client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{ownerMember}", Ct)),
            ("create an Organization Admin", () => client.PostAsJsonAsync("/api/users",
                NewUser("m-esc", null, (a.OrganizationId, RoleNames.OrganizationAdmin)), IntegrationJsonOptions.Default, Ct)),
        };
        foreach (var (label, send) in refusals)
        {
            var response = await send();
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: {response.StatusCode} {body}");
            var error = System.Text.Json.JsonSerializer.Deserialize<ApiError>(body, IntegrationJsonOptions.Default);
            Assert.True(error?.Code == OrganizationErrorCodes.OwnerLevelNeedsFullAdministration, $"{label}: {body}");
        }
        // A newcomer added as Owner is refused the same way, before it becomes a member.
        var other = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-new3");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
            new AddOrganizationMemberRequest { UserLogin = other.Username, Role = OrganizationRole.Owner }, Ct)).StatusCode);

        Assert.Equal(OrganizationRole.Member, await LevelAsync(factory, manager.Id, a.OrganizationId));
        Assert.Equal(OrganizationRole.Member, await LevelAsync(factory, newcomer.Id, a.OrganizationId));
        Assert.Equal(OrganizationRole.Owner, await LevelAsync(factory, owner.Id, a.OrganizationId));
        Assert.Null(await LevelAsync(factory, other.Id, a.OrganizationId));
    }

    private static async Task<RoleDto> NewOrganizationRoleAsync(HttpClient client, int organizationId, string prefix, params string[] keys)
    {
        var response = await client.PostAsJsonAsync("/api/roles",
            new CreateRoleRequest { Name = Unique(prefix), OrganizationId = organizationId, PermissionKeys = [.. keys] }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<RoleDto>(IntegrationJsonOptions.Default, Ct))!;
    }

    private static async Task AssertRefusedAsync(string label, HttpResponseMessage response, string code)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: {response.StatusCode} {body}");
        var error = System.Text.Json.JsonSerializer.Deserialize<ApiError>(body, IntegrationJsonOptions.Default);
        Assert.True(error?.Code == code, $"{label}: {body}");
    }

    /// <summary>
    /// The two-hop escalation found by the O-21 review: a holder of org.members.manage alone created an account (with an
    /// e-mail it controls) holding the organization's own role that carries org.roles.manage; that account built a role
    /// with every key, gave it to itself, and then held full administration (the Owner level next). A caller now gives,
    /// takes, writes or deletes only a role whose permissions it holds itself in that organization, and removes only a
    /// member whose roles it could have given; of the membership levels, only Member (belonging) stays the members manager's.
    /// </summary>
    [Fact]
    public async Task NoCaller_GivesTakesOrWritesARoleWithRightsItDoesNotHold()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mesc");
        var rolesRole = await NewOrganizationRoleAsync(admin, a.OrganizationId, "m-rolesmgr", PermissionKeys.OrganizationRolesManage);
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "m-mgr3", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        using var managerClient = await IntegrationUsers.LoginClientAsync(factory, manager.Username);

        // Hop 1: an account holding the role manager role, created by the members manager.
        await AssertRefusedAsync("create an account with a role carrying rights the caller lacks", await managerClient.PostAsJsonAsync("/api/users",
            NewUser("m-hop1", null, (a.OrganizationId, rolesRole.Name)), IntegrationJsonOptions.Default, Ct),
            OrganizationErrorCodes.RoleRightsNotHeld);
        // Belonging (the Member level, Reader) stays its own to give.
        await CreatedAsync(await managerClient.PostAsJsonAsync("/api/users",
            NewUser("m-reader", null, (a.OrganizationId, RoleNames.Reader)), IntegrationJsonOptions.Default, Ct));

        // Hop 2: a holder of org.roles.manage alone neither writes nor gives a role with rights it lacks.
        var roleManager = await IntegrationUsers.CreateAsync(factory.Services, "m-rmgr", [], a.OrganizationId, [PermissionKeys.OrganizationRolesManage]);
        using var roleManagerClient = await IntegrationUsers.LoginClientAsync(factory, roleManager.Username);
        await AssertRefusedAsync("create a role with every key", await roleManagerClient.PostAsJsonAsync("/api/roles",
            new CreateRoleRequest { Name = Unique("m-all"), OrganizationId = a.OrganizationId, PermissionKeys = [.. PermissionCatalog.OrganizationAdministrationKeys] }, Ct),
            OrganizationErrorCodes.RoleRightsNotHeld);
        var empty = await NewOrganizationRoleAsync(roleManagerClient, a.OrganizationId, "m-empty");
        await AssertRefusedAsync("write every key into a role", await roleManagerClient.PutAsJsonAsync($"/api/roles/{empty.Id}/permission-keys",
            new SetRolePermissionKeysRequest { Keys = [.. PermissionCatalog.OrganizationAdministrationKeys] }, Ct),
            OrganizationErrorCodes.RoleRightsNotHeld);
        var membersRole = await NewOrganizationRoleAsync(admin, a.OrganizationId, "m-membersmgr", PermissionKeys.OrganizationMembersManage);
        await AssertRefusedAsync("give itself a role with a right it lacks", await roleManagerClient.PostAsJsonAsync($"/api/roles/{membersRole.Id}/users",
            new AddUserToRoleRequest { UserId = roleManager.Id, OrganizationId = a.OrganizationId }, Ct),
            OrganizationErrorCodes.RoleRightsNotHeld);
        await AssertRefusedAsync("delete a role with a right it lacks", await roleManagerClient.DeleteAsync($"/api/roles/{membersRole.Id}", Ct),
            OrganizationErrorCodes.RoleRightsNotHeld);
        // A role within its own rights stays its to write and give.
        Assert.Equal(HttpStatusCode.NoContent, (await roleManagerClient.PutAsJsonAsync($"/api/roles/{empty.Id}/permission-keys",
            new SetRolePermissionKeysRequest { Keys = [PermissionKeys.OrganizationRolesManage] }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await roleManagerClient.PostAsJsonAsync($"/api/roles/{empty.Id}/users",
            new AddUserToRoleRequest { UserId = roleManager.Id, OrganizationId = a.OrganizationId }, Ct)).StatusCode);
    }

    /// <summary>O-21 review: removing a member takes every role it holds in the organization, so a members manager removes
    /// no holder of a role carrying rights it lacks (an administration role included); the site Admin does.</summary>
    [Fact]
    public async Task MembersManager_RemovesNoHolderOfRightsItLacks()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mrem");
        var manager = await IntegrationUsers.CreateAsync(factory.Services, "m-mgr4", [], a.OrganizationId, [PermissionKeys.OrganizationMembersManage]);
        using var managerClient = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var rightsHolder = await IntegrationUsers.CreateAsync(factory.Services, "m-holder", [], a.OrganizationId, [PermissionKeys.OrganizationRolesManage]);
        await AssertRefusedAsync("remove a member holding a right the caller lacks", await managerClient.DeleteAsync(
            $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, rightsHolder.Id, a.OrganizationId)}", Ct),
            OrganizationErrorCodes.MemberHoldsRightsNotHeld);
        Assert.Equal(OrganizationRole.Member, await LevelAsync(factory, rightsHolder.Id, a.OrganizationId));
        // The site Admin does.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(
            $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, rightsHolder.Id, a.OrganizationId)}", Ct)).StatusCode);
        // A plain member (the Member level only) stays the members manager's to remove.
        var plain = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-plain2", (RoleNames.Reader, a.OrganizationId));
        Assert.Equal(HttpStatusCode.NoContent, (await managerClient.DeleteAsync(
            $"/api/organizations/{a.OrganizationId}/members/{await MemberIdAsync(factory, plain.Id, a.OrganizationId)}", Ct)).StatusCode);
    }

    /// <summary>A Contributor and a Reader of the organization change nothing about users, organizations nor
    /// members.</summary>
    [Theory]
    [InlineData(RoleNames.Contributor)]
    [InlineData(RoleNames.Reader)]
    public async Task ContributorOrReader_ChangesNoUserOrganizationNorMember(string role)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "mro");
        var owner = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-own3", (RoleNames.OrganizationAdmin, a.OrganizationId));
        var caller = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-call", (role, a.OrganizationId));
        var outsider = await RbacAuditSeed.CreateUserAsync(factory.Services, "m-out");
        using var client = await IntegrationUsers.LoginClientAsync(factory, caller.Username);
        var ownerMember = await MemberIdAsync(factory, owner.Id, a.OrganizationId);
        var self = await MemberIdAsync(factory, caller.Id, a.OrganizationId);

        var attempts = new (string Label, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("list users", () => client.GetAsync("/api/users", Ct)),
            ("create a user", () => client.PostAsJsonAsync("/api/users", NewUser("m-ro", null, (a.OrganizationId, RoleNames.Reader)), IntegrationJsonOptions.Default, Ct)),
            ("promote to Admin", () => client.PutAsJsonAsync($"/api/users/{caller.Id}",
                new UpdateUserRequest { Username = caller.Username, Email = $"{caller.Username}@x.test", IsActive = true, Roles = [RoleNames.Admin] }, IntegrationJsonOptions.Default, Ct)),
            ("delete a user", () => client.DeleteAsync($"/api/users/{outsider.Id}", Ct)),
            ("create an organization", () => client.PostAsJsonAsync("/api/organizations", new CreateOrganizationRequest { Name = Unique("m-ro") }, Ct)),
            ("rename the organization", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}", new UpdateOrganizationRequest { Name = Unique("m-rn") }, Ct)),
            ("delete the organization", () => client.DeleteAsync($"/api/organizations/{a.OrganizationId}", Ct)),
            ("read the members", () => client.GetAsync($"/api/organizations/{a.OrganizationId}", Ct)),
            ("add a member", () => client.PostAsJsonAsync($"/api/organizations/{a.OrganizationId}/members",
                new AddOrganizationMemberRequest { UserLogin = outsider.Username, Role = OrganizationRole.Member }, Ct)),
            ("promote itself", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{self}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, Ct)),
            ("demote the Owner", () => client.PutAsJsonAsync($"/api/organizations/{a.OrganizationId}/members/{ownerMember}",
                new UpdateOrganizationMemberRequest { Role = OrganizationRole.Member }, Ct)),
            ("remove the Owner", () => client.DeleteAsync($"/api/organizations/{a.OrganizationId}/members/{ownerMember}", Ct)),
        };
        foreach (var (label, send) in attempts)
        {
            var response = await send();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{role} {label}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }
        Assert.Equal(OrganizationRole.Owner, await LevelAsync(factory, owner.Id, a.OrganizationId));
        Assert.Equal(RoleNames.MembershipFor(role), await LevelAsync(factory, caller.Id, a.OrganizationId));
        Assert.Null(await LevelAsync(factory, outsider.Id, a.OrganizationId));
    }
}
