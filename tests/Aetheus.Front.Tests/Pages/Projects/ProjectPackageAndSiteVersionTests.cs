// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages;

/// <summary>A29-7: a project with a published NuGet package and a deployed site shows both, each named, on the list (tiles and
/// dense rows), the dashboard and its page. A project with only one of them looks as before, and a release never deployed is
/// never shown as a site.</summary>
public sealed class ProjectPackageAndSiteVersionTests : BunitContext
{
    private static readonly DateTime DeployedAt = new(2026, 12, 20, 9, 30, 0, DateTimeKind.Utc);

    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectPackageAndSiteVersionTests() => _handler = BunitTestHelper.RegisterServices(this);

    private static ProjectNuGetPackageDto Package(string? version) => new()
    {
        PackageId = "LyraEuropa.Blazor",
        Version = version,
        CheckedAt = new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc),
        State = version is null ? NuGetVersionState.Unreachable : NuGetVersionState.Published
    };

    private static ProjectDto Both(string? packageVersion = "1.2.0") => new()
    {
        Id = 1,
        Name = "LE-Blazor",
        Status = ProjectStatus.Active,
        NuGetPackage = Package(packageVersion),
        DeployedVersion = "0.1.18",
        DeployedVersionAt = DeployedAt
    };

    private IRenderedComponent<ProjectsPage> RenderList(ProjectDto project)
    {
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [project], TotalCount = 1 });
        var cut = Render<ProjectsPage>();
        cut.WaitForState(() => cut.Markup.Contains(project.Name, StringComparison.Ordinal));
        return cut;
    }

    private static void AssertBoth(AngleSharp.Dom.IElement cell, string package, string site)
    {
        var parts = cell.QuerySelectorAll(".project-version-pair");
        Assert.Equal(2, parts.Length);
        Assert.Equal("ProjectVersionPackageLabel", parts[0].QuerySelector(".project-version-label")!.TextContent.Trim());
        Assert.Equal(package, parts[0].QuerySelector("[data-testid='project-nuget-version']")!.TextContent.Trim());
        Assert.Equal("ProjectVersionSiteLabel", parts[1].QuerySelector(".project-version-label")!.TextContent.Trim());
        Assert.Equal(site, parts[1].QuerySelector("[data-testid='project-deployed-version']")!.TextContent.Trim());
    }

    [Fact]
    public void TheTileAndTheDenseRow_ShowThePackageAndTheSite_EachNamed_WithTheSiteDate()
    {
        var cut = RenderList(Both());
        AssertTheCell(cut);
        cut.Find("button[title='DenseView']").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".project-version-stacked")));
        AssertTheCell(cut);

        void AssertTheCell(IRenderedComponent<ProjectsPage> page)
        {
            var cell = page.Find("[data-testid='project-version-cell']");
            AssertBoth(cell, "1.2.0", "0.1.18");
            Assert.Equal("ProjectNuGetReadHint", cell.QuerySelector("[data-testid='project-nuget-version']")!.GetAttribute("title"));
            Assert.NotNull(cell.QuerySelector("[data-testid='project-version-date']"));
        }
    }

    [Fact]
    public void AnUnknownPackageVersion_IsSaidBesideTheSite()
    {
        var cut = RenderList(Both(packageVersion: null));

        AssertBoth(cut.Find("[data-testid='project-version-cell']"), "DeployedVersionUnknown", "0.1.18");
    }

    [Fact]
    public void APackageNeverDeployedAsASite_ShowsThePackageAlone_AndNoCandidateAsASite()
    {
        var cut = RenderList(Both() with { DeployedVersion = null, DeployedVersionAt = null, CandidateVersion = "1.0.7" });

        var cell = cut.Find("[data-testid='project-version-cell']");
        Assert.Equal("Version 1.2.0", cell.QuerySelector("[data-testid='project-nuget-version']")!.TextContent.Trim());
        Assert.NotNull(cell.QuerySelector("[data-testid='project-nuget-tag']"));
        Assert.Empty(cell.QuerySelectorAll(".project-version-pair"));
        Assert.DoesNotContain("1.0.7", cell.TextContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.2.0", new[] { "1.2.0", "0.1.18" })]
    [InlineData(null, new[] { "0.1.18" })]
    public void TheDashboardRow_ShowsWhatIsKnownOfBoth_Named(string? packageVersion, string[] versions)
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto());
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto { TotalProjects = 1, Servers = [], RecentRuns = [] });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/projects", [Both(packageVersion)]);

        var cut = Render<Aetheus.Front.Components.Dashboards.Home>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='project-version-cell']")));

        var cell = cut.Find("[data-testid='project-version-cell']");
        Assert.Equal(versions, cell.QuerySelectorAll(".project-version-value").Select(value => value.TextContent.Trim()));
        Assert.Equal(versions.Length, cell.QuerySelectorAll(".project-version-label").Length);
        Assert.Empty(cell.QuerySelectorAll("[title]"));
        Assert.Null(cell.QuerySelector("[data-testid='project-version-date']"));
    }

    [Fact]
    public void TheProjectPage_ShowsThePackageAndTheSiteOnOneItem()
    {
        var cut = Render<ProjectOverviewSection>(p => p.Add(x => x.Project, new ProjectDetailDto
        {
            Id = 1,
            Name = "LE-Blazor",
            Status = ProjectStatus.Active,
            NuGetPackage = Package("1.2.0"),
            DeployedVersion = "0.1.18"
        }));
        cut.WaitForAssertion(() => Assert.Contains("overview-info-card", cut.Markup, StringComparison.Ordinal));

        AssertBoth(cut.Find("[data-testid='project-nuget-version']").Closest(".project-version")!, "1.2.0", "0.1.18");
    }
}
