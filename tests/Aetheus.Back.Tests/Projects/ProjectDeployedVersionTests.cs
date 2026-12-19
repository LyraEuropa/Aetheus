// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary>The version of the release a project has deployed in production, as the project list and overview show it:
/// the application version of the run that built the release ("1.8.3") wins over the release's own version; a project
/// with no deployed release shows its latest candidate (a published release no deployment has taken), flagged as such; a project
/// with neither has no version at all, never a made-up one.</summary>
public sealed class ProjectDeployedVersionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    private Project AddProject(string name)
    {
        var project = new Project { Name = name, Description = "d" };
        _db.Projects.Add(project);
        return project;
    }

    private Release AddRelease(Project project, string version, ReleaseStatus status, DateTime publishedAt,
        string? series = null, int? number = null)
    {
        var release = new Release
        {
            Project = project,
            Version = version,
            Status = status,
            PublishedAt = publishedAt
        };
        if (series is not null)
        {
            var pipeline = new Pipeline { Name = "candidate", YamlDefinition = "name: candidate", Project = project };
            release.CreatedByPipelineRun = new PipelineRun
            {
                Pipeline = pipeline,
                StartedAt = publishedAt,
                ReleaseSeries = series,
                ReleaseNumber = number
            };
        }
        _db.Releases.Add(release);
        return release;
    }

    private async Task<Dictionary<int, ProjectVersionInfo>> ReadAsync(params int[] projectIds)
    {
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new ProjectRepository(_db, Substitute.For<IProjectAnalysisGradeReader>());
        return await repository.GetProjectVersionsAsync(projectIds, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheApplicationVersionOfTheBuildingRun_WinsOverTheReleaseVersion()
    {
        var project = AddProject("Wordmorrow");
        AddRelease(project, "release-2026-12-01", ReleaseStatus.Deployed, T0, series: "1.8", number: 3);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var versions = await ReadAsync(project.Id);

        Assert.Equal("1.8.3", versions[project.Id].Version);
    }

    [Fact]
    public async Task AReleaseWithoutAnApplicationVersion_FallsBackToItsOwnVersion()
    {
        var project = AddProject("Wordmorrow");
        AddRelease(project, "2.0.3", ReleaseStatus.Deployed, T0);

        var versions = await ReadAsync(project.Id);

        Assert.Equal("2.0.3", versions[project.Id].Version);
    }

    [Fact]
    public async Task OnlyTheNewestDeployedRelease_IsRead_AndNeverASupersededOne()
    {
        var project = AddProject("Wordmorrow");
        AddRelease(project, "old", ReleaseStatus.Deployed, T0, series: "1.7", number: 9);
        AddRelease(project, "new", ReleaseStatus.Deployed, T0.AddDays(1), series: "1.8", number: 1);
        AddRelease(project, "newer-but-not-live", ReleaseStatus.Superseded, T0.AddDays(2), series: "1.8", number: 2);

        var versions = await ReadAsync(project.Id);

        Assert.Equal("1.8.1", versions[project.Id].Version);
    }

    [Fact]
    public async Task AProjectWithoutADeployedRelease_HasNoVersion_AndNeverSeesAnotherProjectsRelease()
    {
        var none = AddProject("Never deployed");
        var other = AddProject("Other");
        AddRelease(none, "1.0.0", ReleaseStatus.Detected, T0);
        AddRelease(other, "9.9.9", ReleaseStatus.Deployed, T0);

        var versions = await ReadAsync(none.Id, other.Id);

        Assert.False(versions.ContainsKey(none.Id));
        Assert.Equal("9.9.9", versions[other.Id].Version);
    }

    [Fact]
    public async Task ADeployedReleaseThatNamesNoVersion_HasNoVersion()
    {
        var project = AddProject("Blank");
        AddRelease(project, "  ", ReleaseStatus.Deployed, T0);

        var versions = await ReadAsync(project.Id);

        Assert.Empty(versions);
    }

    [Fact]
    public async Task ADeployedVersion_CarriesItsDate_AndIsNotACandidate()
    {
        var project = AddProject("Wordmorrow");
        AddRelease(project, "r", ReleaseStatus.Deployed, T0, series: "1.8", number: 3);

        var info = (await ReadAsync(project.Id))[project.Id];

        Assert.Equal(T0, info.At);
        Assert.False(info.IsCandidate);
    }

    [Fact]
    public async Task AProjectNeverDeployed_ShowsItsNewestCandidate_FlaggedAsCandidate_WithItsDate()
    {
        var project = AddProject("Candidate only");
        AddRelease(project, "older", ReleaseStatus.Published, T0, series: "1.9", number: 1);
        AddRelease(project, "newer", ReleaseStatus.Published, T0.AddDays(2), series: "1.9", number: 2);
        AddRelease(project, "failed-build", ReleaseStatus.Failed, T0.AddDays(3), series: "1.9", number: 3);

        var info = (await ReadAsync(project.Id))[project.Id];

        Assert.Equal("1.9.2", info.Version);
        Assert.Equal(T0.AddDays(2), info.At);
        Assert.True(info.IsCandidate);
    }

    [Fact]
    public async Task ADeployedRelease_AlwaysWinsOverANewerCandidate()
    {
        var project = AddProject("Both");
        AddRelease(project, "live", ReleaseStatus.Deployed, T0, series: "1.8", number: 4);
        AddRelease(project, "next", ReleaseStatus.Published, T0.AddDays(5), series: "1.8", number: 5);

        var info = (await ReadAsync(project.Id))[project.Id];

        Assert.Equal("1.8.4", info.Version);
        Assert.False(info.IsCandidate);
    }

    [Fact]
    public async Task AProjectDeployedBefore_WithNoLiveRelease_ShowsItsLastDeployedVersion_NotACandidate()
    {
        // D16-34: every deployed release of the project was later replaced (Superseded) and a newer one is only
        // Published. The project was deployed, so the list must not call it "never deployed".
        var project = AddProject("Deployed before");
        AddRelease(project, "first", ReleaseStatus.Superseded, T0, series: "1.8", number: 1);
        AddRelease(project, "second", ReleaseStatus.Superseded, T0.AddDays(1), series: "1.8", number: 2);
        AddRelease(project, "candidate", ReleaseStatus.Published, T0.AddDays(3), series: "1.8", number: 3);

        var info = (await ReadAsync(project.Id))[project.Id];

        Assert.Equal("1.8.2", info.Version);
        Assert.Equal(T0.AddDays(1), info.At);
        Assert.False(info.IsCandidate);
    }

    [Fact]
    public async Task AProjectWithAnArchivedOrRolledBackReleaseOnly_BesideACandidate_IsStillACandidate()
    {
        // Archived and RolledBack do not establish that production ever ran the release: they stay out of the choice.
        var project = AddProject("Unproven");
        AddRelease(project, "archived", ReleaseStatus.Archived, T0, series: "1.7", number: 1);
        AddRelease(project, "rolled", ReleaseStatus.RolledBack, T0.AddDays(1), series: "1.7", number: 2);
        AddRelease(project, "candidate", ReleaseStatus.Published, T0.AddDays(2), series: "1.7", number: 3);

        var info = (await ReadAsync(project.Id))[project.Id];

        Assert.Equal("1.7.3", info.Version);
        Assert.True(info.IsCandidate);
    }

    [Fact]
    public async Task AProjectWithoutAnyDeployedOrCandidateRelease_IsAbsent_WhateverItsOtherReleases()
    {
        var project = AddProject("Nothing");
        AddRelease(project, "building", ReleaseStatus.Building, T0);
        AddRelease(project, "failed", ReleaseStatus.Failed, T0);
        AddRelease(project, "rolled", ReleaseStatus.RolledBack, T0);

        Assert.Empty(await ReadAsync(project.Id));
    }

    [Fact]
    public async Task ManyProjects_AreReadTogether_EachWithItsOwnVersion()
    {
        var deployed = AddProject("Deployed");
        var candidate = AddProject("Candidate");
        var none = AddProject("None");
        AddRelease(deployed, "d", ReleaseStatus.Deployed, T0, series: "2.0", number: 1);
        AddRelease(candidate, "c", ReleaseStatus.Published, T0, series: "3.0", number: 7);

        var versions = await ReadAsync(deployed.Id, candidate.Id, none.Id);

        Assert.Equal(2, versions.Count);
        Assert.False(versions[deployed.Id].IsCandidate);
        Assert.True(versions[candidate.Id].IsCandidate);
        Assert.Equal("3.0.7", versions[candidate.Id].Version);
        Assert.False(versions.ContainsKey(none.Id));
    }

    [Fact]
    public async Task NoProjectId_ReadsNothing() => Assert.Empty(await ReadAsync());
}
