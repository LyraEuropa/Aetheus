// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Bunit;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages;

/// <summary>VER-27: a library project shows the version nuget.org publishes for its package, never the number of a release
/// built on the platform; a project whose version is unknown says so and says what it lacks.</summary>
public sealed class ProjectNuGetVersionDisplayTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectNuGetVersionDisplayTests() => _handler = BunitTestHelper.RegisterServices(this);

    private static ProjectNuGetPackageDto Package(string? version, NuGetVersionState state) => new()
    {
        PackageId = "LyraEuropa.Documents",
        Version = version,
        CheckedAt = new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc),
        State = state
    };

    private IRenderedComponent<ProjectsPage> RenderList(params ProjectDto[] projects)
    {
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [.. projects], TotalCount = projects.Length });
        var cut = Render<ProjectsPage>();
        cut.WaitForState(() => cut.Markup.Contains(projects[0].Name, StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void ALibrary_ShowsTheNuGetVersion_WithWhereItComesFrom_NotTheBuiltRelease()
    {
        var cut = RenderList(new ProjectDto
        {
            Id = 52,
            Name = "LE-Documents",
            Status = ProjectStatus.Active,
            CandidateVersion = "1.0.1",
            NuGetPackage = Package("1.1.0", NuGetVersionState.Published)
        });

        var cell = cut.Find("[data-testid='project-version-cell']");
        Assert.Equal("Version 1.1.0", cell.QuerySelector("[data-testid='project-nuget-version']")!.TextContent.Trim());
        Assert.Equal("ProjectNuGetReadHint", cell.QuerySelector("[data-testid='project-nuget-version']")!.GetAttribute("title"));
        Assert.Equal("NuGet", cell.QuerySelector("[data-testid='project-nuget-tag']")!.TextContent.Trim());
        Assert.DoesNotContain("1.0.1", cell.TextContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NuGetVersionState.NotPublished, "ProjectNuGetNotPublishedHint")]
    [InlineData(NuGetVersionState.Unreachable, "ProjectNuGetUnreachableHint")]
    [InlineData(NuGetVersionState.NotChecked, "ProjectNuGetNotCheckedHint")]
    public void ALibraryWithoutAKnownVersion_SaysUnknownWithTheReason(NuGetVersionState state, string hint)
    {
        var cut = RenderList(new ProjectDto
        {
            Id = 30,
            Name = "LE",
            Status = ProjectStatus.Active,
            CandidateVersion = "1.0.1",
            NuGetPackage = Package(null, state)
        });

        var value = cut.Find("[data-testid='project-nuget-version']");
        Assert.Equal("DeployedVersionUnknown", value.TextContent.Trim());
        Assert.Equal(hint, value.GetAttribute("title"));
        Assert.Empty(cut.FindAll("[data-testid='project-nuget-tag']"));
    }

    [Fact]
    public void AVersionReadBeforeNuGetStoppedAnswering_IsShownWithThatSaid()
    {
        var cut = RenderList(new ProjectDto
        {
            Id = 52,
            Name = "LE-Documents",
            Status = ProjectStatus.Active,
            NuGetPackage = Package("1.1.0", NuGetVersionState.Unreachable)
        });

        var value = cut.Find("[data-testid='project-nuget-version']");
        Assert.Equal("Version 1.1.0", value.TextContent.Trim());
        Assert.Equal("ProjectNuGetStaleHint", value.GetAttribute("title"));
    }

    [Theory]
    [InlineData(0, "ProjectVersionNoPipelineHint")]
    [InlineData(7, "ProjectVersionNoReleaseHint")]
    public void AnApplicationWithoutARelease_SaysWhatItLacks(int pipelines, string hint)
    {
        var cut = RenderList(new ProjectDto { Id = 47, Name = "Valnerya", Status = ProjectStatus.Active, PipelineCount = pipelines });

        Assert.Equal(hint, cut.Find("[data-testid='project-deployed-version']").GetAttribute("title"));
    }

    private IRenderedComponent<ProjectOverviewSection> Overview(ProjectDetailDto project)
    {
        var cut = Render<ProjectOverviewSection>(p => p.Add(x => x.Project, project));
        cut.WaitForAssertion(() => Assert.Contains("overview-info-card", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void TheOverviewOfALibrary_TellsTheNuGetVersion()
    {
        var cut = Overview(new ProjectDetailDto
        {
            Id = 52,
            Name = "LE-Documents",
            Status = ProjectStatus.Active,
            NuGetPackage = Package("1.1.0", NuGetVersionState.Published)
        });

        Assert.Equal("Version 1.1.0", cut.Find("[data-testid='project-nuget-version']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='project-deployed-version']"));
        AssertSpacedWithIcon(cut.Find("[data-testid='project-nuget-tag']"), LyraIconName.Package);
    }

    /// <summary>VER-28: the tag sits in the wrapper that spaces the value and its tag, as on a tile, and its icon says what it is.</summary>
    private void AssertSpacedWithIcon(AngleSharp.Dom.IElement tag, LyraIconName icon)
    {
        Assert.Contains("project-version", tag.ParentElement!.ClassList);
        Assert.Equal(IconMarkup(icon), tag.QuerySelector("svg")!.InnerHtml);
        Assert.NotEqual(IconMarkup(LyraIconName.Prohibit), tag.QuerySelector("svg")!.InnerHtml);
    }

    private string IconMarkup(LyraIconName icon) =>
        Render<LyraIcon>(parameters => parameters.Add(x => x.Name, icon)).Find("svg").InnerHtml;

    [Fact]
    public void TheOverviewOfAnApplicationNeverDeployed_TellsItsPublishedRelease_TaggedCandidate()
    {
        var cut = Overview(new ProjectDetailDto { Id = 45, Name = "Orpheus", Status = ProjectStatus.Active, CandidateVersion = "1.7.0" });

        Assert.Equal("Version 1.7.0", cut.Find("[data-testid='project-candidate-version']").TextContent.Trim());
        AssertSpacedWithIcon(cut.Find("[data-testid='project-candidate-tag']"), LyraIconName.CloudArrowUp);
    }
}
