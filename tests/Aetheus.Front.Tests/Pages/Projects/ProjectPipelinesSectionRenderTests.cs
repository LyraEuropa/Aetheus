// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Projects;

public class ProjectPipelinesSectionRenderTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectPipelinesSectionRenderTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        // R-11: the external repository panel above the list; these projects have none.
        _handler.SetJsonResponse(HttpMethod.Get, "/external-pipelines", new ExternalPipelineCandidatesDto());
        _handler.SetJsonResponse("api/pipelines/dependencies", new PipelineDependencyGroupsDto());
        _handler.SetJsonResponse("api/pipelines/runs/recent", new List<PipelineRunDto>());
        _handler.SetJsonResponse("api/pipelines/favorites", new PipelineFavoritesDto());
        _handler.SetJsonResponse("api/pipelines/fleet", new PaginatedResult<PipelineFleetItemDto>());
        // The section says where the definitions are kept, from the project's repositories.
        _handler.SetPaginatedJsonResponse("api/git/repos", Array.Empty<GitLightRepoDto>());
    }

    [Fact]
    public void Renders_EmptyPipelines()
    {
        var cut = Render<ProjectPipelinesSection>(p =>
            p.Add(x => x.Pipelines, new List<PipelineDto>()));
        // An empty loaded catalogue shows its empty state; the view switch and counts belong to the
        // surrounding page header.
        Assert.Contains("Pipelines", cut.Markup);
        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
    }

    [Fact]
    public void Renders_WithPipelines()
    {
        var cut = Render<ProjectPipelinesSection>(p =>
            p.Add(x => x.Pipelines, new List<PipelineDto>
            {
                new() { Id = 1, Name = "CI", LastRunStatus = PipelineStatus.Success },
                new() { Id = 2, Name = "CD", LastRunStatus = PipelineStatus.Running }
            }));
        // Render the shared list in catalogue view.
        Assert.Contains("Pipelines", cut.Markup);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pipeline-catalog-panel")));
    }

    private static PipelineSetupReadinessDto BlockingVerdict() => new()
    {
        RepositoryInspected = true,
        InspectedBranch = "main",
        Checks = [new PipelineSetupReadinessCheckDto
        {
            Kind = PipelineSetupReadinessKind.MissingAdapterScripts,
            Severity = PipelineSetupReadinessSeverity.Blocking,
            Items = [".pipeline/scripts/ci.sh"]
        }]
    };

    /// <summary>R3-68: a verdict that comes in time is drawn together with the list: no list before it, then both at once.</summary>
    [Fact]
    public void R3_68_TheNotConfiguredBanners_AreDrawnWithTheList_NotAfterIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/pipelines/setup/project-readiness", async _ =>
        {
            await release.Task;
            return BlockingVerdict();
        });

        // The default bound (2 s) is far longer than this test: the list can only come from the verdict.
        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5));

        // The verdict is not read yet: no list, a loader, no banner.
        Assert.Empty(cut.FindAll(".pipeline-catalog-panel"));
        Assert.DoesNotContain("NoPipelinesFound", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='project-pipelines-readiness']"));
        Assert.NotEmpty(cut.FindComponents<ZoneVeil>());

        release.SetResult();

        // Banner and list appear together; the list never shows without the banner the verdict carries.
        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
        Assert.NotEmpty(cut.FindAll("[data-testid='project-pipelines-readiness']"));
    }

    /// <summary>R2125: the verdict is a repository inspection that can be slow or never answer; the list waits for it
    /// only up to the bound, then is drawn without it, and the banners join it when the verdict arrives.</summary>
    [Fact]
    public void R2125_AVerdictThatNeverAnswers_DoesNotHoldTheListBeyondTheBound_AndItsBannersJoinItLater()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/pipelines/setup/project-readiness", async _ =>
        {
            await release.Task;
            return BlockingVerdict();
        });

        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5)
            .Add(x => x.ReadinessWait, TimeSpan.FromMilliseconds(100)));

        // The verdict has not answered (the request is still pending): the list is drawn after the bound, no banner yet.
        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
        Assert.False(release.Task.IsCompleted);
        Assert.Empty(cut.FindAll("[data-testid='project-pipelines-readiness']"));

        release.SetResult();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='project-pipelines-readiness']")));
        Assert.Contains("NoPipelinesFound", cut.Markup);
    }

    /// <summary>Leaving the pipelines page before its verdict has answered (a click on Releases within the bound): the
    /// verdict that arrives afterwards finds the section disposed and must not throw into the next page's error
    /// boundary (ObjectDisposedException from the cancelled wait, E2E ProjectMobilePages on /projects/3/releases).</summary>
    [Fact]
    public async Task AVerdictThatArrivesAfterThePageWasLeft_RaisesNoUnhandledException()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/pipelines/setup/project-readiness", async _ =>
        {
            await release.Task;
            answered.SetResult();
            return BlockingVerdict();
        });

        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5));
        cut.WaitForAssertion(() => Assert.Contains(_handler.Requests, r => r.Url.Contains("project-readiness", StringComparison.Ordinal)));

        await DisposeComponentsAsync();
        release.SetResult();
        await answered.Task;

        var unhandled = Renderer.UnhandledException;
        var first = await Task.WhenAny(unhandled, Task.Delay(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken));
        Assert.False(ReferenceEquals(unhandled, first), first == unhandled ? (await unhandled).ToString() : null);
    }

    /// <summary>Any outcome of the verdict, an unexpected failure included, releases the list.</summary>
    [Fact]
    public void R2125_AVerdictThatThrows_DoesNotHideTheList()
    {
        _handler.SetAsyncJsonResponse<PipelineSetupReadinessDto>(HttpMethod.Get, "api/pipelines/setup/project-readiness",
            _ => throw new InvalidOperationException("readiness failed"));

        // The default bound (2 s) is far longer than this test: the list can only come from the failed verdict.
        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5));

        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
        Assert.Empty(cut.FindAll("[data-testid='project-pipelines-readiness']"));
    }

    [Fact]
    public void ALiveConnectionThatNeverAnswers_DoesNotHoldTheListBack()
    {
        // The realtime hubs are a refresh channel: the catalogue is drawn from its HTTP reads, not after
        // the hubs have started (a negotiate that hangs kept the page on its loader for good).
        Services.AddSingleton<HubConnectionFactory>(sp => new BunitTestHelper.BlockingHubConnectionFactory(
            sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            sp.GetRequiredService<AuthStateProvider>()));
        _handler.SetJsonResponse(HttpMethod.Get, "api/pipelines/setup/project-readiness", new PipelineSetupReadinessDto());
        // The catalogue answers after the list has drawn its loader, as every read does in the browser.
        var catalogue = new TaskCompletionSource<PipelineDependencyGroupsDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/pipelines/dependencies", _ => catalogue.Task);

        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5));
        cut.WaitForAssertion(() => Assert.Contains(_handler.Requests, r => r.Url.Contains("api/pipelines/dependencies")));
        Assert.DoesNotContain("NoPipelinesFound", cut.Markup);

        catalogue.SetResult(new PipelineDependencyGroupsDto());

        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
    }

    [Fact]
    public void R3_68_AnUnreadVerdict_DoesNotHoldTheListBack()
    {
        _handler.SetResponse(HttpMethod.Get, "api/pipelines/setup/project-readiness", System.Net.HttpStatusCode.InternalServerError);

        var cut = Render<ProjectPipelinesSection>(p => p
            .Add(x => x.Pipelines, new List<PipelineDto>())
            .Add(x => x.ProjectId, 5));

        cut.WaitForAssertion(() => Assert.Contains("NoPipelinesFound", cut.Markup));
        Assert.Empty(cut.FindAll("[data-testid='project-pipelines-readiness']"));
    }
}
