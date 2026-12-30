// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Organizations;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Releases;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>A29-7: a project may publish packages (<c>-validation</c>) and a site (<c>-candidate</c>). No selector that chooses a
/// release by itself (latest, previous, rollback) may then choose a package release; a version or an id asked for is honoured.</summary>
public sealed class ValidationReleaseSelectionIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private const string OtherCommit = "ffffffffffffffffffffffffffffffffffffffff";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProjectWithBoth_ARelativeSelectorNeverPicksThePackageRelease()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-package-validation");
        var showcase = await seed.PipelineAsync("lib-showcase-candidate");
        await seed.ReleaseAsync(showcase, "1.0", day: 1, ReleaseStatus.Superseded);
        await seed.ReleaseAsync(showcase, "2.0", day: 2, ReleaseStatus.Deployed);
        var package = await seed.ReleaseAsync(validation, "3.0", day: 3);

        Assert.Equal("2.0", await seed.PickAsync("latest"));
        Assert.Equal("2.0", await seed.PickAsync("latest-published"));
        Assert.Equal("2.0", await seed.PickAsync("current-deployed"));
        Assert.Equal("2.0", await seed.PreviousPublishedAsync());
        Assert.Equal("2.0", await seed.PreviousDeployedAsync());
        Assert.Equal("3.0", await seed.PickAsync("3.0"));
        Assert.Equal("3.0", await seed.PickAsync($"{package.Id}"));
    }

    [Fact]
    public async Task ProjectWithBoth_APackageReleaseSomeoneOnceDeployedStaysOutOfTheRollback()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-package-validation");
        var showcase = await seed.PipelineAsync("lib-showcase-candidate");
        var deploy = await seed.PipelineAsync("lib-deploy-prod", template: null);
        await seed.ReleaseAsync(showcase, "1.0", day: 1, ReleaseStatus.Superseded, recordedBy: deploy);
        // Deployed by an explicit version: the run that last recorded it is the deployment, its publisher stays the validation.
        await seed.ReleaseAsync(validation, "2.0", day: 2, ReleaseStatus.Superseded, recordedBy: deploy);
        var live = await seed.ReleaseAsync(showcase, "3.0", day: 3, ReleaseStatus.Deployed, recordedBy: deploy);

        Assert.Equal("1.0", await seed.PreviousDeployedAsync(currentCommit: live.CommitHash!));
        Assert.Equal("1.0", await seed.PreviousPublishedAsync(currentCommit: live.CommitHash!));

        var releases = new ReleaseRepository(seed.Db);
        var current = await releases.FindReleaseAsync(live.Id, Ct);
        var rollback = await releases.FindPreviousPublishedWithArtifactAsync(current!, Ct);
        Assert.Equal("1.0", rollback?.Version);

        var target = (await releases.GetRedeployTargetsAsync([seed.ProjectId], Ct))[seed.ProjectId];
        Assert.Equal("1.0", (await releases.FindReleaseAsync(target.PreviousReleaseId, Ct))!.Version);
    }

    [Fact]
    public async Task ProjectWithBoth_APackageReleaseIsNoRollbackContractOfTheSite()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-package-validation");
        await seed.PipelineAsync("lib-showcase-candidate");
        await seed.ReleaseAsync(validation, "1.0", day: 1);
        var artifacts = new ArtifactRepository(seed.Db);

        Assert.False(await artifacts.HasPublishedRollbackContractReleaseAsync(seed.ProjectId, Ct));
        Assert.False(await artifacts.RequiresPreviousPublishedArtifactAsync(seed.ProjectId, OtherCommit, "app", Ct));
        Assert.Null(await seed.PickAsync("latest-published"));
        Assert.Null(await seed.PreviousPublishedAsync());
    }

    [Theory]
    [InlineData("lib-package-validation")]
    [InlineData("site-candidate")]
    public async Task ProjectWithOneUmbrella_SelectorsAreUnchanged(string umbrella)
    {
        await using var seed = await SeedAsync();
        var pipeline = await seed.PipelineAsync(umbrella);
        var deploy = await seed.PipelineAsync("site-deploy-prod", template: null);
        await seed.ReleaseAsync(pipeline, "1.0", day: 1, ReleaseStatus.Superseded, recordedBy: deploy);
        await seed.ReleaseAsync(pipeline, "2.0", day: 2);

        Assert.Equal("2.0", await seed.PickAsync("latest"));
        Assert.Equal("2.0", await seed.PickAsync("latest-published"));
        Assert.Equal("2.0", await seed.PreviousPublishedAsync());
        Assert.Equal("1.0", await seed.PreviousDeployedAsync());
    }

    [Fact]
    public async Task RenamedPipelines_KeepTheirReleasesInTheRoleOfTheirCurrentName()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-validation");
        var showcase = await seed.PipelineAsync("lib-candidate");
        await seed.ReleaseAsync(showcase, "1.0", day: 1);
        await seed.ReleaseAsync(validation, "2.0", day: 2);

        validation.Name = "lib-package-validation";
        showcase.Name = "lib-showcase-candidate";
        await seed.Db.SaveChangesAsync(Ct);

        Assert.Equal("1.0", await seed.PickAsync("latest"));
        Assert.Equal("1.0", await seed.PickAsync("latest-published"));
        Assert.Equal("1.0", await seed.PreviousPublishedAsync());
    }

    /// <summary>The shape of the application-candidate template: the umbrella publishes the release, its payload is on the run of
    /// the CI pipeline it started. Deleting the umbrella leaves that payload and erases who published the release.</summary>
    [Fact]
    public async Task DeletingTheValidation_WhileItsPayloadIsOnACiRun_NeverHandsThePackageToASelector()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-package-validation");
        var showcase = await seed.PipelineAsync("lib-showcase-candidate");
        var ci = await seed.PipelineAsync("lib-ci", template: "application-ci");
        await seed.ReleaseAsync(showcase, "1.0", day: 1, payloadOf: ci);
        await seed.ReleaseAsync(validation, "2.0", day: 2, payloadOf: ci);

        var refusal = await Record.ExceptionAsync(() => DeletePipelineAsync(validation.Id));

        Assert.Equal("1.0", await seed.PickAsync("latest"));
        Assert.Equal("1.0", await seed.PickAsync("latest-published"));
        Assert.Equal("1.0", await seed.PreviousPublishedAsync());
        Assert.Contains("2.0", Assert.IsType<ConflictException>(refusal).Message, StringComparison.Ordinal);
        Assert.True(await seed.Db.Pipelines.AnyAsync(pipeline => pipeline.Id == validation.Id, Ct));
    }

    [Fact]
    public async Task DeletingTheValidation_OnceItsPayloadsAreGone_LeavesNothingASelectorCanDeploy()
    {
        await using var seed = await SeedAsync();
        var validation = await seed.PipelineAsync("lib-package-validation");
        var showcase = await seed.PipelineAsync("lib-showcase-candidate");
        var ci = await seed.PipelineAsync("lib-ci", template: "application-ci");
        await seed.ReleaseAsync(showcase, "1.0", day: 1, payloadOf: ci);
        var package = await seed.ReleaseAsync(validation, "2.0", day: 2, payloadOf: ci);
        // A payload on the validation's own run goes with that run: it does not hold the deletion back.
        await seed.ReleaseAsync(validation, "3.0", day: 3);
        seed.Db.PipelineArtifacts.RemoveRange(package.Artifacts);
        await seed.Db.SaveChangesAsync(Ct);

        await DeletePipelineAsync(validation.Id);

        Assert.False(await seed.Db.Pipelines.AnyAsync(pipeline => pipeline.Id == validation.Id, Ct));
        Assert.Equal("1.0", await seed.PickAsync("latest-published"));
        Assert.Equal("1.0", await seed.PreviousPublishedAsync());
        Assert.Null(await seed.PickAsync("latest"));
    }

    [Theory]
    [InlineData("lib-package-validation", null)]
    [InlineData("site-candidate", null)]
    [InlineData("site-candidate", "lib-package-validation")]
    public async Task DeletingAnotherUmbrella_IsNotHeldBack(string deleted, string? other)
    {
        await using var seed = await SeedAsync();
        var pipeline = await seed.PipelineAsync(deleted);
        if (other is not null) await seed.PipelineAsync(other);
        var ci = await seed.PipelineAsync("lib-ci", template: "application-ci");
        await seed.ReleaseAsync(pipeline, "1.0", day: 1, payloadOf: ci);

        await DeletePipelineAsync(pipeline.Id);

        Assert.False(await seed.Db.Pipelines.AnyAsync(item => item.Id == pipeline.Id, Ct));
        Assert.Equal("1.0", await seed.PickAsync("latest-published"));
    }

    [Fact]
    public async Task AReleaseWhosePublisherIsNoLongerKnown_StaysARollbackTarget()
    {
        await using var seed = await SeedAsync();
        await seed.PipelineAsync("lib-package-validation");
        var showcase = await seed.PipelineAsync("lib-showcase-candidate");
        var release = await seed.ReleaseAsync(showcase, "1.0", day: 1, ReleaseStatus.Superseded);
        release.PipelineRunId = null;
        release.CreatedByPipelineRunId = null;
        await seed.Db.SaveChangesAsync(Ct);

        Assert.Equal("1.0", await seed.PickAsync("latest-published"));
        Assert.Equal("1.0", await seed.PreviousDeployedAsync());
    }

    /// <summary>The delete a user runs, on its own context: the real service and database, the git repository doubled.</summary>
    private async Task DeletePipelineAsync(int pipelineId)
    {
        await using var db = NewContext();
        var repository = new PipelineRepository(
            db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
            Substitute.For<IPipelineTaskLifecycle>(), Substitute.For<IPipelineRunLineageReader>());
        var git = Substitute.For<IPipelineGitService>();
        git.ApplyProjectPipelineChangeAsync(null, null, null, "", Ct).ReturnsForAnyArgs((GitWriteOutcome.Committed, (string?)null));
        var service = new PipelineService(
            repository, git, Substitute.For<IAuditService>(),
            NullLogger<PipelineService>.Instance, Substitute.For<IEntityChangeNotifier>(),
            Substitute.For<IHttpContextAccessor>(), TimeProvider.System, new PipelineTemplateResolver(repository),
            Substitute.For<IOrganizationRepository>(), new PipelineDeletionGuardRepository(db));
        Assert.True(await service.DeletePipelineAsync(pipelineId, Ct));
    }

    private async Task<Seed> SeedAsync()
    {
        await ResetAndMigrateAsync();
        var db = NewContext();
        var organization = new Organization { Name = "Selection", Slug = $"selection-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var project = new Project { Name = $"selection-{Guid.NewGuid():N}", OrganizationId = organization.Id };
        db.Projects.Add(project);
        await db.SaveChangesAsync(Ct);
        return new Seed(db, project.Id);
    }

    private sealed class Seed(AppDbContext db, int projectId) : IAsyncDisposable
    {
        public AppDbContext Db => db;
        public int ProjectId => projectId;

        public async Task<Pipeline> PipelineAsync(string name, string? template = "application-candidate")
        {
            var pipeline = new Pipeline { Name = name, ProjectId = projectId, TemplateReferenceName = template };
            db.Pipelines.Add(pipeline);
            await db.SaveChangesAsync(Ct);
            return pipeline;
        }

        /// <summary>A release of <paramref name="publisher"/> with its payload "app"; <paramref name="recordedBy"/> is the
        /// pipeline whose run last recorded it (a deployment), <paramref name="payloadOf"/> the one whose run holds the payload
        /// (the CI of an umbrella); the publisher when not given.</summary>
        public async Task<Release> ReleaseAsync(
            Pipeline publisher, string version, int day, ReleaseStatus status = ReleaseStatus.Published, Pipeline? recordedBy = null,
            Pipeline? payloadOf = null)
        {
            var at = new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc);
            var commit = new string(version[0], 40);
            var published = new PipelineRun { PipelineId = publisher.Id, Status = PipelineStatus.Success, CommitHash = commit };
            var recorded = recordedBy is null
                ? published
                : new PipelineRun { PipelineId = recordedBy.Id, Status = PipelineStatus.Success, CommitHash = commit };
            var built = payloadOf is null
                ? published
                : new PipelineRun { PipelineId = payloadOf.Id, Status = PipelineStatus.Success, CommitHash = commit };
            var release = new Release
            {
                ProjectId = projectId,
                Version = version,
                Status = status,
                CommitHash = commit,
                DetectedAt = at,
                PublishedAt = at,
                CreatedByPipelineRun = published,
                PipelineRun = recorded,
                Artifacts =
                [
                    new PipelineArtifact
                    {
                        PipelineId = (payloadOf ?? publisher).Id,
                        ProjectId = projectId,
                        PipelineRun = built,
                        Name = "app",
                        FilePath = $"/artifacts/{version}",
                        EnvironmentName = "prod",
                        CreatedAt = at
                    }
                ]
            };
            db.Releases.Add(release);
            await db.SaveChangesAsync(Ct);
            return release;
        }

        public async Task<string?> PickAsync(string selector)
        {
            var selection = await new ArtifactRepository(db).FindReleaseArtifactSelectionAsync(projectId, selector, "app", Ct);
            return selection is null ? null : await VersionAsync(selection.ReleaseId);
        }

        public async Task<string?> PreviousPublishedAsync(string currentCommit = OtherCommit) =>
            await VersionOfAsync(await new ArtifactRepository(db)
                .FindPreviousPublishedReleaseArtifactAsync(projectId, currentCommit, "app", Ct));

        public async Task<string?> PreviousDeployedAsync(string currentCommit = OtherCommit) =>
            await VersionOfAsync(await new ArtifactRepository(db)
                .FindPreviousDeployedReleaseArtifactAsync(projectId, currentCommit, "app", Ct));

        public ValueTask DisposeAsync() => db.DisposeAsync();

        private Task<string> VersionAsync(int releaseId) =>
            db.Releases.Where(release => release.Id == releaseId).Select(release => release.Version).SingleAsync(Ct);

        private async Task<string?> VersionOfAsync(PipelineArtifact? artifact) =>
            artifact is null
                ? null
                : await db.Releases.Where(release => release.Artifacts.Any(item => item.Id == artifact.Id))
                    .Select(release => release.Version).SingleAsync(Ct);
    }
}
