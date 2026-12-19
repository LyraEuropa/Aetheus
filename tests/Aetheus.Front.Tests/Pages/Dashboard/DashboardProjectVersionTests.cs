// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>The dashboard project table shows each project version as plain text (no state tag, no tooltip, no Updated column): the last one deployed in production, else the
/// latest candidate, else nothing at all (no placeholder text).</summary>
public sealed class DashboardProjectVersionTests : BunitContext
{
    private const string LongVersion = "1.5.0-rc.20261217.build.42-with-an-unusually-long-prerelease-label";

    private readonly BunitTestHelper.TestHandler _handler;

    public DashboardProjectVersionTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto());
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto { TotalProjects = 4, Servers = [], RecentRuns = [] });
        // The table reads the project list (all projects, with their versions and grades), not the overview.
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/projects",
        [
            new ProjectDto { Id = 1, Name = "Deployed", DeployedVersion = "1.4.2", DeployedVersionAt = DateTime.UtcNow },
            new ProjectDto { Id = 2, Name = "CandidateOnly", CandidateVersion = "1.5.0-rc", CandidateVersionAt = DateTime.UtcNow },
            new ProjectDto { Id = 3, Name = "NoVersion" },
            new ProjectDto { Id = 4, Name = "LongCandidate", CandidateVersion = LongVersion }
        ]);
    }

    private IRenderedComponent<Aetheus.Front.Components.Dashboards.Home> RenderHome()
    {
        var cut = Render<Aetheus.Front.Components.Dashboards.Home>();
        cut.WaitForAssertion(() => Assert.Contains("NoVersion", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private static AngleSharp.Dom.IElement RowOf(IRenderedComponent<Aetheus.Front.Components.Dashboards.Home> cut, string name) =>
        cut.FindAll("tr, [role='row']").Last(row => row.TextContent.Contains(name, StringComparison.Ordinal)
            && !row.TextContent.Contains("Description", StringComparison.Ordinal));

    [Fact]
    public void AProjectDeployedInProduction_ShowsItsDeployedVersion_AsPlainText()
    {
        var row = RowOf(RenderHome(), "Deployed");

        var value = row.QuerySelector("[data-testid='project-deployed-version']")!;
        Assert.Equal("1.4.2", value.TextContent.Trim());
        Assert.Null(value.GetAttribute("title"));
        Assert.Null(row.QuerySelector("[data-testid='project-production-tag']"));
        Assert.Null(row.QuerySelector("[data-testid='project-candidate-tag']"));
        Assert.Null(row.QuerySelector("[data-testid='project-version-date']"));
        Assert.DoesNotContain("ProjectVersionProduction", row.InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void AProjectNeverDeployed_ShowsItsCandidateVersion_AsPlainText_WithoutAnyTag()
    {
        var row = RowOf(RenderHome(), "CandidateOnly");

        var value = row.QuerySelector("[data-testid='project-candidate-version']")!;
        Assert.Equal("1.5.0-rc", value.TextContent.Trim());
        Assert.Null(value.GetAttribute("title"));
        Assert.Null(row.QuerySelector("[data-testid='project-candidate-tag']"));
        Assert.Null(row.QuerySelector("[data-testid='project-deployed-version']"));
        Assert.Null(row.QuerySelector("[data-testid='project-production-tag']"));
        Assert.DoesNotContain("ProjectVersionCandidate", row.InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void AProjectWithNoVersion_ShowsNothing_NoPlaceholderText()
    {
        var cut = RenderHome();
        var row = RowOf(cut, "NoVersion");

        Assert.Null(row.QuerySelector("[data-testid='project-version-cell']"));
        Assert.DoesNotContain("DeployedVersionUnknown", row.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongVersion_ShowsItsFullValue_WithoutTooltip()
    {
        var row = RowOf(RenderHome(), "LongCandidate");

        var value = row.QuerySelector("[data-testid='project-candidate-version']")!;
        Assert.Equal(LongVersion, value.TextContent.Trim());
        Assert.Null(value.GetAttribute("title"));
    }

    [Fact]
    public void TheProjectsGrid_HasNoUpdatedColumn_AndKeepsVersion()
    {
        var cut = RenderHome();
        var headers = cut.FindAll("[role='columnheader'], th").Select(h => h.TextContent.Trim()).ToList();

        Assert.Contains(headers, h => h.Contains("Version", StringComparison.Ordinal));
        Assert.DoesNotContain(headers, h => h.Contains("Updated", StringComparison.Ordinal));
    }
}
