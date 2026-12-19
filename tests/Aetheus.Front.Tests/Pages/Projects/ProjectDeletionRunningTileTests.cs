// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OmniEurope.Blazor.Components;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary> Recette R-74 (user decision 2026-11-27, it overrides "veil, not loader" here): a project being deleted in
/// the background keeps its tile (and its dense row) with « Suppression en cours » and an indeterminate bar, and
/// nothing on it opens the project. The live update follows the deletion: gone is said deleted, a failure comes back
/// with its reason in a toast, and a project left waiting for its cleanup is said so. </summary>
public sealed class ProjectDeletionRunningTileTests : BunitContext
{
    private const string Running = "[data-testid='project-deletion-running']";
    private static readonly DateTime Since = new(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc);
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectDeletionRunningTileTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<OmniDialogService>(sp => new SpyDialogService(
            sp.GetRequiredService<NavigationManager>(), sp.GetRequiredService<IJSRuntime>()));
    }

    private static PaginatedResult<ProjectDto> Listed(params ProjectDto[] projects) => new() { Items = [.. projects], TotalCount = projects.Length };

    private static ProjectDto Deleting() => new() { Id = 9, Name = "Subject", Status = ProjectStatus.Active, DeletionStartedAt = Since };

    private static ProjectDto Other() => new() { Id = 4, Name = "Other", Status = ProjectStatus.Active };

    private string Location => Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().Uri;

    private IRenderedComponent<ProjectsPage> RenderWithADeletionRunning()
    {
        _handler.SetJsonResponse("api/projects", Listed(Deleting(), Other()));
        var cut = Render<ProjectsPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Running)));
        return cut;
    }

    [Fact]
    public void TheTile_OfAProjectBeingDeleted_ShowsTheTextAndAnIndeterminateBar_AndOpensNothing()
    {
        var cut = RenderWithADeletionRunning();

        var tile = cut.Find(".project-card-item-deleting");
        Assert.Contains("Subject", tile.TextContent);
        Assert.Contains("ProjectDeletionRunning", tile.QuerySelector(Running)!.TextContent);
        Assert.True(Assert.Single(cut.FindComponents<OmniProgressBar>()).Instance.Indeterminate);
        Assert.Equal("true", tile.GetAttribute("aria-busy"));
        // Nothing to follow: no link role, no keyboard stop, no link inside, no click handler.
        Assert.False(tile.HasAttribute("role"));
        Assert.False(tile.HasAttribute("tabindex"));
        Assert.Empty(tile.QuerySelectorAll("a, button"));
        Assert.Throws<MissingEventHandlerException>(() => tile.Click());
        Assert.DoesNotContain("/projects/9", Location, StringComparison.Ordinal);
        // The other project keeps its normal, openable tile.
        Assert.Single(cut.FindAll(".project-card-item[role='link']"));
    }

    [Fact]
    public void TheDenseRow_OfAProjectBeingDeleted_ShowsTheBar_AndOpensNothing()
    {
        var cut = RenderWithADeletionRunning();
        cut.Find("button[title='DenseView']").Click();

        var row = cut.Find(".project-dense-row-deleting");
        Assert.Contains("Subject", row.TextContent);
        Assert.Contains("ProjectDeletionRunning", row.QuerySelector(Running)!.TextContent);
        Assert.True(Assert.Single(cut.FindComponents<OmniProgressBar>()).Instance.Indeterminate);
        Assert.False(row.HasAttribute("role"));
        Assert.Empty(row.QuerySelectorAll("a, button"));
        Assert.Throws<MissingEventHandlerException>(() => row.Click());
        Assert.DoesNotContain("/projects/9", Location, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedDeletion_PutsTheTileBack_AndSaysWhyInAToast()
    {
        var cut = RenderWithADeletionRunning();
        _handler.SetJsonResponse("api/projects", Listed(
            Deleting() with { DeletionStartedAt = null, DeletionFailure = "The deletion failed unexpectedly." }, Other()));

        await cut.InvokeAsync(() => cut.Instance.OnEntityChangedAsync(ResourceType.Project));

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(Running)));
        Assert.Equal(2, cut.FindAll(".project-card-item[role='link']").Count);
        var toast = Assert.Single(Services.Toasts(), toast => toast.Severity == OmniSeverity.Danger);
        Assert.Equal("ProjectDeletionFailedTitle", toast.Summary);
        Assert.Equal("The deletion failed unexpectedly.", toast.Detail);
    }

    [Fact]
    public async Task AFinishedDeletion_RemovesTheTile_AndSaysItIsDeleted()
    {
        var cut = RenderWithADeletionRunning();
        _handler.SetJsonResponse("api/projects", Listed(Other()));

        await cut.InvokeAsync(() => cut.Instance.OnEntityChangedAsync(ResourceType.Project));

        cut.WaitForAssertion(() => Assert.DoesNotContain("Subject", cut.Markup, StringComparison.Ordinal));
        Assert.Contains(Services.Toasts(), toast => toast.Severity == OmniSeverity.Success && toast.Summary == "ProjectDeletionEndedTitle");
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == OmniSeverity.Danger);
    }

    [Fact]
    public async Task ADeletionThatLeftResourcesOnAServer_IsSaid_AndTheProjectWaitsForItsCleanup()
    {
        var cut = RenderWithADeletionRunning();
        _handler.SetJsonResponse("api/projects", Listed(Deleting() with { DeletionStartedAt = null, DeletionRequestedAt = Since }, Other()));

        await cut.InvokeAsync(() => cut.Instance.OnEntityChangedAsync(ResourceType.Project));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='project-deletion-pending']")));
        Assert.Contains(Services.Toasts(), toast => toast.Severity == OmniSeverity.Warning && toast.Summary == "ProjectDeletionPending");
    }

    [Fact]
    public async Task AnotherChange_WhileTheDeletionRuns_SaysNothing()
    {
        var cut = RenderWithADeletionRunning();

        await cut.InvokeAsync(() => cut.Instance.OnEntityChangedAsync(ResourceType.Project));

        Assert.NotEmpty(cut.FindAll(Running));
        Assert.Empty(Services.Toasts());
    }
}
