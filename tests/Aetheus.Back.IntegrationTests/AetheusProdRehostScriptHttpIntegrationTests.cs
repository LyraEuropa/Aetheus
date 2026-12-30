// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A project leaves the mirror of its external repository for a repository hosted by Aetheus, with the commands of
/// <c>scripts/aetheus-prod.ps1</c>: <c>repo-create</c>, <c>repo-push</c>, <c>pipeline-source</c>, <c>repo-detach</c>. Real: the
/// script, its token, HTTP, git over HTTP, the services, PostgreSQL and the mirror of <see cref="LocalGitForge"/>, the confirmed
/// deletion included. Not covered: a forge reached over HTTPS. Every refusal is in <c>AetheusProdRehostScriptTests</c>, against a
/// double; what the server deletes, or keeps when the database refuses, is in <c>ExternalRepoDetachHttpIntegrationTests</c>.
/// </summary>
public sealed class AetheusProdRehostScriptHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [PlatformFact("windows")]
    public async Task ALibraryIsMovedToAHostedRepository_AndItsMirrorGoesOnlyWithTheConfirmation()
    {
        var owner = $"zz-lib-{Guid.NewGuid():N}"[..20];
        var published = LocalGitForge.Publish(owner, "Omni.Widget", "develop", "release");
        LocalGitForge.Git(published, "tag", "1.0.0", "develop");
        await using var host = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = LocalGitForge.Serve(host);
        factory.UseKestrel(0);
        factory.StartServer();
        // git reaches the hosted repository on the port this host was given.
        factory.Services.GetRequiredService<IConfiguration>()["GitLight:CloneBaseUrl"] = factory.ClientOptions.BaseAddress.ToString();
        var seed = await ExternalRepoRepointHttpIntegrationTests.SeedAsync(factory.Services, owner, "Omni.Widget");
        var mirrorPath = ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget");
        var patFile = await AetheusProdRenameScriptHttpIntegrationTests.WritePatFileAsync(factory);
        Task<string> Run(int exitCode, params string[] arguments) =>
            AetheusProdRenameScriptHttpIntegrationTests.RunScriptAsync(factory, patFile, arguments, exitCode);
        try
        {
            // The hosted repository: the dry runs create and send nothing.
            string[] create = ["repo-create", "-Project", $"{seed.ProjectId}", "-Name", "Lyra.Widget"];
            Assert.Contains("not sent", await Run(0, [.. create, "-WhatIf"]), StringComparison.Ordinal);
            Assert.Equal(2, (await RepositoriesAsync(factory, seed)).Count);
            await Run(0, create);
            var hosted = (await RepositoriesAsync(factory, seed)).Single(row => row.Slug == "lyra-widget");
            string[] push = ["repo-push", "-Repo", $"{hosted.Id}", "-Source", published];
            var planned = await Run(0, [.. push, "-WhatIf"]);
            Assert.Contains("refs/heads/release", planned, StringComparison.Ordinal);
            Assert.Contains("2 branch(es) and 1 tag(s)", planned, StringComparison.Ordinal);
            Assert.True((await RepositoriesAsync(factory, seed)).Single(row => row.Id == hosted.Id).IsEmpty);
            await Run(0, push);

            // A pipeline still on the mirror stops the detachment, confirmed or not.
            var projectName = await ProjectNameAsync(factory, seed);
            string[] detach = ["repo-detach", "-Project", $"{seed.ProjectId}", "-Repo", $"{hosted.Id}"];
            Assert.Contains($"pipeline {seed.PipelineId}", await Run(2, [.. detach, "-ConfirmName", projectName]), StringComparison.Ordinal);

            string[] bind = ["pipeline-source", "-Pipeline", $"{seed.PipelineId}", "-Repo", $"{hosted.Id}"];
            var before = await PipelineAsync(factory, seed);
            Assert.Contains("not sent", await Run(0, [.. bind, "-WhatIf"]), StringComparison.Ordinal);
            Assert.Equal(before, await PipelineAsync(factory, seed));
            Assert.Contains("no other field differs", await Run(0, bind), StringComparison.Ordinal);
            var bound = await PipelineAsync(factory, seed);
            Assert.Equal(["SourceRepositoryId", "UpdatedAt"], before.Keys.Where(key => before[key] != bound[key]).Order(StringComparer.Ordinal));
            Assert.Equal($"{hosted.Id}", bound["SourceRepositoryId"]);
            Assert.Contains("nothing to send", await Run(0, bind), StringComparison.Ordinal);

            // To another branch and back: the definition follows, in the repository too.
            var hostedPath = ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "lyra-widget");
            Assert.Contains("has no branch 'absent'", await Run(2, [.. bind, "-Branch", "absent"]), StringComparison.Ordinal);
            Assert.Contains("on release", await Run(0, [.. bind, "-Branch", "release"]), StringComparison.Ordinal);
            Assert.Equal("release", (await PipelineAsync(factory, seed))["SourceBranch"]);
            Assert.NotEmpty(LocalGitForge.Git(hostedPath, "ls-tree", "--name-only", "release", ".pipeline/"));
            Assert.Empty(LocalGitForge.Git(hostedPath, "ls-tree", "--name-only", "develop", ".pipeline/"));
            await Run(0, [.. bind, "-Branch", "develop"]);
            Assert.Equal("develop", (await PipelineAsync(factory, seed))["SourceBranch"]);
            bound = await PipelineAsync(factory, seed);

            // The hosted develop is one commit ahead (the definition): its history contains the mirror's.
            var plan = await Run(0, [.. detach, "-WhatIf"]);
            Assert.Contains($"contained, repository {hosted.Id} is ahead", plan, StringComparison.Ordinal);
            Assert.Contains("tags that repository", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("count not given", plan, StringComparison.Ordinal);
            // The project also has an older repository: the kept one is its source all the same.
            Assert.Contains($"the project's source becomes {hosted.Id} 'lyra-widget'", plan, StringComparison.Ordinal);
            await Run(2, detach);
            await Run(2, [.. detach, "-ConfirmName", projectName.ToUpperInvariant()]);
            Assert.True(Directory.Exists(mirrorPath));
            Assert.Contains(await RepositoriesAsync(factory, seed), row => row.Id == seed.MirrorId);

            // What the external repository received since the last fetch is only seen by synchronizing: the dry run says it did not,
            // the confirmed one does, and refuses what the kept repository lacks.
            LocalGitForge.Git(published, "update-ref", "refs/heads/hotfix", "develop");
            LocalGitForge.Git(published, "update-ref", "refs/tags/2.0.0", "release");
            Assert.Contains("was NOT synchronized", await Run(0, [.. detach, "-WhatIf"]), StringComparison.Ordinal);
            var stopped = await Run(2, [.. detach, "-ConfirmName", projectName]);
            Assert.Contains("mirror synchronized: Ready", stopped, StringComparison.Ordinal);
            Assert.Contains("REFUSED: branch 'hotfix'", stopped, StringComparison.Ordinal);
            Assert.Contains("REFUSED: 1 tag(s) of the mirror would be lost: 2.0.0", stopped, StringComparison.Ordinal);
            Assert.True(Directory.Exists(mirrorPath));
            LocalGitForge.Git(published, "push", "--quiet", hostedPath, "hotfix");
            stopped = await Run(2, [.. detach, "-ConfirmName", projectName]);
            Assert.DoesNotContain("hotfix' (", stopped, StringComparison.Ordinal);
            Assert.Contains("REFUSED: 1 tag(s) of the mirror would be lost: 2.0.0", stopped, StringComparison.Ordinal);

            // An external repository that no longer answers: what it held cannot be known, nothing is deleted.
            Directory.Move(published, $"{published}-away");
            Assert.Contains("REFUSED: the mirror is not up to date (status Error", await Run(2, [.. detach, "-AcceptMissingTags", "-ConfirmName", projectName]), StringComparison.Ordinal);
            Directory.Move($"{published}-away", published);
            Assert.Contains(await RepositoriesAsync(factory, seed), row => row.Id == seed.MirrorId);

            var done = await Run(0, [.. detach, "-AcceptMissingTags", "-ConfirmName", projectName]);
            Assert.Contains("Detached: the 1 pipeline(s) and the project's other fields are unchanged", done, StringComparison.Ordinal);
            Assert.False(Directory.Exists(mirrorPath));
            Assert.Equal(hosted.Id, await SourceAsync(factory, seed));
            Assert.Equal([seed.InternalId, hosted.Id], (await RepositoriesAsync(factory, seed)).Select(row => row.Id).Order());
            Assert.Equal(bound, await PipelineAsync(factory, seed));
            Assert.Contains("has no external repository to detach", await Run(2, [.. detach, "-ConfirmName", projectName]), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(patFile);
        }
    }

    /// <summary>What an error 500 of the earlier versions left: the mirror's row without its copy on disk. The dry run cannot compare
    /// what is no longer there; the confirmed command synchronizes first, which brings the copy back, compares, then ends the
    /// detachment.</summary>
    [PlatformFact("windows")]
    public async Task AProjectLeftHalfDetached_IsFinishedByTheSameCommand()
    {
        var owner = $"zz-half-{Guid.NewGuid():N}"[..20];
        var published = LocalGitForge.Publish(owner, "Omni.Widget", "develop");
        await using var host = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = LocalGitForge.Serve(host);
        factory.UseKestrel(0);
        factory.StartServer();
        factory.Services.GetRequiredService<IConfiguration>()["GitLight:CloneBaseUrl"] = factory.ClientOptions.BaseAddress.ToString();
        var seed = await ExternalRepoRepointHttpIntegrationTests.SeedAsync(factory.Services, owner, "Omni.Widget");
        var mirrorPath = ExternalRepoRepointHttpIntegrationTests.MirrorPath(factory, seed, "omni-widget");
        var patFile = await AetheusProdRenameScriptHttpIntegrationTests.WritePatFileAsync(factory);
        Task<string> Run(int exitCode, params string[] arguments) =>
            AetheusProdRenameScriptHttpIntegrationTests.RunScriptAsync(factory, patFile, arguments, exitCode);
        try
        {
            await Run(0, "repo-create", "-Project", $"{seed.ProjectId}", "-Name", "Lyra.Widget");
            var hosted = (await RepositoriesAsync(factory, seed)).Single(row => row.Slug == "lyra-widget");
            await Run(0, "repo-push", "-Repo", $"{hosted.Id}", "-Source", published);
            await Run(0, "pipeline-source", "-Pipeline", $"{seed.PipelineId}", "-Repo", $"{hosted.Id}");
            await ExternalRepoRepointHttpIntegrationTests.ChangeAsync(factory, async db =>
            {
                var project = await db.Projects.SingleAsync(row => row.Id == seed.ProjectId, Ct);
                project.GitConnectionId = null;
                project.RepositoryUrl = null;
            });
            ExternalRepoDetachHttpIntegrationTests.DeleteDirectory(mirrorPath);
            string[] detach = ["repo-detach", "-Project", $"{seed.ProjectId}", "-Repo", $"{hosted.Id}"];

            Assert.Contains("the API lists no branch of the mirror", await Run(2, [.. detach, "-WhatIf"]), StringComparison.Ordinal);
            Assert.Contains(await RepositoriesAsync(factory, seed), row => row.Id == seed.MirrorId);
            Assert.Contains("Detached: the 1 pipeline(s)",
                await Run(0, [.. detach, "-ConfirmName", await ProjectNameAsync(factory, seed)]), StringComparison.Ordinal);

            Assert.False(Directory.Exists(mirrorPath));
            Assert.DoesNotContain(await RepositoriesAsync(factory, seed), row => row.Id == seed.MirrorId);
        }
        finally
        {
            File.Delete(patFile);
        }
    }

    private static async Task<List<GitInternalRepo>> RepositoriesAsync(
        WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.GitInternalRepos.AsNoTracking().Where(row => row.ProjectId == seed.ProjectId).ToListAsync(Ct);
    }

    private static async Task<int?> SourceAsync(
        WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Projects.Where(row => row.Id == seed.ProjectId).Select(row => row.SourceRepositoryId).SingleAsync(Ct);
    }

    private static async Task<string> ProjectNameAsync(
        WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Projects.Where(row => row.Id == seed.ProjectId).Select(row => row.Name).SingleAsync(Ct);
    }

    /// <summary>Every column of the pipeline, the ones no API returns included.</summary>
    private static async Task<SortedDictionary<string, string?>> PipelineAsync(
        WebApplicationFactory<Program> factory, ExternalRepoRepointHttpIntegrationTests.Seed seed)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Pipelines.SingleAsync(pipeline => pipeline.Id == seed.PipelineId, Ct);
        var values = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in db.Entry(row).Properties)
            values[property.Metadata.Name] = property.CurrentValue is DateTime time ? time.ToString("O") : property.CurrentValue?.ToString();
        return values;
    }
}
