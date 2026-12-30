// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Organizations;
using Microsoft.Extensions.DependencyInjection;
using Grant = Aetheus.Back.IntegrationTests.IntegrationUsers.Grant;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// AET-55: every action on a role whose right is limited to one resource, by a role manager who holds that right on every
/// resource of the type, on that resource, on another one only, or not at all. The first two may, the last two may not.
/// A role is created empty, or with named permissions, which reach every resource: only the first may create that one.
/// Real HTTP, real roles, real PostgreSQL.
/// </summary>
public sealed class RoleResourceRightsMatrixIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    public enum Held { OnEveryResource, OnTheSameResource, OnAnotherResource, NotAtAll }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..28];

    public static TheoryData<ResourceType, Held> Cases()
    {
        var cases = new TheoryData<ResourceType, Held>();
        foreach (var type in new[] { ResourceType.Server, ResourceType.Project, ResourceType.Pipeline })
            foreach (var held in Enum.GetValues<Held>())
                cases.Add(type, held);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryRoleAction_NeedsTheRightOnThatResource(ResourceType type, Held held)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rdmx");
        var (resourceId, anotherId) = await ResourcesAsync(factory, tenant, type);
        Grant[] grants = held switch
        {
            Held.OnEveryResource => [new Grant(type, null, Permission.Admin)],
            Held.OnTheSameResource => [new Grant(type, resourceId, Permission.Admin)],
            Held.OnAnotherResource => [new Grant(type, anotherId, Permission.Admin)],
            _ => []
        };
        var manager = await IntegrationUsers.CreateAsync(
            factory.Services, "rx-mgr", grants, tenant.OrganizationId, [PermissionKeys.OrganizationRolesManage]);
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "rx-mem", (RoleNames.Reader, tenant.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, manager.Username);
        var viewKey = type switch
        {
            ResourceType.Server => PermissionKeys.ServerView,
            ResourceType.Project => PermissionKeys.ProjectView,
            _ => PermissionKeys.PipelineView
        };

        // One role per action, so that no answer depends on another one.
        async Task<string> UrlAsync(bool carrying = true, bool given = false) =>
            $"/api/roles/{await SeedRoleAsync(factory, tenant.OrganizationId, carrying ? (type, resourceId) : null, given ? member.Id : null)}";
        var membership = new AddUserToRoleRequest { UserId = member.Id, OrganizationId = tenant.OrganizationId };
        var entry = new ResourcePermissionEntry { ResourceType = type, ResourceId = resourceId, Permission = Permission.Admin };
        var actual = new Dictionary<string, string>
        {
            ["create with the named permission"] = await AnswerAsync(client.PostAsJsonAsync("/api/roles",
                new CreateRoleRequest { Name = Unique("rx-new"), OrganizationId = tenant.OrganizationId, PermissionKeys = [viewKey] }, Ct)),
            ["create empty"] = await AnswerAsync(client.PostAsJsonAsync("/api/roles",
                new CreateRoleRequest { Name = Unique("rx-new"), OrganizationId = tenant.OrganizationId }, Ct)),
            ["give the right"] = await AnswerAsync(client.PutAsJsonAsync($"{await UrlAsync(carrying: false)}/permissions",
                new SetResourcePermissionsRequest { Permissions = [entry] }, IntegrationJsonOptions.Default, Ct)),
            ["withdraw the right"] = await AnswerAsync(client.PutAsJsonAsync($"{await UrlAsync()}/permissions",
                new SetResourcePermissionsRequest { Permissions = [] }, IntegrationJsonOptions.Default, Ct)),
            ["clone"] = await AnswerAsync(client.PostAsync($"{await UrlAsync()}/clone", null, Ct)),
            ["assign"] = await AnswerAsync(client.PostAsJsonAsync($"{await UrlAsync()}/users", membership, Ct)),
            ["remove"] = await AnswerAsync(client.DeleteAsync(
                $"{await UrlAsync(given: true)}/users/{member.Id}?organizationId={tenant.OrganizationId}", Ct)),
            ["delete"] = await AnswerAsync(client.DeleteAsync(await UrlAsync(), Ct)),
        };

        const string accepted = "accepted";
        const string refused = $"403 {OrganizationErrorCodes.RoleRightsNotHeld}";
        var onTheResource = held is Held.OnEveryResource or Held.OnTheSameResource ? accepted : refused;
        var expected = actual.Keys.ToDictionary(action => action, action => action switch
        {
            "create empty" => accepted,
            "create with the named permission" => held is Held.OnEveryResource ? accepted : refused,
            _ => onTheResource
        });
        Assert.Equal(
            expected.Select(pair => $"{pair.Key}: {pair.Value}"),
            actual.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static async Task<string> AnswerAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        if (response.IsSuccessStatusCode) return "accepted";
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (response.StatusCode != HttpStatusCode.Forbidden) return $"{(int)response.StatusCode} {body}";
        return $"403 {JsonSerializer.Deserialize<ApiError>(body, IntegrationJsonOptions.Default)?.Code}";
    }

    /// <summary>The tenant's resource of this type, and a second one of the same organization.</summary>
    private static async Task<(int Id, int AnotherId)> ResourcesAsync(
        AetheusWebApplicationFactory factory, RbacAuditSeed.Tenant tenant, ResourceType type)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        switch (type)
        {
            case ResourceType.Server:
                var server = new Server
                {
                    Name = $"{tenant.Marker}-second",
                    Hostname = $"{tenant.Marker}-second.test",
                    OrganizationId = tenant.OrganizationId,
                    Status = ServerStatus.Online,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                db.Servers.Add(server);
                await db.SaveChangesAsync(Ct);
                return (tenant.ServerId, server.Id);
            case ResourceType.Project:
                var project = new Project { Name = $"{tenant.Marker}-second", OrganizationId = tenant.OrganizationId };
                db.Projects.Add(project);
                await db.SaveChangesAsync(Ct);
                return (tenant.ProjectId, project.Id);
            default:
                var pipeline = new Pipeline
                {
                    Name = $"{tenant.Marker}-second",
                    ProjectId = tenant.ProjectId,
                    YamlDefinition = RbacAuditSeed.PipelineYaml,
                    CreatedByUsername = "admin"
                };
                db.Pipelines.Add(pipeline);
                await db.SaveChangesAsync(Ct);
                return (tenant.PipelineId, pipeline.Id);
        }
    }

    /// <summary>A role as a full administrator would have made it, held by <paramref name="holderId"/> when one is named.</summary>
    private static async Task<int> SeedRoleAsync(
        AetheusWebApplicationFactory factory, int organizationId, (ResourceType Type, int ResourceId)? right, int? holderId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var role = new Role { Name = Unique("rx-role"), Description = "seeded", OrganizationId = organizationId };
        if (right is { } carried)
            role.ResourcePermissions.Add(new ResourcePermission { ResourceType = carried.Type, ResourceId = carried.ResourceId, Permission = Permission.Admin });
        db.Roles.Add(role);
        await db.SaveChangesAsync(Ct);
        if (holderId is { } userId)
        {
            db.UserOrganizationRoles.Add(new UserOrganizationRole { UserId = userId, OrganizationId = organizationId, RoleId = role.Id });
            await db.SaveChangesAsync(Ct);
        }
        return role.Id;
    }
}
