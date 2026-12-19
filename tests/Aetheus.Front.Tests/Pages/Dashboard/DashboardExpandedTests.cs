// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages;

/// <summary>The four home tiles each open the same table on a page of its own.</summary>
public class DashboardExpandedTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public DashboardExpandedTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto
        {
            Applications = [new MonitoredAppStatusDto { Id = 7, ProjectId = 3, Name = "app-seven" }]
        });
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto
        {
            Servers = [new ServerDto { Id = 5, Hostname = "srv-five" }],
            RecentRuns = [new PipelineRunDto { Id = 1, PipelineId = 1, PipelineName = "pipe-one", Status = PipelineStatus.Success, StartedAt = DateTime.UtcNow }],
            Projects = []
        });
        _handler.SetJsonResponse(HttpMethod.Get, "api/monitoring/recent-runs", new List<PipelineRunDto> { Run(1, "pipe-one") });
        _handler.SetJsonResponse(HttpMethod.Get, "api/projects", new PaginatedResult<ProjectDto>
        {
            Items = [new ProjectDto { Id = 3, Name = "proj-three" }],
            TotalCount = 1,
            Page = 1,
            PageSize = 200
        });
    }

    [Theory]
    [InlineData("RecentRuns", "/dashboard/runs")]
    [InlineData("Servers", "/dashboard/servers")]
    [InlineData("Projects", "/dashboard/projects")]
    [InlineData("MonitoredApps", "/dashboard/applications")]
    public void HomeTile_HasAnEnlargeLink_ToItsOwnPage(string tileTitle, string href)
    {
        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var tile = cut.FindAll(".dashboard-tile").Single(t => t.TextContent.Contains(tileTitle, StringComparison.Ordinal));
            var link = tile.QuerySelector("[data-testid='dashboard-enlarge-link']");
            Assert.NotNull(link);
            Assert.Equal("a", link!.TagName.ToLowerInvariant());
            Assert.Equal(href, link.GetAttribute("href"));
        });
    }

    [Theory]
    [InlineData("servers", "srv-five")]
    [InlineData("runs", "pipe-one")]
    [InlineData("projects", "proj-three")]
    [InlineData("applications", "app-seven")]
    public void Page_RendersItsTable(string table, string expectedRow)
    {
        var cut = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, table));

        cut.WaitForAssertion(() => Assert.Contains(expectedRow, cut.Markup, StringComparison.Ordinal));
    }

    /// <summary>R-46: the enlarged runs page asks for the user's 120 run groups, and for them alone: it no longer
    /// reads the servers, counts and projects of the whole dashboard overview.</summary>
    [Fact]
    public void RunsPage_AsksFor120RunGroupsAlone_NotTheDashboardOverview()
    {
        var cut = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "runs"));

        cut.WaitForAssertion(() => Assert.Contains(
            _handler.RequestsSnapshot(),
            request => request.Url.EndsWith("api/monitoring/recent-runs?groups=120", StringComparison.Ordinal)));
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("api/monitoring/dashboard", StringComparison.Ordinal));
    }

    /// <summary>R-46: opened again, the page shows the runs it read last time at once, under the grid's busy bar,
    /// while the fresh read runs behind them; the fresh rows then replace them.</summary>
    [Fact]
    public async Task RunsPage_Reopened_PaintsTheLastRunsAtOnce_ThenTheFreshOnes()
    {
        var first = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "runs"));
        first.WaitForAssertion(() => Assert.Contains("pipe-one", first.Markup, StringComparison.Ordinal));
        await first.Instance.DisposeAsync();

        var fresh = new TaskCompletionSource<List<PipelineRunDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/monitoring/recent-runs", _ => fresh.Task);
        var reopened = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "runs"));

        await _handler.WhenGetAsync("api/monitoring/recent-runs", count: 2);
        Assert.Contains("pipe-one", reopened.Markup, StringComparison.Ordinal);
        Assert.True(reopened.FindComponent<PipelineRunsGrid>().Instance.IsLoading);

        fresh.SetResult([Run(2, "pipe-two")]);
        reopened.WaitForAssertion(() =>
        {
            Assert.Contains("pipe-two", reopened.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("pipe-one", reopened.Markup, StringComparison.Ordinal);
            Assert.False(reopened.FindComponent<PipelineRunsGrid>().Instance.IsLoading);
        });
    }

    /// <summary>R-46: the first opening, from the home tile, paints the tile's runs at once rather than an empty
    /// grid while the 120 groups are read.</summary>
    [Fact]
    public async Task RunsPage_FirstOpening_PaintsTheHomeTileRunsWhileReading()
    {
        var cache = Services.GetRequiredService<ListCacheService>();
        Assert.True(cache.TryStore(cache.Begin(), "dashboard:overview", new DashboardOverviewDto
        {
            RecentRuns = [Run(3, "pipe-from-home")]
        }));
        var fresh = new TaskCompletionSource<List<PipelineRunDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/monitoring/recent-runs", _ => fresh.Task);

        var cut = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "runs"));

        await _handler.WhenGetAsync("api/monitoring/recent-runs");
        Assert.Contains("pipe-from-home", cut.Markup, StringComparison.Ordinal);
        fresh.SetResult([Run(4, "pipe-four")]);
        cut.WaitForAssertion(() => Assert.Contains("pipe-four", cut.Markup, StringComparison.Ordinal));
    }

    private static PipelineRunDto Run(int id, string pipeline) => new()
    {
        Id = id,
        PipelineId = id,
        PipelineName = pipeline,
        Status = PipelineStatus.Success,
        StartedAt = DateTime.UtcNow
    };

    [Fact]
    public void Home_KeepsItsLightDashboardCall()
    {
        var cut = Render<Home>();

        cut.WaitForAssertion(() => Assert.Contains(
            _handler.RequestsSnapshot(),
            request => request.Url.EndsWith("api/monitoring/dashboard", StringComparison.Ordinal)));
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("recentRunGroups", StringComparison.Ordinal));
    }

    [Fact]
    public void Page_RendersTheServersTableInTheLargeMode()
    {
        var cut = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "servers"));

        cut.WaitForAssertion(() => Assert.True(cut.FindComponent<DashboardServersGrid>().Instance.Large));
    }

    [Fact]
    public void Page_WithAnUnknownTable_ShowsTheNotFoundState()
    {
        var cut = Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "nothing"));

        Assert.NotNull(cut.Find("[data-testid='dashboard-expanded-unknown']"));
        Assert.Empty(cut.FindComponents<DashboardServersGrid>());
    }
}
