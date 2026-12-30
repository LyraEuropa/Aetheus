// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// <c>DELETE /api/git/repos/{id}</c>: a repository hosted by Aetheus may be the only copy of its history. It goes whole, or stays
/// whole, and never while something reads it. Real: HTTP, authorization, PostgreSQL with its foreign keys and its advisory lock,
/// git and the repositories on disk. Every deletion is made on a repository the test creates, in the test's own folder.
/// </summary>
public sealed class GitRepositoryDeletionHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);
    private readonly string _owner = $"zz-dt29-{Guid.NewGuid():N}"[..20];

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task Delete_ARepositoryNothingReads_RemovesItsRowsThenItsFolder()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, repository.Id)).Status);

        await AssertGoneAsync(repository);
        Assert.False(Directory.Exists(PathOf(repository)));
        Assert.True(Directory.Exists(PathOf(kept)));
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(admin, repository.Id)).Status);
    }

    [Theory]
    [InlineData("bound")]
    [InlineData("named")]
    [InlineData("default")]
    public async Task Delete_ARepositoryAPipelineReads_IsRefusedWithItsName_AndKeepsEverything(string reading)
    {
        var (admin, tenant, first, second) = await SeedHostedAsync();
        using var _ = admin;
        // The first repository of the project is the one a pipeline that names none reads.
        var repository = reading == "default" ? first : second;
        if (reading == "bound") await BindPipelineAsync(tenant, repository.Id);
        if (reading == "named")
            await ChangeAsync(async db => (await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct)).YamlDefinition =
                $"{RbacAuditSeed.PipelineYaml}\nsource:\n  repository: {repository.Slug}\n");

        (HttpStatusCode Status, string Body) refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await DeleteAsync(admin, repository.Id);

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains($"{tenant.Marker}-pipeline", refused.Body, StringComparison.Ordinal);
        await AssertWholeAsync(repository);
    }

    /// <summary>A pipeline owned by an environment or by a server of the project reads its definition from the database, and still
    /// builds the project's primary repository. The list <c>repo-detach</c> reads names it too.</summary>
    [Theory]
    [InlineData("environment")]
    [InlineData("server")]
    public async Task Delete_ARepositoryBuiltByAPipelineOfAnEnvironmentOrAServer_IsRefusedWithItsName(string owner)
    {
        var (admin, tenant, first, second) = await SeedHostedAsync();
        using var _ = admin;
        await ChangeAsync(async db =>
        {
            var pipeline = await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct);
            pipeline.ProjectId = null;
            pipeline.EnvironmentId = owner == "environment" ? tenant.EnvironmentId : null;
            pipeline.ProjectServerId = owner == "server" ? tenant.ProjectServerId : null;
        });

        await AssertRefusedAsync(admin, first, $"{tenant.Marker}-pipeline");
        var listed = await admin.GetStringAsync($"/api/Pipelines?projectId={tenant.ProjectId}", Ct);
        Assert.Contains($"{tenant.Marker}-pipeline", listed, StringComparison.Ordinal);

        // The other repository is not the one it builds.
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, second.Id)).Status);
    }

    [Fact]
    public async Task Delete_TheConfigurationRepository_IsRefused_UntilItGivesUpThatRole()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);
        await ChangeAsync(async db => (await db.GitInternalRepos.SingleAsync(row => row.Id == repository.Id, Ct)).IsConfiguration = true);

        await AssertRefusedAsync(admin, repository, "configuration repository");

        await ChangeAsync(async db => (await db.GitInternalRepos.SingleAsync(row => row.Id == repository.Id, Ct)).IsConfiguration = false);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, repository.Id)).Status);
    }

    /// <summary>The commits of a push are on the disk before the database says the repository is no longer empty.</summary>
    [Fact]
    public async Task Delete_APrimaryRepositoryMarkedEmpty_ThatHoldsCommits_IsRefused()
    {
        var (admin, tenant, first, _) = await SeedHostedAsync();
        using var _1 = admin;
        await MarkEmptyAsync(first);

        await AssertRefusedAsync(admin, first, $"{tenant.Marker}-pipeline");
    }

    [Fact]
    public async Task Delete_APrimaryRepositoryMarkedEmpty_ThatCannotBeRead_IsRefused()
    {
        var (admin, _, first, _) = await SeedHostedAsync();
        using var _1 = admin;
        await MarkEmptyAsync(first);
        File.Delete(Path.Combine(PathOf(first), "HEAD"));

        using (_host.QuietConsoleForProvokedRefusals())
            Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(admin, first.Id)).Status);
        Assert.True(Directory.Exists(PathOf(first)));
    }

    [Fact]
    public async Task Delete_APrimaryRepositoryThatHoldsNothing_GoesAlthoughAPipelineNamesNone()
    {
        var tenant = await RbacAuditSeed.SeedTenantAsync(_host.Services, "empty");
        using var admin = await IntegrationUsers.AdminClientAsync(_host);
        var created = await CreateAsync(admin, tenant.ProjectId, "zz-dt29-empty");
        var id = JsonDocument.Parse(created.Body).RootElement.GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, id)).Status);
        await AssertRowsGoneAsync(id);
    }

    [Theory]
    [InlineData(PipelineStatus.Running)]
    [InlineData(PipelineStatus.WaitingForApproval)]
    public async Task Delete_WhileARunOfTheProjectIsNotFinished_IsRefused(PipelineStatus status)
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);
        await ChangeAsync(db =>
        {
            db.PipelineRuns.Add(new PipelineRun { PipelineId = tenant.PipelineId, Status = status });
            return Task.CompletedTask;
        });

        await AssertRefusedAsync(admin, repository, "not finished");

        await ChangeAsync(async db => (await db.PipelineRuns.SingleAsync(row => row.PipelineId == tenant.PipelineId, Ct)).Status = PipelineStatus.Failed);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, repository.Id)).Status);
    }

    /// <summary>PostgreSQL itself refuses the connection's deletion: another project points at it (a foreign key without
    /// cascade).</summary>
    [Fact]
    public async Task Delete_RefusedByTheDatabase_KeepsTheRowsAndTheHistory()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(_host.Services, "holder");
        await PointAtConnectionAsync(elsewhere.ProjectId, repository.GitConnectionId);

        HttpStatusCode refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = (await DeleteAsync(admin, repository.Id)).Status;

        Assert.False((int)refused < 400, $"The database was expected to refuse, the answer is {refused}.");
        await AssertWholeAsync(repository);

        // The cause gone, the same request goes through.
        await PointAtConnectionAsync(elsewhere.ProjectId, connectionId: null);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, repository.Id)).Status);
        await AssertGoneAsync(repository);
    }

    [Fact]
    public async Task Delete_WaitsForTheOperationThatHoldsTheProjectsRepositories()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);
        var gate = _host.Services.GetRequiredService<IExternalMirrorGate>();

        var deletion = await gate.RunAsync(tenant.ProjectId, async token =>
        {
            var started = DeleteAsync(admin, repository.Id);
            await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(3), token));
            Assert.False(started.IsCompleted, "The deletion did not wait for the operation in progress.");
            await AssertWholeAsync(repository);
            return started;
        }, Ct);

        Assert.Equal(HttpStatusCode.NoContent, (await deletion).Status);
        await AssertGoneAsync(repository);
    }

    [Fact]
    public async Task Delete_TheExternalSourceOfTheProject_IsRefused()
    {
        await using var factory = ServeForge();
        var seed = await SeedMirrorAsync(factory);
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
            (await db.Pipelines.SingleAsync(row => row.Id == seed.PipelineId, Ct)).SourceRepositoryId = seed.InternalId);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        (HttpStatusCode Status, string Body) refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await DeleteAsync(admin, seed.MirrorId);

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("detach", refused.Body, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget")));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.GitInternalRepos.AnyAsync(row => row.Id == seed.MirrorId, Ct));
        Assert.True(await db.ServiceConnections.AnyAsync(row => row.Name == $"git-{_owner}-Omni.Widget", Ct));
    }

    [Fact]
    public async Task Delete_AnAdditionalMirror_LeavesNoCredentialBehind()
    {
        await using var factory = ServeForge();
        var seed = await SeedMirrorAsync(factory);
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
        {
            (await db.Pipelines.SingleAsync(row => row.Id == seed.PipelineId, Ct)).SourceRepositoryId = seed.InternalId;
            var project = await db.Projects.SingleAsync(row => row.Id == seed.ProjectId, Ct);
            project.GitConnectionId = null;
            project.RepositoryUrl = null;
        });
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(admin, seed.MirrorId)).Status);

        Assert.False(Directory.Exists(ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget")));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.GitInternalRepos.AnyAsync(row => row.Id == seed.MirrorId, Ct));
        Assert.False(await db.GitConnections.AnyAsync(row => row.Id == seed.ConnectionId, Ct));
        Assert.False(await db.ServiceConnections.AnyAsync(row => row.Name == $"git-{_owner}-Omni.Widget", Ct));
    }

    /// <summary>Windows refuses to remove a directory that holds an open file; Linux does not. The folder that stays keeps its
    /// history: a repository created under the same name must not take it over.</summary>
    [PlatformFact("windows")]
    public async Task Delete_AFolderThatCannotBeDeleted_IsSaidAndAudited_AndItsNameIsNotReused()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);

        (HttpStatusCode Status, string Body) deleted;
        await using (File.Open(Path.Combine(PathOf(repository), "HEAD"), FileMode.Open, FileAccess.Read, FileShare.Read))
            deleted = await DeleteAsync(admin, repository.Id);

        var left = $"{tenant.ProjectId}/{repository.Slug}.git";
        Assert.Equal(HttpStatusCode.OK, deleted.Status);
        Assert.Contains(left, JsonDocument.Parse(deleted.Body).RootElement.GetProperty("warning").GetString(), StringComparison.Ordinal);
        await AssertGoneAsync(repository);
        Assert.Contains(await AuditAsync(repository.Id), line => line.Contains(left, StringComparison.Ordinal));

        (HttpStatusCode Status, string Body) again;
        using (_host.QuietConsoleForProvokedRefusals())
            again = await CreateAsync(admin, tenant.ProjectId, repository.Name);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Contains(left, again.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_OnAFolderAlreadyOnDisk_IsRefused_AndTheFormerHistoryIsUntouched()
    {
        var (admin, tenant, _, repository) = await SeedHostedAsync();
        using var _1 = admin;
        var head = LocalGitForge.Git(PathOf(repository), "rev-parse", "main");
        // The rows alone are gone: what a deletion that could not finish on the disk leaves.
        await ChangeAsync(async db =>
        {
            db.GitInternalRepos.Remove(await db.GitInternalRepos.SingleAsync(row => row.Id == repository.Id, Ct));
            db.GitConnections.Remove(await db.GitConnections.SingleAsync(row => row.Id == repository.GitConnectionId, Ct));
        });

        (HttpStatusCode Status, string Body) refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await CreateAsync(admin, tenant.ProjectId, repository.Name);

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains($"{tenant.ProjectId}/{repository.Slug}.git", refused.Body, StringComparison.Ordinal);
        Assert.Equal(head, LocalGitForge.Git(PathOf(repository), "rev-parse", "main"));
        await AssertRowsGoneAsync(repository.Id);
        // Another name is free.
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(admin, tenant.ProjectId, "zz-dt29-other")).Status);
    }

    [Fact]
    public async Task Create_ANameTheProjectAlreadyHas_IsRefused_AndTheRepositoryIsUntouched()
    {
        var (admin, tenant, _, repository) = await SeedHostedAsync();
        using var _1 = admin;

        (HttpStatusCode Status, string Body) refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await CreateAsync(admin, tenant.ProjectId, repository.Name);

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal($"This project already has a repository named '{repository.Slug}'.",
            JsonDocument.Parse(refused.Body).RootElement.GetProperty("message").GetString());
        await AssertWholeAsync(repository);
    }

    [Fact]
    public async Task Delete_StillNeedsAdministrationOfTheProject()
    {
        var (admin, tenant, kept, repository) = await SeedHostedAsync();
        using var _ = admin;
        await BindPipelineAsync(tenant, kept.Id);
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(_host.Services, "elsewhere");
        using var anonymous = _host.CreateClient();
        using var writer = await ClientAsync("writer", tenant.OrganizationId, tenant.ProjectId, Permission.Write);
        using var stranger = await ClientAsync("stranger", elsewhere.OrganizationId, resourceId: null, Permission.Admin);
        using var owner = await ClientAsync("owner", tenant.OrganizationId, tenant.ProjectId, Permission.Admin);

        using (_host.QuietConsoleForProvokedRefusals())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await DeleteAsync(anonymous, repository.Id)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(writer, repository.Id)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(stranger, repository.Id)).Status);
        }
        await AssertWholeAsync(repository);

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(owner, repository.Id)).Status);
    }

    /// <summary>A project with a pipeline that names no repository, and two repositories holding one commit each.</summary>
    private async Task<(HttpClient Admin, RbacAuditSeed.Tenant Tenant, GitInternalRepo First, GitInternalRepo Second)> SeedHostedAsync()
    {
        var tenant = await RbacAuditSeed.SeedTenantAsync(_host.Services, "deletion");
        var admin = await IntegrationUsers.AdminClientAsync(_host);
        return (admin, tenant, await HostAsync(admin, tenant.ProjectId, "zz-dt29-first"), await HostAsync(admin, tenant.ProjectId, "zz-dt29-second"));
    }

    private async Task<GitInternalRepo> HostAsync(HttpClient admin, int projectId, string name)
    {
        var created = await CreateAsync(admin, projectId, name);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var id = JsonDocument.Parse(created.Body).RootElement.GetProperty("id").GetInt32();
        await using var scope = _host.Services.CreateAsyncScope();
        var repository = await scope.ServiceProvider.GetRequiredService<AppDbContext>().GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == id, Ct);
        var (success, _, error) = await scope.ServiceProvider.GetRequiredService<IGitLightCliService>().CommitFilesAsync(
            PathOf(repository), "main", [("README.md", name)], "chore: seed", "seed", "seed@example.com", Ct);
        Assert.True(success, error);
        await ChangeAsync(async db => (await db.GitInternalRepos.SingleAsync(row => row.Id == id, Ct)).IsEmpty = false);
        return repository;
    }

    private static async Task<(HttpStatusCode Status, string Body)> CreateAsync(HttpClient client, int projectId, string name)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/git/repos", new CreateGitLightRepoRequest { ProjectId = projectId, Name = name, DefaultBranch = "main" }, IntegrationJsonOptions.Default, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<(HttpStatusCode Status, string Body)> DeleteAsync(HttpClient client, int repositoryId)
    {
        using var response = await client.DeleteAsync($"/api/git/repos/{repositoryId}", Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private Task ChangeAsync(Func<AppDbContext, Task> change) => ExternalRepoRepointHttpIntegrationTests.ChangeAsync(_host, change);

    private Task BindPipelineAsync(RbacAuditSeed.Tenant tenant, int repositoryId) => ChangeAsync(async db =>
        (await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct)).SourceRepositoryId = repositoryId);

    private Task MarkEmptyAsync(GitInternalRepo repository) => ChangeAsync(async db =>
        (await db.GitInternalRepos.SingleAsync(row => row.Id == repository.Id, Ct)).IsEmpty = true);

    private async Task AssertRefusedAsync(HttpClient client, GitInternalRepo repository, string expected)
    {
        (HttpStatusCode Status, string Body) refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await DeleteAsync(client, repository.Id);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains(expected, refused.Body, StringComparison.Ordinal);
        await AssertWholeAsync(repository);
    }

    private Task PointAtConnectionAsync(int projectId, int? connectionId) => ChangeAsync(async db =>
        (await db.Projects.SingleAsync(row => row.Id == projectId, Ct)).GitConnectionId = connectionId);

    private async Task<HttpClient> ClientAsync(string prefix, int organizationId, int? resourceId, Permission permission)
    {
        var (_, username) = await IntegrationUsers.CreateAsync(
            _host.Services, prefix, [new IntegrationUsers.Grant(ResourceType.Project, resourceId, permission)], organizationId);
        return await IntegrationUsers.LoginClientAsync(_host, username);
    }

    private WebApplicationFactory<Program> ServeForge()
    {
        LocalGitForge.Publish(_owner, "Omni.Widget", "develop");
        return LocalGitForge.Serve(_host);
    }

    private Task<ExternalRepoRepointHttpIntegrationTests.Seed> SeedMirrorAsync(WebApplicationFactory<Program> factory) =>
        ExternalRepoRepointHttpIntegrationTests.SeedAsync(factory.Services, _owner, "Omni.Widget", withCredentialRow: true);

    private string PathOf(GitInternalRepo repository)
    {
        using var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IGitLightService>().ResolveDiskPath(repository.ProjectId, repository.Slug);
    }

    private async Task<List<string>> AuditAsync(int repositoryId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs
            .Where(row => row.EntityType == "GitInternalRepo" && row.EntityId == repositoryId && row.Action != "Created")
            .OrderBy(row => row.Id).Select(row => $"{row.Action} {row.Details}").ToListAsync(Ct);
    }

    private async Task AssertRowsGoneAsync(int repositoryId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().GitInternalRepos.AnyAsync(row => row.Id == repositoryId, Ct));
    }

    private async Task AssertGoneAsync(GitInternalRepo repository)
    {
        await AssertRowsGoneAsync(repository.Id);
        await using var scope = _host.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().GitConnections.AnyAsync(row => row.Id == repository.GitConnectionId, Ct));
        Assert.Single(await AuditAsync(repository.Id), line => line.StartsWith("Deleted ", StringComparison.Ordinal));
    }

    private async Task AssertWholeAsync(GitInternalRepo repository)
    {
        Assert.NotEmpty(LocalGitForge.Git(PathOf(repository), "rev-parse", "main"));
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(repository.GitConnectionId, (await db.GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == repository.Id, Ct)).GitConnectionId);
        Assert.True(await db.GitConnections.AnyAsync(row => row.Id == repository.GitConnectionId, Ct));
        Assert.Empty(await AuditAsync(repository.Id));
    }
}
