// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Dashboards;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>D18-25: the dashboard project table lists every project (25 projects, 25 rows, none cut at ten) and shows each
/// project's latest grade: the deployed grade, else the candidate grade, else the quality (build) grade; a project with no
/// grade shows an empty cell, never a placeholder letter.</summary>
public sealed class DashboardProjectGradeTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public DashboardProjectGradeTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto());
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
    }

    private void SetProjects(IReadOnlyList<ProjectDto> projects)
    {
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto
        {
            TotalProjects = projects.Count,
            Servers = [],
            RecentRuns = [],
            Projects = [.. projects.Take(10)]
        });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/projects", projects);
    }

    [Fact]
    public void TwentyFiveProjects_AreTwentyFiveRows_NoneCutAtTen()
    {
        SetProjects([.. Enumerable.Range(1, 25).Select(i => new ProjectDto { Id = i, Name = $"project-{i:00}" })]);

        var cut = Render<Home>(); // the grid is virtualized above 20 rows: its own host gives the row count
        cut.WaitForAssertion(() => Assert.Contains("project-01", cut.Markup, StringComparison.Ordinal));

        var grid = cut.FindComponent<DashboardProjectsGrid>();
        Assert.Equal(25, grid.Instance.Projects!.Count);
        Assert.Equal(25, grid.FindComponent<AetheusDataGrid<ProjectDto>>().Instance.Data!.Count());
    }

    [Theory]
    [InlineData("Deployed", ProjectGradeSource.Deployed, AnalysisGrade.B, "ProjectDeployedGrade")]
    [InlineData("Candidate", ProjectGradeSource.Candidate, AnalysisGrade.C, "ProjectCandidateGrade")]
    [InlineData("Quality", ProjectGradeSource.Quality, AnalysisGrade.F, "ProjectBuildGrade")]
    public void AProjectWithAGrade_ShowsItsLetter_AndNamesItsSourceInTheTooltip(
        string name, ProjectGradeSource source, AnalysisGrade grade, string tooltipKey)
    {
        SetProjects([new ProjectDto { Id = 1, Name = name, LatestGrade = grade, LatestGradeSource = source }]);

        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.Contains(name, cut.Markup, StringComparison.Ordinal));

        var cell = cut.Find("[data-testid='project-latest-grade']");
        Assert.Equal(source.ToString(), cell.GetAttribute("data-grade-source"));
        var badge = cell.QuerySelector(".grade-badge")!;
        Assert.Equal(grade.ToString(), badge.TextContent.Trim());
        Assert.Equal(tooltipKey, badge.GetAttribute("title"));
    }

    [Fact]
    public void AProjectWithNoGrade_ShowsAnEmptyCell_NotAPlaceholder()
    {
        SetProjects([new ProjectDto { Id = 1, Name = "Ungraded" }]);

        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.Contains("Ungraded", cut.Markup, StringComparison.Ordinal));

        Assert.Empty(cut.FindAll("[data-testid='project-latest-grade']"));
        Assert.Empty(cut.FindAll(".grade-badge--none"));
    }

    [Fact]
    public void TheProjectsGrid_HasAGradeColumn()
    {
        SetProjects([new ProjectDto { Id = 1, Name = "Any" }]);

        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.Contains("Any", cut.Markup, StringComparison.Ordinal));

        var headers = cut.FindAll("[role='columnheader'], th").Select(h => h.TextContent.Trim()).ToList();
        Assert.Contains(headers, h => h.Contains("AnalysisGrade", StringComparison.Ordinal));
    }
}
