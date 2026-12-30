// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects;
using Aetheus.Front.Layout;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary>The project's "..." menu offers "Supprimer" right under "Paramètres", in danger tone, only to a caller who
/// administers the project (the right the backend asks for the deletion); it opens the settings page's deletion dialog.</summary>
public sealed class ProjectDetailLayoutDeleteEntryTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectDetailLayoutDeleteEntryTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
    }

    private async Task<IRenderedComponent<ProjectDetailLayout>> RenderLayoutAsync()
    {
        _handler.SetJsonResponse("api/projects/42", new ProjectDetailDto { Id = 42, Name = "Atlas", Status = ProjectStatus.Active });
        _handler.SetJsonResponse("api/releases", new PaginatedResult<ReleaseDto>());
        var loader = Services.GetRequiredService<ProjectDetailLoader>();
        Services.GetRequiredService<NavigationManager>().NavigateTo("/projects/42/overview");
        var cut = Render<ProjectDetailLayout>(parameters => parameters
            .Add(layout => layout.Body, builder => builder.AddMarkupContent(0, "<div/>")));
        await cut.InvokeAsync(() => loader.EnsureLoadedAsync(42, Xunit.TestContext.Current.CancellationToken));
        cut.WaitForAssertion(() => Assert.Single(_handler.Requests, request => request.Url.Contains("api/notifications/me/subscriptions")));
        cut.WaitForElement(".lyra-overflow-menu__trigger").Click();
        return cut;
    }

    private static List<string> Labels(IRenderedComponent<ProjectDetailLayout> cut) =>
        [.. cut.FindAll(".lyra-menu__item .lyra-menu__label").Select(label => label.TextContent.Trim())];

    [Fact]
    public async Task WhoAdministersTheProject_SeesDeleteRightAfterSettings_InDangerTone()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Project, ResourceId = 42, Permission = Permission.Admin }], isAdmin: false);

        var cut = await RenderLayoutAsync();

        var labels = Labels(cut);
        Assert.Equal(labels.IndexOf("Settings") + 1, labels.IndexOf("Delete"));
        var entry = cut.Find("[data-testid=project-delete-menu-item]");
        Assert.Contains("danger", entry.ClassName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChoosingDelete_OpensTheProjectDeletionDialog()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Project, ResourceId = 42, Permission = Permission.Admin }], isAdmin: false);
        var cut = await RenderLayoutAsync();

        cut.Find("[data-testid=project-delete-menu-item]").Click();

        var dialog = (ImmediateDialogService)Services.GetRequiredService<LyraDialogService>();
        cut.WaitForAssertion(() => Assert.Equal(typeof(ProjectDeleteDialog), dialog.LastComponent));
        Assert.Equal(42, dialog.LastParameters![nameof(ProjectDeleteDialog.ProjectId)]);
    }

    [Fact]
    public async Task WhoOnlyWritesTheProject_DoesNotSeeDelete()
    {
        // The default test user is a contributor: Read and Write everywhere, Admin nowhere.
        var cut = await RenderLayoutAsync();

        Assert.Contains("Settings", Labels(cut));
        Assert.DoesNotContain("Delete", Labels(cut));
        Assert.Empty(cut.FindAll("[data-testid=project-delete-menu-item]"));
    }

    [Fact]
    public async Task ASiteAdministrator_SeesDelete()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: true);

        var cut = await RenderLayoutAsync();

        Assert.Contains("Delete", Labels(cut));
    }
}
