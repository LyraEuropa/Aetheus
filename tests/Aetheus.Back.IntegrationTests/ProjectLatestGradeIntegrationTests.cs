// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>D18-25: the candidate grade of the dashboard project table is read in the same command as the newest commits of the
/// project list insights (a correlated <c>NOT EXISTS</c> subquery over the releases). EF InMemory evaluates it in memory, so this
/// class runs it on the production Postgres engine through <see cref="ProjectRepository.GetProjectListInsightsAsync"/>: translation,
/// ranking (newest published release), refusal read as F, and the rule that a release overtaken by a later deployed one is not a
/// candidate.</summary>
public sealed class ProjectLatestGradeIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task TheCandidateGrade_IsTranslatedByPostgres_AndTakesTheNewestPublishedSealedRelease()
    {
        await fixture.ResetAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        int newest;
        int refused;
        int overtaken;
        int unsealed;
        int none;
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
            var newestProject = NewProject("Newest");
            var refusedProject = NewProject("Refused");
            var overtakenProject = NewProject("Overtaken");
            var unsealedProject = NewProject("Unsealed");
            var noneProject = NewProject("None");
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);

            void AddRelease(Project project, string version, ReleaseStatus status, DateTime publishedAt,
                AnalysisGrade? grade = null, bool? deployable = null) =>
                seed.Releases.Add(new Release
                {
                    ProjectId = project.Id,
                    Version = version,
                    Status = status,
                    PublishedAt = publishedAt,
                    AssuranceGrade = grade,
                    Deployable = deployable
                });
            AddRelease(newestProject, "1.0.0", ReleaseStatus.Published, T0, AnalysisGrade.A, true);
            AddRelease(newestProject, "1.1.0", ReleaseStatus.Published, T0.AddDays(1), AnalysisGrade.C, true);
            AddRelease(refusedProject, "2.0.0", ReleaseStatus.Published, T0, AnalysisGrade.A, deployable: false);
            AddRelease(overtakenProject, "3.0.0", ReleaseStatus.Published, T0, AnalysisGrade.B, true);
            AddRelease(overtakenProject, "3.1.0", ReleaseStatus.Deployed, T0.AddDays(1), AnalysisGrade.B, true);
            AddRelease(unsealedProject, "4.0.0", ReleaseStatus.Published, T0);
            AddRelease(noneProject, "5.0.0", ReleaseStatus.Failed, T0, AnalysisGrade.A, true);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            newest = newestProject.Id;
            refused = refusedProject.Id;
            overtaken = overtakenProject.Id;
            unsealed = unsealedProject.Id;
            none = noneProject.Id;
        }

        await using var db = new AppDbContext(options);
        var repository = new ProjectRepository(db, new ProjectAnalysisGradeRepository(db));
        var insights = await repository.GetProjectListInsightsAsync(
            [newest, refused, overtaken, unsealed, none], DateTime.UtcNow.AddMinutes(-30), TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGrade.C, insights[newest].LatestGrade);
        Assert.Equal(ProjectGradeSource.Candidate, insights[newest].LatestGradeSource);
        Assert.Equal(AnalysisGrade.F, insights[refused].LatestGrade);
        Assert.Equal(ProjectGradeSource.Candidate, insights[refused].LatestGradeSource);
        // A release overtaken by a later deployed one is not a candidate: the project shows no candidate grade.
        Assert.NotEqual(ProjectGradeSource.Candidate, insights[overtaken].LatestGradeSource);
        Assert.Null(insights[unsealed].LatestGrade);
        Assert.Null(insights[none].LatestGrade);
    }
}
