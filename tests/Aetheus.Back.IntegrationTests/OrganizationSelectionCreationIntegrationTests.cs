// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-2: what is created goes to the organization chosen for the site. In production a site Admin of two
/// organizations had chosen the second one: the server and the project created then landed in the first, because a
/// request that named no organization was sent to a default one without a word. Real HTTP, real PostgreSQL.
/// </summary>
public sealed class OrganizationSelectionCreationIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every creation that belongs directly to an organization, sent without naming one.</summary>
    public static TheoryData<string> Creations => ["project", "server token", "agent pool", "pipeline template", "imported template", "AI profile", "plugin"];

    /// <summary>The ones a member's role allows; AI profiles and plugins are a site Admin's.</summary>
    public static TheoryData<string> MemberCreations => ["project", "agent pool", "pipeline template", "imported template"];

    [Theory]
    [MemberData(nameof(Creations))]
    public async Task ForASiteAdmin_GoesToTheOrganizationChosen(string what)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await RbacAuditSeed.SeedTenantAsync(factory.Services, "cra");
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "crb");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);

        Assert.Equal(chosen.OrganizationId, await CreateAndReadOwnerAsync(factory, admin, what));
    }

    [Theory]
    [MemberData(nameof(MemberCreations))]
    public async Task ForAMemberOfTwoOrganizations_GoesToTheOneChosen(string what)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var first = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cma");
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cmb");
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "creator",
            (RoleNames.OrganizationAdmin, first.OrganizationId), (RoleNames.OrganizationAdmin, chosen.OrganizationId));
        using var client = (await IntegrationUsers.LoginClientAsync(factory, member.Username)).Choosing(chosen.OrganizationId);

        Assert.Equal(chosen.OrganizationId, await CreateAndReadOwnerAsync(factory, client, what));
    }

    [Theory]
    [MemberData(nameof(Creations))]
    public async Task WithSeveralOrganizationsAndNoneChosen_IsRefusedAndAsksForIt(string what)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await RbacAuditSeed.SeedTenantAsync(factory.Services, "crn");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        using var response = await SendAsync(admin, what, Name());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct);
        Assert.Equal(OrganizationErrorCodes.OrganizationRequired, error!.Code);
    }

    [Fact]
    public async Task TheOrganizationNamedByTheForm_WinsOverTheOneChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cna");
        var named = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cnb");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);

        using var response = await admin.PostAsJsonAsync("/api/projects",
            new CreateProjectRequest { Name = Name(), OrganizationId = named.OrganizationId }, IntegrationJsonOptions.Default, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(named.OrganizationId, (await response.Content.ReadFromJsonAsync<ProjectDto>(IntegrationJsonOptions.Default, Ct))!.OrganizationId);
    }

    [Fact]
    public async Task AMember_CannotCreateInAnotherOrganizationByChoosingIt()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var own = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cfa");
        var foreign = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cfb");
        var member = await RbacAuditSeed.CreateUserAsync(factory.Services, "intruder", (RoleNames.OrganizationAdmin, own.OrganizationId));
        using var client = (await IntegrationUsers.LoginClientAsync(factory, member.Username)).Choosing(foreign.OrganizationId);
        var name = Name();

        using var response = await SendAsync(client, "project", name);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Projects.AnyAsync(project => project.Name == name, Ct));
    }

    /// <summary>The server assistant's whole path: the token made with an organization chosen, then the agent that enrols with it.</summary>
    [Fact]
    public async Task AServerEnrolledWithTheAssistantsToken_BelongsToTheOrganizationChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await RbacAuditSeed.SeedTenantAsync(factory.Services, "sea");
        var chosen = await RbacAuditSeed.SeedTenantAsync(factory.Services, "seb");
        using var admin = (await IntegrationUsers.AdminClientAsync(factory)).Choosing(chosen.OrganizationId);
        using var minted = await admin.PostAsJsonAsync("/api/auth/registration-tokens",
            new CreateRegistrationTokenRequest { ExpirationHours = 1 }, IntegrationJsonOptions.Default, Ct);
        var token = (await minted.Content.ReadFromJsonAsync<RegistrationTokenDto>(IntegrationJsonOptions.Default, Ct))!.Token;
        var hostname = $"zz-{Guid.NewGuid():N}.test";

        using var agent = factory.CreateClient();
        using var enrolled = await agent.PostAsJsonAsync("/api/auth/register", new ServerRegistrationRequest
        {
            RegistrationToken = token,
            Hostname = hostname,
            OsDescription = "Ubuntu 24.04",
            AgentVersion = factory.Services.GetRequiredService<IAgentReleaseCatalog>().Current.SoftwareVersion,
            AgentProtocolVersion = AgentProtocol.CurrentVersion
        }, IntegrationJsonOptions.Default, Ct);

        Assert.True(enrolled.IsSuccessStatusCode, await enrolled.Content.ReadAsStringAsync(Ct));
        using var scope = factory.Services.CreateScope();
        var server = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.SingleAsync(row => row.Hostname == hostname, Ct);
        Assert.Equal(chosen.OrganizationId, server.OrganizationId);
    }

    private static string Name() => $"zz-org-{Guid.NewGuid():N}";

    private static async Task<int> CreateAndReadOwnerAsync(AetheusWebApplicationFactory factory, HttpClient client, string what)
    {
        var name = Name();
        using var response = await SendAsync(client, what, name);
        Assert.True(response.IsSuccessStatusCode, $"{what}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return what switch
        {
            "project" => await db.Projects.Where(row => row.Name == name).Select(row => row.OrganizationId).SingleAsync(Ct),
            "server token" => await db.RegistrationTokens.OrderByDescending(row => row.Id).Select(row => row.OrganizationId).FirstAsync(Ct),
            "agent pool" => await db.AgentPools.Where(row => row.Name == name).Select(row => row.OrganizationId).SingleAsync(Ct),
            "pipeline template" or "imported template" =>
                await db.PipelineTemplates.Where(row => row.Name == name).Select(row => row.OrganizationId).SingleAsync(Ct),
            "AI profile" => await db.AiRunnerProfiles.Where(row => row.Name == name).Select(row => row.OrganizationId).SingleAsync(Ct),
            "plugin" => await db.PluginRegistrations.Where(row => row.Name == name).Select(row => row.OrganizationId).SingleAsync(Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(what), what, "unknown creation")
        };
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string what, string name) => what switch
    {
        "project" => PostAsync(client, "/api/projects", new CreateProjectRequest { Name = name }),
        "server token" => PostAsync(client, "/api/auth/registration-tokens", new CreateRegistrationTokenRequest { ExpirationHours = 1 }),
        "agent pool" => PostAsync(client, "/api/agent-pools", new CreateAgentPoolRequest { Name = name }),
        "pipeline template" => PostAsync(client, "/api/pipelines/templates", new CreatePipelineTemplateRequest
        {
            Name = name,
            Category = "CI",
            YamlContent = RbacAuditSeed.PipelineYaml,
            ChangelogEntry = "first"
        }),
        "imported template" => ImportAsync(client, name),
        "AI profile" => PostAsync(client, "/api/ai/profiles", new CreateAiRunnerProfileRequest
        {
            Name = name,
            Provider = AiProvider.Anthropic,
            Model = "claude-sonnet-5-5",
            ApiKey = "zz-not-a-key-0000",
            SendsDataExternally = true
        }),
        "plugin" => PostAsync(client, "/api/plugins", new RegisterPluginRequest { Name = name, Version = "1.0" }),
        _ => throw new ArgumentOutOfRangeException(nameof(what), what, "unknown creation")
    };

    private static Task<HttpResponseMessage> PostAsync<TRequest>(HttpClient client, string url, TRequest body) =>
        client.PostAsJsonAsync(url, body, IntegrationJsonOptions.Default, Ct);

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, string name)
    {
        using var content = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes($"name: {name}\nstages: []\n")), "file", "zz.yaml" }
        };
        return await client.PostAsync("/api/pipelines/templates/import", content, Ct);
    }
}
