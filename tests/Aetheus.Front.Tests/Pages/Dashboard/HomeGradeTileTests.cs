// SPDX-License-Identifier: EUPL-1.2
using Bunit;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages;

/// <summary>R14-5 (2026-12-14): the dashboard's tile of the projects per grade, a donut of the OE chart; R14-6: the
/// count badges of the tiles swap their status name for an icon when the tile is narrow.</summary>
public sealed class HomeGradeTileTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public HomeGradeTileTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto { UpCount = 4, DownCount = 1 });
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto
        {
            OnlineServers = 3,
            OfflineServers = 2,
            TotalProjects = 5,
            Servers = [],
            RecentRuns = [],
            Projects = []
        });
    }

    private static AnalysisPortfolioProjectDto Project(int id, AnalysisGrade? grade) => new()
    {
        ProjectId = id,
        ProjectName = $"p{id}",
        Grade = grade is { } g ? new AnalysisGradeSummaryDto { OverallGrade = g } : null
    };

    private void SetPortfolio(params AnalysisPortfolioProjectDto[] projects) =>
        _handler.SetJsonResponse("api/analysis/portfolio/projects", projects.ToList());

    [Fact]
    public void Count_GroupsTheProjectsByGradePresent_BestFirst_AndLeavesTheUngradedOut()
    {
        var counts = DashboardGradeTile.Count(
        [
            Project(1, AnalysisGrade.D), Project(2, AnalysisGrade.A), Project(3, AnalysisGrade.A),
            Project(4, null), Project(5, AnalysisGrade.B), Project(6, AnalysisGrade.A)
        ]);

        Assert.Equal(
            [(AnalysisGrade.A, 3), (AnalysisGrade.B, 1), (AnalysisGrade.D, 1)],
            counts.Select(count => (count.Grade, count.Count)));
    }

    [Fact]
    public void GradeTile_DrawsADonutWithThreeAOneBAndOneD_EachInItsGradeColour()
    {
        SetPortfolio(Project(1, AnalysisGrade.A), Project(2, AnalysisGrade.A), Project(3, AnalysisGrade.A),
            Project(4, AnalysisGrade.B), Project(5, AnalysisGrade.D));

        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var tile = cut.Find("[data-testid=dashboard-grade-tile]");
            var chart = tile.QuerySelector("[data-testid=dashboard-grade-donut]")!;
            // One slice per grade present (not six), in the order A, B, D.
            var slices = chart.QuerySelectorAll("path.omni-chart-color-0, path.omni-chart-color-1, path.omni-chart-color-2");
            Assert.Equal(3, slices.Length);
            Assert.Equal(["A", "B", "D"], chart.QuerySelectorAll("path[data-omni-tip]").Select(slice => slice.GetAttribute("data-omni-tip")![0].ToString()));
            Assert.Contains("3", slices[0].GetAttribute("data-omni-tip"), StringComparison.Ordinal);
            // The slot of each slice names its grade, so the stylesheet paints it with that grade's colour.
            Assert.Contains("grade-donut-slot-0-a", chart.ClassName, StringComparison.Ordinal);
            Assert.Contains("grade-donut-slot-1-b", chart.ClassName, StringComparison.Ordinal);
            Assert.Contains("grade-donut-slot-2-d", chart.ClassName, StringComparison.Ordinal);
            Assert.DoesNotContain("grade-donut-slot-3", chart.ClassName, StringComparison.Ordinal);
            var legend = tile.TextContent;
            Assert.Contains("A (3)", legend, StringComparison.Ordinal);
            Assert.Contains("B (1)", legend, StringComparison.Ordinal);
            Assert.Contains("D (1)", legend, StringComparison.Ordinal);
            Assert.DoesNotContain("C (", legend, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void GradeTile_ShowsItsEmptyText_WhenNoProjectIsGraded()
    {
        SetPortfolio(Project(1, null));

        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var tile = cut.Find("[data-testid=dashboard-grade-tile]");
            Assert.Contains("DashboardGradesEmpty", tile.TextContent, StringComparison.Ordinal);
            Assert.Empty(tile.QuerySelectorAll("[data-testid=dashboard-grade-donut]"));
        });
    }

    [Fact]
    public void GradeTile_IsATileOfTheDashboardGrid_AndReadsTheGradesWithOneCall()
    {
        SetPortfolio(Project(1, AnalysisGrade.A), Project(2, AnalysisGrade.B));

        var cut = Render<Home>();

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".dashboard-tile-row > [data-testid=dashboard-grade-tile]")));
        Assert.Equal(1, _handler.RequestsSnapshot().Count(request => request.Url.Contains("api/analysis/portfolio/projects", StringComparison.Ordinal)));
    }

    [Fact]
    public void R14_6_TheCountBadgesOfTheTiles_HaveAnIconBadgeThatKeepsTheNumberAndTheWholeText()
    {
        SetPortfolio();

        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var narrow = cut.FindAll(".dashboard-tile .status-count-badge-narrow");
            // Servers (online, offline), projects (total) and monitored applications (up, down).
            Assert.Equal(5, narrow.Count);
            Assert.All(narrow, badge =>
            {
                Assert.NotNull(badge.QuerySelector(".omni-icon"));
                Assert.False(string.IsNullOrWhiteSpace(badge.GetAttribute("title")));
                Assert.Equal("img", badge.GetAttribute("role"));
                Assert.StartsWith(badge.TextContent.Trim(), badge.GetAttribute("aria-label"), StringComparison.Ordinal);
                Assert.EndsWith(badge.GetAttribute("title")!, badge.GetAttribute("aria-label"), StringComparison.Ordinal);
            });
            var online = narrow.Single(badge => badge.GetAttribute("aria-label")!.Contains("Online", StringComparison.Ordinal));
            Assert.Equal("3", online.TextContent.Trim());
            // The text badge stays, with its modifier, for a tile that is wide enough.
            Assert.Equal(5, cut.FindAll(".dashboard-tile .status-count-badge--wide").Count);
        });
    }
}
