// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Bunit;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages;

/// <summary>The version of the application a project has deployed in production is told on the project list (tiles and
/// dense rows) and on the project overview. A project whose version is unknown says so, never a made-up number.</summary>
public sealed class ProjectDeployedVersionDisplayTests : BunitContext
{
    private const string CommitRelease = "c-24682b25bf684313a7a0478f1f53c1b13139a56";

    private static readonly DateTime DeployedAt = new(2026, 12, 10, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime CandidateAt = new(2026, 12, 12, 7, 0, 0, DateTimeKind.Utc);

    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectDeployedVersionDisplayTests() => _handler = BunitTestHelper.RegisterServices(this);

    private IRenderedComponent<ProjectsPage> RenderList()
    {
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto>
        {
            Items =
            [
                new ProjectDto { Id = 1, Name = "Deployed", Status = ProjectStatus.Active, DeployedVersion = "1.8.0", DeployedVersionAt = DeployedAt },
                new ProjectDto { Id = 2, Name = "NeverDeployed", Status = ProjectStatus.Active },
                new ProjectDto { Id = 3, Name = "CommitNamed", Status = ProjectStatus.Active, DeployedVersion = CommitRelease },
                new ProjectDto { Id = 4, Name = "CandidateOnly", Status = ProjectStatus.Active, CandidateVersion = "1.9.0", CandidateVersionAt = CandidateAt }
            ],
            TotalCount = 4
        });
        var cut = Render<ProjectsPage>();
        cut.WaitForState(() => cut.Markup.Contains("NeverDeployed", StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void TheProjectTile_TellsTheDeployedVersion_AndSaysUnknownWhenThereIsNone()
    {
        var cut = RenderList();

        var versions = cut.FindAll("[data-testid='project-deployed-version']");
        Assert.Equal(3, versions.Count);
        var plain = Assert.Single(versions, v => v.TextContent.Trim() == "Version 1.8.0");
        Assert.Single(versions, v => v.TextContent.Trim() == "DeployedVersionUnknown");
        // A short version carries no tooltip; a commit-named release is shortened and the full name is the tooltip.
        Assert.Null(plain.GetAttribute("title"));
        var shortened = Assert.Single(versions, v => v.TextContent.Trim() == "Version c-24682b25");
        Assert.Equal(CommitRelease, shortened.GetAttribute("title"));
        // The version sits on the production line, which stays one of the two ruled lines of the tile.
        Assert.All(cut.FindAll(".project-production > .project-production-row:first-child"),
            row => Assert.NotNull(row.QuerySelector("[data-testid='project-version-cell']")));
    }

    [Fact]
    public void TheDenseRow_TellsTheDeployedVersion_AndSaysUnknownWhenThereIsNone()
    {
        var cut = RenderList();
        cut.Find("button[title='DenseView']").Click();

        // The Version column sits under its own header, so it tells the bare number; the production cell no longer carries it.
        var headers = cut.FindAll(".project-dense-header > span").Select(h => h.TextContent.Trim()).ToList();
        Assert.Equal(["Project", "Production", "Version", "AnalysisGrade", "LastCommit", "LastRun", "OnlineUsersHeader"], headers);
        Assert.Empty(cut.FindAll(".project-dense-row .project-dense-project [data-testid='project-deployed-version']"));
        var versions = cut.FindAll(".project-dense-row .project-dense-version [data-testid='project-deployed-version']");
        Assert.Equal(3, versions.Count);
        Assert.Single(versions, v => v.TextContent.Trim() == "1.8.0");
        Assert.Single(versions, v => v.TextContent.Trim() == "DeployedVersionUnknown");
        var shortened = Assert.Single(versions, v => v.TextContent.Trim() == "c-24682b25");
        Assert.Equal(CommitRelease, shortened.GetAttribute("title"));
    }

    [Fact]
    public void TheDeployedVersion_IsFollowedByItsDate_AndCarriesNoCandidateTag()
    {
        var cut = RenderList();
        cut.Find("button[title='DenseView']").Click();

        var cell = cut.FindAll(".project-dense-row").Single(row => row.TextContent.Contains("Deployed", StringComparison.Ordinal)
            && !row.TextContent.Contains("NeverDeployed", StringComparison.Ordinal)).QuerySelector(".project-dense-version")!;
        var date = cell.QuerySelector("[data-testid='project-version-date']")!;
        Assert.Equal(DeployedAt.ToString("d", CultureInfo.CurrentCulture), date.TextContent.Trim());
        Assert.Equal("ProjectVersionDeployedAtHint", date.GetAttribute("title"));
        Assert.Null(cell.QuerySelector("[data-testid='project-candidate-tag']"));
        Assert.Null(cell.QuerySelector("[data-testid='project-candidate-version']"));
    }

    [Fact]
    public void AProjectNeverDeployed_ShowsItsCandidateVersion_TaggedCandidate_WithItsDate_AndNeverAsDeployed()
    {
        var cut = RenderList();
        cut.Find("button[title='DenseView']").Click();

        var cell = cut.FindAll(".project-dense-row").Single(row => row.TextContent.Contains("CandidateOnly", StringComparison.Ordinal))
            .QuerySelector(".project-dense-version")!;
        Assert.Equal("1.9.0", cell.QuerySelector("[data-testid='project-candidate-version']")!.TextContent.Trim());
        var tag = cell.QuerySelector("[data-testid='project-candidate-tag']")!;
        Assert.Equal("ProjectVersionCandidateTag", tag.TextContent.Trim());
        Assert.Equal("ProjectVersionCandidateHint", tag.GetAttribute("title"));
        Assert.Equal(CandidateAt.ToString("d", CultureInfo.CurrentCulture),
            cell.QuerySelector("[data-testid='project-version-date']")!.TextContent.Trim());
        // A candidate is never told as the deployed version.
        Assert.Null(cell.QuerySelector("[data-testid='project-deployed-version']"));
    }

    [Fact]
    public void TheTile_TellsTheCandidateVersionWithItsTag_OnTheProductionLine()
    {
        var cut = RenderList();

        var tile = cut.FindAll("[data-testid='project-item']").Single(item => item.TextContent.Contains("CandidateOnly", StringComparison.Ordinal));
        var cell = tile.QuerySelector(".project-production-row [data-testid='project-version-cell']")!;
        Assert.Equal("Version 1.9.0", cell.QuerySelector("[data-testid='project-candidate-version']")!.TextContent.Trim());
        Assert.NotNull(cell.QuerySelector("[data-testid='project-candidate-tag']"));
        Assert.Equal(CandidateAt.ToString("d", CultureInfo.CurrentCulture),
            cell.QuerySelector("[data-testid='project-version-date']")!.TextContent.Trim());
    }

    private IRenderedComponent<ProjectOverviewSection> Overview(string? deployedVersion)
    {
        var cut = Render<ProjectOverviewSection>(p => p.Add(x => x.Project, new ProjectDetailDto
        {
            Id = 1,
            Name = "Wordmorrow",
            Status = ProjectStatus.Active,
            DeployedVersion = deployedVersion
        }));
        cut.WaitForAssertion(() => Assert.Contains("overview-info-card", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void TheOverview_TellsTheDeployedVersion()
    {
        var cut = Overview("1.8.0");

        Assert.Equal("Version 1.8.0", cut.Find("[data-testid='project-deployed-version']").TextContent.Trim());
    }

    [Fact]
    public void TheOverview_ShortensACommitNamedRelease_AndKeepsTheFullNameAsTooltip()
    {
        var cut = Overview(CommitRelease);

        var version = cut.Find("[data-testid='project-deployed-version']");
        Assert.Equal("Version c-24682b25", version.TextContent.Trim());
        Assert.Equal(CommitRelease, version.GetAttribute("title"));
    }

    [Fact]
    public void TheOverview_SaysUnknown_WhenNoVersionIsKnown()
    {
        var cut = Overview(null);

        Assert.Equal("DeployedVersionUnknown", cut.Find("[data-testid='project-deployed-version']").TextContent.Trim());
    }
}
