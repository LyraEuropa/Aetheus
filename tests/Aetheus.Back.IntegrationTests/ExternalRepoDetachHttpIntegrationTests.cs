// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// <c>DELETE /api/external-repos/project/{id}</c>: a project leaves its external repository whole, or keeps it whole. Real: HTTP,
/// authorization, PostgreSQL with its foreign keys, the mirror on disk, cloned from <see cref="LocalGitForge"/>. Every deletion is
/// made on the project the test seeds.
/// </summary>
public sealed class ExternalRepoDetachHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);
    private readonly string _owner = $"zz-det-{Guid.NewGuid():N}"[..20];

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task Detach_RemovesTheMirrorWithWhatHangsOnIt_AndKeepsTheRestOfTheProject()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, db =>
        {
            db.BranchPolicies.Add(new BranchPolicy { GitConnectionId = seed.ConnectionId, BranchPattern = "develop" });
            db.BranchProtectionRules.Add(new BranchProtectionRule { GitInternalRepoId = seed.MirrorId, Pattern = "develop" });
            return Task.CompletedTask;
        });
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(admin, seed));

        await AssertDetachedAsync(factory, seed);
        // Nothing is left to detach.
        Assert.Equal(HttpStatusCode.NotFound, await DeleteAsync(admin, seed));
    }

    /// <summary>What an error 500 of the earlier versions left: the project's address and link cleared and the copy on disk deleted,
    /// the mirror's row, the connection and the credential kept.</summary>
    [Fact]
    public async Task Detach_AProjectLeftHalfDetached_IsFinishedByRunningItAgain()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seed.ProjectId, Ct);
            project.GitConnectionId = null;
            project.RepositoryUrl = null;
        });
        DeleteDirectory(MirrorPath(factory, seed));
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(admin, seed));

        await AssertDetachedAsync(factory, seed);
    }

    /// <summary>PostgreSQL itself refuses the connection's deletion, after the project and the mirror were written: another project
    /// still points at it (a foreign key without cascade).</summary>
    [Fact]
    public async Task Detach_RefusedByTheDatabase_KeepsEveryRowAndTheCopyOnDisk()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(factory.Services, "holder");
        await PointAtConnectionAsync(factory, elsewhere.ProjectId, seed.ConnectionId);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        HttpStatusCode refused;
        using (_host.QuietConsoleForProvokedRefusals())
            refused = await DeleteAsync(admin, seed);

        Assert.False((int)refused < 400, $"The database was expected to refuse, the answer is {refused}.");
        await AssertUntouchedAsync(factory, seed);

        // The cause gone, the same request goes through.
        await PointAtConnectionAsync(factory, elsewhere.ProjectId, connectionId: null);
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(admin, seed));
        await AssertDetachedAsync(factory, seed);
    }

    /// <summary>Windows refuses to remove a directory that holds an open file; Linux does not.</summary>
    [PlatformFact("windows")]
    public async Task Detach_ACopyThatCannotBeDeleted_IsSaidAndAudited_AndTheDetachmentStands()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var left = $"{seed.ProjectId}/omni-widget.git";
        await using (File.Open(Path.Combine(MirrorPath(factory, seed), "HEAD"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var response = await admin.DeleteAsync($"/api/external-repos/project/{seed.ProjectId}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Contains(left, answer.GetProperty("warning").GetString(), StringComparison.Ordinal);
        }

        await AssertRowsDetachedAsync(factory, seed);
        Assert.Contains(_host.Warnings.Since(0), entry => entry.Contains(left, StringComparison.Ordinal));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs
            .Where(row => row.EntityType == "ExternalRepo" && row.EntityId == seed.ConnectionId).Select(row => row.Details).ToListAsync(Ct),
            details => details?.Contains(left, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Detach_NeedsWriteOnTheProjectItself()
    {
        await using var factory = Serve();
        var seed = await SeedAsync(factory);
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(factory.Services, "elsewhere");
        using var anonymous = factory.CreateClient();
        using var reader = await ClientAsync(factory, "reader", seed.OrganizationId, seed.ProjectId, Permission.Read);
        using var stranger = await ClientAsync(factory, "stranger", elsewhere.OrganizationId, resourceId: null, Permission.Write);
        using var writer = await ClientAsync(factory, "writer", seed.OrganizationId, seed.ProjectId, Permission.Write);

        using (_host.QuietConsoleForProvokedRefusals())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await DeleteAsync(anonymous, seed));
            Assert.Equal(HttpStatusCode.Forbidden, await DeleteAsync(reader, seed));
            Assert.Equal(HttpStatusCode.Forbidden, await DeleteAsync(stranger, seed));
        }
        await AssertUntouchedAsync(factory, seed);

        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(writer, seed));
    }

    private WebApplicationFactory<Program> Serve()
    {
        LocalGitForge.Publish(_owner, "Omni.Widget", "develop");
        return LocalGitForge.Serve(_host);
    }

    private Task<ExternalRepoRepointHttpIntegrationTests.Seed> SeedAsync(WebApplicationFactory<Program> factory) =>
        ExternalRepoRepointHttpIntegrationTests.SeedAsync(factory.Services, _owner, "Omni.Widget", withCredentialRow: true);

    private static string MirrorPath(WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed) =>
        ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget");

    internal static void DeleteDirectory(string path)
    {
        // git writes its objects read-only, which Windows refuses to delete.
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, recursive: true);
    }

    private static Task PointAtConnectionAsync(WebApplicationFactory<Program> factory, int projectId, int? connectionId) =>
        ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
            (await db.Projects.SingleAsync(row => row.Id == projectId, Ct)).GitConnectionId = connectionId);

    private static async Task<HttpStatusCode> DeleteAsync(HttpClient client, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        using var response = await client.DeleteAsync($"/api/external-repos/project/{seed.ProjectId}", Ct);
        return response.StatusCode;
    }

    private static async Task<HttpClient> ClientAsync(
        WebApplicationFactory<Program> factory, string prefix, int organizationId, int? resourceId, Permission permission)
    {
        var (_, username) = await IntegrationUsers.CreateAsync(
            factory.Services, prefix, [new IntegrationUsers.Grant(ResourceType.Project, resourceId, permission)], organizationId);
        return await IntegrationUsers.LoginClientAsync(factory, username);
    }

    private async Task AssertDetachedAsync(WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await AssertRowsDetachedAsync(factory, seed);
        Assert.False(Directory.Exists(MirrorPath(factory, seed)));
    }

    private async Task AssertRowsDetachedAsync(WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.ProjectId, Ct);
        Assert.Equal((null, null, "develop", "Kept"), (project.GitConnectionId, project.RepositoryUrl, project.DefaultBranch, project.Description));
        Assert.Equal([seed.InternalId], await db.GitInternalRepos.Where(row => row.ProjectId == seed.ProjectId).Select(row => row.Id).ToListAsync(Ct));
        Assert.False(await db.GitConnections.AnyAsync(row => row.Id == seed.ConnectionId, Ct));
        Assert.False(await db.ServiceConnections.AnyAsync(row => row.Name == CredentialName, Ct));
        Assert.False(await db.BranchPolicies.AnyAsync(row => row.GitConnectionId == seed.ConnectionId, Ct));
        Assert.False(await db.BranchProtectionRules.AnyAsync(row => row.GitInternalRepoId == seed.MirrorId, Ct));
        // The pipeline and its history stay; the one that named the mirror names no repository any more.
        Assert.Null((await db.Pipelines.AsNoTracking().SingleAsync(row => row.Id == seed.PipelineId, Ct)).SourceRepositoryId);
        Assert.True(await db.PipelineRuns.AnyAsync(row => row.Id == seed.RunId, Ct));
        // The mirror's address is all that says, later, where the project came from; the credential is never in it.
        Assert.Equal([$"{LocalGitForge.Url(_owner, "Omni.Widget")} (omni-widget)"], await db.AuditLogs
            .Where(row => row.Action == "Detached" && row.EntityId == seed.ConnectionId).Select(row => row.Details).ToListAsync(Ct));
    }

    private async Task AssertUntouchedAsync(WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("refs/heads/develop", LocalGitForge.Git(MirrorPath(factory, seed), "symbolic-ref", "HEAD"));
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.ProjectId, Ct);
        Assert.Equal((seed.ConnectionId, $"https://api.example/git/{seed.ProjectId}/omni-widget.git"), (project.GitConnectionId, project.RepositoryUrl));
        Assert.Equal(seed.ConnectionId, (await db.GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == seed.MirrorId, Ct)).GitConnectionId);
        Assert.NotNull((await db.GitConnections.AsNoTracking().SingleAsync(row => row.Id == seed.ConnectionId, Ct)).ServiceConnectionId);
        Assert.True(await db.ServiceConnections.AnyAsync(row => row.Name == CredentialName, Ct));
        Assert.Equal(seed.MirrorId, (await db.Pipelines.AsNoTracking().SingleAsync(row => row.Id == seed.PipelineId, Ct)).SourceRepositoryId);
        Assert.Equal(0, await DetachedLinesAsync(db, seed));
    }

    private string CredentialName => $"git-{_owner}-Omni.Widget";

    private static Task<int> DetachedLinesAsync(AppDbContext db, ExternalRepoRepointHttpIntegrationTests.Seed seed) =>
        db.AuditLogs.CountAsync(row => row.Action == "Detached" && row.EntityId == seed.ConnectionId, Ct);
}
