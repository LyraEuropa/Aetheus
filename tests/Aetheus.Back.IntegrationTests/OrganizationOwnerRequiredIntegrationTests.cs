// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-2 (orchestrator decision 2026-12-26): with an organization chosen, nothing is created that belongs to no
/// organization, nor loses its owner; an account created then is one of its members. With every organization chosen, a
/// site Admin still creates for the whole platform. Real HTTP, real PostgreSQL.
/// </summary>
public sealed class OrganizationOwnerRequiredIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every resource the API lets a caller create without an owner.</summary>
    public static TheoryData<string> Ownerless => ["vaults", "variable-libraries", "environments", "pipelines", "service-connections", "package-feeds", "roles"];

    /// <summary>Those whose update carries the owner.</summary>
    public static TheoryData<string> Movable => ["vaults", "variable-libraries", "environments", "pipelines"];

    private static string Name() => $"zz-own-{Guid.NewGuid():N}"[..30];

    private static object Body(string kind, string name, int? projectId = null, int? environmentId = null) => kind switch
    {
        "vaults" => new CreateVaultRequest { Name = name, ProjectId = projectId, EnvironmentId = environmentId },
        "variable-libraries" => new CreateVariableLibraryRequest { Name = name, ProjectId = projectId, EnvironmentId = environmentId },
        "environments" => new CreateEnvironmentRequest { Name = name, ProjectId = projectId },
        "pipelines" => new CreatePipelineRequest { Name = name, YamlDefinition = RbacAuditSeed.PipelineYaml, ProjectId = projectId, EnvironmentId = environmentId },
        "service-connections" => new CreateServiceConnectionRequest { Name = name, Type = ServiceConnectionType.GitHub, ConfigurationJson = "{}", ProjectId = projectId },
        "package-feeds" => new CreatePackageFeedRequest { Name = name, FeedType = PackageFeedType.NuGet, UpstreamUrl = "https://api.nuget.org/v3/index.json", ProjectId = projectId },
        "roles" => new CreateRoleRequest { Name = name },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown resource")
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string kind, object body) =>
        client.PostAsync($"/api/{kind}", JsonContent.Create(body, body.GetType(), options: IntegrationJsonOptions.Default), Ct);

    private static async Task AssertOwnerRequiredAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct);
        Assert.Equal(OrganizationErrorCodes.OwnerRequired, error!.Code);
    }

    private static async Task AssertCreatedAsync(HttpResponseMessage response) =>
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");

    [Theory]
    [MemberData(nameof(Ownerless))]
    public async Task WithAnOrganizationChosen_AResourceWithoutAnOwner_IsRefused_AndAcceptedForTheWholePlatform(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "own");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);

        using var refused = await PostAsync(admin, kind, Body(kind, Name()));
        await AssertOwnerRequiredAsync(refused);

        using var platform = await PostAsync(admin.Choosing(null), kind, Body(kind, Name()));
        await AssertCreatedAsync(platform);
    }

    [Theory]
    [InlineData("vaults")]
    [InlineData("variable-libraries")]
    [InlineData("environments")]
    [InlineData("pipelines")]
    [InlineData("service-connections")]
    [InlineData("package-feeds")]
    public async Task WithAnOrganizationChosen_AResourceOfItsProject_IsCreated(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "opr");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);

        using var created = await PostAsync(admin, kind, Body(kind, Name(), chosen.ProjectId));

        await AssertCreatedAsync(created);
    }

    /// <summary>An environment of the platform is no owner: what it holds would belong to no organization either.</summary>
    [Theory]
    [InlineData("vaults")]
    [InlineData("variable-libraries")]
    [InlineData("pipelines")]
    public async Task AnEnvironmentWithoutAProject_IsNotAnOwner_AndOneOfAProjectIs(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "oen");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var platform = await PostAsync(admin, "environments", Body("environments", Name()));
        await AssertCreatedAsync(platform);
        var orphan = (await platform.Content.ReadFromJsonAsync<EnvironmentDto>(IntegrationJsonOptions.Default, Ct))!.Id;
        admin.Choosing(chosen.OrganizationId);

        using var refused = await PostAsync(admin, kind, Body(kind, Name(), environmentId: orphan));
        await AssertOwnerRequiredAsync(refused);

        using var created = await PostAsync(admin, kind, Body(kind, Name(), environmentId: chosen.EnvironmentId));
        await AssertCreatedAsync(created);
    }

    [Theory]
    [MemberData(nameof(Movable))]
    public async Task WithAnOrganizationChosen_AResourceDoesNotLoseItsOwner_AndOneWithoutStaysEditable(string kind)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "omv");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var owned = await CreateAndReadAsync(admin, kind, chosen.ProjectId);
        var ownerless = await CreateAndReadAsync(admin, kind, null);
        admin.Choosing(chosen.OrganizationId);

        using var refused = await PutWithoutOwnerAsync(admin, kind, owned);
        await AssertOwnerRequiredAsync(refused);

        using var kept = await PutWithoutOwnerAsync(admin, kind, ownerless);
        await AssertCreatedAsync(kept);

        using var moved = await PutWithoutOwnerAsync(admin.Choosing(null), kind, owned);
        await AssertCreatedAsync(moved);
    }

    private static async Task<(int Id, Guid RowVersion)> CreateAndReadAsync(HttpClient client, string kind, int? projectId)
    {
        using var created = await PostAsync(client, kind, Body(kind, Name(), projectId));
        await AssertCreatedAsync(created);
        using var json = System.Text.Json.JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
        var id = json.RootElement.GetProperty("id").GetInt32();
        return (id, json.RootElement.TryGetProperty("rowVersion", out var version) ? version.GetGuid() : Guid.Empty);
    }

    private static Task<HttpResponseMessage> PutWithoutOwnerAsync(HttpClient client, string kind, (int Id, Guid RowVersion) target)
    {
        object body = kind switch
        {
            "vaults" => new UpdateVaultRequest { Name = Name(), RowVersion = target.RowVersion },
            "variable-libraries" => new UpdateVariableLibraryRequest { Name = Name(), RowVersion = target.RowVersion },
            "environments" => new UpdateEnvironmentRequest { Name = Name() },
            "pipelines" => new UpdatePipelineRequest { Name = Name(), YamlDefinition = RbacAuditSeed.PipelineYaml },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown resource")
        };
        return client.PutAsync($"/api/{kind}/{target.Id}", JsonContent.Create(body, body.GetType(), options: IntegrationJsonOptions.Default), Ct);
    }

    [Fact]
    public async Task ACopyOfAnEnvironmentOfThePlatform_NeedsAProjectWhileAnOrganizationIsChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "odu");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (source, _) = await CreateAndReadAsync(admin, "environments", null);
        admin.Choosing(chosen.OrganizationId);

        using var refused = await admin.PostAsJsonAsync($"/api/environments/{source}/duplicate", new DuplicateEnvironmentRequest(), IntegrationJsonOptions.Default, Ct);
        await AssertOwnerRequiredAsync(refused);

        using var copied = await admin.PostAsJsonAsync($"/api/environments/{source}/duplicate",
            new DuplicateEnvironmentRequest { TargetProjectId = chosen.ProjectId }, IntegrationJsonOptions.Default, Ct);
        await AssertCreatedAsync(copied);
    }

    [Fact]
    public async Task TheCopyOfARoleOfThePlatform_BelongsToTheOrganizationChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "ocl");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (source, _) = await CreateAndReadAsync(admin, "roles", null);

        using var forAll = await admin.PostAsync($"/api/roles/{source}/clone", null, Ct);
        await AssertCreatedAsync(forAll);
        Assert.Null((await forAll.Content.ReadFromJsonAsync<RoleDto>(IntegrationJsonOptions.Default, Ct))!.OrganizationId);

        using var owned = await admin.Choosing(chosen.OrganizationId).PostAsync($"/api/roles/{source}/clone", null, Ct);
        await AssertCreatedAsync(owned);
        Assert.Equal(chosen.OrganizationId, (await owned.Content.ReadFromJsonAsync<RoleDto>(IntegrationJsonOptions.Default, Ct))!.OrganizationId);
    }

    [Fact]
    public async Task AnAccountCreatedWithAnOrganizationChosen_IsOneOfItsMembers_AndKeepsTheRoleGivenThere()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "oac");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);

        Assert.Equal([RoleNames.Reader], await RolesOfNewAccountAsync(factory, admin, chosen.OrganizationId, []));
        Assert.Equal([RoleNames.Contributor], await RolesOfNewAccountAsync(factory, admin, chosen.OrganizationId,
            [new OrganizationRoleAssignmentDto { OrganizationId = chosen.OrganizationId, Role = RoleNames.Contributor }]));
        Assert.Empty(await RolesOfNewAccountAsync(factory, admin.Choosing(null), chosen.OrganizationId, []));
    }

    private static async Task<List<string>> RolesOfNewAccountAsync(
        AetheusWebApplicationFactory factory, HttpClient client, int organizationId, List<OrganizationRoleAssignmentDto> roles)
    {
        var name = Name();
        using var created = await client.PostAsJsonAsync("/api/users",
            new CreateUserRequest { Username = name, Email = $"{name}@example.test", OrganizationRoles = roles }, IntegrationJsonOptions.Default, Ct);
        await AssertCreatedAsync(created);
        var id = (await created.Content.ReadFromJsonAsync<UserDto>(IntegrationJsonOptions.Default, Ct))!.Id;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.UserOrganizationRoles.Where(held => held.UserId == id && held.OrganizationId == organizationId).Select(held => held.Role.Name).ToListAsync(Ct);
    }

    [Fact]
    public async Task ASiteAdminNamingAnUnknownOrganization_IsToldItIsNotFound()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        using var project = await admin.PostAsJsonAsync("/api/projects",
            new CreateProjectRequest { Name = Name(), OrganizationId = int.MaxValue }, IntegrationJsonOptions.Default, Ct);
        using var token = await admin.PostAsJsonAsync("/api/auth/registration-tokens",
            new CreateRegistrationTokenRequest { ExpirationHours = 1, OrganizationId = int.MaxValue }, IntegrationJsonOptions.Default, Ct);

        Assert.Equal(HttpStatusCode.NotFound, project.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, token.StatusCode);
    }

    /// <summary>An account that belongs to no organization, or that only reads, creates and imports no template.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountWithoutTheRightAnywhere_ImportsNoTemplate(bool reader)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "oti");
        var account = reader
            ? await RbacAuditSeed.CreateUserAsync(factory.Services, "importer", (RoleNames.Reader, tenant.OrganizationId))
            : await RbacAuditSeed.CreateUserAsync(factory.Services, "importer");
        using var client = await IntegrationUsers.LoginClientAsync(factory, account.Username);
        var name = Name();
        using var content = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes($"name: {name}\nstages: []\n")), "file", "zz.yaml" }
        };

        using var imported = await client.PostAsync($"/api/pipelines/templates/import?organizationId={tenant.OrganizationId}", content, Ct);
        using var created = await client.PostAsJsonAsync("/api/pipelines/templates", new CreatePipelineTemplateRequest
        {
            Name = name,
            Category = "CI",
            YamlContent = RbacAuditSeed.PipelineYaml,
            ChangelogEntry = "first",
            OrganizationId = tenant.OrganizationId
        }, IntegrationJsonOptions.Default, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, imported.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, created.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineTemplates.AnyAsync(row => row.Name == name, Ct));
    }
}
