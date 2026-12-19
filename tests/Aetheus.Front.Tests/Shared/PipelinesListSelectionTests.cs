// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using AngleSharp.Dom;
using Bunit;
using Bunit.Rendering;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.Extensions.DependencyInjection;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Shared;

/// <summary>The rows picked in the pipeline list (the hub, a project and a server show the same list) can be updated to
/// their template's latest version or deleted: the actions show once a row is picked and only to a caller who may write,
/// each asks once, sends the picked pipelines only and reports what happened to each; a click on the row still opens the
/// pipeline, a click in the checkbox cell does not.</summary>
public sealed class PipelinesListSelectionTests : BunitContext
{
    private const string UpdateUrl = "api/pipelines/fleet-update/generic-templates";
    private const string DeleteUrl = "api/pipelines/bulk-delete";
    private const string Checkboxes = "td[data-omni-control=select] input[type=checkbox]";
    private const string Actions = "[data-testid=fleet-selection-actions]";
    private readonly BunitTestHelper.TestHandler _handler;
    private IRenderedComponent<ContainerFragment>? _host;

    public PipelinesListSelectionTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        _handler.SetJsonResponse("api/pipelines/favorites", new PipelineFavoritesDto());
        _handler.SetJsonResponse("api/pipelines/runs/recent", new List<PipelineRunDto>());
        SeedFleet();
    }

    private ImmediateDialogService Dialog => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    private static PipelineFleetItemDto FleetRow(int id, string name, PipelineFleetFreshness freshness, int? latest = 2) => new()
    {
        PipelineId = id,
        PipelineName = name,
        TemplateId = 9,
        TemplateName = "ci",
        PinnedVersion = 1,
        LatestVersion = latest,
        Freshness = freshness
    };

    private void SeedFleet(params PipelineFleetItemDto[] rows) =>
        _handler.SetJsonResponse("api/pipelines/fleet", new PaginatedResult<PipelineFleetItemDto> { Items = [.. rows], TotalCount = rows.Length });

    private void SeedList(params PipelineDependencyDto[] pipelines) =>
        _handler.SetJsonResponse("api/pipelines/dependencies", new PipelineDependencyGroupsDto { Parents = [], Leaves = [.. pipelines] });

    private static PipelineDependencyDto Pipeline(int id, string name, int? projectId = null) =>
        new() { Id = id, Name = name, ProjectId = projectId };

    private IRenderedComponent<PipelinesList> RenderList(int? projectId = null, int? serverId = null, int? expectedRows = 2)
    {
        _host = Render(builder =>
        {
            builder.OpenComponent<SectionOutlet>(0);
            builder.AddAttribute(1, nameof(SectionOutlet.SectionName), PageHeaderActions.SectionName);
            builder.CloseComponent();
            builder.OpenComponent<PipelinesList>(2);
            builder.AddAttribute(3, nameof(PipelinesList.ProjectId), projectId);
            builder.AddAttribute(4, nameof(PipelinesList.ServerId), serverId);
            builder.CloseComponent();
        });
        var cut = _host.FindComponent<PipelinesList>();
        // O-24: the page opens on the pipelines with children; these tests pick among every row.
        typeof(PipelinesList).GetField("_withChildrenOnly", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(cut.Instance, false);
        cut.Render();
        if (expectedRows is { } rows) cut.WaitForAssertion(() => Assert.Equal(rows, cut.FindAll(Checkboxes).Count));
        else cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Checkboxes)));
        return cut;
    }

    private void SeedTwoPipelines(int? projectId = null)
    {
        SeedList(Pipeline(1, "alpha", projectId), Pipeline(2, "bravo", projectId));
        SeedFleet(FleetRow(1, "alpha", PipelineFleetFreshness.Current), FleetRow(2, "bravo", PipelineFleetFreshness.Outdated));
    }

    /// <summary>The "..." menu of the page header, not the one of a row.</summary>
    private void OpenHeaderMenu() => _host!.FindAll(".omni-overflow-menu__trigger").First(trigger => trigger.Closest("tr") is null).Click();

    private static int Lines(IElement report) =>
        report.TextContent.Split("FleetSelectionLine").Length - 1;

    private IReadOnlyList<int> PickedIds(IRenderedComponent<PipelinesList> cut) =>
        [.. cut.FindComponent<PipelineFleetSelectionActions>().Instance.Selected.Select(item => item.PipelineId).Order()];

    [Fact]
    public void AProjectWithAPipelineOnAnOlderTemplateVersion_NamesItInAWarning()
    {
        // R-27: a project whose pushed .pipeline/ files pinned old template versions said nothing about it.
        SeedTwoPipelines(projectId: 5);
        // The helper answers every project-scoped fleet read with an empty page: this project's is the one seeded.
        _handler.SetJsonResponse("api/pipelines/fleet?page=1&pageSize=200&projectId=5", new PaginatedResult<PipelineFleetItemDto>
        {
            Items = [FleetRow(1, "alpha", PipelineFleetFreshness.Current), FleetRow(2, "bravo", PipelineFleetFreshness.Outdated)],
            TotalCount = 2
        });
        var cut = RenderList(projectId: 5);

        var warning = cut.WaitForElement("[data-testid=outdated-template-pipelines]");
        Assert.Equal(1, warning.TextContent.Split("OutdatedTemplatePipelineItem").Length - 1);
        var listed = Assert.Single(cut.FindComponent<PipelineTemplatesBulkUpdate>().Instance.OutdatedPipelines);
        Assert.Equal("bravo", listed.PipelineName);
    }

    [Fact]
    public void TheHubList_ShowsNoOutdatedTemplateWarning()
    {
        SeedTwoPipelines();
        var cut = RenderList();

        Assert.Empty(cut.FindAll("[data-testid=outdated-template-pipelines]"));
    }

    [Fact]
    public void NoRowPicked_ShowsNoSelectionAction()
    {
        SeedTwoPipelines();
        var cut = RenderList();

        Assert.Empty(cut.FindAll(Actions));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(3, null)]
    [InlineData(null, 4)]
    public void PickingARow_ShowsTheActionsWithTheCount_OnTheHubTheProjectAndTheServer_AndUnpickingItHidesThem(int? projectId, int? serverId)
    {
        SeedTwoPipelines(projectId);
        var cut = RenderList(projectId, serverId);

        cut.FindAll(Checkboxes)[1].Change(true);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Actions)));
        Assert.Equal([2], PickedIds(cut));
        var split = cut.FindComponent<PipelineFleetSelectionActions>().FindComponent<OmniSplitButton>();
        Assert.Equal(OmniButtonVariant.Primary, split.Instance.Variant);
        Assert.Equal("FleetSelectionUpdate", split.Instance.Text);

        cut.FindAll(Checkboxes)[1].Change(false);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(Actions)));
    }

    [Fact]
    public void ThePickedRowsTakeTheLeadOverUpdateAll_SoTheHeaderHoldsOneUpdateAction()
    {
        SeedTwoPipelines();
        var cut = RenderList();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines]")));

        cut.FindAll(Checkboxes)[1].Change(true);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid=update-all-pipelines]")));
    }

    [Fact]
    public void TheCheckboxColumnIsAbsentAndNoActionShows_ForACallerWhoMayNotWrite()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Pipeline, ResourceId = null, Permission = Permission.Read }], isAdmin: false);
        SeedTwoPipelines();
        var cut = RenderList(expectedRows: 0);

        cut.WaitForAssertion(() => Assert.Contains("alpha", cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(Checkboxes));
        Assert.Empty(cut.FindAll(Actions));
        Assert.Empty(_host!.FindAll("[data-testid=pipelines-select-all]"));
    }

    [Fact]
    public void ARowClickStillOpensThePipeline_TheCheckboxCellNeverReachesTheRow()
    {
        SeedTwoPipelines();
        var cut = RenderList();
        var navigation = Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>();
        foreach (var checkbox in cut.FindAll(Checkboxes))
            RowEventIsolation.AssertRowDoesNotReceive(checkbox, "onclick", "onkeydown");

        var row = cut.FindAll(RowEventIsolation.ClickableRows).First(item => item.TextContent.Contains("bravo", StringComparison.Ordinal));
        row.QuerySelector("td:not([data-omni-control])")!.Click();

        Assert.EndsWith("/pipelines/2", navigation.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSelectAllEntry_PicksTheListAsFiltered_AndTheOtherEntryClearsThem()
    {
        SeedTwoPipelines();
        var cut = RenderList();

        OpenHeaderMenu();
        _host!.Find("[data-testid=pipelines-select-all]").Click();

        cut.WaitForAssertion(() => Assert.Equal([1, 2], PickedIds(cut)));

        cut.Find("input[aria-label=SearchPipelines]").Input("bra");
        cut.WaitForAssertion(() => Assert.Equal([2], PickedIds(cut)));

        OpenHeaderMenu();
        _host!.Find("[data-testid=pipelines-select-none]").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(Actions)));
    }

    [Fact]
    public void TheSelectAllEntry_TakesNoMoreThanOneActionTakes()
    {
        var pipelines = Enumerable.Range(1, PipelineBulkDeleteRequest.MaxPipelines + 1).Select(id => Pipeline(id, $"p{id}")).ToArray();
        SeedList(pipelines);
        var cut = RenderList(expectedRows: null);

        OpenHeaderMenu();
        _host!.Find("[data-testid=pipelines-select-all]").Click();

        cut.WaitForAssertion(() => Assert.Equal(PipelineBulkDeleteRequest.MaxPipelines, PickedIds(cut).Count));
    }

    [Fact]
    public void TheMainActionUpdatesThePickedPipelines_AndReportsTheOthers()
    {
        SeedTwoPipelines();
        _handler.SetJsonResponse(HttpMethod.Post, UpdateUrl, new PipelineFleetBulkUpdateResultDto
        {
            Items = [new PipelineFleetBulkUpdateItemDto { PipelineId = 2, PipelineName = "bravo", Outcome = PipelineFleetBulkUpdateOutcome.Updated }]
        });
        Dialog.ConfirmResult = true;
        var cut = RenderList();
        cut.FindAll(Checkboxes)[0].Change(true);
        cut.FindAll(Checkboxes)[1].Change(true);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Actions)));

        cut.Find($"{Actions} button.omni-split-button__main").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=pipelines-selection-report]")));
        var request = Assert.Single(_handler.RequestDetails, item => item.Method == "POST");
        // "alpha" is already current: it is not sent.
        Assert.Contains("\"pipelineIds\":[2]", request.Body, StringComparison.OrdinalIgnoreCase);
        // One line for the pipeline that was already current (the test localizer drops the arguments).
        Assert.Equal(1, Lines(cut.Find("[data-testid=pipelines-selection-report]")));
        Assert.Empty(cut.FindAll(Actions));
    }

    [Fact]
    public void Delete_AsksOnceDestructivelyWithTheNames_SendsThePickedIds_ReportsWhatStayed_AndReadsTheListAgain()
    {
        SeedTwoPipelines();
        _handler.SetJsonResponse(HttpMethod.Post, DeleteUrl, new PipelineBulkDeleteResultDto
        {
            Items =
            [
                new PipelineBulkDeleteItemDto { PipelineId = 1, Outcome = PipelineBulkDeleteOutcome.Deleted },
                new PipelineBulkDeleteItemDto { PipelineId = 2, Outcome = PipelineBulkDeleteOutcome.Forbidden }
            ]
        });
        Dialog.ConfirmResult = true;
        var cut = RenderList();
        cut.FindAll(Checkboxes)[0].Change(true);
        cut.FindAll(Checkboxes)[1].Change(true);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Actions)));
        var loadsBefore = _handler.Requests.Count(request => request.Url.Contains("api/pipelines/dependencies", StringComparison.Ordinal));

        cut.Find($"{Actions} button.omni-split-button__toggle").Click();
        cut.Find("[data-testid=fleet-selection-delete]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=pipelines-selection-report]")));
        Assert.Equal("FleetSelectionDeleteConfirm", Dialog.LastConfirmMessage);
        Assert.True(Dialog.LastConfirmOptions!.Destructive);
        var request = Assert.Single(_handler.RequestDetails, item => item.Method == "POST");
        Assert.Contains("\"pipelineIds\":[1,2]", request.Body, StringComparison.OrdinalIgnoreCase);
        var report = cut.Find("[data-testid=pipelines-selection-report]");
        Assert.Contains("FleetSelectionDeleteResult", report.TextContent, StringComparison.Ordinal);
        Assert.Equal(1, Lines(report));
        cut.WaitForAssertion(() => Assert.True(
            _handler.Requests.Count(item => item.Url.Contains("api/pipelines/dependencies", StringComparison.Ordinal)) > loadsBefore));
        Assert.Empty(cut.FindAll(Actions));
    }

    [Fact]
    public void Delete_ADeclinedConfirmation_SendsNothing()
    {
        SeedTwoPipelines();
        Dialog.ConfirmResult = false;
        var cut = RenderList();
        cut.FindAll(Checkboxes)[0].Change(true);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(Actions)));

        cut.Find($"{Actions} button.omni-split-button__toggle").Click();
        cut.Find("[data-testid=fleet-selection-delete]").Click();

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.Empty(cut.FindAll("[data-testid=pipelines-selection-report]"));
        Assert.NotEmpty(cut.FindAll(Actions));
    }

    [Fact]
    public void WhenTheFleetCannotBeRead_APipelineCanStillBePickedAndIsNotUpdatable()
    {
        SeedList(Pipeline(1, "alpha"));
        _handler.SetResponse("api/pipelines/fleet", System.Net.HttpStatusCode.InternalServerError);
        var cut = RenderList(expectedRows: 1);

        cut.FindAll(Checkboxes)[0].Change(true);

        cut.WaitForAssertion(() => Assert.Equal([1], PickedIds(cut)));
        var row = Assert.Single(cut.FindComponent<PipelineFleetSelectionActions>().Instance.Selected);
        Assert.Equal(PipelineFleetFreshness.OffCatalog, row.Freshness);
        Assert.Equal("alpha", row.PipelineName);
    }

    [Fact]
    public async Task ThePickSurvivesALiveReload_ButNotTheDisappearanceOfItsRow()
    {
        SeedTwoPipelines();
        var cut = RenderList();
        cut.FindAll(Checkboxes)[0].Change(true);
        cut.FindAll(Checkboxes)[1].Change(true);
        cut.WaitForAssertion(() => Assert.Equal([1, 2], PickedIds(cut)));

        SeedList(Pipeline(2, "bravo"));
        await cut.InvokeAsync(() => (Task)typeof(PipelinesList).GetMethod("RefreshLiveAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(cut.Instance, null)!);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(Checkboxes)), TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => Assert.Equal([2], PickedIds(cut)), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void PipelineListSelection_KeepsTheFreshRowOfAPickedPipeline_AndDropsTheOnesNoLongerThere()
    {
        var selection = new PipelineListSelection();
        selection.Set([Pipeline(1, "old"), Pipeline(2, "gone")]);

        selection.Refresh([Pipeline(1, "fresh"), Pipeline(3, "other")]);

        var kept = Assert.Single(selection.Picked);
        Assert.Equal("fresh", kept.Name);
    }

    [Fact]
    public void PipelineListSelection_ActionRowsAreThePickedRowsInSight()
    {
        var selection = new PipelineListSelection();
        selection.PickAll([Pipeline(1, "a"), Pipeline(2, "b"), Pipeline(3, "c")], max: 5);
        var fleet = new Dictionary<int, PipelineFleetItemDto> { [2] = FleetRow(2, "b", PipelineFleetFreshness.Outdated) };

        var rows = selection.ActionRows([Pipeline(2, "b"), Pipeline(3, "c")], fleet);

        Assert.Equal([2, 3], rows.Select(row => row.PipelineId));
        Assert.Equal(PipelineFleetFreshness.Outdated, rows[0].Freshness);
        Assert.Equal(PipelineFleetFreshness.OffCatalog, rows[1].Freshness);
    }

    [Fact]
    public void PipelineListSelection_PickAllTakesAtMostTheCapAndReportsTheListSize()
    {
        var selection = new PipelineListSelection();

        var total = selection.PickAll([.. Enumerable.Range(1, 7).Select(id => Pipeline(id, $"p{id}"))], max: 3);

        Assert.Equal(7, total);
        Assert.Equal([1, 2, 3], selection.Picked.Select(row => row.Id));
    }
}
