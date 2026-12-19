// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Projects;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary> Recette R-74: the end report of recette R-6 is gone, the dialog closes once the deletion is accepted.
/// Recette R-29: the button that relaunches a deletion
/// is red and says "Relancer la suppression", and while the dialog works out what will be deleted it says so,
/// in sight, with the confirm button disabled. </summary>
public sealed class ProjectDeleteDialogReportAndWaitTests : BunitContext
{
    private const string Preview = "api/projects/7/deletion-preview";
    private const string Discovery = "api/projects/7/deletion/discovery";
    private const string Cleanup = "api/projects/7/deletion/cleanup";
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectDeleteDialogReportAndWaitTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<OmniDialogService>(sp => new SpyDialogService(
            sp.GetRequiredService<NavigationManager>(), sp.GetRequiredService<IJSRuntime>()));
    }

    private static ProjectDeletionPreviewDto PreviewDto() => new()
    {
        ProjectId = 7,
        ProjectName = "Portfolio",
        Items = [new ProjectDeletionItemDto(ProjectDeletionItemKind.Pipelines, 4)],
        Servers =
        [
            new ProjectDeletionServerDto
            {
                ServerId = 3,
                ServerName = "vps-prod",
                State = ProjectDeletionServerState.Ready,
                Environments = [new ProjectDeletionEnvironmentDto { Name = "prod", ComposeProject = "portfolio-prod" }],
            }
        ],
    };

    private static readonly ProjectServerResourceDto Container =
        new(ProjectServerResourceKind.Container, "portfolio-prod-front-1", "portfolio-prod", "prod", ProjectServerResourceOutcome.Found, null);
    private static readonly ProjectServerResourceDto Certificate =
        new(ProjectServerResourceKind.Certificate, "app.portfolio.example", "app.portfolio.example", "prod", ProjectServerResourceOutcome.Found, null);

    private static ProjectServerResourceTaskDto Task(int id, ProjectServerTaskPhase phase, ProjectServerTaskState state,
        params ProjectServerResourceDto[] resources) => new()
        {
            TaskId = id,
            ServerId = 3,
            ServerName = "vps-prod",
            Phase = phase,
            State = state,
            Resources = [.. resources]
        };

    private IRenderedComponent<ProjectDeleteDialog> RenderDialog() =>
        Render<ProjectDeleteDialog>(parameters => parameters.Add(dialog => dialog.ProjectId, 7));

    /// <summary>Recette R-74 (it replaces the end report of recette R-6 and R-50): what was deleted and what was not is no
    /// longer drawn in the dialog, which closes as soon as the server accepts the deletion; the projects list follows it.</summary>
    [Fact]
    public void R74_NoEndReportIsDrawn_TheDialogClosesAsSoonAsTheDeletionIsAccepted()
    {
        _handler.SetJsonResponse(Preview, PreviewDto());
        _handler.SetJsonResponse(HttpMethod.Post, Discovery, new List<ProjectServerResourceTaskDto>
        {
            Task(41, ProjectServerTaskPhase.Discovery, ProjectServerTaskState.Succeeded, Container, Certificate)
        });
        _handler.SetJsonResponse(HttpMethod.Post, Cleanup, new List<ProjectServerResourceTaskDto>
        {
            Task(42, ProjectServerTaskPhase.Removal, ProjectServerTaskState.Failed,
                Container with { Outcome = ProjectServerResourceOutcome.Removed },
                Certificate with { Outcome = ProjectServerResourceOutcome.Failed, Reason = "an enabled site still uses it" })
        });
        _handler.SetResponse(HttpMethod.Delete, "api/projects/7", HttpStatusCode.Accepted);
        var cut = RenderDialog();
        cut.WaitForAssertion(() => Assert.Contains("portfolio-prod-front-1", cut.Markup));
        cut.Find("#project-delete-confirm").Input("Portfolio");
        cut.Find("#project-delete-submit").Click();

        var spy = (SpyDialogService)Services.GetRequiredService<OmniDialogService>();
        cut.WaitForAssertion(() => Assert.True(spy.Closed));
        Assert.Empty(cut.FindAll(".project-deletion-report-deleted, .project-deletion-report-kept, .project-deletion-outcome"));
        Assert.Contains("ProjectDeletionIntro", cut.Markup);
    }

    [Fact]
    public void R29_ThePanelOfAProjectWaitingForItsCleanup_HasADangerButtonLabelledRelaunchTheDeletion()
    {
        var cut = Render<ProjectDeletionPendingPanel>(parameters => parameters.Add(panel => panel.ProjectId, 7));

        var button = cut.Find("#project-deletion-relaunch");
        Assert.Contains("danger", button.ClassName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ProjectDeletionRelaunchDeletion", button.TextContent);
    }

    [Fact]
    public void WhileTheDialogLoads_AnIndeterminateBarAndTheTextSaySoAtTheTop_OutsideTheFoldedPart_AndTheConfirmButtonStaysDisabled()
    {
        var previewGate = new TaskCompletionSource<ProjectDeletionPreviewDto>();
        var discoveryGate = new TaskCompletionSource<List<ProjectServerResourceTaskDto>>();
        _handler.SetAsyncJsonResponse(HttpMethod.Get, Preview, _ => previewGate.Task);
        _handler.SetAsyncJsonResponse(HttpMethod.Post, Discovery, _ => discoveryGate.Task);
        var cut = RenderDialog();

        // User choice of 2026-11-21: what is loading is said by a text and an indeterminate bar at the top of the dialog.
        var loading = cut.Find(".project-deletion-loading");
        Assert.Contains("ProjectDeletionLoadingImpact", loading.TextContent);
        Assert.True(cut.FindComponent<OmniProgressBar>().Instance.Indeterminate);
        Assert.Empty(cut.FindAll(".project-deletion-more"));

        previewGate.SetResult(PreviewDto() with { DeletionRequestedAt = DateTime.UtcNow });
        // The preview is in, the servers are being read: the bar stays in sight with what it now reads, never inside
        // the folded "Afficher plus" (which waits for the end of the loading), and the confirm button does not wake up.
        cut.WaitForAssertion(() => Assert.Contains("ProjectDeletionLoadingServers", cut.Find(".project-deletion-loading").TextContent));
        Assert.True(cut.FindComponent<OmniProgressBar>().Instance.Indeterminate);
        Assert.Empty(cut.FindAll(".project-deletion-more"));
        Assert.True(cut.Find("#project-delete-submit").HasAttribute("disabled"));

        discoveryGate.SetResult([Task(41, ProjectServerTaskPhase.Discovery, ProjectServerTaskState.Succeeded, Container)]);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".project-deletion-loading")));
        Assert.Empty(cut.FindComponents<OmniProgressBar>());
        // Once loaded, the folded part shows what was read.
        Assert.NotEmpty(cut.FindAll(".project-deletion-more"));
        Assert.False(cut.Find("#project-delete-submit").HasAttribute("disabled"));
    }
}
