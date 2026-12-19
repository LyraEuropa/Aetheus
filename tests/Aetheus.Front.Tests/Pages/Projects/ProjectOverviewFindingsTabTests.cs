// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages;

/// <summary>Recette R-12: the project overview has a "Constats" tab between "Vue d ensemble" and "Suivi expand/contract"
/// that shows the project's findings (the grid of the Quality page) and counts the CURRENT (open) findings in its title.
/// The localizer of the tests answers the resource key, so the title is read as the key and its count.</summary>
public class ProjectOverviewFindingsTabTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectOverviewFindingsTabTests() => _handler = BunitTestHelper.RegisterServices(this);

    private IRenderedComponent<ProjectOverviewSection> OpenOverview(ProjectDetailDto project, AnalysisProjectSummaryDto? summary, string? tab = null)
    {
        _handler.SetJsonResponse("api/pipelines/runs/recent?projectId=1", new List<PipelineRunDto>());
        _handler.SetPaginatedJsonResponse<GitLightRepoDto>(HttpMethod.Get,
            "api/git/repos?page=1&pageSize=100&projectId=1&sortDescending=False", []);
        _handler.SetJsonResponse("api/releases", new PaginatedResult<ReleaseDto>());
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/environments?", Array.Empty<EnvironmentDto>());
        if (summary is not null) _handler.SetJsonResponse("api/analysis/projects/1/summary", summary);
        else _handler.SetResponse(HttpMethod.Get, "api/analysis/projects/1/summary", System.Net.HttpStatusCode.InternalServerError);
        _handler.SetJsonResponse("api/analysis/projects/1/findings?page=1&pageSize=25&status=Open",
            new PaginatedResult<AnalysisFindingDto>
            {
                Items = [new AnalysisFindingDto
                {
                    Id = 41, ProjectId = 1, RuleId = "CA2000", Title = "Dispose the stream", Message = "Evidence",
                    Category = AnalysisCategory.CodeQuality, Severity = AnalysisSeverity.High, Status = AnalysisFindingStatus.Open
                }],
                TotalCount = 1,
                Page = 1,
                PageSize = 25
            });
        var navigation = Services.GetRequiredService<NavigationManager>();
        if (tab is not null) navigation.NavigateTo(navigation.GetUriWithQueryParameter("tab", tab));
        return Render<ProjectOverviewSection>(parameters => parameters.Add(component => component.Project, project));
    }

    private static ProjectDetailDto Project(bool withExpandContract = false) =>
        new() { Id = 1, Name = "Web", MigrationGateEnabled = withExpandContract };

    private static string[] TabKeys(IRenderedComponent<ProjectOverviewSection> cut) =>
        [.. cut.FindAll("[role='tab']").Select(tab => tab.GetAttribute("data-key")!)];

    [Fact]
    public void TheFindingsTab_SitsBetweenOverviewAndExpandContract()
    {
        var cut = OpenOverview(Project(withExpandContract: true), new AnalysisProjectSummaryDto { ProjectId = 1, OpenCount = 3 });

        Assert.Equal(["overview", "findings", "expand-contract", "readme", "changelog"], TabKeys(cut));
    }

    [Fact]
    public void TheFindingsTab_SitsAfterOverview_WhenThereIsNoExpandContractTab()
    {
        var cut = OpenOverview(Project(), new AnalysisProjectSummaryDto { ProjectId = 1, OpenCount = 3 });

        Assert.Equal(["overview", "findings", "readme", "changelog"], TabKeys(cut));
    }

    /// <summary>The title counts the open findings only: the fixed, accepted and new ones are not added to it.</summary>
    [Fact]
    public void TheFindingsTabTitle_CountsTheCurrentFindingsOnly_NotTheTotal()
    {
        var cut = OpenOverview(Project(), new AnalysisProjectSummaryDto
        {
            ProjectId = 1,
            OpenCount = 3,
            FixedCount = 20,
            AcceptedCount = 4,
            NewCount = 2
        });

        cut.WaitForAssertion(() =>
            Assert.Equal("ProjectFindingsTab · 3", cut.Find("[role='tab'][data-key='findings']").TextContent.Trim()));
    }

    [Fact]
    public void TheFindingsTabTitle_ShowsNoCount_WhenNothingIsOpen()
    {
        var cut = OpenOverview(Project(), new AnalysisProjectSummaryDto { ProjectId = 1, OpenCount = 0, FixedCount = 20 });

        cut.WaitForAssertion(() =>
            Assert.Equal("ProjectFindingsTab", cut.Find("[role='tab'][data-key='findings']").TextContent.Trim()));
    }

    /// <summary>A summary that cannot be read leaves the tab without a count, never with a wrong one.</summary>
    [Fact]
    public void TheFindingsTabTitle_ShowsNoCount_WhenTheSummaryCannotBeRead()
    {
        var cut = OpenOverview(Project(), summary: null);

        cut.WaitForAssertion(() =>
            Assert.Equal("ProjectFindingsTab", cut.Find("[role='tab'][data-key='findings']").TextContent.Trim()));
    }

    [Fact]
    public void TheFindingsTab_ShowsTheProjectFindings_InTheSharedGrid()
    {
        var cut = OpenOverview(Project(), new AnalysisProjectSummaryDto { ProjectId = 1, OpenCount = 1 }, tab: "findings");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Dispose the stream", cut.Markup, StringComparison.Ordinal);
            Assert.NotNull(cut.FindComponent<ProjectFindingsGrid>());
        });
        Assert.Contains(_handler.Requests, request => request.Url.Contains("api/analysis/projects/1/findings", StringComparison.Ordinal)
            && request.Url.Contains("status=Open", StringComparison.Ordinal));
    }

    /// <summary>The findings are read when the tab is opened, not with the overview.</summary>
    [Fact]
    public void TheFindings_AreNotReadBeforeTheTabIsOpened()
    {
        var cut = OpenOverview(Project(), new AnalysisProjectSummaryDto { ProjectId = 1, OpenCount = 1 });
        cut.WaitForAssertion(() => Assert.Contains(_handler.Requests, request => request.Url.Contains("api/analysis/projects/1/summary", StringComparison.Ordinal)));

        Assert.DoesNotContain(_handler.Requests, request => request.Url.Contains("api/analysis/projects/1/findings", StringComparison.Ordinal));

        cut.Find("[role='tab'][data-key='findings']").Click();

        cut.WaitForAssertion(() => Assert.Contains("Dispose the stream", cut.Markup, StringComparison.Ordinal));
    }
}
