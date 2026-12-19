// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>The version column of the project list runs one set-based <c>GroupBy</c> over the releases (never one query
/// per project). EF InMemory evaluates it in memory, so this class runs the same read against the production Postgres
/// engine: the translation, the ranking (deployed, then superseded, then published) and the per-project isolation.</summary>
public sealed class ProjectDeployedVersionIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task TheVersionColumn_IsTranslatedByPostgres_AndRanksDeployedThenSupersededThenPublished()
    {
        await fixture.ResetAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        int live;
        int deployedBefore;
        int candidateOnly;
        int nothing;
        await using (var seed = new AppDbContext(options))
        {
            var organization = new Organization { Name = $"org-{Guid.NewGuid():N}", Slug = $"s{Guid.NewGuid():N}"[..12] };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            Project NewProject(string name)
            {
                var project = new Project { Name = name, OrganizationId = organization.Id };
                seed.Projects.Add(project);
                return project;
            }
            var liveProject = NewProject("Live");
            var deployedBeforeProject = NewProject("Deployed before");
            var candidateProject = NewProject("Candidate only");
            var nothingProject = NewProject("Nothing");
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);

            void AddRelease(Project project, string version, ReleaseStatus status, DateTime publishedAt) =>
                seed.Releases.Add(new Release { ProjectId = project.Id, Version = version, Status = status, PublishedAt = publishedAt });
            AddRelease(liveProject, "2.0.0", ReleaseStatus.Superseded, T0);
            AddRelease(liveProject, "2.1.0", ReleaseStatus.Deployed, T0.AddDays(1));
            AddRelease(liveProject, "2.2.0", ReleaseStatus.Published, T0.AddDays(2));
            AddRelease(deployedBeforeProject, "3.0.0", ReleaseStatus.Superseded, T0);
            AddRelease(deployedBeforeProject, "3.1.0", ReleaseStatus.Superseded, T0.AddDays(1));
            AddRelease(deployedBeforeProject, "3.2.0", ReleaseStatus.Published, T0.AddDays(3));
            AddRelease(candidateProject, "4.0.0", ReleaseStatus.Published, T0);
            AddRelease(candidateProject, "4.1.0", ReleaseStatus.Published, T0.AddDays(1));
            AddRelease(nothingProject, "5.0.0", ReleaseStatus.Failed, T0);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            live = liveProject.Id;
            deployedBefore = deployedBeforeProject.Id;
            candidateOnly = candidateProject.Id;
            nothing = nothingProject.Id;
        }

        await using var db = new AppDbContext(options);
        var repository = new ProjectRepository(db, Substitute.For<IProjectAnalysisGradeReader>());
        var versions = await repository.GetProjectVersionsAsync(
            [live, deployedBefore, candidateOnly, nothing], TestContext.Current.CancellationToken);

        Assert.Equal(new ProjectVersionInfo("2.1.0", T0.AddDays(1), false), versions[live]);
        Assert.Equal(new ProjectVersionInfo("3.1.0", T0.AddDays(1), false), versions[deployedBefore]);
        Assert.Equal(new ProjectVersionInfo("4.1.0", T0.AddDays(1), true), versions[candidateOnly]);
        Assert.False(versions.ContainsKey(nothing));
    }
}
