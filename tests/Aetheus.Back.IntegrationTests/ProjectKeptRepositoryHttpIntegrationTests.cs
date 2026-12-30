// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Components.AiTasks;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// <c>DELETE /api/external-repos/project/{id}?sourceRepositoryId=</c>: the hosted repository kept at the detachment is the project's
/// source, although the project has an older one. Real: HTTP, authorization, PostgreSQL with its foreign keys, git on disk.
/// </summary>
public sealed class ProjectKeptRepositoryHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);
    private readonly string _owner = $"zz-dt29-{Guid.NewGuid():N}"[..20];

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task TheKeptRepository_IsTheSourceEveryDefaultReads_UntilItGoes()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var kept = await HostAsync(factory, admin, seed.ProjectId, "zz-dt29-kept");

        Assert.Equal(HttpStatusCode.NoContent, (await DetachAsync(admin, seed.ProjectId, kept)).Status);

        await AssertSourceAsync(factory, admin, seed, kept);
        // A pipeline that names no repository reads it: it cannot be deleted either.
        using (var refused = await admin.DeleteAsync($"/api/git/repos/{kept}", Ct))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        // The database forgets a source that goes, never the project, which is back on its oldest repository.
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
            db.GitInternalRepos.Remove(await db.GitInternalRepos.SingleAsync(row => row.Id == kept, Ct)));
        await AssertSourceAsync(factory, admin, seed, seed.InternalId);
    }

    /// <summary>The environment sample the readiness reads is the one of the repository the deployment reads, not the first by name.</summary>
    [Fact]
    public async Task TheEnvironmentSample_IsReadInTheKeptRepository()
    {
        const string sample = ".pipeline/configs/env/production.env";
        var tenant = await RbacAuditSeed.SeedTenantAsync(_host.Services, "sample");
        using var admin = await IntegrationUsers.AdminClientAsync(_host);
        await HostAsync(_host, admin, tenant.ProjectId, "zz-dt29-a", (sample, "A=#{OF_THE_OLDEST}#\n"));
        var kept = await HostAsync(_host, admin, tenant.ProjectId, "zz-dt29-b", (sample, "B=#{OF_THE_KEPT}#\n"));
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(_host, async db =>
            (await db.Projects.SingleAsync(row => row.Id == tenant.ProjectId, Ct)).SourceRepositoryId = kept);

        await using var scope = _host.Services.CreateAsyncScope();
        var names = new PipelineEnvTemplateNames(
            scope.ServiceProvider.GetRequiredService<IProjectConfigRepositoryService>(),
            scope.ServiceProvider.GetRequiredService<IGitLightService>(), NullLogger.Instance);
        var definition = YamlParsingHelper.ParseAndValidate(
            $"name: zz\nstages:\n  - name: Deploy\n    steps:\n      - name: Render\n        env_template: {sample}\n        shell: echo one", NullLogger.Instance);

        Assert.Equal(["OF_THE_KEPT"], await names.ReadAsync(definition!, tenant.ProjectId, Ct));
    }

    [Fact]
    public async Task WithoutAKeptRepository_TheOldestOneIsTheSource()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        await HostAsync(factory, admin, seed.ProjectId, "zz-dt29-other");

        Assert.Equal(HttpStatusCode.NoContent, (await DetachAsync(admin, seed.ProjectId, null)).Status);

        await AssertSourceAsync(factory, admin, seed, seed.InternalId);
    }

    [Theory]
    [InlineData("another project")]
    [InlineData("unknown")]
    [InlineData("mirror")]
    [InlineData("configuration")]
    public async Task ARepositoryThatCannotBeKept_IsRefused_AndNothingIsDetached(string which)
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var id = which switch
        {
            "another project" => await HostAsync(factory, admin, (await RbacAuditSeed.SeedTenantAsync(factory.Services, "elsewhere")).ProjectId, "zz-dt29-elsewhere"),
            "unknown" => int.MaxValue,
            "mirror" => seed.MirrorId,
            _ => await HostAsync(factory, admin, seed.ProjectId, "zz-dt29-config")
        };
        if (which == "configuration")
            await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
                (await db.GitInternalRepos.SingleAsync(row => row.Id == id, Ct)).IsConfiguration = true);

        var (status, body) = await DetachAsync(admin, seed.ProjectId, id);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        // The same words whatever it is: a repository of another project is not told from one that does not exist.
        Assert.Equal($"Repository {id} is not a hosted source repository of project {seed.ProjectId}. Nothing changed.",
            JsonDocument.Parse(body).RootElement.GetProperty("message").GetString());
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(seed.ConnectionId, (await db.Projects.SingleAsync(row => row.Id == seed.ProjectId, Ct)).GitConnectionId);
        Assert.True(await db.GitInternalRepos.AnyAsync(row => row.Id == seed.MirrorId, Ct));
        Assert.True(Directory.Exists(ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget")));
    }

    /// <summary>The project page, the pipelines, the production analysis and overview, and the AI tasks.</summary>
    private static async Task AssertSourceAsync(
        WebApplicationFactory<Program> factory, HttpClient admin, ExternalRepoRepointHttpIntegrationTests.Seed seed, int expected)
    {
        var project = await admin.GetFromJsonAsync<JsonElement>($"/api/Projects/{seed.ProjectId}", Ct);
        Assert.Equal(expected, project.GetProperty("internalRepositoryId").GetInt32());
        var pipeline = await admin.GetFromJsonAsync<JsonElement>($"/api/Pipelines/{seed.PipelineId}/source", Ct);
        Assert.Equal(expected, pipeline.GetProperty("repositoryId").GetInt32());

        await using var scope = factory.Services.CreateAsyncScope();
        var repositories = await scope.ServiceProvider.GetRequiredService<IGitLightService>().GetRepositoriesAsync(seed.ProjectId, Ct);
        Assert.Equal(expected, ProjectSourceRepositories.Of(repositories).Readable?.Id);
        var forAi = await scope.ServiceProvider.GetRequiredService<IAiTaskRepository>().GetPrimaryProjectRepositoryAsync(seed.ProjectId, Ct);
        Assert.Equal(expected, forAi?.Id);
    }

    private WebApplicationFactory<Program> Serve()
    {
        LocalGitForge.Publish(_owner, "Omni.Widget", "develop");
        return LocalGitForge.Serve(_host);
    }

    private Task<ExternalRepoRepointHttpIntegrationTests.Seed> SeedAsync(WebApplicationFactory<Program> factory) =>
        ExternalRepoRepointHttpIntegrationTests.SeedAsync(factory.Services, _owner, "Omni.Widget", withCredentialRow: true);

    private static async Task<int> HostAsync(WebApplicationFactory<Program> factory, HttpClient admin, int projectId, string name, params (string Path, string Content)[] files)
    {
        using var response = await admin.PostAsJsonAsync(
            "/api/git/repos", new CreateGitLightRepoRequest { ProjectId = projectId, Name = name, DefaultBranch = "develop" }, IntegrationJsonOptions.Default, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var path = scope.ServiceProvider.GetRequiredService<IGitLightService>().ResolveDiskPath(projectId, name);
            var (success, _, error) = await scope.ServiceProvider.GetRequiredService<IGitLightCliService>().CommitFilesAsync(
                path, "develop", [("README.md", name), .. files], "chore: seed", "seed", "seed@example.com", Ct);
            Assert.True(success, error);
        }
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
            (await db.GitInternalRepos.SingleAsync(row => row.Id == id, Ct)).IsEmpty = false);
        return id;
    }

    private static async Task<(HttpStatusCode Status, string Body)> DetachAsync(HttpClient client, int projectId, int? sourceRepositoryId)
    {
        var query = sourceRepositoryId is { } id ? $"?sourceRepositoryId={id}" : string.Empty;
        using var response = await client.DeleteAsync($"/api/external-repos/project/{projectId}{query}", Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
