// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// <c>PUT api/external-repos/project/{id}/address</c>: a project whose external repository moved reads the new address in place,
/// or stays exactly as it was. Real: HTTP, authorization, validation, PostgreSQL, the mirror service and git, against the bare
/// repositories of <see cref="LocalGitForge"/>; a remote reached over HTTPS is not covered.
/// </summary>
public sealed class ExternalRepoRepointHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);
    // Owners no other test of the process publishes under.
    private readonly string _old = $"zz-old-{Guid.NewGuid():N}"[..20];
    private readonly string _new = $"zz-new-{Guid.NewGuid():N}"[..20];

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task Repoint_KeepsTheMirrorItsPipelinesAndTheHistory_BesideAnInternalRepository()
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var dto = await RepointedAsync(admin, seed, "Lyra.Widget");

        Assert.Equal((_new, "Lyra.Widget", "lyra-widget", "main", true, GitMirrorStatus.Ready),
            (dto.OwnerOrGroup, dto.RepositoryName, dto.Slug, dto.DefaultBranch, dto.IsProjectSource, dto.MirrorStatus));
        Assert.Null(dto.Warning);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.ProjectId, Ct);
        Assert.Equal((seed.ConnectionId, "main", "Kept"), (project.GitConnectionId, project.DefaultBranch, project.Description));
        Assert.EndsWith($"/git/{seed.ProjectId}/lyra-widget.git", project.RepositoryUrl, StringComparison.Ordinal);
        var mirror = await db.GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == seed.MirrorId, Ct);
        Assert.Equal(("Lyra.Widget", "lyra-widget", "main", seed.ConnectionId),
            (mirror.Name, mirror.Slug, mirror.DefaultBranch, mirror.GitConnectionId));
        var connection = await db.GitConnections.AsNoTracking().SingleAsync(row => row.Id == seed.ConnectionId, Ct);
        Assert.Equal(MirrorPath(factory, seed, "lyra-widget"), connection.MirrorPath);
        Assert.Equal(seed.MirrorId, (await db.Pipelines.AsNoTracking().SingleAsync(row => row.Id == seed.PipelineId, Ct)).SourceRepositoryId);
        Assert.Equal(seed.PipelineId, (await db.PipelineRuns.AsNoTracking().SingleAsync(row => row.Id == seed.RunId, Ct)).PipelineId);
        Assert.Equal("internal", (await db.GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == seed.InternalId, Ct)).Slug);
        Assert.Equal(["lyra-widget.git"], ProjectFolders(factory, seed));
        Assert.Equal("refs/heads/main", LocalGitForge.Git(MirrorPath(factory, seed, "lyra-widget"), "symbolic-ref", "HEAD"));
        // The host is part of what changed: the same owner and name exist on several forges.
        var line = await db.AuditLogs.AsNoTracking().SingleAsync(row => row.Action == "Repointed" && row.EntityId == seed.ConnectionId, Ct);
        Assert.Equal($"{LocalGitForge.Url(_old, "Omni.Widget")} -> {LocalGitForge.Url(_new, "Lyra.Widget")}", line.Details);

        // The same address again changes nothing and is no error.
        await RepointedAsync(admin, seed, "Lyra.Widget");
    }

    [Fact]
    public async Task Repoint_ToAnotherOwnerWithTheSameName_ReplacesTheMirror_AndTakesTheNewDefaultBranch()
    {
        LocalGitForge.Publish(_old, "Widget", "develop", "old-only");
        LocalGitForge.Publish(_new, "Widget", "main", "develop");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var dto = await RepointedAsync(admin, seed, "Widget");

        Assert.Equal((_new, "widget", "main"), (dto.OwnerOrGroup, dto.Slug, dto.DefaultBranch));
        var path = MirrorPath(factory, seed, "widget");
        Assert.Equal("refs/heads/main", LocalGitForge.Git(path, "symbolic-ref", "HEAD"));
        Assert.Equal(["develop", "main"], Branches(path));
        Assert.Equal(LocalGitForge.Url(_new, "Widget"), LocalGitForge.Git(path, "config", "remote.origin.url"));
        Assert.Equal(["widget.git"], ProjectFolders(factory, seed));
    }

    [Theory]
    [InlineData("Widget")]
    [InlineData("Renamed")]
    public async Task Repoint_ACloneThatFailsMidway_LeavesTheFormerMirrorWhole(string repository)
    {
        LocalGitForge.Publish(_old, "Widget", "develop", "old-only");
        LocalGitForge.PublishBroken(_new, repository, "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var reason = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, repository), HttpStatusCode.BadRequest);

        Assert.Contains("nothing changed", reason, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Widget", "develop", "old-only");
    }

    [Theory]
    [InlineData("missing", HttpStatusCode.BadRequest, "Could not reach")]
    [InlineData("private", HttpStatusCode.BadRequest, "public HTTPS address")]
    [InlineData("empty", HttpStatusCode.BadRequest, "holds no commit")]
    [InlineData("writable", HttpStatusCode.Conflict, "read with a credential or written to")]
    public async Task Repoint_Refused_LeavesTheProjectAndItsMirrorAsTheyWere(string scenario, HttpStatusCode expected, string cause)
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        LocalGitForge.PublishEmpty(_new, "Empty");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget", writeEnabled: scenario == "writable");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var url = scenario switch
        {
            "missing" => LocalGitForge.Url(_new, "Missing"),
            "private" => "https://10.0.0.5/LyraEuropa/LyraEuropa.Widget.git",
            "empty" => LocalGitForge.Url(_new, "Empty"),
            _ => LocalGitForge.Url(_new, "Lyra.Widget")
        };

        Assert.Contains(cause, await RefusedAsync(admin, seed, url, expected), StringComparison.Ordinal);

        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    [Fact]
    public async Task Repoint_NeedsWriteOnTheProjectItself()
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(factory.Services, "elsewhere");
        using var anonymous = factory.CreateClient();
        using var reader = await ClientAsync(factory, "reader", seed.OrganizationId, seed.ProjectId, Permission.Read);
        using var stranger = await ClientAsync(factory, "stranger", elsewhere.OrganizationId, resourceId: null, Permission.Write);
        using var writer = await ClientAsync(factory, "writer", seed.OrganizationId, seed.ProjectId, Permission.Write);

        using (_host.QuietConsoleForProvokedRefusals())
        {
            foreach (var (client, expected) in new[]
                     {
                         (anonymous, HttpStatusCode.Unauthorized), (reader, HttpStatusCode.Forbidden), (stranger, HttpStatusCode.Forbidden)
                     })
            {
                using var refused = await PutAsync(client, seed, LocalGitForge.Url(_new, "Lyra.Widget"));
                Assert.Equal(expected, refused.StatusCode);
                await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
            }
        }

        // The refused ones hold a real right: the reader reads this project, the stranger writes its own.
        using (var read = await reader.GetAsync($"/api/external-repos/project/{seed.ProjectId}", Ct))
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using (var own = await stranger.PostAsync($"/api/external-repos/project/{elsewhere.ProjectId}/sync", content: null, Ct))
            Assert.Equal(HttpStatusCode.NotFound, own.StatusCode);
        Assert.Equal("Lyra.Widget", (await RepointedAsync(writer, seed, "Lyra.Widget")).RepositoryName);
    }

    [Theory]
    [InlineData("Lyra.Widget", "OMNI-widget", null, "'omni-widget'")]
    [InlineData("Omni.Widget", "omni-widget", "develop", "'develop'")]
    [InlineData("Lyra.Widget", "lyra-widget", "develop", "'develop'")]
    public async Task Repoint_APipelineWhoseSourceWouldBreak_IsRefusedAndNamed(string repository, string named, string? branch, string cause)
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, repository, "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        var pipeline = await NameSourceAsync(factory, seed, named, branch);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var reason = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, repository), HttpStatusCode.Conflict);

        Assert.Contains($"'{pipeline}'", reason, StringComparison.Ordinal);
        Assert.Contains(cause, reason, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    [Fact]
    public async Task Repoint_APipelineThatAlreadyNamesTheNewSlug_DoesNotStopIt()
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        await NameSourceAsync(factory, seed, "lyra-widget", "main");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        Assert.Equal("lyra-widget", (await RepointedAsync(admin, seed, "Lyra.Widget")).Slug);
    }

    [Theory]
    [InlineData(PipelineStatus.Pending)]
    [InlineData(PipelineStatus.Running)]
    [InlineData(PipelineStatus.WaitingForApproval)]
    [InlineData(PipelineStatus.AwaitingResume)]
    public async Task Repoint_WhileARunOfTheProjectIsNotOver_IsRefused(PipelineStatus status)
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        await ChangeAsync(factory, async db => (await db.PipelineRuns.SingleAsync(row => row.Id == seed.RunId, Ct)).Status = status);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var reason = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, "Lyra.Widget"), HttpStatusCode.Conflict);

        Assert.Contains("queued or running", reason, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    /// <summary>The run is launched after the first check, as the new repository is about to be cloned: the check made once
    /// the clone is there is what refuses the switch.</summary>
    [Fact]
    public async Task Repoint_ARunLaunchedDuringTheClone_IsRefused_AndLeavesTheFormerMirror()
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        Func<Task>? atNetwork = null;
        await using var factory = LocalGitForge.Serve(_host, beforeNetwork: () => atNetwork?.Invoke() ?? Task.CompletedTask);
        var seed = await SeedAsync(factory, "Omni.Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var reached = 0;
        // Of the request's commands that reach the new repository, the first is the probe and the second its clone.
        atNetwork = async () =>
        {
            if (++reached == 2)
                await ChangeAsync(factory, db =>
                {
                    db.PipelineRuns.Add(new PipelineRun { PipelineId = seed.PipelineId, Status = PipelineStatus.Pending });
                    return Task.CompletedTask;
                });
        };

        var reason = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, "Lyra.Widget"), HttpStatusCode.Conflict);

        Assert.Equal(2, reached);
        Assert.Contains("queued or running", reason, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    [Fact]
    public async Task Repoint_ACredentialNameThatIsTakenOrTooLong_SaysSo_AndLeavesNoClone()
    {
        var longName = new string('a', 90);
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        LocalGitForge.Publish(_new, longName, "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget", withCredentialRow: true);
        // Names are unique across the installation: the one that takes it belongs to another project.
        var elsewhere = await RbacAuditSeed.SeedTenantAsync(factory.Services, "credential");
        await ChangeAsync(factory, db =>
        {
            db.ServiceConnections.Add(new ServiceConnection { Name = $"git-{_new}-Lyra.Widget", ProjectId = elsewhere.ProjectId, EncryptedPayload = "x" });
            return Task.CompletedTask;
        });
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        var taken = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, "Lyra.Widget"), HttpStatusCode.Conflict);
        Assert.Contains($"'git-{_new}-Lyra.Widget' already exists", taken, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");

        var tooLong = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, longName), HttpStatusCode.BadRequest);
        Assert.Contains("100 characters", tooLong, StringComparison.Ordinal);
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    [Theory]
    [InlineData("Lyra.Widget")]
    [InlineData("Omni.Widget")]
    public async Task Repoint_ASaveThatFailsAfterTheClone_PutsTheFormerMirrorBack(string repository)
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, repository, "main");
        var rival = new RivalCredential(fixture.ConnectionString, $"git-{_new}-{repository}");
        await using var factory = LocalGitForge.Serve(_host, services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(rival)));
        var seed = await SeedAsync(factory, "Omni.Widget", withCredentialRow: true);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        rival.Armed = true;
        await RefusedAsync(admin, seed, LocalGitForge.Url(_new, repository), HttpStatusCode.Conflict);

        Assert.True(rival.Struck, "The rival credential was not written during the switch: the save did not fail.");
        await AssertUnchangedAsync(factory, seed, "Omni.Widget", "develop");
    }

    /// <summary>Windows refuses to remove or rename a directory that holds an open file; Linux does not.</summary>
    [PlatformFact("windows")]
    public async Task Repoint_AFormerMirrorThatCannotBeRemoved_IsReported_AndTheSwitchStands()
    {
        LocalGitForge.Publish(_old, "Omni.Widget", "develop");
        LocalGitForge.Publish(_new, "Lyra.Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Omni.Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        ExternalRepoDto dto;
        await using (File.Open(Path.Combine(MirrorPath(factory, seed, "omni-widget"), "HEAD"), FileMode.Open, FileAccess.Read, FileShare.Read))
            dto = await RepointedAsync(admin, seed, "Lyra.Widget");

        Assert.Contains($"{seed.ProjectId}/omni-widget.git", dto.Warning, StringComparison.Ordinal);
        Assert.Equal("lyra-widget", dto.Slug);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.AuditLogs.CountAsync(row => row.Action == "Repointed" && row.EntityId == seed.ConnectionId, Ct));
        Assert.Contains(_host.Warnings.Since(0), entry => entry.Contains("omni-widget.git", StringComparison.Ordinal));
    }

    [PlatformFact("windows")]
    public async Task Repoint_AMirrorInUseThatCannotBeSwapped_StaysInPlace()
    {
        LocalGitForge.Publish(_old, "Widget", "develop", "old-only");
        LocalGitForge.Publish(_new, "Widget", "main");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory, "Widget");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        await using (File.Open(Path.Combine(MirrorPath(factory, seed, "widget"), "HEAD"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var reason = await RefusedAsync(admin, seed, LocalGitForge.Url(_new, "Widget"), HttpStatusCode.Conflict);
            Assert.Contains("in use", reason, StringComparison.Ordinal);
        }

        await AssertUnchangedAsync(factory, seed, "Widget", "develop", "old-only");
    }

    internal sealed record Seed(
        int OrganizationId, int ProjectId, int ConnectionId, int MirrorId, int InternalId, int PipelineId, int RunId, string Owner);

    private Task<Seed> SeedAsync(
        WebApplicationFactory<Program> factory, string repository, bool writeEnabled = false, bool withCredentialRow = false) =>
        SeedAsync(factory.Services, _old, repository, writeEnabled, withCredentialRow);

    /// <summary>A project whose source is the mirror of <paramref name="owner"/>/<paramref name="repository"/>, cloned for real,
    /// beside an internal repository, with a pipeline and a finished run on it.</summary>
    internal static async Task<Seed> SeedAsync(
        IServiceProvider services, string owner, string repository, bool writeEnabled = false, bool withCredentialRow = false)
    {
        var tenant = await RbacAuditSeed.SeedTenantAsync(services, "repoint");
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = new GitConnection
        {
            ProjectId = tenant.ProjectId,
            ProviderType = GitProviderType.Gitea,
            BaseUrl = LocalGitForge.BaseUrl,
            OwnerOrGroup = owner,
            RepositoryName = repository,
            WriteEnabled = writeEnabled,
            // The host's own sweep stays out of the way: a test that wants one runs it.
            AutoSyncEnabled = false
        };
        if (withCredentialRow)
            connection.ServiceConnection = new ServiceConnection
            {
                Name = $"git-{owner}-{repository}",
                ProjectId = tenant.ProjectId,
                Type = ServiceConnectionType.Generic,
                EncryptedPayload = scope.ServiceProvider.GetRequiredService<Services.IEncryptionService>().EncryptValue("{\"AuthType\":0}")
            };
        db.GitConnections.Add(connection);
        await db.SaveChangesAsync(Ct);
        var slug = repository.ToLowerInvariant().Replace('.', '-');
        var mirror = new GitInternalRepo { ProjectId = tenant.ProjectId, Name = repository, Slug = slug, GitConnectionId = connection.Id };
        var own = new GitInternalRepo { ProjectId = tenant.ProjectId, Name = "internal", Slug = "internal", IsEmpty = false, LastPushAt = DateTime.UtcNow };
        db.GitInternalRepos.AddRange(mirror, own);
        await db.SaveChangesAsync(Ct);
        var status = await scope.ServiceProvider.GetRequiredService<IExternalRepoMirrorService>().SyncAsync(connection, mirror, Ct);
        Assert.True(status == GitMirrorStatus.Ready, connection.LastFetchError);
        var project = await db.Projects.SingleAsync(row => row.Id == tenant.ProjectId, Ct);
        project.GitConnectionId = connection.Id;
        project.DefaultBranch = mirror.DefaultBranch;
        project.Description = "Kept";
        project.RepositoryUrl = $"https://api.example/git/{project.Id}/{slug}.git";
        (await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct)).SourceRepositoryId = mirror.Id;
        var run = new PipelineRun { PipelineId = tenant.PipelineId, Status = PipelineStatus.Success };
        db.PipelineRuns.Add(run);
        await db.SaveChangesAsync(Ct);
        return new Seed(tenant.OrganizationId, tenant.ProjectId, connection.Id, mirror.Id, own.Id, tenant.PipelineId, run.Id, owner);
    }

    internal static string MirrorPath(WebApplicationFactory<Program> factory, Seed seed, string slug)
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IExternalRepoMirrorService>().ResolveMirrorPath(seed.ProjectId, slug);
    }

    internal static async Task ChangeAsync(WebApplicationFactory<Program> factory, Func<AppDbContext, Task> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await change(db);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Every directory of the project's repositories: a clone, a staged copy or a kept mirror left behind shows here.</summary>
    private static string[] ProjectFolders(WebApplicationFactory<Program> factory, Seed seed) =>
        [.. Directory.GetDirectories(Path.GetDirectoryName(MirrorPath(factory, seed, "any"))!).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal)];

    private static string[] Branches(string path) =>
        LocalGitForge.Git(path, "for-each-ref", "--format=%(refname:short)", "refs/heads/").Split('\n', StringSplitOptions.TrimEntries);

    private static async Task AssertUnchangedAsync(WebApplicationFactory<Program> factory, Seed seed, string repository, params string[] branches)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var slug = repository.ToLowerInvariant().Replace('.', '-');
        var connection = await db.GitConnections.AsNoTracking().SingleAsync(row => row.Id == seed.ConnectionId, Ct);
        Assert.Equal((seed.Owner, repository, GitMirrorStatus.Ready), (connection.OwnerOrGroup, connection.RepositoryName, connection.MirrorStatus));
        var mirror = await db.GitInternalRepos.AsNoTracking().SingleAsync(row => row.Id == seed.MirrorId, Ct);
        Assert.Equal((repository, slug, branches[0]), (mirror.Name, mirror.Slug, mirror.DefaultBranch));
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.ProjectId, Ct);
        Assert.Equal((branches[0], $"https://api.example/git/{seed.ProjectId}/{slug}.git"), (project.DefaultBranch, project.RepositoryUrl));
        Assert.Equal([$"{slug}.git"], ProjectFolders(factory, seed));
        var path = MirrorPath(factory, seed, slug);
        Assert.Equal($"refs/heads/{branches[0]}", LocalGitForge.Git(path, "symbolic-ref", "HEAD"));
        Assert.Equal(branches.Order(StringComparer.Ordinal), Branches(path));
        Assert.Equal(LocalGitForge.Url(seed.Owner, repository), LocalGitForge.Git(path, "config", "remote.origin.url"));
        Assert.False(await db.AuditLogs.AnyAsync(row => row.Action == "Repointed" && row.EntityId == seed.ConnectionId, Ct));
    }

    /// <summary>A pipeline of the project whose definition is elsewhere and whose workspace is the repository it names by slug.</summary>
    private static async Task<string> NameSourceAsync(WebApplicationFactory<Program> factory, Seed seed, string slug, string? branch)
    {
        var name = $"zz-deploy-{Guid.NewGuid():N}"[..20];
        await ChangeAsync(factory, db =>
        {
            db.Pipelines.Add(new Pipeline
            {
                Name = name,
                ProjectId = seed.ProjectId,
                SourceRepositoryId = seed.InternalId,
                YamlDefinition = $"name: {name}\nsource:\n  repository: {slug}\n{(branch is null ? "" : $"  branch: {branch}\n")}"
                    + "stages:\n  - name: Build\n    steps:\n      - name: Say\n        shell: echo one\n"
            });
            return Task.CompletedTask;
        });
        return name;
    }

    private static async Task<HttpClient> ClientAsync(
        WebApplicationFactory<Program> factory, string prefix, int organizationId, int? resourceId, Permission permission)
    {
        var (_, username) = await IntegrationUsers.CreateAsync(
            factory.Services, prefix, [new IntegrationUsers.Grant(ResourceType.Project, resourceId, permission)], organizationId);
        return await IntegrationUsers.LoginClientAsync(factory, username);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Seed seed, string url) =>
        client.PutAsJsonAsync($"/api/external-repos/project/{seed.ProjectId}/address", new RepointExternalRepoRequest { RepositoryUrl = url }, Ct);

    private async Task<ExternalRepoDto> RepointedAsync(HttpClient client, Seed seed, string repository)
    {
        using var response = await PutAsync(client, seed, LocalGitForge.Url(_new, repository));
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<ExternalRepoDto>(IntegrationJsonOptions.Default, Ct))!;
    }

    /// <summary>The message of the refusal.</summary>
    private async Task<string> RefusedAsync(HttpClient client, Seed seed, string url, HttpStatusCode expected)
    {
        using var quiet = _host.QuietConsoleForProvokedRefusals();
        using var response = await PutAsync(client, seed, url);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return (await response.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct))!.Message;
    }

    /// <summary>Another request that takes the credential's name at the last moment, from its own connection: the switch's save
    /// then fails on the real unique index, after every check passed and with the new clone already on disk.</summary>
    private sealed class RivalCredential(string connectionString, string name) : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool Struck { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var takesTheName = eventData.Context!.ChangeTracker.Entries<ServiceConnection>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.Name == name);
            if (Armed && !Struck && takesTheName)
            {
                Struck = true;
                await using var rival = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
                rival.ServiceConnections.Add(new ServiceConnection { Name = name, EncryptedPayload = "x" });
                await rival.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }
}
