// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Projects;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary> Recette R-74 (user decision 2026-11-27, it replaces the end report of recette R-50): Supprimer queues the
/// removals on the servers and asks the server to delete; as soon as the deletion is accepted the dialog closes on the
/// projects list, without following the agents (the background does). A refused deletion is said in a toast and the
/// dialog stays open. Recette R-51: a project waiting for its cleanup relaunches it from the same dialog. </summary>
public sealed class ProjectDeleteDialogOutcomeTests : BunitContext
{
    private const string Discovery = "api/projects/7/deletion/discovery";
    private const string Cleanup = "api/projects/7/deletion/cleanup";
    private const string Tasks = "api/projects/7/deletion/tasks";
    private const string Zone = "[data-testid='project-delete-zone']";
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectDeleteDialogOutcomeTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<LyraDialogService>(sp => new SpyDialogService(
            sp.GetRequiredService<NavigationManager>(), sp.GetRequiredService<IJSRuntime>()));
    }

    private SpyDialogService Spy() => (SpyDialogService)Services.GetRequiredService<LyraDialogService>();

    private string Location => Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().Uri;

    private static ProjectDeletionPreviewDto Preview() => new()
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

    /// <summary>A discovery that found the container, and a removal still running when it is queued.</summary>
    private void ServersFoundAndRemoving()
    {
        _handler.SetJsonResponse("api/projects/7/deletion-preview", Preview());
        _handler.SetJsonResponse(HttpMethod.Post, Discovery, new List<ProjectServerResourceTaskDto>
        {
            Task(41, ProjectServerTaskPhase.Discovery, ProjectServerTaskState.Succeeded, Container)
        });
        _handler.SetJsonResponse(HttpMethod.Post, Cleanup, new List<ProjectServerResourceTaskDto>
        {
            Task(42, ProjectServerTaskPhase.Removal, ProjectServerTaskState.Running)
        });
    }

    private static void ConfirmAndDelete(IRenderedComponent<ProjectDeleteDialog> cut)
    {
        cut.WaitForAssertion(() => Assert.Contains("portfolio-prod-front-1", cut.Markup));
        cut.Find("#project-delete-confirm").Input("Portfolio");
        cut.Find("#project-delete-submit").Click();
    }

    [Fact]
    public void R74_TheVeil_IsSetOnceAndClearedOnce_WhileSupprimerAsks_WithNoLoaderUnderIt()
    {
        ServersFoundAndRemoving();
        // The server's answer is held, as a real request takes time: the veil must be up while it is awaited.
        var answer = new TaskCompletionSource<string>();
        _handler.SetAsyncJsonResponse(HttpMethod.Delete, "api/projects/7", _ => answer.Task);
        var cut = RenderDialog();
        // R-1: the dialog holds the ONE page veil; its raised/lowered transitions are the BusyVeil's.
        var veil = Services.GetRequiredService<BusyVeil>();
        Assert.False(veil.IsBusy);
        var veiled = new List<bool> { veil.IsBusy };
        veil.Changed += () =>
        {
            if (veiled[^1] != veil.IsBusy) veiled.Add(veil.IsBusy);
        };
        var loaderUnderTheVeil = false;
        cut.OnMarkupUpdated += (_, _) =>
        {
            var zones = cut.FindAll(Zone);
            if (zones.Count == 0) return;
            if (veil.IsBusy && zones[0].QuerySelector(".aetheus-loader") is not null) loaderUnderTheVeil = true;
        };

        ConfirmAndDelete(cut);

        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestsSnapshot(), request => request.Method == "DELETE"));
        Assert.True(veil.IsBusy);
        answer.SetResult("accepted");
        cut.WaitForAssertion(() => Assert.False(veil.IsBusy));
        Assert.True(Spy().Closed);
        Assert.Equal([false, true, false], veiled);
        Assert.False(loaderUnderTheVeil, "A loader appeared under the veil while Supprimer asked.");
    }

    [Fact]
    public void R74_AnAcceptedDeletion_ClosesTheDialog_OnTheProjectsList_WithoutWaitingForTheServers()
    {
        ServersFoundAndRemoving();
        _handler.SetResponse(HttpMethod.Delete, "api/projects/7", HttpStatusCode.Accepted);
        var cut = RenderDialog();

        ConfirmAndDelete(cut);

        cut.WaitForAssertion(() => Assert.True(Spy().Closed));
        Assert.Equal(true, Spy().LastResult);
        Assert.EndsWith("/projects", Location, StringComparison.Ordinal);
        // The removal was still running: the dialog did not follow it, the background waits for it.
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains(Tasks, StringComparison.Ordinal));
        var delete = _handler.RequestsSnapshot().Single(request => request.Method == "DELETE");
        Assert.Contains("serverTaskIds=41", delete.Url, StringComparison.Ordinal);
        Assert.Contains("serverTaskIds=42", delete.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraEuropa.Blazor.Components.LyraSeverity.Danger);
    }

    [Fact]
    public void R74_ADeletionAlreadyRunning_IsSaidInAToast_AndTheDialogStaysOpen()
    {
        ServersFoundAndRemoving();
        _handler.SetJsonResponse(HttpMethod.Delete, "api/projects/7",
            new ApiError { Message = "Project 'Portfolio' is already being deleted.", Code = ProjectDeletionErrorCodes.InProgress },
            HttpStatusCode.Conflict);
        // The removal queued before the refusal ends on the server: the dialog, still open, follows it to its end.
        _handler.SetJsonResponse(Tasks, new List<ProjectServerResourceTaskDto>
        {
            Task(42, ProjectServerTaskPhase.Removal, ProjectServerTaskState.Succeeded, Container with { Outcome = ProjectServerResourceOutcome.Removed })
        });
        var cut = RenderDialog();

        ConfirmAndDelete(cut);

        cut.WaitForAssertion(() => Assert.Contains(Services.Toasts(), toast =>
            toast.Severity == LyraEuropa.Blazor.Components.LyraSeverity.Danger
            && toast.Summary == "ProjectDeletionRequestRefusedTitle" && toast.Detail == "ProjectDeletionAlreadyInProgress"));
        Assert.False(Spy().Closed);
        Assert.DoesNotContain("/projects", Location, StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.False(cut.Find("#project-delete-submit").HasAttribute("disabled")));
    }

    [Fact]
    public void R74_AServerError_IsSaidInAToast_WithTheServersMessage()
    {
        ServersFoundAndRemoving();
        _handler.SetJsonResponse(HttpMethod.Delete, "api/projects/7",
            new ApiError { Message = "The database is unavailable." }, HttpStatusCode.InternalServerError);
        var cut = RenderDialog();

        ConfirmAndDelete(cut);

        cut.WaitForAssertion(() => Assert.Contains(Services.Toasts(), toast =>
            toast.Severity == LyraEuropa.Blazor.Components.LyraSeverity.Danger && toast.Detail == "The database is unavailable."));
        // Said once: the global error toast stays silent for this request.
        Assert.Single(Services.Toasts(), toast => toast.Severity == LyraEuropa.Blazor.Components.LyraSeverity.Danger);
        Assert.False(Spy().Closed);
    }

    [Fact]
    public void R51_AProjectWaitingForItsCleanup_RelaunchesIt_WithoutAskingItsNameAgain()
    {
        _handler.SetJsonResponse("api/projects/7/deletion-preview", Preview() with { DeletionRequestedAt = new DateTime(2026, 10, 27, 9, 0, 0, DateTimeKind.Utc) });
        _handler.SetJsonResponse(HttpMethod.Post, Discovery, new List<ProjectServerResourceTaskDto>
        {
            Task(51, ProjectServerTaskPhase.Discovery, ProjectServerTaskState.Succeeded, Certificate)
        });
        _handler.SetJsonResponse(HttpMethod.Post, Cleanup, new List<ProjectServerResourceTaskDto>
        {
            Task(52, ProjectServerTaskPhase.Removal, ProjectServerTaskState.Running)
        });
        _handler.SetResponse(HttpMethod.Delete, "api/projects/7", HttpStatusCode.Accepted);
        var cut = RenderDialog();
        cut.WaitForAssertion(() => Assert.Contains("app.portfolio.example", cut.Markup));

        Assert.Empty(cut.FindAll("#project-delete-confirm"));
        Assert.Contains("ProjectDeletionRelaunchDeletion", cut.Find("#project-delete-submit").TextContent);
        Assert.Contains("ProjectDeletionResumeIntro", cut.Markup);
        cut.Find("#project-delete-submit").Click();

        cut.WaitForAssertion(() => Assert.True(Spy().Closed));
        Assert.EndsWith("/projects", Location, StringComparison.Ordinal);
        var delete = _handler.RequestsSnapshot().Single(request => request.Method == "DELETE");
        Assert.Contains("serverTaskIds=51", delete.Url, StringComparison.Ordinal);
        Assert.Contains("serverTaskIds=52", delete.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void R51_ThePanelOfAProjectWaitingForItsCleanup_OpensTheDeletionToRelaunchIt()
    {
        var cut = Render<ProjectDeletionPendingPanel>(parameters => parameters.Add(panel => panel.ProjectId, 7));

        Assert.Contains("ProjectDeletionPending", cut.Markup);
        cut.Find("#project-deletion-relaunch").Click();

        Assert.Equal(1, Spy().OpenCount);
        Assert.Equal(nameof(ProjectDeleteDialog), Spy().LastOpenedComponent);
    }
}
