// SPDX-License-Identifier: EUPL-1.2
using AngleSharp.Dom;
using Bunit;
using LyraEuropa.Blazor.Components;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary> D19-8: the search field of the projects page filters the loaded list on the client, as the user types: names and
/// descriptions, ignoring case and accents. It never asks the server again per keystroke (the server round trip, a
/// case-sensitive Contains and the loading veil made "i" then "k" show random results), it keeps the same field (so the
/// focus and the caret stay) and the clear control stays at the same place whether or not a filter is set. </summary>
public sealed class ProjectsSearchTests : BunitContext
{
    private const string SearchInput = "input.project-list-search";
    private const string ProjectLinks = "[data-testid='project-item'] .project-card-name";
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectsSearchTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
    }

    private IRenderedComponent<ProjectsPage> RenderWithProjects()
    {
        ProjectDto[] projects =
        [
            new() { Id = 1, Name = "Ikeiros", Description = "Gestion des comptes", Status = ProjectStatus.Active },
            new() { Id = 2, Name = "Aetheus", Description = "Plateforme de déploiement", Status = ProjectStatus.Active },
            new() { Id = 3, Name = "Valnerya", Description = "Jeu de stratégie", Status = ProjectStatus.Active },
        ];
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [.. projects], TotalCount = projects.Length });
        var cut = Render<ProjectsPage>();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(ProjectLinks).Count));
        return cut;
    }

    private static string[] Names(IRenderedComponent<ProjectsPage> cut) =>
        [.. cut.FindAll(ProjectLinks).Select(link => link.TextContent.Trim())];

    private int ProjectListRequests => _handler.RequestsSnapshot().Count(request => request.Method == "GET" && request.Url.Contains("api/projects", StringComparison.Ordinal));

    [Theory]
    [InlineData("ik")]
    [InlineData("IK")]
    [InlineData("iK")]
    [InlineData("  ik ")]
    public void TypingIk_InAnyCase_FindsIkeiros(string typed)
    {
        var cut = RenderWithProjects();

        cut.Find(SearchInput).Input(typed);

        Assert.Equal(["Ikeiros"], Names(cut));
    }

    [Fact]
    public void TypingOneCharacterAtATime_NarrowsTheListAtEachKey()
    {
        var cut = RenderWithProjects();

        cut.Find(SearchInput).Input("i");
        Assert.Equal(3, Names(cut).Length); // every project has an "i" in its name or its description
        cut.Find(SearchInput).Input("ik");
        Assert.Equal(["Ikeiros"], Names(cut));
    }

    [Theory]
    [InlineData("deploiement")]
    [InlineData("DÉPLOIEMENT")]
    public void TheSearch_ReadsTheDescription_IgnoringAccentsAndCase(string typed)
    {
        var cut = RenderWithProjects();

        cut.Find(SearchInput).Input(typed);

        Assert.Equal(["Aetheus"], Names(cut));
    }

    [Fact]
    public void Typing_NeverReloadsTheData_NeverShowsTheVeil_AndKeepsTheSameField()
    {
        var cut = RenderWithProjects();
        var requestsBefore = ProjectListRequests;
        var field = cut.FindComponent<LyraTextBox>();

        foreach (var typed in new[] { "i", "ik", "ike", "ikei" })
        {
            cut.Find(SearchInput).Input(typed);
            Assert.Empty(cut.FindComponents<VeilHold>());
            Assert.Same(field.Instance, cut.FindComponent<LyraTextBox>().Instance);
        }

        Assert.Equal(requestsBefore, ProjectListRequests);
        Assert.Equal("ikei", cut.Find(SearchInput).GetAttribute("value"));
    }

    [Fact]
    public void TheClearControl_IsAlwaysThere_AtTheSamePlace_DisabledUntilAFilterIsSet()
    {
        var cut = RenderWithProjects();
        var wrap = cut.Find(".project-list-search-wrap");

        IElement Clear() => cut.Find(".project-list-search-wrap .project-list-clear");
        Assert.True(Clear().HasAttribute("disabled"));
        var siblingsEmpty = wrap.Children.Select(child => child.ClassName).ToArray();

        cut.Find(SearchInput).Input("ik");

        Assert.False(Clear().HasAttribute("disabled"));
        Assert.Equal(siblingsEmpty, wrap.Children.Select(child => child.ClassName).ToArray());
    }

    [Fact]
    public void TheClearControl_EmptiesTheField_AndShowsEveryProject()
    {
        var cut = RenderWithProjects();
        cut.Find(SearchInput).Input("ik");
        Assert.Single(Names(cut));

        cut.Find(".project-list-search-wrap .project-list-clear").Click();

        cut.WaitForAssertion(() => Assert.Equal(3, Names(cut).Length));
        Assert.Equal(string.Empty, cut.Find(SearchInput).GetAttribute("value") ?? string.Empty);
    }

    [Fact]
    public void ASearchWithNoMatch_SaysSo_AndOffersToClear()
    {
        var cut = RenderWithProjects();

        cut.Find(SearchInput).Input("zzzz");

        Assert.NotEmpty(cut.FindAll("[data-testid='projects-empty']"));
        Assert.Empty(Names(cut));
    }
}
